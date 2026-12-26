using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Raval.App;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// The audit chain against those who can write to the database — the application's own account, a DBA, a restored copy:
/// the chain is keyed with a key derived from the server's master key (never in the database), events sealed before the
/// key stay verifiable behind a signed switch point, retention checkpoints are signed, signed chain heads kept outside
/// the database show events removed from the end or replaced, and the table is append-only for the application.
/// </summary>
public class AuditKeyedChainTests
{
    /// <summary>A database of its own and a server's options: master key, data folder.</summary>
    private sealed class Server : IAsyncDisposable
    {
        public TestDb Database { get; } = new();
        public RavalOptions Options { get; private set; } = null!;
        public AuditService Audit { get; private set; } = null!;
        public AuditSealer Sealer { get; private set; } = null!;
        public Db Db => Database.Db;

        public static async Task<Server> Start()
        {
            var s = new Server();
            await s.Database.InitializeAsync();
            var cs = new NpgsqlConnectionStringBuilder(s.Database.ConnectionString);
            var dir = Path.Combine(Path.GetTempPath(), "raval-audit-" + s.Database.Name);
            s.Options = new RavalOptions
            {
                DataDir = dir,
                ConfigFile = Path.Combine(dir, "raval.json"),
                Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
                Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            };
            s.Audit = new AuditService(s.Db, s.Options);
            s.Sealer = s.SealerOf(s.Audit);
            return s;
        }

        public AuditSealer SealerOf(AuditService audit) => new(Db, audit, NullLogger<AuditSealer>.Instance);

        public async ValueTask DisposeAsync()
        {
            await Database.DisposeAsync();
            try { Directory.Delete(Options.DataDir, true); } catch { }
        }
    }

    private static async Task Payments(AuditService audit, int from, int to)
    {
        for (var i = from; i <= to; i++) await audit.Write(UserContext.System(), "payment.approved", "payment", i.ToString(), new { amount = i * 100 });
    }

    /// <summary>Runs <paramref name="work"/> in a transaction, verifies on its connection (seeing the change), rolls back.</summary>
    private static async Task<AuditService.VerifyResult> Check(Server s, Func<NpgsqlConnection, NpgsqlTransaction, Task> work, IReadOnlyList<AuditService.KeptHead>? heads = null)
    {
        await using var c = await s.Db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await work(c, tx);
        var r = await s.Audit.Verify(c, heads, default);
        await tx.RollbackAsync();
        return r;
    }

    /// <summary>As someone who may switch the audit tables' guards off (their owner, a DBA): off, the change, on again.</summary>
    private static Task<AuditService.VerifyResult> Attacked(Server s, Func<NpgsqlConnection, Task> attack, IReadOnlyList<AuditService.KeptHead>? heads = null) =>
        Check(s, async (c, _) =>
        {
            await Guards(c, false);
            await attack(c);
            await Guards(c, true);
        }, heads);

    private static async Task Guards(NpgsqlConnection c, bool on)
    {
        foreach (var table in new[] { "core.audit_log", "core.audit_checkpoints", "core.audit_anchors" })
            await c.ExecuteAsync($"alter table {table} {(on ? "enable" : "disable")} trigger user");
    }

    /// <summary>What a writer of the database can do: change the details of the event at <paramref name="seq"/> (or keep
    /// them) and recompute every hash from it up to <paramref name="upTo"/>, in <paramref name="version"/> (the row's own
    /// when null; version 3 under <paramref name="key"/>).</summary>
    private static async Task Rewrite(NpgsqlConnection c, long seq, string? details, short? version, AuditKey? key = null, long upTo = long.MaxValue)
    {
        if (details is not null) await c.ExecuteAsync("update core.audit_log set details = @details::jsonb where seq = @seq", new { details, seq });
        var prev = await c.ExecuteScalarAsync<byte[]?>("select hash from core.audit_log where seq = @p", new { p = seq - 1 });
        var rows = (await c.QueryAsync<AuditService.AuditRow>(
            $"select {AuditService.ChainColumns} from core.audit_log where seq >= @seq and seq <= @upTo order by seq", new { seq, upTo })).ToList();
        foreach (var r in rows)
        {
            r.HashVersion = version ?? r.HashVersion;
            var h = AuditService.ComputeHash(r, r.Seq, prev, key);
            await c.ExecuteAsync("update core.audit_log set prev_hash = @prev, hash = @h, hash_version = @v where id = @id", new { prev, h, v = r.HashVersion, id = r.Id });
            prev = h;
        }
    }

