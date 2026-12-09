# Final pre-publication review

**Verdict: FIX FIRST.** There is one blocker. It is a small fix, but without it a crafted stream of events crashes the whole API process. Everything else is should-fix or nit.

How this was checked: I read all of `src/` and `tests/`, `AGENTS.md` and `docs/SPEC.md`. I ran the three test projects in `sdk:10.0` on a copy of the tree, and all passed: Domain 70/70, Api 72/72, Simulator 44/44. I ran throwaway probe tests on that copy (findings 1–3). I ran one probe against a throwaway `postgres:17-alpine` container, not the compose stack (finding 4).

## Findings

### 1. blocker: a long `ring_replaced` chain overflows the stack and kills the process (SPEC §4.0)
- **Where:** `src/PigeonClub.Domain/RingIdentity.cs:20-35` (`Root` is recursive) and `:39-58` (`Union` picks the ordinal-smaller root, with no union by rank or size).
- **Evidence:** Send the edges `(R0100000→R0099999), (R0099999→R0099998), …, (R0000001→R0000000)` in that order. Each union is O(1), so no path compression ever runs, and the parent chain becomes 100 000 deep. Then send a race whose entry is `R0100000` and an arrival with ring `R0000000`. `EntriesOfBird` calls `SameBird` → `Root("R0100000")` and recurses 100 000 deep.
- **Probe:** `Probe_long_ring_chain(n)`. It passes for n = 1 000 and n = 10 000. At n = 100 000 the test host aborted with "Test host process crashed : Stack overflow".
- **Impact:** In the API this is not a 5xx but a process crash, which no exception handler can catch. After a restart, the next read of that race crashes the process again. `GET /races` computes every listed race, so it crashes too, and the UI dies with it. This breaks the SPEC §4.0 rule that "one absurd event must not turn a race into a permanent 5xx". Here it takes about 100k cheap POSTs.
- **Smallest fix:**
  - Make `Root` iterative: one loop walks up to the root, a second loop compresses the path. Optionally add union by size.
  - Add a Domain test with a 100k chain built in the adversarial order above.

### 2. should-fix: the pending guard keeps a bird pending forever although the available information already settles it (SPEC §4.4 gap)
- **Where:** `src/PigeonClub.Domain/RaceCalculator.cs:317-330` (`IsProvablyIrrelevant`). It returns `false` for any unknown-time candidate on a timer other than the finish's timer. This follows the letter of SPEC §4.4 ("same timer as the finish"), but not its intent ("provably irrelevant").
- **Case (proved by probe):**
  - Entry `A@L1`. No timer is named `L1`, so arrivals at any timer count.
  - Events: `power_on TX#1`, `arrival TX#2 A` (segment 1, never checked), `power_on TX#3`, `clock_check TX#4` (clock `reset+1min`, true time `05:31`), `arrival TY#1 A 07:00`.
  - The `power_on` at `TX#3` has known true time 05:30 ≤ release, so `TX#2` is provably before release.
  - Expected: A ranked by its arrival at `TY#1` (07:00). Actual: `pending_clock`, omitted forever.
  - The mirror case is not handled either: an unknown candidate on another timer whose lower-seq known event is already later than the finish is provably a re-entry.
- **Why it matters:** This is exactly the mode the hidden scenario is likely to use, because timer ids like `TMR-A` are not loft ids, so the home timer is unknown.
- **Smallest fix:** Make the rule timer-agnostic:
  - Drop the same-timer requirement for clause (b): a known event on the unknown candidate's own timer, with higher seq and true time ≤ release, makes it irrelevant.
  - Add the symmetric clause: a known event on that timer with lower seq and true time ≥ the finish's true time also makes it irrelevant.
  - Update SPEC §4.4 to match. The existing tests still hold.

### 3. should-fix: an entry whose only unknown arrival is provably before release is reported `pending_clock`, not `not_arrived`
- **Where:** `RaceCalculator.cs:242-246`. When `finish is null`, any pending candidate gives `PendingClock` without applying the §4.4 guard.
- **Evidence (probe):** `power_on L1#1`, `arrival L1#2 A`, `power_on L1#3`, `clock_check L1#4` with true time 05:31. Seq 2 is provably before release, yet the audit says `pending_clock` forever. Results are not affected; the audit status is wrong.
- **Smallest fix:** Before choosing `PendingClock`, filter `pendingList` through the same irrelevance test, using release as the bound.

### 4. should-fix: a long id makes `POST /events` return 500 (SPEC §3: invalid input is a 400)
- **Where:** `src/PigeonClub.Api/EventParser.cs:167-187` (`RequiredId` has no length limit) and the B-tree keys in `PostgresEventStore.cs:18-54`.
- **Evidence:** I inserted a 3 200-character `timer_id` into the same primary key in a throwaway `postgres:17-alpine`. Postgres answered: `ERROR: index row size 3224 exceeds btree version 4 maximum 2704 for index "timer_events_pkey"` (SQLSTATE 54000). `StoreUnavailable` maps only transient or shutdown errors to 503, so the client gets a bare 500. A sender that retries on 5xx, as our simulator does, retries forever.
  - The same failure applies to `race_id` (the race PK and `timer_events_race_id`), both rings of `ring_replaced`, and `event_conflicts_once.key`.
