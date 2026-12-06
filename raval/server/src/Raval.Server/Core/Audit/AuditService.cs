using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Core.Audit;

/// <summary>
/// Writes audit events. Pass the business transaction so the event commits (or rolls back) with the change;
/// <see cref="AuditSealer"/> chains committed rows into the tamper-evident chain afterwards.
/// <para>
/// With the server's master key the chain is keyed (<see cref="AuditKey"/>, hash version 3): nobody who can only write
/// to the database can recompute it. Events sealed before the key keep their format, pinned by the signed point where
/// the chain switched to the key (<c>core.audit_anchors</c>, kind <c>switch</c>); retention checkpoints are signed; signed
/// chain heads are kept outside the database (<see cref="HeadsFolder"/>, downloads, <c>raval audit-head</c>) and
/// <see cref="Verify(NpgsqlConnection, IReadOnlyList{KeptHead}, CancellationToken)"/> checks the database against them.
/// The table itself is append-only for the application's account (trigger <c>core.audit_log_guard</c>, migration 0507).
/// </para>
/// </summary>
public sealed class AuditService(Db db, RavalOptions? options = null)
{
    /// <summary>The chain key; null without a master key (the chain then stays unkeyed, hash version 2).</summary>
    public AuditKey? Key { get; } = AuditKey.From(options);

    /// <summary>Signed chain heads this server keeps (&lt;data&gt;\audit\heads); null without a data folder.</summary>
    public string? HeadsFolder { get; } = options is { DataDir.Length: > 0 } o ? HeadsFolderOf(o.DataDir) : null;

    public static string HeadsFolderOf(string dataDir) => Path.Combine(dataDir, "audit", "heads");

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
            name = ActorName(who),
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

    private static string? ActorName(UserContext who) => who.User?.DisplayName ?? (who.IsSystem ? "سامانه" : null);

    /// <summary>Unkeyed hash: SHA-256 of every column. Events sealed before the chain switched to the key, or on a server
    /// without a master key.</summary>
    public const short UnkeyedHashVersion = 2;

    /// <summary>Keyed hash: HMAC-SHA256 under <see cref="AuditKey"/> of the same text.</summary>
    public const short KeyedHashVersion = 3;

    /// <summary>The columns hashed and verified, in one place for the sealer and every verifier.</summary>
    public const string ChainColumns = "id, seq, at, actor_id, actor_name, action, object_type, object_id, workspace_id, ip, user_agent, details::text as details, prev_hash, hash, hash_version";

    /// <summary>Version 1 (rows sealed before version 2): sequence, time, actor id, action, object and details.</summary>
    public static byte[] ComputeHash(long seq, DateTime at, Guid? actor, string action, string? objectType, string? objectId, string? details, byte[]? prev)
    {
        var s = $"{seq}|{at.ToUniversalTime():O}|{actor}|{action}|{objectType}|{objectId}|{details}|{(prev is null ? "" : Convert.ToHexString(prev))}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(s));
    }

