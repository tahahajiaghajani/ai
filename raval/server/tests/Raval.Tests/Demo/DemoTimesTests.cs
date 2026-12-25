using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Demo;

/// <summary>
/// The sample cases took the weeks of working days before the demo was seeded (docs/spec/DEMO.md §4.7: <see cref="DemoContext.At"/>,
/// <see cref="DemoTimes"/>), not the seconds the seeding takes: every case's timeline reads in the order its steps were taken,
/// on working days and in working hours, each step hours or days after it came in — a leave approved the next working day,
/// an invoice a week through PMO, finance and treasury, a letter referred within hours —; nothing is dated after the seeding
/// but what still waits (its steps' goals and deadlines and the timers that watch them, none of them passed) and no step was
/// done late; the lists' records and the documents are spread over the weeks before; and the dashboards' durations read hours
/// and days instead of «۰ ساعت».
/// </summary>
public sealed class DemoTimesTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    private Task<CalendarSnapshot> Calendar() => demo.App.Services.GetRequiredService<BusinessCalendar>().Snapshot();

    private static string Describe(DateTime utc) => Jalali.ToTehran(utc).ToString("yyyy-MM-dd ddd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>The seeded cases, each process's in the order they were seeded.</summary>
    private async Task<List<(Guid Id, string Number, string Process, string Status, DateTime Started, DateTime? Ended)>> Cases() =>
        [.. await Db.Query<(Guid, string, string, string, DateTime, DateTime?)>("""
            select i.id, i.number, p.key, i.status, i.started_at, i.ended_at
            from bpm.instances i join bpm.processes p on p.id = i.process_id
            order by p.key, i.started_at, i.id
            """)];

    /// <summary>When the seeding made the demo's definitions: the sample cases happened at least an hour before it.</summary>
    private Task<DateTime> Seeded() => Db.Scalar<DateTime>("select max(created_at) from bpm.processes");

    // ============================================================================================ timelines
    [DbFact]
    public async Task EveryCaseReadsInTheOrderItsStepsWereTakenOnWorkingDays()
    {
        var cal = await Calendar();
        var cases = await Cases();
        Assert.True(cases.Count >= 20, $"{cases.Count} sample cases");
        var problems = new List<string>();
        foreach (var c in cases)
        {
            var page = await S.CasePage(new ScenarioCase(c.Id, c.Number, c.Process, ""));
            var timeline = page["timeline"]!.AsArray()
                .Select(e => (Type: e!["type"]!.GetValue<string>(), Key: e["key"]!.GetValue<string>(), At: e["at"]!.GetValue<DateTimeOffset>().UtcDateTime))
                .ToList();
            output.WriteLine($"{c.Number}: {Describe(timeline[0].At)} … {Describe(timeline[^1].At)}, {timeline.Count} entries");
            // in time order, which is the order the steps were taken (the activities' ids grow in it): no step read above one before it
            for (var i = 1; i < timeline.Count; i++)
                if (timeline[i].At < timeline[i - 1].At) problems.Add($"{c.Number}: «{timeline[i].Key}» above an earlier entry");
            var taken = (await Db.Query<long>("select id from bpm.activity_log where instance_id = @id order by id", new { id = c.Id }))
                .Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
            var read = timeline.Where(e => e.Type == "activity" && taken.Contains(e.Key)).Select(e => e.Key).ToList();
            if (!read.SequenceEqual(taken.Where(read.Contains)))
                problems.Add($"{c.Number}: its steps read {string.Join(", ", read)}, taken {string.Join(", ", taken)}");
            // on working days, in working hours, from its start to its last step
            foreach (var e in timeline.Where(e => !cal.IsWorkingTime(e.At)))
                problems.Add($"{c.Number}: its {e.Type} «{e.Key}» at {Describe(e.At)}, outside the working hours");
            if (timeline[0].At != c.Started) problems.Add($"{c.Number}: the timeline begins at {Describe(timeline[0].At)}, the case at {Describe(c.Started)}");
            if (c.Ended is { } ended && timeline[^1].At != ended) problems.Add($"{c.Number}: the timeline ends at {Describe(timeline[^1].At)}, the case at {Describe(ended)}");
            if (c.Ended is { } end && end - c.Started < TimeSpan.FromHours(1))
                problems.Add($"{c.Number}: ended {end - c.Started:g} after it began");
        }
        // each step a person took came in hours or days before (minutes at the least)
        foreach (var (number, step, created, completed) in await Db.Query<(string, string, DateTime, DateTime)>("""
            select i.number, t.name, t.created_at, t.completed_at from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.status = 'completed' and t.completed_by is not null and t.completed_at - t.created_at < interval '20 minutes'
            """))
            problems.Add($"{number} «{step}»: done {completed - created:g} after it came in ({Describe(created)})");
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        // the stories a presentation tells
        int WorkingDaysAfter(DateTime from, DateTime to)
        {
            var (first, last) = (DateOnly.FromDateTime(Jalali.ToTehran(from)), DateOnly.FromDateTime(Jalali.ToTehran(to)));
            var n = 0;
            for (var d = first.AddDays(1); d <= last; d = d.AddDays(1))
                if (cal.IsWorkingDay(d.ToDateTime(TimeOnly.MinValue))) n++;
            return n;
        }
        async Task<(DateTime Started, DateTime? Ended, DateTime FirstStep)> First(string process)
        {
            var c = cases.First(x => x.Process == process);
            var step = await Db.Scalar<DateTime>("""
                select completed_at from bpm.tasks where instance_id = @id and status = 'completed' and completed_by is not null order by completed_at, id limit 1
                """, new { id = c.Id });
            return (c.Started, c.Ended, step);
        }
        // a leave approved by the manager the next working day
        var leave = await First(DemoHr.LeaveKey);
        Assert.Equal(1, WorkingDaysAfter(leave.Started, leave.FirstStep));
        // an invoice a week (five working days or more) from its controls at PMO to its payment by treasury
        var invoice = await First(DemoPmo.InvoiceKey);
        Assert.NotNull(invoice.Ended);
        Assert.InRange(WorkingDaysAfter(invoice.Started, invoice.Ended.Value), 5, 10);
        // a letter registered in the morning and referred within hours
        var letter = await First(DemoEdms.LetterKey);
        Assert.Equal(0, WorkingDaysAfter(letter.Started, letter.FirstStep));
        Assert.InRange(letter.FirstStep - letter.Started, TimeSpan.FromHours(1), TimeSpan.FromHours(5));
        // the cases began weeks before the seeding, and a few still wait
        var seeded = await Seeded();
        Assert.InRange(cases.Min(c => c.Started), seeded.AddDays(-120), seeded.AddDays(-14));
        Assert.True(cases.Count(c => c.Status == "active") >= 3, "a few sample cases still wait");
    }

    // ============================================================================================ nothing after the seeding
    [DbFact]
    public async Task NothingIsDatedAfterTheSeedingButTheDeadlinesOfWhatStillWaits()
    {
        var now = await Db.Scalar<DateTime>("select now()");
        var problems = new List<string>();
        // nothing a step writes is dated later than now …
        foreach (var (table, columns, _) in DemoTimes.Columns)
            foreach (var column in columns)
            {
                var later = await Db.Scalar<long>($"select count(*) from {table} where {column} > @now", new { now });
                if (later > 0) problems.Add($"{table}.{column}: {later} rows dated after the seeding");
            }
        // … nor than an hour before the seeding, for the cases, the records and the documents
        var limit = (await Seeded()).AddHours(-1);
        foreach (var what in await Db.Query<string>("""
            select 'case ' || number from bpm.instances where started_at > @limit or ended_at > @limit or updated_at > @limit
            union all
            select 'a step of ' || i.number || ' «' || t.name || '»' from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.created_at > @limit or t.completed_at > @limit or t.claimed_at > @limit
            union all
            select 'an activity of ' || i.number from bpm.activity_log a join bpm.instances i on i.id = a.instance_id
            where a.started_at > @limit or a.ended_at > @limit
            union all
            select 'record ' || coalesce(r.number, r.id::text) || ' of ' || f.key from forms.records r join forms.forms f on f.id = r.form_id
            where r.created_at > @limit or r.updated_at > @limit
            union all
            select 'a change of record ' || coalesce(r.number, r.id::text) from forms.record_history h join forms.records r on r.id = h.record_id
            where h.changed_at > @limit
            union all
            select 'document «' || title || '»' from docs.documents where created_at > @limit or updated_at > @limit
            """, new { limit }))
            problems.Add($"{what}: at the seeding's own time");

        // the steps still waiting: their goals and deadlines ahead, the timers that watch them due then
        var open = (await Db.Query<(Guid Id, string Number, string Step, DateTime? Due, DateTime? Warn)>("""
            select t.id, i.number, t.name, t.due_at, t.warn_at from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.status in ('open', 'waiting')
            """)).ToDictionary(t => t.Id);
        Assert.True(open.Count >= 3, $"{open.Count} steps wait");
        foreach (var t in open.Values)
        {
            output.WriteLine($"{t.Number} «{t.Step}»: goal {(t.Warn is { } w ? Describe(w) : "-")}, deadline {(t.Due is { } d ? Describe(d) : "-")}");
            if (t.Due is not { } due || due <= now) problems.Add($"{t.Number} «{t.Step}»: deadline {t.Due} not ahead");
            if (t.Warn is { } warn && warn <= now) problems.Add($"{t.Number} «{t.Step}»: goal {Describe(warn)} passed");
        }
        var timers = await Db.Query<(string Key, DateTime RunAt)>("select dedupe_key, run_at from core.jobs where kind = 'bpm.sla' and status = 'queued'");
        Assert.NotEmpty(timers);
        foreach (var (key, runAt) in timers)
        {
            var parts = key.Split(':');
            if (parts.Length != 4 || !Guid.TryParse(parts[2], out var task) || !open.TryGetValue(task, out var t))
            {
                problems.Add($"timer {key}: not of a step that waits");
                continue;
            }
            var at = parts[3] switch { "warn" => t.Warn, "due" => t.Due, _ => null };
            if (at is not { } expected || Math.Abs((runAt - expected).TotalSeconds) > 1)
                problems.Add($"timer {key} at {Describe(runAt)}, the step's {parts[3]} at {(at is { } x ? Describe(x) : "-")}");
        }
        // and no step was done late, nor reads «در خطر» or «نقض‌شده»
        foreach (var (number, step, completed, due) in await Db.Query<(string, string, DateTime, DateTime)>("""
            select i.number, t.name, t.completed_at, t.due_at from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.completed_at > t.due_at
            """))
            problems.Add($"{number} «{step}»: done {Describe(completed)}, after its deadline {Describe(due)}");
        foreach (var (number, step, sla) in await Db.Query<(string, string, string)>("""
            select i.number, t.name, t.sla_status from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.sla_status in ('at_risk', 'breached')
            union all
            select number, '', sla_status from bpm.instances where sla_status in ('at_risk', 'breached')
            """))
            problems.Add($"{number} «{step}»: {sla}");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [DbFact]
    public async Task TheListsRecordsAndTheDocumentsAreSpreadOverWorkingDays()
    {
        var cal = await Calendar();
        var problems = new List<string>();
        foreach (var (form, number, created) in await Db.Query<(string, string?, DateTime)>("""
            select f.key, r.number, r.created_at from forms.records r join forms.forms f on f.id = r.form_id order by f.key, r.id
            """))
            if (!cal.IsWorkingTime(created)) problems.Add($"record {number} of {form}: made {Describe(created)}, outside the working hours");
        foreach (var (title, created) in await Db.Query<(string, DateTime)>("select title, created_at from docs.documents"))
            if (!cal.IsWorkingTime(created)) problems.Add($"document «{title}»: made {Describe(created)}, outside the working hours");
        // no two of a list (nor two documents) made at one moment, the first of them weeks before the seeding
        foreach (var (form, at, n) in await Db.Query<(string, DateTime, long)>("""
            select f.key, r.created_at, count(*) from forms.records r join forms.forms f on f.id = r.form_id group by f.key, r.created_at having count(*) > 1
            union all
            select 'documents', created_at, count(*) from docs.documents group by created_at having count(*) > 1
            """))
            problems.Add($"{n} of {form} made at {Describe(at)}");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        var seeded = await Seeded();
        foreach (var key in new[] { DemoPmo.ProjectsKey, DemoPmo.ContractorsKey, DemoHr.TrainingKey, DemoGeneral.HelpDeskKey, DemoGeneral.SuggestionsKey })
        {
            var (first, last) = await Db.One<(DateTime, DateTime)>("""
                select min(r.created_at), max(r.created_at) from forms.records r join forms.forms f on f.id = r.form_id where f.key = @key
                """, new { key });
            output.WriteLine($"{key}: {Describe(first)} … {Describe(last)}");
            Assert.True(first < seeded.AddDays(-7), $"the first of {key} made {Describe(first)}, the seeding {Describe(seeded)}");
        }
        Assert.True(await Db.Scalar<DateTime>("select min(created_at) from docs.documents") < seeded.AddDays(-30));
    }

    // ============================================================================================ the dashboards' durations
    [DbFact]
    public async Task TheDashboardsDurationsReadHoursAndDays()
    {
        // HR's clearances: a couple of working days each
        var hr = await Run(DemoReports.Hr.Owner, DemoReports.Hr.Dashboard);
        var clearances = Rows(hr, DemoReports.Hr.Clearances).Single()!;
        Assert.InRange(clearances["m2"]!.GetValue<double>(), 24, 24 * 14);
        // each workspace's cases: hours for the quickest process, days or weeks for the longest
        foreach (var (owner, dashboard, report) in new[]
                 {
                     (DemoReports.Hr.Owner, DemoReports.Hr.Dashboard, DemoReports.Hr.Processes),
                     (DemoReports.Pmo.Owner, DemoReports.Pmo.Dashboard, DemoReports.Pmo.Processes),
                     (DemoReports.Edms.Owner, DemoReports.Edms.Dashboard, DemoReports.Edms.Processes),
                 })
        {
            var rows = Rows(await Run(owner, dashboard), report);
            output.WriteLine($"«{report}»: {rows.ToJsonString()}");
            var hours = rows.Select(r => r!["m2"]).Where(m => m is not null).Select(m => m!.GetValue<double>()).ToList();
            Assert.True(hours.Count >= 3, $"«{report}»: {rows.ToJsonString()}");
            Assert.All(hours, h => Assert.InRange(h, 1, 24 * 60));
            Assert.Contains(hours, h => h >= 24);
        }
    }

    private async Task<JsonNode> Run(string owner, string dashboard)
    {
        var id = await Db.Scalar<Guid?>("select id from rpt.dashboards where title = @dashboard and deleted_at is null", new { dashboard })
                 ?? throw new Xunit.Sdk.XunitException($"no dashboard «{dashboard}»");
        return await (await S.As(owner)).PostJson($"/api/dashboards/{id}/run", new { });
    }

    private static JsonArray Rows(JsonNode run, string report)
    {
        var widget = run["widgets"]!.AsArray().Single(w => w!["report"]?["title"]?.GetValue<string>() == report)!;
        Assert.True(widget["ok"]?.GetValue<bool>() == true, widget.ToJsonString());
        return widget["output"]!["result"]!["rows"]!.AsArray();
    }
}
