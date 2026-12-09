# How the work was done with AI agents

Everything is reconstructed from what is in the repository: the commit history (`git log`), `AGENTS.md`, the agent briefs
`docs/agents/*.md` (the exact texts the agents received), the reviews `docs/reviews/*.md`. Where the repository does not
show who found something, this document says so instead of guessing.

**Models.** The orchestrating Claude Code session ran on Claude Mythos 5.2 (the `Co-Authored-By` trailer of every
commit). The subagents were launched from it with the Opus model option.

**Time and history.** The original task text is not in the repository (see `docs/TASK.md`). The published history was
rewritten only to remove that text and the earlier non-English drafts of the documents; every commit was kept as a
separate commit, and the rewrite preserved author and committer dates, so the timestamps are the original ones
(`git log --format=%aI`). The first commit (83b532f) is dated 2026-12-09T15:40:32+02:00; the last commit before this
polish round (4303e7b, which issued brief 12) is dated 2026-12-09T18:02:38+02:00. Agents ran in parallel, which is
why several commits are minutes or seconds apart (3503a37 and 0f59885 are one second apart). After the rewrite two
commits are empty, `docs/TASK.md: the task text is not published` (ddeda2a) and `Docs: everything in English`
(c1e6d9c), because the content they changed no longer exists in earlier commits. The first commits' `AGENTS.md` still
tells agents to read the task text in `docs/TASK.md`, and they did. Hashes are stable now, so the waves below cite them.

## Roles

| Role | Who | What it did | Brief |
|---|---|---|---|
| orchestrator | the Claude Code session | Wrote SPEC before the code, the briefs and `AGENTS.md`; split the files between roles; re-ran the tests and `verify` itself before every commit; wrote SPEC revisions 2 and 3; was the only one who committed | — |
| `core` | subagent | Built Domain, Api, the PostgreSQL store, `docker-compose.yml`, the Domain and Api tests | `01-core.md` |
| `sim` | subagent | Built the timer simulator, the truth-based oracle, the CLI `verify` and the chaos layer | `02-simulator.md` |
| `adversary` | subagent | Wrote the black-box scenarios `tests/scenarios/*.json` and the list of ambiguities; did not see SPEC (except the file format) or the code | `03-adversary.md` |
| `reviewer` | subagent | Adversarial code review, read-only | `04-review-code.md` |
| `redteam` | subagent | Attacked the running stack over HTTP, knowing only the task | `05-redteam-blackbox.md` |
| `integration` | subagent | Built the audit page, `scripts/test.sh`, `scripts/e2e.sh`, CI; made scenario ids unique | `06-ui-ci-scripts.md` |
| `architect` | subagent | Architecture and code quality review, refactoring plan, read-only | `07-review-architecture.md` |
| `core-fix` | subagent | Fixed Domain and Api from the reviews and SPEC revision 2, then applied the refactoring plan | `08-fix-core.md` |
| `sim-fix` | subagent | Fixed the simulator; later a second pass reworked the cheating loft | `09-fix-sim.md` (the second pass has no brief file) |
| `docs` | subagent | Wrote the first draft of README, ADRs, assumptions, architecture and this document | `10-docs.md` |
| docs fact-check | subagent | Checked every statement of the documents against the code, tests and scripts and corrected them | no brief file |
| final reviewer | agent | Pre-publication review of the whole repository, read-only, with probes on a copy of the tree (`docs/reviews/final-review.md`) | no brief file |
| `final-fix` | subagent | Fixed final-review findings 1–11 and implemented SPEC revision 3 | `11-final-fix.md` |
| cold-read reviewer | agent | Read the published repository as a reviewer with 30 minutes; its report is not in the repository, brief 12 lists what it found | no brief file |
| `polish` | subagent | Made stored events always readable and corrected the documents after the cold read | `12-submission-polish.md` |
| explainer | separate session | Explained decisions and ran a cross-model review of gaps through the Codex CLI; its note is not in the repository | — |

## Waves

The order below is the commit order.

1. **Specification before code** (83b532f, "Orchestrator: engineering spec, agent instructions and briefs").
   The orchestrator wrote the engineering contract (`docs/SPEC.md`), `AGENTS.md` and the briefs. Decisions were fixed
   before the first line of code: the stack, an event log with computation on read, the semantics of the clock, rings
   and loft, the audit as the one closed dispute, a shared scenario format, the simulator contract.
2. **Parallel build** (3503a37, 0f59885, 9c1287a). `adversary`, `sim` and `core` worked at the same time in separate
   parts of the tree. Before committing `core`, the orchestrator ran the Domain and Api tests (54 and 45 at that
   time), the scenarios and `verify --generate` with and without chaos (commit message of 9c1287a).
3. **Reviews and integration** (507982f, c31fcee). The quality bar went into `AGENTS.md` §8. In parallel:
   `reviewer`, `redteam`, `architect`, `integration`, and the cross-model review in the explainer session. Result:
   SPEC revision 2 (home loft per entry, the `pending_clock` guard, segment 0 = 0, totality). `sim-fix` (brief 09)
   made `verify` fail on rejected events, added foreign-loft visits and refactored the simulator with byte-identical
   output.
