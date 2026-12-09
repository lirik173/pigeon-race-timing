# ADR 0006. Verification strategy: independent oracle, black box, reviews

Status: accepted (SPEC §2, §6, §7; briefs `docs/agents/02`–`07`).

## Context

Correctness is checked with a hidden scenario with faults. We see neither the scenario nor how its author
read the ambiguous parts of the task. The code was written by AI agents; a test written by the same
agent from the same SPEC repeats the same mistake.

## Decision

Three independent sources of the "correct answer", plus reviews:

1. **Truth-based oracle (the `sim` agent).** The generator first decides what really happened (who flew, the true
   arrival moments, outages, ring replacements), and only then derives the protocol events and the expected
   results from it. The simulator **does not reference** `PigeonClub.Domain`: if it used the application's algorithm,
   it would confirm its own mistakes. `verify --chaos` shuffles, duplicates and delays events; the answer must not
   change.
2. **Black-box scenarios (the `adversary` agent).** The agent was forbidden to read SPEC (except the file format in §6) and
   the code. This way the scenarios reflect a reading of the task not contaminated by our decisions. Ambiguous cases were put
   into separate `amb-*` files with alternatives and a confidence level.
3. **Reviews.** An adversarial code review (`docs/reviews/code-review.md`), a red team over HTTP that knew only the task
   (`docs/reviews/redteam-report.md`), an architecture review (`docs/reviews/architecture-review.md`), and also
   a cross-model review in a separate session.

The oracle and the scenarios are run by two scripts: `scripts/test.sh` (all test projects: Domain 79, Api 86 including
every scenario file against an in-memory store, Simulator 44 including hand-checked oracle races; all passing at the
final commit) and `scripts/e2e.sh` (real stack with PostgreSQL, `verify --generate` with and without chaos,
`verify --dir tests/scenarios`, restart). The reviews are documents, not scripts.

## Alternatives

- Only unit tests from the author of the code: these do not catch mistakes in SPEC itself. The oracle found the wrong
  rounding written into SPEC §4.5.
- Snapshot (golden) tests from the application's responses: these lock in the current bugs.

## Consequences

- A mismatch between the oracle and the application means a bug either in the code or in SPEC; the orchestrator investigates it, not the agent
  that writes the code (AGENTS.md §6: a test is not weakened).
- The `amb-*` scenarios record our choice where the checker may think otherwise; the decisions are in `docs/ASSUMPTIONS.md`.
- The scenarios must be compatible in one database (ids unique across files); this is checked by
  `ScenarioCompositionTests`.