- **Smallest fix:** In `RequiredId`, reject ids longer than a named limit (for example `MaxIdLength = 256`) with an `EventFormatException`, and add one `RobustnessTests` case. The in-memory store hides this failure, so no current test can catch it.

### 5. should-fix: the audit page hides the arrival that blocks a pending bird
- **Where:** `src/PigeonClub.Api/wwwroot/index.html:225-226`.
- **Evidence:** For `pending_clock` with a provisional finish (the revision-2 case), `ev = e.finish` is shown, and `extra` lists only `e.pending.slice(1)`. So with one unknown arrival, the arrival that causes the pending status is never shown. With several, the first one is dropped.
- **Smallest fix:** When `e.finish` is set, list all of `e.pending`. Use `slice(1)` only when `ev` is `e.pending[0]`.

### 6. should-fix: the scenario tests pass when the scenarios cannot be found
- **Where:** `tests/PigeonClub.Api.Tests/ScenarioTests.cs:10,22-25,38-41` (passes "vacuously"), `ScenarioCompositionTests.cs:20-23,68-71` (returns early).
- **Evidence:** If the working directory or layout changes (another CI image, a copied test dll), the main black-box suite turns green without running a single scenario. A test that cannot fail does not protect anything.
- **Smallest fix:** `Assert.NotNull(FindScenarioDir())` and assert that at least one file exists. Also merge the two copies of `FindScenarioDir` (`ScenarioTests.cs:82-99` and `ScenarioCompositionTests.cs:175-187`, which already differ: only one stops at `AGENTS.md`) into one helper.

### 7. should-fix: leftovers that must not be published (Ukrainian text, quotes of the task, references into `docs/TASK.md`)
- **Ukrainian text and quotes of the task:**
  - `src/PigeonClub.Api/WireType.cs:5` and `src/PigeonClub.Simulator/Delivery.cs:5` contain the Ukrainian name of the task's protocol section.
  - `tests/PigeonClub.Api.Tests/ProtocolTests.cs:6` contains the same section name.
  - `tests/PigeonClub.Domain.Tests/OrderIndependenceTests.cs:7` contains the Ukrainian name of the task's facts section.
  - `src/PigeonClub.Simulator/EventSender.cs:13` quotes a sentence of the task verbatim, in Ukrainian.
- **References to the content of `TASK.md`, which is now only a notice:**
  - `src/PigeonClub.Api/ResultDto.cs:6`
  - `tests/PigeonClub.Simulator.Tests/EventStreamCrossCheckTests.cs:8`
  - `AGENTS.md:3` ("what the customer asked")
  - `docs/SPEC.md:3` ("The task statement is in docs/TASK.md") and `:138`
  - `tests/scenarios/README.md:1,3,20`
- **Smallest fix:**
  - Replace the references with "SPEC §3", "SPEC §4.5" and so on, and drop the quote.
  - In `AGENTS.md` and `SPEC.md`, say that the original is not published and that SPEC is the contract.
- **Not a leak, for the record:**
  - `docs/TASK.original.local.md` is excluded only through `.git/info/exclude`, so a `git push` is safe. A zip or copy of the folder would include it.
  - The local folder name contains the name of the company that set the task. Do not reuse it as the public repository name.

### 8. should-fix: `BuildEntryReports` does five things, which breaks AGENTS.md §8 ("one reason to change", small functions)
- **Where:** `RaceCalculator.cs:204-285`. In 80 lines it:
  - chooses the finish (§4.4);
  - classifies re-entries;
  - applies the pending guard;
  - computes the speed and the overflow fallback (§4.0, §4.5);
  - emits two findings inline (`VALUE_OUT_OF_RANGE` and `IMPLAUSIBLE_SPEED`).
- It also mutates two lists passed in as output parameters (`ignored` and `findings`) and returns a 3-tuple. The inline findings break the "one method per finding code" pattern that `TimerIntegrityFindings` and `RaceFindings` set up.
- **Smallest fix:**
  - Extract `Finish(candidates)`, `IsFinal(finish, pending, …)` and `EntryStatusFor(…)`.
  - Move the two findings into `RaceFindings`.
  - Return the ignored re-entries instead of appending them to a list the caller passed in.

### 9. should-fix (SPEC gap): with no home timer, an arrival at a timer known to belong to another loft still counts
- **Where:** `RaceCalculator.cs:173`.
- **Evidence:**
  - Entries `A@L1` and `B@L2`. A timer is named `L2`; no timer is named `L1`.
  - A drops in at timer `L2` at 06:40, then reaches home at some other timer at 07:00.
  - A is ranked by 06:40. That timer is provably B's loft (SPEC §4.3's own identification rule), so this is a foreign visit.
- The code follows SPEC §4.3 literally, so this is a SPEC ambiguity, not a code bug.
- **Smallest fix:** For an entry with no home timer, treat arrivals at a timer whose id equals another entry's `loft_id` as `foreign_loft`. Update SPEC §4.3.

