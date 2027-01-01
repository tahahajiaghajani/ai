using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// The tamper-evident audit chain over its whole life: verification from the latest retention checkpoint (rows before
/// it were archived to a compressed file and removed, the signed checkpoint keeps the hash the chain continues from)
/// and against the signed chain heads kept outside the database, weekly scheduled verification with an alert to
/// auditors on failure, a nightly signed head, and export for inspectors. The chain itself is
/// <see cref="AuditService"/>'s (keyed with the server's master key).
/// </summary>
public sealed class AuditChainService(Db db, RavalOptions options, AuditService audit, PrincipalDirectory directory, IServiceScopeFactory scopes, ILogger<AuditChainService> log)
{
    /// <summary><paramref name="Keyed"/>: the chain runs under the server's key; <paramref name="HeadsChecked"/>: kept
    /// chain heads the database matched.</summary>
    public sealed record ChainResult(bool Ok, long Checked, long FromSeq, long? BrokenAtSeq, string? Message, long DurationMs, bool Keyed = false, int HeadsChecked = 0)
    {
        /// <summary>When the check began, on the database's clock: it read the chain as it stood then, in one snapshot
        /// however long it took (<see cref="AuditService.VerifyNow"/>).</summary>
        public DateTime? At { get; init; }

        /// <summary>The check's row in <c>core.audit_verifications</c>, once <see cref="Record"/> wrote it.</summary>
        public long? Id { get; init; }
    }

