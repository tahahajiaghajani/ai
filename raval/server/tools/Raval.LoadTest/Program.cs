using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

public static class Program
{
    private const string Usage = """
        raval-loadtest <command> [--option value …]   (see README.md)

          mock            run the mock OpenAI-compatible model server (--port 18555 --chat-capacity 2 --embed-capacity 2 --tps 25 …)
          seed            prepare a fresh database through the API (--users 120 --records 1500 --cases 200)
          office          a. mixed office load (--users 25 --duration 180 --ramp 30 --think 1-3)
          ai-peak         b. AI peak hour (--ai-users 30 --office-users 20 --greedy 6 --uploaders 2 --max-queue 15 --quota 6000)
          pressure        c. a short AI peak while the server runs under memory pressure (--expect high|critical|normal)
          burst           d. a burst of 100 users, then quiet (--users 100 --burst 10 --quiet 90)
          check           integrity checks of the database (numbering, stuck jobs) over the last hour
          set-thresholds  edit raval.json memory thresholds (--data-dir DIR --high 85 --critical 93)

        common: --url http://127.0.0.1:5280 --db "Host=…;Database=raval_load2;…" --mock-url http://127.0.0.1:18555
                --state loadtest-state.json --out loadtest-results --server-pid N --server-log DIR --pg-log FILE
        """;

