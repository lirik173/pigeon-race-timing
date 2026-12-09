using System.Text.Json.Nodes;

namespace PigeonClub.Simulator;

public sealed record WorldConfig
{
    public int Seed { get; init; } = 1;
    /// <summary>Prefix for race ids, loft/timer ids and rings, so different seeds never collide in one app.</summary>
    public string Namespace { get; init; } = "g1";
    public int Lofts { get; init; } = 5;
    public int BirdsPerLoft { get; init; } = 4;
    /// <summary>Live mode only: one loft rewinds its clock for its own birds' finishes.</summary>
    public bool Cheating { get; init; }
    /// <summary>1-based loft number of the cheater.</summary>
    public int CheatLoft { get; init; } = 3;

    public static WorldConfig ForVerify(int seed, int lofts = 5, int birdsPerLoft = 4) =>
        new() { Seed = seed, Namespace = $"g{seed}", Lofts = lofts, BirdsPerLoft = birdsPerLoft };
}

/// <summary>One generated race day: the truth, the events in send order, and the expected results.</summary>
public sealed record RaceDay(RaceTruth Truth, IReadOnlyList<JsonObject> Events, IReadOnlyList<ExpectedResult> Expected);

/// <summary>
/// The world: lofts with timers, birds with rings, one race per simulated day.
/// For every race it first decides the truth (who flew, true instants, outages, ring changes) and only then
/// derives (a) the protocol events and (b) the expected results from that truth.
/// Race k is a pure function of (config, k): the season is replayed from race 0, so state carried between days
/// (timer seq, clock offset, outage segment, rings) is always identical.
/// The steps of <see cref="Next"/> draw from the race's rng in a fixed order; reordering draws changes the generated
/// stream, and a live simulator resuming from its persisted index (SPEC §7) would then re-send different payloads
/// under already-used (timer_id, seq) keys.
/// </summary>
public sealed class Season
{
    public static readonly long SeasonStart = new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    public static readonly long FactoryResetClock = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private const long Day = 86_400, Hour = 3_600, Minute = 60;

    // generator tuning knobs (percent chances)
    private const int EnterPct = 80;
    private const int RingLossPct = 35, RingChainPct = 25;
    private const int LostBirdPct = 10;
    private const int RoundingTrapPct = 15;
    private const int PreReleasePct = 30;
    private const int ReEntryPct = 35, DoubleReEntryPct = 30;
    private const int OutagePct = 25, DoubleOutagePct = 30;
    private const int IdleCheckPct = 15;
    private const int FactoryResetPct = 50;

    private const int ForeignVisitStream = 2;
    private const int ForeignVisitPct = 15;
    private const int ForeignVisitMinLeadSeconds = 60, ForeignVisitMaxLeadSeconds = 30 * 60;

    // live-mode cheating loft (see CheatPlan)
    private const int CheatStream = 3;
    private const int CheatSetBackPct = 50;
    private const int SetBackMinMinutes = 3, SetBackMaxMinutes = 15;
    private const int SetBackMinLeadSeconds = 60, SetBackMaxLeadSeconds = 30 * 60;
    private const int BasketingCheckMinSecondsBeforeRelease = 30 * 60, BasketingCheckMaxSecondsBeforeRelease = 120 * 60;
    private const int ClockOpeningMinSecondsAfterLastFinish = 10 * 60, ClockOpeningMaxSecondsAfterLastFinish = 60 * 60;
    private const int PowerOnClearanceSeconds = 600;
    private const int MaxRewindSeconds = 15 * 60, RewindMarginMaxSeconds = 120;
    // a value the old cheat model drew for every finish; still drawn so honest streams keep their bytes
    private const int LegacyRewindDrawMin = 120, LegacyRewindDrawMax = 360;

    private sealed class Timer
    {
        public long NextSeq = 1;
        public long Delta;       // clock − true, constant within a segment
        public int Segment;      // number of outages so far
    }

    private sealed class Loft
    {
        public required string Id;
        public required int OffsetM;
        public required int Number;
        public readonly Timer Timer = new();
    }

