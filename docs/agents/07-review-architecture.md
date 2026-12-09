# Brief 07 — architecture and code-quality review (read-only)

Role: `architect`. Read `AGENTS.md` (esp. §8, the quality bar), `docs/SPEC.md` §2–§3, then all production code in
`src/PigeonClub.Domain`, `src/PigeonClub.Api`, `src/PigeonClub.Simulator`. Change nothing in the repo.

Judge against Clean Architecture, SOLID and Clean Code **pragmatically** — this is a small service built in a
4-hour budget; findings that would add ceremony without a concrete benefit are not findings.

Report:
1. Dependency-rule violations (who references what; does any business rule live in Api, SQL, parsers or the UI;
   does Domain depend on JSON/HTTP/time sources; is `IEventStore` owned by the right side).
2. SRP/OCP hot spots: types or methods with several reasons to change (name them, with line counts), long
   methods, switch-on-type growth points, boolean-flag parameters, duplicated rule logic between files/projects.
3. Clean Code: misleading names, magic numbers, dead code, comments restating the code, inconsistent error handling.
4. A refactoring plan of at most 8 items, ordered by value/risk, each small enough to be done safely with the
   existing tests as the safety net (the tests must stay green and unchanged in meaning). For each: files, the
   target shape, and the risk. Explicitly list what you recommend NOT refactoring and why.
5. What is already good and should be kept as is (short).
