# Racing pigeon club: race results and timer audit

The service takes events from the electronic timers of pigeon lofts and computes race results. Events can be duplicated, arrive out of order and arrive hours late. After
a power outage the timer's clock is wrong, so time is corrected using the judge's check (`clock_check`).

Of the club's disputes I close one: **which loft is tampering with the time**. Every race has an audit: where
each result came from, why a bird is not in the table, and which timers behave in a way an honest clock cannot.
I chose one dispute because the task values depth over breadth. This dispute rests on the same data and
the same time correction as the required results, so it needs no new data (weather, bird reliability) and
does not distract from the correctness of the results.

The original task text is not in this repository because it belongs to its author, so `docs/TASK.md` only explains this; in
a real project it would hold the customer's full requirements verbatim.

## Run

Only Docker is needed.

```bash
docker compose up --build
```

- Three services start: `db` (PostgreSQL 17), `app` (http://localhost:8080) and `simulator`.
- http://localhost:8080 is the audit page: the list of races, the results, evidence for each row (raw `clock`,
  segment, offset, which `clock_check` was used, true time, the ring the bird was identified by), birds without a
  result and the reason, ignored arrivals, and timer findings. The page refreshes every 5 s.
- About once a minute (`SIM_RACE_INTERVAL_SECONDS`, default 60) the simulator sends a new race day with faults:
  duplicates, shuffling, a timer that stays silent and then sends everything at once, power outages, arrivals before
  release and re-entries, visits to a foreign loft, birds without an entry, birds that never arrive, a ring replacement
  reported late or never.
- One loft in the simulator cheats. By default this is `live2026-loft-03` (environment variables `SIM_SEED=2026`,
  `SIM_CHEAT_LOFT=3`; `SIM_CHEAT_LOFT=0` turns it off). Each race day it does one of two things, when it can: it sets
  its timer clock back by some minutes shortly before its own birds come home (the judge's check after the race then
  shows `PRE_OUTAGE_DEVIATION` or `CHECK_MISMATCH`), or it rewinds single finishes to before the previous event of the
  timer (`CLOCK_REGRESSION`). Where to look: `docker compose logs -f simulator` prints `cheating loft=…` at start, and
  for every race day where the cheat was applied a line `cheating loft falsified its clock (…) — see
  http://app:8080/races/{race_id}/audit`. That host name is the compose network's; open the race on
  http://localhost:8080 and read the findings for this loft's timer. On those days the log line comparing the app's results with
  the simulated truth can show a difference for this loft: the audit flags the cheat, it does not undo it (see
  "What is missing").
- Stop: `docker compose down`. The data stays in the `pgdata` volume, and the next `up` sees it.
  `docker compose down -v` wipes the database and the simulator state.

## Check

```bash
scripts/test.sh   # all test projects tests/*/*.csproj in a .NET 10 SDK container
scripts/e2e.sh    # full stack: up --build, verify, down, up, compare results before and after the restart
```

Or `make test`, `make e2e`, `make up` (`docker compose up -d --build`), `make down`. The scripts need bash and Docker
(they also work with Git Bash). `scripts/test.sh` at the final commit: Domain 79, Api 86, Simulator 44 tests, all
passing. The Api tests include every file in `tests/scenarios/` (`ScenarioTests`), run against an in-memory store.

`scripts/e2e.sh` in order: brings the stack up and waits for `/health`; checks that `GET /` serves the page;
`verify --generate` without chaos and with `--chaos`; `verify --dir tests/scenarios` (all files into one database);
`docker compose down` without `-v`, `up` again, and compares the `/results` responses for five races with the responses from before
the restart. Any failure gives a non-zero exit code. The stack is left stopped, the volumes are kept.

**Your own scenario.** The file format is described in `docs/SPEC.md` §6 (examples in `tests/scenarios/`). The
`verify` command sends all events, reads `GET /races/{id}/results` for every expected race and shows the difference.
Exit code: 0 means everything matched, 1 means a mismatch or a rejected event (not 2xx), 2 means an argument or file
error, or the application is unreachable (no `/health` within 30 s, or events could not be delivered).

```bash
docker compose up -d --build
# the folder with your file is mounted into the simulator container; under Git Bash first: export MSYS_NO_PATHCONV=1
docker compose run --rm --no-deps -T -v "$(pwd)/my-scenarios:/scenarios:ro" \
  simulator verify --url http://app:8080 --scenario /scenarios/my.json
# or the whole folder:  ... simulator verify --url http://app:8080 --dir /scenarios
# a generated scenario with known truth: ... simulator verify --url http://app:8080 --generate --seed 7 --races 10 [--chaos 3]
```