    private sealed class Bird
    {
        public required string Key;
        public required Loft Home;
        public required string Ring;          // worn now
        public required string RegistryRing;  // what the club writes into entries
    }

    private sealed class Phys
    {
        public long Instant;
        public TimerEventKind Kind;
        public Cause Cause;
        public Bird? Bird;
    }

    /// <summary>What physically happens at each loft during one race day.</summary>
    private sealed class Timeline(IReadOnlyList<Loft> lofts)
    {
        private readonly Dictionary<Loft, List<Phys>> _phys = lofts.ToDictionary(l => l, _ => new List<Phys>());
        private readonly Dictionary<Loft, HashSet<long>> _occupied = lofts.ToDictionary(l => l, _ => new HashSet<long>());

        /// <summary>One event per second per timer, so seq order == true order, strictly.</summary>
        public long Reserve(Loft l, long t, int dir)
        {
            while (!_occupied[l].Add(t)) t += dir;
            return t;
        }

        /// <summary>A free second near <paramref name="want"/> strictly inside (start, end).</summary>
        public long ReserveWithin(Loft l, long want, long start, long end)
        {
            long t = want;
            while (_occupied[l].Contains(t) && t < end - 1) t++;
            while (_occupied[l].Contains(t) && t > start + 1) t--;
            _occupied[l].Add(t);
            return t;
        }

        public void Add(Loft l, long t, TimerEventKind kind, Cause cause, Bird? b) =>
            _phys[l].Add(new Phys { Instant = t, Kind = kind, Cause = cause, Bird = b });

        public IEnumerable<Phys> InTrueOrder(Loft l) => _phys[l].OrderBy(p => p.Instant);

        public bool HasPowerOnBetween(Loft l, long from, long to) =>
            _phys[l].Any(p => p.Kind == TimerEventKind.PowerOn && p.Instant >= from && p.Instant <= to);
    }

    private sealed record RoundingTrap(Bird Bird, long Seconds);

    /// <summary>
    /// How the cheating loft falsifies its timer on one race day (live mode only; truth is never touched — it is what
    /// really happened, and the cheat only changes the clock values the timer emits). Two variants:
    /// <list type="bullet">
    /// <item>Set back: from an instant before its first own finish the timer clock runs N minutes behind (no
    /// power_on). The judge checks the clock at basketing (honest) and at clock opening after the race (shows the
    /// shift): in segment 0 that is PRE_OUTAGE_DEVIATION, in a later segment CHECK_MISMATCH against the basketing
    /// check (SPEC §4.1, §5). The cheater sets the clock right again overnight, so each race day stands alone; a
    /// power_on during the day also ends the shift (the reset clock no longer carries it).</item>
    /// <item>Rewind: single finishes get a clock earlier than the previous event of the same segment
    /// (CLOCK_REGRESSION). Only finishes with such an event at most 15 min before them are rewound.</item>
    /// </list>
    /// </summary>
    private sealed class CheatPlan(Loft loft, long? setBackFrom, long setBackSeconds, IReadOnlyDictionary<Phys, long> rewinds)
    {
        private bool _clockReset;

        public Loft Loft => loft;

        public string Description => setBackFrom is null
            ? $"rewound-{rewinds.Count}"
            : $"set-back-{setBackSeconds / Minute}min";

        /// <summary>Seconds the emitted clock lies behind the honest clock; call in seq order.</summary>
        public long Falsification(Phys p)
        {
            long behind = 0;
            if (setBackFrom is { } from && p.Instant >= from)
            {
                if (p.Kind == TimerEventKind.PowerOn) _clockReset = true;
                else if (!_clockReset) behind += setBackSeconds;
            }
            return rewinds.TryGetValue(p, out long r) ? behind + r : behind;
        }
    }

    private readonly WorldConfig _cfg;
    private readonly List<Loft> _lofts = [];
    private readonly List<Bird> _birds = [];
    private readonly HashSet<(string TimerId, int Segment)> _checkedSegments = [];
    private int _nextRing = 1;

    public int NextIndex { get; private set; }
    public WorldConfig Config => _cfg;

