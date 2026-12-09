# Brief 10 — README, ADRs, AI-workflow write-up (English)

Role: `docs`. Owns `README.md`, `docs/adr/*.md`, `docs/AI_WORKFLOW.md`, `docs/ASSUMPTIONS.md`. Reads everything.
Audience: a reviewer with 30 minutes and a clean machine with Docker, then the CEO and CTO in an interview.
Language: English, plain, short sentences, no marketing, no emoji.
Every claim must be checkable in the repo; never state that something works unless a file, test or script shows it.
If a fact is not in the repo, leave it out — do not invent numbers, durations or names.

## README.md (one screen first, details below)
1. What it is (3 sentences) and the one dispute it closes ("which loft is tampering with the time") and why only one.
2. Run: `docker compose up` → what opens at http://localhost:8080, what the simulator does, how to see a cheating
   loft in the audit page. Stop / persistence (`down` keeps data, `down -v` wipes).
3. Check it: `scripts/test.sh`, `scripts/e2e.sh`, `verify` against your own scenario file (exact commands, taken
   from the scripts and the simulator CLI — read them, do not guess).
4. Protocol summary: endpoints, response codes, the extra endpoints.
5. "How a result is computed" — the rules of SPEC §4 in 8–10 lines with one worked numeric example of clock correction.
6. Table of decisions with links to ADRs. Link to ASSUMPTIONS.
7. "What is missing / what I would do next" — honest: read the "not verified / not done" parts of the reviews and SPEC
   non-goals; include: arm64 images built in CI only (not run locally), CI workflow never executed, Postgres store
   covered by e2e script rather than unit tests, mid-stream results are provisional, audit limits (a faked outage
   followed by a self-reported `clock_check` cannot be caught; a constant small rewind between judge checks neither),
   no auth, `/races` recomputes reports.
8. Repo map (one line per top-level folder).

## docs/ASSUMPTIONS.md
Every place where the task text is silent or ambiguous, as a table: question → alternatives → what we chose → why
→ where it is tested. Sources: SPEC §3–§4 (incl. "revision 2" notes), `tests/scenarios/README.md` Ambiguities,
the three review files. Must include: timer↔loft mapping, clock_check reads vs sets, segment 0 trust,
unchecked segment, strict "after release", rounding mode, tie order, unknown race 404, first-write-wins,
race_id on arrivals, unreported ring replacement.

## docs/adr/ (short ADRs: context, decision, alternatives considered, consequences)
0001 stack (.NET 10 + PostgreSQL; the team's main stack is .NET; LTS; multi-arch official images)
0002 append-only event log, results derived on read by a pure function (vs incremental projections)
0003 clock correction model (segments by power_on, offset from the segment's check, segment 0 = 0, pending guard)
0004 bird identity and home loft (ring components; per-entry home timer rule and its risk)
0005 one dispute: audit trail and timer-integrity findings (and what it cannot catch)
0006 verification strategy: independent truth-based oracle + black-box adversary scenarios + reviews
     (why the simulator must not reference Domain; why the adversary was forbidden to read SPEC)

## docs/AI_WORKFLOW.md — how the work was done with agents
Reconstruct from `git log` (messages are detailed), `AGENTS.md`, `docs/agents/*.md` (the actual briefs),
`docs/reviews/*.md`. Structure: roles table (orchestrator model session; subagents core, sim, adversary, reviewer,
redteam, architect, integration, core-fix, sim-fix, docs; a separate explainer session that also ran a
cross-model review through Codex), the sequence of waves, the control rules (spec before code; disjoint file
ownership; agents never commit; orchestrator re-runs tests itself before committing; independence rules), and a
table "what the checks caught" — each real defect, who found it, how it was fixed (examples that are in the repo:
decimal misrounding in SPEC §4.5 found by the sim oracle; amb-* scenarios colliding in one store found by the
orchestrator's shared-store run; per-race loft filter found by code review and cross-model review; re-entry
published instead of pending; permanent 500 from an extreme clock_check found by both reviewers; verify treating
4xx as a warning; cheating loft invisible in the audit found by the integration agent). End with "what I would
change in the process next time" only if the repo supports it; otherwise omit.

Do not edit code, SPEC, briefs or reviews. No git commands. Other agents are still changing `src/` and `tests/`
(fix round in progress): describe behaviour from SPEC (the contract), not from code you see mid-change, and leave
test counts out — the orchestrator adds verified numbers at the end. Report per AGENTS.md §9.
