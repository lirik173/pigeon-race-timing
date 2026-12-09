# Architecture

The contract is `docs/SPEC.md`. This document shows the same thing as diagrams, trust boundaries and invariants. Decisions are explained in `docs/adr/`.

## 1. Components

```mermaid
flowchart LR
  subgraph senders["Senders"]
    timers["Loft timers / simulator"]
    club["Club and owners: race, ring_replaced"]
  end

  subgraph api["PigeonClub.Api"]
    post["POST /events"]
    parser["EventParser: format, canonical JSON"]
    store["IEventStore"]
    reports["ReportService"]
    results["GET /races/{race_id}/results"]
    audit["GET /races/{race_id}/audit"]
    page["GET / : audit page"]
  end

  db[("PostgreSQL: event log, append-only")]

  subgraph domain["PigeonClub.Domain: no dependencies"]
    calc["RaceCalculator.Compute: pure function"]
  end

  timers --> post
  club --> post
  post --> parser --> store
  store -- "INSERT ON CONFLICT DO NOTHING" --> db
  results --> reports
  audit --> reports
  page -- "fetch JSON" --> audit
  reports -- "reads events" --> store
  reports -- "calls" --> calc
  api -. "depends on" .-> domain
```

Dependency direction: `Api → Domain`. Domain references nothing (`PigeonClub.Domain.csproj` has no
references) and knows nothing about HTTP, JSON, SQL or the clock. `IEventStore` belongs to Api, with two
implementations (`PostgresEventStore` for compose, `InMemoryEventStore` for tests); its consumers are the endpoints in
`Program.cs` (`POST /events`, `GET /health`), `ReportService` (reads) and `StoreInitializer` (schema at start-up). The
simulator references neither Domain nor Api; it talks to the application only over HTTP.

## 2. Flows

### (a) Receiving an event, a retry and a conflicting retry

```mermaid
sequenceDiagram
  participant T as Timer
  participant A as POST /events
  participant P as EventParser
  participant D as PostgreSQL
  T->>A: arrival timer_id T1, seq 5
  A->>P: parse
  alt not JSON, unknown type, required field missing, number too large
    A-->>T: 400 with reason
  else event is valid
    A->>D: INSERT by key (T1, 5) ON CONFLICT DO NOTHING
    alt key is new
      A-->>T: 200 accepted
    else key exists, same content (retry after timeout)
      A-->>T: 200 duplicate
    else key exists, different content
      A->>D: record in event_conflicts
      A-->>T: 200 duplicate, new version not applied
    end
  end
```

Keys: timer events `(timer_id, seq)`, `race` `race_id`, `ring_replaced` `(old_ring, new_ring)` (SPEC §3).
If the response is not `2xx`, the sender retries; the retry is safe because receiving is idempotent. If PostgreSQL is
down or restarting, a request whose store call fails is answered `503` with `Retry-After: 2` instead of `500`
(`StoreUnavailable.cs`); `GET /health` reports the same state as `503 {"status":"db_unavailable"}`.

### (b) Reading results

```mermaid
sequenceDiagram
  participant C as Client or page
  participant A as GET results
  participant R as ReportService
  participant S as IEventStore
  participant X as RaceCalculator
  C->>A: GET /races/R1/results
  A->>R: report for R1
  R->>S: race event R1
  alt no such race
    A-->>C: 404 unknown_race
  else race exists
    R->>S: timer events, ring replacements, conflicts
    R->>X: Compute(race, events, replacements, conflicts)
    X-->>R: RaceReport (the same one audit returns)
    A-->>C: 200 array of ring and speed_m_per_min, fastest first
  end
```

### (c) Power outage: arrivals wait for a check

```mermaid
sequenceDiagram
  participant T as Timer L1
  participant A as Application
  participant C as Client
  T->>A: power_on seq 10, clock 2000-01-01T00:00:00Z
  T->>A: arrival seq 11, clock 2000-01-01T01:05:00Z
  C->>A: GET results
  A-->>C: bird is absent
  Note over A: audit - status pending_clock, finding UNCHECKED_SEGMENT
  T->>A: clock_check seq 12, clock 2000-01-01T03:00:00Z, true_time 2026-06-01T10:00:00Z
  Note over A: segment 1 offset = true_time minus clock, true arrival time 08:05:00Z
  C->>A: GET results
  A-->>C: bird with 1250.00 (81250 m in 3900 s)
```

Arrival order does not matter: if `clock_check` had arrived first, the response after all three events had arrived
would be the same (the segment is determined by `seq`, not by arrival order).

### (d) Verification: simulator against the application

```mermaid
sequenceDiagram
  participant G as World generator
  participant O as Simulator oracle
  participant H as Chaos layer
  participant V as verify
  participant A as Application
  G->>G: truth: who flew, true moments, outages, ring replacements
  G->>O: expected results straight from the truth
  G->>H: protocol events that timers, the club and owners would send
  H->>V: shuffled, duplicated, a delayed timer
  loop each event
    V->>A: POST /events, retry on error
  end
  V->>A: GET results for each race
  V->>O: compare with expected
  Note over V: code 0 - match, 1 - mismatch or rejected event, 2 - application unreachable
```

