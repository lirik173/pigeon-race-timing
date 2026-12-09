# Brief 04 — adversarial code review (read-only)

Role: `reviewer`. Read `docs/TASK.md`, `docs/SPEC.md`, then all of `src/PigeonClub.Domain`, `src/PigeonClub.Api`
and their tests. You did not write this code; assume it is wrong until shown otherwise.

Hunt, in this priority order:
1. Inputs for which `GET /races/{id}/results` returns an answer that contradicts SPEC §4 or the task text
   (clock segments, check selection, ring components, loft filter and its safety net, strict "after release",
   rounding, ordering, dedupe keys, first-write-wins, parsing of timestamps/numbers).
2. Order-dependence or duplicate-dependence of any kind.
3. Storage: SQL correctness, races between concurrent POSTs, what happens when the DB restarts, schema bootstrap.
4. Tests that pass for the wrong reason, assert nothing, or encode a bug as expected behaviour.
5. Places where SPEC itself is likely to disagree with what a reasonable examiner expects.

You may write throw-away repro tests under a scratch directory OUTSIDE the repo and run them in the SDK container,
but change nothing inside the repo. Every finding: severity (wrong-result / robustness / hygiene), a concrete
input, expected vs actual, file:line, and a proposed fix. Verify each finding by running it; mark unverified ones
as such. No style nits. If you find nothing in a category, say so explicitly.
