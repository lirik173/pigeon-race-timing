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
references) and knows nothing about HTTP, JSON, SQL or the clock. `IEventStore` belongs to Api: its only consumer is
`ReportService`. The simulator references neither Domain nor Api; it talks to the application only over HTTP.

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
If the response is not `2xx`, the sender retries; the retry is safe because receiving is idempotent.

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
| Timer → API | HTTP request bytes with JSON | Nothing except the protocol format | Arbitrary sizes, values, encodings; duplicates; the sender retries non-`2xx` forever. Nothing authenticates the timer; this is a limitation | Liberal but precise parsing: `400` with a reason for bad input; numbers too large give `400`; idempotent receiving; out-of-range values during computation give an unknown time and a finding (SPEC §3, §4.0) | `ProtocolTests` (`Garbage_is_400_with_reason`, `Liberal_inputs_are_accepted`, `Concurrent_duplicate_posts_never_fail`); `docs/reviews/redteam-report.md` |
| Judge → `clock_check.true_time` | The correct time for a segment | The only source of true time after an outage | A forged check (for example, from the timer itself after an invented `power_on`) will shift all arrivals of the segment; the protocol cannot tell it from a real one | A check affects only its own segment; segment 0 is not corrected; contradictory checks give `CHECK_MISMATCH`, `PRE_OUTAGE_DEVIATION`. A forgery with consistent values cannot be caught (ADR 0005) | `ClockCorrectionRuleTests`, `FindingTests` |
| Club → `race` event | Entries, distances, `release_at` | The club owns the race rules | A repeated event with different content | The first version wins; the conflict is recorded and shown as `CONFLICTING_DUPLICATE` | `ProtocolTests.Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited` |
| Owner → `ring_replaced` | The link between the old and the new ring | Only the owner knows about the replacement | May arrive late or never; may create an ambiguity | Components with no order in time; an ambiguity means the arrival is ignored with a finding; an unregistered replacement gives the hint `UNKNOWN_RING_AT_LOFT` | `ResultRuleTests` (`Rule_4_2_…`), `ProtocolTests.Late_ring_replacement_changes_results_retroactively` |
| API → PostgreSQL | SQL queries | The database is the only store | Values from the network | Only parameterised SQL (Npgsql `@parameters`); deduplication is done by unique keys, not by "check, then insert" | No test; `scripts/e2e.sh` (real stack); manual check in `docs/reviews/code-review.md` (parallel POSTs) |
| Event values → HTML page | Rings, ids, finding messages | — | Any string from the network | The page inserts data only as text (`textContent`), with no external scripts | `UiTests.Root_serves_the_dependency_free_audit_page` (no external scripts); the test does not check insertion as text |
| Simulator and oracle ↔ application | Protocol events, `/results` responses | — | The oracle must not repeat the application's mistakes | The simulator does not reference Domain; the expected values are derived from the world's truth (SPEC §2, §7) | `PigeonClub.Simulator.csproj` with no project references; `OracleHandCheckedTests`; `scripts/e2e.sh` |
| AI agents ↔ repository | File changes | Agents work from a brief | An agent may step outside its role or report something unverified | Each role owns its own paths; agents do not commit; the orchestrator re-runs the tests itself before committing (`AGENTS.md` §2, §3, §9) | `docs/AI_WORKFLOW.md`; commit history |

## 4. Invariants

1. The event log is append-only: no stored event is updated or deleted (SPEC §3). No test;
   `scripts/e2e.sh` checks that responses do not change after `down`/`up`.
2. A result is a pure function of the set of stored events: any permutation and duplication of events gives the same
   response (SPEC §3). `OrderIndependenceTests.Any_permutation_and_duplication_gives_identical_report`,
   `ClockCorrectionRuleTests.Rule_4_1_order_is_by_seq_not_by_input_order`, `verify --chaos` in `scripts/e2e.sh`.
3. A `2xx` response to `POST /events` means the event has been durably stored or was already stored (SPEC §3).
   `ProtocolTests.Accepted_then_duplicate_is_still_2xx`, `ProtocolTests.Concurrent_duplicate_posts_never_fail`
   (in-memory store); for PostgreSQL, `scripts/e2e.sh`.
4. A stored event never changes: the first version wins, a retry with different content is recorded as a conflict
   (SPEC §3, §5). `ProtocolTests.Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited`,
   `FindingTests.Finding_CONFLICTING_DUPLICATE_for_timer_of_this_race_and_for_the_race_itself`.
5. No accepted input can make `/results`, `/audit` or `/races` respond with `5xx` (SPEC §4.0). No test.
6. A bird is published only when its finish time is known and no earlier candidate with an unknown time remains
   (SPEC §4.1, §4.4). `ClockCorrectionRuleTests.Rule_4_1_power_on_starts_new_segment_and_arrival_is_pending_until_a_check_arrives`,
   `amb-03-unchecked-segment.json`; there is no test for the guard against publishing on a re-entry.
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
    `ProtocolTests.Known_race_with_no_finishers_is_200_empty_array`.
11. Domain has no I/O, no clock and no static state (`AGENTS.md` §5, §8). No test; `PigeonClub.Domain.csproj`
    has no package or project references.
12. The simulator does not reference Domain (SPEC §2). No test; `PigeonClub.Simulator.csproj` has no project
    references.
13. All scenario files can be sent into one database: ids are unique across files (SPEC §6).
    `ScenarioCompositionTests.Scenario_files_use_globally_unique_timer_ids_rings_and_race_ids`,
    `ScenarioCompositionTests.All_scenario_files_pass_against_one_shared_app_instance`.
