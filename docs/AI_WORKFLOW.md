# How the work was done with AI agents

Everything is reconstructed from what is in the repository: the commit history (`git log`), `AGENTS.md`, the agent briefs
`docs/agents/*.md` (the exact texts the agents received), the reviews `docs/reviews/*.md`.

## Roles

| Role | Who | What it did | Brief |
|---|---|---|---|
| orchestrator | orchestrator (Claude Code), main session | Wrote SPEC before the code, the briefs and `AGENTS.md`; split the files between roles; re-ran the tests and `verify` itself before every commit; made changes to SPEC (revision 2); the only one who commits | — |
| `core` | subagent, Claude Opus | Domain, Api, PostgreSQL store, `docker-compose.yml`, Domain and Api tests | `01-core.md` |
| `sim` | subagent, Claude Opus | Timer simulator, truth-based oracle, CLI `verify`, chaos layer | `02-simulator.md` |
| `adversary` | subagent, Claude Opus | Black-box scenarios `tests/scenarios/*.json` and the list of ambiguities; did not see SPEC or the code | `03-adversary.md` |
| `reviewer` | subagent, Claude Opus | Adversarial code review, read-only | `04-review-code.md` |
| `redteam` | subagent, Claude Opus | Attack over HTTP on the running stack, knowing only the task | `05-redteam-blackbox.md` |
| `integration` | subagent, Claude Opus | Audit page, `scripts/test.sh`, `scripts/e2e.sh`, CI, uniqueness of ids in scenarios | `06-ui-ci-scripts.md` |
| `architect` | subagent, Claude Opus | Architecture and code quality review, refactoring plan, read-only | `07-review-architecture.md` |
| `core-fix` | subagent, Claude Opus | Round of Domain and Api fixes based on the reviews and SPEC revision 2 | `08-fix-core.md` |
| `sim-fix` | subagent, Claude Opus | Round of simulator fixes | `09-fix-sim.md` |
| `docs` | subagent, Claude Opus | README, ADRs, assumptions, architecture, this document | `10-docs.md` |
| explainer | separate session | Explanations of decisions and a cross-model review of gaps through Codex | — |

## Waves

1. **Specification before code** (commit `04112d7`). The orchestrator recorded the task (verbatim; the text has been removed from the public repository, see `docs/TASK.md`), the engineering contract
   (`docs/SPEC.md`), `AGENTS.md` and the briefs. Decisions were fixed before the first line of code: the stack, an event log with
   computation on read, the semantics of the clock, rings and loft, the audit as the one closed dispute, a shared
   scenario format, the simulator contract.
2. **Parallel build** (commits `0028c6c`, `b96a8f4`, `f50e3cb`). `adversary`, `sim` and `core` worked
   at the same time in separate parts of the tree. The orchestrator ran the Domain and Api tests, the scenarios and
   `verify --generate` with and without chaos, and only then committed.
3. **Reviews and integration** (commits `3b56028`, `5332208`). The quality bar is in `AGENTS.md` §8. In parallel:
   `reviewer`, `redteam`, `architect`, `integration`; a cross-model review in the explainer session. As a
   result, SPEC revision 2 (loft per entry, the `pending_clock` guard, segment 0 = 0,
   totality). `sim-fix` fixed the simulator.
4. **Fix round and documentation.** `core-fix` from brief 08, `docs` from brief 10.

## Control rules

- **SPEC first, then code.** SPEC is the contract. An agent that disagrees with a decision implements it as written and reports
  the objection (SPEC, introduction; `AGENTS.md` §6, §9).
- **Disjoint files.** Each role owns its own paths (SPEC §2, "Owns" in the briefs) and does not change other roles' files.
- **Agents do not commit.** No `git commit`, `add`, branches (`AGENTS.md` §3). Only the orchestrator commits.
- **The orchestrator re-runs the checks itself** before a commit, rather than trusting the agent's report (commit `f50e3cb`).
- **The agent's report is honest.** What was done, which commands verified it, what was NOT verified, where SPEC is ambiguous
  (`AGENTS.md` §9). A test is not weakened to make it pass (`AGENTS.md` §6).
- **Independence of the checks.** The simulator does not reference Domain (the oracle comes from the world's truth, SPEC §2).
  `adversary` and `redteam` did not read SPEC or the code. The reviewers only read and ran experiments outside the repository.
- **Build only in Docker** (`AGENTS.md` §4): the host has .NET 9, the project is .NET 10, and the reviewer has only Docker.

## What the checks found

| Defect | Who found it | How it was fixed |
|---|---|---|
| SPEC §4.5 said to divide seconds by 60 and then divide the distance; in `decimal` this is inexact and rounds x.xx5 the wrong way (d=102517 m, s=4960 s: 1240.12 instead of 1240.13) | the `sim` agent's oracle | SPEC §4.5: multiply first, divide once; test `Rule_4_5_multiply_first_then_divide_once_exact_midpoint_1240_125_rounds_to_1240_13` |
| The `amb-*` files reused `(timer_id, seq)` pairs across files; each passed on its own, but in one database the first version won | orchestrator, a run of all scenarios into one database | Brief 06: ids were made globally unique without changing times or speeds; `ScenarioCompositionTests` |
| The loft filter was switched on for the whole race if even one timer had a loft's name; birds from other lofts silently disappeared | code review (#10) and cross-model review | SPEC §4.3 revision 2: a decision per entry; brief 08 |
| A check of a new segment, while `power_on` was still in flight, was applied as a segment-0 check and gave a false provisional result | red team (P7), also code review (#12) | SPEC §4.1 revision 2: segment 0 always has offset 0, a discrepancy is a finding |
| A bird was published by a later re-entry, although the first arrival after release still had an unknown time | SPEC revision 2 (the source is not stated in the repository) | SPEC §4.4 revision 2: the `pending_clock` guard; brief 08 |
| One `clock_check` with an absurd value made `/results` and `/audit` return `500` forever (the first version wins, so a corrected repeat event does not help) | code review (#1) and red team (P1) independently | SPEC §4.0 "totality": such a time is unknown, finding `VALUE_OUT_OF_RANGE`; brief 08 |
| An absurd distance broke the race and the whole `GET /races`; on the live volume `GET /races` returned `500` because of the red team's events | code review (#2); the `integration` agent on the live volume | SPEC §4.0; brief 08 |
| `verify` only printed a warning when the application rejected an event with `4xx`, that is, the check was softer than the checker | brief 09 (orchestrator) | `verify` returns code 1 on any rejected event (`Cli.Usage`, `Cli.ExitCode`) |
| `ScenarioTests` compared speeds after formatting to two places and accepted any status < 500 | code review (#9) | Brief 08: require `2xx` for every event, compare the number exactly |
| NUL and a lone surrogate in a string → `500`; one bad distance rejected the whole race; a `race_id` with `/` could not be read; database unavailable → a bare `500` | code review (#3–#5), red team (P2, P3, P5) | Brief 08, step 1.5 |
| The cheating loft was not visible in the audit | the `integration` agent | The simulator log points to `/races/{race_id}/audit`; brief 09, item 4 |

## What I would change in the process next time

- Require in SPEC §6 that **all** ids are unique across scenario files, not only `race_id`. The `amb-*`
  collision was found only in the shared run.
- Put a test against the real PostgreSQL store into the `core` brief from the start: the code review (#8) found that the whole
  `ON CONFLICT` and conflict-recording path had been checked only by hand.
