# Assumptions

This lists every place where the task is silent or allows more than one answer. The decision is recorded in
`docs/SPEC.md` (the contract). Sources: SPEC §3–§5 (including the "revision 2" notes), the Ambiguities section in
`tests/scenarios/README.md`, the reviews in `docs/reviews/`.

Tests are given by class name or scenario file name. Classes: `ResultRuleTests`, `ClockCorrectionRuleTests`,
`FindingTests`, `OrderIndependenceTests` (in `tests/PigeonClub.Domain.Tests`); `ProtocolTests`, `ScenarioTests`,
`ScenarioCompositionTests` (in `tests/PigeonClub.Api.Tests`). A dash means there is no named test.

## Time and clock

| Question | Alternatives | What was chosen | Why | Where it is checked |
|---|---|---|---|---|
| Does `clock_check` only read the clock, or does it set it? | (a) reads; (b) the judge sets the correct time | (a): the offset is constant within a segment and applies to events both before and after the check | Per the task, the judge only compares the clock with the correct time, and the clock runs at the right rate. The "nearest following check" rule gives the correct result even when the judge did set the clock and checked again | `ClockCorrectionRuleTests` (`…check_applies_to_events_before_and_after_it`, `…nearest_following_check…`) |
| Which check applies to an event? | the last by arrival time; the last by `seq`; the check of the same segment | The check of the same segment (bounded by `power_on` by `seq`): the nearest with a greater `seq`, otherwise the last before the event | After each outage the clock is reset, so another segment has a different offset | `ClockCorrectionRuleTests`; scenarios `08-…`, `14-nasty-segment-attribution.json` |
| What to do with a check in segment 0 that disagrees with the clock? | (a) apply it; (b) offset 0 and a finding | (b), SPEC §4.1 revision 2. Scenario `amb-05` must expect 1250.00 | Per the task, the clock is not wrong until the power has gone off. Applying the check gave a false provisional result while a `power_on` was still in flight (found by the red team, P7; also code review #12). The contradiction is shown by the finding `PRE_OUTAGE_DEVIATION` | `amb-05-clock-check-without-outage.json`, `FindingTests` (`PRE_OUTAGE_DEVIATION`) |
| A segment after an outage for which a check never arrived | omit the bird; borrow the offset of a neighbouring segment; raw time; show the bird with a flag | Omit: the time is unknown, the bird has status `pending_clock` in the audit, finding `UNCHECKED_SEGMENT` | A borrowed offset is made up (in `amb-03` it would give 555.56). Per the task, the check after an outage happens later, so it will arrive eventually | `amb-03-unchecked-segment.json`, `ClockCorrectionRuleTests`, `FindingTests` |
| The first arrival after release has an unknown time, and a later re-entry has a known one | publish by the re-entry; wait | Wait (`pending_clock`), SPEC §4.4 revision 2, except when the unknown arrival is proven irrelevant | Publishing by the re-entry gives a wrong, slower speed | — |
| An arrival exactly at the `release_at` instant | count it; do not count it | Do not count it: the finish is strictly after release | Flight time is counted from release; otherwise the flight time is 0 and there is a division by zero | `amb-04-arrival-at-release-instant.json`, `ResultRuleTests` (`Rule_4_4_…`) |
| Unit of flight time | whole minutes; exact seconds / 60 | Exact seconds (including fractional) | Per the task, speed is distance over flight time, with no rounding of the time | `ResultRuleTests` (`Rule_4_5_…fractional…`), scenario `11-…` |
| Several checks in one segment with different offsets | the last; the first; the average | The nearest following by `seq`; a difference > 1 s gives the finding `CHECK_MISMATCH` | An honest clock cannot give different offsets in one segment | `FindingTests` (`CHECK_MISMATCH`) |
| Numbers that do not fit the date range or `decimal` | 500; reject; unknown time | A number too large at receiving gives `400`. If after correction the time falls outside the range, the time of this arrival is unknown, finding `VALUE_OUT_OF_RANGE` (SPEC §4.0) | One absurd `clock_check` made `/results` return `500` forever (code review #1, red team P1) | — |

## Birds, lofts, races

| Question | Alternatives | What was chosen | Why | Where it is checked |
|---|---|---|---|---|
| How is a timer linked to a loft? | (a) not at all, any timer counts; (b) `timer_id == loft_id` | For each bird separately: if the database has a timer with `timer_id == loft_id` of the bird, only its arrivals count, the rest are `foreign_loft`; if there is no such timer, any timer counts (SPEC §4.3 revision 2) | The protocol gives no timer→loft link. At first the switch applied to the whole race, and one timer named like a loft discarded all other birds (code review #10, cross-model review) | `ResultRuleTests` (`Rule_4_3_…`); scenarios with `TMR-*` ≠ `loft-*` |
| Risk of the rule above | — | If another loft's timer happens to be named like the bird's loft, the bird's arrivals there will not count | A deliberate risk, see ADR 0004 | — |
| A ring replacement that was not reported | show the bird; omit it | Omit: the new ring cannot be linked to the entry. Hint finding `UNKNOWN_RING_AT_LOFT` | The data allows nothing else | `10-ring-chain-and-unreported.json`, `FindingTests` |
| A chain of replacements, the order of replacements in time | direct replacement only; transitively | Transitively, undirected components; no order in time is assumed | `ring_replaced` has no time and may arrive late | `ResultRuleTests` (`Rule_4_2_…chains…`), `09-…`, `10-…` |
| Two race entries in one ring component, no exact match | guess; ignore | Ignore the arrival (`ambiguous_ring`) with a finding | A bird cannot be chosen without making something up | `ResultRuleTests` (`Rule_4_2_ambiguous…`) |
| Which ring is in the response | the current one; the one from `entries` | The one from `entries` | This is how the results protocol defines it | `ResultRuleTests`, `09-ring-replaced.json` |
| `arrival.race_id` does not match the race the bird is entered in | respect `race_id`; search by ring and time | Only arrivals with the `race_id` of this race count | The field is in the protocol for a reason | `amb-06-arrival-race-id-mismatch.json`, `ResultRuleTests` (`Rule_4_4_arrival_tagged_with_another_race…`) |
| `arrival` without `race_id` (null, empty) | 400; accept | Accept and store; it does not count in any race | The timer records every arrival, including outside races; the sender retries non-2xx forever (code review #6) | — |
| Distance missing, `null`, non-numeric, ≤ 0 | reject the whole `race` event; omit only this loft | The race is accepted, the birds of this loft are omitted with a finding | Otherwise one bad distance lost the results of all birds (code review #4, red team P5) | `ResultRuleTests` (`Rule_4_5_missing_or_non_positive_distance…`) |
| An entry in `entries` without `ring` or `loft_id` | skip the entry; reject the event | Reject the `race` event with `400` | A race with an incomplete list of participants would give a silently wrong table | `ProtocolTests` (`Garbage_is_400_with_reason`) |

## Results

| Question | Alternatives | What was chosen | Why | Where it is checked |
|---|---|---|---|---|
| Rounding of exact halves | half-up (away from zero); banker's; binary float | The exact value in `decimal`, half away from zero. Multiply before dividing: `d × 60 / s` | School rounding. Dividing seconds by 60 first is inexact in `decimal` (d=102517, s=4960 must give 1240.13, not 1240.12) | `amb-01-rounding-half.json`, `ResultRuleTests` (`Rule_4_5_…1240_125…`, `…midpoint_away_from_zero`) |
| Order of equal speeds | by ring; `entries` order; arrival order | By ring (ordinal) ascending; the unrounded speed is sorted | Determinism; the "fastest first" order refers to the true speed, not the rounded one | `amb-02-ties.json`, `ResultRuleTests` (`Rule_4_5_exact_ties…`, `…unrounded_speed`) |
| Unknown race | `404`; `200 []` | `404`. A known race where nobody arrived gives `200 []` | Distinguishes "not announced yet" from "nobody arrived". If the checker reads results before the `race` event has arrived, it gets `404` (red team P4) | `ProtocolTests` (`Unknown_race_is_404`, `Known_race_with_no_finishers…`), `05-empty-result.json` |
| Re-entries after the finish | replace the finish; ignore | Ignore (`re_entry`); no end of race is defined | Flight time runs to the first arrival | `03-…`, `14-…`, `ResultRuleTests` |
| Provisional results while events are in flight | hide; show | Show what follows from the events at hand; unknown time gives `pending_clock`; `SEQ_GAP` is only `info` | The task guarantees only that `seq` increases, not a step of 1. The final response is the one after all events (red team P7) | `FindingTests` (`SEQ_GAP`) |

## Receiving events

| Question | Alternatives | What was chosen | Why | Where it is checked |
|---|---|---|---|---|
| Duplicate key | the whole content; `(timer_id, seq)` | Timer events: `(timer_id, seq)`; `race`: `race_id`; `ring_replaced`: `(old_ring, new_ring)` | Per the protocol, it is the pair `timer_id`+`seq` that is unique. Deduplication by `seq` alone loses a bird | `02-duplicates-shared-seq.json`, `ProtocolTests` |
| Same key, different content | the last version; the first version | The first version wins; the retry gets `2xx` (`duplicate`), is not applied, and is recorded as `CONFLICTING_DUPLICATE` | Events are immutable; otherwise someone else's retry would rewrite history. Consequence: a `race` event cannot be corrected through the API (red team P6) | `ProtocolTests` (`Conflicting_duplicate_is_2xx_first_write_wins_and_is_audited`), `FindingTests` |
| How strict parsing is | strict; liberal | Liberal: `seq` as a string, fractional distances, ISO 8601 with an offset and fractional seconds, extra fields ignored. Not JSON, unknown `type`, a missing required field give `400` with a reason | The checker sends its own scenario, whose format we do not see | `ProtocolTests` (`Liberal_inputs_are_accepted`, `Garbage_is_400_with_reason`) |
| `arrival` with an unknown `race_id` / `ring` / `timer_id` | reject; accept | Accept: events arrive in any order, and the `race` event may arrive later | Per the task, the arrival order is arbitrary | `ProtocolTests` (`Arrival_for_unknown_race_ring_or_timer_is_accepted`), `03-…` |
| Ring normalisation (case, spaces, Unicode) | normalise; compare bytes | Compare exactly (ordinal) | The ring format is not defined anywhere; normalisation could merge different birds (red team, nits) | — |
| Database unavailable | `500`; `503` | `503` + `Retry-After` | The sender will retry anyway; this is clearer for monitoring (red team P2) | — |
| `race_id` with `/` | forbid; accept and allow reading | Accept and serve by the encoded path | Otherwise a stored race cannot be read (code review #5, red team P3) | — |
