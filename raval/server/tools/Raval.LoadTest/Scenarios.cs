using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>Shared pieces of a scenario run.</summary>
public sealed class Ctx(Options o, SeedState s, Metrics m)
{
    public Options O { get; } = o;
    public SeedState S { get; } = s;
    public Metrics M { get; } = m;
    public (TimeSpan Min, TimeSpan Max) Think { get; set; } = o.Range("think", 1, 3);
    public RavalClient? Admin { get; set; }
    public HttpClient Mock { get; } = new() { BaseAddress = new Uri(o.MockUrl), Timeout = TimeSpan.FromSeconds(10) };
    public ConcurrentBag<Guid> TimerProbes { get; } = [];
    public ConcurrentBag<Guid> AiProbes { get; } = [];
    public ConcurrentDictionary<string, int> AnsweredPerUser { get; } = new();
    public int NextUser;

    public async Task Pause(VirtualUser vu, CancellationToken ct) =>
        await LoadRunner.Think(vu, Think.Min.TotalSeconds, Think.Max.TotalSeconds, ct);

    public async Task<JsonObject?> MockStats()
    {
        try { return JsonNode.Parse(await Mock.GetStringAsync("/mock/stats"))?.AsObject(); }
        catch (Exception e) { M.Note("mock stats: " + e.Message); return null; }
    }

