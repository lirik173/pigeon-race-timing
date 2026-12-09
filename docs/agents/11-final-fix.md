# Brief 11 — final fix round (after `docs/reviews/final-review.md`)

Role: `final-fix`. Owns all of `src/`, `tests/`, and may make the listed one-line edits elsewhere. Read `AGENTS.md`,
`docs/SPEC.md` (§4.0, §4.3, §4.4 changed: "revision 3"), `docs/reviews/final-review.md` (it has the reproductions).
Test first for every behaviour change. Run all three test projects after each numbered item.

1. Finding 1 (blocker): `RingIdentity.Root` iterative, no input-sized recursion anywhere in Domain; test with a
   100 000-edge chain sent in the worst order (must finish quickly and return the right component).
2. Finding 2 + 3: implement SPEC §4.4 revision 3 exactly (timer-agnostic clauses (a) and (b); `not_arrived` when no
   finish and all unknown candidates are provably pre-release). Tests: the review's reproduction (ranked by `TY#1`);
   unknown arrival on another timer provably later than the finish → ranked; neither provable → pending;
   keep the five existing pending-guard tests meaningful.
3. Finding 9: SPEC §4.3 revision 3 (a timer named like another entry's loft is a foreign loft even when the bird has
   no home timer). Test it both ways.
4. Finding 4: `MaxIdLength` = 512 for every id/ring/loft key at ingestion → 400 with a reason; test.
5. Finding 5: the audit page must show every unknown-time arrival that keeps a bird pending.
6. Finding 6: scenario tests fail loudly when `tests/scenarios` is not found or is empty; one shared directory finder.
7. Finding 8: split `BuildEntryReports` into intention-revealing functions without output parameters (pure move —
   no behaviour change, tests unchanged). Also make the §4.3 rule findable by name (its own function named after it).
8. Findings 10, 11: fix the misleading test names / the `seq = 2.0` test so it really sends a decimal seq; fix the
   wrong SPEC citation; remove the dead branch. Leave finding 12 and the legacy rng draw alone (changing the rng
   order would change generated streams) — say so in the report.
9. Finding 7, publishing hygiene — the repository is English-only and must not quote the customer's task text nor
   point into sections of `docs/TASK.md` (that file is only a notice now): rewrite the comments at `WireType.cs:5`,
   `Delivery.cs:5`, `EventSender.cs:13`, `ProtocolTests.cs:6`, `OrderIndependenceTests.cs:7`, `ResultDto.cs:6`,
   `EventStreamCrossCheckTests.cs:8` to cite `docs/SPEC.md` sections instead; in `AGENTS.md` rule 1 say
   "Read `docs/SPEC.md` (the contract); the customer's task text is not published, see `docs/TASK.md`";
   fix the same kind of reference in `tests/scenarios/README.md`; in `tests/scenarios/14-*.json` description and
   `tests/scenarios/README.md` replace the wrong alternative value 714.29 with 769.23 (expected results untouched).
   Finish with `git grep -nP "[\x{0400}-\x{04FF}]"` → must print nothing.
10. Update the docs that state the changed rules, minimally and truthfully: the pending-guard and home-loft wording
    and cited test names in `README.md`, `docs/ASSUMPTIONS.md`, `docs/ARCHITECTURE.md`, `docs/adr/0003-*.md`,
    `docs/adr/0004-*.md`; add one row to the "what the checks caught" table in `docs/AI_WORKFLOW.md` for the
    final review (stack overflow on a long ring chain; pending forever on another timer). Update the three test
    counts in README/ADR 0006 to the numbers you actually get.

No git write commands. Do not start/stop the compose stack; `docker compose build` is allowed.
`dotnet format whitespace --verify-no-changes` clean on all projects at the end.
Report per AGENTS.md §9: each item done/skipped, test that pins it, final test output tails.
