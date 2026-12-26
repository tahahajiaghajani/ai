using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Conditions;
using Raval.Modules.Automation.Services;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

public class ConditionTests(TestDb db) : IClassFixture<TestDb>
{
    private static readonly ConditionContext Ctx = new() { UserId = Guid.Parse("11111111-1111-1111-1111-111111111111"), Attributes = new JsonObject { ["branch"] = "تهران" } };

    private static readonly JsonObject[] Rows =
    [
        new() { ["amount"] = 1500, ["city"] = "تهران", ["tags"] = new JsonArray("a", "b"), ["owner"] = "11111111-1111-1111-1111-111111111111" },
        new() { ["amount"] = "۲۰۰", ["city"] = "شيراز", ["tags"] = new JsonArray("c") },
        new() { ["amount"] = 50, ["city"] = "" },
        new() { ["city"] = "  " },
    ];

    public static TheoryData<string> Conditions() =>
    [
        """{"field":"amount","op":"gt","value":100}""",
        """{"field":"city","op":"eq","value":"شیراز"}""",
        """{"field":"city","op":"contains","value":"هر"}""",
        """{"field":"city","op":"empty"}""",
        """{"field":"city","op":"eq","ref":"user.attributes.branch"}""",
        """{"any":[{"field":"amount","op":"lt","value":100},{"field":"city","op":"startsWith","value":"ته"}]}""",
        """{"not":{"field":"amount","op":"between","value":[100,1000]}}""",
        """{"field":"city","op":"in","value":["تهران","مشهد"]}""",
        """{"field":"tags","op":"contains","value":"b"}""",
        """{"field":"owner","op":"isMe"}""",
        // a missing number differs from a value a number column cannot read
        """{"field":"amount","op":"ne","value":"abc"}""",
        // a blank value among the values: a missing number, an empty text or one of spaces is one of them
        """{"field":"amount","op":"in","value":["",5]}""",
        """{"field":"city","op":"nin","value":["","شیراز"]}""",
        // several values (an array) are no end of a range on either side
        """{"field":"amount","op":"lt","value":[1000]}""",
    ];

    [Theory]
    [MemberData(nameof(Conditions))]
    public void MemoryEvaluation(string json)
    {
        var c = JsonNode.Parse(json);
        foreach (var r in Rows) ConditionEvaluator.Evaluate(c, k => r[k], Ctx);
    }