    /// <summary>The chain as it stands now (<see cref="AuditService.VerifyNow"/>, with <paramref name="heads"/> besides those
    /// the server kept) and events left unsealed too long, on one connection.</summary>
    public async Task<ChainResult> Verify(CancellationToken ct, IReadOnlyList<AuditService.KeptHead>? heads = null)
    {
        var sw = Stopwatch.StartNew();
        await using var c = await db.OpenAsync(ct);
        var (at, r) = await audit.VerifyNow(c, heads, ct);
        if (!r.Ok) return new(false, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, sw.ElapsedMilliseconds, r.Keyed, r.HeadsChecked) { At = at };
        // rows that should have been sealed long ago point at a stopped sealer (counted on the connection this method
        // already holds, not on a second one from the pool)
        var stale = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "select count(*) from core.audit_log where seq is null and at < now() - interval '10 minutes'", cancellationToken: ct));
        if (stale > 0)
            return new(false, r.Checked, r.FromSeq, null, $"{PersianText.ToPersianDigits(stale.ToString())} رویداد هنوز در زنجیره ثبت نشده است.", sw.ElapsedMilliseconds, r.Keyed, r.HeadsChecked) { At = at };
        return new(true, r.Checked, r.FromSeq, null, null, sw.ElapsedMilliseconds, r.Keyed, r.HeadsChecked) { At = at };
    }

    /// <summary>Verifies (against <paramref name="heads"/> too) and records the check (<see cref="Record"/>).</summary>
    public async Task<ChainResult> VerifyAndRecord(UserContext who, string trigger, CancellationToken ct, IReadOnlyList<AuditService.KeptHead>? heads = null) =>
        await Record(who, trigger, await Verify(ct, heads), ct);

    /// <summary>
    /// Records a check, dated when it began (<see cref="ChainResult.At"/>), and alerts the auditors when it found the chain
    /// broken. Checks that overlap — the weekly one and an auditor's, the service's and <c>raval audit-verify</c> — keep the
    /// order they began in, whichever ended first: the newest check (the history, the health page, the overview) is the
    /// one that began last, and it read the chain as it stood then (<see cref="AuditService.VerifyNow"/>), so one that read
    /// the chain before it was changed never shows above one that read it after.
    /// </summary>
    public async Task<ChainResult> Record(UserContext who, string trigger, ChainResult r, CancellationToken ct)
    {
        var id = await db.Scalar<long>("""
            insert into core.audit_verifications (at, ok, checked, from_seq, broken_at_seq, message, trigger, actor_id, duration_ms)
            values (coalesce(@At, now()), @Ok, @Checked, @FromSeq, @BrokenAtSeq, @Message, @trigger, @actor, @ms)
            returning id
            """, new { r.At, r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, trigger, actor = who.User?.Id, ms = (int)r.DurationMs }, ct);
        r = r with { Id = id };
        await audit.Log(who, "audit.verified", null, null, new { r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, trigger, r.Keyed, r.HeadsChecked }, ct: ct);
        if (!r.Ok)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
                var auditors = await directory.GlobalHolders(Perm.ViewAuditLog, 50, ct);
                await db.Tx(async (c, tx) =>
                {
                    foreach (var u in auditors)
                        await notifier.Add(tx, Notice.Of(u, "audit.chain_broken", "هشدار: زنجیرهٔ رویدادنگار سالم نیست",
                            r.Message + (r.BrokenAtSeq is { } s ? $" (ردیف {PersianText.ToPersianDigits(s.ToString())})" : ""), "/admin/audit"), ct);
                }, ct);
                await notifier.Flush();
            }
            catch (Exception e) { log.LogError(e, "could not alert auditors about the broken audit chain"); }
        }
        return r;
    }

    /// <summary>Retention of the audit log (only when RetentionSettings.AuditYears &gt; 0): archive, checkpoint, delete. Not in
    /// the web edition, which keeps every event: its disk, where the archive would be, goes with the container.</summary>
    public async Task<JsonObject> Prune(int years, CancellationToken ct)
    {
        if (years <= 0) return new JsonObject { ["skipped"] = "keep forever" };
        if (options.Web.Enabled) return new JsonObject { ["skipped"] = "not in the web edition" };
        var cutoff = DateTime.UtcNow.AddYears(-years);
        // only the leading run of sealed rows older than the cutoff: the chain loses its start, never a piece of the middle
        var last = await db.Scalar<long?>("""
            select case when exists(select 1 from core.audit_log where seq is not null and at >= @cutoff)
                        then (select min(seq) - 1 from core.audit_log where seq is not null and at >= @cutoff)
                        else (select max(seq) from core.audit_log where seq is not null) end
            """, new { cutoff }, ct);
        var from = await db.Scalar<long?>("select max(seq) from core.audit_checkpoints", ct: ct) ?? 0;
        if (last is null || last <= from) return new JsonObject { ["removed"] = 0 };
        // a checkpoint signed before the keyed chain starts would stop it from starting (the sealer starts it within a second)
        if (audit.Key is not null && !await db.Scalar<bool>("select exists(select 1 from core.audit_anchors where kind = 'switch')", ct: ct))
            return new JsonObject { ["skipped"] = "the keyed audit chain has not started yet" };
        // the chain must be intact before anything is removed
        var check = await Verify(ct);
        if (!check.Ok) throw new InvalidOperationException("زنجیرهٔ رویدادنگار سالم نیست؛ بایگانی انجام نشد.");
        var folder = Path.Combine(options.BackupsDir, "audit-archive");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"audit-{from + 1}-{last}.jsonl.gz");
        long rows = 0;
        await using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write))
        await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
        await using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            for (var start = from; start < last;)
            {
                var batch = await db.Rows("""
                    select id, seq, at, actor_id, actor_name, action, object_type, object_id, workspace_id, ip, user_agent, details,
                           encode(prev_hash, 'hex') as prev_hash, encode(hash, 'hex') as hash, hash_version
                    from core.audit_log where seq > @start and seq <= @last order by seq limit 5000
                    """, new { start, last }, ct);
                if (batch.Count == 0) break;
                foreach (var r in batch) await w.WriteLineAsync(r.ToJsonString());
                rows += batch.Count;
                start = batch[^1]["seq"]!.GetValue<long>();
            }
        }
        await db.Tx(async (c, tx) =>
        {
            var hash = await c.ExecuteScalarAsync<byte[]>(tx.Cmd("select hash from core.audit_log where seq = @last", new { last }, ct));
            // signed under the chain key; the table's guard lets only events a checkpoint covers be deleted
            await audit.AddCheckpoint(c, tx, last.Value, hash!, rows, file, ct);
            await c.ExecuteAsync(tx.Cmd("delete from core.audit_log where seq is not null and seq <= @last", new { last }, ct));
            await audit.Log(UserContext.System(), "audit.pruned", null, null, new { fromSeq = from + 1, toSeq = last, rows, file, years }, tx: tx, ct: ct);
        }, ct);
        return new JsonObject { ["removed"] = rows, ["archive"] = file, ["toSeq"] = last };
    }

    private const string Where = """
        where (@action::text is null or action like @action || '%') and (@actorId::uuid is null or actor_id = @actorId)
          and (@objectType::text is null or object_type = @objectType) and (@objectId::text is null or object_id = @objectId)
          and (@from::timestamptz is null or at >= @from) and (@to::timestamptz is null or at < @to)
          and (@q::text is null or core.fa_normalize(coalesce(actor_name, '') || ' ' || action || ' ' || coalesce(object_id, '') || ' ' || coalesce(ip, '') || ' ' || coalesce(details::text, '')) like @q)
        """;

    public async Task<(byte[] Content, string Type, string Name, int Rows)> Export(string format, string? action, Guid? actorId, string? objectType, string? objectId,
        DateTime? from, DateTime? to, string? q, CancellationToken ct)
    {
        var args = new { action, actorId, objectType, objectId, from = Dates.Utc(from), to = Dates.Utc(to, endOfDay: true), q = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q) + "%" };
        var rows = (await db.Query<ExportRow>(
            $"select id, seq, at, actor_name, action, object_type, object_id, ip, details::text as details from core.audit_log {Where} order by id desc limit 100000", args, ct)).ToList();
        string[] headers = ["شماره", "زنجیره", "زمان", "کاربر", "رویداد", "نوع", "شناسه", "نشانی", "جزئیات"];
        var file = TableExport.Write(format, "audit", new TableExport.Sheet("رویدادنگار", headers,
            rows.Select(r => new object?[] { r.Id, r.Seq, r.At, r.ActorName, r.Action, r.ObjectType, r.ObjectId, r.Ip, r.Details })));
        return (file.Content, file.Type, file.Name, rows.Count);
    }

    private sealed class ExportRow
    {
        public long Id { get; set; }
        public long? Seq { get; set; }
        public DateTime At { get; set; }
        public string? ActorName { get; set; }
        public string Action { get; set; } = "";
        public string? ObjectType { get; set; }
        public string? ObjectId { get; set; }
        public string? Ip { get; set; }
        public string? Details { get; set; }
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/audit", "admin");
        // search with free text on top of the core list (actor, action, object, IP and details)
        g.MapGet("/search", async (string? action, Guid? actorId, string? objectType, string? objectId, DateTime? from, DateTime? to, string? q, int? page, int? pageSize,
            UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var p = new PageQuery(page ?? 1, pageSize ?? 50);
            var args = new
            {
                action = string.IsNullOrWhiteSpace(action) ? null : action, actorId, objectType = string.IsNullOrWhiteSpace(objectType) ? null : objectType,
                objectId = string.IsNullOrWhiteSpace(objectId) ? null : objectId, from = Dates.Utc(from), to = Dates.Utc(to, endOfDay: true),
                q = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q) + "%", p.SafeSize, p.Offset,
            };
            var items = await db.Rows($"select id, seq, at, actor_id, actor_name, action, object_type, object_id, workspace_id, ip, user_agent, details from core.audit_log {Where} order by id desc limit @SafeSize offset @Offset", args, ct);
            var total = await db.Scalar<long>($"select count(*) from core.audit_log {Where}", args, ct);
            return Results.Ok(new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize));
        });
        g.MapGet("/actions", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            return Results.Ok(await db.Query<string>("select distinct action from core.audit_log order by action limit 1000", ct: ct));
        });
        g.MapPost("/chain", async (UserContext who, AccessService access, AuditChainService chain, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            return Results.Ok(await chain.VerifyAndRecord(who, "manual", ct));
        });
        g.MapGet("/chain/history", async (UserContext who, AccessService access, Db db, AuditService audit, AuditSealer sealer, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ViewAuditLog, Perm.ViewSystemHealth);
            return Results.Ok(new
            {
                verifications = await db.Rows("""
                    select v.id, v.at, v.ok, v.checked, v.from_seq, v.broken_at_seq, v.message, v.trigger, v.duration_ms, u.display_name as actor_name
                    from core.audit_verifications v left join iam.users u on u.id = v.actor_id order by v.at desc, v.id desc limit 50
                    """, ct: ct),
                checkpoints = await db.Rows("select seq, rows_removed, archive_file, created_at, signature is not null as signed from core.audit_checkpoints order by seq desc", ct: ct),
                total = await db.Scalar<long>("select count(*) from core.audit_log", ct: ct),
                unsealed = await db.Scalar<long>("select count(*) from core.audit_log where seq is null", ct: ct),
                // the key: whether the server has one, where the chain switched to it, and the heads given out since
                keyed = audit.Key is not null,
                keyId = audit.Key?.Id,
                @switch = await db.Row("select seq, at from core.audit_anchors where kind = 'switch'", ct: ct),
                heads = await db.Rows("select seq, at, created_by_name, file from core.audit_anchors where kind = 'head' order by at desc, id desc limit 10", ct: ct),
                blocked = sealer.Blocked,
            });
        });
        // the chain head: a signed file to keep away from the server and check the database against later
        g.MapGet("/chain/head", async (UserContext who, AccessService access, AuditService audit, SettingsService settings, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var (head, json, _) = await audit.WriteHead(who, (await settings.Get<GeneralSettings>()).OrgName, "download", ct);
            return Results.File(Encoding.UTF8.GetBytes(json.ToJsonString(AuditService.HeadJson)), "application/json",
                $"raval-audit-head-{head.Seq}-{TableExport.Stamp(head.At)}.json");
        });
        g.MapPost("/chain/head/verify", async (JsonNode body, UserContext who, AccessService access, AuditChainService chain, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var head = ChainHead.Parse(body, out var error) ?? throw ApiException.BadRequest($"این فایل سرآیند زنجیرهٔ رویدادنگار نیست: {error}");
            var r = await chain.VerifyAndRecord(who, "head", ct, [new(head, $"سرآیند ردیف {PersianText.ToPersianDigits(head.Seq.ToString())} ({Jalali.Format(head.At, true, true)})")]);
            return Results.Ok(new { r.Id, r.At, r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, r.DurationMs, r.Keyed, r.HeadsChecked, head = new { head.Seq, head.At } });
        });
        g.MapGet("/export", async (string? format, string? action, Guid? actorId, string? objectType, string? objectId, DateTime? from, DateTime? to, string? q,
            UserContext who, AccessService access, AuditChainService chain, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var (content, type, name, rows) = await chain.Export(format == "csv" ? "csv" : "xlsx", string.IsNullOrWhiteSpace(action) ? null : action, actorId,
                string.IsNullOrWhiteSpace(objectType) ? null : objectType, string.IsNullOrWhiteSpace(objectId) ? null : objectId, from, to, q, ct);
            await audit.Log(who, "audit.exported", null, null, new { format, action, actorId, objectType, objectId, from, to, q, rows }, ct: ct);
            return Results.File(content, type, name);
        }).RequireRateLimiting(HeavyWork.Files);
    }
}

