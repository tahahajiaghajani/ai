using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Modules.Analytics;
using Raval.Modules.Reports;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Background work that holds a connection it opened by hand, on a pool of one: anything that needs two
/// connections at once cannot finish (the pool times out after three seconds).</summary>
public class HandOpenedConnectionTests(TestDb db) : IClassFixture<TestDb>
{
    private Db Tiny() => new(new NpgsqlConnectionStringBuilder(db.ConnectionString) { MaxPoolSize = 1, Timeout = 3 }.ConnectionString);

    /// <summary>The daily SLA-risk insight (InsightsJob, also the "insights now" button) counts a process's open tasks and
    /// then reads the tasks and their risks.</summary>
    [DbFact]
    public async Task SlaRiskCountsOfTheDailyInsightsNeedOneConnectionAtATime()
    {
        await using var tiny = Tiny();
        var settings = new SettingsService(tiny, new ServiceCollection().BuildServiceProvider());
        var access = new AccessService(tiny, settings, NullLogger<AccessService>.Instance);
        var analytics = new AnalyticsService(tiny, settings, new Raval.Modules.Bpm.Engine.ProcessClock());
        var sc = new ScopeContext(UserContext.System(), access, tiny);
        var watch = Stopwatch.StartNew();
        var e = await Record.ExceptionAsync(() => analytics.RiskCounts(sc, Guid.NewGuid(), CancellationToken.None));
        Assert.True(e is null, $"after {watch.Elapsed}: {e}");
    }

    /// <summary>The audit chain check (weekly, and POST /api/admin/audit/chain) reads the chain and then counts the rows
    /// the sealer has not reached.</summary>
    [DbFact]
    public async Task AuditChainVerificationNeedsOneConnectionAtATime()
    {
        await using var tiny = Tiny();
        var chain = new AuditChainService(tiny, null!, new Raval.Core.Audit.AuditService(tiny), null!, null!, NullLogger<AuditChainService>.Instance);
        var watch = Stopwatch.StartNew();
        var e = await Record.ExceptionAsync(() => chain.Verify(CancellationToken.None));
        Assert.True(e is null, $"after {watch.Elapsed}: {e}");
    }
}

/// <summary>
/// Code that opens a connection or a transaction by hand must not ask the pool for another while it holds it: once the
/// other connections are taken, it waits for Npgsql's 15-second pool timeout (and with a row lock held, everyone who
/// needs that row waits with it). The Db.StrictNesting guard only sees transactions of Db.Tx and Db.Within.
/// </summary>
public class DryRunPoolTests(SmallPoolApp app) : IClassFixture<SmallPoolApp>
{
    private const string Schema = """
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"number","key":"amount","label":"مبلغ"}
        ]}
        """;

    /// <summary>The automation dry run locks the record (FOR UPDATE) in a transaction it opens by hand and then reads
    /// permissions, settings and schemas: on a pool of four with three connections busy elsewhere.</summary>
    [DbFact]
    public async Task ARuleDryRunDoesNotWaitForASecondPooledConnectionWhileItHoldsTheRecordLock()
    {
        var admin = await app.Admin();
        var ws = await FormsKit.Workspace(admin, "drypool");
        var formId = await FormsKit.Form(admin, ws, "dry_" + Guid.NewGuid().ToString("N")[..6], Schema);
        var record = Guid.Parse((await FormsKit.Create(admin, formId, new { customer = "مشتری", amount = 10 }))["id"]!.GetValue<string>());
        var rule = new
        {
            workspaceId = ws, formId, name = "آزمایش استخر",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "setField", field = "amount", mode = "value", value = 20 } },
        };
        // warm up: the dry run works on an idle pool
        var warm = await admin.PostAsJsonAsync("/api/automation/dry-run", new { rule, recordId = record });
        Assert.True(warm.IsSuccessStatusCode, await warm.Content.ReadAsStringAsync());

        // three of the four connections are busy with other requests; settings were just saved (cache cleared)
        var db = app.Services.GetRequiredService<Db>();
        var busy = new List<NpgsqlConnection>();
        for (var i = 0; i < 3; i++) busy.Add(await db.Source.OpenConnectionAsync());
        try
        {
            app.Services.GetRequiredService<SettingsService>().Invalidate();
            var watch = Stopwatch.StartNew();
            var r = await admin.PostAsJsonAsync("/api/automation/dry-run", new { rule, recordId = record });
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} after {watch.Elapsed} Retry-After: {r.Headers.RetryAfter} {body}");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        }
        finally
        {
            foreach (var c in busy) await c.DisposeAsync();
        }
        // nothing was written: the dry run rolled back
        Assert.Equal(10m, await app.Services.GetRequiredService<Db>().Scalar<decimal>("select (data->>'amount')::numeric from forms.records where id = @record", new { record }));
    }
}