    /// <summary>
    /// The chain hash of a row at <paramref name="seq"/> after <paramref name="prev"/>, in the row's hash version: 1 (or
    /// null, the oldest rows) as above; 2 covers every column — actor name, workspace, IP and user agent included — each
    /// length-prefixed so text cannot move between fields; 3 is the same text under the chain key.
    /// </summary>
    public static byte[] ComputeHash(AuditRow r, long seq, byte[]? prev, AuditKey? key = null) => r.HashVersion switch
    {
        null or 1 => ComputeHash(seq, r.At, r.ActorId, r.Action, r.ObjectType, r.ObjectId, r.Details, prev),
        UnkeyedHashVersion => SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(r, seq, prev))),
        KeyedHashVersion => (key ?? throw new InvalidOperationException("hash version 3 needs the audit chain key")).Mac(Canonical(r, seq, prev)),
        _ => throw new ArgumentOutOfRangeException(nameof(r), $"unknown audit hash version {r.HashVersion}"),
    };

    private static string Canonical(AuditRow r, long seq, byte[]? prev)
    {
        var sb = new StringBuilder("v").Append(r.HashVersion);
        void Field(string? v)
        {
            sb.Append('|');
            if (v is null) sb.Append('-');
            else sb.Append(v.Length).Append(':').Append(v);
        }
        Field(seq.ToString(CultureInfo.InvariantCulture));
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
        return sb.ToString();
    }

    /// <summary><paramref name="Keyed"/>: the chain has switched to the key. <paramref name="HeadsChecked"/>: kept chain
    /// heads the database was compared with (heads older than the latest checkpoint are archived with their events).</summary>
    public sealed record VerifyResult(bool Ok, long Checked, long? BrokenAtSeq, string? Message, long FromSeq = 0, bool Keyed = false, int HeadsChecked = 0);

    /// <summary>A chain head to check the database against, and where it comes from (named when it does not match).</summary>
    public sealed record KeptHead(ChainHead Head, string Source);

    /// <summary>Recomputes the chain as it stands now (<see cref="VerifyNow"/>) on a connection of its own.</summary>
    public async Task<VerifyResult> Verify(CancellationToken ct = default)
    {
        await using var c = await db.OpenAsync(ct);
        return (await VerifyNow(c, null, ct)).Result;
    }

    /// <summary>
    /// A check of the chain as it stands now (<see cref="Verify(NpgsqlConnection, IReadOnlyList{KeptHead}, CancellationToken)"/>)
    /// in one snapshot of the database — a repeatable-read transaction of its own on <paramref name="c"/> — and its date,
    /// the database's clock as the snapshot is taken. However long it takes, the check reads the chain as it stood at its
    /// date: a change committed later is not in it. Of checks that overlap — the weekly one and an auditor's, the
    /// service's and <c>raval audit-verify</c> — the one dated later has seen all the earlier one saw, whichever ends or is
    /// recorded first, so the newest check by date is the one that saw the chain last.
    /// </summary>
    public async Task<(DateTime At, VerifyResult Result)> VerifyNow(NpgsqlConnection c, IReadOnlyList<KeptHead>? heads, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        // the transaction's first statement takes its snapshot, and the date with it
        var at = await c.ExecuteScalarAsync<DateTime>(new CommandDefinition("select clock_timestamp()", transaction: tx, cancellationToken: ct));
        var r = await Verify(c, heads, ct);
        await tx.CommitAsync(ct);
        return (at, r);
    }

    /// <summary>
    /// Recomputes the chain from the latest retention checkpoint, in batches on the one connection given, and reports the
    /// first thing that does not hold: the table's append-only guard turned off; the switch point, a checkpoint or a kept
    /// head whose signature fails or that was made with another key; a checkpoint without a signature that is not the
    /// one the switch point pinned; an event removed, changed or sealed in a format its place does not allow (an unkeyed
    /// event after the switch: a rewritten chain); the events before the switch no longer ending in the hash it signed;
    /// a kept head (recorded in the database, a file in <see cref="HeadsFolder"/>, or one of <paramref name="heads"/>)
    /// whose event now has another hash or is gone.
    /// </summary>
    public async Task<VerifyResult> Verify(NpgsqlConnection c, IReadOnlyList<KeptHead>? heads, CancellationToken ct)
    {
        var key = Key;
        long start = 0;
        Anchor? sw = null;
        VerifyResult Broken(string message, long? at = null, long counted = 0) => new(false, counted, at, message, start, sw is not null);

        var guard = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "select tgenabled::text from pg_trigger where tgrelid = 'core.audit_log'::regclass and tgname = 'audit_log_guard'", cancellationToken: ct));
        if (guard is not ("O" or "A")) return Broken("محافظت جدول رویدادنگار در پایگاه داده خاموش یا حذف شده است.");

        sw = await c.QueryFirstOrDefaultAsync<Anchor>(new CommandDefinition($"select {AnchorColumns} from core.audit_anchors where kind = 'switch'", cancellationToken: ct));
        var checkpoints = (await c.QueryAsync<Checkpoint>(new CommandDefinition(
            "select seq, hash, rows_removed, created_at, key_id, signature from core.audit_checkpoints order by seq", cancellationToken: ct))).ToList();
        var kept = (await c.QueryAsync<Anchor>(new CommandDefinition($"select {AnchorColumns} from core.audit_anchors where kind = 'head' order by seq", cancellationToken: ct)))
            .Select(a => new KeptHead(new ChainHead(a.Seq, a.Hash, a.SwitchSeq ?? -1, a.At, a.KeyId, a.Signature), $"سرآیند ثبت‌شده در {Jalali.Format(a.At, true, true)}"))
            .ToList();
        var (files, unreadable) = HeadFiles();
        if (unreadable is not null) return Broken(unreadable);
        kept.AddRange(files);
        kept.AddRange(heads ?? []);

        // the key, and the point where the chain switched to it
        const string noKey = "کلید زنجیره در دسترس نیست: کلید اصلی سرور (security.masterKey در raval.json) را بررسی کنید.";
        const string noSwitch = "نقطهٔ آغاز زنجیرهٔ کلیددار در پایگاه داده نیست: رویدادنگار بازنویسی یا با نسخهٔ قدیمی‌تری جایگزین شده است.";
        var signedCheckpoints = checkpoints.Any(k => k.Signature is not null);
        if (key is null)
        {
            if (sw is not null || signedCheckpoints || kept.Count > 0) return Broken(noKey);
        }
        else if (sw is null)
        {
            if (signedCheckpoints || kept.Count > 0) return Broken(noSwitch);
        }
        else if (sw.KeyId != key.Id) return Broken("زنجیره با کلید دیگری مهر شده است: کلید اصلی این سرور با کلید آن یکی نیست.");
        else if (!key.Verify(AuditSigned.Switch(sw.Seq, sw.Hash, sw.CheckpointSeq, sw.CheckpointHash, sw.At, sw.KeyId), sw.Signature))
            return Broken("امضای نقطهٔ آغاز زنجیرهٔ کلیددار معتبر نیست.");

        // retention checkpoints: signed, or the unsigned one the switch point pinned
        foreach (var k in checkpoints.Where(k => k.Signature is not null))
            if (key is null || k.KeyId != key.Id || !key.Verify(AuditSigned.Checkpoint(k.Seq, k.Hash, k.RowsRemoved, k.CreatedAt, k.KeyId!), k.Signature))
                return Broken($"امضای نقطهٔ بایگانی تا ردیف {Fa(k.Seq)} معتبر نیست.", k.Seq);
        var cp = checkpoints.LastOrDefault();
        if (cp is { Signature: null } && sw is not null && !(cp.Seq == sw.CheckpointSeq && Same(cp.Hash, sw.CheckpointHash)))
            return Broken($"نقطهٔ بایگانی تا ردیف {Fa(cp.Seq)} امضا ندارد: رویدادهای پیش از آن بیرون از بایگانی رویدادنگار حذف شده‌اند.", cp.Seq);
        start = cp?.Seq ?? 0;
        if (sw is not null && cp is not null && cp.Seq == sw.Seq && !Same(cp.Hash, sw.Hash))
            return Broken("نقطهٔ بایگانی با نقطهٔ آغاز زنجیرهٔ کلیددار نمی‌خواند.", cp.Seq);

        // kept heads (key and switch point are known here when there are any): signed for this chain, then met on the way
        var pending = new Dictionary<long, List<KeptHead>>();
        var headsChecked = 0;
        foreach (var h in kept)
        {
            if (h.Head.KeyId != key!.Id) return Broken($"{h.Source} با کلید دیگری امضا شده است.");
            if (!key.Verify(h.Head.SignedText, h.Head.Signature)) return Broken($"امضای {h.Source} معتبر نیست.");
            if (h.Head.SwitchSeq != sw!.Seq) return Broken($"{h.Source} آغاز زنجیرهٔ کلیددار را جای دیگری دیده است: رویدادنگار بازنویسی شده است.");
            if (h.Head.Seq > start)
            {
                if (!pending.TryGetValue(h.Head.Seq, out var list)) pending[h.Head.Seq] = list = [];
                list.Add(h);
            }
            // archived since: only a checkpoint at that very place is left to compare with
            else if (checkpoints.FirstOrDefault(k => k.Seq == h.Head.Seq) is { } at)
            {
                if (!Same(at.Hash, h.Head.Hash)) return Broken($"رویدادنگار با {h.Source} نمی‌خواند: رویدادهای تا ردیف {Fa(h.Head.Seq)} جایگزین شده‌اند.", h.Head.Seq);
                headsChecked++;
            }
        }

        long last = start, count = 0;
        var prev = cp?.Hash;
        while (true)
        {
            var rows = (await c.QueryAsync<AuditRow>(new CommandDefinition(
                $"select {ChainColumns} from core.audit_log where seq > @last order by seq limit 5000", new { last }, cancellationToken: ct))).ToList();
            if (rows.Count == 0) break;
            foreach (var r in rows)
            {
                if (r.Seq != last + 1) return Broken($"ردیف {Fa(last + 1)} حذف شده است.", r.Seq, count);
                if (!Same(r.PrevHash, prev)) return Broken("پیوند زنجیره شکسته است.", r.Seq, count);
                var afterSwitch = sw is not null && r.Seq > sw.Seq;
                var format = r.HashVersion switch
                {
                    KeyedHashVersion when key is null => noKey,
                    KeyedHashVersion when sw is null => noSwitch,
                    KeyedHashVersion when !afterSwitch => "این رویداد پیش از آغاز زنجیرهٔ کلیددار با کلید مهر شده است: زنجیره جابه‌جا شده است.",
                    KeyedHashVersion => null,
                    null or 1 or UnkeyedHashVersion when afterSwitch => "این رویداد پس از آغاز زنجیرهٔ کلیددار بدون کلید مهر شده است: زنجیره بازنویسی شده است.",
                    null or 1 or UnkeyedHashVersion => null,
                    _ => "قالب مهر این رویداد شناخته نیست.",
                };
                if (format is not null) return Broken(format, r.Seq, count);
                if (!Same(ComputeHash(r, r.Seq, r.PrevHash, key), r.Hash)) return Broken("محتوای رویداد تغییر کرده است.", r.Seq, count);
                if (sw is not null && r.Seq == sw.Seq && !Same(r.Hash, sw.Hash))
                    return Broken("رویدادهای پیش از آغاز زنجیرهٔ کلیددار تغییر کرده‌اند.", r.Seq, count);
                if (pending.Remove(r.Seq, out var met))
                    foreach (var h in met)
                    {
                        if (!Same(h.Head.Hash, r.Hash))
                            return Broken($"رویدادنگار با {h.Source} نمی‌خواند: رویدادهای تا ردیف {Fa(r.Seq)} تغییر کرده یا جایگزین شده‌اند.", r.Seq, count);
                        headsChecked++;
                    }
                prev = r.Hash;
                last = r.Seq;
                count++;
            }
        }
        if (sw is not null && sw.Seq > start && last < sw.Seq)
            return Broken($"رویدادهای پایانی زنجیره تا ردیف {Fa(sw.Seq)} حذف شده‌اند.", last + 1, count);
        if (pending.Count > 0)
        {
            var h = pending.MinBy(p => p.Key).Value[0];
            return Broken($"رویدادهای پس از ردیف {Fa(last)} حذف شده‌اند: {h.Source} زنجیره را تا ردیف {Fa(h.Head.Seq)} دیده بود.", last + 1, count);
        }
        return new(true, count, null, null, start, sw is not null, headsChecked);
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    private static bool Same(byte[]? a, byte[]? b) => (a ?? []).AsSpan().SequenceEqual(b ?? []);

    // ------------------------------------------------------------------------------------------ switch point and heads

    private const string AnchorColumns = "seq, hash, switch_seq, checkpoint_seq, checkpoint_hash, at, key_id, signature, created_by_name, file";

    /// <summary>A signed record in <c>core.audit_anchors</c>: the switch point to the key, or a chain head given out.</summary>
    public sealed class Anchor
    {
        public long Seq { get; set; }
        public byte[]? Hash { get; set; }
        public long? SwitchSeq { get; set; }
        public long? CheckpointSeq { get; set; }
        public byte[]? CheckpointHash { get; set; }
        public DateTime At { get; set; }
        public string KeyId { get; set; } = "";
        public byte[] Signature { get; set; } = [];
        public string? CreatedByName { get; set; }
        public string? File { get; set; }
    }

    private sealed class Checkpoint
    {
        public long Seq { get; set; }
        public byte[] Hash { get; set; } = [];
        public long RowsRemoved { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? KeyId { get; set; }
        public byte[]? Signature { get; set; }
    }

    /// <summary>Where the chain switched to the key, if it has.</summary>
    public static Task<Anchor?> SwitchPoint(NpgsqlConnection c, NpgsqlTransaction? tx, CancellationToken ct) =>
        c.QueryFirstOrDefaultAsync<Anchor?>(new CommandDefinition($"select {AnchorColumns} from core.audit_anchors where kind = 'switch'", transaction: tx, cancellationToken: ct));

    /// <summary>The last sealed event's place and hash; the latest checkpoint's when every event was archived; (0, null) for none.</summary>
    private static async Task<(long Seq, byte[]? Hash)> Tail(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) =>
        await c.QueryFirstOrDefaultAsync<(long, byte[]?)?>(tx.Cmd("select seq, hash from core.audit_log where seq is not null order by seq desc limit 1", null, ct))
        ?? await c.QueryFirstOrDefaultAsync<(long, byte[]?)?>(tx.Cmd("select seq, hash from core.audit_checkpoints order by seq desc limit 1", null, ct))
        ?? (0, null);

    /// <summary>
    /// Starts the keyed chain where the unkeyed one ends (once, under the sealer's lock): events sealed so far keep their
    /// format and are pinned by the signed switch point (the hash of the last of them and the checkpoint the chain then
    /// started from); every event after it is keyed. Refused when the log shows it was keyed before — a keyed event at
    /// its end, a signed checkpoint, a recorded head, a head file kept on this server: starting again there would bless a
    /// rewritten log or one restored from an older copy.
    /// </summary>
    internal async Task<(Anchor? Switch, string? Refused)> StartKeyedChain(NpgsqlConnection c, NpgsqlTransaction tx, AuditKey key, CancellationToken ct)
    {
        var keyedBefore = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
            select coalesce((select hash_version = 3 from core.audit_log where seq is not null order by seq desc limit 1), false)
                or exists(select 1 from core.audit_checkpoints where signature is not null)
                or exists(select 1 from core.audit_anchors)
            """, null, ct));
        if (keyedBefore || HasHeadFiles())
            return (null, "رویدادنگار پیش‌تر با کلید مهر شده است اما نقطهٔ آغاز زنجیرهٔ کلیددار در پایگاه داده نیست؛ اگر پایگاه داده "
                + "از نسخهٔ پشتیبان بازیابی شده است، سرآیندهای پیشین (پوشهٔ audit\\heads در پوشهٔ داده) را جای دیگری ببرید.");
        var (seq, hash) = await Tail(c, tx, ct);
        var cp = await c.QueryFirstOrDefaultAsync<(long Seq, byte[] Hash)?>(tx.Cmd("select seq, hash from core.audit_checkpoints order by seq desc limit 1", null, ct));
        var sw = new Anchor { Seq = seq, Hash = hash, CheckpointSeq = cp?.Seq, CheckpointHash = cp?.Hash, At = AuditSigned.Now(), KeyId = key.Id, CreatedByName = "سامانه" };
        sw.Signature = key.Mac(AuditSigned.Switch(sw.Seq, sw.Hash, sw.CheckpointSeq, sw.CheckpointHash, sw.At, sw.KeyId));
        await c.ExecuteAsync(tx.Cmd("""
            insert into core.audit_anchors (id, kind, seq, hash, checkpoint_seq, checkpoint_hash, at, key_id, signature, created_by_name)
            values (@id, 'switch', @Seq, @Hash, @CheckpointSeq, @CheckpointHash, @At, @KeyId, @Signature, @CreatedByName)
            """, new { id = Guid.CreateVersion7(), sw.Seq, sw.Hash, sw.CheckpointSeq, sw.CheckpointHash, sw.At, sw.KeyId, sw.Signature, sw.CreatedByName }, ct));
        await Write(UserContext.System(), "audit.keyed", null, null, new { switchSeq = sw.Seq, keyId = sw.KeyId }, tx: tx, ct: ct);
        return (sw, null);
    }

    /// <summary>The first head, at the switch point, kept as soon as the keyed chain starts: from then on the heads folder
    /// is never empty, so a switch point removed from the database cannot quietly start again.</summary>
    internal void KeepSwitchHead(Anchor sw, AuditKey key)
    {
        var head = ChainHead.Sign(key, sw.Seq, sw.Hash, sw.Seq, sw.At);
        KeepHeadFile(head, head.ToJson(null));
    }

    /// <summary>
    /// Signs the head of the chain (its last sealed event; the latest checkpoint when every event was archived), records it
    /// in <c>core.audit_anchors</c> and keeps it as a file in <see cref="HeadsFolder"/>; the JSON is the file to keep away
    /// from the server. A head someone takes (<paramref name="trigger"/> other than "nightly") is audited
    /// <c>audit.head_exported</c>. Needs the key and the keyed chain.
    /// </summary>
    public async Task<(ChainHead Head, JsonObject Json, string? File)> WriteHead(UserContext who, string? organization, string trigger, CancellationToken ct)
    {
        var key = Key ?? throw ApiException.Conflict("کلید اصلی سرور (security.masterKey در raval.json) تنظیم نشده است؛ زنجیرهٔ رویدادنگار کلید ندارد.");
        var head = await db.Tx(async (c, tx) =>
        {
            var sw = await SwitchPoint(c, tx, ct) ?? throw ApiException.Conflict("زنجیرهٔ کلیددار هنوز آغاز نشده است؛ کمی بعد دوباره امتحان کنید.");
            var (seq, hash) = await Tail(c, tx, ct);
            var h = ChainHead.Sign(key, seq, hash, sw.Seq, AuditSigned.Now());
            var file = HeadFileName(h);
            await c.ExecuteAsync(tx.Cmd("""
                insert into core.audit_anchors (id, kind, seq, hash, switch_seq, at, key_id, signature, created_by, created_by_name, file)
                values (@id, 'head', @Seq, @Hash, @SwitchSeq, @At, @KeyId, @Signature, @by, @byName, @file)
                """, new { id = Guid.CreateVersion7(), h.Seq, h.Hash, h.SwitchSeq, h.At, h.KeyId, h.Signature, by = who.User?.Id, byName = ActorName(who), file }, ct));
            if (trigger != "nightly")
                await Write(who, "audit.head_exported", null, null,
                    new { seq = h.Seq, hash = h.Hash is null ? null : Convert.ToHexStringLower(h.Hash), keyId = h.KeyId, trigger, file }, tx: tx, ct: ct);
            return h;
        }, ct);
        var json = head.ToJson(organization);
        return (head, json, KeepHeadFile(head, json));
    }

    public static readonly JsonSerializerOptions HeadJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string HeadFileName(ChainHead h) => string.Create(CultureInfo.InvariantCulture, $"head-{h.Seq:D12}-{h.At:yyyyMMdd-HHmmss-ffffff}.json");

    /// <summary>Writes a head into the heads folder, whole or not at all (a temporary name, then a rename); null when it
    /// could not be written (the head is recorded in the database all the same).</summary>
    private string? KeepHeadFile(ChainHead head, JsonObject json)
    {
        if (HeadsFolder is null) return null;
        try
        {
            Directory.CreateDirectory(HeadsFolder);
            var file = Path.Combine(HeadsFolder, HeadFileName(head));
            File.WriteAllText(file + ".tmp", json.ToJsonString(HeadJson), new UTF8Encoding(false));
            File.Move(file + ".tmp", file, overwrite: true);
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool HasHeadFiles() => HeadsFolder is not null && Directory.Exists(HeadsFolder) && Directory.EnumerateFiles(HeadsFolder, "*.json").Any();

    /// <summary>
    /// After <c>raval restore</c>: the heads kept since the backup describe events the restored log no longer has. They
    /// move to audit\heads-before-restore-&lt;time&gt; (evidence of what the restore removed; a verification given them
    /// still shows it) and the move is audited <c>audit.heads_set_aside</c>; otherwise every verification would report
    /// those events removed, and over a log restored from before the key the keyed chain could not start again. Returns
    /// the folder they went to, or null when none were kept.
    /// </summary>
    public static async Task<string?> SetHeadsAside(Db db, string dataDir, string backup, CancellationToken ct = default)
    {
        var heads = HeadsFolderOf(dataDir);
        if (!Directory.Exists(heads) || !Directory.EnumerateFileSystemEntries(heads).Any()) return null;
        var name = "heads-before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var aside = Path.Combine(Path.GetDirectoryName(heads)!, name);
        for (var i = 2; Directory.Exists(aside); i++) aside = Path.Combine(Path.GetDirectoryName(heads)!, $"{name}-{i}");
        Directory.Move(heads, aside);
        await db.Exec("insert into core.audit_log (actor_name, action, details) values ('raval restore', 'audit.heads_set_aside', @details)",
            new { details = new Jsonb(new JsonObject { ["folder"] = aside, ["backup"] = backup }) }, ct);
        return aside;
    }

    /// <summary>The heads kept in <see cref="HeadsFolder"/>; a file there that is not a head is a problem (written over).</summary>
    private (List<KeptHead> Heads, string? Problem) HeadFiles()
    {
        var list = new List<KeptHead>();
        if (HeadsFolder is null || !Directory.Exists(HeadsFolder)) return (list, null);
        foreach (var f in Directory.EnumerateFiles(HeadsFolder, "*.json").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(f);
            ChainHead? head = null;
            string? error;
            try { head = ChainHead.Parse(JsonNode.Parse(File.ReadAllText(f)), out error); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { error = "خوانده نشد."; }
            if (head is null) return (list, $"فایل سرآیند «{name}» در پوشهٔ سرآیندهای زنجیره درست نیست: {error}");
            list.Add(new(head, $"سرآیند «{name}»"));
        }
        return (list, null);
    }

    /// <summary>Records a retention checkpoint — signed under the key — in the transaction that removes the events it
    /// covers (the table's guard lets only events a checkpoint covers be deleted).</summary>
    public async Task AddCheckpoint(NpgsqlConnection c, NpgsqlTransaction tx, long seq, byte[] hash, long rowsRemoved, string? archiveFile, CancellationToken ct)
    {
        var key = Key;
        var at = AuditSigned.Now();
        await c.ExecuteAsync(tx.Cmd("""
            insert into core.audit_checkpoints (seq, hash, rows_removed, archive_file, created_at, key_id, signature)
            values (@seq, @hash, @rowsRemoved, @archiveFile, @at, @keyId, @signature)
            """, new { seq, hash, rowsRemoved, archiveFile, at, keyId = key?.Id, signature = key?.Mac(AuditSigned.Checkpoint(seq, hash, rowsRemoved, at, key.Id)) }, ct));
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

/// <summary>
/// Chains committed audit rows every second (one process at a time: advisory lock). With the chain key the first run
/// starts the keyed chain (<see cref="AuditService.StartKeyedChain"/>); while that is refused rows stay unsealed (the
/// verification reports why, and stale rows) and the sealer tries again every minute.
/// </summary>
public sealed class AuditSealer(Db db, AuditService audit, ILogger<AuditSealer> log) : BackgroundService
{
    /// <summary>The transaction-level advisory lock a sealer holds while it seals. Whoever rewrites the chain (a
    /// migration, a DBA, a test that rewinds it) holds it too, in the transaction that rewrites it: no sealer reads the
    /// chain's end or seals events in between.</summary>
    public const long LockKey = 0x52_41_56_41_4C_02;

    /// <summary>Events sealed in one transaction (<see cref="SealOnce"/> goes on batch after batch).</summary>
    internal const int Batch = 2000;
    private AuditService.Anchor? _switch;
    private DateTime _reported;

    /// <summary>Why events are left unsealed (the keyed chain could not start), or null.</summary>
    public string? Blocked { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            // a sealer at work (SealOnce, another process's) is not waited for: the next second comes soon enough
            try { await Seal(wait: false, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "audit sealing failed; retrying"); }
            await Task.Delay(Blocked is null ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(1), stop).ContinueWith(_ => { });
        }
    }

    /// <summary>
    /// Seals now every event committed before the call, and returns how many it sealed. A sealer already at work — the
    /// run of every second, or another process's — is waited for, not skipped: it may have read the unsealed events
    /// before the newest of them committed, and would leave them for its next run. Nothing committed before the call is
    /// left unsealed, unless the keyed chain cannot start (<see cref="Blocked"/>).
    /// </summary>
    public async Task<int> SealOnce(CancellationToken ct = default)
    {
        var total = 0;
        while (true)
        {
            var sealedNow = await Seal(wait: true, ct);
            total += sealedNow;
            if (sealedNow < Batch) return total;
        }
    }

    /// <summary>One batch under the lock: with <paramref name="wait"/> after a sealer at work has finished, else nothing
    /// (0) while one is.</summary>
    private async Task<int> Seal(bool wait, CancellationToken ct)
    {
        AuditService.Anchor? started = null;
        int count;
        var key = audit.Key;
        await using (var c = await db.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            if (wait) await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(@k)", new { k = LockKey }, ct));
            else if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select pg_try_advisory_xact_lock(@k)", new { k = LockKey }, ct))) return 0;
            var version = AuditService.UnkeyedHashVersion;
            if (key is not null)
            {
                if (_switch is null)
                {
                    _switch = await AuditService.SwitchPoint(c, tx, ct);
                    if (_switch is null)
                    {
                        (started, var refused) = await audit.StartKeyedChain(c, tx, key, ct);
                        if (started is null)
                        {
                            Blocked = refused;
                            if (DateTime.UtcNow - _reported > TimeSpan.FromMinutes(10))
                            {
                                _reported = DateTime.UtcNow;
                                log.LogError("audit events are left unsealed: {Reason}", refused);
                            }
                            return 0;
                        }
                    }
                }
                version = AuditService.KeyedHashVersion;
            }
            Blocked = null;
            var tail = await c.QueryFirstOrDefaultAsync<(long Seq, byte[] Hash)?>(tx.Cmd("select seq, hash from core.audit_log where seq is not null order by seq desc limit 1", null, ct));
            long seq = tail?.Seq ?? await c.ExecuteScalarAsync<long?>(tx.Cmd("select max(seq) from core.audit_checkpoints", null, ct)) ?? 0;
            var prev = tail?.Hash ?? await c.ExecuteScalarAsync<byte[]?>(tx.Cmd("select hash from core.audit_checkpoints where seq = @seq", new { seq }, ct));
            var rows = (await c.QueryAsync<AuditService.AuditRow>(tx.Cmd(
                $"select {AuditService.ChainColumns} from core.audit_log where seq is null order by id limit {Batch} for update",
                null, ct))).ToList();
            foreach (var r in rows)
            {
                seq++;
                r.HashVersion = version;
                var h = AuditService.ComputeHash(r, seq, prev, key);
                await c.ExecuteAsync(tx.Cmd("update core.audit_log set seq = @seq, prev_hash = @prev, hash = @h, hash_version = @v where id = @id",
                    new { seq, prev, h, v = r.HashVersion, id = r.Id }, ct));
                prev = h;
            }
            await tx.CommitAsync(ct);
            count = rows.Count;
        }
        if (started is not null)
        {
            _switch = started;
            audit.KeepSwitchHead(started, key!);
        }
        return count;
    }
}