    public Season(WorldConfig cfg)
    {
        if (cfg.Lofts < 1 || cfg.BirdsPerLoft < 1) throw new ArgumentException("need at least one loft and one bird");
        _cfg = cfg;
        var rng = Rng.Create(cfg.Seed, -1, 0);
        for (int i = 1; i <= cfg.Lofts; i++)
        {
            var loft = new Loft { Id = $"{cfg.Namespace}-loft-{i:D2}", OffsetM = rng.Next(-5000, 5001), Number = i };
            _lofts.Add(loft);
            for (int b = 1; b <= cfg.BirdsPerLoft; b++)
            {
                string ring = NewRing();
                _birds.Add(new Bird { Key = $"{loft.Id}/bird{b}", Home = loft, Ring = ring, RegistryRing = ring });
            }
        }
    }

    private string NewRing() => $"UA-{_cfg.Namespace}-{_nextRing++:D4}";

    /// <summary>Generate races up to (not including) index without returning them (restart / replay).</summary>
    public void FastForward(int index)
    {
        while (NextIndex < index) Next();
    }

    public RaceDay Next()
    {
        int k = NextIndex++;
        var rng = Rng.Create(_cfg.Seed, k, 1);
        var f = new FaultLog();
        string raceId = $"{_cfg.Namespace}-race-{k + 1:D4}";
        long day = SeasonStart + k * Day;
        long release = day + 7 * Hour + rng.Next(0, 121) * Minute + rng.Next(0, 60);

        // distances: the release point changes every race
        int baseDist = rng.Next(80_000, 220_001);
        var dist = _lofts.ToDictionary(l => l.Id, l => (long)(baseDist + l.OffsetM));

        var entered = DraftEntries(rng);
        var enteredSet = entered.Select(e => e.Bird).ToHashSet();
        var replacements = LoseRings(rng, entered, f);
        var (lost, flyers) = ChooseFates(rng, entered, f);
        var trap = PlantRoundingTrap(rng, flyers, dist, f);
        var flight = FlightTimes(rng, flyers, dist, trap);

        var timeline = new Timeline(_lofts);
        var firstArrival = PlanArrivals(rng, timeline, day, release, entered, enteredSet, flyers, flight, trap, f);
        PlanOutagesAndChecks(rng, timeline, day, release, firstArrival, f);
        PlanForeignLoftVisits(k, timeline, flyers, firstArrival, f);
        var cheat = _cfg.Cheating ? PlanCheat(k, timeline, release, firstArrival, f) : null;

        var (records, firstRecord) = EmitRecords(rng, timeline, raceId, cheat, f);
        var entryTruths = BuildEntryTruths(entered, replacements, lost, firstRecord);

        // the club learns the current ring by the next race (the owner writes it on the next entry form)
        foreach (var b in _birds) b.RegistryRing = b.Ring;

        var distances = _lofts.Select(l => new KeyValuePair<string, long>(l.Id, dist[l.Id])).ToList();
        var truth = new RaceTruth(k, raceId, release, distances, entryTruths, records, replacements, f);
        var events = Delivery.ForRace(truth, entered.Select(e => (e.EntryRing, e.Bird.Home.Id)).ToList(), rng);
        return new RaceDay(truth, events, Oracle.Expected(truth));
    }

    /// <summary>Entries are drafted from the club registry.</summary>
    private List<(Bird Bird, string EntryRing)> DraftEntries(Rng rng)
    {
        var entered = new List<(Bird Bird, string EntryRing)>();
        foreach (var b in _birds)
            if (rng.Chance(EnterPct)) entered.Add((b, b.RegistryRing));
        return entered;
    }