Under Git Bash on Windows, use a path of the form `C:/...` (`pwd -W`) instead of `$(pwd)`, as `scripts/e2e.sh` does.
The race, timer and ring ids in your file must not match those already in the database: an event with
a key already seen and different content is not applied (the first version wins). The live simulator uses the
prefix `live2026`, `verify --generate --seed N` uses `gN` (`e2e.sh`: `g6101` and `g6102`), and the repository's
scenarios use race ids `ADV-…`, timers `TMR-…` and rings `UA-26-…`.

## Protocol

| Request | Response |
|---|---|
| `POST /events` (one JSON event) | `200 {"status":"accepted"}`: stored; `200 {"status":"duplicate"}`: this event was already received (including with different content: not applied, recorded in the audit); `400 {"status":"rejected","reason":…}`: not JSON, unknown `type`, a required field is missing or unreadable, a number is too large, a string with a NUL character or invalid Unicode |
| `GET /races/{race_id}/results` | `200`: array `[{"ring","speed_m_per_min"}]`, fastest first; `200 []`: the race is known, nobody has a published result; `404 {"status":"unknown_race"}`: no `race` event with this id has been received |
| `GET /races/{race_id}/audit` | `200`: an explanation of every result and every "non-result" (SPEC §5); `404` as above |
| `GET /races?limit=N` | list of races, latest `release_at` first (default 100, at most 1000): `race_id`, `release_at`, `entries` (number entered), `finished` (number with a published result) |
| `GET /health` | `200 {"status":"ok"}`, or `503 {"status":"db_unavailable"}` |
| `GET /` | audit page |

Any request that fails because PostgreSQL is down or restarting gets `503 {"status":"db_unavailable"}` with
`Retry-After: 2`, not a bare `500`. A `race_id` may contain `/`: it is read back raw or encoded as `%2F`
(`GET /races/RV%2F3/results`).

Deduplication keys: for timer events `(timer_id, seq)`, for `race` it is `race_id`, for `ring_replaced` it is
`(old_ring, new_ring)`. Unknown extra fields are ignored. `seq` may be a string holding a number, a distance may be fractional,
a time may be any ISO 8601 with `Z` or an offset. An `arrival` with an unknown `race_id`, `ring` or `timer_id` is accepted
and stored; so is an `arrival` without `race_id`, which never counts in any race. A distance that is `null` or not a
number leaves only that loft without a distance. The full contract is `docs/SPEC.md` §3.

## How a result is computed

The rules from `docs/SPEC.md` §4, in short:

1. Each timer's events are ordered by `seq`. Each `power_on` opens a new clock segment.
2. Segment 0 (before the first outage) has offset 0: per the task, the clock is not wrong before an outage. A check
   in segment 0 that disagrees is not applied; it only raises `PRE_OUTAGE_DEVIATION`.
3. In segment ≥1, offset = `true_time − clock` from a check of **the same segment** (the nearest check with a greater `seq`,
   otherwise the last one before the event). True time = `clock + offset`. No check means the time is unknown.
4. An arrival is credited to a bird in `entries` by exact ring or through a `ring_replaced` chain.
5. If the database has a timer with `timer_id == loft_id` of the bird, only arrivals at that timer count; otherwise, arrivals at
   any timer count except a timer named like the loft of another entry of the race (provably a foreign loft).
6. The finish is the earliest arrival with a known time **strictly after** `release_at` with the `race_id` of this race.
7. If an arrival of the bird with an unknown time could still be its real first entry, the bird is not published
   (`pending_clock`) until the check arrives. It is ignored only when provably irrelevant, judged on its own timer
   (whichever timer the finish is on): a higher-`seq` event of that timer has a known time at or before release, or a
   lower-`seq` event of that timer has a known time at or after the finish (SPEC §4.4). A bird with no finish whose
   unknown-time arrivals are all provably before release is `not_arrived`, not pending.
8. Speed = `distance_m × 60 / flight_seconds` in `decimal`, rounded to 2 places, half away from zero.
9. Sorted by unrounded speed descending; ties by ring (ordinal) ascending.

**Correction example.** Release `2026-06-01T07:00:00Z`, distance to the loft 81 250 m.
Timer: `power_on` seq 10, `clock 2000-01-01T00:00:00Z` (the clock was reset).
`arrival` seq 11, `clock 2000-01-01T01:05:00Z`.
`clock_check` seq 12, `clock 2000-01-01T03:00:00Z`, `true_time 2026-06-01T10:00:00Z`.
All three events are in segment 1. The check says the clock is behind by (`2026-06-01T10:00` − `2000-01-01T03:00`).
True arrival time = `01:05` + the same offset = `2026-06-01T08:05:00Z` (the arrival was 1 h 55 min before the check).
Flight 65 min = 3900 s. Speed = 81 250 × 60 / 3900 = 1250.00 m/min.

