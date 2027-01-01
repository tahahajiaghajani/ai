using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.WebHosting;

/// <summary>
/// The web edition on a fresh database, as its host runs it: two containers (<see cref="One"/>, <see cref="Two"/>), each a
/// process of its own with its own disk, made from the environment variables of the project. Both addresses are the test
/// server's own (what a transaction pooler itself refuses is looked for with one: <see cref="TestDb.ThroughPooler"/>);
/// everything the server does for one is done here.
/// </summary>
public sealed class WebApp : IAsyncLifetime
{
    public const string CronSecret = "cron-secret-of-the-tests", SetupToken = "setup-token-of-the-tests", Password = "Test-Pass-12345";

    public TestDb Database { get; } = new();
    public Db Db => Database.Db;
    public Container One { get; private set; } = null!;
    public Container Two { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        One = await Container.Start(Variables(Database.ConnectionString));
        Two = await Container.Start(Variables(Database.ConnectionString));
        // the first request of each prepares it; from then on the database notes what the other must hear of
        await One.Client().GetJson("/api/meta");
        await Two.Client().GetJson("/api/meta");
    }

    public async Task DisposeAsync()
    {
        try
        {
            if (One is not null) await One.DisposeAsync();
            if (Two is not null) await Two.DisposeAsync();
        }
        finally { await Database.DisposeAsync(); }
    }

    /// <summary>The environment of a project whose database is this one.</summary>
    public static Dictionary<string, string?> Variables(string connectionString)
    {
        var c = new NpgsqlConnectionStringBuilder(connectionString);
        var url = $"postgresql://{Uri.EscapeDataString(c.Username!)}:{Uri.EscapeDataString(c.Password is { Length: > 0 } p ? p : "none")}@{c.Host}:{c.Port}/{c.Database}?sslmode=disable";
        return new()
        {
            [WebEdition.Switch] = "vercel", [WebEdition.Port] = "3000",
            [WebEdition.DatabaseUrl] = url, [WebEdition.SessionUrl] = url,
            [WebEdition.AppSecret] = string.Concat(Enumerable.Repeat("0123456789abcdef", 4)),
            [WebEdition.CronSecret] = CronSecret, [WebEdition.SetupToken] = SetupToken,
        };
    }

    /// <summary>An active person with these levels on the whole system (<paramref name="admin"/>: a system administrator).</summary>
    public async Task<Guid> Person(string username, bool admin = false, params BuiltinLevels.Level[] levels)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, status) values (@id, @username, @username, @hash, @admin, 'active')
            """, new { id, username, hash = PasswordHasher.Hash(Password), admin });
        foreach (var l in admin ? [BuiltinLevels.SystemAdmin, .. levels] : levels)
            await c.ExecuteAsync("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @level)
                """, new { root = WellKnown.SystemSecurable, id, level = l.Id });
        return id;
    }

    /// <summary>Until something that one process did is known to the other (a look at the changes every two seconds).</summary>
    public static async Task Soon(Func<Task<bool>> holds, string what, int seconds = 20)
    {
        for (var until = DateTime.UtcNow.AddSeconds(seconds); !await holds();)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("did not happen: " + what);
            await Task.Delay(100);
        }
    }
}

/// <summary>One process of the web edition.</summary>
public sealed class Container : IAsyncDisposable
{
    public WebApplication App { get; private init; } = null!;
    public RavalOptions Options { get; private init; } = null!;
    public T Get<T>() where T : notnull => App.Services.GetRequiredService<T>();

    /// <summary>The options a process with these variables starts with: its disk is a folder of its own.</summary>
    public static RavalOptions Configured(IReadOnlyDictionary<string, string?> variables)
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-web-test-" + Guid.NewGuid().ToString("N")[..12]);
        var o = new RavalOptions { DataDir = dir, ConfigFile = Path.Combine(dir, "raval.json") };
        WebEdition.Apply(o, variables.GetValueOrDefault);
        return o;
    }

    /// <param name="warm">open the first two connections before the server needs them (<see cref="FixtureServer"/>)</param>
    public static async Task<Container> Start(IReadOnlyDictionary<string, string?> variables, bool warm = true, Action<IServiceCollection>? services = null)
    {
        var o = Configured(variables);
        Assert.Empty(o.Web.Problems);
        var app = ServerHost.Build([], o, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(new FakeAiGateway());
            s.AddJobHandler<ProbeJob>();
            s.AddJobHandler<EngineProbeJob>();
            s.AddJobHandler<HangingJob>();
            services?.Invoke(s);
        }, b => b.WebHost.UseTestServer());
        if (warm) await app.StartPatiently();
        else await app.StartAsync();
        return new() { App = app, Options = o };
    }

    /// <summary>A browser: it keeps its cookies (<paramref name="jar"/>: another one's, as the same browser answered by another
    /// process).</summary>
    public HttpClient Client(CookieContainer? jar = null)
    {
        var c = new HttpClient(new Cookies(jar ?? new()) { InnerHandler = App.GetTestServer().CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        return c;
    }

    public async Task<HttpClient> Login(string username, CookieContainer? jar = null, string password = WebApp.Password)
    {
        var c = Client(jar);
        await c.PostJson("/api/auth/login", new { username, password });
        return c;
    }

    public async ValueTask DisposeAsync()
    {
        try { await App.StopAsync(); }
        finally
        {
            await App.DisposeAsync();
            try { Directory.Delete(Options.DataDir, true); } catch (IOException) { }
        }
    }

    private sealed class Cookies(CookieContainer jar) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (jar.GetCookieHeader(request.RequestUri!) is { Length: > 0 } held) request.Headers.Add("Cookie", held);
            var r = await base.SendAsync(request, ct);
            if (r.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var s in set) jar.SetCookies(request.RequestUri!, s);
            return r;
        }
    }
}

/// <summary>A job the tests queue: it says that it ran and what it knew, and can be held.</summary>
public class ProbeJob : IJobHandler
{
    public const string KindName = "test.web_probe";
    public virtual string Kind => KindName;
    public virtual string Lane => Lanes.Notify;

    /// <summary>The names of the jobs that ran, and what a job named here waits for.</summary>
    public static readonly ConcurrentQueue<string> Ran = new();
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> Held = new();
    /// <summary>The organisation's name as the settings of its process had it when a job ran.</summary>
    public static readonly ConcurrentDictionary<string, string> Knew = new();

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var name = job.Get("name", "");
        if (Held.TryGetValue(name, out var gate)) await gate.Task.WaitAsync(ct);
        Knew[name] = (await job.Services.GetRequiredService<SettingsService>().Get<GeneralSettings>(ct)).OrgName;
        Ran.Enqueue(name);
        return JobOutcome.Done();
    }
}

/// <summary>The same in a lane of its own.</summary>
public sealed class EngineProbeJob : ProbeJob
{
    public new const string KindName = "test.web_probe_engine";
    public override string Kind => KindName;
    public override string Lane => Lanes.Engine;
}