    /// <summary>A ring gets lost after the entries were drafted, before release (never during the race).</summary>
    private List<RingReplacementTruth> LoseRings(Rng rng, List<(Bird Bird, string EntryRing)> entered, FaultLog f)
    {
        var replacements = new List<RingReplacementTruth>();
        if (!rng.Chance(RingLossPct)) return replacements;

        var pool = entered.Count > 0 ? entered.Select(e => e.Bird).ToList() : _birds;
        var bird = rng.Pick(pool);
        int count = rng.Chance(RingChainPct) ? 2 : 1;
        if (count == 2) f.ReplacementChains++;
        for (int c = 0; c < count; c++)
        {
            string old = bird.Ring, nw = NewRing();
            int p = rng.Next(0, 100);
            var policy = p < 40 ? ReportPolicy.InTime : p < 75 ? ReportPolicy.Late : ReportPolicy.Never;
            switch (policy)
            {
                case ReportPolicy.InTime: f.ReplacementsInTime++; break;
                case ReportPolicy.Late: f.ReplacementsLate++; break;
                default: f.ReplacementsNever++; break;
            }
            replacements.Add(new RingReplacementTruth(old, nw, policy, bird.Key));
            bird.Ring = nw;
        }
        return replacements;
    }

    private static (HashSet<Bird> Lost, List<Bird> Flyers) ChooseFates(Rng rng, List<(Bird Bird, string EntryRing)> entered, FaultLog f)
    {
        var lost = new HashSet<Bird>();
        foreach (var (b, _) in entered)
            if (rng.Chance(LostBirdPct)) { lost.Add(b); f.LostBirds++; }
        var flyers = entered.Where(e => !lost.Contains(e.Bird)).Select(e => e.Bird).ToList();
        return (lost, flyers);
    }

    /// <summary>
    /// Rounding trap: the exact speed 60·d/s is a midpoint x.xx5 (must round away from zero). Two families:
    ///  A) s = 4000·t, d = m·t (m odd) → speed = 15·m/1000; not representable in binary floating point.
    ///  B) s = 4960, d = 102517 + 62·j → speed = 1240.125 + 0.75·j; System.Decimal evaluating d / (s/60) lands
    ///     at …4999999 and rounds DOWN (found by brute force over all midpoints; see Simulator tests).
    /// </summary>
    private static RoundingTrap? PlantRoundingTrap(Rng rng, List<Bird> flyers, Dictionary<string, long> dist, FaultLog f)
    {
        if (!(rng.Chance(RoundingTrapPct) && flyers.Count > 0)) return null;

        var bird = rng.Pick(flyers);
        long seconds;
        if (rng.Chance(50))
        {
            int t = rng.Chance(50) ? 1 : 2;
            long m = 60_001 + 2L * rng.Next(0, 20_000);   // odd, 60001..99999 → 900..1500 m/min
            dist[bird.Home.Id] = m * t;
            seconds = 4_000L * t;
        }
        else
        {
            dist[bird.Home.Id] = 102_517 + 62L * rng.Next(0, 414);
            seconds = 4_960;
            f.DecimalTraps++;
        }
        f.RoundingTraps++;
        return new RoundingTrap(bird, seconds);
    }

    private static Dictionary<Bird, long> FlightTimes(Rng rng, List<Bird> flyers, Dictionary<string, long> dist, RoundingTrap? trap)
    {
        var flight = new Dictionary<Bird, long>();
        foreach (var b in flyers)
        {
            if (trap is not null && b == trap.Bird) { flight[b] = trap.Seconds; continue; }
            long v = rng.Next(85_000, 155_001);                  // centi-metres per minute: 850..1550 m/min
            long d = dist[b.Home.Id];
            flight[b] = (6000L * d + v / 2) / v;                 // seconds, rounded to whole seconds
        }
        return flight;
    }