### 10. nit: test names promise more than the tests assert
- `tests/PigeonClub.Domain.Tests/ResultRuleTests.cs:263` (`…finish_is_earliest_true_time_not_lowest_seq_or_input_order`): the earliest true time is also the lowest seq (seq 1), and the input order is never varied. The test cannot tell the two rules apart. Use two timers with no home timer, where the higher-seq arrival is earlier.
- `ResultRuleTests.cs:206,216` (`…safety_net_disables_loft_filter…`) still use revision-1 wording. There is no race-wide filter any more.
- `tests/PigeonClub.Api.Tests/ProtocolTests.cs:117`: `seq = 2.0` in a C# anonymous object is serialised as `2`, so the decimal-seq path (`EventParser.cs:203`) is never exercised. Send the raw JSON `"seq":2.0` instead.

### 11. nit: comments and dead details
- `EventParser.cs:24` says that a missing race id is allowed by "SPEC §3". §3 does not say this; the decision is in `docs/ASSUMPTIONS.md`.
- `PostgresEventStore.cs:110` stores `type` as the C# enum name (`Arrival`), while the body uses the wire name (`arrival`), and the column is never read. Either drop the column or store `WireType.Of(...)`.
- `PostgresEventStore.cs:145`: the "Cannot happen" branch is dead defensive code.
- `Season.cs:64-65` keeps an rng draw only "so honest streams keep their bytes". This is legacy behaviour kept alive in an unpublished generator.
- `Rng.Create(seed, -1, 0)`, `(seed, k, 1)` (`Season.cs:181,205`) and `(seed, -2, 7)` (`Delivery.cs:112`) use unnamed stream ids, while `ForeignVisitStream` and `CheatStream` are named.

### 12. nit: inconsistent modelling and some repeated or extra work
- `Model.cs` uses an enum for `EntryStatus` but string-constant classes for `IgnoreReason`, `Severity`, `FindingCode` and `ConflictKind`.
- `TimerIntegrityFindings.For` limits regressions to the race window, but `OutOfRangeTimes` and `SeqGap` scan the whole history. For every loft-named timer, an old gap is repeated in every race's audit (`TimerIntegrityFindings.cs:34-35`).
- `ReportService.ListSummariesAsync` runs the full `Compute` for up to 1000 races, with 3 queries each, and loads every `ring_replacements` row each time. This is fine at village scale; worth one line in ARCHITECTURE.

## Readability: the 5 worst places to find a SPEC rule by name
1. **§4.4 finish and pending guard, §4.5 speed, two findings:** all inside `RaceCalculator.BuildEntryReports` (see finding 8). The guard itself is well named (`IsProvablyIrrelevant`), but you only reach it by reading the loop.
2. **§4.3 home loft:** a one-line `if` inside `ClassifyArrivals`, a method with 6 parameters that fills a record of five lists (`ArrivalClassification`). The rule's data dependency is documented only on `IEventStore.GetTimerEventsForRaceAsync` and the `Compute` parameter.
3. **§5 findings in three places:** `TimerIntegrityFindings`, `RaceFindings`, and inline in `RaceCalculator`. A reader who searches for `IMPLAUSIBLE_SPEED` lands in the middle of the speed code.
4. **§4.0 totality spread over four places:** `CorrectedEvent.Shift`, `SpeedRule.TryMetresPerMinute`, `TimerIntegrityFindings.OutOfRangeTimes`, and an inline finding. None of the names says "§4.0".
5. **§4.1 `ClockCorrection.CorrectTimer`:** three loops in one method (assign segments, index checks, pick offsets). Three named helpers would map one-to-one onto the three sentences of §4.1.

## Checked and found correct
- **§4.1:** Segment numbering counts the `power_on` into its own segment. Segment 0 always has offset 0. A disagreeing segment-0 check only raises `PRE_OUTAGE_DEVIATION`. The nearest check with seq ≥ the event's seq is used, with fallback to the last earlier check. A check from another segment is never used.
- **§4.4 guard clauses (a) and (b)** on the finish's own timer are sound, given that true time grows with seq. The guard is complete for that timer: no case published a wrong finish.
- **Order and duplicate independence:** `Dedupe`, union-find with an order-independent root choice, and sorted outputs. The 300-permutation property test passes.
- **§4.3 per entry:** the Postgres and in-memory stores both load timers named after lofts even when those timers have no arrivals for the race.
- **§4.5:** the speed is computed by multiplying first and dividing once, with midpoint rounding away from zero. Sorting uses the unrounded speed, with ordinal ties by ring.
- **§4.0 for times and distances:** overflow of dates and decimals is handled. NUL characters and lone surrogates are answered with 400. Numbers too large are answered with 400.
- **Re-parsing stored jsonb** yields the same events, and stored events are never dropped.
- **Ingestion:** idempotent and first-write-wins in both stores. A conflicting re-send is recorded and answered 2xx.
- **Clean categories:**
  - No TODOs and no secrets beyond the documented local compose password.
  - No absolute local paths or user names in tracked files; `docs/reviews/code-review.md` is now clean.
  - Domain has no outward dependencies.
  - Endpoints are thin.
  - Magic numbers in Domain and Api are named.
