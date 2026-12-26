using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>«اگر رد کرد به مرحلهٔ قبل برمی‌گردد»: back to the step before that this case came to. One it had no need of is passed by, and whoever refused
/// would have the same request again.</summary>
public class GoingBackTests
{
    private static readonly PlanField Days = Field("تعداد روز", "number", true, "start");

    private static PlanStep Refuses(string id = "z") => new() { Id = id, Name = "تأیید پایانی", Kind = StepKinds.Approval, Actor = Person("احمدی"), OnReject = "previous" };
    private static PlanStep If(PlanStep step, string op, string value) { step.OnlyIf = When("تعداد روز", op, value); return step; }

    /// <summary>Where a refusal of the last approval goes in a case of so many days: the first step or the correction it comes to.</summary>
    private static string Goes(Composition c, int days)
    {
        var m = Model(c);
        var at = Step(c, "z").NodeId;
        var known = new Dictionary<string, object> { [FieldOf(c, "تعداد روز").Key] = days, ["tasks"] = new Dictionary<string, object> { [at] = new { outcome = "reject" } } };
        // past the approval: its outcome is a refusal, then every gateway by its conditions
        for (var n = 0; n < 20; n++)
        {
            var node = m.Node(at);
            if (n > 0 && node.Type != "exclusiveGateway") return node.DisplayName;
            var flows = Out(m, at);
            var next = flows.FirstOrDefault(f => f.Expression is { } e && Holds(e, known))
                ?? (node.DefaultFlow is { } d ? m.Flows[d] : flows.Single());
            at = next.Target;
        }
        throw new Xunit.Sdk.XunitException("goes round for ever");
    }

    [Fact]
    public async Task A_step_some_cases_do_not_need_is_no_place_to_go_back_to_in_them()
    {
        var c = await Compile(Plan("مرخصی", [Task("a", "ثبت", Person("احمدی")), If(Task("b", "بررسی طولانی", Person("احمدی")), "gt", "۱۰"), Refuses()], Days));
        Clean(c);
        Assert.Equal("بررسی طولانی", Goes(c, 12));
        Assert.Equal("ثبت", Goes(c, 5));
        Assert.Contains(c.Issues, i => i.Ref == "z" && i.Message.Contains("«ثبت»"));
    }

    [Fact]
    public async Task Where_a_case_came_to_none_before_whoever_began_corrects_it()
    {
        var c = await Compile(Plan("مرخصی", [If(Task("b", "بررسی طولانی", Person("احمدی")), "gt", "۱۰"), Refuses()], Days));
        Clean(c);
        Assert.Equal("بررسی طولانی", Goes(c, 12));
        Assert.Equal("اصلاح درخواست", Goes(c, 5));
    }

    [Fact]
    public async Task A_decision_some_cases_pass_by_is_gone_back_to_only_in_the_others()
    {
        var d = new PlanStep
        {
            Id = "d", Name = "تعداد روز؟", Kind = StepKinds.Decision,
            Branches = [new PlanBranch { When = When("تعداد روز", "gt", "۱۰"), Steps = [Task("b", "بررسی طولانی", Person("احمدی"))] }, new PlanBranch { When = When("تعداد روز", "lt", "۳"), Steps = [Task("e", "بررسی کوتاه", Person("احمدی"))] }],
        };
        var c = await Compile(Plan("مرخصی", [Task("a", "ثبت", Person("احمدی")), d, Refuses()], Days));
        Clean(c);
        Assert.Equal("بررسی طولانی", Goes(c, 12));
        Assert.Equal("بررسی کوتاه", Goes(c, 2));
        Assert.Equal("ثبت", Goes(c, 5));
    }

    [Fact]
    public async Task A_step_every_case_comes_to_is_gone_back_to_at_once()
    {
        var c = await Compile(Plan("مرخصی", [Task("a", "ثبت", Person("احمدی")), Refuses()], Days));
        Clean(c);
        Assert.Equal("ثبت", Goes(c, 5));
        Assert.DoesNotContain(Model(c).Nodes.Keys, id => id.EndsWith("_back", StringComparison.Ordinal));
    }
}