4. **Documentation draft** (3640281, ddeda2a, 76b999d). `docs` wrote the first draft from SPEC while the fix round
   was still running; `docs/TASK.md` explains why the task text is absent.
5. **Cheating loft rework** (db85de7). The second `sim-fix` pass added two cheat variants (clock set back before the
   finishes; single finishes rewound behind an earlier event), each chosen so that an audit rule can see it;
   `verify --generate` stayed cheat-free and byte-identical. The orchestrator re-ran the 44 simulator tests.
6. **Translation** (c1e6d9c). The documents were drafted in another language; the published history keeps only the
   English versions, so this commit is now empty.
7. **Core fix round** (a48254e). `core-fix` worked from brief 08: behaviour changes first, each pinned by a named
   test, then the refactoring items 1–6 of the architecture review. Re-run by the orchestrator: Domain 70/70,
   Api 72/72, Simulator 44/44.
8. **Documentation fact-check** (49b1bf5). The documents were checked against the code: stale statements from the
   SPEC-based draft were corrected, and the invariants and assumptions that had said "no test" were made to cite the
   tests added in the fix round.
9. **Final review, SPEC revision 3, final fix round** (bd525dd, 2680bb7). The final reviewer found one blocker and
   eleven other findings; the orchestrator wrote SPEC revision 3 and brief 11; `final-fix` fixed findings 1–11.
   Re-run by the orchestrator: Domain 79/79, Api 86/86, Simulator 44/44.
