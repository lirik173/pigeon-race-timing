# Brief 09 — fix round for the simulator

Role: `sim-fix`. Owns `src/PigeonClub.Simulator`, `tests/PigeonClub.Simulator.Tests`. Read `AGENTS.md` (§8),
`docs/SPEC.md` (§4.3 and §4.4 changed, "revision 2"; §7), `docs/reviews/architecture-review.md` (items 7, 8).

1. `verify` must FAIL (exit 1) when the app rejects any event with a non-2xx final status — today a 400 is only a
   printed warning, so the checker is softer than the examiner. Test it with the in-process fake app.
2. Generator: add **foreign-loft visits** — an entered bird first enters another loft (that loft's timer records
   it with the race id) and only later its home loft; truth/expected use the home arrival. Since simulator timer
   ids equal loft ids, this exercises SPEC §4.3. Must appear in the fault counters, in the "every fault occurs"
   test and in one hand-checked race. Changing the generated stream is acceptable (state volume is disposable),
   but determinism per seed must hold.
3. Architecture-review item 7 (de-duplication, with the byte-identity proof described there — take the baseline
   AFTER step 2). Item 8 only if everything else is done and green; otherwise skip and say so.
4. Live mode: keep the cheating loft; make sure its log line points the reader to `/races/{id}/audit`.

Verify: simulator tests green in the SDK container; `docker build -f src/PigeonClub.Simulator/Dockerfile .`
succeeds. Do NOT start/stop the compose stack. Report per AGENTS.md §9.
