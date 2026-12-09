# Red-team report (black-box over HTTP)

Status: written against the code before the fix rounds; what was fixed is listed in `docs/AI_WORKFLOW.md`.

Role: `redteam` (brief 05). Inputs read: `docs/TASK.md` and the brief only (no SPEC, no source).
Target: http://localhost:8080, stack already running (simulator posting `live2026*` events in parallel).
All test ids are prefixed `RT-`. Scripts were kept outside the repo (session scratchpad `redteam/`:
`rt.py`, `resilience.py`, `load.py`, `sem.py`, `proto.py`, `uni.py`, `race_shape.py`, `trickle.py` + curl one-liners).

Verdict: no data loss, no slowness, results correct on every realistic scenario tried. One reproducible 5xx
(datetime overflow from absurd clock_check values poisons a race's results). A few tolerance/edge decisions
worth a conscious note in the assumptions.

## Problems

### P1. `GET /results` -> 500 forever after a clock_check whose offset overflows DateTime (hostile/broken timer)

```
POST /events {"type":"race","race_id":"RT-I28086-ovp","release_at":"2026-06-01T07:00:00Z","entries":[{"ring":"RT-I28086-ovp-x","loft_id":"L"}],"distances_m":{"L":60000}}   -> 200
POST /events {"type":"power_on","timer_id":"RT-I28086-ovp-T","seq":1,"clock":"0001-01-01T00:00:00Z"}                                           -> 200
POST /events {"type":"arrival","timer_id":"RT-I28086-ovp-T","seq":2,"race_id":"RT-I28086-ovp","ring":"RT-I28086-ovp-x","clock":"9999-12-31T00:00:00Z"} -> 200
POST /events {"type":"clock_check","timer_id":"RT-I28086-ovp-T","seq":3,"clock":"0001-01-01T00:00:01Z","true_time":"9999-12-31T23:59:59Z"} -> 200
GET  /races/RT-I28086-ovp/results  -> HTTP/1.1 500 Internal Server Error, Content-Length: 0
```
Mirror case (power_on clock 9999, arrival clock 0001-01-02, clock_check clock 9999-12-31 / true_time 0001-01-01)
also -> 500 (`RT-I28086-ovn`). The bad events are accepted with 200, so the race's results endpoint stays 500
permanently; one broken timer takes down results for every bird in every race that timer reported into.
Why it matters: inputs are absurd, but the failure mode is total for the race and not recoverable via the API.
Fix idea: validate year range / max offset at ingest (reject with 4xx), or treat overflowing corrected times as
"unknown time" and skip that arrival.

### P2. DB outage surfaces as `500` with empty body (minor)
During `docker compose restart db`, 16 `POST /events` returned `HTTP 500`, `Content-Length: 0`. The sender retries
on non-2xx, so semantics are right and nothing was lost; 503 + `Retry-After` would be clearer for monitoring.

### P3. Results for a race id containing `/` are unreachable (minor)
```
POST /events {"type":"race","race_id":"RT-U25434/slash",...}  -> 200 accepted
GET  /races/RT-U25434%2Fslash/results -> 404 {"status":"unknown_race","race_id":"RT-U25434%2Fslash"}
```
The server does not decode `%2F` in the path segment, so the stored race can never be read. Either reject `/` in
race_id at ingest or decode the route value. Other encodings (`?`, `#`, space, `+`, `%25`, Cyrillic, emoji, `..`,
5000-char ids) all round-trip correctly.

### P4. Unknown race -> `404 {"status":"unknown_race"}` (decision to document, not necessarily wrong)
`GET /races/RT-S25371-nope/results -> 404`. Also returned when arrivals for the race already exist but the `race`
event has not arrived yet (`RT-S25371-C`). TASK only defines the 200 array shape; a checking harness that polls
results before the race event lands, or that does `resp.json()` and expects a list, may treat 404 as failure.
Once the race event arrives, results are correct. Consider stating this in the assumptions (or returning `[]`).

### P5. One malformed entry rejects the whole race event with 4xx (tolerance risk)
```
race with entries [{"ring":"..-R1","loft_id":"..-L1"},{}]                    -> 400 {"reason":"missing field 'ring'"}
race with entries [{"ring":"..-R1","loft_id":"..-L1"},{"ring":"..-R2"}]      -> 400 {"reason":"missing field 'loft_id'"}
race with distances_m {"..-L1": null}                                        -> 400 {"reason":"field 'distances_m...' must be a number"}
```
Then `GET results -> 404` for the race. A retrying sender will retry the same 400 forever; every valid bird of
the race is lost. Strict rejection is defensible, but skipping the bad entry (and logging it) would keep the race.
By contrast an entry whose loft has no distance, distance 0 and negative distance are accepted and that bird is
just omitted — consistent with "only birds that flew".

### P6. Same `race_id` re-sent with different content is silently ignored (decision to document)
```
race RT-S25371-K distances {L1:60000} -> accepted; arrival 60 min -> 1000
race RT-S25371-K distances {L1:90000} -> 200 {"status":"duplicate"}; results still 1000
```
First write wins, the correction is dropped with a 2xx. Same for an arrival with an already-seen
`(timer_id, seq)` but a different payload (`RT-S25371-B`: second ring silently dropped). Both are consistent with
"the same event may come several times" + "(timer_id, seq) is unique", but no way exists to correct a race.

### P7. Interim results can be temporarily wrong while events trickle in out of order (inherent, final is right)
Trickle scenario (`RT-TR25484`: 5 timers, power cut that resets the clock to a plausible 07:00, shuffled stream,
30% duplicates, race event mid-stream, 5 pollers): final results 50/50 correct, sorted, no strays, no 5xx, no
response > 2 s. Mid-stream snapshots showed e.g. `RT-TR25484-T0-B5 4000` (true 1000-ish) because an arrival
recorded on the reset clock arrived before its `power_on`. Unavoidable without seq-gap detection; mention it if
a reviewer polls during the run.

### Nits (no action needed)
- `HEAD /races/{id}/results` -> 405.
- Clock offsets outside ±14:00 (`-23:59`) and leap second `23:59:60Z` -> 400.
- Arrival clock `9999-12-31T23:59:59Z` for an entered bird -> listed with `speed_m_per_min: 0`.
- No Unicode normalisation / trimming of rings: NFD arrival vs NFC entry, trailing space, case difference do not
  match (byte-exact matching; fine, but an assumption to state).
- Two entries whose rings were both replaced to the same new ring (`x->n`, `y->n`) -> neither appears.
- Emoji in rings are output as `🐦` escapes (valid JSON).

## Resilience: `docker compose restart db` and `restart app` mid-stream

3000 arrivals (race `RT-RES-<ts>`, one bird per timer) from 4 threads, each retried every 0.2 s until 2xx.
t=3 s `docker compose restart db`, t=10 s `docker compose restart app`.
- db restart window (t=3.4–4.0 s): 16 x `500` (empty body) -> sender retried.
- app restart window (t=10.5–11.8 s): 21 x connection closed without response -> sender retried.
- After: `GET results` 200 in 0.4 s, 3000/3000 birds present, 0 wrong speeds, sorted desc. **No data loss;
  every 2xx was durable.**

## Load

20 000 arrivals (2000 birds x 10 entries each: 2 before release, first after release, 7 repeats; 200 timers;
shuffled) from 32 keep-alive connections:
- 33.6 s total, ~595 events/s, 20 000 x 200, 0 errors.
- POST latency p50 45 ms, p95 114 ms, p99 130 ms, max 704 ms; none > 2 s.
- `GET results` (2000 rows) 0.27–0.34 s over 10 calls; 2000/2000 speeds correct, sorted.
- Race with 20 000 entries accepted; results in 0.09 s.

## What behaved well (one line each)
- Same arrival from 50 concurrent connections: all 200 (`accepted`/`duplicate`), counted once.
- Same race event 50x concurrently: all 200, one race.
- Arrivals before the race event, in reverse order: correct once the race arrives.
- First arrival after release wins; arrivals before or exactly at release_at ignored; repeat entries ignored.
- Birds not in entries never appear; race with no arrivals -> `[]`.
- power_on + clock_check correction, delivered in reverse and shuffled, incl. two power cycles: exact speeds.
- Arrivals after power_on are withheld until clock_check arrives, then appear correctly.
- ring_replaced sent before/after arrival, before the race, chained (X->C2->C3), cycles and self-loops: correct, no hang.
- Ring replaced after race 1 keeps race 1 on old ring; race 2 entered with new ring works.
- Same seq on different timers both counted.
- Rounding to 2 decimals (333.33, 14285.86, 120, 1000.01 for float distance).
- Content-Type: charset, text/plain, none, form-urlencoded, uppercase, problem+json, latin1 all accepted.
- UTF-8 BOM, trailing newline, CRLF/whitespace, extra/unknown fields, field order, duplicate keys: accepted.
- seq as string, 0, negative, 1.0, 2^63-1 accepted; seq > int64 / 1e400 -> clean 400.
- Timestamps with +00:00 / +03:00 (normalised), fractional (to ns), lowercase z/t, no seconds, no zone, space separator: correct.
- Distances as float, numeric string, exponent: correct.
- Bad JSON, empty body, null, string, arrays/batch, NDJSON, comments, UTF-16, missing fields, unknown type: clean 400 with reason, never 5xx.
- 5 MB body accepted in 40 ms; chunked transfer encoding and `Expect: 100-continue` work.
- Unicode/emoji/very long (5000 char) ids and rings round-trip; `?`, `#`, space, `+`, `%25` race ids reachable.
- Results route tolerates trailing slash, query string, uppercase path.
- No response > 2 s observed in any test.
