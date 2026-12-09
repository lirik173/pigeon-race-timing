# SPEC — engineering contract (source of truth for all agents)

Written by the orchestrator before any code. The customer's task statement is not published (see `docs/TASK.md`).
Everything the task leaves open is decided here. If you (an agent) believe a decision
is wrong, do NOT silently deviate: implement as written and report the objection.

## 1. Stack

- .NET 10 (LTS), C#, ASP.NET Core minimal API. PostgreSQL 17 (`postgres:17-alpine`), Npgsql, plain SQL (no ORM).
- Why: the team's main stack is .NET; LTS runtime; official images are multi-arch (amd64 + arm64).
- Host has only SDK 9 → **build and test inside Docker** (`mcr.microsoft.com/dotnet/sdk:10.0`). A reviewer has Docker only.

## 2. Repository layout (fixed; owners in brackets)

```
docker-compose.yml                      [core]   services: db, app (host port 8080), simulator
src/PigeonClub.Domain/                  [core]   pure logic, no I/O, no framework deps
src/PigeonClub.Api/  (+ Dockerfile)     [core]   HTTP + Postgres event store
tests/PigeonClub.Domain.Tests/          [core]   xUnit
tests/PigeonClub.Api.Tests/             [core]   xUnit, WebApplicationFactory + in-memory store, runs tests/scenarios/*.json
src/PigeonClub.Simulator/ (+ Dockerfile)[sim]    scenario generator with ground truth, live sender, `verify` CLI
tests/PigeonClub.Simulator.Tests/       [sim]
tests/scenarios/*.json                  [adversary] hand-written black-box scenarios
docs/                                   [orchestrator]
```

The simulator MUST NOT reference `PigeonClub.Domain` (its expected results are an independent oracle).
Agents touch only the paths they own. Nobody runs `git commit` except the orchestrator.

Compose contract for the simulator service (core writes it, sim must satisfy it):
`build: { context: ., dockerfile: src/PigeonClub.Simulator/Dockerfile }`, env `APP_URL=http://app:8080`,
named volume `simstate` mounted at `/state`, `depends_on: app (service_healthy)`, `restart: unless-stopped`.
DB data in named volume `pgdata`. App has a healthcheck on `GET /health`.

## 3. Architecture decision: append-only event log, results derived on read

- `POST /events` only validates and stores the raw event idempotently. No results are materialised.
- `GET /races/{id}/results` loads the relevant events and calls a **pure function** in `PigeonClub.Domain`.
- Why: events arrive duplicated, in any order, hours late; `ring_replaced` and `clock_check` retroactively
  change the meaning of earlier events. Any incremental projection would need re-computation logic for every
  ordering; a pure function over a set of events is order-independent by construction and trivially testable.
  Data volume (a village club) makes read-time computation cheap.

### Ingestion rules

- Dedupe key: timer events (`arrival`, `power_on`, `clock_check`) → `(timer_id, seq)`; `race` → `race_id`;
  `ring_replaced` → `(old_ring, new_ring)`. `INSERT … ON CONFLICT DO NOTHING`. **First write wins.**
- A re-send with the same key but a different payload is still answered 2xx, is NOT applied, and is recorded
  (table `event_conflicts`) for the audit.
- Numbers too large for `decimal`/`long` are a `400`, never a 5xx. Responses: `200 {"status":"accepted"}` / `200 {"status":"duplicate"}`; `400` with a reason for non-JSON,
  unknown `type`, or a missing/unparseable required field. Unknown extra fields are ignored. Be liberal:
  `seq` integer (accept numeric string), distances int or float, timestamps any ISO 8601 with `Z` or offset,
  optional fractional seconds.
- `arrival` with a `race_id` / `ring` / `timer_id` nobody has heard of is valid and stored.

## 4. Result semantics (the part the hidden scenario checks)

For race R (`release_at`, `entries`, `distances_m`):

