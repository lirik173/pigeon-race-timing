# Architecture and code-quality review (brief 07, read-only)

Status: written against the code before the fix rounds; what was fixed is listed in `docs/AI_WORKFLOW.md`.

**Scope.** I read `AGENTS.md`, `docs/SPEC.md` and all production code in `src/PigeonClub.Domain`, `src/PigeonClub.Api` and `src/PigeonClub.Simulator`. I also checked which production APIs the tests use, so the plan below does not break a test. Nothing in the repo was changed.

**UI wiring has not landed.** At my last read there was no `src/PigeonClub.Api/wwwroot`, and `Program.cs` (133 lines) had no static-file wiring. It still has the JSON `MapGet("/")` at line 32. This clashes with the incoming UI; see item 5.

---

## 1. Dependency-rule violations

There are no hard violations.

- **Domain is clean.**
  - `PigeonClub.Domain.csproj` has no package or project references.
  - No `System.Text.Json`, Npgsql, `HttpContext`, `DateTime.Now`/`UtcNow` or `TimeProvider` appears anywhere in Domain.
  - Time only enters as `DateTimeOffset` values.
  - `RaceCalculator.Compute` is a pure static function. `RingIdentity` keeps state per instance only.
- **Api → Domain only.**
  - `IEventStore` (`EventStore.cs:21`) lives in Api next to its only consumer, `ReportService`. That is the application side, as `AGENTS.md` §8 requires.
  - It carries `IncomingEvent.CanonicalJson`, which is an Api concern, so Api is the right owner.
