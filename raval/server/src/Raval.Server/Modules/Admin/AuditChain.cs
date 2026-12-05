using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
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
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// The tamper-evident audit chain over its whole life: verification from the latest retention checkpoint (rows before
/// it were archived to a compressed file and removed, the checkpoint keeps the hash the chain continues from),
/// weekly scheduled verification with an alert to auditors on failure, and export for inspectors.
/// </summary>
public sealed class AuditChainService(Db db, RavalOptions options, AuditService audit, PrincipalDirectory directory, IServiceScopeFactory scopes, ILogger<AuditChainService> log)
{
    public sealed record ChainResult(bool Ok, long Checked, long FromSeq, long? BrokenAtSeq, string? Message, long DurationMs);

    public async Task<ChainResult> Verify(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var cp = await db.One<(long Seq, byte[]? Hash)>("select seq, hash from core.audit_checkpoints order by seq desc limit 1", ct: ct);
        long last = cp.Seq, count = 0;
        var prev = cp.Seq == 0 ? null : cp.Hash;
        await using var c = await db.OpenAsync(ct);
        while (true)
        {
            var rows = (await c.QueryAsync<AuditService.AuditRow>(new CommandDefinition(
                $"select {AuditService.ChainColumns} from core.audit_log where seq > @last order by seq limit 5000",
                new { last }, cancellationToken: ct))).ToList();
            if (rows.Count == 0) break;
            foreach (var r in rows)
            {
                if (r.Seq != last + 1) return new(false, count, cp.Seq, r.Seq, $"ردیف {PersianText.ToPersianDigits((last + 1).ToString())} حذف شده است.", sw.ElapsedMilliseconds);
                if (!(r.PrevHash ?? []).AsSpan().SequenceEqual(prev ?? [])) return new(false, count, cp.Seq, r.Seq, "پیوند زنجیره شکسته است.", sw.ElapsedMilliseconds);
                var h = AuditService.ComputeHash(r, r.Seq, r.PrevHash);
                if (!h.AsSpan().SequenceEqual(r.Hash ?? [])) return new(false, count, cp.Seq, r.Seq, "محتوای رویداد تغییر کرده است.", sw.ElapsedMilliseconds);
                prev = r.Hash; last = r.Seq; count++;
            }
        }
        // rows that should have been sealed long ago point at a stopped sealer (counted on the connection this method
        // already holds, not on a second one from the pool)
        var stale = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "select count(*) from core.audit_log where seq is null and at < now() - interval '10 minutes'", cancellationToken: ct));
        if (stale > 0) return new(false, count, cp.Seq, null, $"{PersianText.ToPersianDigits(stale.ToString())} رویداد هنوز در زنجیره ثبت نشده است.", sw.ElapsedMilliseconds);
        return new(true, count, cp.Seq, null, null, sw.ElapsedMilliseconds);
    }

    /// <summary>Verifies, records the result and alerts the auditors when the chain is broken.</summary>
    public async Task<ChainResult> VerifyAndRecord(UserContext who, string trigger, CancellationToken ct)
    {
        var r = await Verify(ct);
        await db.Exec("""
            insert into core.audit_verifications (ok, checked, from_seq, broken_at_seq, message, trigger, actor_id, duration_ms)
            values (@Ok, @Checked, @FromSeq, @BrokenAtSeq, @Message, @trigger, @actor, @ms)
            """, new { r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, trigger, actor = who.User?.Id, ms = (int)r.DurationMs }, ct);
        await audit.Log(who, "audit.verified", null, null, new { r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, trigger }, ct: ct);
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

    /// <summary>Retention of the audit log (only when RetentionSettings.AuditYears &gt; 0): archive, checkpoint, delete.</summary>
    public async Task<JsonObject> Prune(int years, CancellationToken ct)
    {
        if (years <= 0) return new JsonObject { ["skipped"] = "keep forever" };
        var cutoff = DateTime.UtcNow.AddYears(-years);
        // only the leading run of sealed rows older than the cutoff: the chain loses its start, never a piece of the middle
        var last = await db.Scalar<long?>("""
            select case when exists(select 1 from core.audit_log where seq is not null and at >= @cutoff)
                        then (select min(seq) - 1 from core.audit_log where seq is not null and at >= @cutoff)
                        else (select max(seq) from core.audit_log where seq is not null) end
            """, new { cutoff }, ct);
        var from = await db.Scalar<long?>("select max(seq) from core.audit_checkpoints", ct: ct) ?? 0;
        if (last is null || last <= from) return new JsonObject { ["removed"] = 0 };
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
            await c.ExecuteAsync(tx.Cmd("insert into core.audit_checkpoints (seq, hash, rows_removed, archive_file) values (@last, @hash, @rows, @file)", new { last, hash, rows, file }, ct));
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
        IEnumerable<string?[]> Data() => rows.Select(r => new string?[]
            { r.Id.ToString(), r.Seq?.ToString(), Jalali.Format(r.At, true), r.ActorName, r.Action, r.ObjectType, r.ObjectId, r.Ip, r.Details });
        var stamp = Jalali.Format(DateTime.UtcNow).Replace("/", "");
        if (format == "csv")
        {
            // CRLF line ends (RFC 4180) on every system, not the OS's NewLine
            var sb = new StringBuilder();
            static string Esc(string? s) => s is null ? "" : s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            sb.Append(string.Join(',', headers)).Append("\r\n");
            foreach (var r in Data()) sb.Append(string.Join(',', r.Select(Esc))).Append("\r\n");
            return ([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())], "text/csv; charset=utf-8", $"audit-{stamp}.csv", rows.Count);
        }
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("رویدادنگار");
        ws.RightToLeft = true;
        for (var i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        ws.Row(1).Style.Font.Bold = true;
        var n = 2;
        foreach (var r in Data())
        {
            for (var i = 0; i < r.Length; i++) ws.Cell(n, i + 1).Value = r[i] ?? "";
            n++;
        }
        ws.SheetView.FreezeRows(1);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return (ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"audit-{stamp}.xlsx", rows.Count);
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
        g.MapGet("/chain/history", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ViewAuditLog, Perm.ViewSystemHealth);
            return Results.Ok(new
            {
                verifications = await db.Rows("""
                    select v.id, v.at, v.ok, v.checked, v.from_seq, v.broken_at_seq, v.message, v.trigger, v.duration_ms, u.display_name as actor_name
                    from core.audit_verifications v left join iam.users u on u.id = v.actor_id order by v.at desc limit 50
                    """, ct: ct),
                checkpoints = await db.Rows("select seq, rows_removed, archive_file, created_at from core.audit_checkpoints order by seq desc", ct: ct),
                total = await db.Scalar<long>("select count(*) from core.audit_log", ct: ct),
                unsealed = await db.Scalar<long>("select count(*) from core.audit_log where seq is null", ct: ct),
            });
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
