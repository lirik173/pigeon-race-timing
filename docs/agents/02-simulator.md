# Brief 02 — simulator + independent oracle + verify CLI

Role: `sim`. Read `AGENTS.md`, `docs/TASK.md`, `docs/SPEC.md` (especially §6 and §7) first.

## Deliver

1. `src/PigeonClub.Simulator` — console app, no reference to `PigeonClub.Domain` or `PigeonClub.Api`.
   - World model: lofts with timers, birds with rings, a season of race days. For every race the generator first
     decides the *truth* (who flew, true arrival instants, outages, ring changes) and only then derives
     (a) the protocol events a real timer/club/owner would emit and (b) the expected results, straight from the truth.
   - `run` mode for docker compose (SPEC §7): waits for `APP_URL/health`, then sends races forever, retrying on errors.
   - `verify` mode (SPEC §7) — the reviewer's and our own checking tool. Clear diff output per race, exit code ≠ 0 on mismatch.
     `--generate` must also be able to dump the generated scenario to a file in SPEC §6 format (`--out`).
   - A delivery-chaos layer applied on top of any scenario in verify mode (`--chaos seed`): shuffle, duplicate,
     hold back one timer's events and flush them at the end. Results must be identical with and without chaos.
2. `src/PigeonClub.Simulator/Dockerfile` — multi-stage, multi-arch safe, build context = repo root,
   satisfies the compose contract in SPEC §2 (the compose file itself is written by the `core` agent).
3. `tests/PigeonClub.Simulator.Tests` — determinism (same seed → same bytes), per-timer `seq` strictly increasing
   and true time increasing with `seq`, every fault type from SPEC §7 actually occurs within N generated races,
   and hand-checked expected results for at least two tiny generated races (so the oracle itself is tested).

## The app is being written in parallel

You cannot call the real app while you work. Build a ~50-line fake HTTP server inside the test project only if you
need one for the sender/retry logic. Do not implement the result algorithm in production simulator code — truth
comes from the world model.

## Subtle points you must get right (the oracle is useless if it is wrong)

- After an outage the timer clock restarts from an arbitrary reset value and keeps running at the right rate;
  `power_on` carries the reset clock; `clock_check` carries (clock, true_time) and does not change the clock.
- Expected results contain only entered birds whose home-loft timer recorded an entry strictly after release;
  ring = the ring written in `entries`, even if the bird now wears a new one.
- If a ring replacement is never reported, the app cannot know → that bird is expected to be absent.
  If reported late (after the race events), it is expected to be present.
- If an outage segment never gets a `clock_check` in the scenario, arrivals in it are expected absent — in
  generated verify scenarios always emit the check eventually.
- Speed: metres / minutes, decimal arithmetic, 2 places, midpoint away from zero; sorted fastest first, ties by ring.
- Keep generated speeds realistic (roughly 800–1600 m/min) and arrival times on whole seconds.