## Decisions

| Decision | ADR |
|---|---|
| .NET 10 + PostgreSQL 17, plain SQL | [0001](docs/adr/0001-stack.md) |
| Append-only event log, results are a pure function on read | [0002](docs/adr/0002-append-only-log.md) |
| Clock correction model: segments, offset from the segment's own check, segment 0 = 0, waiting | [0003](docs/adr/0003-clock-correction.md) |
| Bird identity and home loft | [0004](docs/adr/0004-bird-identity-home-loft.md) |
| One dispute: audit and timer findings | [0005](docs/adr/0005-audit-one-dispute.md) |
| Verification strategy: independent oracle, black box, reviews | [0006](docs/adr/0006-verification-strategy.md) |

Architecture, flows, trust boundaries and invariants: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
All assumptions where the task is silent: [docs/ASSUMPTIONS.md](docs/ASSUMPTIONS.md).
How the agents worked: [docs/AI_WORKFLOW.md](docs/AI_WORKFLOW.md).

## What is missing / what I would do next

- **arm64 is built only in CI, and CI has never run.** The base images are official and multi-architecture, and
  `.github/workflows/ci.yml` builds both images for `linux/amd64` and `linux/arm64` (buildx + QEMU), but that workflow
  has never been executed, and the stack has not been run on an arm64 machine. `dotnet format --verify-no-changes` is
  not in CI yet.
- **No automated test against PostgreSQL other than `scripts/e2e.sh`.** All `dotnet test` API tests use an in-memory
  store. The real path (`ON CONFLICT`, recording conflicts, `503` on an outage, persistence after a restart) is
  exercised only by the e2e script and by the manual runs in `docs/reviews/code-review.md`.
- **Results read mid-stream are provisional.** While events are still in flight (for example, a late `power_on`), the
  `/results` response can be temporarily wrong; the answer that counts is the one after all events have arrived.
  `SEQ_GAP` (severity `info`) and `UNCHECKED_SEGMENT` hint that something has not arrived yet.
- **First write wins, so a wrong event cannot be corrected through the API.** A `race` (or any event) re-sent with the
  same key and different content is answered `200 duplicate`, recorded as `CONFLICTING_DUPLICATE` and not applied.
  Fixing a wrong race needs a new `race_id` or a manual database change.
- **An unknown race is `404`.** A client that reads results before the `race` event has arrived gets `404`, not `[]`.
- **Trusting segment 0 has a price.** A timer whose clock is set back before its first outage is flagged
  (`PRE_OUTAGE_DEVIATION` from the judge's later check), but the check is not applied, so the published speed for that
  bird stays wrong (too fast). The audit shows the evidence; a person has to act on it.
- **Limits of the audit.** It flags what an honest clock cannot do; it cannot catch:
  - a faked outage: the timer sends a `power_on` it did not have and then a `clock_check` with the `true_time` it
    wants, because the protocol cannot tell a timer's own check from a judge's;
  - a clock set back with no later independent check in the same segment (nothing to compare with);
  - small rewinds that keep each event after the previous event's clock (no `CLOCK_REGRESSION`);
  - a whole segment shifted consistently together with its check (offsets agree, no `CHECK_MISMATCH`);
  - a hidden finish: an arrival the timer never sends leaves at most a `SEQ_GAP` hint;
  - ring-replacement tricks: a `ring_replaced` that links a fast un-entered bird to an entered ring is accepted as
    the owner's word.
- **No authentication** of timers, the judge or the club (on purpose, SPEC §5 non-goals); anyone who can reach
  `POST /events` can send any event. No reliability statistics, weather or multiple clubs.
- **`GET /races`** recomputes the report for every listed race (100 by default) on every request. For a village club
  this is cheap; a larger volume would need a cache or projections.
- The club's other disputes (fastest of the season, most reliable, weather) are not closed.

## Repository map

- `src/PigeonClub.Domain/`: the pure rules of SPEC §4–§5, no I/O.
- `src/PigeonClub.Api/`: HTTP, event parsing, PostgreSQL store, audit page (`wwwroot/`).
- `src/PigeonClub.Simulator/`: timer simulator, independent oracle, CLI `verify` / `generate` / `run`.
- `tests/`: Domain, Api and Simulator tests and `tests/scenarios/*.json` (black-box scenarios).
- `scripts/`: `test.sh`, `e2e.sh`.
- `docs/`: SPEC, `TASK.md` (why the task text is absent), agent briefs (`agents/`), reviews (`reviews/`; they
  describe the code before the fix round, so their line numbers and defects are historical), ADRs,
  assumptions, architecture, AI workflow.
- `.github/workflows/`: CI.
- `AGENTS.md`: rules for AI agents in this repository.
