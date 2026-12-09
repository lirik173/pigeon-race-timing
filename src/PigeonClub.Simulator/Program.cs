using System.Globalization;
using PigeonClub.Simulator;

return await Cli.MainAsync(args, Console.Out, Console.Error);

namespace PigeonClub.Simulator
{
    public static class Cli
    {
        public const string Usage = """
            PigeonClub.Simulator — timer simulator with ground truth, and an independent results oracle.

              run                       live mode (docker compose): wait for APP_URL/health, send one race day per
                                        interval forever, log app results vs simulated truth. Configured by env:
                                        APP_URL (http://localhost:8080), SIM_SEED (2026), SIM_STATE_DIR (/state),
                                        SIM_RACE_INTERVAL_SECONDS (60), SIM_LOFTS (5), SIM_BIRDS_PER_LOFT (4),
                                        SIM_CHEAT_LOFT (3; 0 = no cheating loft), SIM_MAX_RACES (-1 = forever)

              verify --url URL  (--scenario FILE | --dir DIR | --generate [--seed N] [--races K] [--out FILE])
                     [--chaos SEED] [--lofts N] [--birds M] [--attempts A]
                                        POST every event, GET /races/{id}/results for every expected race, diff.
                                        Exit 0 = all match, 1 = mismatch or an event rejected (non-2xx),
                                        2 = usage / I/O / app unreachable.

              generate [--seed N] [--races K] --out FILE [--chaos SEED] [--lofts N] [--birds M]
                                        write a generated scenario (SPEC §6 format) without sending it.
            """;

