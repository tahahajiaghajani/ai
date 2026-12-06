using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Conditions;
using Raval.Modules.Automation.Services;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;
using SystemDatasets = Raval.Modules.Reports.SystemDatasets;

namespace Raval.Tests.Core;

/// <summary>
/// The condition language through each consumer's own projections — not the generic text column the shared cases use:
/// one case in memory (ProcessEngine.InstanceField) against the case lists and reports over cases in SQL
/// (ProcessQueries.InstanceColumn, SystemDatasets.InstanceRowFilter); automation's runs (FormsBridge.ConditionValue)
/// against record lists, row filters and schedules (RecordSecurity.FieldSql); a document's decisions (DocAccess.FieldValue)
/// against its read scope (DocAccess.Field). Each picks the records the language means, in memory and in SQL alike (round
/// 6's reviews found each of these apart, or failing in PostgreSQL).
/// </summary>
public class ConditionConsumerTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly Guid Unit = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static readonly ConditionContext Ctx = new()
    {
        UserId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        OrgUnitId = Unit,
        UnitPaths = new Dictionary<Guid, Guid[]> { [Unit] = [Unit] },
        Attributes = new JsonObject { ["branch"] = "0123" },
        NowUtc = new DateTime(2025, 10, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private const string Variables = "from unnest(@rows::jsonb[]) with ordinality as i(variables, n)";
    private const string Data = "from unnest(@rows::jsonb[]) with ordinality as t(data, n)";

    /// <summary>Which rows of <paramref name="from"/> (numbered n from 1) a condition selects in SQL; an SQL error is an answer too.</summary>
    private async Task<string> Sql(Func<DynamicParameters, string> compile, string from, object rows)
    {
        var args = new DynamicParameters();
        var where = compile(args);
        args.Add("rows", rows);
        try
        {
            await using var conn = await db.Db.OpenAsync();
            var selected = await conn.QueryAsync<int>($"select (n - 1)::int {from} where {where} order by 1", args);
            return "[" + string.Join(",", selected) + "]";
        }
        catch (PostgresException e) { return $"error {e.SqlState}: {e.MessageText}"; }
    }

    private static string Memory<T>(IReadOnlyList<T> rows, JsonNode condition, Func<T, string, JsonNode?> field, ConditionContext? ctx = null) =>
        "[" + string.Join(",", rows.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(condition, n => field(x.r, n), ctx ?? Ctx)).Select(x => x.i)) + "]";

    private static string Of(params int[] matches) => "[" + string.Join(",", matches) + "]";

    private static string All(int count, params int[] except) => Of(Enumerable.Range(0, count).Except(except).ToArray());

    /// <summary>
    /// A section of condition-cases.json the browser's evaluator runs as well (web/src/lib/conditions.test.ts): its records,
    /// its cases and the person they run for — <c>context.orgUnitId</c> as their unit (its tree is the unit alone),
    /// <c>context.attributes</c> as their attributes, <c>now</c> as the time.
    /// </summary>
    private static (ConditionContext Ctx, JsonObject[] Records, (JsonNode Condition, string Expected)[] Cases) Shared(string name)
    {
        var set = ConditionTests.RowCases.Value[name]!.AsObject();
        var person = set["context"] as JsonObject;
        var unit = person?["orgUnitId"] is { } id ? Guid.Parse(id.GetValue<string>()) : Unit;
        var ctx = new ConditionContext
        {
            UserId = Ctx.UserId,
            OrgUnitId = unit,
            UnitPaths = new Dictionary<Guid, Guid[]> { [unit] = [unit] },
            Attributes = person?["attributes"]?.DeepClone().AsObject() ?? [],
            NowUtc = set["now"] is { } now
                ? DateTime.Parse(now.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal)
                : Ctx.NowUtc,
        };
        var records = set["records"]!.AsArray().Select(r => r!.DeepClone().AsObject()).ToArray();
        var cases = set["cases"]!.AsArray()
            .Select(c => (c!["condition"]!.DeepClone(), Of(c["matches"]!.AsArray().Select(m => m!.GetValue<int>()).ToArray())))
            .ToArray();
        return (ctx, records, cases);
    }

    /// <summary>
    /// A case variable is compared by its JSON type in the case lists and in reports over cases as in one case: a number as
    /// a number (also where the rule never names a number), a list as the values it holds, an object as a row, a yes/no as
    /// its text, a text as text — before, the lists read every variable as its text, or as a number wherever the rule named
    /// a number somewhere (NumericFields), so the list and the case decided apart. The cases are condition-cases.json's
    /// "values", which the browser's evaluator runs too.
    /// </summary>
    [DbFact]
    public async Task ACaseVariableComparesByItsJsonTypeInTheCaseLists()
    {
        var (ctx, variables, cases) = Shared("values");
        var rows = variables.Select(v => new InstanceRow { Variables = v }).ToList();
        var json = variables.Select(v => v.ToJsonString()).ToArray();
        var problems = new List<string>();
        foreach (var (c, expected) in cases)
        {
            var oneCase = Memory(rows, c, ProcessEngine.InstanceField, ctx);
            var lists = await Sql(args => new ConditionSql(k => ProcessQueries.InstanceColumn("i", k), ctx, args).Compile(c), Variables, json);
            var reports = await Sql(args => SystemDatasets.InstanceRowFilter(c, ctx, args, "p").Compile(c), Variables, json);
            if (oneCase != expected || lists != expected || reports != expected)
                problems.Add($"{c.ToJsonString(Readable)}: one case (memory) {oneCase}, case lists (SQL) {lists}, reports {reports}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>A case variable holding a JSON number (a start form's number field) against text — a literal, a person's
    /// attribute: as a number in the case lists as in one case («0123» is 123, «1,500,000» is 1500000); text against text
    /// stays text.</summary>
    [DbFact]
    public async Task ANumberVariableAgainstTextIsANumberInTheCaseLists()
    {
        JsonObject[] variables =
        [
            new() { ["branch"] = 123, ["amount"] = 1500000 },
            new() { ["branch"] = "0123", ["amount"] = "1500000" },
            new() { ["branch"] = 124, ["amount"] = 7 },
        ];
        (string Json, string Expected)[] cases =
        [
            ("""{"field":"branch","op":"eq","ref":"user.attributes.branch"}""", Of(0, 1)),
            ("""{"field":"branch","op":"ne","ref":"user.attributes.branch"}""", Of(2)),
            ("""{"field":"branch","op":"eq","value":"0123"}""", Of(0, 1)),
            ("""{"field":"amount","op":"eq","value":"1,500,000"}""", Of(0)),
            ("""{"field":"amount","op":"nin","value":["1,500,000"]}""", Of(1, 2)),
            ("""{"field":"amount","op":"gt","value":"1,000,000"}""", Of(0, 1)),
        ];
        var rows = variables.Select(v => new InstanceRow { Variables = v }).ToList();
        var json = variables.Select(v => v.ToJsonString()).ToArray();
        var problems = new List<string>();
        foreach (var (text, expected) in cases)
        {
            var c = JsonNode.Parse(text)!;
            var oneCase = Memory(rows, c, ProcessEngine.InstanceField);
            var lists = await Sql(args => SystemDatasets.InstanceRowFilter(c, Ctx, args, "p").Compile(c), Variables, json);
            if (oneCase != expected || lists != expected) problems.Add($"{c.ToJsonString(Readable)}: one case (memory) {oneCase}, case lists (SQL) {lists}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// withinLastDays and olderThanDays ask a stored date (ConditionEvaluator.StoredDate) of a case variable, a form's text or
    /// calc field and a date field: other text, a number, a list or nothing is no date, and a day count that is no number
    /// selects nothing. The case lists, record lists, row filters and schedules failed in PostgreSQL on them (42883: text or
    /// numeric against timestamptz) while one case and a rule's run answered.
    /// </summary>
    [DbFact]
    public async Task DateOperatorsAskStoredDatesOnly()
    {
        JsonNode?[] values =
        [
            "2025-09-28",                       // 0: three days before Ctx.NowUtc
            "2025-08-22",                       // 1: forty days before
            "1404/07/01",                       // 2: Jalali text is no stored date
            5,                                  // 3
            new JsonArray("2025-09-23"),        // 4
            null,                               // 5
            "2025-09-23T08:00:00+03:30",        // 6
            "abc",                              // 7
        ];
        (string Op, JsonNode? Days, string Expected)[] cases =
        [
            ("withinLastDays", 30, Of(0, 6)),
            ("olderThanDays", "30", Of(1)),
            ("withinLastDays", "۳۰", Of(0, 6)),
            ("withinLastDays", "abc", Of()),
            ("olderThanDays", "abc", Of()),
            ("withinLastDays", JsonNode.Parse("1e400"), Of(0, 1, 6)),
            ("olderThanDays", -5, Of(0, 1, 6)),
        ];
        var note = new FieldDef { Key = "note", Type = "text", Label = "تاریخ نامه" };
        var calc = new FieldDef { Key = "calc", Type = "calc", Label = "محاسبه" };
        var records = values.Select(v => new JsonObject { ["v"] = v?.DeepClone(), ["note"] = v?.DeepClone(), ["calc"] = v?.DeepClone() }).ToArray();
        var cases1 = records.Select(r => new InstanceRow { Variables = new JsonObject { ["v"] = r["v"]?.DeepClone() } }).ToList();
        var json = records.Select(r => r.ToJsonString()).ToArray();
        var problems = new List<string>();
        foreach (var (op, days, expected) in cases)
        {
            foreach (var negated in new[] { false, true })
            {
                JsonNode leaf = new JsonObject { ["field"] = "v", ["op"] = op, ["value"] = days?.DeepClone() };
                var want = negated ? All(values.Length, JsonNode.Parse(expected)!.AsArray().Select(x => x!.GetValue<int>()).ToArray()) : expected;
                JsonNode Cond(string field)
                {
                    var c = leaf.DeepClone();
                    c["field"] = field;
                    return negated ? new JsonObject { ["not"] = c } : c;
                }
                var oneCase = Memory(cases1, Cond("v"), ProcessEngine.InstanceField);
                var lists = await Sql(args => SystemDatasets.InstanceRowFilter(Cond("v"), Ctx, args, "p").Compile(Cond("v")), Variables,
                    cases1.Select(r => r.Variables.ToJsonString()).ToArray());
                if (oneCase != want || lists != want) problems.Add($"{Cond("v").ToJsonString(Readable)}: one case {oneCase}, case lists {lists}, expected {want}");
                foreach (var f in new[] { note, calc })
                {
                    var run = Memory(records, Cond(f.Key), (r, k) => k == f.Key ? FormsBridge.ConditionValue(f, r[k]) : null);
                    var list = await Sql(args => new ConditionSql(k => k == f.Key ? RecordSecurity.FieldSql(f, "t.data") : null, Ctx, args).Compile(Cond(f.Key)), Data, json);
                    if (run != want || list != want) problems.Add($"{Cond(f.Key).ToJsonString(Readable)} ({f.Type}): rule run {run}, records list {list}, expected {want}");
                }
            }
        }
        // a date field holds dates only
        var due = new FieldDef { Key = "due", Type = "date", Label = "سررسید" };
        JsonObject[] dated = [new() { ["due"] = "2025-09-28" }, new() { ["due"] = "2025-08-22" }, new()];
        foreach (var (op, days, expected) in new[] { ("withinLastDays", (JsonNode?)30, Of(0)), ("olderThanDays", 30, Of(1)), ("olderThanDays", "abc", Of()) })
        {
            JsonNode c = new JsonObject { ["field"] = "due", ["op"] = op, ["value"] = days?.DeepClone() };
            var run = Memory(dated, c, (r, k) => k == "due" ? FormsBridge.ConditionValue(due, r[k]) : null);
            var list = await Sql(args => new ConditionSql(k => k == "due" ? RecordSecurity.FieldSql(due, "t.data") : null, Ctx, args).Compile(c), Data,
                dated.Select(r => r.ToJsonString()).ToArray());
            if (run != expected || list != expected) problems.Add($"{c.ToJsonString(Readable)} (date): rule run {run}, records list {list}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// A date column — a document's creation, a case's start, a form's date and date-time fields — against text that is no
    /// date literal of the language, though .NET's lenient parser read some of it (2025/10/02, 10/2/2025, Oct 2, 2025) and
    /// the SQL side bound it as that date while memory compared the ISO text with it: no date is before, after or on it, so
    /// only ne and nin hold. A Jalali year the day parser rejects (1404/12/30 — 1404 is no leap year —, 1404/07, 1404) is no
    /// Gregorian year either. Date literals still work (the controls).
    /// </summary>
    [DbFact]
    public async Task ADateColumnAgainstTextThatIsNoDateLiteral()
    {
        DateTime[] instants = [new(2025, 9, 23, 8, 0, 0, DateTimeKind.Utc), new(2025, 10, 15, 8, 0, 0, DateTimeKind.Utc), new(2026, 1, 5, 8, 0, 0, DateTimeKind.Utc)];
        var docs = instants.Select(t => new DocumentRow { CreatedAt = t }).ToList();
        var started = instants.Select(t => new InstanceRow { StartedAt = t }).ToList();
        var settings = new LibrarySettings();
        var due = new FieldDef { Key = "due", Type = "date", Label = "سررسید" };
        var at = new FieldDef { Key = "at", Type = "datetime", Label = "زمان" };
        FieldDef? Field(string k) => k == "due" ? due : k == "at" ? at : null;
        var schema = ParsedSchema.Parse(new JsonObject
        {
            ["components"] = new JsonArray(
                new JsonObject { ["key"] = "due", ["type"] = "date", ["label"] = "سررسید" },
                new JsonObject { ["key"] = "at", ["type"] = "datetime", ["label"] = "زمان" }),
        });
        var records = instants.Select(t => new JsonObject
        {
            ["due"] = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["at"] = t.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        }).ToArray();
        var json = records.Select(r => r.ToJsonString()).ToArray();

        var cases = new List<(JsonNode Condition, string Expected)>();
        foreach (var literal in new[] { "2025/10/02", "10/2/2025", "2025-10-2", "Oct 2, 2025", "1404/12/30", "1404/07", "1404", "1404/13/01", "2025-02-30", "2025-10-02T24:00:00Z" })
        {
            foreach (var op in new[] { "lt", "gte", "eq" }) cases.Add((new JsonObject { ["field"] = "f", ["op"] = op, ["value"] = literal }, Of()));
            cases.Add((new JsonObject { ["field"] = "f", ["op"] = "ne", ["value"] = literal }, Of(0, 1, 2)));
            cases.Add((new JsonObject { ["field"] = "f", ["op"] = "in", ["value"] = new JsonArray(literal) }, Of()));
            cases.Add((new JsonObject { ["field"] = "f", ["op"] = "nin", ["value"] = new JsonArray(literal) }, Of(0, 1, 2)));
            cases.Add((new JsonObject { ["field"] = "f", ["op"] = "between", ["value"] = new JsonArray(literal, "1405/01/01") }, Of()));
        }
        cases.Add((JsonNode.Parse("""{"field":"f","op":"lt","value":"2025-10-02"}""")!, Of(0)));
        cases.Add((JsonNode.Parse("""{"field":"f","op":"lt","value":"1404/07/10"}""")!, Of(0)));
        cases.Add((JsonNode.Parse("""{"field":"f","op":"gte","value":"۱۴۰۴/۰۷/۱۰"}""")!, Of(1, 2)));
        cases.Add((JsonNode.Parse("""{"field":"f","op":"lte","value":"1404/10/15"}""")!, Of(0, 1, 2)));
        cases.Add((JsonNode.Parse("""{"field":"f","op":"eq","value":"1404/07/01"}""")!, Of(0)));

        var problems = new List<string>();
        foreach (var (condition, expected) in cases)
        {
            JsonNode On(string field) { var c = condition.DeepClone(); c["field"] = field; return c; }
            var allows = Memory(docs, On("createdAt"), DocAccess.FieldValue);
            var scope = await Sql(args => new ConditionSql(k => DocAccess.Field(k, settings), Ctx, args).Compile(On("createdAt")),
                "from unnest(@rows::timestamptz[]) with ordinality as d(created_at, n)", instants);
            var oneCase = Memory(started, On("startedAt"), ProcessEngine.InstanceField);
            var lists = await Sql(args => new ConditionSql(k => ProcessQueries.InstanceColumn("i", k), Ctx, args).Compile(On("startedAt")),
                "from unnest(@rows::timestamptz[]) with ordinality as i(started_at, n)", instants);
            if (allows != expected || scope != expected || oneCase != expected || lists != expected)
                problems.Add($"{condition.ToJsonString(Readable)}: document Allows {allows}, read scope {scope}; one case {oneCase}, case lists {lists}; expected {expected}");
            foreach (var key in new[] { "due", "at" })
            {
                // as written (row filters), and as the records lists and automation normalise it
                foreach (var rule in new[] { On(key), FormsBridge.NormalizeCondition(On(key), Field)!, RecordSecurity.NormalizeCondition(On(key), schema)! })
                {
                    var run = Memory(records, rule, (r, k) => Field(k) is { } f ? FormsBridge.ConditionValue(f, r[k]) : null);
                    var list = await Sql(args => new ConditionSql(k => Field(k) is { } f ? RecordSecurity.FieldSql(f, "t.data") : null, Ctx, args).Compile(rule), Data, json);
                    if (run != expected || list != expected) problems.Add($"{rule.ToJsonString(Readable)} ({Field(key)!.Type}): rule run {run}, records list {list}, expected {expected}");
                }
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// A yes/no column — a library's checkbox column, a form's checkbox — compares as its text, true or false, as the
    /// evaluator reads JSON true and false: «بله», 1 or «۱» are neither (the builder offers yes and no for such a field). SQL
    /// bound every literal other than "true" as false (eq «بله» selected the unchecked rows) and refused in/nin (boolean =
    /// any(text[])).
    /// </summary>
    [DbFact]
    public async Task AYesNoColumnComparesAsItsText()
    {
        var settings = new LibrarySettings { Columns = [new ColumnDef { Key = "urgent", Label = "فوری", Type = "checkbox" }] };
        var check = new FieldDef { Key = "urgent", Type = "checkbox", Label = "فوری" };
        JsonObject[] metadata = [new() { ["urgent"] = true }, new() { ["urgent"] = false }, new()];
        var docs = metadata.Select(m => new DocumentRow { Metadata = (JsonObject)m.DeepClone() }).ToList();
        var json = metadata.Select(m => m.ToJsonString()).ToArray();
        var cases = new List<(string Json, string Expected)>();
        foreach (var (literal, matches) in new (string, int[])[]
                 {
                     ("true", [0]), ("\"true\"", [0]), ("\"True\"", [0]), ("\"TRUE\"", [0]), ("\"بله\"", []), ("1", []), ("\"1\"", []), ("\"۱\"", []),
                     ("false", [1]), ("\"false\"", [1]), ("\"خیر\"", []), ("0", []),
                 })
        {
            cases.Add(($$"""{"field":"urgent","op":"eq","value":{{literal}}}""", Of(matches)));
            cases.Add(($$"""{"field":"urgent","op":"ne","value":{{literal}}}""", All(3, matches)));
        }
        cases.Add(("""{"field":"urgent","op":"in","value":[true]}""", Of(0)));
        cases.Add(("""{"field":"urgent","op":"in","value":["true","false"]}""", Of(0, 1)));
        cases.Add(("""{"field":"urgent","op":"nin","value":[false]}""", Of(0, 2)));
        cases.Add(("""{"field":"urgent","op":"in","value":[true,""]}""", Of(0, 2)));
        cases.Add(("""{"field":"urgent","op":"nin","value":[true,""]}""", Of(1)));
        var problems = new List<string>();
        foreach (var (text, expected) in cases)
        {
            var c = JsonNode.Parse(text)!;
            var allows = Memory(docs, c, DocAccess.FieldValue);
            var scope = await Sql(args => new ConditionSql(k => DocAccess.Field(k, settings), Ctx, args).Compile(c),
                "from unnest(@rows::jsonb[]) with ordinality as d(metadata, n)", json);
            var run = Memory(metadata, c, (r, k) => k == "urgent" ? FormsBridge.ConditionValue(check, r[k]) : null);
            var list = await Sql(args => new ConditionSql(k => k == "urgent" ? RecordSecurity.FieldSql(check, "t.data") : null, Ctx, args).Compile(c), Data, json);
            if (allows != expected || scope != expected || run != expected || list != expected)
                problems.Add($"{text}: document Allows {allows}, read scope {scope}; rule run {run}, records list {list}; expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// A multi-select (a form's, a document's tags) holds values: «یکی از [محرمانه]» (in) selects the records holding it and
    /// «هیچ‌کدام از» (nin) the others — an allow row filter "none of [secret]" granted every record when an array equalled no
    /// single value. An array is no text either: startsWith and endsWith never hold for it (memory read its JSON text, SQL
    /// the text[]'s literal).
    /// </summary>
    [DbFact]
    public async Task AMultiSelectHoldsValues()
    {
        string[][] tags = [["secret"], ["x", "secret"], ["x"], []];
        var field = new FieldDef { Key = "tags", Type = "multiselect", Label = "برچسب‌ها" };
        var records = tags.Select(t => new JsonObject { ["tags"] = new JsonArray(t.Select(x => (JsonNode?)x).ToArray()) }).ToArray();
        var docs = tags.Select(t => new DocumentRow { Tags = t }).ToList();
        var settings = new LibrarySettings();
        (string Json, string Expected)[] cases =
        [
            ("""{"field":"tags","op":"in","value":["secret"]}""", Of(0, 1)),
            ("""{"field":"tags","op":"nin","value":["secret"]}""", Of(2, 3)),
            ("""{"field":"tags","op":"eq","value":"secret"}""", Of(0, 1)),
            ("""{"field":"tags","op":"ne","value":"secret"}""", Of(2, 3)),
            ("""{"field":"tags","op":"contains","value":"secret"}""", Of(0, 1)),
            ("""{"field":"tags","op":"in","value":["","x"]}""", Of(1, 2, 3)),
            ("""{"field":"tags","op":"nin","value":["","x"]}""", Of(0)),
            ("""{"field":"tags","op":"startsWith","value":"["}""", Of()),
            ("""{"field":"tags","op":"startsWith","value":"{"}""", Of()),
            ("""{"field":"tags","op":"endsWith","value":"\"]"}""", Of()),
            ("""{"field":"tags","op":"startsWith","value":"sec"}""", Of()),
            ("""{"field":"tags","op":"gt","value":"a"}""", Of()),
        ];
        var problems = new List<string>();
        foreach (var (text, expected) in cases)
        {
            var c = JsonNode.Parse(text)!;
            var run = Memory(records, c, (r, k) => k == "tags" ? FormsBridge.ConditionValue(field, r[k]) : null);
            var list = await Sql(args => new ConditionSql(k => k == "tags" ? RecordSecurity.FieldSql(field, "t.data") : null, Ctx, args).Compile(c), Data,
                records.Select(r => r.ToJsonString()).ToArray());
            var allows = Memory(docs, c, DocAccess.FieldValue);
            var scope = await Sql(args => new ConditionSql(k => DocAccess.Field(k, settings), Ctx, args).Compile(c),
                "from unnest(@rows::text[]) with ordinality as x(t, n) cross join lateral (select x.t::text[] as tags) d",
                tags.Select(t => "{" + string.Join(",", t.Select(s => "\"" + s + "\"")) + "}").ToArray());
            if (run != expected || list != expected || allows != expected || scope != expected)
                problems.Add($"{text}: rule run {run}, records list {list}; document Allows {allows}, read scope {scope}; expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Numbers are exact in memory as in PostgreSQL's numeric, beyond decimal's 28 digits: a 32-digit amount is
    /// not the one after it, 1e30 is a number, and text holding 30 digits equals that number.</summary>
    [DbFact]
    public async Task NumbersAreExact()
    {
        var amount = new FieldDef { Key = "amount", Type = "number", Label = "مبلغ" };
        var code = new FieldDef { Key = "code", Type = "text", Label = "شناسه" };
        FieldDef? Field(string k) => k switch { "amount" => amount, "code" => code, _ => null };
        JsonObject[] records =
        [
            new() { ["amount"] = 1500, ["code"] = "123456789012345678901234567890" },
            new() { ["amount"] = 2, ["code"] = "9" },
            new() { ["amount"] = JsonNode.Parse("12345678901234567890123456789012"), ["code"] = "abc" },
        ];
        (string Json, string Expected)[] cases =
        [
            ("""{"field":"amount","op":"lt","value":1e30}""", Of(0, 1)),
            ("""{"field":"amount","op":"ne","value":1e30}""", Of(0, 1, 2)),
            ("""{"field":"amount","op":"eq","value":12345678901234567890123456789012}""", Of(2)),
            ("""{"field":"amount","op":"eq","value":12345678901234567890123456789013}""", Of()),
            ("""{"field":"amount","op":"gt","value":12345678901234567890123456789011}""", Of(2)),
            ("""{"field":"amount","op":"in","value":[2, 12345678901234567890123456789012.000]}""", Of(1, 2)),
            ("""{"field":"amount","op":"lt","value":"1,500.5"}""", Of(0, 1)),
            // text holding a number orders as that number, other text as text («abc» after «5»)
            ("""{"field":"code","op":"gt","value":5}""", Of(0, 1, 2)),
            ("""{"field":"code","op":"eq","value":123456789012345678901234567890}""", Of(0)),
            ("""{"field":"code","op":"eq","value":123456789012345678901234567891}""", Of()),
        ];
        var json = records.Select(r => r.ToJsonString()).ToArray();
        var problems = new List<string>();
        foreach (var (text, expected) in cases)
        {
            var c = JsonNode.Parse(text)!;
            var run = Memory(records, c, (r, k) => Field(k) is { } f ? FormsBridge.ConditionValue(f, r[k]) : null);
            var list = await Sql(args => new ConditionSql(k => Field(k) is { } f ? RecordSecurity.FieldSql(f, "t.data") : null, Ctx, args).Compile(c), Data, json);
            if (run != expected || list != expected) problems.Add($"{text}: rule run {run}, records list {list}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Text holding a timestamp is a stored date by one grammar in memory and in SQL (core.cond_date) — a form's text field
    /// (automation's runs, the record lists) and a case variable (one case, the case lists): seven digits of a second are
    /// cut to microseconds on both sides (a value equals its own text), and «…UTC», «T24:00», a day the month lacks or an
    /// offset after a space are text. A byte-order mark is text, a next-line character (U+0085) white space. The cases are
    /// condition-cases.json's "timestamps", which the browser's evaluator runs too.
    /// </summary>
    [DbFact]
    public async Task TextHoldingATimestampIsAStoredDateByOneGrammar()
    {
        var (ctx, records, cases) = Shared("timestamps");
        var field = new FieldDef { Key = "note", Type = "text", Label = "یادداشت" };
        var instances = records.Select(r => new InstanceRow { Variables = r }).ToList();
        var json = records.Select(r => r.ToJsonString()).ToArray();
        var problems = new List<string>();
        foreach (var (c, expected) in cases)
        {
            var run = Memory(records, c, (r, k) => k == "note" ? FormsBridge.ConditionValue(field, r[k]) : null, ctx);
            var list = await Sql(args => new ConditionSql(k => k == "note" ? RecordSecurity.FieldSql(field, "t.data") : null, ctx, args).Compile(c), Data, json);
            var oneCase = Memory(instances, c, ProcessEngine.InstanceField, ctx);
            var lists = await Sql(args => new ConditionSql(k => ProcessQueries.InstanceColumn("i", k), ctx, args).Compile(c), Variables, json);
            if (run != expected || list != expected || oneCase != expected || lists != expected)
                problems.Add($"{c.ToJsonString(Readable)}: rule run {run}, records list {list}; one case {oneCase}, case lists {lists}; expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>Nothing orders against several values, so a comparison with a list never holds — a deny ordering against
    /// one would never deny: saving it is refused where it shows (a list as the value or an end of «بین», a ref that is
    /// always a list); a person's attribute holding a list is only known when evaluated.</summary>
    [Fact]
    public void OrderingAgainstSeveralValuesIsRefusedWhenSaved()
    {
        string[] refused =
        [
            """{"field":"amount","op":"gt","value":[1000]}""",
            """{"field":"amount","op":"lte","value":"[1000, 2000]"}""",
            """{"field":"amount","op":"between","value":[[1],2]}""",
            """{"all":[{"field":"amount","op":"lt","ref":"user.groups"}]}""",
            """{"not":{"field":"unit","op":"gte","ref":"user.orgUnitPath"}}""",
        ];
        foreach (var json in refused)
            Assert.True(Condition.Validate(JsonNode.Parse(json)).Count == 1, json);
        string[] accepted =
        [
            """{"field":"amount","op":"gt","value":1000}""",
            """{"field":"amount","op":"between","value":[1000, 2000]}""",
            """{"field":"amount","op":"lt","ref":"user.attributes.limit"}""",
            """{"field":"amount","op":"in","value":[1000, 2000]}""",
            """{"field":"tags","op":"eq","ref":"user.groups"}""",
            """{"field":"amount","op":"gt","value":[]}""",
        ];
        foreach (var json in accepted)
            Assert.True(Condition.Validate(JsonNode.Parse(json)).Count == 0, json);
    }
}
