# Brief 01 — core (Domain + Api + compose)

Role: `core`. Read `AGENTS.md`, `docs/TASK.md`, `docs/SPEC.md` first.

## Deliver

1. `src/PigeonClub.Domain` — pure library implementing SPEC §4 and the audit model of SPEC §5.
   One entry point, roughly `RaceReport Compute(Race race, IReadOnlyCollection<TimerEvent> timerEvents,
   IReadOnlyCollection<RingReplacement> replacements, IReadOnlyCollection<Conflict> conflicts)`;
   `/results` is a projection of the same report that `/audit` shows — one computation, never two code paths.
   The result must not depend on the order of the input collections.
2. `src/PigeonClub.Api` — minimal API: `POST /events`, `GET /races/{id}/results`, `GET /races/{id}/audit`,
   `GET /races`, `GET /health`. `IEventStore` with a Postgres implementation (Npgsql, plain SQL, schema created
   idempotently at startup with retry until the DB is reachable) and an in-memory implementation for tests.
   Listens on 8080. Connection string from env.
3. `tests/PigeonClub.Domain.Tests` — one or more tests per rule of SPEC §4 and per finding code of §5, plus a
   property-style test: for a non-trivial scenario, any permutation and any duplication of events gives identical results.
4. `tests/PigeonClub.Api.Tests` — WebApplicationFactory + in-memory store: protocol tests (2xx on duplicates,
   400 on garbage, 404 unknown race, exact JSON shape of results) and a theory that loads every
   `tests/scenarios/*.json` (SPEC §6; another agent is writing them right now — the folder may be empty or absent
   while you work, the test must then pass vacuously), posts the events, and compares results exactly.
5. `src/PigeonClub.Api/Dockerfile` (multi-stage, multi-arch safe: no hard-coded RID/arch) and
   `docker-compose.yml` with all three services per SPEC §2. The simulator's Dockerfile is being written by
   another agent; verify with `docker compose up -d --build db app`.

## Verify before reporting

- Both test projects green in Docker (AGENTS.md §4).
- `docker compose up -d --build db app`; POST a small race by curl; GET results; `docker compose down`
  (without `-v`); up again; results still there. Then `docker compose down` and leave the stack stopped.
- State honestly what you did not verify.

## Watch out

- `decimal` arithmetic and `MidpointRounding.AwayFromZero`; serialise speed as a JSON number.
- Timestamps: `DateTimeOffset` parsed with invariant culture, compared in UTC; fractional seconds possible.
- Result JSON property names are exactly `ring` and `speed_m_per_min`; the body is a bare array.
- Concurrent duplicate POSTs must not produce 5xx (rely on the unique constraint, not check-then-insert).
