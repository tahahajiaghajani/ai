using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A condition between two pieces of information of the case (<see cref="PlanCondition.Against"/>): «مبلغ درخواستی بیشتر از سقف مجاز» — both amounts, numbers or days.</summary>
public class ComparedFieldsTests
{
    private static async Task<Composition> Made(string field, string op, string value, params PlanField[] fields)
    {
        var check = Task("a", "ثبت سقف مجاز", Person("احمدی"), [.. fields.Where(f => f.Step == "a").Select(f => f.Label)]);
        var s = Approval("b", "تأیید مدیر", Manager());
        s.OnlyIf = When(field, op, value);
        return await Compile(Plan("وام", [check, s], fields));
    }

    private static readonly PlanField Asked = Field("مبلغ درخواستی", "currency", true, "start"), Limit = Field("سقف مجاز", "currency", true, "a");

    [Theory]
    [InlineData("gt", 60, 50, true)]
    [InlineData("gt", 50, 50, false)]
    [InlineData("gte", 50, 50, true)]
    [InlineData("lt", 40, 50, true)]
    [InlineData("lte", 60, 50, false)]
    [InlineData("eq", 50, 50, true)]
    [InlineData("neq", 50, 50, false)]
    [InlineData("neq", 51, 50, true)]
    public async Task Two_amounts(string op, int asked, int limit, bool holds)
    {
        var c = await Made("مبلغ درخواستی", op, "[سقف مجاز]", Asked, Limit);
        Clean(c);
        Assert.Equal(holds, Holds(Step(c, "b").Expression!, new Dictionary<string, object> { [FieldOf(c, "مبلغ درخواستی").Key] = asked, [FieldOf(c, "سقف مجاز").Key] = limit }));
    }

    /// <summary>A model names the other without brackets.</summary>
    [Fact]
    public async Task By_its_name_alone()
    {
        var c = await Made("مبلغ درخواستی", "gt", "سقف مجاز", Asked, Limit);
        Clean(c);
        Assert.Equal($"{FieldOf(c, "مبلغ درخواستی").Key} > {FieldOf(c, "سقف مجاز").Key}", Step(c, "b").Expression);
    }

    /// <summary>What may be left empty is looked at first: nothing is more than what is not there.</summary>
    [Fact]
    public async Task One_that_may_be_empty()
    {
        var c = await Made("مبلغ درخواستی", "gt", "[سقف مجاز]", Asked, Field("سقف مجاز", "currency", false, "a"));
        Clean(c);
        var (asked, limit) = (FieldOf(c, "مبلغ درخواستی").Key, FieldOf(c, "سقف مجاز").Key);
        Assert.False(Holds(Step(c, "b").Expression!, new Dictionary<string, object> { [asked] = 60 }));
        Assert.True(Holds(Step(c, "b").Expression!, new Dictionary<string, object> { [asked] = 60, [limit] = 50 }));
    }

    [Fact]
    public async Task Two_days()
    {
        var c = await Made("تاریخ تحویل", "gt", "[تاریخ قرارداد]", Field("تاریخ قرارداد", "date", true, "start"), Field("تاریخ تحویل", "date", true, "a"));
        Clean(c);
        var (made, given) = (FieldOf(c, "تاریخ قرارداد").Key, FieldOf(c, "تاریخ تحویل").Key);
        Assert.True(Holds(Step(c, "b").Expression!, new Dictionary<string, object> { [made] = "2026-05-01", [given] = "2026-05-02" }));
        Assert.False(Holds(Step(c, "b").Expression!, new Dictionary<string, object> { [made] = "2026-05-02", [given] = "2026-05-02" }));
    }

    /// <summary>An amount and a text, an amount and a count, or what no form has: told, never compared.</summary>
    [Theory]
    [InlineData("توضیح", "textarea", "bad_condition")]
    [InlineData("تعداد", "number", "bad_condition")]
    [InlineData(null, "", "unknown_field")]
    public async Task What_cannot_be_compared_is_an_error(string? label, string type, string code)
    {
        PlanField[] fields = label is null ? [Asked] : [Asked, Field(label, type, true, "a")];
        Assert.Equal([code], Errors(await Made("مبلغ درخواستی", "gt", $"[{label ?? "سقف مجاز"}]", fields)));
    }

    /// <summary>«بیشتر از سقف …، وگرنه …» said as two conditions: one of them always holds, so the last is the rest; with «برابر» forgotten it goes past them.</summary>
    [Theory]
    [InlineData("lte", true)]
    [InlineData("lt", false)]
    public async Task Both_sides_of_the_other(string op, bool rest)
    {
        var d = new PlanStep
        {
            Id = "d", Name = "کدام؟", Kind = StepKinds.Decision,
            Branches = [new PlanBranch { When = When("مبلغ درخواستی", "gt", "[سقف مجاز]"), Steps = [Task("x", "کار یکم", Person("احمدی"))] }, new PlanBranch { When = When("مبلغ درخواستی", op, "[سقف مجاز]"), Steps = [Task("y", "کار دوم", Person("احمدی"))] }],
        };
        var c = await Compile(Plan("وام", [Task("a", "ثبت سقف مجاز", Person("احمدی"), "سقف مجاز"), d, Task("z", "بایگانی", Person("احمدی"))], Asked, Limit));
        Clean(c);
        var m = Model(c);
        Assert.Equal(rest, m.Flows[m.Node(Step(c, "d").NodeId).DefaultFlow!].Target == Step(c, "y").NodeId);
    }
}
