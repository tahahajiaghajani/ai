using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Core.Audit;

/// <summary>
/// The audit row of a refusal found inside a transaction that the refusal rolls back: written there, it would roll back
/// with the change it refuses, and written on a connection of its own it would hold one pooled connection while waiting
/// for another (see Db). The request's error handler writes it once the request's transactions have ended
/// (<see cref="Raval.Core.Http.ApiException.Audited"/>), so only request code throws one; a job writes its refusals
/// after its transaction.
/// </summary>
public sealed record AuditedRefusal(UserContext Who, string Action, string? ObjectType, string? ObjectId, object? Details, Guid? WorkspaceId);

/// <summary>
/// Writes audit events. Pass the business transaction so the event commits (or rolls back) with the change;
/// <see cref="AuditSealer"/> chains committed rows into the tamper-evident hash chain afterwards.
/// </summary>
public sealed class AuditService(Db db)
{
    public async Task Write(UserContext who, string action, string? objectType = null, string? objectId = null, object? details = null,
        Guid? workspaceId = null, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        const string sql = """
            insert into core.audit_log (actor_id, actor_name, action, object_type, object_id, workspace_id, ip, user_agent, details)
            values (@actor, @name, @action, @type, @oid, @ws, @ip, @ua, @details)
            """;
        var args = new
        {
            actor = who.User?.Id,
            name = who.User?.DisplayName ?? (who.IsSystem ? "سامانه" : null),
            action,
            type = objectType,
            oid = objectId,
            ws = workspaceId,
            ip = who.Ip,
            ua = who.UserAgent is { Length: > 300 } u ? u[..300] : who.UserAgent,
            details = new Jsonb(details is null ? null : JsonSerializer.Serialize(details, Json.Options)),
        };
        if (tx is not null) await tx.Connection!.ExecuteAsync(tx.Cmd(sql, args, ct));
        else await db.Exec(sql, args, ct);
    }

    /// <summary>Hash format of rows the sealer chains now (see <see cref="ComputeHash(AuditRow, long, byte[])"/>).</summary>
    public const short CurrentHashVersion = 2;

    /// <summary>The columns hashed and verified, in one place for the sealer and every verifier.</summary>
    public const string ChainColumns = "id, seq, at, actor_id, actor_name, action, object_type, object_id, workspace_id, ip, user_agent, details::text as details, prev_hash, hash, hash_version";

    /// <summary>Version 1 (rows sealed before version 2): sequence, time, actor id, action, object and details.</summary>
    public static byte[] ComputeHash(long seq, DateTime at, Guid? actor, string action, string? objectType, string? objectId, string? details, byte[]? prev)
    {
        var s = $"{seq}|{at.ToUniversalTime():O}|{actor}|{action}|{objectType}|{objectId}|{details}|{(prev is null ? "" : Convert.ToHexString(prev))}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(s));
    }

