using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Conditions;
using Raval.Modules.Automation.Services;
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

    /// <summary>
    /// A grid's rows compared with a whole row ("contains" / "does not contain"): automation's schedules read them in SQL as
    /// jsonb text ({"price": 1, "title": "x"}, RecordSecurity.FieldSql), its runs in memory as compact JSON
    /// ({"price":1,"title":"x"}, Persian letters escaped, FormsBridge.ConditionValue). Both compare them as JSON values:
    /// the same cells with the same values whatever their order, spacing or number form, texts as normalised text.
    /// </summary>
    [DbFact]
    public async Task GridRowsCompareAsJsonValuesInSqlAndInMemory()
    {
        var grid = new FieldDef
        {
            Type = "grid", Key = "items", Label = "اقلام",
            Components = [new FieldDef { Type = "text", Key = "title", Label = "شرح" }, new FieldDef { Type = "number", Key = "price", Label = "مبلغ" }],
        };
        JsonObject[] records =
        [
            new() { ["items"] = JsonNode.Parse("""[{"title":"قلم","price":1},{"title":"دفتر","price":2.5}]""") },
            new() { ["items"] = JsonNode.Parse("""[{"price":1.0,"title":"قلم"}]""") },             // other order, 1.0
            new() { ["items"] = JsonNode.Parse("""[{"title":"قلم","price":1,"note":null}]""") },  // one more cell
            new() { ["items"] = JsonNode.Parse("""[{"title":"قلم","price":"1"}]""") },            // the price as text
            new() { ["items"] = JsonNode.Parse("""[{"title":"کیف","price":3}]""") },
            new() { ["items"] = new JsonArray() },
            new(),
        ];
        (string Json, int[] Matches)[] cases =
        [
            ("""{"field":"items","op":"contains","value":{"title":"قلم","price":1}}""", [0, 1]),
            ("""{"field":"items","op":"contains","value":"{\"price\": 1, \"title\": \"قلم\"}"}""", [0, 1]),
            ("""{"field":"items","op":"ncontains","value":{"price":1,"title":"قلم"}}""", [2, 3, 4, 5, 6]),
            ("""{"field":"items","op":"contains","value":{"title":"دفتر","price":2.50}}""", [0]),
            ("""{"field":"items","op":"contains","value":{"title":"كيف","price":3}}""", [4]),   // Arabic kaf and yeh
            ("""{"field":"items","op":"contains","value":{"title":"قلم","price":"1"}}""", [3]),
            ("""{"field":"items","op":"contains","value":"قلم"}""", []),                         // a text is not a row
        ];
        var (column, kind) = RecordSecurity.FieldSql(grid, "t.data");
        await using var conn = await db.Db.OpenAsync();
        foreach (var (json, matches) in cases)
        {
            var c = JsonNode.Parse(json);
            // a run reads the grid as FormsBridge projects it, a schedule as RecordSecurity does
            var memory = records.Select((r, i) => (r, i))
                .Where(x => ConditionEvaluator.Evaluate(c, k => k == "items" ? FormsBridge.ConditionValue(grid, x.r["items"]) : null, Ctx)).Select(x => x.i).ToList();
            var args = new DynamicParameters();
            var where = new ConditionSql(f => f == "items" ? (column, kind) : null, Ctx, args).Compile(c);
            args.Add("rows", records.Select(r => r.ToJsonString()).ToArray());
            var sql = (await conn.QueryAsync<int>($"select (t.i - 1)::int from unnest(@rows::jsonb[]) with ordinality as t(data, i) where {where} order by 1", args)).ToList();
            Assert.True(matches.SequenceEqual(memory) && matches.SequenceEqual(sql),
                $"{json}: memory [{string.Join(",", memory)}], SQL [{string.Join(",", sql)}], expected [{string.Join(",", matches)}]");
        }
        // rows held as objects (a process variable) compare the same way
        var variable = JsonNode.Parse("""[{"price":1.0,"title":"قلم"}]""");
        Assert.True(ConditionEvaluator.Evaluate(JsonNode.Parse(cases[1].Json), k => k == "items" ? variable : null, Ctx));
        Assert.False(ConditionEvaluator.Evaluate(JsonNode.Parse(cases[5].Json), k => k == "items" ? variable : null, Ctx));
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

public sealed class DbTheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<bool> Up = new(TestDb.Available);
    public DbTheoryAttribute() { if (!Up.Value) Skip = "PostgreSQL not reachable (set RAVAL_TEST_PG)"; }
}
