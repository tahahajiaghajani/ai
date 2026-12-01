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
}

public sealed class DbTheoryAttribute : TheoryAttribute
{
    private static readonly Lazy<bool> Up = new(TestDb.Available);
    public DbTheoryAttribute() { if (!Up.Value) Skip = "PostgreSQL not reachable (set RAVAL_TEST_PG)"; }
}