## 3. Trust boundaries

| Boundary | What crosses it | Why we trust it | Why we do NOT trust it | How it is enforced | Where it is checked |
|---|---|---|---|---|---|
| Timer → API | HTTP request bytes with JSON | Nothing except the protocol format | Arbitrary sizes, values, encodings; duplicates; the sender retries non-`2xx` forever. Nothing authenticates the timer; this is a limitation | Liberal but precise parsing: `400` with a reason for bad input; numbers too large, NUL characters and invalid Unicode give `400`; idempotent receiving; out-of-range values during computation give an unknown time and a finding (SPEC §3, §4.0) | `ProtocolTests` (`Garbage_is_400_with_reason`, `Liberal_inputs_are_accepted`, `Concurrent_duplicate_posts_never_fail`); `RobustnessTests` (`Nul_or_lone_surrogate_in_a_stored_string_is_400_not_500`, `Rule_4_0_poisoned_timer_and_absurd_distance_never_make_results_audit_or_races_5xx`); `TotalityTests`; `docs/reviews/redteam-report.md` |
| Judge → `clock_check.true_time` | The correct time for a segment | The only source of true time after an outage | A forged check (for example, from the timer itself after an invented `power_on`) will shift all arrivals of the segment; the protocol cannot tell it from a real one | A check affects only its own segment; segment 0 is not corrected; contradictory checks give `CHECK_MISMATCH`, `PRE_OUTAGE_DEVIATION`. A forgery with consistent values cannot be caught (ADR 0005) | `ClockCorrectionRuleTests` (`Rule_4_1_check_from_another_segment_is_not_used`, `Rule_4_1_segment0_offset_is_always_zero_even_with_a_deviating_check`), `FindingTests` (`Finding_CHECK_MISMATCH_…`, `Finding_PRE_OUTAGE_DEVIATION_…`) |
| Club → `race` event | Entries, distances, `release_at` | The club owns the race rules | A repeated event with different content | The first version wins; the conflict is recorded and shown as `CONFLICTING_DUPLICATE` | `ProtocolTests.Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited` |
| Owner → `ring_replaced` | The link between the old and the new ring | Only the owner knows about the replacement | May arrive late or never; may create an ambiguity | Components with no order in time; an ambiguity means the arrival is ignored with a finding; an unregistered replacement gives the hint `UNKNOWN_RING_AT_LOFT` | `ResultRuleTests` (`Rule_4_2_…`), `ProtocolTests.Late_ring_replacement_changes_results_retroactively` |
| API → PostgreSQL | SQL queries | The database is the only store | Values from the network | Only parameterised SQL (Npgsql `@parameters`); deduplication is done by unique keys, not by "check, then insert"; an outage gives `503` + `Retry-After` | No automated test against PostgreSQL except `scripts/e2e.sh` (real stack); manual check in `docs/reviews/code-review.md` (parallel POSTs). The `503` mapping is tested with a failing store: `RobustnessTests.Db_unavailable_is_503_with_retry_after_not_a_bare_500` |
| Event values → HTML page | Rings, ids, finding messages | — | Any string from the network | The page inserts data only as text (`textContent`), with no external scripts | `UiTests.Root_serves_the_dependency_free_audit_page` (no external scripts, links or `https://` URLs); no test checks insertion as text (code reading only: `index.html` builds the DOM through `textContent`) |
| Simulator and oracle ↔ application | Protocol events, `/results` responses | — | The oracle must not repeat the application's mistakes | The simulator does not reference Domain; the expected values are derived from the world's truth (SPEC §2, §7) | `PigeonClub.Simulator.csproj` with no project references (not enforced by a test); `OracleHandCheckedTests`; `scripts/e2e.sh` |
| AI agents ↔ repository | File changes | Agents work from a brief | An agent may step outside its role or report something unverified | Each role owns its own paths; agents do not commit; the orchestrator re-runs the tests itself before committing (`AGENTS.md` §2, §3, §9) | `docs/AI_WORKFLOW.md`; commit history |

## 4. Invariants

1. The event log is append-only: no stored event is updated or deleted (SPEC §3). No unit test; the store code has
   no `UPDATE` or `DELETE`, and `scripts/e2e.sh` checks that responses do not change after `down`/`up`.
2. A result is a pure function of the set of stored events: any permutation and duplication of events gives the same
   response (SPEC §3). `OrderIndependenceTests.Any_permutation_and_duplication_gives_identical_report`,
   `ClockCorrectionRuleTests.Rule_4_1_order_is_by_seq_not_by_input_order`, `verify --chaos` in `scripts/e2e.sh`.
3. A `2xx` response to `POST /events` means the event has been durably stored or was already stored (SPEC §3).
   `ProtocolTests.Accepted_then_duplicate_is_still_2xx`, `ProtocolTests.Concurrent_duplicate_posts_never_fail`
   (in-memory store); for PostgreSQL, `scripts/e2e.sh`.
