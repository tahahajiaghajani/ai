using System.Diagnostics;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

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
