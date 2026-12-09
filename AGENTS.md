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
8. Finish with a report: what was built, how it was verified (commands + real output summary),
   what is NOT done or NOT verified, and every place where you disagreed with SPEC or found it ambiguous.
   Do not claim something works unless you ran it.