4. A stored event never changes: the first version wins, a retry with different content is recorded as a conflict
   (SPEC §3, §5). `ProtocolTests.Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited`,
   `FindingTests.Finding_CONFLICTING_DUPLICATE_for_timer_of_this_race_and_for_the_race_itself`.
5. No accepted input can make `/results`, `/audit` or `/races` respond with `5xx` (SPEC §4.0); a database outage is
   `503`, not a computation error.
   `TotalityTests.Rule_4_0_compute_is_total_over_extreme_timestamps_distances_and_seqs` (and the other
   `TotalityTests.Rule_4_0_…`),
   `RobustnessTests.Rule_4_0_poisoned_timer_and_absurd_distance_never_make_results_audit_or_races_5xx` (in-memory
   store). The inputs are chosen cases, not an exhaustive proof.
6. A bird is published only when its finish time is known and no candidate with an unknown time can still be its real
   first entry (SPEC §4.1, §4.4).
   `ClockCorrectionRuleTests.Rule_4_1_power_on_starts_new_segment_and_arrival_is_pending_until_a_check_arrives`,
   `ResultRuleTests.Rule_4_4_pending_guard_…` (unchecked first entry with a checked re-entry stays pending; the guard
   releases when the `power_on` opening the finish segment is at or before release, when the check arrives, and for a
   higher-`seq` unknown candidate; on another timer it releases when that timer proves the unknown arrival pre-release
   or later than the finish, and keeps the bird pending when it proves neither; with no finish, provably pre-release
   unknown arrivals mean `not_arrived`),
   `amb-03-unchecked-segment.json`.
7. The finish is strictly after `release_at` (SPEC §4.4).
   `ResultRuleTests.Rule_4_4_arrivals_at_or_before_release_are_ignored_and_first_after_release_wins`,
   `amb-04-arrival-at-release-instant.json`.
8. Speed is computed in `decimal` as `d × 60 / s` and rounded once; sorting is by unrounded
   speed (SPEC §4.5).
   `ResultRuleTests.Rule_4_5_multiply_first_then_divide_once_exact_midpoint_1240_125_rounds_to_1240_13`,
   `ResultRuleTests.Rule_4_5_rounding_is_midpoint_away_from_zero`, `ResultRuleTests.Rule_4_5_sort_uses_unrounded_speed`.
9. Audit reports do not change results: `/results` is a projection of the same report (SPEC §5).
   `FindingTests.Findings_do_not_change_results`.
10. An unknown race gives `404`, a known race with no finishers gives `200 []` (SPEC §4.6). `ProtocolTests.Unknown_race_is_404`,
    `ProtocolTests.Known_race_with_no_finishers_is_200_empty_array`; a stored race id containing `/` stays readable:
    `RobustnessTests.Race_id_with_a_slash_is_retrievable_encoded_or_raw_and_suffix_routing_stays_correct`.
11. Domain has no I/O, no clock and no static state (`AGENTS.md` §5, §8). No test; `PigeonClub.Domain.csproj`
    has no package or project references.
12. The simulator does not reference Domain (SPEC §2). No test; `PigeonClub.Simulator.csproj` has no project
    references.
13. Each entry's home timer is decided separately: an entry counts only arrivals at a timer named like its loft if
    such a timer exists anywhere in the store, otherwise arrivals at any timer except one named like the loft of
    another entry of the race (SPEC §4.3).
    `ResultRuleTests.Rule_4_3_home_loft_is_decided_per_entry_timers_L1_and_T2_both_ranked`,
    `ResultRuleTests.Rule_4_3_without_a_home_timer_an_arrival_at_another_entrys_loft_timer_is_foreign`,
    `ResultRuleTests.Rule_4_3_home_timer_is_known_from_any_event_type_of_any_race`,
    `RobustnessTests.Audit_reports_home_timer_known_per_entry_and_the_store_supplies_loft_named_timers`.
14. All scenario files can be sent into one database: ids are unique across files (SPEC §6).
    `ScenarioCompositionTests.Scenario_files_use_globally_unique_timer_ids_rings_and_race_ids`,
    `ScenarioCompositionTests.All_scenario_files_pass_against_one_shared_app_instance`. The scenario harness itself
    requires `2xx` for every event (`ScenarioTests`) and compares speeds exactly as two-decimal numbers, checked by
    `ScenarioResultsTests`
    (`Unrounded_speed_never_matches`, `Equal_json_numbers_match_regardless_of_trailing_zeros`,
    `Different_order_or_missing_bird_does_not_match`).
15. A stored event is always readable; ingestion rules can tighten without breaking existing data (SPEC §4.0).
    `EventParser.ParseIncoming` applies the ingestion-only limits (the id byte limit); `EventParser.DecodeStored`,
    which the PostgreSQL store uses to read rows back, shares the field decoding but not those limits.
    `EventParserTests.Rule_4_0_a_600_byte_id_is_rejected_at_ingestion_and_returned_when_decoding_a_stored_body`.
