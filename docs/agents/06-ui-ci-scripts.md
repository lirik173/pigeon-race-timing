# Brief 06 — audit UI, one-command checks, CI

Role: `integration`. Read `AGENTS.md`, `docs/TASK.md`, `docs/SPEC.md` (esp. §5), and the existing Api code.
Design is NOT evaluated; clarity is. Keep everything small.

1. `src/PigeonClub.Api/wwwroot/index.html` (+ static file serving in Program.cs, `GET /` serves it; keep the JSON
   endpoints unchanged): a single dependency-free page (no CDN, no build step): list of races → click → ranked
   results where every row expands to its evidence from `/races/{id}/audit` (raw clock, segment, offset, which
   clock_check, true time, matched ring), the birds that did not finish and why, ignored arrivals, and the timer
   findings prominently. This page is how the club settles "whose loft cheats with time". Auto-refresh while open.
   Do not change Domain. Minimal additive Api changes only; say exactly what you changed.
2. `scripts/test.sh` — runs all four test projects in the SDK container (works from Git Bash, macOS, Linux; path
   with spaces safe). `scripts/e2e.sh` — `docker compose up -d --build`, wait healthy, `verify --generate` with and
   without `--chaos`, `verify --dir tests/scenarios`, `docker compose down` (no -v), up again, and prove persistence
   by re-reading a race's results and comparing with the pre-restart answer; non-zero exit on any failure; leaves
   the stack stopped. A `Makefile` with `test`, `e2e`, `up`, `down` targets calling them.
3. `PigeonClub.slnx` (or .sln) with all six projects; `.github/workflows/ci.yml`: build with warnings as errors,
   all tests, `dotnet format --verify-no-changes` if it passes cleanly (otherwise leave it out and report),
   docker build of both images for linux/amd64 and linux/arm64 (buildx + QEMU), then `scripts/e2e.sh`.
   A root `.dockerignore`. `.editorconfig` if absent.
4. Scenario composability bug found by the orchestrator: the six `tests/scenarios/amb-*.json` files reuse
   `(timer_id, seq)` pairs across files, which the protocol forbids within one app, so `verify --dir` against one
   shared store fails for them (first-write-wins dedupe) although each passes in isolation. Make every scenario
   file's timer ids, rings and race ids globally unique across files by renaming ids only — never touch times,
   distances or expected speeds — and add a test (in `tests/PigeonClub.Api.Tests`) that asserts this uniqueness
   and runs ALL scenario files against ONE shared app instance.

Verify: scripts/test.sh green; scripts/e2e.sh green end-to-end (the stack is currently up and used by another
agent doing black-box tests — run e2e LAST, and tell the orchestrator before you take the stack down by simply
doing it only as your final step); open the page via curl and confirm it is served. Report per AGENTS.md §8.
