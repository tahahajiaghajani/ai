using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Conditions;

namespace Raval.Tests.Core;

/// <summary>
/// <see cref="RuleChange.MayDiffer"/>: two people (or two rules) compared at every moment the engine may evaluate a rule,
/// with what the comparisons read of the time — and, for a condition, of the request's address — free.
/// </summary>
public class RuleChangeTests
{
    private static JsonNode Rule(string field, string op, JsonNode? value = null) => new JsonObject { ["field"] = field, ["op"] = op, ["value"] = value };

    private static JsonObject All(params JsonNode[] rules) => new() { ["all"] = new JsonArray([.. rules.Select(r => r.DeepClone())]) };

    private static JsonObject Any(params JsonNode[] rules) => new() { ["any"] = new JsonArray([.. rules.Select(r => r.DeepClone())]) };

    private static JsonObject Not(JsonNode rule) => new() { ["not"] = rule.DeepClone() };

    private static readonly Guid Me = Guid.NewGuid();

    private static ConditionContext Person(string? grade = null, string? ip = null, Guid[]? groups = null) => new()
    {
        UserId = Me,
        Username = "p",
        Attributes = grade is null ? new JsonObject() : new JsonObject { ["grade"] = grade },
        Groups = groups ?? [],
        Ip = ip,
        NowUtc = DateTime.UtcNow,
    };

    private static readonly JsonNode Later = Rule("env.now", "gt", DateTime.UtcNow.AddDays(1).ToString("O"));
    private static readonly JsonNode Earlier = Rule("env.now", "lt", DateTime.UtcNow.AddDays(-1).ToString("O"));

    [Fact]
    public void AComparisonOfTheTimeAnswersEitherWayAndAlikeOnBothSides()
    {
        var rule = All(Rule("user.attributes.grade", "eq", "ارشد"), Later);
        // false now on both sides, different from tomorrow on
        Assert.True(RuleChange.MayDiffer(rule, Person(), rule, Person("ارشد"), RuleChange.Use.DynamicGroup));
        // a grade the rule does not name changes nothing at any moment
        Assert.False(RuleChange.MayDiffer(rule, Person(), rule, Person("پایه"), RuleChange.Use.DynamicGroup));
        // the time alone answers alike for both, at every moment
        Assert.False(RuleChange.MayDiffer(Later, Person(), Later, Person("ارشد"), RuleChange.Use.DynamicGroup));
        Assert.False(RuleChange.MayDiffer(Any(Later, Earlier), Person(), Any(Later, Earlier), Person("ارشد"), RuleChange.Use.Condition));
    }

    [Fact]
    public void TheAddressIsTheRequestsForAConditionAndNoneForADynamicRule()
    {
        var fromTheBank = All(Rule("user.attributes.grade", "eq", "ارشد"), Rule("env.ip", "startsWith", "10."));
        Assert.True(RuleChange.MayDiffer(fromTheBank, Person(), fromTheBank, Person("ارشد"), RuleChange.Use.Condition));
        Assert.False(RuleChange.MayDiffer(fromTheBank, Person(), fromTheBank, Person("پایه"), RuleChange.Use.Condition));
        // a dynamic rule is evaluated with no address: «from the bank's network» never holds there, «no address» always does
        Assert.False(RuleChange.MayDiffer(fromTheBank, Person(), fromTheBank, Person("ارشد"), RuleChange.Use.DynamicGroup));
        var noAddress = All(Rule("user.attributes.grade", "eq", "ارشد"), Rule("env.ip", "empty"));
        Assert.True(RuleChange.MayDiffer(noAddress, Person(), noAddress, Person("ارشد"), RuleChange.Use.DynamicGroup));
    }

    [Fact]
    public void TwoRulesForOnePersonShareTheirComparisonsOfTheTime()
    {
        var me = Person("ارشد");
        var old = Rule("user.attributes.post", "eq", "نگهبان");
        Assert.True(RuleChange.MayDiffer(old, me, Any(old, All(Rule("user.id", "eq", Me.ToString()), Later)), me, RuleChange.Use.DynamicGroup));
        Assert.False(RuleChange.MayDiffer(old, me, Any(old, All(Rule("user.id", "eq", Guid.NewGuid().ToString()), Later)), me, RuleChange.Use.DynamicGroup));
        // the same comparison of the time in both rules answers alike, two different ones each their own way
        var senior = Rule("user.attributes.grade", "eq", "ارشد");
        Assert.False(RuleChange.MayDiffer(All(senior, Later), me, All(Later, senior), me, RuleChange.Use.DynamicGroup));
        Assert.True(RuleChange.MayDiffer(All(senior, Later), me, All(senior, Earlier), me, RuleChange.Use.DynamicGroup));
        Assert.True(RuleChange.MayHold(All(Rule("user.id", "eq", Me.ToString()), Later), me));
        Assert.False(RuleChange.MayHold(All(Rule("user.id", "eq", Guid.NewGuid().ToString()), Later), me));
        Assert.False(RuleChange.MayHold(null, me));
    }

    [Fact]
    public void AnAgeInDaysOfAChangedValueAnswersOnEachSideOnItsOwn()
    {
        var recent = Rule("user.attributes.grade", "withinLastDays", 30);
        Assert.True(RuleChange.MayDiffer(recent, Person("2026-01-01"), recent, Person("2026-02-01"), RuleChange.Use.Condition));
        Assert.False(RuleChange.MayDiffer(recent, Person("2026-01-01"), recent, Person("2026-01-01"), RuleChange.Use.Condition));
    }

    [Fact]
    public void WhatCannotBeMeasuredCounts()
    {
        // an operator not known here may read anything of the person
        var unknown = Rule("user.attributes.grade", "someNewOperator", "x");
        Assert.True(RuleChange.MayDiffer(unknown, Person(), unknown, Person("x"), RuleChange.Use.Condition));
        // more comparisons of the time than are tried
        var many = Any([.. Enumerable.Range(1, 12).Select(i => All(Rule("user.attributes.grade", "eq", "ارشد"), Rule("env.hour", "eq", i)))]);
        Assert.True(RuleChange.MayDiffer(many, Person(), many, Person("پایه"), RuleChange.Use.Condition));
        // nested too deep to look into
        JsonNode deep = Rule("user.attributes.grade", "eq", "ارشد");
        for (var i = 0; i < 70; i++) deep = Not(deep);
        Assert.True(RuleChange.MayDiffer(deep, Person(), deep, Person(), RuleChange.Use.Condition));
        // a broken comparison of the time fails the rule whenever it is reached, on both sides alike
        var broken = new JsonObject { ["field"] = "env.now", ["op"] = "gt", ["ref"] = 5 };
        var first = Any(broken, Rule("user.attributes.grade", "eq", "ارشد"));
        Assert.False(RuleChange.MayDiffer(first, Person(), first, Person("ارشد"), RuleChange.Use.Condition));
        var last = Any(Rule("user.attributes.grade", "eq", "ارشد"), broken);
        Assert.True(RuleChange.MayDiffer(last, Person(), last, Person("ارشد"), RuleChange.Use.Condition));
        Assert.False(RuleChange.MayDiffer(RuleChange.Always, Person(), RuleChange.Always, Person("ارشد"), RuleChange.Use.Condition));
        Assert.True(RuleChange.MayDiffer(RuleChange.Always, Person(), RuleChange.Never, Person(), RuleChange.Use.Condition));
    }
}