10. **Published, first CI run, cold read, this polish** (4303e7b and the commit after it). The repository was
    published; CI ([run 48342422829](https://github.com/lirik173/pigeon-race-timing/actions/runs/48342422829)) passed
    on 2680bb7. A cold-read reviewer then read the repository as a hiring reviewer would; the orchestrator turned its
    findings and one defect of its own into brief 12, which `polish` carried out.

## Control rules

- **SPEC first, then code.** SPEC is the contract. An agent that disagrees with a decision implements it as written and reports
  the objection (SPEC, introduction; `AGENTS.md` §6, §9).
- **Disjoint files.** Each role owns its own paths (SPEC §2, "Owns" in the briefs) and does not change other roles' files.
- **Agents do not commit.** No `git commit`, `add`, branches (`AGENTS.md` §3). Only the orchestrator commits.
- **The orchestrator re-runs the checks itself** before a commit, rather than trusting the agent's report (the commit
  messages of waves 2, 5, 7 and 9 give the re-run counts).
- **The agent's report is honest.** What was done, which commands verified it, what was NOT verified, where SPEC is ambiguous
  (`AGENTS.md` §9). A test is not weakened to make it pass (`AGENTS.md` §6).
- **Independence of the checks.** The simulator does not reference Domain (the oracle comes from the world's truth, SPEC §2).
  `adversary` and `redteam` did not read SPEC or the code. The reviewers only read and ran experiments outside the repository.
- **Build only in Docker** (`AGENTS.md` §4): the host has .NET 9, the project is .NET 10, and the reviewer has only Docker.

## What the checks caught

| Defect | Who found it | How it was fixed |
|---|---|---|
| SPEC §4.5 said to divide seconds by 60 and then divide the distance; in `decimal` this is inexact and rounds x.xx5 the wrong way (d=102517 m, s=4960 s: 1240.12 instead of 1240.13) | the `sim` agent's oracle (commit messages of wave 2) | SPEC §4.5: multiply first, divide once; `ResultRuleTests.Rule_4_5_multiply_first_then_divide_once_exact_midpoint_1240_125_rounds_to_1240_13`, `OracleHandCheckedTests.Literal_spec_formula_in_decimal_misrounds_some_exact_midpoints` |
| The `amb-*` files reused `(timer_id, seq)` pairs across files; each passed on its own, but in one database the first version won | orchestrator, a run of all scenarios into one database (commit message of wave 2) | Brief 06: ids were made globally unique without changing times or speeds; `ScenarioCompositionTests` |
| The loft filter was switched on for the whole race if even one timer had a loft's name; birds from other lofts silently disappeared | the cross-model review, which ran in the separate explainer session through the Codex CLI (its note is not in the repository), and independently code review #10 in `docs/reviews/code-review.md` | SPEC §4.3 revision 2: a decision per entry; `ResultRuleTests.Rule_4_3_home_loft_is_decided_per_entry_timers_L1_and_T2_both_ranked`; the audit field `loft_filter_applied` was replaced by per-entry `home_timer_known` |
| A check of a new segment, while `power_on` was still in flight, was applied as a segment-0 check and gave a false provisional result | red team (P7), also code review (#12) | SPEC §4.1 revision 2: segment 0 always has offset 0, a discrepancy is only a finding; `ClockCorrectionRuleTests.Rule_4_1_check_of_a_segment_whose_power_on_is_in_flight_is_not_applied_to_pre_outage_arrivals`; scenario `amb-05` now expects 1250.00 |
| A bird was published by a later re-entry, although the first arrival after release still had an unknown time | the repository does not record who found it (SPEC revision 2) | SPEC §4.4 revision 2: the `pending_clock` guard; `ResultRuleTests.Rule_4_4_pending_guard_…` |
| One `clock_check` with an absurd value made `/results` and `/audit` return `500` forever (the first version wins, so a corrected repeat event does not help) | code review (#1) and red team (P1) independently | SPEC §4.0 "totality": such a time is unknown, finding `VALUE_OUT_OF_RANGE`; `TotalityTests`, `RobustnessTests.Rule_4_0_…` |
| An absurd distance broke the race and the whole `GET /races`; on the live volume `GET /races` returned `500` because of the red team's events | code review (#2); the `integration` agent's report (brief 08, addendum) | SPEC §4.0; `TotalityTests.Rule_4_0_speed_overflow_makes_the_loft_distance_missing_with_finding` |
| `verify` only printed a warning when the application rejected an event with `4xx`, that is, the check was softer than the checker | stated in brief 09 (written by the orchestrator) | `verify` returns code 1 on any rejected event; `HttpTests.Verify_fails_with_exit_1_when_the_app_rejects_an_event_even_if_results_match` |
| `ScenarioTests` compared speeds after formatting to two places and accepted any status < 500 | code review (#9) | Brief 08: require `2xx` for every event, compare the number exactly; `ScenarioResultsTests` |
| NUL and a lone surrogate in a string → `500`; one bad distance rejected the whole race; an arrival without `race_id` → `400`; a `race_id` with `/` could not be read; database unavailable → a bare `500` | code review (#3–#6), red team (P2, P3, P5) | Brief 08, step 1.5; `RobustnessTests` (one test per item) |
| The cheating loft's falsified clocks did not leave evidence that an audit rule keys on (commit message of wave 5) | the `integration` agent, while checking the audit page on live data (agent reports are not stored in the repository; brief 10 records the finding, and brief 08's addendum quotes the same agent's report) | Second `sim-fix` pass (wave 5): two cheat variants, `GeneratorTests.Every_live_cheat_leaves_in_the_event_stream_the_evidence_an_audit_rule_keys_on`; the log points to `/races/{race_id}/audit` (`HttpTests.Live_log_points_the_reader_to_the_audit_of_every_race_with_a_rewound_finish`) |
| The documentation, drafted from SPEC during the fix round, said "no test" where tests now exist and described behaviour that had changed; the adversary's scenario 14 description gives 714.29 for the wrong-segment alternative where the arithmetic gives 769.23 | docs fact-check (wave 8) | Documents corrected; ADR 0003 notes the slip (the scenario's expected values were right) |
| A `ring_replaced` chain of 100 000 edges sent in the worst order overflowed the stack and crashed the process (no handler can catch it); a bird stayed `pending_clock` forever when its unknown-time arrival was on another timer than the finish, although that timer already proved it pre-release | final pre-publication review (#1, #2, #3; `docs/reviews/final-review.md`) | Brief 11: iterative ring-root lookup, `TotalityTests.Rule_4_0_a_100000_edge_ring_chain_in_the_worst_order_does_not_overflow_the_stack`; SPEC §4.4 revision 3 (timer-agnostic guard), `ResultRuleTests.Rule_4_4_pending_guard_unknown_candidate_on_another_timer_provably_pre_release_is_irrelevant` and its siblings |
| The README said CI had never run, although run 48342422829 had passed; the first screen of the README had no quick start | the cold-read reviewer (brief 12) | Brief 12: quick start and reading order at the top of `README.md`; the CI statements in `README.md` and ADR 0001 now cite the run |
| `GET /races` answered `500` on a database holding rows stored before the 512-byte id limit, because the PostgreSQL store re-parsed stored bodies with the ingestion parser | the orchestrator, opening the audit page on a database with pre-limit rows | Brief 12 item 1: `EventParser.ParseIncoming` (ingestion) and `EventParser.DecodeStored` (stored bodies, no ingestion-only limits); SPEC §4.0; `docs/ARCHITECTURE.md` invariant 15; `EventParserTests.Rule_4_0_a_600_byte_id_is_rejected_at_ingestion_and_returned_when_decoding_a_stored_body` |

## What I would change in the process next time

- Require in SPEC §6 from the start that **all** ids are unique across scenario files, not only `race_id`. The
  `amb-*` collision was found only in the shared run, and SPEC §6 was updated only in the polish round.
- Put a test against the real PostgreSQL store into the `core` brief from the start: the code review (#8) found that the whole
  `ON CONFLICT` and conflict-recording path had been checked only by hand. It is still covered only by `scripts/e2e.sh`.
- Write the documentation after the fix round, not in parallel with it: the draft written from SPEC went stale on
  several points and needed a separate fact-check pass.
