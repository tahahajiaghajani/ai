using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Demo;
using Raval.Modules.Reports;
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

    private Task<JsonNode> Run(string owner, string dashboard) => Run(S, owner, dashboard);

    private static async Task<JsonNode> Run(DemoScenario s, string owner, string dashboard)
    {
        var id = await s.App.Database.Db.Scalar<Guid?>("select id from rpt.dashboards where title = @dashboard and deleted_at is null", new { dashboard })
                 ?? throw new Xunit.Sdk.XunitException($"no dashboard «{dashboard}»");
        return await (await s.As(owner)).PostJson($"/api/dashboards/{id}/run", new { });
    }

    // ============================================================================================ the guide's numbers
    /// <summary>
    /// What docs/DEMO_FA.md quotes of the sample cases' times holds whatever day and hour the package is built, and the seeding
    /// takes the moments nearest the waiting steps' goals: seeded with the engine's clock pinned a minute before the end of the
    /// hours of a Wednesday (the last working day the day before) and of a Saturday (the Wednesday before the weekend); on a
    /// Thursday, the weekend's first day, where the history ends; before the hours of the first Saturday after the Nowruz
    /// holidays (what <see cref="DemoContext.Ago"/> lays out counts back from the end of the last working day, as on the days
    /// off before it, and the history moves back weeks, whose holidays the cases' weeks keep clear of:
    /// <see cref="DemoContext.HistoryEnd"/>); and a minute after the hours of the last working day before Nowruz, the day the
    /// waiting cases take until the end of the first working day after the holidays (<see cref="DemoContext.OnLastWorkingDay"/>).
    /// «تحلیل فرایند» reads for each account and process of the guide's
    /// table what the table says (the cases, the median of the completed, the cases with rework, the bottleneck and its share of
    /// the time), the HR dashboard's tile the clearances' average the guide gives, and each bottleneck of the guide's
    /// «بینش‌های تازه» — the risks' on pmo.head's home, the leave requests' on hr.head's, the incoming letters' on sec.head's —
    /// the step and share it gives, with as many cases and hours as the daily insights need to show it. Built within a year,
    /// the case numbers the guide quotes are those of the cases that wait (or the next one of their process).
    /// </summary>
    [DbFact]
    public async Task TheGuidesNumbersHoldWhicheverDayThePackageIsBuilt()
    {
        var guide = Guide();
        var rows = Regex.Matches(guide, @"^\| `(?<who>[a-z.]+)` \| «(?<process>[^»]+)» \| (?<cases>[۰-۹]+) \| (?<median>[^|]+?) \| (?<rework>[^|]+?) \| "
            + @"«(?<step>[^»]+)» \((?<share>[۰-۹]+٪)\) \|\r?$", RegexOptions.Multiline);
        Assert.Equal(4, rows.Count);
        var tile = Regex.Match(guide, @"«میانگین زمان تسویه» \((?<value>[^)]+)\)");
        var insights = Regex.Matches(guide,
            @"در خانهٔ `(?<who>[a-z.]+)`[^()]*?گلوگاه «(?<process>[^»]+)» را نشان می‌دهد \(مرحلهٔ «(?<step>[^»]+)»،\s+(?<share>[۰-۹٫]+٪) زمان پرونده‌ها\)");
        Assert.True(tile.Success, "the guide gives the clearances' average on the HR dashboard");
        Assert.Equal(new[] { "pmo.head", "hr.head", "sec.head" }, insights.Select(m => m.Groups["who"].Value).ToArray());
        // the case numbers the guide quotes (a waiting case's, or the next of its process as an example), its year aside
        var quoted = Regex.Matches(guide, @"`(?<prefix>[A-Z]+)-\d{4}-(?<seq>\d{4})`").Select(m => (m.Groups["prefix"].Value, m.Groups["seq"].Value)).Distinct().ToList();
        Assert.NotEmpty(quoted);

        // ahead of the machine's clock, so nothing the engine plans comes due while the demo is built (the seeding adds the fixed
        // holidays of the build's year and the years beside it); the demo's calendar works Saturday to Wednesday, 7:30 to 15:30,
        // but on the fixed holidays (as Core/Seed/Seeder.cs lists them)
        var year = Jalali.Parts(DateTime.UtcNow).Year + 1;
        static DateTime Tehran(DateTime day, int hour, int minute) => Jalali.FromTehran(day + new TimeSpan(hour, minute, 0));
        DateTime First(DayOfWeek weekday, int month, int day)
        {
            var d = Jalali.ToGregorian(year, month, day);
            while (d.DayOfWeek != weekday) d = d.AddDays(1);
            return d;
        }
        (int M, int D)[] fixedDays = [(1, 1), (1, 2), (1, 3), (1, 4), (1, 12), (1, 13), (3, 14), (3, 15), (11, 22), (12, 29)];
        var holidays = new[] { year, year + 1 }.SelectMany(y => fixedDays.Select(d => Jalali.ToGregorian(y, d.M, d.D))).ToHashSet();
        var eve = Jalali.ToGregorian(year + 1, 1, 1).AddDays(-1);
        while (eve.DayOfWeek is DayOfWeek.Thursday or DayOfWeek.Friday || holidays.Contains(eve)) eve = eve.AddDays(-1);
        var problems = new List<string>();
        foreach (var built in new[]
                 {
                     Tehran(First(DayOfWeek.Wednesday, 7, 1), 15, 29), Tehran(First(DayOfWeek.Saturday, 7, 1), 15, 29),
                     Tehran(First(DayOfWeek.Thursday, 7, 1), 12, 0), Tehran(First(DayOfWeek.Saturday, 1, 5), 7, 29), Tehran(eve, 15, 31),
                 })
        {
            var app = new TestApp();
            await app.InitializeAsync();
            try
            {
                app.Services.GetRequiredService<ProcessClock>().Frozen = built;
                await DemoSeeder.Run(app.Services, new DemoSeedOptions(), CancellationToken.None);
                var s = new DemoScenario(app);
                var when = Describe(built);
                async Task<JsonNode> Mining(string who, string process)
                {
                    var id = await app.Database.Db.Scalar<Guid?>("select id from bpm.processes where name = @process and deleted_at is null", new { process })
                             ?? throw new Xunit.Sdk.XunitException($"no process «{process}»");
                    return await (await s.As(who)).GetJson($"/api/analytics/processes/{id}/mining?from=2000-01-01&to=2100-01-01");
                }
                void Check(string what, string says, string reads)
                {
                    output.WriteLine($"{when} {what}: {reads}");
                    if (says != reads) problems.Add($"built {when}, {what} reads {reads}; the guide says {says}");
                }

                foreach (Match row in rows)
                {
                    var (who, process) = (row.Groups["who"].Value, row.Groups["process"].Value);
                    var m = await Mining(who, process);
                    var top = m["bottlenecks"]![0]!;
                    Check($"«{process}» for {who}",
                        $"{row.Groups["cases"]} | {row.Groups["median"]} | {row.Groups["rework"]} | «{row.Groups["step"]}» ({row.Groups["share"]})",
                        $"{Fmt.Number(m["summary"]!["cases"]!.GetValue<int>(), 0)} | {Fmt.Value(m["summary"]!["medianHours"]!.GetValue<double>(), "hours", null)} | "
                        + $"{Fmt.Percent(m["rework"]!["share"]!.GetValue<double>())} | «{top["name"]}» ({Fmt.Number(top["timeShare"]!.GetValue<double>() * 100, 0)}٪)");
                }

                // the cases' numbers follow the year each began in (a case begun in Esfand, built in Farvardin, has the year before's)
                problems.AddRange((await NumbersOffTheirYears(app.Database.Db)).Select(p => $"built {when}, {p}"));

                var clearances = Rows(await Run(s, DemoReports.Hr.Owner, DemoReports.Hr.Dashboard), DemoReports.Hr.Clearances).Single()!;
                Check("the clearances' tile", tile.Groups["value"].Value, Fmt.Value(clearances["m2"]!.GetValue<double>(), "hours", null));

                // the daily insights: the bottleneck of the last 60 days, of a process with five cases or more, an 8-hour step or longer
                foreach (Match insight in insights)
                {
                    var (who, process) = (insight.Groups["who"].Value, insight.Groups["process"].Value);
                    var m = await Mining(who, process);
                    var b = m["bottlenecks"]![0]!;
                    Check($"the bottleneck of «{process}» on {who}'s home", $"«{insight.Groups["step"]}» {insight.Groups["share"]}",
                        $"«{b["name"]}» {Fmt.Percent(b["timeShare"]!.GetValue<double>())}");
                    Assert.True(m["summary"]!["cases"]!.GetValue<int>() >= 5, $"built {when}, «{process}» has {m["summary"]!["cases"]} cases");
                    var hours = (b["meanWaitHours"]?.GetValue<double>() ?? 0) + (b["meanProcessingHours"]?.GetValue<double>() ?? 0);
                    Assert.True(hours >= 8, $"built {when}, «{b["name"]}» of «{process}» takes {hours:0.0} hours");
                    Assert.True(m["summary"]!["from"]!.GetValue<DateTime>() > built.AddDays(-59), $"built {when}, the first case of «{process}» began {m["summary"]!["from"]}");
                }

                // within a year (not around Nowruz, when the cases that wait began in the new one), the numbers the guide quotes
                if (Jalali.Parts(built).Month > 1)
                {
                    var cases = (await app.Database.Db.Query<(string Number, string Status)>("select number, status from bpm.instances")).ToList();
                    foreach (var (prefix, seq) in quoted)
                    {
                        var ofProcess = cases.Where(c => c.Number.StartsWith(prefix + "-", StringComparison.Ordinal)).ToList();
                        var waiting = ofProcess.Where(c => c.Status == "active").Select(c => c.Number[^4..]);
                        var next = (ofProcess.Count + 1).ToString("0000", CultureInfo.InvariantCulture);
                        if (!waiting.Contains(seq) && seq != next)
                            problems.Add($"built {when}, the guide quotes {prefix}-…-{seq}: no case of {prefix} waits with it (waiting: {string.Join(", ", waiting)}; next {next})");
                    }
                }
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// What the restore window shows of the package (docs/DEMO_FA.md, «بازگردانی از فایل») is what was seeded: the users,
    /// workspaces, forms, processes, cases, records and documents as the package's manifest counts them (BackupPackage), the
    /// attachment files the database names, and the accounts among the users (the former employees aside) — as the seeding
    /// left them (<see cref="DemoFixture.Counts"/>), whatever the class's other tests have added since.
    /// </summary>
    [DbFact]
    public void TheGuidesPackageCountsAreTheSeededOnes()
    {
        var m = Regex.Match(Guide(),
            @"«(?<users>[۰-۹]+) کاربر، (?<workspaces>[۰-۹]+) فضای کاری، (?<forms>[۰-۹]+) فرم، (?<processes>[۰-۹]+) فرایند، (?<cases>[۰-۹]+) پرونده، " +
            @"(?<records>[۰-۹]+) رکورد، (?<documents>[۰-۹]+) سند»\s+و (?<files>[۰-۹]+) فایل پیوست \((?<people>[۰-۹]+) کاربر: (?<accounts>[۰-۹]+) حساب");
        Assert.True(m.Success, "the guide gives the package's counts");
        long Said(string group) => long.Parse(PersianText.ToLatinDigits(m.Groups[group].Value), CultureInfo.InvariantCulture);
        var seeded = demo.Counts;
        output.WriteLine($"seeded {seeded}");
        Assert.Equal(new DemoCounts(Said("users"), Said("workspaces"), Said("forms"), Said("processes"), Said("cases"), Said("records"), Said("documents"), Said("files")),
            seeded);
        Assert.Equal(seeded.Users, Said("people"));
        Assert.Equal(seeded.Users - DemoDirectory.People.Count(p => p.Former), Said("accounts"));
    }

    /// <summary>
    /// A paper the seeding makes twice is one file in the store, however many seconds apart it was made — the leave policy
    /// the approval request carries and the one the library publishes, the answer drafted and the letter filed — so a package
    /// holds as many files as the guide says whenever it is built.
    /// </summary>
    [DbFact]
    public async Task APaperMadeTwiceIsOneFile()
    {
        foreach (var pair in new[]
                 {
                     new[] { "آیین‌نامه-مرخصی-کارکنان-ویرایش-۳.pdf", "آیین‌نامه-مرخصی-کارکنان.pdf" },
                     new[] { "پیش‌نویس-پاسخ-حسابرسی.pdf", "نامهٔ-ص-۱۴۰۵-۲۳۱.pdf" },
                 })
        {
            var files = (await demo.App.Database.Db.Query<(string Name, string Path)>(
                "select file_name, storage_path from core.blobs where file_name = any(@pair)", new { pair })).ToList();
            Assert.Equal(pair.Order(), files.Select(f => f.Name).Distinct().Order());
            Assert.True(files.Select(f => f.Path).Distinct().Count() == 1, $"{string.Join(" and ", pair)} are {string.Join(", ", files.Select(f => f.Path).Distinct())}");
        }
    }

    // ============================================================================================ the year before
    /// <summary>
    /// Built in the first days of a Jalali year by a server installed that year — whose start-up seeded only this and next
    /// year's fixed holidays —, the demo adds the year before's (audited, as «تقویم کاری» adds a year's), so its history
    /// keeps clear of them: no sample case, step, record or document is dated on 29 Esfand or another fixed holiday, and the
    /// waiting cases came in on the last working day before Nowruz. The cases, all begun in the year before, are numbered
    /// with its year from one, and the counters leave the build's year to the presenter's cases (<c>LV-{year}-0001</c> next).
    /// </summary>
    [DbFact]
    public async Task BuiltAtNowruzTheHistoryKeepsTheYearBeforesHolidaysAndNumbers()
    {
        // two years ahead of the machine's clock, which the engine numbers the cases by while they are seeded: neither the
        // build's year nor the year before, so only the cases' times give the year before's numbers
        var year = Jalali.Parts(DateTime.UtcNow).Year + 2;
        var built = Jalali.FromTehran(Jalali.ToGregorian(year, 1, 2).AddHours(10));
        var app = new TestApp();
        await app.InitializeAsync();
        try
        {
            var db = app.Database.Db;
            await db.Exec("delete from core.holidays where day < @first", new { first = DateOnly.FromDateTime(Jalali.ToGregorian(year, 1, 1)) });
            app.Services.GetRequiredService<BusinessCalendar>().Invalidate();
            app.Services.GetRequiredService<ProcessClock>().Frozen = built;
            var result = await DemoSeeder.Run(app.Services, new DemoSeedOptions(), CancellationToken.None);

            // the fixed holidays of both years (as Core/Seed/Seeder.cs lists them), each an official holiday of the calendar
            (int M, int D)[] fixedDays = [(1, 1), (1, 2), (1, 3), (1, 4), (1, 12), (1, 13), (3, 14), (3, 15), (11, 22), (12, 29)];
            var days = new[] { year - 1, year }.SelectMany(y => fixedDays.Select(d => DateOnly.FromDateTime(Jalali.ToGregorian(y, d.M, d.D)))).ToHashSet();
            var official = (await db.Query<DateTime>("select day::timestamp from core.holidays where kind = 'official'")).Select(DateOnly.FromDateTime).ToHashSet();
            Assert.Empty(days.Where(d => !official.Contains(d)).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            Assert.Equal(1, await db.Scalar<long>("""
                select count(*) from core.audit_log a join iam.users u on u.id = a.actor_id
                where a.action = 'calendar.fixed_holidays_added' and a.object_id = @y and u.username = @admin
                """, new { y = (year - 1).ToString(CultureInfo.InvariantCulture), admin = DemoSeeder.AdminUsername }));

            var problems = new List<string>();
            foreach (var (what, at) in await db.Query<(string, DateTime)>("""
                select 'case ' || number, started_at from bpm.instances
                union all
                select 'a step of ' || i.number || ' «' || t.name || '»', coalesce(t.completed_at, t.created_at) from bpm.tasks t join bpm.instances i on i.id = t.instance_id
                union all
                select 'an activity of ' || i.number, a.started_at from bpm.activity_log a join bpm.instances i on i.id = a.instance_id
                union all
                select 'a record of ' || f.key, r.created_at from forms.records r join forms.forms f on f.id = r.form_id
                union all
                select 'document «' || title || '»', created_at from docs.documents
                """))
                if (days.Contains(DateOnly.FromDateTime(Jalali.ToTehran(at)))) problems.Add($"{what}: on the holiday {Describe(at)}");
            // the waiting cases came in before Nowruz, on a working day before the holidays that end the year
            var lastBefore = DateOnly.FromDateTime(Jalali.ToGregorian(year, 1, 1));
            do lastBefore = lastBefore.AddDays(-1);
            while (days.Contains(lastBefore) || lastBefore.DayOfWeek is DayOfWeek.Thursday or DayOfWeek.Friday);
            foreach (var (number, started) in await db.Query<(string, DateTime)>("select number, started_at from bpm.instances where status = 'active'"))
                if (DateOnly.FromDateTime(Jalali.ToTehran(started)) > lastBefore) problems.Add($"{number}: began {Describe(started)}, after {lastBefore:yyyy-MM-dd}");

            // the cases all began in the year before: numbered with it from one, no counter left of the build's year
            problems.AddRange(await NumbersOffTheirYears(db));
            var years = await db.Query<string>("select distinct substring(number from '-(\\d{4})-') from bpm.instances");
            Assert.Equal(new[] { (year - 1).ToString(CultureInfo.InvariantCulture) }, years.ToArray());
            Assert.Equal(0, await db.Scalar<long>("select count(*) from core.counters where scope like 'bpm:%:' || @y", new { y = year.ToString(CultureInfo.InvariantCulture) }));
            // and the operator's notes name the cases as they are numbered now
            var numbers = (await db.Query<string>("select number from bpm.instances")).ToHashSet(StringComparer.Ordinal);
            var named = result.Notes.SelectMany(n => Regex.Matches(n, @"\b[A-Z]+-\d{4}-\d{4}\b").Select(m => m.Value)).ToList();
            Assert.NotEmpty(named);
            problems.AddRange(named.Where(n => !numbers.Contains(n)).Select(n => $"a note names {n}, no case's number"));
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>What is off in the cases' numbers: each process's cases, in the order they began, numbered from one in each
    /// Jalali year they began in, with that year; its counters at the last number of each such year, of no other year; and
    /// a notification about a case naming no number but its own.</summary>
    private static async Task<List<string>> NumbersOffTheirYears(Raval.Core.Data.Db db)
    {
        var problems = new List<string>();
        var cases = await db.Query<(Guid Process, string Number, DateTime Started)>("select process_id, number, started_at from bpm.instances order by process_id, started_at, id");
        foreach (var process in cases.GroupBy(c => c.Process))
        {
            var years = new Dictionary<int, long>();
            foreach (var c in process)
            {
                var (year, _, _) = Jalali.Parts(c.Started);
                var seq = years[year] = years.GetValueOrDefault(year) + 1;
                var expected = Regex.Replace(c.Number, @"-\d{4}-\d{4}$", "-" + year.ToString(CultureInfo.InvariantCulture) + "-" + seq.ToString("0000", CultureInfo.InvariantCulture));
                if (c.Number != expected) problems.Add($"{c.Number} began {Describe(c.Started)}: {expected} expected");
            }
            var counters = (await db.Query<(string Scope, long Value)>("select scope, value from core.counters where scope like @scopes order by scope",
                new { scopes = $"bpm:{process.Key}:%" })).Select(x => $"{x.Scope}={x.Value}");
            var expectedCounters = years.OrderBy(y => y.Key).Select(y => $"bpm:{process.Key}:{y.Key}={y.Value}");
            if (!counters.SequenceEqual(expectedCounters))
                problems.Add($"the counters of {process.First().Number}'s process: {string.Join(", ", counters)}; {string.Join(", ", expectedCounters)} expected");
        }
        foreach (var (number, text) in await db.Query<(string, string)>("""
            select i.number, n.title || ' ' || coalesce(n.body, '') from core.notifications n join bpm.instances i on n.link = '/instances/' || i.id::text
            union all
            select i.number, n.title || ' ' || coalesce(n.body, '') from core.notifications n
            join bpm.tasks t on n.link = '/tasks/' || t.id::text join bpm.instances i on i.id = t.instance_id
            """))
            foreach (Match m in Regex.Matches(text, @"\b[A-Z]+-\d{4}-\d{4}\b"))
                if (m.Value != number) problems.Add($"a notification about {number} names {m.Value}: «{text}»");
        // the record a case made carries the case's number (RecordStore.NumberFor), renumbered with it: in the list, its search
        // text (every word of the number) and a notification about the record
        foreach (var (number, record, searched) in await db.Query<(string, string?, bool)>("""
            select i.number, r.number, coalesce(tsvector_to_array(core.fa_tsv(i.number)) <@ tsvector_to_array(r.search), false)
            from bpm.instances i join forms.records r on r.id = i.record_id order by i.number
            """))
        {
            if (record != number) problems.Add($"the record of {number} is numbered {record ?? "none"}");
            else if (!searched) problems.Add($"the search text of the record of {number} does not hold its number");
        }
        foreach (var (number, text) in await db.Query<(string, string)>("""
            select i.number, n.title || ' ' || coalesce(n.body, '') from core.notifications n
            join bpm.instances i on i.record_id is not null and n.link like '/forms/%/records/' || i.record_id::text || '%'
            """))
            foreach (Match m in Regex.Matches(text, @"\b[A-Z]+-\d{4}-\d{4}\b"))
                if (m.Value != number) problems.Add($"a notification about the record of {number} names {m.Value}: «{text}»");
        return problems;
    }

    /// <summary>docs/DEMO_FA.md of the checkout the tests run from.</summary>
    private static string Guide()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "docs", "DEMO_FA.md") is var path && File.Exists(path)) return File.ReadAllText(path);
        throw new FileNotFoundException("docs/DEMO_FA.md not found above " + AppContext.BaseDirectory);
    }

    private static JsonArray Rows(JsonNode run, string report)
    {
        var widget = run["widgets"]!.AsArray().Single(w => w!["report"]?["title"]?.GetValue<string>() == report)!;
        Assert.True(widget["ok"]?.GetValue<bool>() == true, widget.ToJsonString());
        return widget["output"]!["result"]!["rows"]!.AsArray();
    }
}