    public static async Task<int> Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        ThreadPool.SetMinThreads(200, 200);
        var o = Options.Parse(args);
        try
        {
            return o.Command switch
            {
                "mock" => await MockLlm.RunStandalone(o),
                "seed" => await Seed.Run(o),
                "office" => await Office(o),
                "ai-peak" => await AiPeak(o, "ai-peak"),
                "pressure" => await AiPeak(o, "pressure"),
                "burst" => await Burst(o),
                "check" => await Check(o),
                "set-thresholds" => SetThresholds(o),
                _ => Help(),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e}");
            return 1;
        }
    }

    private static int Help()
    {
        Console.WriteLine(Usage);
        return 2;
    }

    // ------------------------------------------------------------------------------------------------ run frame

    private sealed class Run(string name, Options o)
    {
        public string Name { get; } = name;
        public Options O { get; } = o;
        public Metrics M { get; } = new() { WindowSeconds = o.Int("window", 15) };
        public Ctx X { get; private set; } = null!;
        public ServerMonitor Mon { get; private set; } = null!;
        public JsonObject? Mock0 { get; private set; }
        public DateTime From { get; private set; }
        public DateTime To { get; set; }
        public double Load0 { get; private set; }
        public StringBuilder Text { get; } = new();
        public JsonObject Json { get; } = new();
        private CancellationTokenSource? _mon;
        private Task? _monTask;

        public async Task Start()
        {
            await Scenarios.WaitForQuietMachine(O.Double("max-load", 8));
            M.Restart();
            Load0 = ServerMonitor.LoadAverage();
            var s = SeedState.Load(O.StateFile);
            X = new Ctx(O, s, M);
            X.Admin = await Scenarios.AdminClient(O, M);
            Mon = new ServerMonitor(O, X.Admin, M);
            Mock0 = await X.MockStats();
            _mon = new CancellationTokenSource();
            _monTask = Mon.Run(_mon.Token);
            From = DateTime.UtcNow;
            M.Restart();
            Console.WriteLine($"[{Name}] start {From:HH:mm:ss} UTC, load average {Load0:0.00}");
        }

        public async Task Finish(string? extraText = null, JsonObject? extraJson = null)
        {
            var endLoad = ServerMonitor.LoadAverage();
            _mon!.Cancel();
            await _monTask!;
            var mock1 = await X.MockStats();
            var until = DateTime.UtcNow;
            var (dbText, dbJson) = await Analysis.Run(O, X.S, From, until, X.TimerProbes.ToList(), X.AiProbes.ToList());
            var seconds = (To - From).TotalSeconds;
            var t = Text;
            t.AppendLine($"==== {Name} — {From:yyyy-MM-dd HH:mm:ss}–{To:HH:mm:ss} UTC ({seconds:0} s of load, report at {until:HH:mm:ss}); load average at start {Load0:0.00}, end {endLoad:0.00}");
            t.AppendLine("-- requests (latency of 2xx answers; errors by status) --");
            t.AppendLine(M.Table(seconds));
            t.AppendLine(M.Timeline());
            t.AppendLine("-- counters --");
            t.Append(M.CountersText());
            if (extraText is not null) t.AppendLine(extraText);
            t.AppendLine("-- server and database (sampled every 2 s) --");
            t.Append(Mon.Summary());
            t.Append(Mon.Table());
            t.AppendLine("-- database analysis --");
            t.Append(dbText);
            t.AppendLine("-- mock model server (difference over the run) --");
            t.AppendLine(MockDiff(Mock0, mock1));
            t.AppendLine("-- logs --");
            t.Append(LogScan.Raval(O.ServerLog, From, until));
            t.Append(LogScan.Postgres(O.PgLog, From, until, new Npgsql.NpgsqlConnectionStringBuilder(O.DbConnection).Database));
            Json["scenario"] = Name;
            Json["from"] = From.ToString("O");
            Json["to"] = To.ToString("O");
            Json["loadAverageStart"] = Load0;
            Json["loadAverageEnd"] = endLoad;
            Json["requests"] = M.ToJson(seconds);
            Json["monitor"] = Mon.ToJson();
            Json["db"] = dbJson;
            Json["mock"] = mock1;
            Json["mockAtStart"] = Mock0;
            if (extraJson is not null) Json["extra"] = extraJson;
            Directory.CreateDirectory(O.OutDir);
            var stamp = From.ToString("yyyyMMdd-HHmmss");
            var label = O.Str("label") is { } l ? "-" + l : "";
            File.WriteAllText(Path.Combine(O.OutDir, $"{Name}{label}-{stamp}.txt"), t.ToString());
            File.WriteAllText(Path.Combine(O.OutDir, $"{Name}{label}-{stamp}.json"), Json.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Console.WriteLine(t.ToString());
            Console.WriteLine($"[{Name}] written to {O.OutDir}/{Name}{label}-{stamp}.txt/.json");
        }
    }

    private static string MockDiff(JsonObject? a, JsonObject? b)
    {
        if (b is null) return "  (mock not reachable)";
        long D(string k) => (b[k]?.GetValue<long>() ?? 0) - (a?[k]?.GetValue<long>() ?? 0);
        var sb = new StringBuilder();
        sb.AppendLine($"  chat requests {D("chatRequests")} (ok {D("chatOk")}, 429 sent {D("chat429")}), embedding requests {D("embedRequests")} (ok {D("embedOk")}, 429 sent {D("embed429")}, texts {D("embedTexts")})");
        sb.AppendLine($"  highest concurrency seen (since mock start): chat {b["maxChatConcurrency"]}, embeddings {b["maxEmbedConcurrency"]}, chat+embeddings {b["maxTotalConcurrency"]}; capacity chat {b["config"]?["ChatCapacity"]} embed {b["config"]?["EmbedCapacity"]} shared {b["config"]?["SharedCapacity"]}");
        sb.AppendLine($"  streams the client abandoned {D("streamsAbortedByClient")}; refused bodies sent again {D("retriesOfRefusedBody")}, of which before Retry-After {D("retriesBeforeRetryAfter")}; retry gap s {b["retryGapSeconds"]?.ToJsonString()}");
        sb.AppendLine($"  max_tokens asked {b["maxTokensAsked"]?.ToJsonString()}; JSON answers {D("jsonAnswers")}; chat service ms {b["chatServiceMs"]?.ToJsonString()}");
        sb.Append($"  chat concurrency at each accepted start {b["chatConcurrencyAtStart"]?.ToJsonString()}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------------ a. office

    private static async Task<int> Office(Options o)
    {
        var run = new Run("office", o);
        await run.Start();
        var x = run.X;
        var users = o.Int("users", 25);
        // the per-address sign-in limit as a bank behind one reverse proxy or NAT would meet it
        if (o.Int("shared-ip-logins", 0) is > 0 and var n)
        {
            var shared = Scenarios.Users(x, n, offset: 60);
            await Task.WhenAll(shared.Select(async vu =>
            {
                using var c = new RavalClient(o.BaseUrl, vu.User.Username, System.Net.IPAddress.Parse("127.0.0.1"), run.M);
                var r = await c.Post("auth.login.one_address", "/api/auth/login", new { username = vu.User.Username, password = o.UserPassword }, CancellationToken.None);
                if (r.Status == 429 && r.Headers?.RetryAfter is { } ra) run.M.Value("auth.login.one_address.retryAfterS", ra.Delta?.TotalSeconds ?? -1);
            }));
            foreach (var vu in shared) vu.Client.Dispose();
        }
        var vus = Scenarios.Users(x, users, offset: o.Int("offset", 0));
        using var stop = new CancellationTokenSource();
        var probe = new RavalClient(o.BaseUrl, "probe", RavalClient.LoopbackFor(980), run.M);
        var probes = Scenarios.Probes(x, probe, TimeSpan.FromSeconds(o.Int("timer-every", 10)), null, stop.Token);
        var duration = TimeSpan.FromSeconds(o.Int("duration", 180));
        await LoadRunner.Run([new Phase
        {
            Name = "office", Users = vus, RampUp = TimeSpan.FromSeconds(o.Int("ramp", 30)), Duration = duration,
            ThinkMin = TimeSpan.FromSeconds(0.2), ThinkMax = TimeSpan.FromSeconds(0.6),
            Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Office(vu, x, ct),
        }], run.M, CancellationToken.None);
        run.To = DateTime.UtcNow;
        await Settle(o, x, o.Int("settle", 15));
        stop.Cancel();
        await probes;
        await run.Finish();
        await Scenarios.Dispose(vus);
        return 0;
    }

    /// <summary>After the load: a short wait so queued jobs, AI calls and automations can finish (still sampled).</summary>
    private static async Task Settle(Options o, Ctx x, int seconds)
    {
        if (seconds > 0) await Task.Delay(TimeSpan.FromSeconds(seconds));
    }

    // ------------------------------------------------------------------------------------------------ b./c. AI peak

    private static async Task<int> AiPeak(Options o, string name)
    {
        var pressure = name == "pressure";
        var run = new Run(name, o);
        await run.Start();
        var x = run.X;
        var admin = x.Admin!;
        // settings of the run (restored at the end)
        var maxQueue = o.Int("max-queue", pressure ? 0 : 15); // 0 = keep the server setting (default 200)
        var quota = o.Int("quota", pressure ? 0 : 6000);
        var before = await Scenarios.AiSettings(admin, s =>
        {
            if (maxQueue > 0) s["maxQueue"] = maxQueue;
            if (quota > 0) s["dailyTokenQuota"] = quota;
        });
        await x.MockConfig(new { chatCapacity = o.Int("mock-chat-capacity", 2), embedCapacity = o.Int("mock-embed-capacity", 2) });
        await Task.Delay(1500); // the AI settings cache refreshes every second

        var aiUsers = Scenarios.Users(x, o.Int("ai-users", pressure ? 15 : 30), offset: 40);
        var officeUsers = Scenarios.Users(x, o.Int("office-users", pressure ? 10 : 20), offset: 0);
        var uploaders = Scenarios.Users(x, o.Int("uploaders", 2), offset: 100);
        var greedyN = o.Int("greedy", pressure ? 0 : 6);
        var greedy = new List<VirtualUser>();
        if (greedyN > 0)
        {
            var g = x.S.Users[110];
            var gc = new RavalClient(o.BaseUrl, g.Username, RavalClient.LoopbackFor(970), run.M);
            for (var i = 0; i < greedyN; i++) greedy.Add(new VirtualUser(9000 + i, g, gc, o.Seed));
            var r = await gc.Login(g.Username, o.UserPassword, CancellationToken.None);
            foreach (var vu in greedy) vu.SignedIn = r.Ok;
        }
        var duration = TimeSpan.FromSeconds(o.Int("duration", pressure ? 60 : 180));
        var mix = new Scenarios.AiMix(o.Double("cancel-queued", 0.06), o.Double("cancel-streaming", 0.06), o.Int("max-backoff", 45));
        using var stop = new CancellationTokenSource();
        var probe = new RavalClient(o.BaseUrl, "probe", RavalClient.LoopbackFor(980), run.M);
        var probes = Scenarios.Probes(x, probe, TimeSpan.FromSeconds(o.Int("timer-every", 10)), TimeSpan.FromSeconds(o.Int("ai-task-every", pressure ? 15 : 20)), stop.Token);
        // the provider's own overload: from this second on it serves fewer calls than Raval was told (429 + Retry-After)
        var overloadAt = o.Int("provider-429-at", pressure ? 0 : 130);
        var overload = overloadAt <= 0 ? Task.CompletedTask : Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(overloadAt), stop.Token);
            run.M.Note($"{DateTime.UtcNow:HH:mm:ss} provider overload phase: mock chat capacity 1 (Raval allows 2)");
            await x.MockConfig(new { chatCapacity = 1 });
        }, stop.Token).ContinueWith(_ => { });
        var think = o.Range("ai-think", 2, 6);
        var phases = new List<Phase>
        {
            new()
            {
                Name = "assistant", Users = aiUsers, RampUp = TimeSpan.FromSeconds(o.Int("ramp", 20)), Duration = duration, ThinkMin = think.Min, ThinkMax = think.Max,
                Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Ask(vu, x, mix, ct),
            },
            new()
            {
                Name = "office", Users = officeUsers, RampUp = TimeSpan.FromSeconds(o.Int("ramp", 20)), Duration = duration,
                ThinkMin = TimeSpan.FromSeconds(0.2), ThinkMax = TimeSpan.FromSeconds(0.6),
                Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Office(vu, x, ct),
            },
            new()
            {
                Name = "uploads", Users = uploaders, RampUp = TimeSpan.FromSeconds(5), Duration = duration,
                ThinkMin = TimeSpan.FromSeconds(o.Double("upload-every-min", 4)), ThinkMax = TimeSpan.FromSeconds(o.Double("upload-every-max", 8)),
                Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Upload(vu, x, ct),
            },
        };
        if (greedy.Count > 0)
            phases.Add(new Phase
            {
                Name = "greedy", Users = greedy, RampUp = TimeSpan.FromSeconds(2), Duration = duration, ThinkMin = TimeSpan.Zero, ThinkMax = TimeSpan.FromMilliseconds(200),
                Iteration = (vu, ct) => Scenarios.Ask(vu, x, mix with { CancelQueued = 0, CancelStreaming = 0 }, ct),
            });
        await LoadRunner.Run(phases, run.M, CancellationToken.None);
        run.To = DateTime.UtcNow;
        stop.Cancel();
        await overload;
        await x.MockConfig(new { chatCapacity = o.Int("mock-chat-capacity", 2) });
        await Settle(o, x, o.Int("settle", 20));
        await probes;
        // restore the AI settings
        if (before is not null && !o.Flag("keep-settings"))
            await admin.Put("setup", "/api/admin/settings/ai", before, CancellationToken.None);
        var extra = new StringBuilder();
        var per = x.AnsweredPerUser.Where(k => k.Key != x.S.Users[110].Username).Select(k => k.Value).ToList();
        if (per.Count > 0)
            extra.AppendLine($"  client view: answered per assistant user min {per.Min()} max {per.Max()} (users with ≥1 answer {per.Count}/{aiUsers.Count}); greedy user ({greedyN} parallel) answered {x.AnsweredPerUser.GetValueOrDefault(x.S.Users[110].Username)}");
        var overview = await admin.Get("monitor", "/api/ai/admin/overview", CancellationToken.None);
        extra.AppendLine($"  AI overview after the run: pressure {overview.Json?["pressure"]}, queue {overview.Json?["queue"]?.ToJsonString()}, metrics classes {overview.Json?["metrics"]?["classes"]?.ToJsonString()}");
        await run.Finish(extra.ToString(), new JsonObject { ["overview"] = overview.Json?.DeepClone(), ["settings"] = new JsonObject { ["maxQueue"] = maxQueue, ["quota"] = quota } });
        await Scenarios.Dispose(aiUsers.Concat(officeUsers).Concat(uploaders));
        return 0;
    }

    // ------------------------------------------------------------------------------------------------ d. burst

    private static async Task<int> Burst(Options o)
    {
        var run = new Run("burst", o);
        await run.Start();
        var x = run.X;
        var n = o.Int("users", 100);
        var aiShare = o.Double("ai-share", 0.3);
        var aiCount = (int)Math.Round(n * aiShare);
        var aiUsers = Scenarios.Users(x, aiCount, offset: 0);
        var officeUsers = Scenarios.Users(x, n - aiCount, offset: aiCount);
        using var stop = new CancellationTokenSource();
        var probe = new RavalClient(o.BaseUrl, "probe", RavalClient.LoopbackFor(980), run.M);
        var probes = Scenarios.Probes(x, probe, TimeSpan.FromSeconds(5), null, stop.Token);
        var burst = TimeSpan.FromSeconds(o.Int("burst", 10));
        var mix = new Scenarios.AiMix(0, 0, 0);
        x.Think = (TimeSpan.FromSeconds(0.1), TimeSpan.FromSeconds(0.4));
        var mark = DateTime.UtcNow;
        await LoadRunner.Run(
        [
            new Phase
            {
                Name = "burst-office", Users = officeUsers, RampUp = TimeSpan.FromSeconds(o.Double("ramp", 2)), Duration = burst, Grace = TimeSpan.FromSeconds(60),
                ThinkMin = TimeSpan.FromSeconds(0.1), ThinkMax = TimeSpan.FromSeconds(0.3),
                Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Office(vu, x, ct),
            },
            new Phase
            {
                // each asks once and leaves (the answer streams on while the burst is over)
                Name = "burst-ai", Users = aiUsers, RampUp = TimeSpan.FromSeconds(o.Double("ramp", 2)), Duration = burst, Grace = TimeSpan.FromSeconds(240),
                ThinkMin = burst, ThinkMax = burst,
                Start = Scenarios.SignIn(x), Iteration = (vu, ct) => Scenarios.Ask(vu, x, mix, ct),
            },
        ], run.M, CancellationToken.None);
        var burstEnd = mark + burst;
        run.To = DateTime.UtcNow;
        run.M.Note($"burst ended {burstEnd:HH:mm:ss}; last request returned {run.To:HH:mm:ss}");
        // quiet: nobody works, the monitor keeps sampling
        var quiet = TimeSpan.FromSeconds(o.Int("quiet", 90));
        var left = burstEnd + quiet - DateTime.UtcNow;
        if (left > TimeSpan.Zero) await Task.Delay(left);
        stop.Cancel();
        await probes;
        // drain times measured from the end of the burst
        var startT = (burstEnd - run.From).TotalSeconds;
        var samples = run.Mon.Samples;
        string Drain(Func<MonitorSample, bool> busy)
        {
            var last = samples.LastOrDefault(busy);
            if (last is null) return "never busy";
            if (ReferenceEquals(last, samples[^1])) return "NOT drained by the end";
            return $"{Math.Max(0, last.T - startT + 2):0} s after the burst";
        }
        var text = new StringBuilder();
        text.AppendLine($"  drain: AI queue {Drain(s => (s.AiWaiting ?? 0) + (s.AiRunning ?? 0) > 0)}; due jobs {Drain(s => s.JobsDueQueued > 0)}; DB active connections {Drain(s => s.PgActive > 1)}");
        if (samples.Count > 0)
        {
            var peak = samples.MaxBy(s => s.RssMb)!;
            text.AppendLine($"  memory: RSS start {samples[0].RssMb} MB, peak {peak.RssMb} MB at t+{peak.T:0}s, end {samples[^1].RssMb} MB; GC heap start {samples[0].GcHeapMb} peak {samples.Max(s => s.GcHeapMb)} end {samples[^1].GcHeapMb} MB");
        }
        await run.Finish(text.ToString());
        await Scenarios.Dispose(aiUsers.Concat(officeUsers));
        return 0;
    }

    // ------------------------------------------------------------------------------------------------ check, thresholds

    private static async Task<int> Check(Options o)
    {
        var s = SeedState.Load(o.StateFile);
        var (text, _) = await Analysis.Run(o, s, DateTime.UtcNow.AddMinutes(-o.Int("minutes", 60)), DateTime.UtcNow);
        Console.WriteLine(text);
        return 0;
    }

    private static int SetThresholds(Options o)
    {
        var dir = o.Str("data-dir") ?? throw new ArgumentException("--data-dir is required");
        var file = Path.Combine(dir, "raval.json");
        var json = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        var res = json["resources"] as JsonObject ?? new JsonObject();
        res["memoryHighPercent"] = o.Int("high", 85);
        res["memoryCriticalPercent"] = o.Int("critical", 93);
        json["resources"] = res;
        File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{file}: resources = {res.ToJsonString()}");
        return 0;
    }
}
