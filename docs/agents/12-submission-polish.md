# Brief 12 — submission polish (after a cold read by a "30-minute reviewer" agent)

Role: `polish`. May edit anything except `docs/agents/01`–`11` (briefs stay as issued — they are evidence).
Read `AGENTS.md`, then do exactly the items below. Do not add features. Test first for item 1.

## Code (one defect)
1. A stored event must always be readable. Today the Postgres store re-parses stored bodies with the ingestion
   parser, so tightening an ingestion rule (the 512-byte id limit) made rows stored by an earlier version throw in
   `ListRacesAsync` / `GetTimerEventsForRaceAsync` → `GET /races` 500. Separate the two concerns in `EventParser`:
   ingestion validation (limits, rejection reasons) vs decoding a stored body (no ingestion-only limits). No boolean
   flag parameter (AGENTS.md §8): two intention-revealing entry points sharing the field decoding. Test at parser
   level (a body with a 600-byte id: ingestion rejects it, stored decoding returns it) and add the invariant
   "a stored event is always readable; ingestion rules can tighten without breaking existing data" to
   `docs/ARCHITECTURE.md` with that test's name. SPEC §4.0: add one sentence saying the same.
   The orchestrator will verify against a real database that holds such rows.

## Documents
2. `README.md`: the first screen must give run + check within the first 20 lines. Put a quick start right after
   the three-sentence description:
   `docker compose up --build` (app + db + simulator; open http://localhost:8080),
   `scripts/test.sh` (ends with `ALL TEST PROJECTS PASSED`),
   `scripts/e2e.sh` (needs port 8080 free; uses the same compose project and volume as `docker compose up`; stops
   the stack at the end; ends with `E2E PASSED`).
   Then a three-line "Reading order for a 30-minute review": README → `docs/ASSUMPTIONS.md` → `docs/AI_WORKFLOW.md`;
   everything else (SPEC, ADRs, ARCHITECTURE, briefs, reviews) is evidence to dip into.
   Move the sentence about `docs/TASK.md` down into the repo map. Cut the cheating-loft bullet to three lines.
3. CI is no longer "never run": replace those statements in `README.md` and `docs/adr/0001-stack.md` with
   "CI ([run 48342422829](https://github.com/lirik173/pigeon-race-timing/actions/runs/48342422829)) passed on commit
   2680bb7: build with warnings as errors, tests, both images built for linux/amd64 and linux/arm64, and
   `scripts/e2e.sh`. The stack has not been run on a physical arm64 machine." In `.github/workflows/ci.yml` delete
   the stale comment about `dotnet format` findings (do not add a format step).
4. `docs/AI_WORKFLOW.md`:
   - "Time and history" paragraph, facts only: commit timestamps are the original ones (the history rewrite
     preserved author and committer dates; verify with `git log --format=%aI`); state the first and last commit
     times as `git log` shows them and that agents ran in parallel, which is why several commits are minutes apart;
     after the rewrite two commits are empty (`docs/TASK.md: the task text is not published` and
     `Docs: everything in English`) because the content they changed no longer exists in earlier commits, and the
     first commits' `AGENTS.md` still tells agents to read the task text, which they did. Hashes are stable now:
     cite waves by short hash again and fix the quoted subject of the first commit.
   - Models, one truth: the orchestrating Claude Code session ran on Claude Mythos 5.2 (the commit trailer);
     subagents were launched with the Opus model option.
   - Roles table and waves: add the final reviewer, `final-fix` (brief 11), the cold-read reviewer and `polish`
     (brief 12); a wave for "final review → SPEC revision 3 → final fix round" and one for "published → first CI
     run green → cold read → this polish"; past tense throughout; the orchestrator wrote SPEC revisions 2 and 3.
   - The cheating loft being invisible in the audit: found by the integration agent while checking the page on
     live data (agent reports are not stored in the repository; brief 08's addendum and brief 10 record it).
   - The cross-model review: say plainly that it ran in a separate explainer session through the Codex CLI, that
     its note is not in the repository, and that the same defect was independently reported in
     `docs/reviews/code-review.md` (cite the finding number after checking it is there; if it is not, say only the
     first two facts).
   - Add rows to "what the checks caught": the cold read (stale "CI never ran", missing quick start) and item 1
     above (found by the orchestrator opening the audit page on a database with pre-limit rows).
5. `docs/reviews/final-review.md`: add under the title "Status: findings 1–11 fixed in 2680bb7 (brief 11);
   finding 12 and the legacy rng draw deliberately left (brief 11 item 8)." Remove the lines of finding 7 about a
   local-only file and the local folder name. At the top of the three older reviews add one line: "Status: written
   against the code before the fix rounds; what was fixed is listed in `docs/AI_WORKFLOW.md`."
6. `docs/SPEC.md`: §5 — add `VALUE_OUT_OF_RANGE`, `AMBIGUOUS_RING`, `MISSING_DISTANCE` with the severities the code
   uses; fix the stale "(UI, later stage)" for `GET /`; §6 — state that timer ids and rings are unique across
   scenario files too (it is enforced by `ScenarioCompositionTests`), so `docs/ARCHITECTURE.md`'s citation is true.
7. `docs/ASSUMPTIONS.md` line 3: "every place" → "the places I found".
8. Run `bash scripts/test.sh`; update the three test counts wherever they are stated; `dotnet format whitespace
   --verify-no-changes` clean; `git grep -nP "[\x{0400}-\x{04FF}]"` prints nothing; no absolute local paths.

No git write commands; do not start/stop compose. English only. Report per AGENTS.md §9.