**4.1 Clock correction (per timer).** Order the timer's events by `seq`. Segment number of an event =
count of that timer's `power_on` events with smaller `seq` (a `power_on` itself starts the new segment).
Offset of an event = `true_time − clock` taken from a `clock_check` in the **same segment**:
the nearest check with `seq` ≥ the event's seq; if none, the last check before it.
**Segment 0 always has offset 0** — the task states the clock is right before the first outage; a check in
segment 0 that disagrees is NOT applied and raises `PRE_OUTAGE_DEVIATION` (revision 2: applying it produced a wrong
provisional result whenever a `power_on` was still in flight and its segment's check looked like a segment-0 check;
found by the black-box red team). Segment ≥1 with no check → the event's true time is **unknown**
(arrival is "pending", not ranked, until a check arrives). `true = clock + offset`.
Assumption: a `clock_check` only *reads* the clock (does not set it), so the offset is constant within a segment
and applies to events both before and after the check. The "nearest following check" rule also yields correct
results if a judge did adjust the clock and checked again.

**4.2 Bird identity.** `ring_replaced` edges form undirected components (chains A→B→C are one bird).
An arrival is attributed to the entry with exactly the same ring; otherwise to the single entry of R whose ring is
in the same component; if several entries share the component and none matches exactly → ignored + audit finding.
Results always report the ring as written in `entries`. No time ordering of replacements is assumed
(the event has no timestamp and may arrive late).

**4.3 Home loft (decided per entry).** If any timer event in the store (any type, any race) has
`timer_id == entry.loft_id`, that timer is the bird's home timer and only its arrivals count (one timer per loft,
identified by the loft id; a visit to a foreign loft is not a finish, it is reported as `foreign_loft`).
If no such timer exists, the protocol gives no way to link timers to lofts → arrivals of that bird from any timer count,
**except** a timer whose id equals the `loft_id` of another entry of the same race: that is provably a foreign loft
(revision 3, final review).
(Revision 2: was a per-race switch; a single unrelated timer named like a loft could then silently drop
every other bird of the race. Found in cross-model review.)