        public static async Task<int> MainAsync(string[] args, TextWriter stdout, TextWriter stderr)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                stdout.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }
            try
            {
                var o = Options.Parse(args.Skip(1).ToArray());
                return args[0] switch
                {
                    "run" => await RunAsync(o, stdout),
                    "verify" => await VerifyAsync(o, stdout, stderr),
                    "generate" => Generate(o, stdout, stderr),
                    _ => Fail(stderr, $"unknown command '{args[0]}'"),
                };
            }
            catch (ArgumentException ex)
            {
                return Fail(stderr, ex.Message);
            }
        }

        private static int Fail(TextWriter stderr, string msg)
        {
            stderr.WriteLine($"error: {msg}");
            stderr.WriteLine(Usage);
            return 2;
        }

        private static async Task<int> RunAsync(Options o, TextWriter stdout)
        {
            int seed = o.Int("seed", Env.Int("SIM_SEED", 2026));
            int cheatLoft = Env.Int("SIM_CHEAT_LOFT", 3);
            var world = new WorldConfig
            {
                Seed = seed,
                Namespace = $"live{seed}",
                Lofts = o.Int("lofts", Env.Int("SIM_LOFTS", 5)),
                BirdsPerLoft = o.Int("birds", Env.Int("SIM_BIRDS_PER_LOFT", 4)),
                Cheating = cheatLoft > 0,
                CheatLoft = cheatLoft,
            };
            var opt = new LiveOptions(
                o.Str("url") ?? Environment.GetEnvironmentVariable("APP_URL") ?? "http://localhost:8080",
                world,
                o.Str("state") ?? Environment.GetEnvironmentVariable("SIM_STATE_DIR") ?? "/state",
                TimeSpan.FromSeconds(o.Int("interval", Env.Int("SIM_RACE_INTERVAL_SECONDS", 60))),
                o.Int("max-races", Env.Int("SIM_MAX_RACES", -1)));
            var cts = new CancellationTokenSource();   // not disposed: ProcessExit may fire after RunAsync returns
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            try { await new LiveRunner(http, opt, stdout).RunAsync(cts.Token); }
            catch (OperationCanceledException) { stdout.WriteLine("simulator stopped"); }
            return 0;
        }

        private static async Task<int> VerifyAsync(Options o, TextWriter stdout, TextWriter stderr)
        {
            string url = o.Str("url") ?? Environment.GetEnvironmentVariable("APP_URL")
                         ?? throw new ArgumentException("verify needs --url (or APP_URL)");
            var scenarios = LoadScenarios(o, stdout);
            if (scenarios.Count == 0) throw new ArgumentException("no scenarios found");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            if (!await HealthyAsync(http, url))
            {
                stderr.WriteLine($"error: {url.TrimEnd('/')}/health did not answer 2xx within 30 s");
                return 2;
            }
            var sender = new EventSender(http, url, o.Int("attempts", 8), EventSender.DefaultBackoff, stdout);
            var verifier = new Verifier(http, url, sender, stdout);
            var reports = new List<VerifyReport>();
            foreach (var s in scenarios) reports.Add(await verifier.RunAsync(s));

            int failed = reports.Count(r => !r.Ok);
            stdout.WriteLine();
            stdout.WriteLine($"SUMMARY: {reports.Count - failed}/{reports.Count} scenario(s) passed, " +
                             $"{reports.Sum(r => r.Races) - reports.Sum(r => r.Mismatches)}/{reports.Sum(r => r.Races)} race(s) match");
            foreach (var r in reports.Where(r => !r.Ok)) stdout.WriteLine($"  FAILED: {r.Scenario}");
            return ExitCode(reports);
        }

        /// <summary>0 = all match, 1 = a mismatch or a rejected event, 2 = the app could not be reached.</summary>
        public static int ExitCode(IReadOnlyCollection<VerifyReport> reports) =>
            reports.Any(r => r.DeliveryFailed) ? 2 : reports.All(r => r.Ok) ? 0 : 1;

        private static int Generate(Options o, TextWriter stdout, TextWriter stderr)
        {
            if (o.Str("out") is null) throw new ArgumentException("generate needs --out FILE");
            if (o.Str("scenario") is null && o.Str("dir") is null) o.Set("generate", "true");
            LoadScenarios(o, stdout);
            return 0;
        }

        private static List<Scenario> LoadScenarios(Options o, TextWriter stdout)
        {
            var list = new List<Scenario>();
            int sources = (o.Str("scenario") is null ? 0 : 1) + (o.Str("dir") is null ? 0 : 1) + (o.Flag("generate") ? 1 : 0);
            if (sources != 1) throw new ArgumentException("give exactly one of --scenario FILE, --dir DIR, --generate");

            if (o.Str("scenario") is { } file)
            {
                if (!File.Exists(file)) throw new ArgumentException($"scenario file not found: {file}");
                list.Add(Scenario.Load(file));
            }
            else if (o.Str("dir") is { } dir)
            {
                if (!Directory.Exists(dir)) throw new ArgumentException($"scenario dir not found: {dir}");
                foreach (var f in Directory.GetFiles(dir, "*.json").OrderBy(x => x, StringComparer.Ordinal))
                {
                    try { list.Add(Scenario.Load(f)); }
                    catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or InvalidOperationException)
                    {
                        throw new ArgumentException($"cannot read scenario {f}: {ex.Message}");
                    }
                }
            }
            else
            {
                int seed = o.Int("seed", 1), races = o.Int("races", 10);
                if (races < 1) throw new ArgumentException("--races must be >= 1");
                var cfg = WorldConfig.ForVerify(seed, o.Int("lofts", 5), o.Int("birds", 4));
                list.Add(Scenario.Generate(cfg, races, out _));
            }

            if (o.Str("chaos") is not null)
            {
                int chaos = o.Int("chaos", 0);
                list = list.Select(s => s.WithEvents(Chaos.Apply(s.Events, chaos), $"+chaos{chaos}")).ToList();
            }
            if (o.Str("out") is { } outFile)
            {
                if (list.Count != 1) throw new ArgumentException("--out writes exactly one scenario");
                File.WriteAllText(outFile, list[0].ToJson());
                stdout.WriteLine($"wrote {outFile}: {list[0].Events.Count} events, {list[0].Expected.Count} race(s)");
            }
            return list;
        }

        private static async Task<bool> HealthyAsync(HttpClient http, string url)
        {
            for (int i = 0; i < HealthAttempts; i++)
            {
                try
                {
                    using var r = await http.GetAsync($"{url.TrimEnd('/')}/health");
                    if (r.IsSuccessStatusCode) return true;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
                await Task.Delay(HealthPollInterval);
            }
            return false;
        }

        // verify gives the app 30 s to come up, then exits 2 (unreachable)
        private const int HealthAttempts = 30;
        private static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(1);
    }

    internal static class Env
    {
        public static int Int(string name, int fallback)
        {
            string? v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)
                ? i
                : throw new ArgumentException($"env {name}='{v}' is not an integer");
        }
    }

    internal sealed class Options
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        private static readonly HashSet<string> Flags = ["generate"];

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"unexpected argument '{args[i]}'");
                string key = args[i][2..];
                if (Flags.Contains(key)) { o._values[key] = "true"; continue; }
                if (i + 1 >= args.Length) throw new ArgumentException($"--{key} needs a value");
                o._values[key] = args[++i];
            }
            return o;
        }

        public string? Str(string key) => _values.GetValueOrDefault(key);
        public bool Flag(string key) => _values.ContainsKey(key);
        public void Set(string key, string value) => _values[key] = value;

        public int Int(string key, int fallback) =>
            _values.TryGetValue(key, out var v)
                ? int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i) ? i : throw new ArgumentException($"--{key} must be an integer")
                : fallback;
    }
}
