# Instructions for AI agents working in this repository

1. Read `docs/TASK.md` (what the customer asked) and `docs/SPEC.md` (what we decided). SPEC is the contract.
2. Stay inside the paths your role owns (SPEC §2). Do not edit other roles' files; report needed changes instead.
3. Do not run `git commit`, `git add`, branch or stash commands. The orchestrator commits.
4. Build and test in Docker, not with the host SDK (host has .NET 9, the project targets .NET 10):
   `docker run --rm -v "<repo>:/src" -w /src -v pigeon-nuget:/root/.nuget/packages mcr.microsoft.com/dotnet/sdk:10.0 dotnet test <project>`
   Build only your own projects (other agents build theirs concurrently in the same tree).
5. Domain logic is pure: no clock, no I/O, no statics. Every rule in SPEC §4 has at least one test named after it.
6. Never weaken a test to make it pass. If a test and SPEC disagree, stop and report.
7. No secrets, no cloud services, no paid images. Images must exist for linux/amd64 and linux/arm64.
8. Code quality bar (owner's requirement): Clean Code, Clean Architecture, SOLID — applied pragmatically for a
   service of this size, not as ceremony.
   - Dependencies point inwards: `Domain` knows nothing about HTTP, JSON, SQL or time sources; `Api` depends on
     `Domain`; storage is reached only through an interface owned by the application side (`IEventStore`).
   - Endpoints are thin: parse → store / load → call Domain → map to a response DTO. No business rule in
     `Program.cs`, parsers, SQL or the UI.
   - One reason to change per type; small intention-revealing functions; no boolean-flag parameters that switch
     behaviour, no magic numbers (name them), no dead code, no commented-out code, no duplicated rule logic.
   - New behaviour is added by adding a type or function, not by growing a switch in an unrelated class.
   - Comments explain *why* (and cite the SPEC section), never restate *what*.
   - Do not add layers, abstractions or patterns that no current requirement or test uses.
9. Finish with a report: what was built, how it was verified (commands + real output summary),
   what is NOT done or NOT verified, and every place where you disagreed with SPEC or found it ambiguous.
   Do not claim something works unless you ran it.
