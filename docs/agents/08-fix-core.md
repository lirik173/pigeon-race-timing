# Brief 08 — fix round for Domain + Api (after four reviews)

Role: `core-fix`. Owns `src/PigeonClub.Domain`, `src/PigeonClub.Api` (not `wwwroot/`), their two test projects and
`tests/scenarios`. Read `AGENTS.md` (§8 quality bar), `docs/SPEC.md` **in full again — §3, §4.0, §4.1, §4.3, §4.4, §5
changed (look for "revision 2")**, then `docs/reviews/code-review.md`, `docs/reviews/redteam-report.md`,
`docs/reviews/architecture-review.md`.

Work in this order; run both test projects after every step; never mix a behaviour change with a refactoring.

## Step 1 — behaviour (test first: write the failing test, then fix)
1. SPEC §4.3 rev 2: home-loft decision per entry ("a timer with id == entry.loft_id exists in the store").
   The store/ReportService must supply what Domain needs to decide this without Domain doing I/O.
   Tests: lofts L1,L2 with timers `L1` and `T2` → both birds ranked; foreign visit before home with matching ids →
   home arrival wins; an unrelated un-entered bird's timer does not affect others.
2. SPEC §4.4 rev 2 pending guard. Tests: first post-release entry in an unchecked segment + re-entry in a checked
   one → `pending_clock`, not ranked; same but the `power_on` opening the finish's segment is ≤ release → ranked;
   after the missing check arrives → ranked by the true first entry.
3. SPEC §4.1 rev 2: segment 0 offset is always 0; deviating check → finding only. Update
   `tests/scenarios/amb-05-*.json` expected to the alternative its own README lists (1250.00) and note in
   `tests/scenarios/README.md` that the orchestrator overrode the adversary's low-confidence choice and why.
4. SPEC §4.0 totality (code-review #1, #2; redteam P1): no input may make `/results`, `/audit` or `/races` 5xx.
   Add a property-style test feeding extreme timestamps/distances/seqs. Add finding code `VALUE_OUT_OF_RANGE`.
5. Ingestion (code-review #3–#6, redteam P2, P3, P5): NUL / lone surrogate → 400 not 500; a null or non-numeric
   value inside `distances_m` → race accepted, that loft has no distance (§4.5); `arrival` with null/absent/empty
   `race_id` → accepted and stored, never counts for any race; race ids with `/` retrievable
   (`GET /races/{**raceId}`-style or unescape — keep `/results` and `/audit` suffix routing correct, test `RV/3`);
   DB unavailable → `503` + `Retry-After`, not a bare 500. Keep rejecting an entry without `ring`/`loft_id` (400).
6. `SEQ_GAP` severity `info` (SPEC §5).
7. Test harness honesty (code-review #9): `ScenarioTests` must require 2xx for every event and compare speeds
   exactly as JSON numbers with two-decimal meaning (1240.125 must fail; 1000 vs 1000.00 is equal).

## Step 2 — refactoring (pure moves, tests unchanged in meaning)
Execute items 1–6 of `docs/reviews/architecture-review.md` §4 as written there, honouring its ground rules and its
"Do not refactor" list. If the integration agent already moved `GET /` to static files, keep that. Skip an item
rather than half-do it; say which you skipped.

## Verify
Domain and Api tests green in the SDK container; `docker compose build app` succeeds. Do NOT start/stop the compose
stack (the orchestrator runs e2e afterwards). Report per AGENTS.md §9, listing every behaviour change with the test
that pins it, and anything in the three reviews you deliberately did not address and why.

## Addendum (from the integration agent's report)
- On the live volume `GET /races` 500s because of red-team events with extreme clocks — this is Step 1 item 4;
  after your fix a single poisoned race must never break the list.
- `loft_filter_applied` (per race) no longer exists under §4.3 rev 2. Replace it in the audit with a per-entry
  `home_timer_known` boolean and make the minimal matching edit in `src/PigeonClub.Api/wwwroot/index.html`
  (you may touch that file for field renames and for showing new statuses/finding codes only).
- `dotnet format` reports whitespace findings in `PostgresEventStore.cs` and `OrderIndependenceTests.cs`: fix them
  (`dotnet format whitespace` on your two src and two test projects) as the very last step.
