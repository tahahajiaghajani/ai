using Dapper;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Modules.Admin;
using Raval.Modules.Demo;

namespace Raval.App.Install;

/// <summary>
/// `raval demo-package` (docs/spec/DEMO.md §6): the demo <see cref="DemoSeeder"/> builds, in one package
/// (<see cref="BackupPackage"/>, kind <c>demo</c>). It is made on a server of its own that lives for the run: a database
/// <c>raval_demo_&lt;time&gt;</c> the superuser of raval.json creates and a data folder under &lt;data&gt;\tmp; the server
/// is built against them (<see cref="ServerHost.Build"/>) with the AI off and no listener, migrates and seeds them, and
/// its job workers run until the work the seeding queued is done (the documents' ingestion, the notifications). It is
/// then stopped, its audit history and the traces of its own housekeeping are emptied (a demo needs neither), the package
/// is written, and the database and the folder are dropped. The live database is never opened; the master key is the
/// installation's, so <c>raval restore</c> of the package on this server keeps it.
/// </summary>
internal static class DemoPackageCommand
{
    public const string Usage = """
        raval demo-package [--out FILE] [--data-dir DIR] [--pg-bin DIR]
          Builds the demo — the organisation «بانک نمونه», its people, roles and groups, and the workspaces «منابع انسانی»,
          «مدیریت پروژه» and «مدیریت اسناد و مکاتبات» with their forms, libraries, processes and sample cases — on a
          temporary database and data folder, and writes it as one package (default <data>\demo\Raval-Demo-<version>.ravbak,
          which the home page's «شروع سریع» offers). Restore it with «بازگردانی از فایل» on the Operations page or
          `raval restore FILE`. Needs the PostgreSQL superuser of raval.json (or an account that may create databases);
          the live database is never opened. Every demo account's password is Raval-Demo-1405; demo mode is on.
        """;

    /// <summary>The package's file name for this version (as the release attaches it).</summary>
    public static string FileName => $"Raval-Demo-{AppInfo.Version}{BackupPackage.Extension}";

