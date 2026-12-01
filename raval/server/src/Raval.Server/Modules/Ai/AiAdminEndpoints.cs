using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai;

public sealed record PromptInput(string Template);

/// <summary>/api/ai/admin/*: runtime, models, providers, live queue, usage report and prompts (ManageAi).</summary>
internal static class AiAdminEndpoints
{
    public static void Map(RouteGroupBuilder ai)
    {
        var g = ai.MapGroup("/admin").AddEndpointFilter(async (ctx, next) =>
        {
            var sp = ctx.HttpContext.RequestServices;
            await sp.GetRequiredService<AccessService>().DemandGlobal(sp.GetRequiredService<UserContext>(), Perm.ManageAi, ctx.HttpContext.RequestAborted);
            return await next(ctx);
        });

        // ------------------------------------------------------------------------------------------ overview
        g.MapGet("/overview", (IAiGateway ai, LlamaRuntime runtime, HardwareProfile profile, AiScheduler scheduler, AiMetrics metrics, IAiResources resources,
            AiSettingsCache settings) =>
        {
            var s = settings.Current;
            return Results.Ok(new
            {
                status = ai.Status(),
                embeddingModel = ai.EmbeddingModel,
                embeddingDimensions = ai.EmbeddingDimensions,
                runtime = runtime.Snapshot(),
                profile = new { profile.Tier, profile.AiSlots, profile.AiContext, profile.AiThreads, profile.ModelTier },
                hardware = profile.Hardware,
                pressure = resources.Pressure,
                availableRamMb = resources.AvailableRamMb,
                queue = new { waiting = scheduler.Waiting, running = scheduler.Running },
                metrics = metrics.Snapshot(),
                settings = new { s.Enabled, s.Slots, s.DailyTokenQuota, s.PerUserConcurrency, s.MaxQueue },
            });
        });

        // ------------------------------------------------------------------------------------------ runtime
        g.MapGet("/runtime", (LlamaRuntime runtime) => Results.Ok(runtime.Snapshot()));

        g.MapPost("/runtime/{action}", async (string action, string? role, UserContext who, LlamaRuntime runtime, AuditService audit, CancellationToken ct) =>
        {
            switch (action)
            {
                case "start": await runtime.Start(role); break;
                case "stop": await runtime.Stop(role); break;
                case "restart": await runtime.Restart(role); break;
                // not bound to the request: a page closed during the probe must not leave the GPU without devices
                case "devices": await runtime.RefreshDevices(); break;
                default: throw ApiException.BadRequest("کار باید start، stop، restart یا devices باشد.");
            }
            await audit.Write(who, "ai.runtime_" + action, "ai_runtime", role ?? "all", new { action, role }, ct: ct);
            return Results.Ok(runtime.Snapshot());
        });

        g.MapGet("/runtime/{role}/log", (string role, int? lines, LlamaRuntime runtime) =>
            Results.Ok(new { role, lines = runtime.Log(role, lines ?? 300) }));

        // ------------------------------------------------------------------------------------------ models
        g.MapGet("/models", async (ModelRegistry registry, HardwareProfile profile, CancellationToken ct) =>
        {
            var models = await registry.List(ct);
            return Results.Ok(new
            {
                dir = registry.Dir,
                manifestError = registry.ManifestError,
                profileTier = profile.ModelTier,
                models = models.Select(m => new
                {
                    m.Name, m.Title, m.File, m.Role, m.Ctx, m.Sha256, size = m.SizeBytes, m.Licence, m.Tier, m.Dims, m.Args, m.Active, m.Source,
                    m.AddedAt, m.VerifiedAt, m.Status, m.Error, m.Architecture, m.Layers, m.TrainCtx, m.SizeLabel,
                    suitable = ModelTiers.Rank(m.Tier) <= ModelTiers.Rank(profile.ModelTier),
                    inUse = registry.Active(m.Role)?.Name == m.Name,
                }),
                unlisted = registry.UnlistedFiles(),
            });
        });

        g.MapPost("/models/upload", async (HttpContext http, string fileName, string? role, string? name, string? title, string? licence, bool? activate,
            UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            // model files are gigabytes: lift the server's request size limit for this request only
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            var entry = await registry.SaveUpload(http.Request.Body, fileName, new ModelImport(name, title, role, licence, null, null, null, activate),
                http.Request.ContentLength, ct);
            await audit.Write(who, "ai.model_imported", "ai_model", entry.Name, new { entry.File, entry.Role, entry.Sha256, entry.Size, source = "upload" }, ct: ct);
            return Results.Ok(entry);
        }).DisableAntiforgery();

        g.MapPost("/models/import", async (ImportInput input, UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            var entry = await registry.RegisterExisting(input.File, new ModelImport(input.Name, input.Title, input.Role, input.Licence, input.Tier, input.Ctx, input.Args, input.Activate), "folder", ct);
            await audit.Write(who, "ai.model_imported", "ai_model", entry.Name, new { entry.File, entry.Role, source = "folder" }, ct: ct);
            return Results.Ok(entry);
        });

        g.MapPost("/models/scan", async (UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            var n = await registry.RegisterUnlisted(ct);
            if (n > 0) await audit.Write(who, "ai.models_scanned", "ai_model", null, new { registered = n }, ct: ct);
            return Results.Ok(new { registered = n });
        });

        g.MapPut("/models/{name}", async (string name, ModelImport patch, UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            var entry = await registry.Update(name, patch, ct);
            await audit.Write(who, "ai.model_changed", "ai_model", name, patch, ct: ct);
            return Results.Ok(entry);
        });

        g.MapPost("/models/{name}/activate", async (string name, UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            var entry = await registry.Activate(name, ct);
            await audit.Write(who, "ai.model_activated", "ai_model", name, new { entry.Role }, ct: ct);
            return Results.Ok(entry);
        });

        g.MapPost("/models/{name}/verify", async (string name, UserContext who, ModelRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            var entry = await registry.Verify(name, ct);
            await audit.Write(who, "ai.model_verified", "ai_model", name, new { entry.Status, entry.Sha256 }, ct: ct);
            return Results.Ok(entry);
        });

        g.MapDelete("/models/{name}", async (string name, bool? deleteFile, UserContext who, ModelRegistry registry, LlamaRuntime runtime, AuditService audit, CancellationToken ct) =>
        {
            var current = (await registry.List(ct)).FirstOrDefault(m => m.Name == name) ?? throw ApiException.NotFound("مدل پیدا نشد.");
            // a running model holds its file open: end its process first — not as an administrator's stop, which would
            // keep the role down; it goes on with its next model (or with this one when the delete fails)
            var view = runtime.View(current.Role);
            var wasRunning = view.Model?.Name == name && (view.State is RoleState.Ready or RoleState.Loading or RoleState.Backoff)
                && await runtime.Release(current.Role);
            ModelEntry removed;
            try { removed = await registry.Remove(name, deleteFile == true, ct); }
            finally { if (wasRunning) runtime.EnsureStarted(current.Role); }
            await audit.Write(who, "ai.model_removed", "ai_model", name, new { removed.File, deleteFile = deleteFile == true }, ct: ct);
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------------------------------------ providers
        g.MapGet("/providers", async (ProviderStore store, ProviderRouter router, CancellationToken ct) =>
        {
            var list = await store.List(ct);
            return Results.Ok(list.Select(p => new
            {
                provider = ProviderStore.ForClient(p),
                targets = router.Specs.Where(t => t.ProviderId == p.Id.ToString()).Select(t =>
                {
                    var b = router.Breaker(t.Id);
                    return new { t.Id, t.Role, t.Model, t.Capacity, breaker = b.State, retryIn = b.RetryInSeconds, lastError = b.LastError, lastFailureAt = b.LastFailureAt };
                }),
            }));
        });

        g.MapPost("/providers", async (ProviderInput input, UserContext who, ProviderStore store, ProviderRouter router, AuditService audit, CancellationToken ct) =>
        {
            var id = await store.Create(input, who.Id, ct);
            await audit.Write(who, "ai.provider_created", "ai_provider", id.ToString(), Safe(input), ct: ct);
            await router.Reload(ct);
            return Results.Ok(new { id });
        });

        g.MapPut("/providers/{id:guid}", async (Guid id, ProviderInput input, UserContext who, ProviderStore store, ProviderRouter router, AuditService audit, CancellationToken ct) =>
        {
            await store.Update(id, input, who.Id, ct);
            await audit.Write(who, "ai.provider_changed", "ai_provider", id.ToString(), Safe(input), ct: ct);
            await router.Reload(ct);
            foreach (var t in router.Specs.Where(t => t.ProviderId == id.ToString())) router.Breaker(t.Id).Reset();
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/providers/{id:guid}", async (Guid id, UserContext who, ProviderStore store, ProviderRouter router, AuditService audit, CancellationToken ct) =>
        {
            await store.Delete(id, ct);
            await audit.Write(who, "ai.provider_deleted", "ai_provider", id.ToString(), new { id }, ct: ct);
            await router.Reload(ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/providers/{id:guid}/test", async (Guid id, UserContext who, ProviderStore store, ProviderRouter router, LlamaRuntime runtime, IHttpClientFactory http,
            AuditService audit, CancellationToken ct) =>
        {
            var p = await store.Get(id, ct) ?? throw ApiException.NotFound("سرویس مدل پیدا نشد.");
            await audit.Write(who, "ai.provider_tested", "ai_provider", id.ToString(), new { p.BaseUrl }, ct: ct);
            return Results.Ok(await Test(p, router, runtime, http, ct));
        });

        // test settings before saving them (the stored key is used when the key field is left masked, for its own server only)
        g.MapPost("/providers/test", async (ProviderInput input, Guid? id, UserContext who, ProviderStore store, ProviderRouter router, LlamaRuntime runtime,
            IHttpClientFactory http, AuditService audit, CancellationToken ct) =>
        {
            ProviderStore.Validate(input, null);
            var stored = id is { } existing ? await store.Get(existing, ct) : null;
            var key = ProviderStore.KeyFor(input, stored);
            var p = new ProviderConfig(id ?? Guid.Empty, input.Name, ProviderStore.OpenAi, input.BaseUrl, key, input.Models ?? new(), true, input.Priority,
                input.MaxConcurrency, input.Options ?? new(), DateTime.UtcNow, DateTime.UtcNow);
            await audit.Write(who, "ai.provider_tested", "ai_provider", id?.ToString(), new { input.BaseUrl, storedKey = key is not null && key == stored?.ApiKey }, ct: ct);
            return Results.Ok(await Test(p, router, runtime, http, ct));
        });

        g.MapPost("/providers/{id:guid}/reset", (Guid id, ProviderRouter router, AiScheduler scheduler) =>
        {
            foreach (var t in router.Specs.Where(t => t.ProviderId == id.ToString())) router.Breaker(t.Id).Reset();
            scheduler.Pump();
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------------------------------------ queue
        g.MapGet("/queue", async (AiScheduler scheduler, AiMetrics metrics, Db db, CancellationToken ct) =>
        {
            var snap = scheduler.Snapshot();
            var ids = snap.Items.Where(i => i.UserId is not null).Select(i => i.UserId!.Value).Distinct().ToArray();
            var names = ids.Length == 0 ? new Dictionary<Guid, string>()
                : (await db.Query<(Guid Id, string Name)>("select id, display_name from iam.users where id = any(@ids)", new { ids }, ct)).ToDictionary(x => x.Id, x => x.Name);
            return Results.Ok(new
            {
                snap.Pressure, snap.BulkAllowed, snap.Waiting, snap.Running, snap.WaitingByClass, snap.RunningByClass, snap.Targets,
                items = snap.Items.Select(i => new
                {
                    i.Id, i.Target, i.State, i.Priority, i.Feature, i.UserId, user = i.UserId is { } u ? names.GetValueOrDefault(u) : null, i.Kind,
                    i.WaitSeconds, i.RunSeconds, i.Position, i.Eta, i.QueueState, i.Attempts,
                }),
                metrics = metrics.Snapshot(),
            });
        });

        g.MapPost("/queue/{id:long}/cancel", async (long id, UserContext who, AiScheduler scheduler, AuditService audit, CancellationToken ct) =>
        {
            if (!scheduler.Cancel(id)) throw ApiException.NotFound("این درخواست دیگر در صف نیست.");
            await audit.Write(who, "ai.call_cancelled", "ai_call", id.ToString(), new { id }, ct: ct);
            return Results.Ok(new { ok = true });
        });

        // ------------------------------------------------------------------------------------------ usage report
        g.MapGet("/usage", async (int? days, Db db, CancellationToken ct) =>
        {
            var n = Math.Clamp(days ?? 30, 1, 366);
            // whole Jalali days: from Tehran midnight n-1 days ago (rows are grouped by Tehran date)
            var from = Core.Persian.Jalali.FromTehran(Core.Persian.Jalali.ToTehran(DateTime.UtcNow).Date.AddDays(-(n - 1)));
            var args = new { from };
            var perDay = await db.Rows("""
                select core.jalali_date(at) as day, count(*)::int as calls,
                       count(*) filter (where status = 'ok')::int as ok,
                       count(*) filter (where status in ('error','timeout'))::int as errors,
                       count(*) filter (where status = 'rejected')::int as rejected,
                       count(*) filter (where status = 'cancelled')::int as cancelled,
                       coalesce(sum(tokens_in), 0)::bigint as tokens_in, coalesce(sum(tokens_out), 0)::bigint as tokens_out,
                       coalesce(round(avg(queue_ms) filter (where status = 'ok')), 0)::int as avg_queue_ms,
                       coalesce(round(percentile_cont(0.95) within group (order by queue_ms))::int, 0) as p95_queue_ms,
                       coalesce(round(avg(duration_ms) filter (where status = 'ok')), 0)::int as avg_duration_ms
                from ai.usage where at >= @from group by 1 order by 1
                """, args, ct);
            var byFeature = await db.Rows("""
                select feature, count(*)::int as calls, count(*) filter (where status = 'ok')::int as ok,
                       count(*) filter (where status in ('error','timeout'))::int as errors, count(*) filter (where status = 'rejected')::int as rejected,
                       coalesce(sum(tokens_in), 0)::bigint as tokens_in, coalesce(sum(tokens_out), 0)::bigint as tokens_out,
                       coalesce(round(avg(duration_ms) filter (where status = 'ok')), 0)::int as avg_duration_ms
                from ai.usage where at >= @from group by feature order by calls desc
                """, args, ct);
            var byUser = await db.Rows("""
                select a.user_id, coalesce(u.display_name, 'سامانه') as name, count(*)::int as calls,
                       coalesce(sum(a.tokens_in), 0)::bigint + coalesce(sum(a.tokens_out), 0)::bigint as tokens
                from ai.usage a left join iam.users u on u.id = a.user_id
                where a.at >= @from group by a.user_id, u.display_name order by tokens desc limit 20
                """, args, ct);
            var byModel = await db.Rows("""
                select coalesce(provider, '—') as provider, coalesce(model, '—') as model, count(*)::int as calls,
                       count(*) filter (where status = 'ok')::int as ok,
                       coalesce(sum(tokens_in), 0)::bigint as tokens_in, coalesce(sum(tokens_out), 0)::bigint as tokens_out,
                       coalesce(round(avg(ttft_ms) filter (where status = 'ok' and capability in ('chat','chatLarge'))), 0)::int as avg_first_token_ms
                from ai.usage where at >= @from and status <> 'rejected' group by 1, 2 order by calls desc
                """, args, ct);
            var byPriority = await db.Rows("""
                select coalesce(priority, '—') as priority, count(*)::int as calls,
                       coalesce(round(avg(queue_ms)), 0)::int as avg_queue_ms,
                       coalesce(round(percentile_cont(0.95) within group (order by queue_ms))::int, 0) as p95_queue_ms
                from ai.usage where at >= @from group by 1 order by 1
                """, args, ct);
            var byStatus = await db.Rows("select status, count(*)::int as calls from ai.usage where at >= @from group by status order by calls desc", args, ct);
            return Results.Ok(new { days = n, from, perDay, byFeature, byUser, byModel, byPriority, byStatus });
        });

        // ------------------------------------------------------------------------------------------ prompts
        g.MapGet("/prompts", async (AiPrompts prompts, CancellationToken ct) => Results.Ok(await prompts.List(ct)));

        g.MapPut("/prompts/{key}", async (string key, PromptInput input, UserContext who, AiPrompts prompts, AuditService audit, CancellationToken ct) =>
        {
            await prompts.Set(key, input.Template, who.Id, ct);
            await audit.Write(who, "ai.prompt_changed", "ai_prompt", key, new { length = input.Template.Length }, ct: ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/prompts/{key}", async (string key, UserContext who, AiPrompts prompts, AuditService audit, CancellationToken ct) =>
        {
            await prompts.Reset(key, ct);
            await audit.Write(who, "ai.prompt_reset", "ai_prompt", key, new { key }, ct: ct);
            return Results.Ok(new { ok = true });
        });
    }

    public sealed record ImportInput(string File, string? Role, string? Name, string? Title, string? Licence, string? Tier, int? Ctx, List<string>? Args, bool? Activate);

    private static object Safe(ProviderInput i) => new
    {
        i.Name, i.BaseUrl, apiKey = string.IsNullOrEmpty(i.ApiKey) || i.ApiKey == Core.Settings.SettingsService.Mask ? null : "(changed)",
        i.Models, i.Enabled, i.Priority, i.MaxConcurrency, i.Options, i.ConfirmInternal,
    };

    // ------------------------------------------------------------------------------------------ connection test

    private sealed record Check(string Name, bool Ok, int Ms, string? Detail);

    /// <summary>Talks to the provider directly (not through the queue): model list, a two-word chat, an embedding
    /// and a rerank for the models it is configured with.</summary>
    private static async Task<object> Test(ProviderConfig p, ProviderRouter router, LlamaRuntime runtime, IHttpClientFactory http, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        var checks = new List<Check>();
        async Task Run(string name, Func<Task<string?>> f)
        {
            var sw = Stopwatch.StartNew();
            try { checks.Add(new Check(name, true, (int)sw.ElapsedMilliseconds, await f())); }
            catch (ProviderException e) { checks.Add(new Check(name, false, (int)sw.ElapsedMilliseconds, e.Message)); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { checks.Add(new Check(name, false, (int)sw.ElapsedMilliseconds, "پاسخ در ۴۵ ثانیه نرسید.")); }
        }
        if (p.IsManaged)
        {
            foreach (var role in ModelRoles.All)
            {
                var view = runtime.View(role);
                if (view.Model is null) continue;
                if (view.State != RoleState.Ready)
                {
                    checks.Add(new Check(role, false, 0, $"{ModelRoles.Title(role)}: {view.State.ToString().ToLowerInvariant()} — {view.Message}"));
                    continue;
                }
                var client = new OpenAiClient(() => http.CreateClient(AiHttp.Local), $"http://127.0.0.1:{view.Port}", view.ApiKey, ProviderFlavor.LlamaCpp);
                await Run(role, async () => (await client.Health(cts.Token)).State.ToString());
            }
            if (checks.Count == 0) checks.Add(new Check("models", false, 0, "هیچ مدلی برای موتور محلی فعال نیست."));
            return new { ok = checks.All(c => c.Ok), checks };
        }
        var c = router.ClientFor(p);
        if (c is null) return new { ok = false, checks = new[] { new Check("url", false, 0, "نشانی سرویس نامعتبر است.") } };
        var caps = new ProviderCaps();
        await Run("models", async () => string.Join("، ", (await c.Models(cts.Token)).Take(30)));
        if (p.Models.Chat is { } chat) await Run("chat", () => ChatPing(c, chat, caps, cts.Token));
        if (p.Models.ChatLarge is { } large) await Run("chatLarge", () => ChatPing(c, large, caps, cts.Token));
        if (p.Models.Embed is { } embed)
            await Run("embed", async () => $"بردار {(await c.Embed(embed, ["آزمون اتصال"], cts.Token)).Vectors[0].Length} بعدی");
        if (p.Models.Rerank is { } rerank)
            await Run("rerank", async () => string.Join("، ", (await c.Rerank(rerank, "وام مسکن", ["شرایط وام مسکن", "ساعت کاری شعبه"], caps, cts.Token)).Select(s => s.ToString("0.###"))));
        // the model list is optional on some servers: the test passes when every configured model answered
        var required = checks.Where(x => x.Name != "models").ToList();
        return new { ok = required.Count > 0 ? required.All(x => x.Ok) : checks.All(x => x.Ok), checks };
    }

    private static async Task<string?> ChatPing(OpenAiClient c, string model, ProviderCaps caps, CancellationToken ct)
    {
        var text = new System.Text.StringBuilder();
        await foreach (var e in c.ChatStream(new ChatCall(model, [ChatMessage.User("فقط بنویس: سلام")], 0, 16, null, null), caps, TimeSpan.FromSeconds(30), ct))
            if (e is TextEvent { Reasoning: false } t) text.Append(t.Text);
        var s = ThinkFilter.Strip(text.ToString()).Trim();
        return s.Length > 60 ? s[..60] + "…" : s;
    }
}
