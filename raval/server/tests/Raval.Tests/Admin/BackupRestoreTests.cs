using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// `raval restore` of a backup (the folder of `raval backup`) takes the path of a package (<see cref="StagedRestore"/>): into
/// &lt;db&gt;__restore as the application's account, public the superuser's, the catalog checked before and after this
/// version's migrations, then swapped with the database in use (kept beside it). The superuser of raval.json never runs
/// what the backup holds: a backup that plants code where a superuser's session looks is refused, and one whose code waits
/// in an index or a trigger of Raval's schemas is restored as the application's own.
/// </summary>
public class BackupRestoreTests
{
    private static string Temp(string name) => Path.Combine(Path.GetTempPath(), $"raval-bk-{Guid.NewGuid():N}-{name}");
    private static string[] PgBin => TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];

    /// <summary>`raval backup` of the server into a folder of its own; returns the backup's folder.</summary>
    private static async Task<string> Backup(PackageServer s, string outDir)
    {
        RavalConfig.Save(s.Options);
        Assert.Equal(0, await Cli.Run("backup", ["--data-dir", s.Options.DataDir, "--out", outDir, .. PgBin]));
        return Directory.GetDirectories(outDir).OrderBy(d => d, StringComparer.Ordinal).Last();
    }

    /// <summary>`raval restore` with the server stopped, as the command is run; its exit code.</summary>
    private static async Task<int> Restore(PackageServer s, string folder)
    {
        RavalConfig.Save(s.Options);
        var code = -1;
        await s.WhileStopped(async () => code = await Cli.Run("restore", [folder, "--yes", "--data-dir", s.Options.DataDir, .. PgBin]));
        return code;
    }

    /// <summary>
    /// `raval restore` says what a restore hands over before anything is replaced, in Persian (and in English, for a console
    /// that shows no Persian): the file's accounts and passwords replace the server's, whoever made the file signs in with
    /// them, and only a file from a trusted source may be restored — with --yes too. Only YES typed at a console confirms.
    /// </summary>
    [Fact]
    public void The_restore_prompt_says_that_the_files_accounts_replace_the_servers()
    {
        foreach (var (args, typed, redirected, confirms) in new (string[], string, bool, bool)[]
                 {
                     ([], "YES\n", false, true), ([], "yes please\n", false, false), (["--yes"], "", true, true), ([], "YES\n", true, false),
                 })
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(confirms, Raval.App.Install.RestoreCommand.Confirmed(args, "This replaces the database 'raval'.", new StringReader(typed), output, error, redirected));
            var said = output.ToString();
            Assert.Contains("حساب‌ها و گذرواژه‌های این فایل جای حساب‌ها و گذرواژه‌های این سرور را می‌گیرد", said);
            Assert.Contains("هر کس این فایل را ساخته، با آن‌ها وارد این سرور می‌شود", said);
            Assert.Contains("فقط فایلی را بازگردانید که از منبعی مطمئن رسیده است.", said);
            Assert.Contains("Restore only a file from a trusted source.", said);
            if (args.Length == 0 && !redirected)
                Assert.True(said.IndexOf("فقط فایلی", StringComparison.Ordinal) < said.IndexOf("Type YES", StringComparison.Ordinal), "the warning comes before the question");
        }
    }

    /// <summary>
    /// The attachment files a restore takes from a backup's folder (read where it lies) are only the store's own: a file at a
    /// store path whose content is its name (SHA-256). A link — the file, one of its folders, the folder of attachments itself —
    /// is left out before it is opened (followed, it would have the server read a file elsewhere, or reach a share with its
    /// Windows credentials, and keep it as an attachment a row of the restored database serves), and so is a file of another
    /// name or whose content is not its name; nothing half-copied is left behind, and a second run copies nothing again.
    /// </summary>
    [Fact]
    public void Only_files_named_by_their_content_are_taken_from_a_backup_and_never_through_a_link()
    {
        var root = Temp("blob-copy");
        var from = Path.Combine(root, "backup", "blobs");
        var to = Path.Combine(root, "store");
        var outside = Path.Combine(root, "outside");
        static string Sha(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        static string At(string sha) => Path.Combine(sha[..2], sha[2..4], sha);
        static string Put(string dir, string rel, string text)
        {
            var p = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
            return p;
        }
        try
        {
            var good = Sha("an attachment");
            Put(from, At(good), "an attachment");
            // named by another content, and a name no store path has
            Put(from, At(Sha("what the name says")), "something else");
            Put(from, Path.Combine("aa", "bb", "notes.txt"), "not an attachment");
            Put(from, "raval.json", "{}");
            // a link to a file elsewhere, named by that file's own content
            var secret = Put(outside, "secret.txt", "TOP-SECRET");
            var secretSha = Sha("TOP-SECRET");
            Directory.CreateDirectory(Path.Combine(from, secretSha[..2], secretSha[2..4]));
            Links.ToFile(Path.Combine(from, At(secretSha)), secret);
            // links to folders elsewhere holding files named by their content: in place of a store path's second folder and
            // of its first
            var second = Sha("elsewhere, second folder");
            Put(outside, Path.Combine("d2", second), "elsewhere, second folder");
            Directory.CreateDirectory(Path.Combine(from, second[..2]));
            Links.ToFolder(Path.Combine(from, second[..2], second[2..4]), Path.Combine(outside, "d2"));
            var first = Sha("elsewhere, first folder");
            Put(outside, Path.Combine("d1", first[2..4], first), "elsewhere, first folder");
            Links.ToFolder(Path.Combine(from, first[..2]), Path.Combine(outside, "d1"));

            Assert.Equal((1, (long)"an attachment".Length, 5), StagedRestore.CopyBlobs(from, to, CancellationToken.None));
            var copied = Directory.GetFiles(to, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(to, f)).ToList();
            Assert.Equal([At(good)], copied);
            Assert.Equal("an attachment", File.ReadAllText(Path.Combine(to, At(good))));
            Assert.Equal("TOP-SECRET", File.ReadAllText(secret));
            Assert.Equal((0, 0L, 5), StagedRestore.CopyBlobs(from, to, CancellationToken.None));

            // a folder of attachments that is a link is not read at all
            var linked = Path.Combine(root, "linked-blobs");
            Links.ToFolder(linked, from);
            var elsewhere = Path.Combine(root, "store-2");
            Assert.Equal((0, 0L, 1), StagedRestore.CopyBlobs(linked, elsewhere, CancellationToken.None));
            Assert.False(Directory.Exists(elsewhere));
            Directory.Delete(linked);
        }
        finally
        {
            // a recursive delete removes the links, never what they point to
            try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { }
        }
    }

    [DbFact]
    public async Task A_backup_of_a_seeded_server_is_restored_as_the_application_account_and_works()
    {
        await using var s = await PackageServer.Start();
        var superuser = s.Options.Db.AdminUsername!;
        await s.User("bk_admin", admin: true);
        var admin = await s.Login("bk_admin");
        var ws = await FormsKit.Workspace(admin, "bk_ws");
        var form = await FormsKit.Form(admin, ws, "bk_list", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],
             "settings":{"numbering":{"prefix":"BK-","digits":4},"titleTemplate":"{{customer}}"}}
            """);
        var record = (await FormsKit.Create(admin, form, new { customer = "مشتری پیش از پشتیبان" }))["id"]!.GetValue<string>();
        await FormsKit.Upload(admin, "note.txt", "پیوست پشتیبان"u8.ToArray(), "text/plain");
        var blobs = Directory.GetFiles(s.Options.BlobsDir, "*", SearchOption.AllDirectories);
        Assert.NotEmpty(blobs);
        // a backup of a version one migration behind this one: the restore brings it to this version
        var last = Migrator.Embedded().MaxBy(m => m.Name, StringComparer.Ordinal)!;
        await using (var c = await s.Open()) await c.ExecuteAsync("delete from core.migrations where name = @Name", last);
        var outDir = Temp("out");
        try
        {
            var folder = await Backup(s, outDir);
            await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.migrations (name, checksum) values (@Name, @Checksum)", last);

            // what is written after the backup, and the attachment files lost since
            await s.User("bk_later");
            var later = (await FormsKit.Create(admin, form, new { customer = "مشتری پس از پشتیبان" }))["id"]!.GetValue<string>();
            foreach (var f in blobs) File.Delete(f);

            Assert.Equal(0, await Restore(s, folder));

            var outcome = StagedRestore.Last(s.Options)!;
            Assert.True(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
            Assert.Equal("backup", outcome.Str("source"));
            Assert.Equal("same", outcome.Str("keyPlan"));
            Assert.Equal(Path.GetFileName(folder), outcome.Str("fileName"));
            // the schema of this version, written by the application's account; public the superuser's
            Assert.Equal(Migrator.Embedded().Count, await s.Scalar<long>("select count(*) from core.migrations"));
            Assert.Equal(0, await s.Scalar<long>("""
                select count(*) from pg_tables
                where schemaname in ('core', 'iam', 'forms', 'bpm', 'docs', 'ai', 'rpt', 'auto') and tableowner <> @role
                """, new { role = s.Role }));
            Assert.Equal(superuser, await s.Scalar<string>("select pg_get_userbyid(nspowner) from pg_namespace where nspname = 'public'"));
            Assert.False(await s.Scalar<bool>("select has_schema_privilege(@role, 'public', 'CREATE')", new { role = s.Role }));
            Assert.Equal(s.Role, await s.Scalar<string>("select pg_get_userbyid(datdba) from pg_database where datname = current_database()"));
            // the database before kept beside it, the restore audited as the command's
            Assert.Equal(1, await s.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = s.Name + "__before_restore_" }));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.audit_log where action = 'system.restored' and actor_name = 'raval restore' and details->>'source' = 'backup'"));
            // what was written since is gone, the attachment files are back
            Assert.Equal(0, await s.Scalar<long>("select count(*) from iam.users where username = 'bk_later'"));
            Assert.All(blobs, f => Assert.True(File.Exists(f), f));

            // people sign in and read what the backup holds
            var again = await s.Login("bk_admin");
            var read = await again.GetJson($"/api/forms/{form}/records/{record}");
            Assert.Equal("مشتری پیش از پشتیبان", read["record"]!["data"]!["customer"]!.GetValue<string>());
            Assert.Equal(404, (int)(await again.GetAsync($"/api/forms/{form}/records/{later}")).StatusCode);

            var log = File.ReadAllText(outcome.Str("log"));
            foreach (var line in new[]
                     {
                         "pg_restore as the application's account", "schema public is the superuser's", "1 migration(s) applied",
                         "checking the catalog after the migrations", "the database before the restore is kept as", "restore finished",
                     })
                Assert.Contains(line, log);
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch (DirectoryNotFoundException) { }
        }
    }

    [DbFact]
    public async Task A_request_for_a_backup_found_at_a_start_is_given_up()
    {
        await using var s = await PackageServer.Start();
        var outDir = Temp("out");
        try
        {
            var folder = await Backup(s, outDir);
            await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
            // a backup is read where it lies: only `raval restore` asks for one (and applies it at once), never the next start
            var dump = Path.Combine(folder, Backups.DumpFile);
            var keyId = MasterKeyEscrow.KeyIdOf(s.Options.Security.MasterKey);
            StagedRestore.Request(s.Options, new RestoreRequest(Guid.NewGuid(), dump, Path.GetFileName(folder), await BackupPackage.Sha256(dump, CancellationToken.None),
                DateTime.UtcNow, RestorePerson.CommandLine, "same", keyId, keyId, "the same key", Source: "backup", Blobs: Path.Combine(folder, "blobs")));
            await s.Restart();

            var outcome = StagedRestore.Last(s.Options)!;
            Assert.False(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
            Assert.Contains("raval restore", outcome.Str("error"));
            Assert.False(StagedRestore.HasPending(s.Options));
            Assert.Equal(1, await s.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
            Assert.Equal(0, await s.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = s.Name + "__" }));
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch (DirectoryNotFoundException) { }
        }
    }

    [DbFact]
    public async Task A_backup_whose_code_waits_for_the_superuser_runs_nothing_as_it()
    {
        var marker = Temp("su-ran.txt");
        var outDir = Temp("out");
        var backups = new List<(string Folder, string? Refused)>();
        // the backup's code: a program of the server's machine, run when a superuser calls it — but not while it is made
        // (a setting of the session that makes it)
        string Body(string then) => $$"""
            if pg_catalog.current_setting('raval.t_quiet', true) is distinct from 'on'
               and (select rolsuper from pg_catalog.pg_roles where rolname = current_user) then
              execute pg_catalog.format('copy (select 1 where false) to program %L', 'echo {{then}} > "{{marker}}"');
            end if;
            """;
        // backups of the server itself, restored into it as `raval restore` restores a backup of the installation
        await using var s = await PackageServer.Start();
        await s.User("bk_person");
        async Task Backup(string code, string teardown, string? refused)
        {
            await using (var c = await s.Open()) await c.ExecuteAsync("set raval.t_quiet = 'on';\n" + code);
            var into = Path.Combine(outDir, backups.Count.ToString());
            backups.Add((await BackupRestoreTests.Backup(s, into), refused));
            await using (var c = await s.Open()) await c.ExecuteAsync(teardown);
        }
        try
        {
            // in public, made by the application's account (the database's owner may create there unless setup closed it):
            // a function a superuser's session takes for pg_catalog's jsonb_path_query(jsonb, jsonpath) when it passes a
            // literal, as the check of the stored secrets does — refused before anything of the backup runs
            await Backup($$"""
                insert into core.settings (key, value) values ('t_probe', '{"a": "v1:x"}');
                set role "{{s.Role}}";
                create function public.jsonb_path_query(jsonb, text) returns setof jsonb language plpgsql as $f$
                begin
                  {{Body("public function ran as superuser")}}
                  return query select * from pg_catalog.jsonb_path_query($1, $2::pg_catalog.jsonpath);
                end $f$;
                reset role;
                """, "drop function public.jsonb_path_query(jsonb, text); delete from core.settings where key = 't_probe';", "در شِمای public");
            // made by the superuser in Raval's schemas: a table whose index calls a function (an index is built as its
            // table's owner), and a trigger on the sessions people's sign-ins write whose function runs as its owner
            // (security definer)
            await Backup($$"""
                create function core.t_side() returns integer language plpgsql as $f$
                begin
                  {{Body("index ran as superuser")}}
                  return 1;
                end $f$;
                create function core.t_idx(text) returns text language plpgsql immutable as $f$
                begin
                  perform core.t_side();
                  return $1;
                end $f$;
                create table core.t_rows (v text);
                insert into core.t_rows values ('a');
                create index t_rows_idx on core.t_rows (core.t_idx(v));
                create function core.t_after() returns trigger language plpgsql security definer as $f$
                begin
                  {{Body("trigger ran as superuser")}}
                  return null;
                end $f$;
                create trigger t_after after insert on iam.sessions for each row execute function core.t_after();
                """, """
                drop trigger t_after on iam.sessions; drop function core.t_after();
                drop table core.t_rows; drop function core.t_idx(text); drop function core.t_side();
                """, null);

            await using (var c = await s.Open()) await c.ExecuteAsync("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
            foreach (var (folder, refused) in backups)
            {
                var code = await Restore(s, folder);
                var outcome = StagedRestore.Last(s.Options);
                Assert.False(File.Exists(marker),
                    $"the backup's code ran a program of the server's machine as the superuser ({(File.Exists(marker) ? File.ReadAllText(marker).Trim() : "")}); outcome: {outcome?.ToJsonString()}");
                Assert.NotNull(outcome);
                Assert.False(StagedRestore.HasPending(s.Options));
                if (refused is not null)
                {
                    Assert.Equal(1, code);
                    Assert.False(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
                    Assert.Contains(refused, outcome.Str("error"));
                    Assert.Contains("چیزی جایگزین نشد", outcome.Str("error"));
                    Assert.Equal(1, await s.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
                    Assert.Equal(0, await s.Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = s.Name + "__" }));
                    Assert.Equal(0, await s.Scalar<long>("select count(*) from pg_proc where proname = 'jsonb_path_query' and pronamespace = 'public'::regnamespace"));
                    continue;
                }
                Assert.Equal(0, code);
                Assert.True(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
                // restored as the application's own: the index was built as it, and what calls the code later (a sign-in, a
                // write of the table) runs as it
                Assert.Equal(0, await s.Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
                Assert.Equal(s.Role, await s.Scalar<string>("select tableowner from pg_tables where schemaname = 'core' and tablename = 't_rows'"));
                Assert.Equal(s.Role, await s.Scalar<string>("select pg_get_userbyid(proowner) from pg_proc where proname = 't_after'"));
                Assert.Equal(1, await s.Scalar<long>("select count(*) from pg_indexes where schemaname = 'core' and indexname = 't_rows_idx'"));
                await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(TestDb.ServerConnection)
                             {
                                 Database = s.Name, Username = s.Role, Password = s.Options.Db.Password, Pooling = false,
                             }.ConnectionString))
                {
                    await c.OpenAsync();
                    await c.ExecuteAsync("insert into core.t_rows values ('b'); reindex index core.t_rows_idx");
                }
                await s.Login("bk_person");
                Assert.Equal(1, await s.Scalar<long>("select count(*) from iam.sessions"));
                Assert.False(File.Exists(marker), $"the backup's code ran as the superuser once restored ({(File.Exists(marker) ? File.ReadAllText(marker).Trim() : "")})");
            }
        }
        finally
        {
            try { Directory.Delete(outDir, true); } catch (DirectoryNotFoundException) { }
            File.Delete(marker);
        }
    }
}