    /// <summary>Finishes first (the trap bird before all, so its exact flight time keeps its second), then
    /// pre-release entries, re-entries and visits of birds not in the race. Returns each flyer's finish instant.</summary>
    private Dictionary<Bird, long> PlanArrivals(Rng rng, Timeline timeline, long day, long release,
        List<(Bird Bird, string EntryRing)> entered, HashSet<Bird> enteredSet, List<Bird> flyers,
        Dictionary<Bird, long> flight, RoundingTrap? trap, FaultLog f)
    {
        var firstArrival = new Dictionary<Bird, long>();
        foreach (var b in flyers.OrderBy(b => b == trap?.Bird ? 0 : 1))
        {
            long t = timeline.Reserve(b.Home, release + flight[b], +1);
            firstArrival[b] = t;
            timeline.Add(b.Home, t, TimerEventKind.Arrival, Cause.FirstArrival, b);
        }
        foreach (var (b, _) in entered)
        {
            if (!rng.Chance(PreReleasePct)) continue;
            long t = timeline.Reserve(b.Home, release - rng.Next(20 * 60, 180 * 60 + 1), -1);
            timeline.Add(b.Home, t, TimerEventKind.Arrival, Cause.PreRelease, b);
            f.PreReleaseEntries++;
        }
        foreach (var b in flyers)
        {
            if (!rng.Chance(ReEntryPct)) continue;
            int n = rng.Chance(DoubleReEntryPct) ? 2 : 1;
            for (int i = 0; i < n; i++)
            {
                long t = timeline.Reserve(b.Home, firstArrival[b] + rng.Next(60, 7_201), +1);
                timeline.Add(b.Home, t, TimerEventKind.Arrival, Cause.ReEntry, b);
                f.ReEntries++;
            }
        }
        foreach (var b in _birds.Where(b => !enteredSet.Contains(b)))
        {
            int n = rng.Next(0, 4);
            for (int i = 0; i < n; i++)
            {
                long t = timeline.Reserve(b.Home, day + 5 * Hour + rng.Next(0, 13 * 3600), +1);
                timeline.Add(b.Home, t, TimerEventKind.Arrival, Cause.NotEntered, b);
                f.NotEnteredArrivals++;
            }
        }
        return firstArrival;
    }

