# ADR 0003. Clock correction model

Status: accepted, changed in SPEC revision 2 (SPEC §4.1, §4.4).

## Context

Per the task, the clock runs at the right rate, and the time itself is correct until the power has gone off. An outage throws the clock off;
after it the timer sends `power_on`, and when the judge later compares the clock with the correct time, it sends `clock_check` with
both values. Events arrive in arbitrary order, so arrival order cannot be relied on.

## Decision

- Timer events are ordered by `seq`. The segment number of an event = the number of this timer's `power_on` events with a smaller
  `seq` (a `power_on` itself opens a new segment).
- Offset = `true_time − clock` from a check of **the same segment**: the nearest one with `seq` ≥ the event's `seq`, otherwise
  the last one before it. True time = `clock + offset`.
- Segment 0 always has offset 0. A check in segment 0 that disagrees with the clock is not applied and gives
  the finding `PRE_OUTAGE_DEVIATION` (revision 2).
- Segment ≥1 without a check: the time is unknown, and the arrival is not ranked until the check arrives.
- Guard against premature publication (revision 2): if the finish candidates include an arrival with an unknown time that
  may be the true first one, the bird has status `pending_clock` and is not published. An unknown-time arrival is
  ignored only when its own timer proves it irrelevant, whichever timer the finish is on (revision 3): a higher-`seq`
  event of that timer has a known time at or before release (so it was before release too), or a lower-`seq` event of
  that timer has a known time at or after the finish (so it is a re-entry; the finish itself counts when it is on that
  timer). Without a finish, a bird whose unknown-time arrivals are all provably before release is `not_arrived`.
- Assumption: `clock_check` only reads the clock. The "nearest following check" rule gives the correct answer even
  when the judge set the clock and checked it again.

## Alternatives

- Apply a segment-0 check. This was the behaviour before revision 2. The red team showed that while a `power_on` is still in flight, a check
  of the new segment looks like a segment-0 check and shifts arrivals from before the outage (red team P7, code review #12).
- Take the last check by arrival time: the answer would depend on delivery order, which the task says is arbitrary.
- Take the latest check by `seq`, ignoring segments: wrong with several outages. In scenario `14-…` the arrival of
  `UA-26-1902` at seq 3 (segment 1) would get segment 2's offset: 08:10 instead of 07:40, 100 000 m in 7800 s =
  769.23 instead of 1000.00. (The scenario's description and `tests/scenarios/README.md` said 714.29 until the final
  review; that was an arithmetic slip, now corrected. The expected 1000.00 was always right.)
- Borrow the offset of a neighbouring segment when the segment has no check of its own: made up (`amb-03`: 555.56).
- Publish the bird by a later re-entry with a known time: gives a wrong, slower speed.

## Consequences

- Until the check arrives, the bird is absent from `/results`, and in `/audit` it has status `pending_clock` and the finding
  `UNCHECKED_SEGMENT`.
- If the judge set the clock and did not check it again, arrivals after the check will have the old offset (code review #11).
  This is a consequence of the "only reads" assumption.
- Segment 0 is trusted. A clock set back before the first outage is flagged (`PRE_OUTAGE_DEVIATION`, when a judge's
  check in segment 0 sees it), but the check is not applied, so the published speed stays wrong. The live simulator's
  cheating loft does exactly this on some race days.
- Tests: `ClockCorrectionRuleTests` (`Rule_4_1_…`, including
  `Rule_4_1_segment0_offset_is_always_zero_even_with_a_deviating_check` and
  `Rule_4_1_check_of_a_segment_whose_power_on_is_in_flight_is_not_applied_to_pre_outage_arrivals`),
  `ResultRuleTests.Rule_4_4_pending_guard_…`, `TotalityTests`.
- A time that falls outside the date range after correction is treated as unknown with the finding `VALUE_OUT_OF_RANGE`
  (SPEC §4.0), not as `500`.
