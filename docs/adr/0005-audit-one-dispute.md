# ADR 0005. One dispute: which loft is tampering with the time; audit and timer findings

Status: accepted (SPEC §5).

## Context

The club has several disputes, and the task values one closed thoroughly over several shallow ones. The required results
already need clock correction, so we already have data about each timer's behaviour.

## Decision

`GET /races/{race_id}/audit` and the page at `GET /` explain every result and every "non-result":

- for each entry: the status (`finished`, `pending_clock`, `not_arrived`, `no_distance`) and the evidence: timer,
  `seq`, raw `clock`, segment, offset, the check used, true time, flight time, speed, the ring the
  bird was identified by;
- ignored arrivals with a reason (`before_release`, `re_entry`, `not_entered`, `foreign_loft`,
  `clock_unknown`, `ambiguous_ring`);
- timer findings: `CLOCK_REGRESSION`, `TRUE_TIME_REGRESSION`, `CHECK_MISMATCH`,
  `PRE_OUTAGE_DEVIATION`, `UNCHECKED_SEGMENT`, `SEQ_GAP` (only `info`), `CONFLICTING_DUPLICATE`,
  `IMPLAUSIBLE_SPEED`, `UNKNOWN_RING_AT_LOFT`, and also `VALUE_OUT_OF_RANGE` (SPEC §4.0).

The audit and the results are one computation (`RaceCalculator.Compute`); findings do not change results
(`FindingTests.Findings_do_not_change_results`). The live simulator has one cheating loft, so that the audit has
something to show.

## Alternatives

- Fastest bird of the season, reliability, weather: these need season statistics or data the protocol does not provide
  (weather). Explicitly not done (SPEC §5, non-goals).
- Automatically "punish" suspicious timers by changing results: this would mix the result rules with heuristics.

## Consequences: what the audit will not catch

- A timer that invented a `power_on` and then itself sent a `clock_check` with the `true_time` it wanted: the protocol cannot
  tell it from a judge's check, and nothing authenticates the sender.
- A constant small rewind between the judge's checks: if the clock never goes backwards within a segment and the checks
  are consistent, there are no signs.
- `SEQ_GAP` is only a hint that events are still in flight, not proof of cheating: the task guarantees only that `seq` increases,
  not a step of 1.
