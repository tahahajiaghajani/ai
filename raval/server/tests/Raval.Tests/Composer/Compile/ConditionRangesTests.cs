using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using System.Text.Json.Nodes;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A decision goes one way: which conditions can hold together, and in what order a decision asks them.</summary>
public class ConditionRangesTests
{
    private static PlanCondition When(string said)
    {
        var parts = said.Split(" و ").Select(p => p.Split(' ', 3)).Select(p => new PlanCondition { Field = p[0], Op = p[1], Value = p.Length > 2 ? p[2] : null }).ToList();
        return parts.Count == 1 ? parts[0] : new PlanCondition { All = parts };
    }

    [Theory]
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ lte ۵۰ میلیون تومان", "Apart")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ gte ۵۰ میلیون تومان", "Narrower")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ gt ۲۰۰ میلیون تومان", "Wider")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ lt ۱۰۰ میلیون تومان", "Across")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ gt ۵۰ میلیون تومان", "Same")]
    // the same amount in rials, and one without a currency
    [InlineData("مبلغ gt ۵۰ میلیون تومان", "مبلغ lte ۵۰۰ میلیون ریال", "Apart")]
    [InlineData("مبلغ gt ۵۰ میلیون", "مبلغ gt ۲۰۰ میلیون تومان", "Wider")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان و مبلغ lte ۲۰۰ میلیون تومان", "مبلغ gt ۲۰۰ میلیون تومان", "Apart")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان و مبلغ lte ۲۰۰ میلیون تومان", "مبلغ gt ۱۰ میلیون تومان", "Narrower")]
    // lengths of time in other units, and one without its unit
    [InlineData("مدت gt یک سال", "مدت gt شش ماه", "Narrower")]
    [InlineData("مدت gt ۱۲ ماه", "مدت gt یک سال", "Same")]
    [InlineData("مدت gt ۱ ماه", "مدت lte ۱۰ روز", "Apart")]
    [InlineData("مدت gt دو هفته", "مدت gt ۱۰", "Wider")]
    [InlineData("نوع eq ملکی", "نوع eq سفته", "Apart")]
    [InlineData("نوع eq ملکی", "نوع neq ملکی", "Apart")]
    [InlineData("نوع eq ملکی", "نوع neq سفته", "Narrower")]
    [InlineData("نوع eq ملکی", "نوع eq ملکی", "Same")]
    [InlineData("کامل isTrue", "کامل isFalse", "Apart")]
    [InlineData("نوع eq ملکی", "مبلغ gt ۵۰ میلیون تومان", "Unknown")]
    [InlineData("نوع gt ملکی", "نوع eq ملکی", "Unknown")]
    // two pieces of information compared with one another
    [InlineData("مبلغ gt [سقف]", "مبلغ lte [سقف]", "Apart")]
    [InlineData("مبلغ gt [سقف]", "مبلغ gte [سقف]", "Narrower")]
    [InlineData("مبلغ neq [سقف]", "مبلغ lt [سقف]", "Wider")]
    [InlineData("مبلغ lte [سقف]", "مبلغ gte [سقف]", "Across")]
    [InlineData("مبلغ eq [سقف]", "مبلغ eq [سقف]", "Same")]
    [InlineData("مبلغ gt [سقف]", "مبلغ gt [بودجه]", "Unknown")]
    [InlineData("مبلغ gt [سقف]", "مبلغ gt ۵۰ میلیون تومان", "Unknown")]
    public void Two_conditions_lie_to_each_other_as_they_do(string one, string other, string relation)
    {
        Assert.Equal(relation, ConditionRanges.Of(When(one), When(other)).ToString());
        Assert.Equal(relation switch { "Narrower" => "Wider", "Wider" => "Narrower", _ => relation }, ConditionRanges.Of(When(other), When(one)).ToString());
    }

    /// <summary>A model that asks «بیشتر از ۵۰» before «بیشتر از ۲۰۰» would never send anything to the second.</summary>
    [Fact]
    public void A_way_that_would_never_be_gone_is_asked_first()
    {
        var plan = PlanParser.Structure(JsonNode.Parse("""
            { "steps": [ { "id": "s1", "name": "تصمیم", "kind": "decision", "branches": [
              { "name": "کم", "when": { "field": "مبلغ", "op": "lte", "value": "۵۰ میلیون تومان" }, "steps": [ { "id": "s2", "name": "تأیید رئیس شعبه", "kind": "approval", "actor": { "text": "رئیس شعبه", "kind": "role", "name": "رئیس شعبه" } } ] },
              { "name": "زیاد", "when": { "field": "مبلغ", "op": "gt", "value": "۵۰ میلیون تومان" }, "steps": [ { "id": "s3", "name": "تأیید مدیر مالی", "kind": "approval", "actor": { "text": "مدیر مالی", "kind": "role", "name": "مدیر مالی" } } ] },
              { "name": "خیلی زیاد", "when": { "field": "مبلغ", "op": "gt", "value": "۲۰۰ میلیون تومان" }, "steps": [ { "id": "s4", "name": "تأیید کمیته", "kind": "approval", "actor": { "text": "کمیته اعتباری", "kind": "group", "name": "کمیته اعتباری" } } ] },
              { "name": "زیاد", "when": { "field": "مبلغ", "op": "gt", "value": "۵۰ میلیون تومان" }, "steps": [ { "id": "s5", "name": "ثبت سند", "kind": "task", "actor": { "text": "اداره مالی", "kind": "unit", "name": "اداره مالی" } } ] } ] } ] }
            """));
        var ways = Assert.Single(plan.Steps).Branches;
        Assert.Equal(["کم", "خیلی زیاد", "زیاد"], ways.Select(b => b.Name));
        Assert.Equal(["تأیید مدیر مالی", "ثبت سند"], ways[2].Steps.Select(s => s.Name));
    }

    [Theory]
    [InlineData("مبلغ gt ۵۰ میلیون تومان | مبلغ lte ۵۰۰ میلیون ریال", "")]
    [InlineData("مبلغ gt ۵۰ میلیون تومان | مبلغ lt ۵۰ میلیون تومان", "۵۰ میلیون تومان")]
    [InlineData("مبلغ gt ۱۰۰ میلیون تومان | مبلغ lte ۵۰ میلیون تومان", "۵۰ میلیون تومان..۱۰۰ میلیون تومان")]
    // («۵۰ تا ۱۰۰» and more: under 50 nothing is asked)
    [InlineData("مبلغ gte ۵۰ میلیون تومان و مبلغ lte ۱۰۰ میلیون تومان | مبلغ gt ۱۰۰ میلیون تومان", "..۵۰ میلیون تومان")]
    [InlineData("مبلغ gte ۰ و مبلغ lte ۵۰ میلیون | مبلغ gt ۵۰ میلیون و مبلغ lte ۲۰۰ میلیون", "۲۰۰ میلیون..")]
    [InlineData("مبلغ lt ۱۰ | مبلغ gt ۲۰ | مبلغ gte ۱۰ و مبلغ lt ۲۰", "۲۰")]
    [InlineData("مدت gt یک سال | مدت lte ۱۲ ماه", "")]
    [InlineData("نوع eq ملکی | نوع eq سفته", null)]
    [InlineData("مبلغ gt ۵۰ | مدت lte ۵۰", null)]
    public void What_conditions_over_a_number_say_nothing_of(string conditions, string? left)
    {
        var gaps = ConditionRanges.Gaps([.. conditions.Split(" | ").Select(When)]);
        Assert.Equal(left, gaps is null ? null : string.Join("، ", gaps.Select(g => g.Point ? g.From : $"{g.From}..{g.To}")));
    }
}
