using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Core.Audit;

/// <summary>
/// The audit chain from the command line, on the server with its raval.json (the chain key comes from its master key):
/// <c>raval audit-head</c> signs the chain head into a file to keep away from the server, <c>raval audit-verify</c>
/// checks the database against the chain, its signed checkpoints and the heads kept (exit code 0 intact, 1 broken).
/// </summary>
public static class AuditCommands
{
    public const string Usage = """
        raval audit-head [--out FILE] [--data-dir DIR]
          Signs the head of the audit chain (its last sealed event) with the server's key, records it and writes it to
          <data>\audit\heads and to FILE. Keep the file away from the server (another machine, a printout).
        raval audit-verify [--head FILE]... [--data-dir DIR]
          Recomputes the audit chain with the server's key from the latest retention checkpoint and checks the signed
          checkpoints, the heads kept in <data>\audit\heads and every FILE given against the database.
          Exit code 0: intact; 1: broken (the reason is printed); 2: a FILE is not a chain head.
        """;

    private static (RavalOptions Options, Db Db) Open(string[] args)
    {
        var options = RavalConfig.Load(Raval.App.Cli.Option(args, "--data-dir"));
        return (options, new Db(options, HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options)));
    }

    /// <summary>The messages are Persian: UTF-8 where the console allows it.</summary>
    private static void Utf8Console()
    {
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException) { }
    }

    /// <summary>Every value of an option given more than once (--head a.json --head b.json).</summary>
    private static List<string> Values(string[] args, string name)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) list.Add(args[++i]);
            else if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) list.Add(args[i][(name.Length + 1)..]);
        }
        return list;
    }

    public static async Task<int> Head(string[] args)
    {
        if (Raval.App.Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        Utf8Console();
        var (options, db) = Open(args);
        await using var _ = db;
        var audit = new AuditService(db, options);
        if (audit.Key is null) { Console.Error.WriteLine("error: raval.json has no security.masterKey, so the audit chain has no key"); return 1; }
        var settings = new SettingsService(db, new ServiceCollection().BuildServiceProvider());
        var (head, json, kept) = await audit.WriteHead(UserContext.System(), (await settings.Get<GeneralSettings>()).OrgName, "cli", default);
        var text = json.ToJsonString(AuditService.HeadJson);
        if (Raval.App.Cli.Option(args, "--out") is { } file)
        {
            await File.WriteAllTextAsync(file, text, new UTF8Encoding(false));
            Console.WriteLine($"written {Path.GetFullPath(file)}");
        }
        else Console.WriteLine(text);
        Console.WriteLine($"audit chain head: event {head.Seq}, key {head.KeyId}{(kept is null ? "" : $", kept in {kept}")}");
        return 0;
    }

    public static async Task<int> Verify(string[] args)
    {
        if (Raval.App.Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        Utf8Console();
        var heads = new List<AuditService.KeptHead>();
        foreach (var file in Values(args, "--head"))
        {
            JsonNode? json = null;
            try { json = JsonNode.Parse(await File.ReadAllTextAsync(file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            var head = ChainHead.Parse(json, out var error);
            if (head is null) { Console.Error.WriteLine($"error: {file} is not an audit chain head ({error})"); return 2; }
            heads.Add(new(head, $"سرآیند «{Path.GetFileName(file)}»"));
        }
        var (options, db) = Open(args);
        await using var _ = db;
        var audit = new AuditService(db, options);
        var watch = Stopwatch.StartNew();
        AuditService.VerifyResult r;
        DateTime at;
        await using (var c = await db.OpenAsync())
        {
            // dated when it began, as the service dates its checks (AuditChainService.Record)
            at = await c.ExecuteScalarAsync<DateTime>("select clock_timestamp()");
            r = await audit.Verify(c, heads, default);
        }
        await db.Exec("""
            insert into core.audit_verifications (at, ok, checked, from_seq, broken_at_seq, message, trigger, duration_ms)
            values (@at, @Ok, @Checked, @FromSeq, @BrokenAtSeq, @Message, 'cli', @ms)
            """, new { at, r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, ms = (int)watch.ElapsedMilliseconds });
        await audit.Write(UserContext.System(), "audit.verified", null, null,
            new { r.Ok, r.Checked, r.FromSeq, r.BrokenAtSeq, r.Message, trigger = "cli", r.Keyed, r.HeadsChecked, heads = heads.Select(h => h.Head.Seq) });
        if (r.Ok)
            Console.WriteLine($"audit chain intact: {r.Checked} events checked from sequence {r.FromSeq}, {r.HeadsChecked} kept head(s) matched"
                + (r.Keyed ? "" : " (not keyed: no master key, or the server has not started since the upgrade)"));
        else
            Console.WriteLine($"audit chain BROKEN{(r.BrokenAtSeq is { } s ? $" at event {s}" : "")}: {r.Message}");
        return r.Ok ? 0 : 1;
    }
}
