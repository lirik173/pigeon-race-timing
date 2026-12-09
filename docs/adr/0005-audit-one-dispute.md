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
- findings, each with `code`, `severity`, `timer_id`, `seqs` and a message. Severity `error`: `CLOCK_REGRESSION`,
  `TRUE_TIME_REGRESSION`. Severity `warning`: `CHECK_MISMATCH`, `PRE_OUTAGE_DEVIATION`, `UNCHECKED_SEGMENT`,
  `CONFLICTING_DUPLICATE`, `IMPLAUSIBLE_SPEED`, `VALUE_OUT_OF_RANGE` (SPEC §4.0), and two codes the code adds for the
  "ignored/omitted + finding" rules of SPEC §4.2 and §4.5: `AMBIGUOUS_RING`, `MISSING_DISTANCE`. Severity `info`:
  `SEQ_GAP`, `UNKNOWN_RING_AT_LOFT`.
- per entry also `home_timer_known` (SPEC §4.3) and, for `pending_clock`, the unknown-time arrivals that keep it
  pending.

The audit and the results are one computation (`RaceCalculator.Compute`); findings do not change results
(`FindingTests.Findings_do_not_change_results`). Each finding code has a `FindingTests.Finding_<CODE>_…` test, except
`AMBIGUOUS_RING` (`ResultRuleTests.Rule_4_2_ambiguous_component_is_ignored_with_finding`), `MISSING_DISTANCE`
(`ResultRuleTests.Rule_4_5_missing_or_non_positive_distance_is_omitted_with_finding`) and `VALUE_OUT_OF_RANGE`
(`TotalityTests`). The live simulator has one cheating loft, so that the audit has something to show: on each race
day it either sets its clock back before its finishes (caught by the judge's after-race check as
`PRE_OUTAGE_DEVIATION` or `CHECK_MISMATCH`) or rewinds single finishes behind an earlier event (`CLOCK_REGRESSION`).
`GeneratorTests.Every_live_cheat_leaves_in_the_event_stream_the_evidence_an_audit_rule_keys_on` checks that the
evidence is in the event stream; that the real `/audit` then shows it is checked only by looking at the live stack.

## Alternatives

- Fastest bird of the season, reliability, weather: these need season statistics or data the protocol does not provide
  (weather). Explicitly not done (SPEC §5, non-goals).
- Automatically "punish" suspicious timers by changing results: this would mix the result rules with heuristics.

## Consequences: what the audit will not catch

- A timer that invented a `power_on` and then itself sent a `clock_check` with the `true_time` it wanted: the protocol cannot
  tell it from a judge's check, and nothing authenticates the sender.
- A clock set back with no later independent check in the same segment: there is nothing to compare it with.
- Small rewinds that keep each event after the previous event's clock: the clock never goes backwards, so there is no
  `CLOCK_REGRESSION`.
- A whole segment shifted consistently together with its check: the offsets agree, so there is no `CHECK_MISMATCH`.
- A hidden finish (an arrival the timer never sends): at most a `SEQ_GAP` hint.
- Ring-replacement tricks: a `ring_replaced` is the owner's word; one that links a fast un-entered bird to an entered
  ring is accepted.
- Flagging is not correcting. A clock set back before the first outage gives `PRE_OUTAGE_DEVIATION`, but segment 0 is
  trusted (ADR 0003), so the published speed stays wrong; a rewound finish is flagged and still ranked with the rewound time.
- `SEQ_GAP` is only a hint that events are still in flight, not proof of cheating: the task guarantees only that `seq` increases,
  not a step of 1.