    public async Task MockConfig(object patch)
    {
        try { await Mock.PostAsync("/mock/config", new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json")); }
        catch (Exception e) { M.Note("mock config: " + e.Message); }
    }
}

public static class Scenarios
{
    // ================================================================================================ office work

    /// <summary>One round of a person's office work: kartable, a task (approvers claim and complete it), record lists with
    /// a filter and with RQL, a record, a new record, a new case, a document search, the home page, a saved report.</summary>
    public static async Task Office(VirtualUser vu, Ctx x, CancellationToken ct)
    {
        var c = vu.Client;
        var s = x.S;
        var list = await c.Get("kartable.list", "/api/kartable?folder=current&pageSize=30", ct);
        if (vu.Chance(0.5)) await c.Get("kartable.counts", "/api/kartable/counts", ct);
        await x.Pause(vu, ct);
        if (vu.Expired) return;

        var items = list.Json?["items"]?.AsArray();
        if (items is { Count: > 0 } && vu.Chance(0.7))
        {
            var item = items[vu.Rng.Next(Math.Min(items.Count, 30))]!;
            var taskId = Json.Guid(item["id"]);
            if (taskId is { } tid)
            {
                var task = await c.Get("task.open", $"/api/tasks/{tid}", ct);
                await x.Pause(vu, ct);
                if (vu.Expired) return;
                if (task.Ok && vu.User.Approver && vu.Chance(0.8))
                {
                    var claimable = item["claimable"]?.GetValue<bool>() == true;
                    var claimed = true;
                    if (claimable)
                    {
                        var cl = await c.Post("task.claim", $"/api/tasks/{tid}/claim", null, ct);
                        claimed = cl.Ok;
                        if (!cl.Ok) x.M.Count("task.claim_lost." + cl.Label);
                    }
                    if (claimed)
                    {
                        var approve = vu.Chance(0.8);
                        var done = await c.Post("task.complete", $"/api/tasks/{tid}/complete", new
                        {
                            outcome = approve ? "approve" : "reject",
                            data = new { reviewNote = "مدارک بررسی شد؛ " + Persian.Words(vu.Rng, 6), decision = approve ? "ok" : "no" },
                            comment = approve ? "تأیید شد" : "مدارک ناقص است",
                        }, ct);
                        if (!done.Ok) x.M.Count("task.complete_failed." + done.Label);
                        await x.Pause(vu, ct);
                    }
                }
            }
        }
        if (vu.Expired) return;

        if (vu.Chance(0.5))
        {
            var b = Persian.Branches[vu.Rng.Next(Persian.Branches.Length)].Value;
            var r = await c.Post("records.filter", $"/api/forms/{s.FormId}/records/query", new
            {
                filter = new { all = new object[] { new { field = "branch", op = "eq", value = b }, new { field = "amount", op = "gt", value = 2_000_000_000L } } },
                sort = "amount:desc", page = 1 + vu.Rng.Next(3), pageSize = 20,
            }, ct);
            Remember(vu, r);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.Chance(0.35))
        {
            var (_, label) = Persian.LoanTypes[vu.Rng.Next(Persian.LoanTypes.Length)];
            var rql = vu.Chance(0.5)
                ? $"مبلغ > {vu.Rng.Next(1, 15) * 100_000_000L:N0} و «نوع تسهیلات» = «{label}» مرتب بر اساس مبلغ نزولی"
                : $"\"نام و نام خانوادگی\" ~ \"{Persian.LastNames[vu.Rng.Next(Persian.LastNames.Length)]}\" OR $number ~ \"{vu.Rng.Next(10, 99)}\" ORDER BY $createdAt DESC";
            var r = await c.Post("records.rql", $"/api/forms/{s.FormId}/records/query", new { rql, page = 1, pageSize = 20 }, ct);
            if (r.Status == 400 || r.Status == 422) x.M.Note("rql refused: " + rql + " → " + r.Text);
            Remember(vu, r);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.SeenRecords.Count > 0 && vu.Chance(0.5))
        {
            var rid = vu.SeenRecords[vu.Rng.Next(vu.SeenRecords.Count)];
            await c.Get("record.view", $"/api/forms/{s.FormId}/records/{rid}", ct);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.Chance(0.3))
        {
            var r = await c.Post("record.create", $"/api/forms/{s.FormId}/records", new { data = Persian.LoanData(vu.Rng) }, ct);
            if (Json.Guid(r.Json?["id"]) is { } id) vu.SeenRecords.Add(id);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.Chance(vu.User.Approver ? 0.15 : 0.4))
        {
            await c.Post("process.start", $"/api/processes/{s.ProcessId}/start", new { data = Persian.LoanData(vu.Rng) }, ct);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.Chance(0.25))
        {
            var q = Uri.EscapeDataString(Persian.SearchTerms[vu.Rng.Next(Persian.SearchTerms.Length)]);
            await c.Get("docs.search", $"/api/rag/search?q={q}&limit=10", ct);
            await x.Pause(vu, ct);
        }
        if (vu.Expired) return;
        if (vu.Chance(0.4)) await Home(vu, ct);
        if (vu.Expired) return;
        if (vu.Chance(0.15))
        {
            await c.Post("report.run", $"/api/reports/{s.ReportId}/run", new { }, ct);
            await x.Pause(vu, ct);
        }
    }

    /// <summary>What the home page loads at once (the browser asks in parallel).</summary>
    public static async Task Home(VirtualUser vu, CancellationToken ct)
    {
        var c = vu.Client;
        await Task.WhenAll(
            c.Get("home.me", "/api/auth/me", ct),
            c.Get("home.workspaces", "/api/workspaces", ct),
            c.Get("home.kartable", "/api/kartable/home", ct),
            c.Get("home.forms", "/api/forms/mine", ct),
            c.Get("home.notifications", "/api/notifications?limit=30", ct),
            c.Get("home.ai_status", "/api/ai/status", ct),
            c.Get("home.insights", "/api/analytics/insights?limit=5", ct));
    }

    private static void Remember(VirtualUser vu, ApiResult r)
    {
        foreach (var it in r.Json?["items"]?.AsArray() ?? [])
            if (Json.Guid(it?["id"]) is { } id && vu.SeenRecords.Count < 200) vu.SeenRecords.Add(id);
    }

    // ================================================================================================ the assistant

    public sealed record AiMix(double CancelQueued = 0.06, double CancelStreaming = 0.06, int MaxBackoffSeconds = 45, bool Think = true);

    /// <summary>One question to the assistant (SSE), with the checks of a refusal and Retry-After honoured.</summary>
    public static async Task Ask(VirtualUser vu, Ctx x, AiMix mix, CancellationToken ct)
    {
        var q = Persian.Questions[vu.Rng.Next(Persian.Questions.Length)] + $" (پرسش {vu.Index}-{Interlocked.Increment(ref vu.Seq)})";
        var roll = vu.Rng.NextDouble();
        SseCancel? cancel = roll < mix.CancelQueued ? new SseCancel("queued", QueuedMs: 1500)
            : roll < mix.CancelQueued + mix.CancelStreaming ? new SseCancel("streaming", AfterDeltas: 3) : null;
        var o = await vu.Client.Sse("ai.chat", "/api/ai/chat", new { messages = new[] { new { role = "user", content = q } } }, cancel, TimeSpan.FromSeconds(300), ct);
        var m = x.M;
        if (o.Exception == "CANCELLED") return;
        m.Count("ai.calls");
        if (o.Status == 429)
        {
            m.Count("ai.refused429");
            if (o.RetryAfterHeader is { } ra) { m.Count("ai.refused429.retryAfterHeader"); m.Value("ai.refused429.retryAfterS", ra); }
            if (Persian.HasPersianLetters(o.Title)) m.Count("ai.refused429.persianTitle");
            m.Count("ai.refused429.code." + (o.Code ?? "none"));
            m.Count("ai.refused429.reason." + (o.Reason ?? "busy"));
            m.Value("ai.refused429.ms", o.TotalMs);
            if (o.Reason == "quota") m.Count("ai.quota." + vu.User.Username);
            // a polite client waits as told (capped so the test keeps moving)
            var wait = Math.Min(o.RetryAfterHeader ?? o.RetryAfterBody ?? 5, mix.MaxBackoffSeconds);
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(wait, Math.Max(0, (vu.Deadline - DateTime.UtcNow).TotalSeconds))), ct);
            return;
        }
        if (o.Status is 503) { m.Count("ai.refused503." + (o.Code ?? "none")); await Task.Delay(3000, ct); return; }
        if (o.Status != 200 && o.Status != 0) { m.Count("ai.http" + o.Status); return; }
        if (o.Exception is not null) { m.Count("ai.exception." + o.Exception); return; }
        if (o.QueueEvents > 0)
        {
            m.Value("ai.firstPosition", o.FirstPosition);
            m.Value("ai.maxPosition", o.MaxPosition);
            m.Count("ai.withQueueEvents");
        }
        if (o.FirstDeltaMs is { } ttft) m.Value("ai.firstTextMs", ttft);
        if (o.CancelledByUs) { m.Count("ai.cancelledByClient." + o.CancelledAt); return; }
        if (o.Final)
        {
            m.Count("ai.answered");
            m.Value("ai.answerTotalMs", o.TotalMs);
            m.Value("ai.serverQueueMs", o.QueueMsServer);
            m.Value("ai.tokensOut", o.TokensOut);
            x.AnsweredPerUser.AddOrUpdate(vu.User.Username, 1, (_, v) => v + 1);
            return;
        }
        if (o.ErrorEvent)
        {
            m.Count($"ai.sseError.{o.ErrorStatus}.{o.Code}");
            if (o.Title is { } t) m.Note($"{DateTime.UtcNow:HH:mm:ss} sse error {o.ErrorStatus} {o.Code}: {t} retryAfter={o.RetryAfterBody}");
            return;
        }
        m.Count("ai.endedWithoutFinal");
    }