    /// <summary>The SQL form selects exactly the rows the in-memory evaluator accepts.</summary>
    [DbTheory]
    [MemberData(nameof(Conditions))]
    public async Task SqlParity(string json)
    {
        var c = JsonNode.Parse(json);
        var expected = Rows.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(c, k => x.r[k], Ctx)).Select(x => x.i).ToList();
        var args = new DynamicParameters();
        var kinds = new Dictionary<string, FieldKind> { ["amount"] = FieldKind.Number, ["city"] = FieldKind.Text, ["tags"] = FieldKind.TextArray, ["owner"] = FieldKind.Text };
        var where = new ConditionSql(f => kinds.TryGetValue(f, out var k) ? (ConditionSql.JsonField("t.data", f, k), k) : null, Ctx, args).Compile(c);
        args.Add("rows", Rows.Select(r => r.ToJsonString()).ToArray());
        await using var conn = await db.Db.OpenAsync();
        var got = (await conn.QueryAsync<int>($"select (t.i - 1)::int from unnest(@rows::jsonb[]) with ordinality as t(data, i) where {where} order by 1", args)).ToList();
        Assert.Equal(expected, got);
    }

    /// <summary>Ordering on text (missing, empty and numeric-looking values, Persian letters) and "my unit and its
    /// sub-units" on a single unit column: lists (SQL) and single items (memory) give the same answer.</summary>
    [DbFact]
    public async Task SqlParityForOrderingAndUnitTrees()
    {
        await using var conn = await db.Db.OpenAsync();
        Guid region = Guid.CreateVersion7(), branch = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        var root = Raval.Core.Seed.Seeder.RootOrgUnit;
        await conn.ExecuteAsync("""
            insert into iam.org_units (id, parent_id, name, kind) values (@region, @root, 'منطقه', 'region');
            insert into iam.org_units (id, parent_id, name, kind) values (@branch, @region, 'شعبه', 'branch');
            insert into iam.org_units (id, parent_id, name, kind) values (@other, @root, 'دیگر', 'region');
            """, new { region, branch, other, root });
        var paths = (await conn.QueryAsync<(Guid Id, Guid[] Path)>("select id, path from iam.org_units")).ToDictionary(x => x.Id, x => x.Path);
        var ctx = new ConditionContext
        {
            UserId = Guid.NewGuid(), OrgUnitId = region, UnitPaths = paths,
            Attributes = new JsonObject { ["clearance"] = "9" },
        };
        JsonObject[] rows =
        [
            new() { ["level"] = "10", ["name"] = "پرونده", ["unit"] = branch.ToString() },   // a sub-unit of the person's region
            new() { ["level"] = "9", ["name"] = "تراز", ["unit"] = region.ToString() },
            new() { ["level"] = "", ["name"] = "", ["unit"] = other.ToString() },
            new() { ["name"] = "ب" },                                                       // no level, no unit
            new() { ["level"] = "۸", ["name"] = "الف", ["unit"] = root.ToString() },
        ];
        string[] conditions =
        [
            """{"field":"level","op":"lte","ref":"user.attributes.clearance"}""",
            """{"field":"level","op":"lt","value":"9"}""",
            """{"field":"level","op":"gte","value":"9"}""",
            """{"field":"level","op":"gt","value":""}""",
            """{"field":"name","op":"lt","value":"ت"}""",
            """{"field":"name","op":"gte","value":"پ"}""",
            """{"field":"level","op":"between","value":["8","9"]}""",
            """{"field":"unit","op":"inMyUnitTree"}""",
            """{"not":{"field":"unit","op":"inMyUnitTree"}}""",
        ];
        foreach (var json in conditions)
        {
            var c = JsonNode.Parse(json);
            var expected = rows.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(c, k => x.r[k]?.DeepClone(), ctx)).Select(x => x.i).ToList();
            var args = new DynamicParameters();
            var where = new ConditionSql(f => f is "level" or "name" or "unit" ? (ConditionSql.JsonField("t.data", f, FieldKind.Text), FieldKind.Text) : null, ctx, args).Compile(c);
            args.Add("rows", rows.Select(r => r.ToJsonString()).ToArray());
            var got = (await conn.QueryAsync<int>($"select (t.i - 1)::int from unnest(@rows::jsonb[]) with ordinality as t(data, i) where {where} order by 1", args)).ToList();
            Assert.True(expected.SequenceEqual(got), $"{json}: memory [{string.Join(",", expected)}] vs SQL [{string.Join(",", got)}]");
        }
        // the cases the report names, spelled out
        Assert.True(ConditionEvaluator.Evaluate(JsonNode.Parse("""{"field":"unit","op":"inMyUnitTree"}"""), k => rows[0][k]?.DeepClone(), ctx));
        Assert.False(ConditionEvaluator.Evaluate(JsonNode.Parse("""{"field":"level","op":"lte","ref":"user.attributes.clearance"}"""), k => rows[3][k]?.DeepClone(), ctx));
        Assert.False(ConditionEvaluator.Evaluate(JsonNode.Parse("""{"field":"level","op":"lte","ref":"user.attributes.clearance"}"""), k => rows[0][k]?.DeepClone(), ctx));
    }

    // ------------------------------------------------------------------ arrays and a grid's rows (condition-cases.json)

    /// <summary>condition-cases.json, which the browser's evaluator runs too (web/src/lib/conditions.test.ts).</summary>
    internal static readonly Lazy<JsonObject> RowCases = new(() => JsonNode.Parse(File.ReadAllText(LocateCases()))!.AsObject());

    private static string LocateCases([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "condition-cases.json");
        if (File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Core", "condition-cases.json");
            if (File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("condition-cases.json not found");
    }

    private static readonly FieldDef Grid = new()
    {
        Type = "grid", Key = "items", Label = "اقلام",
        Components =
        [
            new FieldDef { Type = "text", Key = "title", Label = "شرح" }, new FieldDef { Type = "number", Key = "price", Label = "مبلغ" },
            new FieldDef { Type = "date", Key = "due", Label = "سررسید" },
        ],
    };

    private static readonly FieldDef Tags = new() { Type = "multiselect", Key = "tags", Label = "برچسب‌ها" };

    /// <summary>Conditions in failure messages as they were written (Persian letters unescaped).</summary>
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The records of the cases as a form stores them: a row the file gives as its JSON text is the object it is.</summary>
    private static JsonObject[] CaseRecords() => RowCases.Value["records"]!.AsArray().Select(r =>
    {
        var record = r!.DeepClone().AsObject();
        if (record["items"] is JsonArray items)
            record["items"] = new JsonArray(items.Select(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String ? JsonNode.Parse(v.GetValue<string>()) : x?.DeepClone()).ToArray());
        return record;
    }).ToArray();

    /// <summary>Which records a condition selects in SQL, each record under <paramref name="column"/>; an SQL error is an answer too.</summary>
    private Task<string> SelectInSql(JsonNode condition, JsonObject[] records, Func<string, (string Sql, FieldKind Kind)?> resolve, string column,
        ConditionContext? ctx = null) =>
        SelectInSql(condition, resolve, $"from unnest(@rows::jsonb[]) with ordinality as t({column}, n)", records.Select(r => r.ToJsonString()).ToArray(), ctx);

    /// <summary>Which rows of <paramref name="from"/> (numbered n from 1) a condition selects in SQL; an SQL error is an answer too.</summary>
    private async Task<string> SelectInSql(JsonNode condition, Func<string, (string Sql, FieldKind Kind)?> resolve, string from, object rows,
        ConditionContext? ctx = null)
    {
        var args = new DynamicParameters();
        var where = new ConditionSql(resolve, ctx ?? Ctx, args).Compile(condition);
        args.Add("rows", rows);
        try
        {
            await using var conn = await db.Db.OpenAsync();
            var selected = await conn.QueryAsync<int>($"select (n - 1)::int {from} where {where} order by 1", args);
            return "[" + string.Join(",", selected) + "]";
        }
        catch (PostgresException e) { return $"error {e.SqlState}: {e.MessageText}"; }
    }

    /// <summary>
    /// Arrays and a grid's rows under every operator, the cases of condition-cases.json (the browser's evaluator runs them in
    /// web/src/lib/conditions.test.ts). Automation's runs read a grid in memory as FormsBridge projects it (each row's compact
    /// JSON, Persian letters escaped), its schedules and the record lists in SQL as RecordSecurity reads it (each row's jsonb
    /// text): rows compare as JSON values whatever the order of their cells, their spacing or the form of their numbers,
    /// numbers exactly as jsonb compares them, and a row jsonb cannot hold is held by none; an array holds values (eq, in and
    /// contains ask whether it holds one, ne, nin and ncontains whether it holds none) and orders against and dates nothing.
    /// A process variable holding the same rows is read in memory as JSON
    /// (ProcessEngine.InstanceField) and in SQL as its jsonb (ProcessQueries.InstanceColumn): the cases that look for a row
    /// select the same records there. Nothing fails in SQL.
    /// </summary>
    [DbFact]
    public async Task ArraysAndGridRowsAgreeInMemoryAndInSql()
    {
        var records = CaseRecords();
        var problems = new List<string>();
        foreach (var c in RowCases.Value["cases"]!.AsArray())
        {
            var condition = c!["condition"]!;
            var expected = "[" + string.Join(",", c["matches"]!.AsArray().Select(x => x!.GetValue<int>())) + "]";
            var memory = "[" + string.Join(",", records.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(condition, k => k switch
            {
                "items" => FormsBridge.ConditionValue(Grid, x.r["items"]),
                "tags" => FormsBridge.ConditionValue(Tags, x.r["tags"]),
                _ => null,
            }, Ctx)).Select(x => x.i)) + "]";
            var sql = await SelectInSql(condition, records, f => f switch
            {
                "items" => RecordSecurity.FieldSql(Grid, "t.data"),
                "tags" => RecordSecurity.FieldSql(Tags, "t.data"),
                _ => null,
            }, "data");
            if (memory != expected || sql != expected)
                problems.Add($"{condition.ToJsonString(Readable)}: run (memory) {memory}, schedule (SQL) {sql}, expected {expected}");

            if (condition["field"]!.GetValue<string>() != "items" || condition["op"]!.GetValue<string>() is not ("contains" or "ncontains")
                || ConditionEvaluator.Row(condition["value"]) is null) continue;
            var oneCase = "[" + string.Join(",", records.Select((r, i) => (r, i))
                .Where(x => ConditionEvaluator.Evaluate(condition, n => ProcessEngine.InstanceField(new InstanceRow { Variables = x.r }, n), Ctx)).Select(x => x.i)) + "]";
            var caseLists = await SelectInSql(condition, records, n => ProcessQueries.InstanceColumn("t", n), "variables");
            if (oneCase != expected || caseLists != expected)
                problems.Add($"{condition.ToJsonString(Readable)} over a process variable: one case (memory) {oneCase}, case lists (SQL) {caseLists}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// A process's variable holding an array or another JSON value, or a text field holding the JSON text of an array
    /// (condition-cases.json "variables", which the browser runs too): memory reads the variable as JSON
    /// (ProcessEngine.InstanceField), the case lists as its jsonb (ProcessQueries.InstanceColumn, the Json kind), so a list
    /// holds values and a number is a number in both; a text field's records are the texts among them (memory and the record
    /// lists' text column alike). The JSON text of a non-empty array holds rows as an array does and is no single value — eq,
    /// in and ordering leave it out; other text compares as text.
    /// </summary>
    [DbFact]
    public async Task VariablesHoldingArraysAgreeInMemoryAndInSql()
    {
        var set = RowCases.Value["variables"]!;
        var records = set["records"]!.AsArray().Select(r => r!.DeepClone().AsObject()).ToArray();
        string InMemory(JsonNode condition, Func<JsonObject, string, JsonNode?> field) =>
            "[" + string.Join(",", records.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(condition, n => field(x.r, n), Ctx)).Select(x => x.i)) + "]";
        // a text field holds text: its records are those holding a text or nothing
        var texts = records.Select((r, i) => (r, i))
            .Where(x => x.r["items"] is null || x.r["items"] is JsonValue v && v.GetValueKind() == JsonValueKind.String).Select(x => x.i).ToHashSet();
        string Texts(string selected) => selected.StartsWith('[')
            ? "[" + string.Join(",", JsonNode.Parse(selected)!.AsArray().Select(x => x!.GetValue<int>()).Where(texts.Contains)) + "]"
            : selected;
        var problems = new List<string>();
        foreach (var c in set["cases"]!.AsArray())
        {
            var condition = c!["condition"]!;
            var expected = "[" + string.Join(",", c["matches"]!.AsArray().Select(x => x!.GetValue<int>())) + "]";
            var oneCase = InMemory(condition, (r, n) => ProcessEngine.InstanceField(new InstanceRow { Variables = r }, n));
            var caseLists = await SelectInSql(condition, records, n => ProcessQueries.InstanceColumn("t", n), "variables");
            var field = Texts(InMemory(condition, (r, n) => r[n]?.DeepClone()));
            var list = Texts(await SelectInSql(condition, records, f => (ConditionSql.JsonField("t.data", f, FieldKind.Text), FieldKind.Text), "data"));
            if (oneCase != expected || caseLists != expected || field != Texts(expected) || list != Texts(expected))
                problems.Add($"{condition.ToJsonString(Readable)}: one case {oneCase}, case lists {caseLists}, a text field in memory {field}, in SQL {list}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// «inCidr» (condition-cases.json "networks", which the browser runs too): a text holding an IP address in one of the
    /// networks given, both read by one grammar — Security.Networks in memory, core.cond_inet in SQL — for a process's
    /// variable (one case in memory, the case lists as its jsonb) and a form's text field (memory and SQL), with env.ip the
    /// request's address and the person's attributes as networks given by reference. A value that is no address — a number,
    /// a list, true, a network — is in no network, in memory as in SQL. Nothing fails in SQL.
    /// </summary>
    [DbFact]
    public async Task NetworksAgreeInMemoryAndInSql()
    {
        var set = RowCases.Value["networks"]!;
        var context = set["context"]!;
        var ctx = new ConditionContext { UserId = Ctx.UserId, Ip = context["ip"]!.GetValue<string>(), Attributes = context["attributes"]!.DeepClone().AsObject() };
        var records = set["records"]!.AsArray().Select(r => r!.DeepClone().AsObject()).ToArray();
        string InMemory(JsonNode condition, Func<JsonObject, string, JsonNode?> field) =>
            "[" + string.Join(",", records.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(condition, n => field(x.r, n), ctx)).Select(x => x.i)) + "]";
        // a text field holds text: its records are those holding a text or nothing
        var texts = records.Select((r, i) => (r, i))
            .Where(x => x.r["ip"] is null || x.r["ip"] is JsonValue v && v.GetValueKind() == JsonValueKind.String).Select(x => x.i).ToHashSet();
        string Texts(string selected) => selected.StartsWith('[')
            ? "[" + string.Join(",", JsonNode.Parse(selected)!.AsArray().Select(x => x!.GetValue<int>()).Where(texts.Contains)) + "]"
            : selected;
        var problems = new List<string>();
        foreach (var c in set["cases"]!.AsArray())
        {
            var condition = c!["condition"]!;
            var expected = "[" + string.Join(",", c["matches"]!.AsArray().Select(x => x!.GetValue<int>())) + "]";
            var oneCase = InMemory(condition, (r, n) => ProcessEngine.InstanceField(new InstanceRow { Variables = r }, n));
            var caseLists = await SelectInSql(condition, records, n => ProcessQueries.InstanceColumn("t", n), "variables", ctx);
            var field = Texts(InMemory(condition, (r, n) => r[n]?.DeepClone()));
            var list = Texts(await SelectInSql(condition, records, f => (ConditionSql.JsonField("t.data", f, FieldKind.Text), FieldKind.Text), "data", ctx));
            if (oneCase != expected || caseLists != expected || field != Texts(expected) || list != Texts(expected))
                problems.Add($"{condition.ToJsonString(Readable)}: one case {oneCase}, case lists {caseLists}, a text field in memory {field}, in SQL {list}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>A network «inCidr» is given is checked where a condition is saved: none, or one that names no network, is
    /// refused (a deny «outside these networks» would deny everyone); a reference is known only when evaluated.</summary>
    [Fact]
    public void NetworksGivenToInCidrAreChecked()
    {
        Assert.Empty(Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr","value":["10.20.0.0/16","۱۰.۳۰.۰.۰/۱۶","2001:db8::/32"]}""")));
        Assert.Empty(Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr","value":"10.20.0.5"}""")));
        Assert.Empty(Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr","ref":"user.attributes.office"}""")));
        Assert.Single(Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr","value":[]}""")));
        Assert.Single(Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr"}""")));
        var errors = Condition.Validate(JsonNode.Parse("""{"field":"env.ip","op":"inCidr","value":["10.20.0.0/16","branch",10]}"""));
        Assert.Equal(2, errors.Count);
        Assert.Contains("branch", errors[0]);
    }

    /// <summary>
    /// A date column against date literals, arrays and blanks (condition-cases.json "dates", which the browser runs too): a
    /// process's end — one case in memory (ProcessEngine.InstanceField: its ISO text), the case lists in SQL
    /// (ProcessQueries.InstanceColumn: timestamptz) — and an automation rule's «تاریخ و ساعت» field, after
    /// FormsBridge.NormalizeCondition: an event's run in memory (FormsBridge.ConditionValue) and a schedule in SQL
    /// (RecordSecurity.FieldSql). An array among the values equals no date and an empty one is a blank value.
    /// </summary>
    [DbFact]
    public async Task DateColumnsAgreeInMemoryAndInSql()
    {
        var set = RowCases.Value["dates"]!;
        var records = set["records"]!.AsArray().Select(r => r!.DeepClone().AsObject()).ToArray();
        var ended = records.Select(r => r["at"] is { } at
            ? DateTime.Parse(at.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal)
            : (DateTime?)null).ToArray();
        var meetAt = new FieldDef { Key = "at", Type = "datetime", Label = "زمان جلسه" };
        string Selected(IEnumerable<bool> rows) => "[" + string.Join(",", rows.Select((ok, i) => ok ? i : -1).Where(i => i >= 0)) + "]";
        var problems = new List<string>();
        foreach (var c in set["cases"]!.AsArray())
        {
            var condition = c!["condition"]!;
            var expected = "[" + string.Join(",", c["matches"]!.AsArray().Select(x => x!.GetValue<int>())) + "]";
            var onEnd = JsonNode.Parse(condition.ToJsonString().Replace("\"field\":\"at\"", "\"field\":\"endedAt\""))!;
            var oneCase = Selected(ended.Select(t => ConditionEvaluator.Evaluate(onEnd, n => ProcessEngine.InstanceField(new InstanceRow { EndedAt = t }, n), Ctx)));
            var caseLists = await SelectInSql(onEnd, n => ProcessQueries.InstanceColumn("i", n), "from unnest(@rows::timestamptz[]) with ordinality as i(ended_at, n)", ended);
            var rule = FormsBridge.NormalizeCondition(condition, k => k == "at" ? meetAt : null)!;
            var run = Selected(records.Select(r => ConditionEvaluator.Evaluate(rule, k => k == "at" ? FormsBridge.ConditionValue(meetAt, r["at"]) : null, Ctx)));
            var schedule = await SelectInSql(rule, records, k => k == "at" ? RecordSecurity.FieldSql(meetAt, "t.data") : null, "data");
            if (oneCase != expected || caseLists != expected || run != expected || schedule != expected)
                problems.Add($"{condition.ToJsonString(Readable)}: one case {oneCase}, case lists {caseLists}, a rule's run {run}, its schedule {schedule}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>A text that is the JSON of an array holds rows as the array does — spacing, order of cells, escaped letters
    /// and rows given as text alike — in memory and in SQL; other text, and JSON jsonb cannot hold, holds the row's text
    /// as any text does. A process's variable holding such a text is read the same way.</summary>
    [DbFact]
    public async Task TextHoldingTheJsonOfAnArrayHoldsRowsAsTheArrayDoes()
    {
        string[] notes =
        [
            """[{"price": 1, "title": "قلم"}]""",
            """[{"title":"قلم","price":1.0}]""",
            """{"title":"قلم","price":1}""",
            "قلم",
            """[{"title":"قلم","price":1}]""",
            """[{"title":"\u0000"}]""",
            """["{\"title\":\"قلم\",\"price\":1}"]""",
        ];
        var records = notes.Select(n => new JsonObject { ["note"] = n }).ToArray();
        var problems = new List<string>();
        foreach (var (op, expected) in new[] { ("contains", "[0,1,4,6]"), ("ncontains", "[2,3,5]") })
        {
            JsonNode condition = new JsonObject { ["field"] = "note", ["op"] = op, ["value"] = new JsonObject { ["title"] = "قلم", ["price"] = 1 } };
            var memory = "[" + string.Join(",", records.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(condition, k => x.r[k]?.DeepClone(), Ctx)).Select(x => x.i)) + "]";
            var sql = await SelectInSql(condition, records, f => f == "note" ? (ConditionSql.JsonField("t.data", f, FieldKind.Text), FieldKind.Text) : null, "data");
            var oneCase = "[" + string.Join(",", records.Select((r, i) => (r, i))
                .Where(x => ConditionEvaluator.Evaluate(condition, n => ProcessEngine.InstanceField(new InstanceRow { Variables = x.r }, n), Ctx)).Select(x => x.i)) + "]";
            var caseLists = await SelectInSql(condition, records, n => ProcessQueries.InstanceColumn("t", n), "variables");
            if (memory != expected || sql != expected || oneCase != expected || caseLists != expected)
                problems.Add($"{op}: memory {memory}, SQL {sql}, one case {oneCase}, case lists {caseLists}, expected {expected}");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// ACCESS.md's row filter (branch = user.attributes.branch) with branch codes kept as text in the items and the person's
    /// attribute imported as a number (UserImport keeps a spreadsheet cell's type): a number equals text holding that number,
    /// in memory (single items: edit, delete, a case's view) and in SQL (lists, scheduled rules) alike; a text literal still
    /// compares as text («0123» is not «123»).
    /// </summary>
    [DbFact]
    public async Task ATextFieldAgainstANumber()
    {
        var ctx = new ConditionContext { UserId = Guid.NewGuid(), Attributes = new JsonObject { ["branch"] = 123, ["code"] = "123" } };
        JsonObject[] rows =
        [
            new() { ["branch"] = "0123" }, new() { ["branch"] = "123" }, new() { ["branch"] = "۰۱۲۳" }, new() { ["branch"] = "123.0" },
            new() { ["branch"] = "abc" }, new() { ["branch"] = "" }, new(), new() { ["branch"] = "124" },
        ];
        (string Json, int[] Matches)[] cases =
        [
            ("""{"field":"branch","op":"eq","ref":"user.attributes.branch"}""", [0, 1, 2, 3]),
            ("""{"field":"branch","op":"ne","ref":"user.attributes.branch"}""", [4, 5, 6, 7]),
            ("""{"field":"branch","op":"eq","value":123}""", [0, 1, 2, 3]),
            ("""{"field":"branch","op":"in","value":[123,"abc"]}""", [0, 1, 2, 3, 4]),
            ("""{"field":"branch","op":"nin","value":[123,124]}""", [4, 5, 6]),
            ("""{"not":{"field":"branch","op":"eq","value":123}}""", [4, 5, 6, 7]),
            // text against text stays text (round 3: 09121234567 is not 9121234567)
            ("""{"field":"branch","op":"eq","ref":"user.attributes.code"}""", [1]),
            ("""{"field":"branch","op":"in","value":["123","124"]}""", [1, 7]),
        ];
        await using var conn = await db.Db.OpenAsync();
        foreach (var (json, matches) in cases)
        {
            var c = JsonNode.Parse(json);
            var memory = rows.Select((r, i) => (r, i)).Where(x => ConditionEvaluator.Evaluate(c, k => x.r[k]?.DeepClone(), ctx)).Select(x => x.i).ToList();
            var args = new DynamicParameters();
            var where = new ConditionSql(k => k == "branch" ? (ConditionSql.JsonField("t.data", k, FieldKind.Text), FieldKind.Text) : null, ctx, args).Compile(c);
            args.Add("rows", rows.Select(r => r.ToJsonString()).ToArray());
            var sql = (await conn.QueryAsync<int>($"select (t.i - 1)::int from unnest(@rows::jsonb[]) with ordinality as t(data, i) where {where} order by 1", args)).ToList();
            Assert.True(matches.SequenceEqual(memory) && matches.SequenceEqual(sql),
                $"{json}: memory [{string.Join(",", memory)}], SQL [{string.Join(",", sql)}], expected [{string.Join(",", matches)}]");
        }
    }
}

/// <summary>A theory that needs PostgreSQL; skipped like <see cref="DbFactAttribute"/> (never with RAVAL_TEST_PG_REQUIRED=1).</summary>
public sealed class DbTheoryAttribute : TheoryAttribute
{
    public DbTheoryAttribute() { if (TestDb.SkipReason is { } why) Skip = why; }
}