    /// <summary>
    /// The chain hash of a row at <paramref name="seq"/> after <paramref name="prev"/>. Version 2 covers every column —
    /// actor name, workspace, IP and user agent included — each length-prefixed so text cannot move between fields;
    /// rows sealed before it (hash_version null or 1) keep the version 1 formula.
    /// </summary>
    public static byte[] ComputeHash(AuditRow r, long seq, byte[]? prev)
    {
        if (r.HashVersion is null or 1) return ComputeHash(seq, r.At, r.ActorId, r.Action, r.ObjectType, r.ObjectId, r.Details, prev);
        var sb = new StringBuilder("v").Append(r.HashVersion);
        void Field(string? v)
        {
            sb.Append('|');
            if (v is null) sb.Append('-');
            else sb.Append(v.Length).Append(':').Append(v);
        }
        Field(seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Field(r.At.ToUniversalTime().ToString("O"));
        Field(r.ActorId?.ToString());
        Field(r.ActorName);
        Field(r.Action);
        Field(r.ObjectType);
        Field(r.ObjectId);
        Field(r.WorkspaceId?.ToString());
        Field(r.Ip);
        Field(r.UserAgent);
        Field(r.Details);
        Field(prev is null ? null : Convert.ToHexString(prev));
        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public sealed record VerifyResult(bool Ok, long Checked, long? BrokenAtSeq, string? Message);

    /// <summary>Recomputes the chain (in batches) and reports the first row whose hash does not match. The chain starts
    /// after the latest retention checkpoint (older rows were archived and removed; the checkpoint keeps their last hash).</summary>
    public async Task<VerifyResult> Verify(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        var checkpoint = await c.ExecuteScalarAsync<bool>(new CommandDefinition("select to_regclass('core.audit_checkpoints') is not null", cancellationToken: ct))
            ? await c.QueryFirstOrDefaultAsync<(long Seq, byte[]? Hash)>(new CommandDefinition("select seq, hash from core.audit_checkpoints order by seq desc limit 1", cancellationToken: ct))
            : default;
        long last = checkpoint.Seq, count = 0;
        byte[]? prev = checkpoint.Seq == 0 ? null : checkpoint.Hash;
        while (true)
        {
            var rows = (await c.QueryAsync<AuditRow>(new CommandDefinition(
                $"select {ChainColumns} from core.audit_log where seq > @last order by seq limit 5000",
                new { last }, cancellationToken: ct))).ToList();
            if (rows.Count == 0) break;
            foreach (var r in rows)
            {
                if (r.Seq != last + 1) return new(false, count, r.Seq, $"ردیف {last + 1} حذف شده است.");
                if (!(r.PrevHash ?? []).AsSpan().SequenceEqual(prev ?? [])) return new(false, count, r.Seq, "پیوند زنجیره شکسته است.");
                var h = ComputeHash(r, r.Seq, r.PrevHash);
                if (!h.AsSpan().SequenceEqual(r.Hash ?? [])) return new(false, count, r.Seq, "محتوای رویداد تغییر کرده است.");
                prev = r.Hash; last = r.Seq; count++;
            }
        }
        return new(true, count, null, null);
    }

    public sealed class AuditRow
    {
        public long Id { get; set; }
        public long Seq { get; set; }
        public DateTime At { get; set; }
        public Guid? ActorId { get; set; }
        public string? ActorName { get; set; }
        public string Action { get; set; } = "";
        public string? ObjectType { get; set; }
        public string? ObjectId { get; set; }
        public Guid? WorkspaceId { get; set; }
        public string? Ip { get; set; }
        public string? UserAgent { get; set; }
        public string? Details { get; set; }
        public byte[]? PrevHash { get; set; }
        public byte[]? Hash { get; set; }
        public short? HashVersion { get; set; }
    }
}

/// <summary>Chains committed audit rows every second (one process at a time: advisory lock).</summary>
public sealed class AuditSealer(Db db, ILogger<AuditSealer> log) : BackgroundService
{
    private const long LockKey = 0x52_41_56_41_4C_02;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await SealOnce(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "audit sealing failed; retrying"); }
            await Task.Delay(TimeSpan.FromSeconds(1), stop).ContinueWith(_ => { });
        }
    }

    public async Task<int> SealOnce(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select pg_try_advisory_xact_lock(@k)", new { k = LockKey }, ct))) return 0;
        var tail = await c.QueryFirstOrDefaultAsync<(long Seq, byte[] Hash)?>(tx.Cmd("select seq, hash from core.audit_log where seq is not null order by seq desc limit 1", null, ct));
        long seq = tail?.Seq ?? 0;
        byte[]? prev = tail?.Hash;
        var rows = (await c.QueryAsync<AuditService.AuditRow>(tx.Cmd(
            $"select {AuditService.ChainColumns} from core.audit_log where seq is null order by id limit 2000 for update",
            null, ct))).ToList();
        foreach (var r in rows)
        {
            seq++;
            r.HashVersion = AuditService.CurrentHashVersion;
            var h = AuditService.ComputeHash(r, seq, prev);
            await c.ExecuteAsync(tx.Cmd("update core.audit_log set seq = @seq, prev_hash = @prev, hash = @h, hash_version = @v where id = @id",
                new { seq, prev, h, v = r.HashVersion, id = r.Id }, ct));
            prev = h;
        }
        await tx.CommitAsync(ct);
        return rows.Count;
    }
}
