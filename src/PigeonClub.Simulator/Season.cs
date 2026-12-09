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
/// </summary>
public sealed class Season
{
    public static readonly long SeasonStart = new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    public static readonly long FactoryResetClock = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    private const long Day = 86_400, Hour = 3_600, Minute = 60;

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

        // --- distances (release point changes every race) ---
        int baseDist = rng.Next(80_000, 220_001);
        var dist = _lofts.ToDictionary(l => l.Id, l => (long)(baseDist + l.OffsetM));

        // --- entries are drafted from the club registry ---
        var entered = new List<(Bird Bird, string EntryRing)>();
        foreach (var b in _birds)
            if (rng.Chance(80)) entered.Add((b, b.RegistryRing));
        var enteredSet = entered.Select(e => e.Bird).ToHashSet();

        // --- a ring gets lost after the entries were drafted, before release (never during the race) ---
        var replacements = new List<RingReplacementTruth>();
        if (rng.Chance(35))
        {
            var pool = entered.Count > 0 ? entered.Select(e => e.Bird).ToList() : _birds;
            var bird = rng.Pick(pool);
            int count = rng.Chance(25) ? 2 : 1;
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
        }

        // --- fates and true flight times ---
        var lost = new HashSet<Bird>();
        foreach (var (b, _) in entered)
            if (rng.Chance(10)) { lost.Add(b); f.LostBirds++; }
        var flyers = entered.Where(e => !lost.Contains(e.Bird)).Select(e => e.Bird).ToList();

        // rounding trap: the exact speed 60·d/s is a midpoint x.xx5 (must round away from zero). Two families:
        //  A) s = 4000·t, d = m·t (m odd) → speed = 15·m/1000; not representable in binary floating point.
        //  B) s = 4960, d = 102517 + 62·j → speed = 1240.125 + 0.75·j; System.Decimal evaluating d / (s/60) lands
        //     at …4999999 and rounds DOWN (found by brute force over all midpoints; see Simulator tests).
        Bird? trapBird = null;
        long trapSeconds = 0;
        if (rng.Chance(15) && flyers.Count > 0)
        {
            trapBird = rng.Pick(flyers);
            if (rng.Chance(50))
            {
                int t = rng.Chance(50) ? 1 : 2;
                long m = 60_001 + 2L * rng.Next(0, 20_000);   // odd, 60001..99999 → 900..1500 m/min
                dist[trapBird.Home.Id] = m * t;
                trapSeconds = 4_000L * t;
            }
            else
            {
                dist[trapBird.Home.Id] = 102_517 + 62L * rng.Next(0, 414);
                trapSeconds = 4_960;
                f.DecimalTraps++;
            }
            f.RoundingTraps++;
        }

        var flight = new Dictionary<Bird, long>();
        foreach (var b in flyers)
        {
            if (b == trapBird) { flight[b] = trapSeconds; continue; }
            long v = rng.Next(85_000, 155_001);                  // centi-metres per minute: 850..1550 m/min
            long d = dist[b.Home.Id];
            flight[b] = (6000L * d + v / 2) / v;                 // seconds, rounded to whole seconds
        }

        // --- physical timeline per loft ---
        var phys = _lofts.ToDictionary(l => l, _ => new List<Phys>());
        var occupied = _lofts.ToDictionary(l => l, _ => new HashSet<long>());
        long Reserve(Loft l, long t, int dir)
        {
            while (!occupied[l].Add(t)) t += dir;   // one event per second per timer: seq order == true order, strictly
            return t;
        }
        void Add(Loft l, long t, TimerEventKind kind, Cause cause, Bird? b) =>
            phys[l].Add(new Phys { Instant = t, Kind = kind, Cause = cause, Bird = b });

