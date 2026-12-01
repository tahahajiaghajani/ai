using System.Text.Json.Nodes;
using Raval.Core.Expressions;
using Raval.Modules.Process.Dmn;

namespace Raval.Tests.Process;

public class DmnTests
{
    private static readonly ExpressionEngine Expr = new();

    private static Dictionary<string, JsonNode?> Vars(params (string K, JsonNode? V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    [Theory]
    [InlineData("-", 5, true)]
    [InlineData("", 5, true)]
    [InlineData("< 1000", 999, true)]
    [InlineData("< 1000", 1000, false)]
    [InlineData(">= 5_000_000", 5000000, true)]
    [InlineData("[1..5]", 5, true)]
    [InlineData("[1..5]", 6, false)]
    [InlineData("(1..5]", 1, false)]
    [InlineData("]1..5[", 3, true)]
    [InlineData("[1.5..2.5]", 2, true)]
    [InlineData("۱۰۰", 100, true)]
    [InlineData("not(1, 2)", 3, true)]
    [InlineData("not(1, 2)", 2, false)]
    [InlineData("1, 2, 3", 2, true)]
    [InlineData("< 10, > 100", 50, false)]
    [InlineData("< 10, > 100", 500, true)]
    public void NumericUnaryTests(string test, int input, bool expected) =>
        Assert.Equal(expected, UnaryTests.Matches(test, JsonValue.Create(input)));

    [Fact]
    public void TextUnaryTestsComparePersianNormalised()
    {
        Assert.True(UnaryTests.Matches("\"مسکن\",\"خودرو\"", JsonValue.Create("خودرو")));
        Assert.True(UnaryTests.Matches("مسكن", JsonValue.Create("مسکن"))); // Arabic kaf vs Persian kaf, bare word
        Assert.False(UnaryTests.Matches("not(\"مسکن\")", JsonValue.Create("مسکن")));
        Assert.True(UnaryTests.Matches("true", JsonValue.Create(true)));
        Assert.True(UnaryTests.Matches("null", null));
        Assert.True(UnaryTests.Matches("[date(\"2026-01-01\")..date(\"2026-12-31\")]", JsonValue.Create("2026-06-15")));
        // the test is mapped to the shared condition language
        var c = UnaryTests.ToCondition("\"a\",\"b\"")!;
        Assert.Equal("in", c["op"]!.GetValue<string>());
        Assert.Null(UnaryTests.ToCondition("-"));
    }

    /// <summary>The amount-based authority matrix of a bank: who approves a facility.</summary>
    public static DecisionDefinition AuthorityMatrix(string policy = "FIRST") => new()
    {
        HitPolicy = policy,
        Inputs =
        [
            new DecisionInput { Id = "amount", Label = "مبلغ", Expression = "amount", Type = "number" },
            new DecisionInput { Id = "product", Label = "نوع تسهیلات", Expression = "product", Type = "string" },
        ],
        Outputs = [new DecisionOutput { Id = "level", Label = "سطح تأیید", Name = "level", Values = ["board", "committee", "region", "branch"] }],
        Rules =
        [
            new DecisionRule { Inputs = ["<= 500_000_000", "-"], Outputs = ["\"branch\""] },
            new DecisionRule { Inputs = ["]500_000_000..5_000_000_000]", "-"], Outputs = ["\"region\""] },
            new DecisionRule { Inputs = ["> 5_000_000_000", "\"مسکن\""], Outputs = ["\"committee\""] },
            new DecisionRule { Inputs = ["> 5_000_000_000", "-"], Outputs = ["\"board\""] },
        ],
    };

    [Fact]
    public void AuthorityMatrixWithFirstPolicy()
    {
        var d = AuthorityMatrix();
        Assert.Empty(DecisionEngine.Validate(d, Expr));
        Assert.Equal("branch", DecisionEngine.Evaluate(d, Vars(("amount", 100_000_000), ("product", "خودرو")), Expr).Value!.GetValue<string>());
        Assert.Equal("region", DecisionEngine.Evaluate(d, Vars(("amount", 2_000_000_000), ("product", "خودرو")), Expr).Value!.GetValue<string>());
        Assert.Equal("committee", DecisionEngine.Evaluate(d, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr).Value!.GetValue<string>());
        Assert.Equal("board", DecisionEngine.Evaluate(d, Vars(("amount", 9_000_000_000), ("product", "خودرو")), Expr).Value!.GetValue<string>());
    }

    [Fact]
    public void UniqueRejectsOverlapsAnyRequiresAgreement()
    {
        var unique = AuthorityMatrix("UNIQUE");
        Assert.Equal("branch", DecisionEngine.Evaluate(unique, Vars(("amount", 1), ("product", "x")), Expr).Value!.GetValue<string>());
        var e = Assert.Throws<DecisionException>(() => DecisionEngine.Evaluate(unique, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr));
        Assert.Contains("یکتا", e.Message);
        Assert.Null(DecisionEngine.Evaluate(unique, Vars(("amount", null), ("product", "x")), Expr).Value);

        var any = AuthorityMatrix("ANY");
        Assert.Throws<DecisionException>(() => DecisionEngine.Evaluate(any, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr));
        any.Rules[3].Outputs = ["\"committee\""];
        Assert.Equal("committee", DecisionEngine.Evaluate(any, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr).Value!.GetValue<string>());
    }

    [Fact]
    public void PriorityAndOutputOrderUseTheOutputValues()
    {
        var p = AuthorityMatrix("PRIORITY");
        // committee and board both match; board comes first in the output values
        Assert.Equal("board", DecisionEngine.Evaluate(p, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr).Value!.GetValue<string>());
        var o = AuthorityMatrix("OUTPUT ORDER");
        var list = DecisionEngine.Evaluate(o, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr).Value!.AsArray();
        Assert.Equal(["board", "committee"], list.Select(x => x!.GetValue<string>()));
        var r = AuthorityMatrix("RULE ORDER");
        Assert.Equal(["committee", "board"], DecisionEngine.Evaluate(r, Vars(("amount", 9_000_000_000), ("product", "مسکن")), Expr).Value!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public void CollectWithAggregations()
    {
        var d = new DecisionDefinition
        {
            HitPolicy = "COLLECT",
            Inputs = [new DecisionInput { Id = "score", Expression = "score" }],
            Outputs = [new DecisionOutput { Id = "points", Name = "points" }],
            Rules =
            [
                new DecisionRule { Inputs = [">= 10"], Outputs = ["5"] },
                new DecisionRule { Inputs = [">= 20"], Outputs = ["7"] },
                new DecisionRule { Inputs = [">= 30"], Outputs = ["score * 0.5"] },
            ],
        };
        var vars = Vars(("score", 40));
        Assert.Equal(3, DecisionEngine.Evaluate(d, vars, Expr).Value!.AsArray().Count);
        d.Aggregation = "SUM";
        Assert.Equal(32, DecisionEngine.Evaluate(d, vars, Expr).Value!.GetValue<long>());
        d.Aggregation = "MIN";
        Assert.Equal(5, DecisionEngine.Evaluate(d, vars, Expr).Value!.GetValue<long>());
        d.Aggregation = "MAX";
        Assert.Equal(20, DecisionEngine.Evaluate(d, vars, Expr).Value!.GetValue<long>());
        d.HitPolicy = "C#";
        d.Aggregation = null;
        Assert.Equal(2, DecisionEngine.Evaluate(d, Vars(("score", 25)), Expr).Value!.GetValue<int>());
    }

    [Fact]
    public void ExpressionInputsAndMultipleOutputs()
    {
        var d = new DecisionDefinition
        {
            HitPolicy = "U",
            Inputs = [new DecisionInput { Id = "m", Expression = "amount / 1000000" }, new DecisionInput { Id = "g", Expression = "customer.grade" }],
            Outputs = [new DecisionOutput { Id = "a", Name = "approver" }, new DecisionOutput { Id = "f", Name = "fee" }],
            Rules = [new DecisionRule { Inputs = ["< 100", "\"A\""], Outputs = ["کارشناس", "amount * 0.01"] }],
        };
        var r = DecisionEngine.Evaluate(d, Vars(("amount", 50_000_000), ("customer", new JsonObject { ["grade"] = "A" })), Expr);
        Assert.Equal("کارشناس", r.Value!["approver"]!.GetValue<string>());
        Assert.Equal(500000, r.Value["fee"]!.GetValue<long>());
        Assert.Equal([0], r.MatchedRules);
    }

    [Fact]
    public void ValidationExplainsProblemsInPersian()
    {
        var d = new DecisionDefinition { HitPolicy = "WHATEVER", Outputs = [new DecisionOutput { Name = "1st value" }], Rules = [new DecisionRule { Inputs = ["\"open"], Outputs = [] }] };
        var errors = DecisionEngine.Validate(d, Expr);
        Assert.Contains(errors, e => e.Contains("سیاست"));
        Assert.Contains(errors, e => e.Contains("ورودی"));
        Assert.Contains(errors, e => e.Contains("شناسهٔ لاتین"));
        Assert.Contains(errors, e => e.Contains("گیومه"));
    }
}
