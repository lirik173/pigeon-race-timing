# ADR 0004. Bird identity and home loft

Status: accepted, the loft rule changed in SPEC revision 2 (SPEC §4.2, §4.3).

## Context

A ring can be lost, and then the owner reports the new ring with a `ring_replaced` event: sometimes late,
sometimes never. This event has no time. `entries` holds the ring at the time of entry. The finish is the bird's
return to its own loft, but the protocol does not link
`timer_id` to `loft_id` in any way.

## Decision

**Rings.** `ring_replaced` edges form undirected components; a chain A→B→C is one bird. An arrival
is credited to the entry with exactly the same ring; otherwise, to the only entry of this race in the same component.
Several entries in a component without an exact match: the arrival is ignored (`ambiguous_ring`) with a finding. The response
always has the ring from `entries`. No order of replacements in time is assumed.

**Loft: for each entry separately.** If the database has any timer event with `timer_id == entry.loft_id`,
this is the bird's home timer and only its arrivals count; an arrival at another timer is `foreign_loft`. If there is no such
timer, the bird's own timer cannot be identified, and arrivals at any timer count, except a timer named like the loft of
another entry of the same race: that one is provably a foreign loft (revision 3, final review #9).

## Alternatives

- Always count any timer: then flying into someone else's loft becomes a finish, although the finish is the return to the bird's own loft.
- Always require `timer_id == loft_id`: in scenarios where the ids differ (all scenarios in `tests/scenarios`
  with `TMR-*` and `loft-*`), nobody would finish.
- A race-level switch (the behaviour before revision 2): one timer named like a loft turned the filter on
  for everyone and silently discarded birds from other lofts. Found in code review (#10) and the cross-model review.

## Consequences

- Risk: if another loft's timer happens to be named the same as the bird's loft, the bird's arrivals at its real
  timer will not count. The protocol gives no way to tell these apart.
- An unregistered ring replacement makes the bird invisible. The audit gives the hint `UNKNOWN_RING_AT_LOFT` if
  an unentered ring flew into a loft whose entered bird did not arrive.
- The audit shows for each entry whether the home timer is known (`home_timer_known`).
- Tests: `ResultRuleTests` (`Rule_4_2_…`, `Rule_4_3_…`, among them
  `Rule_4_3_home_loft_is_decided_per_entry_timers_L1_and_T2_both_ranked`,
  `Rule_4_3_without_a_home_timer_an_arrival_at_another_entrys_loft_timer_is_foreign`),
  `RobustnessTests.Audit_reports_home_timer_known_per_entry_and_the_store_supplies_loft_named_timers`,
  `ProtocolTests.Late_ring_replacement_changes_results_retroactively`; in the simulator, timer ids equal loft ids and
  some birds visit a foreign loft before their own (`GeneratorTests.Foreign_loft_visit_precedes_the_home_finish_and_expected_uses_the_home_arrival`).