    /// <summary>Seals what is unsealed in the oldest format (version 1, hash_version left null), as servers before version 2 did.</summary>
    private static Task SealVersionOne(Db db) => db.Tx(async (c, tx) =>
    {
        var tail = await c.QueryFirstOrDefaultAsync<(long Seq, byte[] Hash)?>(tx.Cmd("select seq, hash from core.audit_log where seq is not null order by seq desc limit 1"));
        long seq = tail?.Seq ?? 0;
        var prev = tail?.Hash;
        foreach (var r in await c.QueryAsync<AuditService.AuditRow>(tx.Cmd($"select {AuditService.ChainColumns} from core.audit_log where seq is null order by id")))
        {
            seq++;
            var h = AuditService.ComputeHash(seq, r.At, r.ActorId, r.Action, r.ObjectType, r.ObjectId, r.Details, prev);
            await c.ExecuteAsync(tx.Cmd("update core.audit_log set seq = @seq, prev_hash = @prev, hash = @h where id = @id", new { seq, prev, h, id = r.Id }));
            prev = h;
        }
    });

    private static Task<long> SeqOf(Server s, string payment) => s.Db.Scalar<long>("select seq from core.audit_log where object_type = 'payment' and object_id = @payment", new { payment });

    [DbFact]
    public async Task AnEventRewrittenWithItsChainRecomputedIsCaught()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 5);
        await s.Sealer.SealOnce();
        var ok = await s.Audit.Verify();
        Assert.True(ok.Ok, ok.Message);
        Assert.True(ok.Keyed);
        Assert.Equal(0, await s.Db.Scalar<int>("select count(*)::int from core.audit_log where hash_version is distinct from 3"));
        var third = await SeqOf(s, "3");

        // recomputed the way anyone with the database could before: without a key
        var r = await Attacked(s, c => Rewrite(c, third, "{\"amount\": 1}", AuditService.UnkeyedHashVersion));
        Assert.False(r.Ok);
        Assert.Equal(third, r.BrokenAtSeq);
        Assert.Contains("بدون کلید", r.Message);

        // recomputed under a key of one's own
        r = await Attacked(s, c => Rewrite(c, third, "{\"amount\": 1}", AuditService.KeyedHashVersion, new AuditKey(RandomNumberGenerator.GetBytes(32))));
        Assert.False(r.Ok);
        Assert.Equal(third, r.BrokenAtSeq);
        Assert.Contains("محتوای رویداد تغییر کرده است", r.Message);

        // with the guard off and nothing changed it still verifies; the guard left off does not
        Assert.True((await Attacked(s, _ => Task.CompletedTask)).Ok);
        r = await Check(s, (c, _) => c.ExecuteAsync("alter table core.audit_log disable trigger audit_log_guard"));
        Assert.Contains("محافظت جدول رویدادنگار", r.Message);
    }

    [DbFact]
    public async Task TheApplicationsAccountCannotChangeOrRemoveEvents()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 3);
        await s.Sealer.SealOnce();
        async Task Refused(string sql)
        {
            var e = await Record.ExceptionAsync(() => s.Db.Exec(sql));
            Assert.True(e is PostgresException { SqlState: "42501" }, $"{sql}: {e?.Message ?? "allowed"}");
        }
        await Refused("update core.audit_log set details = '{\"amount\": 1}'::jsonb where object_id = '2'");
        await Refused("update core.audit_log set seq = null, prev_hash = null, hash = null where object_id = '2'");
        await Refused("delete from core.audit_log where object_id = '3'");
        await Refused("truncate core.audit_log");
        await Refused("update core.audit_checkpoints set rows_removed = 0");
        await Refused("delete from core.audit_anchors");
        await Refused("truncate core.audit_anchors");
        // an event not sealed yet cannot change either; sealing it is the one change there is
        await Payments(s.Audit, 4, 4);
        await Refused("update core.audit_log set details = '{\"amount\": 1}'::jsonb where object_id = '4'");
        Assert.Equal(1, await s.Sealer.SealOnce());
        var r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
    }

    /// <summary>
    /// Sealing now (<see cref="AuditSealer.SealOnce"/>) seals every event committed before it: a sealer at work — the
    /// server's run of every second, another process's — is waited for, not skipped, since it may have read the unsealed
    /// events before the newest of them committed and would leave them for its next run.
    /// </summary>
    [DbFact]
    public async Task SealingNowWaitsForASealerAtWork()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 2);
        await s.Sealer.SealOnce();
        await using var other = await s.Db.OpenAsync(); // another sealer in the middle of its run holds the sealers' lock
        await using var run = await other.BeginTransactionAsync();
        await other.ExecuteAsync("select pg_advisory_xact_lock(@k)", new { k = AuditSealer.LockKey }, run);
        await Payments(s.Audit, 3, 3);

        // until it either waits for the lock or returns (the time limit only keeps a broken build from hanging)
        var sealing = s.Sealer.SealOnce();
        var waits = false;
        for (var stop = DateTime.UtcNow.AddMinutes(2); !sealing.IsCompleted && !waits && DateTime.UtcNow < stop;)
        {
            waits = await s.Db.Scalar<bool>("""
                select exists(select 1 from pg_locks where locktype = 'advisory' and not granted
                    and database = (select oid from pg_database where datname = current_database()) and (classid::bigint << 32) + objid::bigint = @k)
                """, new { k = AuditSealer.LockKey });
            if (!waits) await Task.Delay(20);
        }
        Assert.False(sealing.IsCompleted, "sealing now returned while another sealer was at work");
        Assert.True(waits);
        await run.CommitAsync();
        Assert.Equal(1, await sealing);
        Assert.NotNull(await s.Db.Scalar<long?>("select seq from core.audit_log where object_type = 'payment' and object_id = '3'"));
        var r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
    }

    /// <summary>Sealing now seals every event waiting, however many: batch after batch (<see cref="AuditSealer.Batch"/> in
    /// one transaction), not the first batch only.</summary>
    [DbFact]
    public async Task SealingNowSealsEveryEventWaitingBatchAfterBatch()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 1);
        await s.Sealer.SealOnce(); // the keyed chain starts
        await s.Db.Exec("""
            insert into core.audit_log (actor_name, action, object_type, object_id, details)
            select 'test', 'payment.approved', 'payment', i::text, jsonb_build_object('amount', i * 100) from generate_series(2, @last) i
            """, new { last = AuditSealer.Batch + 2 });
        Assert.Equal(AuditSealer.Batch + 1, await s.Sealer.SealOnce());
        Assert.Equal(0, await s.Db.Scalar<long>("select count(*) from core.audit_log where seq is null"));
        var r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
        Assert.Equal(await s.Db.Scalar<long>("select count(*) from core.audit_log"), r.Checked);
    }

    [DbFact]
    public async Task EventsSealedBeforeTheKeyStillVerifyAndStayPinned()
    {
        await using var s = await Server.Start();
        // before the upgrade: a server without the key sealed two events in the oldest format and three in version 2
        var before = new AuditService(s.Db);
        await Payments(before, 1, 2);
        await SealVersionOne(s.Db);
        await Payments(before, 3, 5);
        await s.SealerOf(before).SealOnce();
        Assert.True((await before.Verify()).Ok);
        var legacyTail = await s.Db.Scalar<long>("select max(seq) from core.audit_log");

        // the first start with the key: the chain switches to it where it ended
        Assert.True(await s.Sealer.SealOnce() >= 1);
        var sw = await s.Db.One<(long Seq, string KeyId)>("select seq, key_id from core.audit_anchors where kind = 'switch'");
        Assert.Equal(legacyTail, sw.Seq);
        Assert.Equal(s.Audit.Key!.Id, sw.KeyId);
        Assert.True(await s.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'audit.keyed' and hash_version = 3)"));
        Assert.Single(Directory.GetFiles(s.Audit.HeadsFolder!, "*.json")); // the head at the switch point
        await Payments(s.Audit, 6, 7);
        await s.Sealer.SealOnce();
        Assert.Equal(2, await s.Db.Scalar<int>("select count(*)::int from core.audit_log where object_type = 'payment' and hash_version is null"));
        Assert.Equal(3, await s.Db.Scalar<int>("select count(*)::int from core.audit_log where object_type = 'payment' and hash_version = 2"));
        Assert.Equal(0, await s.Db.Scalar<int>("select count(*)::int from core.audit_log where seq > @legacyTail and hash_version is distinct from 3", new { legacyTail }));
        var r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
        Assert.True(r.Keyed);
        Assert.Equal(await s.Db.Scalar<long>("select count(*) from core.audit_log"), r.Checked);

        // the events before the switch can still be recomputed without a key, but no longer end where the switch says
        var second = await SeqOf(s, "2");
        r = await Attacked(s, c => Rewrite(c, second, "{\"amount\": 1}", null, upTo: legacyTail));
        Assert.False(r.Ok);
        Assert.Equal(legacyTail, r.BrokenAtSeq);
        Assert.Contains("پیش از آغاز زنجیرهٔ کلیددار تغییر کرده‌اند", r.Message);
        // the switch point can neither move nor go
        r = await Attacked(s, c => c.ExecuteAsync("update core.audit_anchors set seq = seq + 2 where kind = 'switch'"));
        Assert.Contains("امضای نقطهٔ آغاز زنجیرهٔ کلیددار معتبر نیست", r.Message);
        r = await Attacked(s, c => c.ExecuteAsync("delete from core.audit_anchors where kind = 'switch'"));
        Assert.Contains("نقطهٔ آغاز زنجیرهٔ کلیددار در پایگاه داده نیست", r.Message);
        // and a server with another master key cannot vouch for it
        var other = new AuditService(s.Db, new RavalOptions { DataDir = s.Options.DataDir, Security = { MasterKey = SecretProtector.NewKey() } });
        Assert.Contains("کلید دیگری", (await other.Verify()).Message);
    }

    [DbFact]
    public async Task ALogRewrittenToLookUnkeyedCannotStartTheKeyedChainAgain()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 4);
        await s.Sealer.SealOnce();
        var (head, _, _) = await s.Audit.WriteHead(UserContext.System(), "بانک آزمون", "test", default);
        await s.Sealer.SealOnce();

        // whoever can switch the guards off removes the switch point and the recorded heads and rewrites every event in
        // the unkeyed format, as if the log had never been keyed
        await using (var c = await s.Db.OpenAsync())
        {
            await Guards(c, false);
            await c.ExecuteAsync("delete from core.audit_anchors");
            await Rewrite(c, 1, null, AuditService.UnkeyedHashVersion);
            await Guards(c, true);
        }
        var r = await s.Audit.Verify();
        Assert.False(r.Ok);
        Assert.Contains("نقطهٔ آغاز زنجیرهٔ کلیددار در پایگاه داده نیست", r.Message);

        // a sealer starting afresh (the service restarted) does not start the keyed chain over it: the heads kept here
        // say the log was keyed; events wait unsealed, and the verification says why
        var sealer = s.SealerOf(s.Audit);
        await Payments(s.Audit, 5, 5);
        Assert.Equal(0, await sealer.SealOnce());
        Assert.Contains("audit\\heads", sealer.Blocked);
        Assert.Equal(1, await s.Db.Scalar<int>("select count(*)::int from core.audit_log where seq is null"));

        // set aside by `raval restore` the keyed chain starts again over the log as it is now (and the restore is
        // audited), and the heads set aside still show the rewrite
        var aside = await AuditService.SetHeadsAside(s.Db, s.Options.DataDir, "raval-backup-test");
        Assert.NotNull(aside);
        Assert.False(Directory.Exists(s.Audit.HeadsFolder));
        Assert.NotEmpty(Directory.GetFiles(aside, "*.json"));
        Assert.Equal(aside, await s.Db.Scalar<string>("select details->>'folder' from core.audit_log where action = 'audit.heads_set_aside' and actor_name = 'raval restore'"));
        Assert.Null(await AuditService.SetHeadsAside(s.Db, s.Options.DataDir, "raval-backup-test")); // nothing kept since
        Assert.True(await sealer.SealOnce() >= 1);
        Assert.Null(sealer.Blocked);
        r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
        r = await Check(s, (_, _) => Task.CompletedTask, [new(head, "سرآیند کنار گذاشته")]);
        Assert.False(r.Ok);
        Assert.Contains("سرآیند کنار گذاشته آغاز زنجیرهٔ کلیددار را جای دیگری دیده است", r.Message);
    }

    [DbFact]
    public async Task OnlySignedCheckpointsLetEventsGo()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 6);
        await s.Sealer.SealOnce();
        var seq = await SeqOf(s, "4");
        var hash = await s.Db.Scalar<byte[]>("select hash from core.audit_log where seq = @seq", new { seq });

        // a checkpoint the application's account inserts lets it delete the events before it, but it is not signed
        var r = await Check(s, async (c, _) =>
        {
            await c.ExecuteAsync("insert into core.audit_checkpoints (seq, hash, rows_removed) values (@seq, @hash, @seq)", new { seq, hash });
            await c.ExecuteAsync("delete from core.audit_log where seq <= @seq", new { seq });
        });
        Assert.False(r.Ok);
        Assert.Contains("امضا ندارد", r.Message);

        // retention's checkpoint is signed: the chain goes on from it
        r = await Check(s, async (c, tx) =>
        {
            await s.Audit.AddCheckpoint(c, tx, seq, hash!, seq, null, default);
            await c.ExecuteAsync("delete from core.audit_log where seq <= @seq", new { seq });
        });
        Assert.True(r.Ok, r.Message);
        Assert.Equal(seq, r.FromSeq);
        Assert.Equal(await s.Db.Scalar<long>("select count(*) from core.audit_log where seq > @seq", new { seq }), r.Checked);

        // a signed checkpoint changed afterwards no longer verifies
        r = await Check(s, async (c, tx) =>
        {
            await s.Audit.AddCheckpoint(c, tx, seq, hash!, seq, null, default);
            await c.ExecuteAsync("delete from core.audit_log where seq <= @seq", new { seq });
            await Guards(c, false);
            await c.ExecuteAsync("update core.audit_checkpoints set rows_removed = 1");
            await Guards(c, true);
        });
        Assert.Contains("امضای نقطهٔ بایگانی", r.Message);
    }

    [DbFact]
    public async Task KeptHeadsShowEventsRemovedFromTheEndOrReplaced()
    {
        await using var s = await Server.Start();
        await Payments(s.Audit, 1, 5);
        await s.Sealer.SealOnce();
        var (head, json, file) = await s.Audit.WriteHead(UserContext.System(), "بانک آزمون", "test", default);
        Assert.Equal(await s.Db.Scalar<long>("select max(seq) from core.audit_log"), head.Seq);
        Assert.True(File.Exists(file));
        var read = ChainHead.Parse(JsonNode.Parse(File.ReadAllText(file!)), out var error);
        Assert.True(read is not null, error);
        Assert.Equal((head.Seq, head.SwitchSeq, head.At, head.KeyId), (read.Seq, read.SwitchSeq, read.At, read.KeyId));
        Assert.Equal(head.Hash, read.Hash);
        Assert.Equal(head.Signature, read.Signature);
        Assert.Equal("بانک آزمون", json["organization"]!.GetValue<string>());
        await s.Sealer.SealOnce(); // the audit.head_exported event
        var r = await s.Audit.Verify();
        Assert.True(r.Ok, r.Message);
        Assert.Equal(2, r.HeadsChecked); // recorded in the database and kept as a file (the switch head is at 0)

        // the last events removed (by whoever can switch the guards off): the heads kept still reach them
        r = await Attacked(s, c => c.ExecuteAsync("delete from core.audit_log where seq > @from", new { from = head.Seq - 2 }));
        Assert.False(r.Ok);
        Assert.Equal(head.Seq - 1, r.BrokenAtSeq);
        Assert.Contains("حذف شده‌اند", r.Message);

        // the last events replaced and sealed again with the right key (an older copy restored and carried on): the
        // chain itself holds, the heads do not
        r = await Attacked(s, c => Rewrite(c, head.Seq, "{\"amount\": 1}", AuditService.KeyedHashVersion, s.Audit.Key));
        Assert.False(r.Ok);
        Assert.Contains("نمی‌خواند", r.Message);

        // a head changed (or made up) is refused for its signature; so is one from another chain
        var forged = JsonNode.Parse(json.ToJsonString())!.AsObject();
        forged["seq"] = head.Seq - 1;
        r = await Check(s, (_, _) => Task.CompletedTask, [new(ChainHead.Parse(forged, out _)!, "سرآیند دست‌کاری‌شده")]);
        Assert.Contains("امضای سرآیند دست‌کاری‌شده معتبر نیست", r.Message);
        var foreign = ChainHead.Sign(new AuditKey(RandomNumberGenerator.GetBytes(32)), head.Seq, head.Hash, head.SwitchSeq, head.At);
        r = await Check(s, (_, _) => Task.CompletedTask, [new(foreign, "سرآیند بیگانه")]);
        Assert.Contains("با کلید دیگری امضا شده است", r.Message);

        // a file in the heads folder that is not a head
        var junk = Path.Combine(s.Audit.HeadsFolder!, "head-junk.json");
        await File.WriteAllTextAsync(junk, "{}");
        Assert.Contains("head-junk.json", (await s.Audit.Verify()).Message);
        File.Delete(junk);
        Assert.True((await s.Audit.Verify()).Ok);
    }

    [DbFact]
    public async Task TheCommandLineKeepsAHeadAndChecksTheDatabaseAgainstIt()
    {
        await using var s = await Server.Start();
        RavalConfig.Save(s.Options);
        await Payments(s.Audit, 1, 3);
        await s.Sealer.SealOnce();
        var file = Path.Combine(s.Options.DataDir, "kept-head.json");
        var dir = s.Options.DataDir;
        Assert.Equal(0, await AuditCommands.Head(["--data-dir", dir, "--out", file]));
        Assert.NotNull(ChainHead.Parse(JsonNode.Parse(await File.ReadAllTextAsync(file)), out _));
        Assert.True(await s.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'audit.head_exported' and details->>'trigger' = 'cli')"));
        await s.Sealer.SealOnce();
        Assert.Equal(0, await AuditCommands.Verify(["--data-dir", dir, "--head", file]));
        Assert.Equal("cli", await s.Db.Scalar<string>("select trigger from core.audit_verifications order by id desc limit 1"));

        // the last events removed by whoever can switch the guard off: the head kept away shows it
        await using (var c = await s.Db.OpenAsync())
        {
            await Guards(c, false);
            await c.ExecuteAsync("delete from core.audit_log where seq >= (select max(seq) - 1 from core.audit_log)");
            await Guards(c, true);
        }
        Assert.Equal(1, await AuditCommands.Verify(["--data-dir", dir, "--head", file]));
        Assert.False(await s.Db.Scalar<bool>("select ok from core.audit_verifications order by id desc limit 1"));

        await File.WriteAllTextAsync(file, "{}");
        Assert.Equal(2, await AuditCommands.Verify(["--data-dir", dir, "--head", file]));
    }

    /// <summary>
    /// <c>raval audit-verify</c> checks the chain as it stood when the check began — in one snapshot, however long it takes
    /// — and records the check dated then, as the server's checks are: a change committed while it runs is not in it, and
    /// of two checks that overlap, the one begun after the change (which finds it) is the newer, whichever records last.
    /// </summary>
    [DbFact]
    public async Task TheCommandLineChecksTheChainAsItStoodWhenItBegan()
    {
        await using var s = await Server.Start();
        RavalConfig.Save(s.Options);
        await Payments(s.Audit, 1, 3);
        await s.Sealer.SealOnce();
        string[] verify = ["--data-dir", s.Options.DataDir];
        var second = await SeqOf(s, "2");

        // until the check waits for the checkpoints' table, or ends (the time limit only keeps a broken build from hanging)
        async Task WaitsForTheTable(Task<int> check, int waiting)
        {
            var n = 0;
            for (var stop = DateTime.UtcNow.AddMinutes(2); !check.IsCompleted && n < waiting && DateTime.UtcNow < stop;)
            {
                n = await s.Db.Scalar<int>("""
                    select count(*)::int from pg_locks where locktype = 'relation' and not granted
                        and database = (select oid from pg_database where datname = current_database()) and relation = 'core.audit_checkpoints'::regclass
                    """);
                if (n < waiting) await Task.Delay(20);
            }
            Assert.False(check.IsCompleted, "the check ended while the checkpoints' table was held");
            Assert.Equal(waiting, n);
        }

        // someone holds the checkpoints' table (a DBA at work): a check reads it after it has taken its snapshot and its date
        await using var holder = await s.Db.OpenAsync();
        await using var hold = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("lock table core.audit_checkpoints in access exclusive mode", transaction: hold);
        var early = Task.Run(() => AuditCommands.Verify(verify));
        await WaitsForTheTable(early, 1);
        // the second payment changes meanwhile, and another check begins after the change
        await s.Db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log disable trigger audit_log_guard"));
            await c.ExecuteAsync(tx.Cmd("update core.audit_log set details = '{\"amount\": 1}'::jsonb where seq = @second", new { second }));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log enable trigger audit_log_guard"));
        });
        var changed = await s.Db.Scalar<DateTime>("select clock_timestamp()");
        var later = Task.Run(() => AuditCommands.Verify(verify));
        await WaitsForTheTable(later, 2);
        await hold.RollbackAsync();

        // the first finds the chain as it stood when it began, the later one the change; whichever recorded last, the
        // first is dated before the change, the later one after it, and the newest check is the later one
        Assert.Equal(0, await early);
        Assert.Equal(1, await later);
        var checks = (await s.Db.Query<(DateTime At, bool Ok, long? BrokenAtSeq)>(
            "select at, ok, broken_at_seq from core.audit_verifications where trigger = 'cli' order by at desc, id desc")).ToList();
        Assert.Equal(2, checks.Count);
        Assert.False(checks[0].Ok);
        Assert.Equal(second, checks[0].BrokenAtSeq);
        Assert.True(changed < checks[0].At, $"{changed:O} < {checks[0].At:O}");
        Assert.True(checks[1].Ok);
        Assert.True(checks[1].At < changed, $"{checks[1].At:O} < {changed:O}");
    }
}
