using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Conditions;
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
}

public sealed class DbTheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<bool> Up = new(TestDb.Available);
    public DbTheoryAttribute() { if (!Up.Value) Skip = "PostgreSQL not reachable (set RAVAL_TEST_PG)"; }
}
