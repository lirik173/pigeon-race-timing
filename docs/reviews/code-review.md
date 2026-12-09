## Reviewer report: brief 04, adversarial code review (read-only)

Status: written against the code before the fix rounds; what was fixed is listed in `docs/AI_WORKFLOW.md`.

**How I tested:** I copied `src/` and `tests/` to a temp copy outside the repository. I ran the API from that copy in an `sdk:10.0` container against my own `postgres:17-alpine` on a private network (port 18081) and probed it with curl. Both containers have been removed. Nothing in the repo was touched, I ran no git commands, and I did not use the live stack on :8080.

**Bottom line:** I found no input where `GET /races/{id}/results` contradicts SPEC §4 for well-formed events. I did find several inputs that turn results into HTTP 500 or 404, and one of them breaks a race permanently. All findings below are verified unless marked otherwise.

### Category 1 — wrong results against SPEC §4 / TASK
None found. I checked the following against the code and, where noted, live:
- **Clock correction:** segments counted by `seq`, the check is taken from the same segment (nearest following, else last before), and segment 0 without a check gets offset 0.
- **Rings:** a replaced ring is matched to its entry through the whole chain, an exact match wins, an ambiguous match is ignored, and the result shows the entry ring.
- **Loft filter and safety net:** behave as written.
- **Release cut-off:** strict `>` at tick precision.
- **Speed:** `d*60/s` in decimal, rounded half away from zero, sorted by the unrounded speed and then by ring.
- **Dedupe and first-write-wins:** correct in both stores.
- **Timestamps (live):** 9 fractional digits are rounded to ticks, which is harmless. Lowercase `t`/`z`, `+0300` offsets and a UTF-8 BOM are all accepted.
- **Numbers (live):** `6e4` as a distance and `1e3` as a seq are accepted.

### Category 2 — order or duplicate dependence
None beyond first-write-wins, which SPEC makes order-dependent on purpose. The rest of the computation (dedupe, ring matching, sorting) gives the same answer whatever the event order.

### Category 3 — storage (robustness)

1. **[robustness, verified] One bad timer event permanently breaks every race of that timer, and `/races`.**
   - Input: an arrival from L9 (seq 1, clock `08:00Z`), then `clock_check` L9 seq 2 with clock `08:30Z` and `true_time` `0001-01-01T00:00:00Z`.
   - Results went from 200 `[A 1000]` to **500**, and `/audit` also returns 500.
   - Cause: `Event.Clock + o` overflows in `ClockCorrection.cs:10` and is not caught. The timer's whole history is loaded for every race, and first-write-wins means a corrected re-send is never applied, so the 500 is permanent.
   - Fix: compute true time with a checked add and treat an out-of-range result as unknown time plus a finding. Also reject at ingestion any `true_time`/`clock` pair whose offset is wildly implausible.

2. **[robustness, verified] An absurd distance breaks the race and the whole `/races` list.**
   - Input: `distances_m: {"L2": 79228162514264337593543950335}` plus any arrival for that loft.
   - `/races/RV-2/results` returns **500**, and `GET /races` returns **500** for every race.
   - Cause: `dist * 60m` overflows at `RaceCalculator.cs:160`, and `/races` computes every report (`Program.cs:77`), so one bad race takes the list down.
   - Fix: reject distances above a sane bound (say 2e7 m) in `EventParser.Number`, or catch `OverflowException` and treat that loft as having no distance. Also wrap each report in `/races` in its own try/catch.

3. **[robustness, verified] A NUL character or a lone surrogate in a string field returns 500 instead of 400.**
   - Input: an arrival with `ring: "A\u0000"` gets **500** from the Postgres store, because jsonb and text columns reject NUL.
   - Input: `ring: "\ud800"` gets **500**, because `GetString()` throws `InvalidOperationException` in `EventParser.RequiredId` (`EventParser.cs:126`) and only `JsonException` / `EventFormatException` are caught (`Program.cs:58-65`).
   - TASK says senders retry after an error, so these events are retried forever.
   - Fix: in `RequiredId`/`RequiredString`, catch the exception and reject strings containing `\0` with a 400.

4. **[robustness, verified] One unparseable distance rejects the whole race.**
   - Input: `distances_m: {"L1": 60000, "L2": null}` gets **400**, so the race is never stored and `/results` returns 404 for every bird, including L1's.
   - SPEC §4.5 says a missing distance should mean only that loft's birds are omitted, with a finding.
   - Cause: `EventParser.cs:91-94`. A null `ring`/`loft_id` in one entry has the same all-or-nothing effect.
   - Fix: store a null or non-numeric distance as missing so §4.5 handles it, instead of rejecting the race.