    /// <summary>Per loft: one or two outages around the race, each followed by a judge's check in the same segment
    /// (always, in generated data), or else sometimes an evening check without an outage.</summary>
    private void PlanOutagesAndChecks(Rng rng, Timeline timeline, long day, long release, Dictionary<Bird, long> firstArrival, FaultLog f)
    {
        long lastFinish = firstArrival.Count > 0 ? firstArrival.Values.Max() : release + 3 * Hour;
        long dayEnd = day + 22 * Hour;
        foreach (var l in _lofts)
        {
            if (rng.Chance(OutagePct))
            {
                int n = rng.Chance(DoubleOutagePct) ? 2 : 1;
                if (n == 2) f.DoubleOutageTimers++;
                var outages = new List<long>();
                for (int i = 0; i < n; i++)
                {
                    long want = release - Hour + rng.Next(0, (int)(lastFinish - release) + 2 * 3600);
                    if (outages.Count > 0 && Math.Abs(want - outages[0]) < 600) want = outages[0] + 600;
                    outages.Add(timeline.Reserve(l, want, +1));
                }
                outages.Sort();
                for (int i = 0; i < outages.Count; i++)
                {
                    timeline.Add(l, outages[i], TimerEventKind.PowerOn, Cause.Outage, null);
                    f.Outages++;
                    long start = outages[i], end = i + 1 < outages.Count ? outages[i + 1] : dayEnd;
                    long want = start + 1 + rng.Next(0, (int)(end - start - 1));
                    long t = timeline.ReserveWithin(l, want, start, end);
                    timeline.Add(l, t, TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
                }
            }
            else if (rng.Chance(IdleCheckPct))
            {
                long t = timeline.Reserve(l, day + 19 * Hour + rng.Next(0, 3600), +1);
                timeline.Add(l, t, TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
                f.IdleChecks++;
            }
        }
    }

    /// <summary>
    /// A flyer first walks into another club loft, whose timer records it with this race's id, and reaches home
    /// later (SPEC §4.3: only the home timer's arrival is the finish). Planned after every other instant of the day
    /// and drawn from a stream of its own, so the rest of the race's truth (and so the expected results) is exactly
    /// what it would be without visits; the visit only adds a record to the foreign timer.
    /// </summary>
    private void PlanForeignLoftVisits(int raceIndex, Timeline timeline, IReadOnlyList<Bird> flyers,
        IReadOnlyDictionary<Bird, long> firstArrival, FaultLog f)
    {
        if (_lofts.Count < 2) return;
        var rng = Rng.Create(_cfg.Seed, raceIndex, ForeignVisitStream);
        foreach (var b in flyers)
        {
            if (!rng.Chance(ForeignVisitPct)) continue;
            var foreign = rng.Pick(_lofts.Where(l => l != b.Home).ToList());
            // every finish is > 38 min after release (60 001 m, incl. a rounding-trap distance, at 1550 m/min), so a visit
            // at most 30 min earlier is still after release; GeneratorTests checks it
            long t = timeline.Reserve(foreign, firstArrival[b] - rng.Next(ForeignVisitMinLeadSeconds, ForeignVisitMaxLeadSeconds + 1), -1);
            timeline.Add(foreign, t, TimerEventKind.Arrival, Cause.ForeignVisit, b);
            f.ForeignLoftVisits++;
        }
    }

    /// <summary>
    /// Picks the cheating loft's variant for the day from a stream of its own (so honest streams are unaffected):
    /// the preferred one if it can be caught, else the other; none if neither can (no own finish, or a power outage
    /// between the judge's two checks and no finish to rewind).
    /// </summary>
    private CheatPlan? PlanCheat(int raceIndex, Timeline timeline, long release, IReadOnlyDictionary<Bird, long> firstArrival, FaultLog f)
    {
        var loft = _lofts.FirstOrDefault(l => l.Number == _cfg.CheatLoft);
        if (loft is null) return null;
        var ownFinishes = firstArrival.Where(kv => kv.Key.Home == loft).Select(kv => kv.Value).ToList();
        if (ownFinishes.Count == 0) return null;

        var rng = Rng.Create(_cfg.Seed, raceIndex, CheatStream);
        var plan = rng.Chance(CheatSetBackPct)
            ? TrySetBack(rng, timeline, loft, release, ownFinishes) ?? TryRewind(rng, timeline, loft)
            : TryRewind(rng, timeline, loft) ?? TrySetBack(rng, timeline, loft, release, ownFinishes);
        f.CheatVariant = plan?.Description;
        return plan;
    }

    /// <summary>Set-back variant; adds the judge's basketing and clock-opening checks, which must share a segment.</summary>
    private static CheatPlan? TrySetBack(Rng rng, Timeline timeline, Loft loft, long release, List<long> ownFinishes)
    {
        long basketing = release - rng.Next(BasketingCheckMinSecondsBeforeRelease, BasketingCheckMaxSecondsBeforeRelease + 1);
        long opening = ownFinishes.Max() + rng.Next(ClockOpeningMinSecondsAfterLastFinish, ClockOpeningMaxSecondsAfterLastFinish + 1);
        if (timeline.HasPowerOnBetween(loft, basketing - PowerOnClearanceSeconds, opening + PowerOnClearanceSeconds)) return null;

        // after basketing (finishes are > 38 min after release, the lead is at most 30 min)
        long from = ownFinishes.Min() - rng.Next(SetBackMinLeadSeconds, SetBackMaxLeadSeconds + 1);
        long shift = rng.Next(SetBackMinMinutes, SetBackMaxMinutes + 1) * Minute;
        timeline.Add(loft, timeline.Reserve(loft, basketing, -1), TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
        timeline.Add(loft, timeline.Reserve(loft, opening, +1), TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
        return new CheatPlan(loft, from, shift, new Dictionary<Phys, long>());
    }

    /// <summary>Rewind variant: each own finish whose previous same-segment event is close enough gets a clock
    /// earlier than that event's (emitted) clock.</summary>
    private static CheatPlan? TryRewind(Rng rng, Timeline timeline, Loft loft)
    {
        var rewinds = new Dictionary<Phys, long>();
        Phys? previous = null;
        long previousRewind = 0;
        foreach (var p in timeline.InTrueOrder(loft))
        {
            if (p.Kind == TimerEventKind.PowerOn) { previous = null; continue; }   // a new segment starts
            long rewind = 0;
            if (p.Cause == Cause.FirstArrival && previous is not null)
            {
                long needed = p.Instant - previous.Instant + previousRewind + 1;
                if (needed <= MaxRewindSeconds)
                {
                    rewind = needed + rng.Next(0, RewindMarginMaxSeconds + 1);
                    rewinds[p] = rewind;
                }
            }
            previous = p;
            previousRewind = rewind;
        }
        return rewinds.Count > 0 ? new CheatPlan(loft, null, 0, rewinds) : null;
    }

    /// <summary>What the timers emit: seq in true-time order, clock = true + delta of the current segment.</summary>
    private (List<TimerRecord> Records, Dictionary<Bird, TimerRecord> FirstRecord) EmitRecords(
        Rng rng, Timeline timeline, string raceId, CheatPlan? cheat, FaultLog f)
    {
        var records = new List<TimerRecord>();
        var firstRecord = new Dictionary<Bird, TimerRecord>();
        foreach (var l in _lofts)
        {
            var timer = l.Timer;
            var loftCheat = cheat?.Loft == l ? cheat : null;
            foreach (var p in timeline.InTrueOrder(l))
            {
                long seq = timer.NextSeq++;
                long clock;
                if (p.Kind == TimerEventKind.PowerOn)
                {
                    timer.Segment++;
                    if (rng.Chance(FactoryResetPct)) { clock = FactoryResetClock; f.FactoryResets++; }
                    else clock = p.Instant + (rng.Chance(50) ? 1 : -1) * rng.Next(30, 6 * 3600 + 1);
                    timer.Delta = clock - p.Instant;
                }
                else clock = p.Instant + timer.Delta;

                if (p.Cause == Cause.FirstArrival) rng.Next(LegacyRewindDrawMin, LegacyRewindDrawMax + 1);

                long behind = loftCheat?.Falsification(p) ?? 0;
                clock -= behind;
                bool cheated = behind != 0;
                if (cheated && p.Cause == Cause.FirstArrival) f.CheatedArrivals++;

                if (p.Kind == TimerEventKind.ClockCheck) _checkedSegments.Add((l.Id, timer.Segment));

                var rec = new TimerRecord(l.Id, seq, p.Kind, p.Cause, p.Instant, clock, timer.Segment,
                    p.Kind == TimerEventKind.Arrival ? p.Bird!.Ring : null,
                    p.Kind == TimerEventKind.Arrival ? raceId : null, cheated);
                records.Add(rec);
                if (p.Cause == Cause.FirstArrival) firstRecord[p.Bird!] = rec;
            }
        }
        // checks that physically happened before a finish in the same outage segment (exercise "last check before")
        foreach (var r in firstRecord.Values.Where(r => r.Segment > 0))
            if (records.Any(c => c.TimerId == r.TimerId && c.Kind == TimerEventKind.ClockCheck && c.Segment == r.Segment && c.Seq < r.Seq))
                f.ChecksBeforeArrival++;
        return (records, firstRecord);
    }

    private List<EntryTruth> BuildEntryTruths(List<(Bird Bird, string EntryRing)> entered, List<RingReplacementTruth> replacements,
        HashSet<Bird> lost, Dictionary<Bird, TimerRecord> firstRecord)
    {
        var entryTruths = new List<EntryTruth>();
        foreach (var (b, entryRing) in entered)
        {
            // the app can tie the worn ring to the entry ring only if every replacement on the way was reported
            bool linked = true;
            string cur = entryRing;
            foreach (var r in replacements.Where(r => r.BirdKey == b.Key))
            {
                if (r.OldRing != cur) throw new InvalidOperationException("generator bug: broken ring chain");
                if (r.Policy == ReportPolicy.Never) linked = false;
                cur = r.NewRing;
            }
            if (cur != b.Ring) throw new InvalidOperationException("generator bug: chain does not end at worn ring");

            firstRecord.TryGetValue(b, out var fr);
            bool recoverable = fr is null || fr.Segment == 0 || _checkedSegments.Contains((fr.TimerId, fr.Segment));
            entryTruths.Add(new EntryTruth(entryRing, b.Ring, b.Home.Id, b.Key, lost.Contains(b),
                fr?.TrueTime, fr?.Segment, linked, recoverable));
        }
        return entryTruths;
    }
}