**4.4 Finish.** Candidates: arrivals with `race_id == R`, attributed to the entry, passing 4.3.
Finish = the earliest candidate whose true time is known and **strictly after** `release_at`. Earlier/equal ones
are pre-release entries; later ones are re-entries. Birds with no such candidate are omitted.
**Pending guard (revision 2):** a candidate with unknown true time (unchecked segment) may be the real first entry.
The finish is final only if every unknown-time candidate is provably irrelevant. Because a timer's `seq` grows
with real time, an unknown-time candidate `u` on timer `T` (any timer, not only the finish's) is irrelevant when
(a) **provably pre-release**: some event of `T` with higher `seq` than `u` has a known true time ≤ `release_at`; or
(b) **provably a re-entry**: some event of `T` with lower `seq` than `u` has a known true time ≥ the finish's true
time (the finish itself qualifies when it is on `T`).
Otherwise the bird is `pending_clock` and omitted until the missing `clock_check` arrives; ranking it by a later
re-entry would publish a wrong, slower speed. A bird with no known-time finish whose unknown-time candidates are all
provably pre-release is `not_arrived`, not pending. (Revision 3: the first wording was tied to the finish's own
timer and left a bird pending forever when the unknown arrival was on another timer; found by the final review.)

**4.5 Speed.** `distance_m[loft_id] * 60 / flight_seconds` in `decimal` — multiply first, divide once
(dividing seconds by 60 first is inexact in `decimal` and misrounds exact x.xx5 values, e.g. d=102517 m,
s=4960 s must give 1240.13, not 1240.12; found by the `sim` agent's oracle). Rounded to 2 places,
midpoint away from zero. Sort by unrounded speed descending, ties by ring (ordinal) ascending.
Missing or non-positive distance → omitted + audit finding. Output: JSON array of
`{"ring": string, "speed_m_per_min": number}`.

**4.0 Totality.** (Includes resource bounds: no recursion whose depth depends on input size; ids longer than
`MaxIdBytes` = 512 bytes of UTF-8 are rejected with 400 at ingestion, chosen so that the widest composite key — two rings
plus separator — stays far below PostgreSQL's 2704-byte index row limit.)
 `Compute` never throws for any input the store can hold: arithmetic that leaves the range of
`DateTimeOffset`/`decimal` makes that arrival's time unknown or that loft's distance missing, with a finding
(`VALUE_OUT_OF_RANGE`). One absurd event must not turn a race into a permanent 5xx.
A stored event is always readable: ingestion-only limits (such as `MaxIdBytes`) are not re-applied when a stored
event is read back, so ingestion rules can tighten without breaking existing data.

**4.6 HTTP.** Unknown race → `404`. Known race, nobody finished → `200 []`.

## 5. The one dispute we close: "whose loft cheats with time" — audit trail

`GET /races/{race_id}/audit` → JSON explaining every result and every non-result:

- per entry: `ring`, `loft_id`, `status` (`finished` | `pending_clock` | `not_arrived` | `no_distance`), and for
  finished/pending the evidence: `timer_id`, `seq`, raw `clock`, `segment`, `offset_seconds`, `clock_check_seq`
  used, `true_time`, `flight_seconds`, `speed_m_per_min`, plus `matched_ring` when it differs from the entry ring;
- `ignored_arrivals`: each with a reason (`before_release`, `re_entry`, `not_entered`, `foreign_loft`, `clock_unknown`, `ambiguous_ring`);
- `findings` (timer integrity, each with `code`, `timer_id`, `severity`, human message, involved `seq`s):
  - `CLOCK_REGRESSION` — within one segment raw `clock` decreases while `seq` increases (physically impossible for an honest timer);
  - `TRUE_TIME_REGRESSION` — corrected true time decreases across `seq` (across segments);
  - `CHECK_MISMATCH` — two checks in one segment imply offsets differing by > 1 s;
  - `PRE_OUTAGE_DEVIATION` — a check in segment 0 with non-zero offset (clock must be right before the first outage);
  - `UNCHECKED_SEGMENT` — arrivals of this race sit in a segment with no check (results provisional);
  - `SEQ_GAP` — severity `info` only: the task says `seq` grows, not that it grows by 1, so a gap is a hint that
    events may still be in flight, never evidence of cheating;
  - `CONFLICTING_DUPLICATE` — same `(timer_id, seq)` re-sent with a different payload;
  - `IMPLAUSIBLE_SPEED` — speed above 2500 m/min;
  - `UNKNOWN_RING_AT_LOFT` — hint: an un-entered ring arrived after release at a loft whose entered bird never arrived (possible unreported ring replacement);
  - `VALUE_OUT_OF_RANGE` — severity `warning`: a corrected time or a speed left the range of `DateTimeOffset`/`decimal`, so that arrival's time is unknown or that loft has no distance (§4.0);
  - `AMBIGUOUS_RING` — severity `warning`: an arrival's ring links to several entries, so the arrival is ignored (§4.2);
  - `MISSING_DISTANCE` — severity `warning`: a loft has no positive distance, so its birds are omitted (§4.5).

Other endpoints: `GET /health`, `GET /races` (id, release_at, entries count, finished count), `GET /` (the audit page).

Explicit non-goals: bird reliability stats, weather, auth, multi-club, materialised projections.

## 6. Scenario file format (shared by adversary, core tests and `verify`)

```json
{
  "name": "short-id",
  "description": "what it attacks and why the expected answer follows from the task and this SPEC",
  "events": [ { "type": "race", "...": "..." } ],
  "expected": { "RACE-ID": [ { "ring": "UA-26-0001", "speed_m_per_min": 1234.56 } ] }
}
```

`events` are listed in send order (may already be shuffled/duplicated). Race ids, timer ids and rings must be unique
across files, and no timer id may equal another file's loft id, so that all files can be sent into one database
(enforced by `ScenarioCompositionTests`).

## 7. Simulator

- One codebase, two modes: `run` (compose service: sends forever while the app is up) and
  `verify --url … [--scenario file.json | --dir tests/scenarios | --generate --seed N --races K]`
  (posts events, GETs results, diffs against expected, non-zero exit code on mismatch).
- Generator is deterministic in `(seed, race_index)` and knows the ground truth by construction (true arrival times),
  so expected results never come from re-implementing the app's algorithm.
- Faults it must produce: duplicates, global shuffling, a timer going silent then flushing a batch, power outages
  (clock reset → `power_on` → arrivals with wrong clock → later `clock_check`), pre-release entries, re-entries,
  un-entered birds, birds that never arrive, ring replacement reported late / never, HTTP retry on failure.
- Restart-safe: persists the next race index in `/state`; `seq` per timer stays monotonic across restarts;
  re-sending after state loss is harmless because generation is deterministic and ingestion idempotent.
- True time must increase with `seq` per timer across races (one simulated race day per race).
- Live mode additionally has one **cheating loft** (rewinds its clock for its own birds) so the audit has something
  to show; `verify --generate` runs with cheating off so that answers are exact.
- Pace is configurable by env (default: one race about every 60 s of wall time).