- **Simulator** references neither Domain nor Api (`PigeonClub.Simulator.csproj` comment, SPEC §2). Its separate speed code (`Truth.cs:129 Speed.MetresPerMinute`) is the intended independent oracle, not duplication.
- **Soft spots: rules that leak outside Domain or are copied there.**
  1. **Conflict relevance is coded three times.** The rule "kind race with same race id, or kind timer with a relevant timer" appears in:
     - `RaceCalculator.cs:236-238` (this is the authoritative one),
     - `InMemoryEventStore.GetConflictsAsync` (`EventStore.cs:169-170`),
     - SQL in `PostgresEventStore.cs:235`.

     The store copies are only pre-filters, but all three use the magic strings `"timer"`/`"race"`.
  2. **The "relevant timers" rule** (timers with an arrival for the race, plus the race's loft ids) appears in:
     - `ReportService.ComputeAsync:16`,
     - `IEventStore.GetTimerEventsForRaceAsync`, both implementations,
     - `RaceCalculator.cs:225-227`.

     This is acceptable as a load scope, because the calculator re-derives the rule itself.
  3. **`/audit` serialises the Domain `RaceReport` directly** (`Program.cs:103`). This is not a dependency violation, since Domain has no JSON attributes. But renaming a Domain property silently changes the HTTP contract, and only `ProtocolTests.Audit_explains_entries` guards part of it. This is a conscious trade-off; see "Do not refactor".
  4. **`GET /races` builds its response in the endpoint** (`Program.cs:71-88`): a per-race loop calling `ReportService.ComputeAsync`, plus an anonymous projection. It is not a business rule, but the endpoint is not thin.

No business rule lives in the parser (`EventParser` only checks format and leniency), in SQL (beyond the pre-filter above) or in the UI (none exists yet).

---

## 2. SRP/OCP hot spots

| Where | Size | Reasons to change |
|---|---|---|
| `RaceCalculator.Compute` (`RaceCalculator.cs:16-269`) | 254 lines | Dedupe/correction wiring; entry dedupe; attribution (4.2); loft filter (4.3); finish choice (4.4); speed/rounding (4.5); 5 race-level finding codes; conflict filtering; final sorting. |
| `RaceCalculator.TimerFindings` (`:305-442`) | 138 lines | 6 finding codes in one method. Adding a code means editing it: the OCP growth point AGENTS §8 forbids. |
| `Season.Next` (`Simulator/Season.cs:102-343`) | 242 lines | Entries, ring loss, fates, rounding traps, flight times, physical timeline, outages, emission with cheating, entry truths. |
| `PostgresEventStore.AppendAsync` (`:85-172`) | 88 lines | Per-type SQL selection (switch on type), insert, compare, conflict recording. |
| `EventParser` (`EventParser.cs`) | 276 lines | Parsing plus canonical serialisation. Acceptable: both change only when the protocol changes. |
| `Program.cs` | 133 lines | Composition root, endpoints, `ResultDto`, `StoreInitializer` (hosted service). It will grow with the static UI. |

**Switch-on-type growth points**
- `EventParser.Parse:35-55` and `EventParser.Canonical(TimerEvent):245-250`. The latter's `_ => "clock_check"` default would silently mislabel a new `TimerEventType`.
- `EventKeys.ConflictFor` (`EventStore.cs:49-55`).
- `InMemoryEventStore.AppendAsync:75-81`.
- `PostgresEventStore.AppendAsync:89-118`.

Four switches over `IncomingEvent` is tolerable for a protocol of 5 fixed event types. Do not add polymorphism (see "Do not refactor").

**Boolean-flag parameters:** none in production signatures. `LiveOptions.WaitForHealth` is a test seam; leave it.

**Duplicated rule logic**
- **Speed rounding** `Math.Round(x, 2, MidpointRounding.AwayFromZero)` appears twice: `RaceCalculator.cs:161` and `:180`.
- **Check offset** `TrueTime - Clock` appears three times: `ClockCorrection.cs:55`, `RaceCalculator.cs:363-364`, `:381`.
- **UNKNOWN_RING_AT_LOFT** repeats the predicate "entry of this loft with status NotArrived" twice in one statement: `RaceCalculator.cs:207-208` and `:211-213`.
- **Trailing-zero normalisation** with the magic divisor `1.0000000000000000000000000000m` appears twice: `Program.cs:114` (`ResultDto.From`) and `EventParser.cs:199` (`Normalize`).
- **Simulator duplicates**
  - Results comparison: `LiveRunner.CompareAsync:95` and `Verifier.CheckRaceAsync:76-77`.
  - Health wait: `Cli.HealthyAsync` (`Program.cs:167-180`) and `LiveRunner.WaitForHealthAsync:107-126`.
  - Hold back a silent timer: `Delivery.ForRace:68-69` and `Chaos.Apply:105-106`.
  - Inject duplicates: `Delivery.ForRace:72-78` and `Chaos.Apply:94-99`.

---

## 3. Clean Code

- **Dead parameter.** `RaceCalculator.Evidence(..., string? matchedRing)` (`:286`) is only ever called with `matchedRing: null` (`:67`). The value is set later with `with { MatchedRing = ring }` (`:97`).
- **Magic strings and numbers**
  - Conflict kinds `"timer"`, `"race"`, `"ring_replaced"`:
    - `EventStore.cs:51-53, 169-170`
    - `RaceCalculator.cs:237-238, 247`
    - `PostgresEventStore.cs:235`
  - `PostgresEventStore.InitializeAsync:63,66`: `60` attempts and `2` s delay.
  - `Program.cs:73`: `100`, `1`, `1000` (race-list limit).
  - `Season.Next` is full of percentages and ranges (`80`, `35`, `25`, `10`, `15`, `30`, `70`, `8`, …). Most have an inline comment; they are generator tuning knobs.
  - Already well named, for contrast: `RaceCalculator.ImplausibleSpeedMPerMin`, `MaxSeqsInGapFinding`, `CheckMismatchTolerance`.
- **Three spellings of one concept**
  - Wire names `"arrival"/"power_on"/"clock_check"`: `EventParser.cs:38-52` and `:245-250`.
  - Enum `ToString()` stored in Postgres column `timer_events.type`: `PostgresEventStore.cs:106` writes `"Arrival"`.
  - The column is never read.
- **Misleading name.** The simulator's `ExpectedResult` (`Truth.cs:96`) also carries the app's *actual* results (`Verifier.ParseResults:101`, `LiveRunner.cs:94`).
- **Convoluted code**
  - `ClockCorrection.CorrectTimer:69-70` scans twice (`FirstOrDefault` then `Any`). `FirstOrDefault` on a value tuple yields `(0, 00:00)` when no check follows, and only the second line makes that safe. A single `FindIndex` reads better.
  - The SEQ_GAP counting loop (`RaceCalculator.cs:410-429`) mixes collecting and counting, with an arithmetic early `break`. It is correct but hard to verify.
- **Inconsistent formatting of finding messages.** Some use `FormattableString.Invariant` (`:173, 372, 389`), others plain interpolation (`:191, 201, 221, 248, 329, 404`). The plain ones interpolate only strings, longs and `:O` timestamps, so there is no real culture bug, but it is inconsistent. Domain does not set `InvariantGlobalization`; Api and Simulator do.
- **Error handling** is consistent within each project. The Api maps parse errors to 400 with a reason and treats a conflict as 2xx "duplicate", as in SPEC §3. One unreachable branch, `PostgresEventStore.cs:137-141`, is documented with a *why* comment. That is fine.
- **Comments** are good overall: they explain *why* and cite SPEC. `Model.cs:3` and `:54` are section-divider comments; harmless.

---

## 4. Refactoring plan (ordered by value/risk; each step keeps every test unchanged and green)

**Ground rules for the implementing agent**
- **Test command**, run after every item, per the `AGENTS.md` §4 recipe:
  `docker run --rm -v "<repo>:/src" -w /src -v pigeon-nuget:/root/.nuget/packages mcr.microsoft.com/dotnet/sdk:10.0 dotnet test <tests project>`
  - Items 1–4 and 6: run `tests/PigeonClub.Domain.Tests` and `tests/PigeonClub.Api.Tests`.
  - Item 5: Api tests.
  - Items 7–8: `tests/PigeonClub.Simulator.Tests`.
- **Public signatures tests depend on — do not change:**
  - `RaceCalculator.Compute(Race, IReadOnlyCollection<TimerEvent>, IReadOnlyCollection<RingReplacement>, IReadOnlyCollection<Conflict>)`
  - `ClockCorrection.CorrectTimer`
  - the `Conflict(string Kind, string Key, string? TimerId, long? Seq, string? RaceId)` constructor (tests call `new Conflict("timer", …)`)
  - all `Model.cs` record shapes and property names (they are the `/audit` JSON)
  - `FindingCode`, `IgnoreReason`, `Severity` values
  - simulator `Season`, `WorldConfig`, `Delivery.RingReplaced`, `Oracle.Expected`, `Speed.MetresPerMinute`, `ExpectedResult`, `Verifier.ParseResults`
- **Every finding's `Code`, `Severity`, `TimerId`, `Seqs` and `Message` text must stay byte-identical**, and so must the final sort in `Compute` (`:252-268`).

### Item 1. Move timer-integrity findings out of `RaceCalculator` (highest value, low risk)
- **Files:** new `src/PigeonClub.Domain/TimerIntegrityFindings.cs`; edit `src/PigeonClub.Domain/RaceCalculator.cs`.
- **Target shape:**
  - `internal static class TimerIntegrityFindings` with `public static IEnumerable<Finding> For(string timerId, IReadOnlyList<CorrectedEvent> events, IReadOnlyList<CorrectedEvent> raceArrivals)`.
  - It builds the race window once (`:311-314`) as a small private `record RaceWindow(long? Min, long? Max, IReadOnlySet<int> Segments)` with `bool Contains(long seq)`.
  - It yields from one private method per code, each a straight move of the existing block:
    - `ClockRegressions` (`:316-332`)
    - `TrueTimeRegressions` (`:334-351`)
    - `CheckMismatches` (`:358-374`)
    - `PreOutageDeviations` (`:376-393`)
    - `UncheckedSegments` (`:395-406`)
    - `SeqGap` (`:409-441`)
  - Keep the per-segment loop that feeds the three segment-based detectors: either pass each segment's `checks` list into them, or let each regroup.
  - Move `MaxSeqsInGapFinding` and `CheckMismatchTolerance` with it.
  - Move `Seconds(TimeSpan)` to a shared `internal static class TimeMath`, since both files need it.
  - `RaceCalculator` replaces `TimerFindings(timerId, events, mine, findings)` (`:233`) with `findings.AddRange(TimerIntegrityFindings.For(timerId, events, mine))`.
- **Result:** a new finding code means a new method in one 150-line class, not an edit to `Compute`.
- **Risk:** low. `FindingTests` covers all six codes, both positive and negative. The final `Distinct` and sort make finding order irrelevant.

### Item 2. Decompose `RaceCalculator.Compute` into named steps (high value, low–medium risk)
- **Files:** `src/PigeonClub.Domain/RaceCalculator.cs`; optional new `src/PigeonClub.Domain/RaceFindings.cs`.
- **Target shape:** keep `Compute` as an orchestrator of about 40 lines, built from private static steps:
  - **`DistinctEntries(Race)`** (`:31-39`) returns `(IReadOnlyList<Entry> entries, Dictionary<string, Entry> byRing)`.
  - **`ClassifyArrivals(...)`** (`:58-123`) returns a private `sealed record ArrivalClassification(...)` holding:
    - `Dictionary<string, List<ArrivalEvidence>> Candidates`
    - `Pending`
    - `List<IgnoredArrival> Ignored`
    - `List<CorrectedEvent> NotEnteredAfterRelease`
    - `List<(CorrectedEvent, List<Entry>)> Ambiguous`

    Inside, extract `Entry? Attribute(string ring, ...)` for the 4.2 lookup (`:70-98`) returning one of three outcomes (exact, matched-by-identity, ambiguous/none). A small private enum or a nullable plus out-list is fine.
  - **`BuildEntryReports(...)`** (`:126-175`) returns entry reports plus the ranked list. It adds re-entry `IgnoredArrival`s, `ImplausibleSpeed` and the missing-distance lofts.
  - **`Rank(ranked)`** (`:177-181`).
  - **Race-level findings,** each a method returning `IEnumerable<Finding>`:
    - `MissingDistanceFindings` (`:184-192`)
    - `AmbiguousRingFindings` (`:194-203`)
    - `UnknownRingAtLoftFindings` (`:205-223`): compute the "loft has a NotArrived entry" lookup once as `ILookup<string, string>` (loft id → not-arrived rings) and use it for both the filter and the message, removing the duplicated predicate.
    - `ConflictFindings` (`:236-250`)

    Optionally group these four in `internal static class RaceFindings`.
- **Rules to preserve exactly:**
  - Order of `ignored` additions does not matter (sorted at `:258-261`).
  - The `ReferenceEquals(c, finish)` re-entry exclusion at `:138` must still compare against the *pre-`with`* `finish` instance. Today `finish` is reassigned only *after* that loop (`:162`); keep that order.
- **Risk:** low–medium; this is the core algorithm. The safety net is `ResultRuleTests`, `OrderIndependenceTests`, `FindingTests`, the Api `ScenarioTests` (all 20 `tests/scenarios/*.json`) and `ProtocolTests`. Do it as pure moves; no logic edits in the same commit as the moves.

### Item 3. One source per small rule in Domain (medium value, very low risk)
- **Files:** `Model.cs`, `ClockCorrection.cs`, `RaceCalculator.cs` (or the files created in items 1–2).
- **Changes:**
  - **(a) Check offset.** Add a computed member to `TimerEvent`: `public TimeSpan? CheckOffset => TrueTime is { } t ? t - Clock : null;` (a property on a positional record does not change its constructor). Use it at `ClockCorrection.cs:47,55` and at `RaceCalculator.cs:363-364,381` (or their new home).
  - **(b) Speed rule.** Add `internal static class SpeedRule` with:
    - `public static decimal MetresPerMinute(decimal distanceM, decimal flightSeconds) => distanceM * 60m / flightSeconds;` and a `<summary>` citing SPEC §4.5 "multiply first, divide once" (the *why*).
    - `public static decimal Round(decimal speed) => Math.Round(speed, 2, MidpointRounding.AwayFromZero);`

    Use them at `RaceCalculator.cs:160, 161, 180`. Name `60m` as `SecondsPerMinute`.
  - **(c) Dead parameter.** Remove the `matchedRing` parameter from `Evidence` (`:286`, call at `:67`) and pass `null` inside.
  - **(d) Single scan.** In `ClockCorrection.CorrectTimer:69-70`, replace the double scan with `var idx = segChecks.FindIndex(c => c.Seq >= e.Seq); var chosen = idx >= 0 ? segChecks[idx] : segChecks[^1];`.
- **Risk:** very low. The decimal expression order must stay `d * 60m / s`; the rounding test `1240.13` in the scenarios and `ResultRuleTests` guards this.

### Item 4. Name conflict kinds and own the relevance rule in Domain (medium value, low risk)
- **Files:** `Model.cs`, `RaceCalculator.cs`, `Api/EventStore.cs`, `Api/PostgresEventStore.cs`.
- **Target shape:**
  - In `Model.cs`, add `public static class ConflictKind { public const string Timer = "timer"; public const string Race = "race"; public const string RingReplaced = "ring_replaced"; }`. These are the same values, so tests that pass literals still compile and mean the same.
  - Add to the `Conflict` record: `public bool Concerns(string raceId, IReadOnlySet<string> timerIds) => (Kind == ConflictKind.Race && RaceId == raceId) || (Kind == ConflictKind.Timer && TimerId is not null && timerIds.Contains(TimerId));`.
  - Use it in `RaceCalculator.cs:236-238` (`relevantTimers` is a `SortedSet`, which implements `IReadOnlySet`).
  - Use it in `InMemoryEventStore.GetConflictsAsync:169-170`, wrapping `timerIds` in a `HashSet<string>(timerIds, StringComparer.Ordinal)`.
  - Replace the literals in `EventKeys.ConflictFor` (`EventStore.cs:51-53`) and the message switch `RaceCalculator.cs:247`.
  - In `PostgresEventStore.cs:235`, pass the kinds as parameters (`kind = @race_kind` / `@timer_kind`, bound from `ConflictKind.Race`/`.Timer`) instead of inline literals.
- **Do not** turn `Kind` into an enum (see "Do not refactor").
- **Risk:** low. Covered by `FindingTests` (conflict cases including the unrelated timer `"ZZ"` and race `"R9"`), `OrderIndependenceTests` and `ProtocolTests.Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited`. The Postgres SQL change is not covered by an automated test; it is a pure parameterisation, so check it with item 6's manual check.

### Item 5. Thin `Program.cs` and make room for the static UI (medium value, low risk)
- **Files:** `Api/Program.cs`, `Api/ReportService.cs`, new `Api/ResultDto.cs`, new `Api/StoreInitializer.cs`.
- **Target shape:**
  - **Race list into the service.** Add `public sealed record RaceSummary(string RaceId, DateTimeOffset ReleaseAt, int Entries, int Finished);` and `ReportService.ListSummariesAsync(int limit, CancellationToken ct)`, holding the loop from `Program.cs:73-85`. The endpoint becomes `Results.Ok(await reports.ListSummariesAsync(RaceListLimit.Clamp(limit), ct))`. The snake_case policy yields `race_id`/`release_at`/`entries`/`finished`, exactly what `ProtocolTests.Races_list_and_health` reads.
  - **Name the limit constants.** `Default = 100`, `Min = 1`, `Max = 1000`, as private consts in `Program.cs` or a static class `RaceListLimit`.
  - **Not-found helper.** Extract `static IResult UnknownRace(string raceId) => Results.NotFound(new { status = "unknown_race", race_id = raceId });`, used by both race endpoints (`:94`, `:102`).
  - **Move types out.** `ResultDto` (`:108-115`) goes to `ResultDto.cs` and `StoreInitializer` (`:117-131`) to `StoreInitializer.cs`, both still `internal`.
  - **Static UI.** When wwwroot arrives, delete the JSON `app.MapGet("/", ...)` (`:32-43`) and register `app.UseDefaultFiles(); app.UseStaticFiles();` before the `Map*` calls. **This is a correctness issue.** With implicit routing, the matched `/` endpoint wins: `StaticFileMiddleware` skips any request that already has an endpoint, so `index.html` would never be served. If the endpoint list is still wanted, move it to `GET /api` (no test hits `/`).
  - Add a one-line *why* comment above the `/audit` mapping: the Domain report is the audit contract by design (SPEC §5); renaming its properties changes the API.
- **Risk:** low. Covered by `ProtocolTests` (`/races`, 404s, `/health`). Run the Api tests.

### Item 6. Api single-source helpers and named constants (low–medium value, low risk)
- **Files:** `Api/EventParser.cs`, `Api/ResultDto.cs` (after item 5), `Api/PostgresEventStore.cs`.
- **Changes:**
  - **(a) Trailing zeros.** Add `internal static class DecimalText { /// why: 1000 and 1000.0 must have one canonical form and print as JSON producers print them  public static decimal TrimTrailingZeros(decimal d) => d / 1.0000000000000000000000000000m; }`. Use it in `EventParser.Normalize` (delete it, `:199`) and `ResultDto.From` (`Program.cs:114`).
  - **(b) Wire names.** Add `internal static class WireType { public const string Race = "race", Arrival = "arrival", PowerOn = "power_on", ClockCheck = "clock_check", RingReplaced = "ring_replaced"; public static string Of(TimerEventType t) => t switch { TimerEventType.Arrival => Arrival, TimerEventType.PowerOn => PowerOn, TimerEventType.ClockCheck => ClockCheck, _ => throw new ArgumentOutOfRangeException(nameof(t)) }; }`.
    - Use the constants as the `case` labels in `EventParser.Parse:37-53`.
    - Use `WireType.Of` in `Canonical(TimerEvent)` (`:245-250`), which removes the silent `_ => "clock_check"` default.
    - Use `WireType.Race` / `RingReplaced` in `Canonical(Race)` / `Canonical(RingReplacement)`.

    Canonical JSON must stay byte-identical, because stored rows are compared by content (`body = @body`).
  - **(c) Retry constants.** In `PostgresEventStore.InitializeAsync:63,66`, name `MaxConnectAttempts = 60` and `ConnectRetryDelay = TimeSpan.FromSeconds(2)`.
  - Leave the `timer_events.type` column value (`:106`) as is; see "Do not refactor".
- **Risk:** low for (a) and (b): covered by `ProtocolTests` (lenient parsing, duplicate vs conflict) and the scenario tests. (c) touches Postgres-only code that no automated test exercises; it is a constant extraction. Prove it with `docker compose build app` (do not restart the running stack).

### Item 7. Simulator de-duplication without changing generated output (low–medium value, low risk)
- **Files:** `Simulator/Delivery.cs`, `Simulator/Verifier.cs`, `Simulator/LiveRunner.cs`, `Simulator/Program.cs`.
- **Changes:**
  - **(a) Results comparison.** Add `public static bool SameResults(IReadOnlyList<ExpectedResult> expected, IReadOnlyList<ExpectedResult> actual) => expected.SequenceEqual(actual);` to `Verifier` (record equality equals the field compare used today). Use it at `Verifier.cs:76-77` and `LiveRunner.cs:95`.
  - **(b) Delivery helpers.** Add a `static class DeliveryFaults` with:
    - `HoldBack(List<JsonObject> list, string timerId)`, the reorder in `Delivery.cs:68-69` and `:105-106`. Use `e["timer_id"]?.ToString()` in both places; it is identical for string ids.
    - `InjectDuplicates(List<JsonObject> list, Rng rng, int percent, Action? onDuplicate = null)` (`:72-78`, `:94-99`).

    The rng call sequence must be identical: same loop, same `Chance` then `Next` order.
  - **(c) Health wait.** Unify `Cli.HealthyAsync` (`Program.cs:167-180`) and `LiveRunner.WaitForHealthAsync` (`:107-126`) only if it stays simple. Otherwise just name their constants (`30` attempts and `1000` ms; log every `10` s).
- **Proof beyond the tests:** before and after the change, run the simulator CLI in the SDK container:
  - `dotnet run --project src/PigeonClub.Simulator -- generate --seed 1 --races 30 --out /tmp/a.json`
  - the same with `--chaos 5`

  The output files must be byte-identical (`cmp`).
- **Risk:** low with the byte-identity check. `EventStreamCrossCheckTests` and `GeneratorTests` cover invariants.

### Item 8. Extract methods from `Season.Next` (lower value, medium risk; optional, do last)
- **Files:** `Simulator/Season.cs` only.
- **Target shape:** private methods called in the current order:
  - `DraftEntries` (`:115-119`)
  - `LoseRings` (`:121-143`)
  - `ChooseFates` (`:145-149`)
  - `PlantRoundingTrap` (`:151-174`)
  - `FlightTimes` (`:176-183`)
  - `PlanArrivals` (`:185-230`, with `Reserve`/`Add` as methods on a small private `Timeline` class holding `phys` + `occupied`)
  - `PlanOutagesAndChecks` (`:232-268`)
  - `EmitRecords` (`:270-313`)
  - `BuildEntryTruths` (`:315-334`)
- Name the probabilities as `private const int …Pct` (for example `EnterPct = 80`, `RingLossPct = 35`, `LostBirdPct = 10`, `PreReleasePct = 30`, `ReEntryPct = 35`, `OutagePct = 25`, `DoubleOutagePct = 30`, `IdleCheckPct = 15`, `ShufflePct = 70`, `SilentTimerPct = 40`, `DuplicatePct = 8`) and keep the existing range comments.
- **Hard constraint:** the exact sequence of `rng` calls must not change. If it changes, the generated stream changes, and a live simulator resuming from its persisted `/state` index (SPEC §7) would replay a different season. It would then post different payloads under already-used `(timer_id, seq)` keys, producing mass `CONFLICTING_DUPLICATE` findings. Prove it with the byte-identical `generate` check from item 7, for seeds 1, 9 and 11 (the seeds `GeneratorTests` uses).
- **Risk:** medium, entirely from rng ordering. Skip this item if time is short.

### Do not refactor (and why)
- **`TimerEvent` stays a flat record with nullable per-type fields; do not split it into a class hierarchy.** Tests build events through `TimerEvent.Arrival/PowerOn/ClockCheck`, only three switches read `Type`, and the protocol is fixed. It would cause churn for no requirement.
- **No mirror DTO tree for `/audit`.** It would be about 6 records duplicating `Model.cs` with no consumer besides the UI. A *why* comment (item 5) is the pragmatic fix.
- **No enums for `IgnoreReason`, `FindingCode`, `Severity` or `Conflict.Kind`.**
  - With the global `JsonStringEnumConverter(SnakeCaseLower)`, `FindingCode` would serialise as `clock_regression`, breaking SPEC §5 and `ProtocolTests` (`"CONFLICTING_DUPLICATE"`).
  - Tests construct `Conflict` with string kinds.
- **Do not split `IEventStore` into smaller interfaces (ISP).** There is one consumer and two implementations, and the split would buy nothing.
- **Do not restructure `PostgresEventStore.AppendAsync`.**
  - Api tests run with `Storage=memory` (`tests/PigeonClub.Api.Tests/ApiFactory.cs`), so no automated test covers it.
  - The first-write-wins and conflict-recording logic is correct and subtle.
  - Only items 4 and 6 touch it (constants and parameters).
- **Do not change the `timer_events.type` column value.** It is never read, and changing it would mix spellings in existing `pgdata` rows.
- **No "finding rule" strategy interface or plugin registry.** Static methods per code (item 1) give the OCP benefit without ceremony.
- **Do not merge the simulator's `Speed`/`Oracle` with Domain logic.** The duplication is intentional (independent oracle, SPEC §2, §7).
- **Do not rename `ExpectedResult`,** even though it is also used for actual results. It appears in 9 places in the simulator tests, and the misleading name is cosmetic.
- **Do not split `EventParser` into parser and canonical writer.** Both change only together with the protocol.
- **Do not fix the N+1 in `GET /races`** (3 queries × up to 100 races, each loading full timer histories). Village-club scale (SPEC §3) makes it irrelevant. Item 5 only moves it.
- **Leave `RingIdentity`, `ClockCorrection` (beyond item 3d), `Rng` and `EventSender` as they are.**

---

## 5. What is already good — keep as is
- The architecture: append-only log plus one pure `RaceCalculator.Compute` behind both `/results` and `/audit`. It is order-independent by construction, and `OrderIndependenceTests` proves it.
- Domain purity: zero dependencies, no clock, no I/O; SPEC sections are cited in doc comments; records as the vocabulary.
- `RingIdentity`: union-find with a deterministic root, so it does not depend on input order.
- Idempotency through primary keys plus `ON CONFLICT DO NOTHING` (no check-then-insert). The canonical JSON makes "duplicate vs conflict" exact, and Postgres re-parses through the same `EventParser`, so there is one format.
- The lenient parser has precise 400 reasons. `TreatWarningsAsErrors` and nullable are on everywhere.
- Simulator: SplitMix64 `Rng` with an integer-only API (cross-arch determinism); an oracle computed from truth rather than the event stream; an exact integer `Speed.MetresPerMinute`; state written atomically (`LiveRunner.SaveNextRace`, tmp plus move).
- Comments explain *why* (SPEC §4.5 decimal note, cheating rewind drawn always, the unreachable branch in `AppendAsync`).