        var firstArrival = new Dictionary<Bird, long>();
        foreach (var b in flyers.OrderBy(b => b == trapBird ? 0 : 1))
        {
            long t = Reserve(b.Home, release + flight[b], +1);
            firstArrival[b] = t;
            Add(b.Home, t, TimerEventKind.Arrival, Cause.FirstArrival, b);
        }
        foreach (var (b, _) in entered)
        {
            if (!rng.Chance(30)) continue;
            long t = Reserve(b.Home, release - rng.Next(20 * 60, 180 * 60 + 1), -1);
            Add(b.Home, t, TimerEventKind.Arrival, Cause.PreRelease, b);
            f.PreReleaseEntries++;
        }
        foreach (var b in flyers)
        {
            if (!rng.Chance(35)) continue;
            int n = rng.Chance(30) ? 2 : 1;
            for (int i = 0; i < n; i++)
            {
                long t = Reserve(b.Home, firstArrival[b] + rng.Next(60, 7_201), +1);
                Add(b.Home, t, TimerEventKind.Arrival, Cause.ReEntry, b);
                f.ReEntries++;
            }
        }
        foreach (var b in _birds.Where(b => !enteredSet.Contains(b)))
        {
            int n = rng.Next(0, 4);
            for (int i = 0; i < n; i++)
            {
                long t = Reserve(b.Home, day + 5 * Hour + rng.Next(0, 13 * 3600), +1);
                Add(b.Home, t, TimerEventKind.Arrival, Cause.NotEntered, b);
                f.NotEnteredArrivals++;
            }
        }

        long lastFinish = firstArrival.Count > 0 ? firstArrival.Values.Max() : release + 3 * Hour;
        long dayEnd = day + 22 * Hour;
        foreach (var l in _lofts)
        {
            if (rng.Chance(25))
            {
                int n = rng.Chance(30) ? 2 : 1;
                if (n == 2) f.DoubleOutageTimers++;
                var outages = new List<long>();
                for (int i = 0; i < n; i++)
                {
                    long want = release - Hour + rng.Next(0, (int)(lastFinish - release) + 2 * 3600);
                    if (outages.Count > 0 && Math.Abs(want - outages[0]) < 600) want = outages[0] + 600;
                    outages.Add(Reserve(l, want, +1));
                }
                outages.Sort();
                for (int i = 0; i < outages.Count; i++)
                {
                    Add(l, outages[i], TimerEventKind.PowerOn, Cause.Outage, null);
                    f.Outages++;
                    // the judge reads the clock some time later in the same segment (always, in generated data)
                    long start = outages[i], end = i + 1 < outages.Count ? outages[i + 1] : dayEnd;
                    long want = start + 1 + rng.Next(0, (int)(end - start - 1));
                    long t = want;
                    while (occupied[l].Contains(t) && t < end - 1) t++;
                    while (occupied[l].Contains(t) && t > start + 1) t--;
                    occupied[l].Add(t);
                    Add(l, t, TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
                }
            }
            else if (rng.Chance(15))
            {
                long t = Reserve(l, day + 19 * Hour + rng.Next(0, 3600), +1);
                Add(l, t, TimerEventKind.ClockCheck, Cause.JudgeCheck, null);
                f.IdleChecks++;
            }
        }

        // --- what the timers emit: seq in true-time order, clock = true + delta of the current segment ---
        var records = new List<TimerRecord>();
        var firstRecord = new Dictionary<Bird, TimerRecord>();
        foreach (var l in _lofts)
        {
            var timer = l.Timer;
            foreach (var p in phys[l].OrderBy(p => p.Instant))
            {
                long seq = timer.NextSeq++;
                long clock;
                if (p.Kind == TimerEventKind.PowerOn)
                {
                    timer.Segment++;
                    if (rng.Chance(50)) { clock = FactoryResetClock; f.FactoryResets++; }
                    else clock = p.Instant + (rng.Chance(50) ? 1 : -1) * rng.Next(30, 6 * 3600 + 1);
                    timer.Delta = clock - p.Instant;
                }
                else clock = p.Instant + timer.Delta;

                bool cheated = false;
                if (p.Cause == Cause.FirstArrival)
                {
                    int rewind = rng.Next(120, 361);   // drawn always, so the stream is the same with cheating on/off
                    if (_cfg.Cheating && l.Number == _cfg.CheatLoft && enteredSet.Contains(p.Bird!))
                    {
                        clock -= rewind;
                        cheated = true;
                        f.CheatedArrivals++;
                    }
                }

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

        // --- entries truth ---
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

        // the club learns the current ring by the next race (the owner writes it on the next entry form)
        foreach (var b in _birds) b.RegistryRing = b.Ring;

        var distances = _lofts.Select(l => new KeyValuePair<string, long>(l.Id, dist[l.Id])).ToList();
        var truth = new RaceTruth(k, raceId, release, distances, entryTruths, records, replacements, f);
        var events = Delivery.ForRace(truth, entered.Select(e => (e.EntryRing, e.Bird.Home.Id)).ToList(), rng);
        return new RaceDay(truth, events, Oracle.Expected(truth));
    }
}