5. **[robustness, verified] Race ids containing `/` cannot be queried.**
   - Input: a race with `race_id: "RV/3"` is accepted (200). `GET /races/RV%2F3/results` returns **404** and echoes `race_id: "RV%2F3"`, because ASP.NET routing does not decode `%2F`.
   - Location: `Program.cs:90,98`.
   - Fix: `Uri.UnescapeDataString(raceId)` in the handlers, or a catch-all route.

6. **[robustness, unverified risk] An arrival with `race_id: null` or `""` gets 400.**
   - `EventParser.cs:42` requires it.
   - A timer recording a visit outside any race (TASK says it records every entry into the loft) could plausibly send null. If the examiner treats non-2xx as a failure, or retries 4xx, this hurts. The event would never count towards a result either way.
   - Fix: accept a null or missing `race_id` on arrivals and store it as "no race".

7. **No problem found:**
   - **Concurrency (verified):** 64 parallel identical POSTs gave exactly 1 accepted and 63 duplicate. 40 parallel conflicting POSTs gave 1 accepted, 39 duplicate and 39 `event_conflicts` rows.
   - **DB restart (verified):** one 500 while Postgres was down, then 200s, and all events after the outage were stored.
   - **Schema bootstrap:** `IF NOT EXISTS` plus a 60×2 s retry loop is fine. Its exception-filter precedence is correct.
   - **Non-snapshot reads:** the three separate reads in a GET can see slightly different states. This is harmless.

### Category 4 — tests
8. **[hygiene, verified] The Postgres store has no tests at all.** Grepping `tests/` for `Postgres|Npgsql|Testcontainers` finds nothing, so every API test and the 64-way concurrency test run against `InMemoryEventStore` with a global lock. The real ingestion path (ON CONFLICT, jsonb `body = @body` equality, `event_conflicts`) is only exercised by my manual run. Fix: a Testcontainers test, or a compose-based script running `ProtocolTests` against Postgres.

9. **[hygiene, verified by inspection] `ScenarioTests` cannot catch missing rounding or rejected events.**
   - `ScenarioTests.cs:85` normalises both sides with `GetDecimal().ToString("0.00")`, so an API that returned unrounded speeds (e.g. 1240.125) would still pass.
   - `ScenarioTests.cs:54` accepts any status below 500, so a scenario event wrongly rejected with 400 goes unnoticed unless it changes an expected race.
   - Fix: compare the decimal exactly, and require 2xx for every event.

I saw no test that encodes a bug as expected behaviour. The amb-* expectations follow SPEC choices.

### Category 5 — where SPEC may disagree with the examiner
10. **[wrong-result risk, verified behaviour] The loft filter drops a whole loft when timer ids only partly follow loft ids.**
   - Input: lofts L1 and L2. Timers `L1` and `T2` (L2's timer under another name).
   - Result: `[A 1000]` only. B is dropped as `foreign_loft` because one match (`L1`) switches the filter on for the whole race.
   - The same happens with numeric lofts and timers whose numbers mean different things.
   - Location: `RaceCalculator.cs:56,101`.
   - Fix: apply the filter per loft — only for lofts whose id appears as some timer id in the race.

11. **[spec, unverified] The fallback to an earlier check is wrong if the judge sets the clock.** If a judge corrects the clock at a check and no later check follows, arrivals after the check get the old offset and are off by that amount. SPEC states this assumption (§4.1), but TASK's verb for what the judge does to the clock (checks it against the correct time) can also be read as "adjusts".

12. **[spec, unverified] A late `power_on` gives a temporary wrong result.** Until a delayed `power_on` arrives, a check from the reset segment is applied to arrivals from before the outage, so the provisional result is wrong. It corrects itself once all events arrive, and SEQ_GAP flags it. It only matters if results are read mid-stream.

Files reviewed: `src/PigeonClub.Domain/*.cs`, `src/PigeonClub.Api/{EventParser,EventStore,PostgresEventStore,ReportService,Program}.cs`, `tests/PigeonClub.Api.Tests/*.cs`, `tests/PigeonClub.Domain.Tests/{ResultRuleTests,ClockCorrectionRuleTests,OrderIndependenceTests}.cs`.
