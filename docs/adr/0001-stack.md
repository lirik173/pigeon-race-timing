# ADR 0001. Stack: .NET 10 + PostgreSQL 17

Status: accepted (SPEC §1).

## Context

The choice of language, framework and database is free, but it has to be explained as if this were a working project. Required: the database
as a separate service, data kept after `docker compose down`, support for amd64 and arm64, free images only.
The reviewer has only Docker.

## Decision

- .NET 10 (LTS), C#, ASP.NET Core minimal API.
- PostgreSQL 17 (`postgres:17-alpine`), Npgsql, plain SQL without an ORM.
- Build and tests run in the `mcr.microsoft.com/dotnet/sdk:10.0` container (`scripts/test.sh`), so the host needs
  only Docker.

Why: the team's main stack is .NET; an LTS runtime version; the official .NET and PostgreSQL images are multi-architecture
(amd64 + arm64). The schema is small (a few event tables), so an ORM brings no gain, and `INSERT … ON CONFLICT DO
NOTHING` for idempotency is simpler to write directly.

## Alternatives

- SQLite in the same container: does not meet the requirement to keep the database as a separate service.
- A specialised event store or message broker: unnecessary infrastructure for the volume of a village club.
- EF Core: an extra layer for a few queries.

## Consequences

- `decimal` in .NET gives exact decimal arithmetic for speed (ADR 0003, SPEC §4.5).
- A host without SDK 10 builds nothing itself; everything goes through Docker.
- arm64 support relies on multi-architecture images. CI ([run 48342422829](https://github.com/lirik173/pigeon-race-timing/actions/runs/48342422829))
  passed on commit 2680bb7: build with warnings as errors, tests, both images built for linux/amd64 and linux/arm64,
  and `scripts/e2e.sh`. The stack has not been run on a physical arm64 machine (README, "What is missing").
