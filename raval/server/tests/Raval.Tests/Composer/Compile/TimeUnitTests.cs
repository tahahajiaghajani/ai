using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A length of time is a number on the form: conditions that name it in other units («یک سال»، «شش ماه») are compared in one, and whoever
/// enters it is told which.</summary>
public class TimeUnitTests
{
    private static ComposerPlan Contract(PlanField field, params (string Op, string Value)[] ways)
    {
        var decision = new PlanStep { Id = "d", Name = "مدت؟", Kind = StepKinds.Decision };
        foreach (var (op, value) in ways)
            decision.Branches.Add(new PlanBranch { Name = value, When = When(field.Label, op, value), Steps = [Approval("s" + (decision.Branches.Count + 1), "تأیید " + value, Person("احمدی"))] });
        decision.Branches.Add(new PlanBranch { Otherwise = true, Name = "وگرنه" });
        return Plan("قرارداد", [decision], field);
    }

    private static JsonObject FieldOf(Composition c, string label) => SchemaFields(c.Forms[0].Schema!).Single(f => f["label"]!.GetValue<string>() == label);

    private static List<string> Expressions(Composition c) => [.. Out(Model(c), "Gateway_d").Select(f => f.Expression).OfType<string>()];

    [Fact]
    public async Task A_year_and_six_months_are_compared_in_months()
    {
        var c = await Compile(Contract(Field("مدت قرارداد", "number", true, "start"), ("gt", "یک سال"), ("gt", "شش ماه")));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Equal(["> 12", "> 6"], Expressions(c).Select(e => e[e.IndexOf('>')..]));
        Assert.Equal("به ماه", FieldOf(c, "مدت قرارداد")["help"]!.GetValue<string>());
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("به ماه سنجیده می‌شود"));
    }

    [Fact]
    public async Task What_the_label_or_the_help_counts_in_decides()
    {
        // «تعداد روز» counts days; nothing is added to what it says
        var days = await Compile(Contract(Field("تعداد روز", "number", true, "start"), ("gt", "دو هفته")));
        Assert.Equal("> 14", Assert.Single(Expressions(days).Select(e => e[e.IndexOf('>')..])));
        Assert.Null(FieldOf(days, "تعداد روز")["help"]);
        var years = Field("مدت قرارداد", "number", true, "start");
        years.Help = "به سال";
        Assert.Equal("> 0.5", Assert.Single(Expressions(await Compile(Contract(years, ("gt", "شش ماه")))).Select(e => e[e.IndexOf('>')..])));
        // no length of time: the number as it is
        var people = await Compile(Contract(Field("تعداد نفرات", "number", true, "start"), ("gt", "۵ نفر")));
        Assert.Equal("> 5", Assert.Single(Expressions(people).Select(e => e[e.IndexOf('>')..])));
        Assert.Null(FieldOf(people, "تعداد نفرات")["help"]);
    }
}