    /// <summary>How long the background work the seeding queued may take before the run gives up.</summary>
    internal static TimeSpan DrainLimit = TimeSpan.FromMinutes(15);

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        if (Cli.Option(args, "--pg-bin") is { Length: > 0 } bin) o.Db.PgBinDir = InstallPaths.Normalize(bin);
        var outFile = Cli.Option(args, "--out") is { Length: > 0 } f ? InstallPaths.Normalize(f) : Path.Combine(o.DataDir, "demo", FileName);
        if (!outFile.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase)) outFile += BackupPackage.Extension;
        if (File.Exists(outFile)) { Console.Error.WriteLine($"error: {outFile} exists"); return 2; }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += stop;
        using var log = Backups.OpenLog(dataDir, "demo-package", $"raval demo-package {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        try
        {
            var m = await Write(o, outFile, log, cts.Token);
            log.Step($"demo package written: {outFile} ({ModelFiles.FormatSize(new FileInfo(outFile).Length)})");
            log.Info($"{m.Counts.Users} people, {m.Counts.Workspaces} workspaces, {m.Counts.Forms} forms, {m.Counts.Processes} processes, " +
                     $"{m.Counts.Cases} cases, {m.Counts.Records} records, {m.Counts.Documents} documents; {m.Blobs.Count} attachment files");
            log.Info($"every demo account signs in with the password {DemoSeeder.DefaultPassword} (the administrator: «{DemoSeeder.AdminUsername}»)");
            Console.WriteLine(outFile);
            return 0;
        }
        catch (Exception e)
        {
            log.Error("DEMO PACKAGE FAILED: " + (e is OperationCanceledException ? "cancelled" : e is SetupException or InvalidOperationException ? e.Message : e.ToString()));
            BackupPackage.TryDelete(outFile);
            return 1;
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    /// <summary>
    /// Builds the demo on a temporary database and folder of <paramref name="live"/>'s PostgreSQL server and writes its
    /// package to <paramref name="outFile"/>; the database and the folder are dropped whatever happens.
    /// </summary>
    public static async Task<PackageManifest> Write(RavalOptions live, string outFile, InstallLog log, CancellationToken ct)
    {
        var stamp = TehranClock.Format(DateTime.UtcNow, "yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6];
        var database = "raval_demo_" + stamp;
        var work = Path.Combine(live.TempDir, "demo-package-" + stamp);
        var (user, password, _) = Backups.Credentials(live);
        log.Secret(password);
        log.Secret(live.Db.Password);
        // the superuser (the account that creates databases) searches pg_catalog alone, the application's account as it runs
        string AdminCs(string db) => PgServer.AdminConnectionString(live.Db.Host, live.Db.Port, db, user, password, 15);
        string AppCs(string db) => PgServer.ConnectionString(live.Db.Host, live.Db.Port, db, live.Db.Username, live.Db.Password ?? "", 15);
        var created = false;
        try
        {
            log.Step($"temporary database {database}");
            await using (var c = new NpgsqlConnection(AdminCs("postgres")))
            {
                await c.OpenAsync(ct);
                var (super, createdb) = await c.QuerySingleAsync<(bool, bool)>("select rolsuper, rolcreatedb from pg_catalog.pg_roles where rolname = current_user");
                if (!super && !createdb)
                    throw new SetupException($"the account {user} may not create databases: give the PostgreSQL superuser in raval.json (db.adminUsername)");
                var leftovers = (await c.QueryAsync<string>("select datname::text from pg_catalog.pg_database where datname::text like 'raval\\_demo\\_%' order by 1")).ToList();
                if (leftovers.Count > 0) log.Warn($"temporary databases of earlier runs are still there: {string.Join(", ", leftovers)} (drop them when no run uses them)");
                await c.ExecuteAsync($"create database {Ident(database)} owner {Ident(live.Db.Username)} encoding 'UTF8' template template0");
                created = true;
            }
            await using (var c = new NpgsqlConnection(AdminCs(database)))
            {
                await c.OpenAsync(ct);
                foreach (var ext in InstallNames.Current.Extensions)
                {
                    try { await c.ExecuteAsync($"create extension if not exists {Ident(ext)} schema public"); }
                    catch (PostgresException e) { log.Warn($"extension {ext}: {e.MessageText}"); }
                }
            }

            var o = TemporaryServer(live, database, work);
            log.Step("the demo on a temporary server (no listener, AI off)");
            var app = ServerHost.Build([], o, s =>
            {
                // the system lane's own housekeeping (backups, retention, the audit chain's checks and kept heads, the
                // directory's sync, expiry notices) has nothing to do on a server that lives for one run; the other lanes'
                // recurring work (automation, watches, ingestion sweeps) finishes what the seeding started
                foreach (var d in s.Where(d => d.ServiceType == typeof(RecurringJob) && d.ImplementationInstance is RecurringJob { Lane: Lanes.System }).ToList())
                    s.Remove(d);
            }, b => b.Services.AddSingleton<IServer, NoListener>());
            try
            {
                await app.StartAsync(ct); // migrations and the seed first (StartupTasks)
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var seeded = await DemoSeeder.Run(app.Services, new DemoSeedOptions(), ct);
                log.Info($"seeded in {watch.Elapsed.TotalSeconds:0} s: {seeded.Users} people, {seeded.Workspaces} workspaces, {seeded.Forms} forms, " +
                         $"{seeded.Processes} processes, {seeded.Cases} cases, {seeded.Records} records, {seeded.Documents} documents");
                foreach (var note in seeded.Notes) log.Detail(note);
                log.Step("waiting for the background work the seeding queued");
                await Drain(app.Services, log, ct);
            }
            finally
            {
                await app.StopAsync(CancellationToken.None);
                await app.DisposeAsync();
                NpgsqlConnection.ClearAllPools();
            }

            log.Step("emptying the audit history and the temporary server's own traces");
            await using (var c = new NpgsqlConnection(AppCs(database)))
            {
                await c.OpenAsync(ct);
                await Clean(c, ct);
            }
            NpgsqlConnection.ClearAllPools();

            log.Step("writing the package");
            return await BackupPackage.Write(o, database, o.BlobsDir, outFile, "demo", ct);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            if (created)
            {
                try
                {
                    await using var c = new NpgsqlConnection(AdminCs("postgres"));
                    await c.OpenAsync(CancellationToken.None);
                    await c.ExecuteAsync($"drop database if exists {Ident(database)} with (force)");
                    log.Info($"temporary database {database} dropped");
                }
                catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { log.Warn($"temporary database {database} not dropped: {e.Message}"); }
            }
            try { if (Directory.Exists(work)) Directory.Delete(work, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warn($"temporary folder {work} not removed: {e.Message}"); }
        }
    }

    /// <summary>The temporary server's configuration: the installation's PostgreSQL server, accounts, master key and
    /// profile; its own database and data folder (the attachment store, keys and temporary files in it); its log beside
    /// the installation's (<c>logs\demo-package-server</c>, kept for a failed run); no HTTP or HTTPS port (and no
    /// listener at all: <see cref="NoListener"/>), no Windows sign-in, no local models.</summary>
    internal static RavalOptions TemporaryServer(RavalOptions live, string database, string work) => new()
    {
        DataDir = work,
        ConfigFile = Path.Combine(work, "raval.json"),
        Server = { HttpPort = 0, HttpsPort = 0, MaxUploadBytes = live.Server.MaxUploadBytes },
        Db =
        {
            Host = live.Db.Host, Port = live.Db.Port, Database = database, Username = live.Db.Username, Password = live.Db.Password,
            MaxPoolSize = live.Db.MaxPoolSize, PgBinDir = live.Db.PgBinDir,
        },
        Security = { MasterKey = live.Security.MasterKey, WindowsAuth = false },
        Ai = { Runtime = "off" },
        Paths = { Logs = Path.Combine(live.LogsDir, "demo-package-server") },
        Resources = { Profile = live.Resources.Profile, MemoryHighPercent = live.Resources.MemoryHighPercent, MemoryCriticalPercent = live.Resources.MemoryCriticalPercent },
    };

    /// <summary>
    /// Waits until the job workers have done what the seeding queued. Work is pending while a job runs, is due within a
    /// minute or waits for the retry of a failed attempt (timers of the waiting cases are due days later and stay queued,
    /// and so does bulk work of negative priority, which runs off-peak). The recurring pumps that keep themselves alive
    /// (the automation outbox, the watch digests) never go quiet: once nothing else is pending, each must have made a
    /// pass that started after that moment — what it found then is queued work again, and the wait goes on. A job that
    /// failed fails the run: a demo whose documents were not indexed, or whose notices were not made, is not one to hand
    /// out.
    /// </summary>
    internal static async Task Drain(IServiceProvider services, InstallLog log, CancellationToken ct)
    {
        var db = services.GetRequiredService<Db>();
        var worker = services.GetRequiredService<JobWorker>();
        var until = DateTime.UtcNow + DrainLimit;
        DateTime? quietSince = null;
        var reported = "";
        while (true)
        {
            var failed = (await db.Query<(string Kind, string Error)>("""
                select kind, coalesce(last_error, status) from core.jobs where status in ('failed', 'dead') order by finished_at, id limit 5
                """, ct: ct)).ToList();
            if (failed.Count > 0)
                throw new SetupException("background work of the demo failed: " + string.Join("; ", failed.Select(f => $"{f.Kind}: {f.Error}")));
            var busy = (await db.Query<(string Kind, long Count)>("""
                select kind, count(*) from core.jobs
                where priority >= 0 and (dedupe_key is null or dedupe_key not like 'recurring:%')
                  and (status = 'running'
                       or (status = 'queued' and (run_at <= now() + interval '1 minute' or (attempts > 0 and last_error is not null))))
                group by kind order by kind
                """, ct: ct)).ToList();
            if (busy.Count > 0) quietSince = null;
            else if (quietSince is null) quietSince = await db.Scalar<DateTime>("select now()", ct: ct);
            else
            {
                busy = (await db.Query<(string Kind, long Count)>("""
                    select kind, count(*) from core.jobs
                    where priority >= 0 and dedupe_key like 'recurring:%'
                      and (status = 'running'
                           or (status = 'queued' and run_at <= now() + interval '1 minute' and (run_started_at is null or run_started_at <= @since)))
                    group by kind order by kind
                    """, new { since = quietSince }, ct)).ToList();
                if (busy.Count == 0) break;
            }
            var now = string.Join(", ", busy.Select(b => $"{b.Kind} ×{b.Count}"));
            if (now.Length > 0 && now != reported) { log.Detail(now); reported = now; }
            if (DateTime.UtcNow > until)
                throw new SetupException($"the demo's background work did not finish in {DrainLimit.TotalMinutes:0} minutes: {reported}");
            foreach (var lane in Lanes.All) worker.Wake(lane);
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
        var left = (await db.Query<(string Kind, long Count)>(
            "select kind, count(*) from core.jobs where status = 'queued' and (dedupe_key is null or dedupe_key not like 'recurring:%') group by kind order by kind", ct: ct)).ToList();
        if (left.Count > 0) log.Info("queued for later (kept in the package): " + string.Join(", ", left.Select(l => $"{l.Kind} ×{l.Count}")));
    }

    /// <summary>
    /// The temporary server's history, which the demo does not need: the audit tables (append-only for the application:
    /// their guards are disabled around the deletion, as a migration that rewrites audit rows does), finished and
    /// recurring jobs, sessions, the health alerts it raised for itself and their notices, and backups (none run) — and the
    /// changes still waiting for their watchers' digest: they happened days before the build, and a digest sent at the
    /// package's first start would read in the bell as news of that moment.
    /// What the people did — cases, records, comments, notifications — stays.
    /// </summary>
    internal static async Task Clean(NpgsqlConnection c, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            alter table core.audit_log disable trigger audit_log_guard;
            alter table core.audit_log disable trigger audit_log_no_truncate;
            alter table core.audit_anchors disable trigger audit_anchors_append_only;
            alter table core.audit_checkpoints disable trigger audit_checkpoints_append_only;
            delete from core.audit_log;
            delete from core.audit_checkpoints;
            delete from core.audit_anchors;
            delete from core.audit_verifications;
            alter table core.audit_checkpoints enable trigger audit_checkpoints_append_only;
            alter table core.audit_anchors enable trigger audit_anchors_append_only;
            alter table core.audit_log enable trigger audit_log_no_truncate;
            alter table core.audit_log enable trigger audit_log_guard;
            delete from core.jobs where status in ('done', 'cancelled') or dedupe_key like 'recurring:%';
            delete from iam.sessions;
            delete from core.notifications where kind = 'system.alert';
            delete from core.health_alerts;
            delete from core.backups;
            delete from forms.watch_events;
            """, transaction: tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    private static string Ident(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    /// <summary>The server of a host that takes no requests: the temporary server works through its services only.</summary>
    private sealed class NoListener : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken ct) where TContext : notnull => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public void Dispose() { }
    }
}
