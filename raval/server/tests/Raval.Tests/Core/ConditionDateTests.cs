using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Conditions;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// Dates in conditions: Jalali dates (Latin or Persian digits) as people type them in the condition builder's text boxes,
/// decision-table cells and row filters, against the ISO dates and instants fields store. ۱۴۰۴/۰۷/۰۱ is 2025-09-23; its
/// Tehran day runs from 2025-09-22T20:30Z to 2025-09-23T20:30Z.
/// </summary>
public class ConditionDateTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly ConditionContext Ctx = new() { UserId = Guid.NewGuid() };

    private static JsonNode Leaf(string field, string op, JsonNode? value) => new JsonObject { ["field"] = field, ["op"] = op, ["value"] = value };

    private static DateTime Utc(string iso) => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    /// <summary>The rows a condition selects in SQL, numbered from 0.</summary>
    private async Task<List<int>> SqlMatches(JsonNode cond, Func<string, (string Sql, FieldKind Kind)?> resolve, string from, object rows, ConditionContext? ctx = null)
    {
        var args = new DynamicParameters();
        var where = new ConditionSql(resolve, ctx ?? Ctx, args).Compile(cond);
        args.Add("rows", rows);
        await using var c = await db.Db.OpenAsync();
        return (await c.QueryAsync<int>($"select (n - 1)::int {from} where {where} order by 1", args)).ToList();
    }

    // ------------------------------------------------------------------------------- Latin-digit Jalali dates

    /// <summary>1404/07/01 with Latin digits (as RQL, the timer field and the docs write dates) is the Jalali day, not the
    /// Gregorian year 1404: .NET's parser accepts yyyy/MM/dd, so it must not see a Jalali year first.</summary>
    [Theory]
    [InlineData("1404/07/01", "2025-09-22T20:30:00Z")]
    [InlineData("1404-07-01", "2025-09-22T20:30:00Z")]
    [InlineData("1404/7/1", "2025-09-22T20:30:00Z")]
    [InlineData("۱۴۰۴/۰۷/۰۱", "2025-09-22T20:30:00Z")]
    [InlineData(" 1404/07/01 ", "2025-09-22T20:30:00Z")]
    [InlineData("1404/07/01 08:30", "2025-09-23T05:00:00Z")]
    [InlineData("2025-09-23", "2025-09-22T20:30:00Z")]
    [InlineData("2025-09-23T05:00:00Z", "2025-09-23T05:00:00Z")]
    public void AJalaliYearIsReadAsJalali(string text, string utc)
    {
        var d = ConditionEvaluator.DateLiteral(JsonValue.Create(text))?.Start;
        Assert.True(d == Utc(utc), $"DateLiteral(\"{text}\") = {d:O}, expected {utc}");
    }

    /// <summary>No date literal of the language, though .NET's parser reads some of them (2025/10/02, 10/2/2025, Oct 2,
    /// 2025): a stored date neither equals nor orders against them, in memory and in SQL (ConditionConsumerTests).</summary>
    [Theory]
    [InlineData("1404/13/01")]
    [InlineData("1404/07/32")]
    [InlineData("1404/12/30")]
    [InlineData("1404/07")]
    [InlineData("1500")]
    [InlineData("1404")]
    [InlineData("2025/10/02")]
    [InlineData("10/2/2025")]
    [InlineData("2025-10-2")]
    [InlineData("Oct 2, 2025")]
    [InlineData("2025-02-30")]
    [InlineData("2025-09-23T24:00:00Z")]
    [InlineData("2025-09-23T12:00:00UTC")]
    [InlineData("1404-07-01T00:00:00Z")]
    public void TextThatIsNoDateLiteralIsNoDate(string text) => Assert.Null(ConditionEvaluator.DateLiteral(JsonValue.Create(text)));

    /// <summary>The days web/src/lib/conditions.ts (jalaliDate) accepts and refuses too.</summary>
    [Fact]
    public void AJalaliDayRunsFromTehranMidnightToTheNext()
    {
        Assert.Equal(new ConditionDate(Utc("2025-09-22T20:30:00Z"), Utc("2025-09-23T20:30:00Z")), ConditionEvaluator.JalaliDate("1404/07/01"));
        Assert.Equal(new ConditionDate(Utc("2025-09-23T12:00:00Z"), null), ConditionEvaluator.JalaliDate("۱۴۰۴/۰۷/۰۱ ۱۵:۳۰"));
        Assert.NotNull(ConditionEvaluator.JalaliDate("1403/12/30"));
        Assert.Null(ConditionEvaluator.JalaliDate("1404/12/30"));
        Assert.Null(ConditionEvaluator.JalaliDate("1404/07/31"));
        Assert.Null(ConditionEvaluator.JalaliDate("1404/07/01 24:00"));
        Assert.Null(ConditionEvaluator.JalaliDate("2025/09/23"));
    }

    /// <summary>A record row filter or a records/report filter on a date field (ConditionSql, Date kind) with 1404/07/01
    /// selected every record: the bound literal was 1404-07-01 of the Gregorian calendar.</summary>
    [DbFact]
    public async Task ASqlDateFilterWithALatinDigitJalaliDate()
    {
        var f = new FieldDef { Key = "due", Type = "date", Label = "سررسید" };
        JsonObject[] records = [new() { ["due"] = "2025-08-01" }, new() { ["due"] = "2025-10-15" }];
        var cond = Leaf("due", "gte", "1404/07/01");
        var sql = await SqlMatches(cond, k => k == "due" ? RecordSecurity.FieldSql(f, "t.data") : null,
            "from unnest(@rows::jsonb[]) with ordinality as t(data, n)", records.Select(r => r.ToJsonString()).ToArray());
        Assert.Equal([1], sql);
        Assert.Equal([1], Memory(records, cond, (r, k) => r[k]?.DeepClone()));
    }

    // ------------------------------------------------------------------------------- Jalali literals against stored dates

    private const string Mehr1 = "۱۴۰۴/۰۷/۰۱";

    /// <summary>Instants around the Tehran day ۱۴۰۴/۰۷/۰۱ (2025-09-22T20:30Z … 2025-09-23T20:30Z).</summary>
    private static readonly DateTime[] Instants =
    [
        Utc("2025-08-01T06:30:00Z"),   // 0: ۱۴۰۴/۰۵/۱۰
        Utc("2025-09-22T20:29:59Z"),   // 1: the last second of ۱۴۰۴/۰۶/۳۱
        Utc("2025-09-22T20:30:00Z"),   // 2: ۱۴۰۴/۰۷/۰۱ 00:00
        Utc("2025-09-23T12:00:00Z"),   // 3: ۱۴۰۴/۰۷/۰۱ 15:30
        Utc("2025-09-23T20:30:00Z"),   // 4: ۱۴۰۴/۰۷/۰۲ 00:00
        Utc("2025-10-15T06:30:00Z"),   // 5: ۱۴۰۴/۰۷/۲۳
    ];

    /// <summary>Dates as date fields store them around 2025-09-23 (= ۱۴۰۴/۰۷/۰۱).</summary>
    private static readonly string[] Days = ["2025-08-01", "2025-09-22", "2025-09-23", "2025-09-24", "2025-10-15"];

    /// <summary>A condition, the instants (indexes of <see cref="Instants"/>) and the dates (of <see cref="Days"/>) it selects:
    /// a Jalali day is the whole Tehran day, whichever way it is written.</summary>
    public static TheoryData<string, int[], int[]> DayCases() => new()
    {
        { $$"""{"field":"f","op":"gt","value":"{{Mehr1}}"}""", [4, 5], [3, 4] },
        { $$"""{"field":"f","op":"gte","value":"{{Mehr1}}"}""", [2, 3, 4, 5], [2, 3, 4] },
        { $$"""{"field":"f","op":"lt","value":"{{Mehr1}}"}""", [0, 1], [0, 1] },
        { $$"""{"field":"f","op":"lte","value":"{{Mehr1}}"}""", [0, 1, 2, 3], [0, 1, 2] },
        { $$"""{"field":"f","op":"eq","value":"{{Mehr1}}"}""", [2, 3], [2] },
        { $$"""{"field":"f","op":"ne","value":"{{Mehr1}}"}""", [0, 1, 4, 5], [0, 1, 3, 4] },
        { """{"field":"f","op":"lte","value":"1404/07/01"}""", [0, 1, 2, 3], [0, 1, 2] },
        { """{"field":"f","op":"gt","value":"1404-7-1"}""", [4, 5], [3, 4] },
        { """{"field":"f","op":"between","value":["1404/06/31","1404/07/01"]}""", [1, 2, 3], [1, 2] },
        { """{"field":"f","op":"in","value":["1404/05/10","1404/07/01"]}""", [0, 2, 3], [0, 2] },
        { """{"field":"f","op":"nin","value":["1404/05/10","1404/07/01"]}""", [1, 4, 5], [1, 3, 4] },
        { """{"not":{"field":"f","op":"eq","value":"1404/07/01"}}""", [0, 1, 4, 5], [0, 1, 3, 4] },
        // a Tehran time is an instant
        { """{"field":"f","op":"gte","value":"1404/07/01 15:30"}""", [3, 4, 5], [3, 4] },
        { """{"field":"f","op":"lt","value":"۱۴۰۴/۰۷/۰۱ ۱۵:۳۰"}""", [0, 1, 2], [0, 1, 2] },
        // ISO literals keep their instants (a date alone is its Tehran midnight, as a time without a zone is Tehran time)
        { """{"field":"f","op":"gte","value":"2025-09-23"}""", [2, 3, 4, 5], [2, 3, 4] },
        { """{"field":"f","op":"lt","value":"2025-09-23T00:00"}""", [0, 1], [0, 1] },
        { """{"field":"f","op":"lte","value":"2025-09-23T12:00:00Z"}""", [0, 1, 2, 3], [0, 1, 2] },
    };

    private static List<int> Memory<T>(IEnumerable<T> rows, JsonNode? cond, Func<T, string, JsonNode?> field, ConditionContext? ctx = null) =>
        rows.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(cond, k => field(x.r, k), ctx ?? Ctx)).Select(x => x.i).ToList();

    private static JsonNode? Rename(string json, string field) => JsonNode.Parse(json.Replace("\"field\":\"f\"", $"\"field\":\"{field}\""));

    /// <summary>A process permission's row filter on «تاریخ آغاز»: one case (ProcessEngine.RowGrant, memory: view, monitor,
    /// manage, reassign) and the list (ProcessQueries, SQL) select the same cases.</summary>
    [DbTheory]
    [MemberData(nameof(DayCases))]
    public async Task ProcessInstanceRowFilterOnStartedAt(string json, int[] instants, int[] days)
    {
        _ = days;
        var cond = Rename(json, "startedAt");
        var rows = Instants.Select(t => new Raval.Modules.Bpm.Engine.InstanceRow { StartedAt = t }).ToList();
        var memory = Memory(rows, cond, Raval.Modules.Bpm.Engine.ProcessEngine.InstanceField);
        var sql = await SqlMatches(cond!, k => Raval.Modules.Bpm.Api.ProcessQueries.InstanceColumn("i", k),
            "from unnest(@rows::timestamptz[]) with ordinality as i(started_at, n)", Instants);
        Assert.True(memory.SequenceEqual(instants) && sql.SequenceEqual(instants),
            $"{json}: one case (memory) [{string.Join(",", memory)}], the list (SQL) [{string.Join(",", sql)}], expected [{string.Join(",", instants)}]");
    }

    /// <summary>A library permission's row filter on «تاریخ ایجاد»: DocAccess.Allows (memory: edit, delete, approve, export
    /// of one document) and the read scope (SQL: lists, search, RAG) select the same documents.</summary>
    [DbTheory]
    [MemberData(nameof(DayCases))]
    public async Task DocumentRowFilterOnCreatedAt(string json, int[] instants, int[] days)
    {
        _ = days;
        var cond = Rename(json, "createdAt");
        var rows = Instants.Select(t => new Raval.Modules.Documents.DocumentRow { CreatedAt = t }).ToList();
        var memory = Memory(rows, cond, Raval.Modules.Documents.DocAccess.FieldValue);
        var settings = new Raval.Modules.Documents.LibrarySettings();
        var sql = await SqlMatches(cond!, k => Raval.Modules.Documents.DocAccess.Field(k, settings),
            "from unnest(@rows::timestamptz[]) with ordinality as d(created_at, n)", Instants);
        Assert.True(memory.SequenceEqual(instants) && sql.SequenceEqual(instants),
            $"{json}: Allows (memory) [{string.Join(",", memory)}], the read scope (SQL) [{string.Join(",", sql)}], expected [{string.Join(",", instants)}]");
    }

    /// <summary>Automation on a «تاریخ و ساعت» field: an event-triggered run (RuleContext: NormalizeCondition, then memory)
    /// and a scheduled rule (Scheduler: NormalizeCondition, then ConditionSql over RecordSecurity.FieldSql).</summary>
    [DbTheory]
    [MemberData(nameof(DayCases))]
    public async Task AutomationConditionOnADatetimeField(string json, int[] instants, int[] days)
    {
        _ = days;
        var f = new FieldDef { Key = "meetAt", Type = "datetime", Label = "زمان جلسه" };
        var cond = Raval.Modules.Automation.Services.FormsBridge.NormalizeCondition(Rename(json, "meetAt"), k => k == "meetAt" ? f : null)!;
        // datetime values as FormValidator stores them
        var records = Instants.Select(t => new JsonObject { ["meetAt"] = t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) }).ToList();
        var memory = Memory(records, cond, (r, k) => Raval.Modules.Automation.Services.FormsBridge.ConditionValue(f, r[k]));
        var sql = await SqlMatches(cond, k => k == "meetAt" ? RecordSecurity.FieldSql(f, "t.data") : null,
            "from unnest(@rows::jsonb[]) with ordinality as t(data, n)", records.Select(r => r.ToJsonString()).ToArray());
        Assert.True(memory.SequenceEqual(instants) && sql.SequenceEqual(instants),
            $"{json}: event run (memory) [{string.Join(",", memory)}], schedule (SQL) [{string.Join(",", sql)}], expected [{string.Join(",", instants)}]");
    }

    /// <summary>A «تاریخ» field (a date alone): the Jalali day is that date, in memory and in SQL, whether or not the
    /// condition was normalised (records lists and automation turn Jalali into ISO dates first; row filters do not).</summary>
    [DbTheory]
    [MemberData(nameof(DayCases))]
    public async Task ADateFieldIsTheJalaliDay(string json, int[] instants, int[] days)
    {
        _ = instants;
        var f = new FieldDef { Key = "due", Type = "date", Label = "سررسید" };
        var records = Days.Select(d => new JsonObject { ["due"] = d }).ToList();
        // the normalisers turn a Jalali day into the ISO date and leave a Jalali time the instant it is
        var schema = ParsedSchema.Parse(new JsonObject { ["components"] = new JsonArray(new JsonObject { ["key"] = "due", ["type"] = "date", ["label"] = "سررسید" }) });
        var conditions = new[]
        {
            Rename(json, "due"), Raval.Modules.Automation.Services.FormsBridge.NormalizeCondition(Rename(json, "due"), k => k == "due" ? f : null),
            RecordSecurity.NormalizeCondition(Rename(json, "due"), schema),
        };
        foreach (var cond in conditions)
        {
            var memory = Memory(records, cond, (r, k) => r[k]?.DeepClone());
            var sql = await SqlMatches(cond!, k => k == "due" ? RecordSecurity.FieldSql(f, "t.data") : null,
                "from unnest(@rows::jsonb[]) with ordinality as t(data, n)", records.Select(r => r.ToJsonString()).ToArray());
            Assert.True(memory.SequenceEqual(days) && sql.SequenceEqual(days),
                $"{cond!.ToJsonString()}: memory [{string.Join(",", memory)}], SQL [{string.Join(",", sql)}], expected [{string.Join(",", days)}]");
        }
    }

    /// <summary>A case variable holding a date (a date field of the start form): SQL reads variables as jsonb
    /// (ProcessQueries.InstanceColumn), memory as the stored value — text holding an ISO date compares as that date.</summary>
    [DbTheory]
    [MemberData(nameof(DayCases))]
    public async Task ACaseVariableHoldingADate(string json, int[] instants, int[] days)
    {
        _ = instants;
        var cond = Rename(json, "dueDate");
        var rows = Days.Select(d => new Raval.Modules.Bpm.Engine.InstanceRow { Variables = new JsonObject { ["dueDate"] = d } }).ToList();
        var memory = Memory(rows, cond, Raval.Modules.Bpm.Engine.ProcessEngine.InstanceField);
        var sql = await SqlMatches(cond!, k => Raval.Modules.Bpm.Api.ProcessQueries.InstanceColumn("i", k),
            "from unnest(@rows::jsonb[]) with ordinality as i(variables, n)", rows.Select(r => r.Variables.ToJsonString()).ToArray());
        Assert.True(memory.SequenceEqual(days) && sql.SequenceEqual(days),
            $"{json}: one case (memory) [{string.Join(",", memory)}], the list (SQL) [{string.Join(",", sql)}], expected [{string.Join(",", days)}]");
    }

    /// <summary>Text that is no stored date stays text against a date literal (round 3: «1404/7/5» or «10/2/2025» in a text
    /// field order as text), and so does an ISO-looking text with a Jalali year; memory and SQL agree on them.</summary>
    [DbFact]
    public async Task TextThatIsNoStoredDateComparesAsText()
    {
        string[] texts = ["1404/7/5", "10/2/2025", "1404-07-05", "۱۴۰۴/۰۷/۰۵", "2025-13-45", "شعبه", "", "2025-09-23"];
        string[] conditions =
        [
            """{"field":"t","op":"lt","value":"1404/07/15"}""", """{"field":"t","op":"gte","value":"1404/07/01"}""",
            """{"field":"t","op":"eq","value":"1404/07/05"}""", """{"field":"t","op":"in","value":["1404/07/05","شعبه"]}""",
            """{"field":"t","op":"ne","value":"2025-09-23"}""", """{"field":"t","op":"between","value":["1404/07/01","2025-09-30"]}""",
        ];
        var records = texts.Select(x => new JsonObject { ["t"] = x }).ToList();
        foreach (var json in conditions)
        {
            var cond = JsonNode.Parse(json)!;
            var memory = Memory(records, cond, (r, k) => r[k]?.DeepClone());
            var sql = await SqlMatches(cond, k => k == "t" ? (ConditionSql.JsonField("t.data", k, FieldKind.Text), FieldKind.Text) : null,
                "from unnest(@rows::jsonb[]) with ordinality as t(data, n)", records.Select(r => r.ToJsonString()).ToArray());
            Assert.True(memory.SequenceEqual(sql), $"{json}: memory [{string.Join(",", memory)}] vs SQL [{string.Join(",", sql)}]");
        }
        // «1404/7/5» in a text field is text: before «1404/07/15» as text ('7' > '0'), not as a date
        Assert.False(ConditionEvaluator.Evaluate(JsonNode.Parse(conditions[0]), _ => JsonValue.Create("1404/7/5"), Ctx));
        // the ISO date of 1404/07/01 in a text field is that day
        Assert.True(ConditionEvaluator.Evaluate(JsonNode.Parse("""{"field":"t","op":"eq","value":"1404/07/01"}"""), _ => JsonValue.Create("2025-09-23"), Ctx));
    }

    // ------------------------------------------------------------------------------- memory-only users

    /// <summary>A gateway condition from the process designer (EngineRun: memory), where a date field is a plain text box.</summary>
    [Fact]
    public void GatewayConditionOnADateField()
    {
        bool Flow(string op, string value, string due) =>
            ConditionEvaluator.Evaluate(Leaf("dueDate", op, value), k => k == "dueDate" ? JsonValue.Create(due) : null, Ctx);
        Assert.True(Flow("lt", Mehr1, "2025-08-01"), "the 'before 1404/07/01' flow must be taken");
        Assert.False(Flow("gte", Mehr1, "2025-08-01"), "the 'on or after 1404/07/01' flow must not be taken");
        Assert.True(Flow("lte", Mehr1, "2025-09-23"), "1404/07/01 itself is on or before 1404/07/01");
        Assert.False(Flow("gt", Mehr1, "2025-09-23"), "1404/07/01 itself is not after 1404/07/01");
        Assert.True(Flow("eq", "1404/07/01", "2025-09-23"), "2025-09-23 is 1404/07/01");
        Assert.True(ConditionEvaluator.Evaluate(Leaf("dueDate", "between", new JsonArray("1404/07/01", "1404/07/30")), _ => JsonValue.Create("2025-10-22"), Ctx),
            "2025-10-22 is 1404/07/30, the last day of the range");
    }

    /// <summary>The decision-table cells the DMN docs show, written in Jalali (تاریخ(...) is date(...)).</summary>
    [Fact]
    public void DecisionTableDateTestsInJalali()
    {
        bool Cell(string test, string input) => Raval.Modules.Bpm.Dmn.UnaryTests.Matches(test, JsonValue.Create(input));
        Assert.False(Cell($">= تاریخ(\"{Mehr1}\")", "2025-08-01"), "2025-08-01 is not on or after 1404/07/01");
        Assert.True(Cell($"< تاریخ(\"{Mehr1}\")", "2025-08-01"), "2025-08-01 is before 1404/07/01");
        Assert.True(Cell($"<= date(\"1404/07/01\")", "2025-09-23"), "1404/07/01 is on or before itself");
        Assert.True(Cell("[تاریخ(\"۱۴۰۴/۰۱/۰۱\")..تاریخ(\"۱۴۰۴/۱۲/۲۹\")]", "2025-06-01"), "2025-06-01 is in the year 1404");
        Assert.True(Cell("[date(\"1404/01/01\")..date(\"1404/12/29\")]", "2026-03-20"), "2026-03-20 is 1404/12/29, the range's last day");
        Assert.False(Cell("[date(\"1404/01/01\")..date(\"1404/12/29\")]", "2026-03-21"), "2026-03-21 is 1405/01/01");
        Assert.True(Cell("date(\"1404/07/01\")", "2025-09-23"), "a date alone matches its day");
        Assert.True(Cell("date(\"1404/07/01\"), date(\"1404/07/02\")", "2025-09-24T10:00:00Z"), "a list of days holds an instant of the second one");
    }

    /// <summary>An ABAC condition of a role assignment (AccessService: memory only) with a validity written in Jalali.</summary>
    [Fact]
    public void AbacValidityWrittenInJalali()
    {
        bool On(string op, string value, string nowUtc) =>
            ConditionEvaluator.Evaluate(Leaf("env.today", op, value), _ => null, new ConditionContext { UserId = Guid.NewGuid(), NowUtc = Utc(nowUtc) });
        Assert.False(On("gte", Mehr1, "2025-08-01T06:30:00Z"), "the grant must not apply before 1404/07/01");
        Assert.True(On("gte", Mehr1, "2025-09-22T21:00:00Z"), "it applies from the first minute of 1404/07/01 in Tehran");
        Assert.True(On("lte", "1404/06/31", "2025-09-22T20:00:00Z"), "valid until 1404/06/31: still on its last evening");
        Assert.False(On("lte", "1404/06/31", "2025-09-22T21:00:00Z"), "valid until 1404/06/31: not on 1404/07/01");
        Assert.True(On("lt", "۱۴۰۵/۰۱/۰۱", "2026-03-20T19:00:00Z"), "before Nowruz 1405");
    }

    /// <summary>A Date column with "in" / "nin" was compiled as timestamptz = any(text[]), which PostgreSQL refuses; it
    /// compares each value now, as the evaluator does.</summary>
    [DbFact]
    public async Task InAndNinOnADateColumn()
    {
        foreach (var (json, expected) in new[]
                 {
                     ("""{"field":"startedAt","op":"in","value":["2025-09-23T12:00:00Z","2025-10-15T06:30:00Z"]}""", new[] { 3, 5 }),
                     ("""{"field":"startedAt","op":"nin","value":["2025-09-23T12:00:00Z","1404/05/10"]}""", new[] { 1, 2, 4, 5 }),
                     ("""{"field":"startedAt","op":"in","value":[]}""", Array.Empty<int>()),
                 })
        {
            var cond = JsonNode.Parse(json)!;
            var rows = Instants.Select(t => new Raval.Modules.Bpm.Engine.InstanceRow { StartedAt = t }).ToList();
            var memory = Memory(rows, cond, Raval.Modules.Bpm.Engine.ProcessEngine.InstanceField);
            var sql = await SqlMatches(cond, k => Raval.Modules.Bpm.Api.ProcessQueries.InstanceColumn("i", k),
                "from unnest(@rows::timestamptz[]) with ordinality as i(started_at, n)", Instants);
            Assert.True(memory.SequenceEqual(expected) && sql.SequenceEqual(expected),
                $"{json}: memory [{string.Join(",", memory)}], SQL [{string.Join(",", sql)}], expected [{string.Join(",", expected)}]");
        }
    }
}
