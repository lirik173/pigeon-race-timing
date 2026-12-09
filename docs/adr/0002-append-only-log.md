# ADR 0002. Append-only event log; results are a pure function on read

Status: accepted (SPEC §3).

## Context

Events arrive duplicated, in arbitrary order, hours late. `ring_replaced` and `clock_check`
change the meaning of earlier events retroactively: a late check determines the true time of arrivals that have already come in.

## Decision

- `POST /events` only checks the format and stores the raw event idempotently (`INSERT … ON CONFLICT DO NOTHING`
  by the event key). The first version wins; a retry with different content gets `2xx`, is not applied and
  is recorded in `event_conflicts` for the audit.
- `GET /races/{id}/results` and `/audit` load the events they need and call one pure function in
  `PigeonClub.Domain` (`RaceCalculator.Compute`). `/results` is a projection of the same report that `/audit` shows.
- Nothing is materialised.

## Alternatives

- Incremental projections (update a results table on every event). Every arrival order would need
  recomputation logic: a late `clock_check`, a late ring replacement, a `power_on` after arrivals. Each such
  case is a separate place for a bug.
- Store only the "latest version" of an event: this contradicts event immutability and opens a way to rewrite history.

## Consequences

- The result does not depend on order or duplicates by construction; this is checked by
  `OrderIndependenceTests.Any_permutation_and_duplication_gives_identical_report`.
- The rules are tested without a database or HTTP.
- Every read recomputes the report. For a village club this is cheap (red team, on the code before the fix round:
  20 000 arrivals, `GET results` for 2000 rows in 0.27–0.34 s). `GET /races` recomputes the report for every listed
  race (100 by default, `?limit=` up to 1000); this is the scale limit.
- An event sent by mistake cannot be corrected through the API (the first version wins).
- The PostgreSQL implementation of this log is covered only by `scripts/e2e.sh`; the `dotnet test` suites use the
  in-memory implementation of the same interface.
