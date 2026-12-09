# Brief 05 — black-box red team over HTTP

Role: `redteam`. Read ONLY `docs/TASK.md`. Do not read SPEC or source code. The stack is already running:
app at http://localhost:8080 (`POST /events`, `GET /races/{race_id}/results`). Do not run `docker compose down`
or restart containers except `docker compose restart db` / `restart app` once each for the resilience check.
Use race ids / timer ids / rings prefixed `RT-` so you do not collide with other data. Write nothing in the repo
except `docs/reviews/redteam-report.md`. Keep scripts outside the repo.

Attack as the examiner's checking harness might behave, and as a hostile or broken sender might:
- protocol tolerance: Content-Type variations, charset, BOM, trailing newline, extra/unknown fields, field order,
  numbers as strings, huge seq, negative seq, timestamps with offsets / fractional seconds / lowercase z / no seconds,
  distances as floats or strings, empty entries, an entry whose loft has no distance, unicode rings, very long ids,
  race ids needing URL-encoding, arrays instead of objects, a batch array of events;
- semantics from the "facts": massive duplication, reverse order, results queried before the race event exists,
  results queried repeatedly while events trickle in, same event concurrently from 50 connections;
- load: 20k events as fast as possible, then latency of results;
- resilience: restart db and app mid-stream; does the sender get non-2xx (so that it would retry) and does data survive.

For every response that is 5xx, slow (>2 s), or a results answer you consider wrong by the task text: record the
exact request, the response, and why it matters. Also record what you tried that behaved well (one line each).
