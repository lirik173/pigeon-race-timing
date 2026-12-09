# Racing pigeon club: race results and timer audit

The service takes events from the electronic timers of pigeon lofts and computes race results. Events can be duplicated, arrive out of order and arrive hours late. After
a power outage the timer's clock is wrong, so time is corrected using the judge's check (`clock_check`).

Of the club's disputes I close one: **which loft is tampering with the time**. Every race has an audit: where
each result came from, why a bird is not in the table, and which timers behave in a way an honest clock cannot.
I chose one dispute because the task values depth over breadth. This dispute rests on the same data and
the same time correction as the required results, so it needs no new data (weather, bird reliability) and
does not distract from the correctness of the results.

The original task text is not published because it belongs to its author, so `docs/TASK.md` only explains this; in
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
- About once a minute the simulator sends a new race day with faults: duplicates, shuffling, a timer that stays
  silent and then sends everything at once, power outages, arrivals before release and re-entries, birds without an entry,
  birds that never arrive, a ring replacement reported late or never.
- One loft in the simulator cheats: it winds the clock back for its own birds' finishes. By default this is
  `live2026-loft-03` (variables `SIM_SEED=2026`, `SIM_CHEAT_LOFT=3`). The simulator logs where to look:
  `docker compose logs -f simulator` → the line with `cheating loft=…` and the link `…/races/{race_id}/audit`.
  Open that race on the page and look at the findings for this loft's timer.
- Stop: `docker compose down`. The data stays in the `pgdata` volume, and the next `up` sees it.
  `docker compose down -v` wipes the database and the simulator state.

## Check

```bash
scripts/test.sh   # all test projects tests/*/*.csproj in a .NET 10 SDK container
scripts/e2e.sh    # full stack: up --build, verify, down, up, compare results before and after the restart
```

Or `make test`, `make e2e`, `make up`, `make down`. The scripts need bash and Docker (they also work with Git Bash).

`scripts/e2e.sh` in order: brings the stack up and waits for `/health`; checks that `GET /` serves the page;
`verify --generate` without chaos and with `--chaos`; `verify --dir tests/scenarios` (all files into one database);
`docker compose down` without `-v`, `up` again, and compares the `/results` responses for five races with the responses from before
the restart. Any failure gives a non-zero exit code. The stack is left stopped, the volumes are kept.

**Your own scenario.** The file format is described in `docs/SPEC.md` §6 (examples in `tests/scenarios/`). The
`verify` command sends all events, reads `GET /races/{id}/results` for every expected race and shows the difference.
Exit code: 0 means everything matched, 1 means a mismatch or a rejected event (not 2xx), 2 means an argument error or
the application is unreachable.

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
prefix `live2026`, `e2e.sh` uses `g6101` and `g6102`, and the repository's scenarios use `ADV-`.

## Protocol

| Request | Response |
|---|---|
| `POST /events` (one JSON event) | `200 {"status":"accepted"}`: stored; `200 {"status":"duplicate"}`: this event was already received (including with different content: not applied, recorded in the audit); `400` with a reason: not JSON, unknown `type`, a required field is missing or unreadable, a number is too large |
| `GET /races/{race_id}/results` | `200`: array `[{"ring","speed_m_per_min"}]`, fastest first; `200 []`: the race is known, nobody arrived; `404`: no race with this id |
| `GET /races/{race_id}/audit` | an explanation of every result and every "non-result" (SPEC §5) |
| `GET /races` | list of races: id, `release_at`, number entered and number arrived |
| `GET /health` | state of the application and the database |
| `GET /` | audit page |

Deduplication keys: for timer events `(timer_id, seq)`, for `race` it is `race_id`, for `ring_replaced` it is
`(old_ring, new_ring)`. Unknown extra fields are ignored. `seq` may be a string holding a number, a distance may be fractional,
a time may be any ISO 8601 with `Z` or an offset. An `arrival` with an unknown `race_id`, `ring` or `timer_id` is accepted
and stored. The full contract is `docs/SPEC.md` §3.

## How a result is computed

The rules from `docs/SPEC.md` §4, in short:

1. Each timer's events are ordered by `seq`. Each `power_on` opens a new clock segment.
2. Segment 0 (before the first outage) has offset 0: per the task, the clock is not wrong before an outage.
3. In segment ≥1, offset = `true_time − clock` from a check of **the same segment** (the nearest check with a greater `seq`,
   otherwise the last one before the event). True time = `clock + offset`. No check means the time is unknown.
4. An arrival is credited to a bird in `entries` by exact ring or through a `ring_replaced` chain.
5. If the database has a timer with `timer_id == loft_id` of the bird, only arrivals at that timer count; otherwise, arrivals at any timer.
6. The finish is the earliest arrival with a known time **strictly after** `release_at` with the `race_id` of this race.
7. If an earlier arrival still has an unknown time, the bird is not published (`pending_clock`) until the check arrives.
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

- **arm64.** The images are official and multi-architecture, and CI builds both images for `linux/amd64` and `linux/arm64`
  (buildx + QEMU), but the stack has not been run locally on an arm64 machine.
- **CI** (`.github/workflows/ci.yml`) has never been executed. `dotnet format --verify-no-changes` has not yet been
  added to it.
- **The PostgreSQL store** has no unit tests: the API tests run against an in-memory store. The real path
  (`ON CONFLICT`, recording conflicts, persistence after a restart) is checked by `scripts/e2e.sh`, not by `dotnet test`.
- **Provisional results.** While events are still in flight (for example, a `power_on` is late), the `/results` response
  can be temporarily inaccurate. The final response is the one after all events have arrived. `SEQ_GAP` (level `info`)
  hints that something has not arrived yet.
- **Limits of the audit.** The audit cannot catch: a timer that invented a power outage (`power_on`) and then itself sent
  a "check" with the `true_time` it wanted, because the protocol cannot tell it from a judge's check; and a constant small
  rewind if the clock never goes backwards between the judge's checks. There is no authentication of timers or the judge.
- **No authentication** at all (on purpose, SPEC §5 non-goals), and no reliability statistics, weather or multiple clubs.
- **`GET /races`** recomputes the report for every race on every request. For a village club this is cheap;
  a larger volume would need a cache or projections.
- The club's other disputes (fastest of the season, most reliable, weather) are not closed.

## Repository map

- `src/PigeonClub.Domain/`: the pure rules of SPEC §4–§5, no I/O.
- `src/PigeonClub.Api/`: HTTP, event parsing, PostgreSQL store, audit page (`wwwroot/`).
- `src/PigeonClub.Simulator/`: timer simulator, independent oracle, CLI `verify` / `generate` / `run`.
- `tests/`: Domain, Api and Simulator tests and `tests/scenarios/*.json` (black-box scenarios).
- `scripts/`: `test.sh`, `e2e.sh`.
- `docs/`: SPEC, agent briefs (`agents/`), reviews (`reviews/`), ADRs, assumptions, architecture.
- `.github/workflows/`: CI.
- `AGENTS.md`: rules for AI agents in this repository.
