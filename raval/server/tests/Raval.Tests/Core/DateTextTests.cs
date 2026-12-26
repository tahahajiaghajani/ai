using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Conditions;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;
using Raval.Tests.Infrastructure;
using Periods = Raval.Modules.Reports.Periods;

namespace Raval.Tests.Core;

/// <summary>
/// date-text-cases.json: dates and times written as text — with "Z" or an offset the instant they name, without one Tehran's
/// wall clock (a date alone its Tehran midnight) — one reading for the server (<see cref="TehranClock.TryParseInstant"/>),
/// SQL (core.try_timestamptz, core.cond_date) and the browser (web/src/lib/jalali.ts parseInstant, expr.ts).
/// </summary>
internal static class DateTextCases
{
    private static readonly Lazy<JsonObject> File = new(() => JsonNode.Parse(System.IO.File.ReadAllText(Locate()))!.AsObject());

    private static string Locate([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "date-text-cases.json");
        if (System.IO.File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Core", "date-text-cases.json");
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && System.IO.File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("date-text-cases.json not found");
    }

    /// <summary>Each text and the instant (kind Utc, to the millisecond) it names.</summary>
    public static IReadOnlyList<(string Text, DateTime At)> Instants =>
        File.Value["instants"]!.AsArray().Select(t => (t!["text"]!.GetValue<string>(), TehranCases.Utc(t["at"]!.GetValue<string>()))).ToList();

    public static IReadOnlyList<string> NotInstants => File.Value["notInstants"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();

    public static IReadOnlyList<(string Expression, JsonNode Result)> Expressions =>
        File.Value["expressions"]!.AsArray().Select(t => (t!["expression"]!.GetValue<string>(), t["result"]!.DeepClone())).ToList();

    /// <summary>An instant to the millisecond, as the browser keeps it.</summary>
    public static DateTime Ms(DateTime utc) => new(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

    public static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The Tehran day (yyyy-MM-dd) of an instant.</summary>
    public static string Day(DateTime utc) => Jalali.ToTehran(utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The expression cases evaluated on the server: "" where the result is as expected, else what differs.</summary>
    public static List<string> WrongExpressions()
    {
        var engine = new ExpressionEngine();
        var vars = new Dictionary<string, JsonNode?>();
        var wrong = new List<string>();
        foreach (var (expression, expected) in Expressions)
        {
            var got = engine.Evaluate(expression, vars);
            var same = expected.GetValueKind() == System.Text.Json.JsonValueKind.Number
                ? got is JsonValue n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number
                  && double.Parse(n.ToJsonString(), CultureInfo.InvariantCulture) == expected.GetValue<double>()
                : got is JsonValue s && s.GetValueKind() == System.Text.Json.JsonValueKind.String && s.GetValue<string>() == expected.GetValue<string>();
            if (!same) wrong.Add($"{expression}: {got?.ToJsonString() ?? "null"}, the cases {expected.ToJsonString()}");
        }
        return wrong;
    }
}

public class DateTextTests
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    [Fact]
    public void TheServerReadsTheCasesTexts()
    {
        var wrong = new List<string>();
        foreach (var (text, at) in DateTextCases.Instants)
        {
            if (!TehranClock.TryParseInstant(text, out var got)) wrong.Add($"\"{text}\": no instant, the cases {at:O}");
            else if (DateTextCases.Ms(got) != at || got.Kind != DateTimeKind.Utc) wrong.Add($"\"{text}\": {got:O} ({got.Kind}), the cases {at:O}");
        }
        foreach (var text in DateTextCases.NotInstants)
            if (TehranClock.TryParseInstant(text, out var got)) wrong.Add($"\"{text}\": {got:O}, the cases no instant");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Timers (BPMN dates), report periods and Excel cells read the texts as the cases say.</summary>
    [Fact]
    public void TimersAndReportPeriodsReadTheTextsAsTheCases()
    {
        var wrong = new List<string>();
        foreach (var (text, at) in DateTextCases.Instants)
        {
            if (!TimerSpec.TryParseDate(text, out var timer) || DateTextCases.Ms(timer) != at) wrong.Add($"timer \"{text}\": {timer:O}, the cases {at:O}");
            if (!Periods.TryParseInstant(text, out var period, out _) || DateTextCases.Ms(period) != at) wrong.Add($"period \"{text}\": {period:O}, the cases {at:O}");
        }
        foreach (var text in DateTextCases.NotInstants)
        {
            if (TimerSpec.TryParseDate(text, out var timer)) wrong.Add($"timer \"{text}\": {timer:O}, the cases no instant");
            if (Periods.TryParseInstant(text, out var period, out _)) wrong.Add($"period \"{text}\": {period:O}, the cases no instant");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>A form's «تاریخ و ساعت» keeps the instant the text names — "2026-03-21T00:00" is Tehran's midnight, the
    /// same instant as the date 2026-03-21 — and a «تاریخ» the Tehran day it falls on; the records' titles, search text and
    /// Excel cells (ValueText) show that Tehran time.</summary>
    [Fact]
    public void FormsKeepTheInstantAndTheTehranDay()
    {
        FieldDef F(string type) => new() { Type = type, Key = "k", Label = "k" };
        var wrong = new List<string>();
        foreach (var (text, at) in DateTextCases.Instants)
        {
            var s = text.Trim();
            var isoDate = FormValidator.IsIsoDate(s);
            if (!isoDate && !s.Contains('T')) continue; // forms take "yyyy-mm-ddThh:mm…" (JalaliDateInput's), not other spellings
            if (!isoDate && !FormValidator.IsIsoDateTime(s)) wrong.Add($"\"{text}\" is no ISO date and time");
            var datetime = ValueNormalizer.Normalize(F("datetime"), text)?.GetValue<string>();
            if (datetime != DateTextCases.Iso(at)) wrong.Add($"datetime \"{text}\": {datetime}, the cases {DateTextCases.Iso(at)}");
            var date = ValueNormalizer.Normalize(F("date"), text)?.GetValue<string>();
            var day = isoDate ? s : DateTextCases.Day(at);
            if (date != day) wrong.Add($"date \"{text}\": {date}, the cases {day}");
            if (!isoDate)
            {
                var shown = ValueText.Display(F("datetime"), JsonValue.Create(text));
                if (shown != Jalali.Format(at, withTime: true)) wrong.Add($"shown \"{text}\": {shown}, the cases {Jalali.Format(at, withTime: true)}");
            }
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Equal("2026-03-20T20:30:00.000Z", ValueNormalizer.Normalize(F("datetime"), "2026-03-21T00:00")!.GetValue<string>());
        Assert.Equal("2026-03-20", ValueNormalizer.Normalize(F("date"), "2026-03-20T22:00")!.GetValue<string>());
        Assert.Equal("2026-03-21", ValueNormalizer.Normalize(F("date"), "2026-03-20T22:00:00Z")!.GetValue<string>());
        Assert.Equal("1405/01/01 08:15", ValueText.Display(F("datetime"), JsonValue.Create("2026-03-21T08:15")));
    }

    /// <summary>A library's «تاریخ» and «تاریخ و ساعت» columns read the texts as the cases say.</summary>
    [Fact]
    public void DocumentColumnsReadTheTextsAsTheCases()
    {
        var wrong = new List<string>();
        foreach (var (text, at) in DateTextCases.Instants)
        {
            var (date, datetime) = Document(text);
            if (date != DateTextCases.Day(at)) wrong.Add($"date \"{text}\": {date}, the cases {DateTextCases.Day(at)}");
            if (datetime is null || DateTextCases.Ms(DateTime.Parse(datetime, Invariant, DateTimeStyles.RoundtripKind)) != at)
                wrong.Add($"datetime \"{text}\": {datetime}, the cases {at:O}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Equal(("2026-03-21", "2026-03-20T20:30:00.0000000Z"), Document("۱۴۰۵/۰۱/۰۱"));
    }

    internal static (string? Date, string? DateTime) Document(string text)
    {
        var settings = new LibrarySettings
        {
            Columns = [new ColumnDef { Key = "d", Label = "d", Type = "date" }, new ColumnDef { Key = "t", Label = "t", Type = "datetime" }],
        };
        var m = DocumentService.ValidateMetadata(settings, new JsonObject { ["d"] = text, ["t"] = text }, requireAll: false);
        return (m["d"]?.GetValue<string>(), m["t"]?.GetValue<string>());
    }

    /// <summary>addDays, diffDays and jalali on Tehran's wall clock, as the cases say — web/src/lib/expr.ts gives the same.</summary>
    [Fact]
    public void ExpressionsReadTehransWallClock()
    {
        var wrong = DateTextCases.WrongExpressions();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }
}

/// <summary>The machine's own zone changes no reading: .NET converts a text with an offset to the machine's zone when asked
/// for a DateTime (DateTimeStyles.None), which put a library's «تاریخ» on the machine's day.</summary>
[Collection(SystemZones.Name)]
public class DateTextSystemZoneTests
{
    [Theory]
    [InlineData("America/Los_Angeles")]
    [InlineData("Pacific/Kiritimati")]
    [InlineData("Asia/Kabul")]
    public void TheMachinesZoneChangesNoReading(string zone)
    {
        if (OperatingSystem.IsWindows()) return; // TZ is how Unix names the machine's zone
        var tz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
            Assert.Equal(zone, TimeZoneInfo.Local.Id); // the simulation holds
            var wrong = new List<string>();
            foreach (var (text, at) in DateTextCases.Instants)
            {
                if (!TehranClock.TryParseInstant(text, out var got) || DateTextCases.Ms(got) != at) wrong.Add($"\"{text}\": {got:O}, the cases {at:O}");
                var (date, _) = DateTextTests.Document(text);
                if (date != DateTextCases.Day(at)) wrong.Add($"document date \"{text}\": {date}, the cases {DateTextCases.Day(at)}");
            }
            wrong.AddRange(DateTextCases.WrongExpressions());
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
            Assert.Equal("2026-03-21", DateTextTests.Document("2026-03-21T08:00+03:30").Date);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", tz);
            TimeZoneInfo.ClearCachedData();
        }
    }
}

/// <summary>
/// SQL reads the texts as the cases say whatever the session's TimeZone (UTC on the bundled cluster): core.try_timestamptz —
/// rpt.ts of reports, the days of record lists, calendars and timelines (RecordQuery), date filters (RecordSecurity.FieldSql)
/// — and core.cond_date, which conditions read text holding a date with, as the server's ConditionEvaluator.StoredDate.
/// </summary>
public class DateTextSqlTests(TestDb fx) : IClassFixture<TestDb>
{
    private static readonly Regex ReportText = new(@"^[1-9][0-9]{3}-[0-9]{2}-[0-9]{2}(?:$|[T ][0-9]{2}:[0-9]{2})", RegexOptions.CultureInvariant);

    private static DateTime? Ms(DateTime? x) => x is { } v ? DateTextCases.Ms(v) : null;

    [DbFact]
    public async Task SqlReadsTheCasesTextsInEverySessionZone()
    {
        var instants = DateTextCases.Instants;
        var texts = instants.Select(x => x.Text).Concat(DateTextCases.NotInstants).ToArray();
        var wrong = new List<string>();
        await using var c = await fx.Db.OpenAsync();
        try
        {
            foreach (var zone in new[] { "UTC", "Asia/Tehran", "America/Los_Angeles", "Pacific/Kiritimati", "Asia/Kabul" })
            {
                await c.ExecuteAsync($"set timezone = '{zone}'");
                var rows = (await c.QueryAsync<(string T, DateTime? Try, DateTime? Report, DateTime? Cond)>(
                    "select t, core.try_timestamptz(t), rpt.ts(t), core.cond_date(t) from unnest(@t::text[]) with ordinality u(t, i) order by i",
                    new { t = texts })).ToList();
                for (var i = 0; i < texts.Length; i++)
                {
                    var (text, tried, report, cond) = rows[i];
                    DateTime? at = i < instants.Count ? instants[i].At : null;
                    if (Ms(tried) != at) wrong.Add($"{zone}: core.try_timestamptz('{text}') = {tried:O}, the cases {at:O}");
                    var reported = ReportText.IsMatch(text) ? at : null;
                    if (Ms(report) != reported) wrong.Add($"{zone}: rpt.ts('{text}') = {report:O}, the cases {reported:O}");
                    // a stored date by the conditions' grammar (no white space around it), to the microsecond as the server reads it
                    var stored = ConditionEvaluator.StoredDate(JsonValue.Create(text));
                    if (cond != stored) wrong.Add($"{zone}: core.cond_date('{text}') = {cond:O}, the server {stored:O}");
                    var storedAt = text == text.Trim() ? at : null;
                    if (Ms(stored) != storedAt) wrong.Add($"StoredDate('{text}') = {stored:O}, the cases {storedAt:O}");
                }
            }
        }
        finally
        {
            await c.ExecuteAsync("reset timezone");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} readings:\n" + string.Join("\n", wrong.Take(40)));
    }

    /// <summary>A record list's day of a «تاریخ و ساعت» value (RecordQuery: core.tehran_time of core.try_timestamptz) and a
    /// date filter on a «تاریخ» field (RecordSecurity.FieldSql) read Tehran time in a session whose zone is UTC:
    /// 2026-03-20T22:00 is the day 1404/12/29, the date 2026-03-21 starts at 2026-03-20T20:30Z.</summary>
    [DbFact]
    public async Task ListDaysAndDateFiltersReadTehranTime()
    {
        var at = RecordSecurity.FieldSql(new FieldDef { Key = "at", Type = "datetime", Label = "at" }, "r.data").Sql;
        var due = RecordSecurity.FieldSql(new FieldDef { Key = "due", Type = "date", Label = "due" }, "r.data").Sql;
        await using var c = await fx.Db.OpenAsync();
        try
        {
            await c.ExecuteAsync("set timezone = 'UTC'");
            var (day, jalali, start) = await c.QuerySingleAsync<(DateTime Day, string Jalali, DateTime Start)>(
                $"select core.tehran_time({at})::date, core.jalali_date({at}), {due} " +
                """from (select '{"at":"2026-03-20T22:00","due":"2026-03-21"}'::jsonb data) r""");
            Assert.Equal(new DateTime(2026, 3, 20), day);
            Assert.Equal("1404-12-29", jalali);
            Assert.Equal(new DateTime(2026, 3, 20, 20, 30, 0, DateTimeKind.Utc), start);
        }
        finally
        {
            await c.ExecuteAsync("reset timezone");
        }
    }
}
