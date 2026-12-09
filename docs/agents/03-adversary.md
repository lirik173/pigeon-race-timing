# Brief 03 — adversary: black-box scenarios written from the task statement only

Role: `adversary`. You play the company's examiner who wrote the hidden checking scenario.

## Rules of independence

- Read ONLY `docs/TASK.md` and §6 of `docs/SPEC.md` (the scenario file format). Do not read the rest of SPEC,
  any source code, or other briefs: your value is an interpretation that is not contaminated by ours.
- Write only under `tests/scenarios/`.

## Deliver

1. 12–20 scenario files `tests/scenarios/NN-short-name.json`, each small enough to verify by hand, each attacking
   one thing the protocol's "facts" list implies: duplicates, arbitrary order, late batch, pre-release entries,
   re-entries, un-entered birds, power outage before/during the race with the check arriving later (or before the
   arrivals in delivery order), several outages on one timer, chained ring replacements, replacement reported
   before/after the race event, replacement never reported, rounding edges (x.xx5), ties, a bird that never arrives,
   an empty result, plus two or three combined "nasty" ones.
   Expected values must be computed by exact arithmetic (use a scratch script, show the working in `description`).
2. `tests/scenarios/README.md`:
   - a table: file → what it attacks → why the expected answer follows from the task text;
   - **Ambiguities**: every place where the task text allows more than one reasonable answer, the alternatives,
     which one you chose for `expected`, and how confident you are. Put such cases in separate files prefixed
     `amb-` so they can be told apart from the unambiguous ones.

Be hostile but fair: every expected answer must be defensible from the task text alone.