    /// <summary>Uploads a new Persian document (ingestion: extraction, chunks, embeddings and a summary in the background).</summary>
    public static async Task Upload(VirtualUser vu, Ctx x, CancellationToken ct)
    {
        var (title, topic) = Persian.Documents[vu.Rng.Next(Persian.Documents.Length)];
        var text = Persian.Document(vu.Rng, title + " (ویرایش " + vu.Rng.Next(1000, 9999) + ")", topic, 8 + vu.Rng.Next(10));
        var name = $"{title.Replace(' ', '_')}_{vu.Index}_{Interlocked.Increment(ref vu.Seq)}_{Guid.NewGuid().ToString("N")[..6]}.md";
        var r = await vu.Client.Upload("docs.upload", $"/api/documents/upload?libraryId={x.S.LibraryId}&publish=true", name, Encoding.UTF8.GetBytes(text), ct);
        if (r.Ok) x.M.Count("docs.uploaded");
    }

    // ================================================================================================ probes

    /// <summary>Background probes: /api/health and /api/auth/me every second (thread-pool starvation shows here first), a
    /// 1-second timer case every <paramref name="timerEvery"/> (engine lane latency) and optionally an AI-task case.</summary>
    public static async Task Probes(Ctx x, RavalClient probe, TimeSpan timerEvery, TimeSpan? aiTaskEvery, CancellationToken ct)
    {
        var admin = x.Admin!;
        var lastTimer = DateTime.MinValue;
        var lastAi = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await probe.Get("probe.health", "/api/health", ct);
                await admin.Get("probe.me", "/api/auth/me", ct);
                if (DateTime.UtcNow - lastTimer >= timerEvery)
                {
                    lastTimer = DateTime.UtcNow;
                    var r = await admin.Post("probe.timer_start", $"/api/processes/{x.S.TimerProcessId}/start", new { data = new { } }, ct);
                    if (Json.Guid(r.Json?["instanceId"]) is { } id) x.TimerProbes.Add(id);
                }
                if (aiTaskEvery is { } every && DateTime.UtcNow - lastAi >= every)
                {
                    lastAi = DateTime.UtcNow;
                    var r = await admin.Post("probe.aitask_start", $"/api/processes/{x.S.AiProcessId}/start", new { data = new { } }, ct);
                    if (Json.Guid(r.Json?["instanceId"]) is { } id) x.AiProbes.Add(id);
                }
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { x.M.Note("probe: " + e.Message); }
        }
    }

    // ================================================================================================ helpers

    public static async Task<RavalClient> AdminClient(Options o, Metrics m)
    {
        var admin = new RavalClient(o.BaseUrl, o.AdminUser, RavalClient.LoopbackFor(990), m) { Timeout = TimeSpan.FromSeconds(30) };
        var r = await admin.Login(o.AdminUser, o.AdminPassword, CancellationToken.None);
        if (!r.Ok) throw new InvalidOperationException("admin sign-in failed: " + r.Label + " " + r.Text);
        return admin;
    }

    /// <summary>Virtual users for people [from, from + count) of the seed (cycling), each with its own source address.</summary>
    public static List<VirtualUser> Users(Ctx x, int count, Func<SeedUser, bool>? filter = null, int offset = 0)
    {
        var pool = x.S.Users.Where(u => filter?.Invoke(u) ?? true).ToList();
        var list = new List<VirtualUser>();
        for (var i = 0; i < count; i++)
        {
            var u = pool[(offset + i) % pool.Count];
            var n = Interlocked.Increment(ref x.NextUser);
            list.Add(new VirtualUser(n, u, new RavalClient(x.O.BaseUrl, u.Username, RavalClient.LoopbackFor(n), x.M), x.O.Seed));
        }
        return list;
    }

    public static Func<VirtualUser, CancellationToken, Task> SignIn(Ctx x) => async (vu, ct) =>
    {
        if (vu.SignedIn) return;
        var r = await vu.Client.Login(vu.User.Username, x.O.UserPassword, ct);
        vu.SignedIn = r.Ok && r.Json?["status"]?.ToString() == "ok";
        if (!vu.SignedIn) x.M.Count("auth.login_failed." + r.Label);
        // the open browser's live connection (pushes of kartable and notification changes)
        else if (!x.O.Flag("no-live"))
        {
            vu.Live = await LiveClient.Connect(x.O.BaseUrl, vu.Client, x.M, ct);
            // the web app (useKartableLive) invalidates the kartable queries on every «kartable.changed» push: the open
            // kartable page refetches the list and the counts at once, a newer push cancelling the refetch in flight
            if (vu.Live is not null && x.O.Flag("live-refetch"))
            {
                CancellationTokenSource? inflight = null;
                var gate = new object();
                vu.Live.OnEvent = type =>
                {
                    if (type != "kartable.changed" || vu.Expired) return;
                    CancellationTokenSource mine;
                    lock (gate)
                    {
                        inflight?.Cancel();
                        inflight = mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    }
                    x.M.Count("live.refetch");
                    _ = vu.Client.Get("live.refetch.list", "/api/kartable?folder=current&pageSize=30", mine.Token);
                    _ = vu.Client.Get("live.refetch.counts", "/api/kartable/counts", mine.Token);
                };
            }
        }
    };

    public static async Task Dispose(IEnumerable<VirtualUser> users)
    {
        foreach (var vu in users)
        {
            if (vu.Live is { } l) await l.DisposeAsync();
            vu.Live = null;
            vu.Client.Dispose();
        }
    }

    /// <summary>Waits while the machine's load average is above the limit (shared machine etiquette).</summary>
    public static async Task WaitForQuietMachine(double maxLoad = 8, int maxMinutes = 10)
    {
        var until = DateTime.UtcNow.AddMinutes(maxMinutes);
        while (ServerMonitor.LoadAverage() > maxLoad && DateTime.UtcNow < until)
        {
            Console.WriteLine($"load average {ServerMonitor.LoadAverage():0.00} > {maxLoad}: waiting");
            await Task.Delay(15000);
        }
    }

    /// <summary>Changes AI settings for a run (returns the previous ones to restore).</summary>
    public static async Task<JsonObject?> AiSettings(RavalClient admin, Action<JsonObject> change)
    {
        var cur = await admin.Get("setup", "/api/admin/settings/ai", CancellationToken.None);
        if (cur.Json is not JsonObject s) return null;
        var before = (JsonObject)s.DeepClone();
        change(s);
        var put = await admin.Put("setup", "/api/admin/settings/ai", s, CancellationToken.None);
        if (!put.Ok) Console.WriteLine("AI settings not saved: " + put.Label + " " + put.Text);
        return before;
    }
}