/// <summary>Every night a signed chain head into &lt;data&gt;\audit\heads: every verification checks the database
/// against all the heads kept there, so events removed from its end or rewritten show.</summary>
public sealed class AuditHeadJob(AuditService audit, SettingsService settings) : IJobHandler
{
    public const string KindName = "admin.audit_head";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        if (audit.Key is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "no master key" });
        try
        {
            var (head, _, file) = await audit.WriteHead(UserContext.System(), (await settings.Get<GeneralSettings>()).OrgName, "nightly", ct);
            return JobOutcome.Done(new JsonObject { ["seq"] = head.Seq, ["file"] = file });
        }
        catch (ApiException e) { return JobOutcome.Retry(e.Message, TimeSpan.FromMinutes(5)); } // the keyed chain has not started (yet)
    }
}

/// <summary>Weekly verification of the audit chain (also runs once at the first start).</summary>
public sealed class AuditVerifyJob(AuditChainService chain) : IJobHandler
{
    public const string KindName = "admin.audit_verify";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    /// <summary>The whole chain is read again: millions of rows on an old installation.</summary>
    public TimeSpan? TimeLimit => TimeSpan.FromHours(4);
    /// <summary>What the check found (counts, the first broken row's id): the operator's own data.</summary>
    public IReadOnlyCollection<string> ShownFields => [JobData.All];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var r = await chain.VerifyAndRecord(UserContext.System(), "scheduled", ct);
        return JobOutcome.Done(JsonSerializer.SerializeToNode(r, Json.Options));
    }
}
