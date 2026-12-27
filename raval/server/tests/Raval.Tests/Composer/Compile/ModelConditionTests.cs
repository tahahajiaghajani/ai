using System.Text.Json.Nodes;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using Raval.Tests.Composer.Evaluation;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A case a model writes for a piece of information («when»: asked only then) hides it from everybody else: it is held to the text, whose own comes first.</summary>
public class ModelConditionTests
{
    private const string Loan = "کارمند مبلغ وام و شماره حساب را وارد می‌کند. کارشناس اعتبارات درخواست را بررسی می‌کند.";
    private const string Sick = "کارمند درخواست مرخصی را با نوع مرخصی و تاریخ ثبت می‌کند. اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند. مدیر مستقیم تأیید می‌کند.";

    private static List<string> Refused(Composition c, params (string Label, JsonNode? Value)[] data)
    {
        var schema = ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!);
        var o = new JsonObject();
        foreach (var (label, value) in data) o[FieldOf(c, label).Key] = value;
        return [.. new FormValidator(new ExprRunner(Expressions)).Validate(schema, o, null).Keys.Select(k => schema.ByKey[k].Field.Label!)];
    }

    /// <summary>What the rules read of a description.</summary>
    private static List<PlanForm> Told(string description)
    {
        var reading = new ProcessReading(description, [], ReadingEvaluationTests.Names);
        return ReadingForms.Make(ReadingPlanner.Make(reading)!, reading, []);
    }

    private static List<PlanForm> Forms(ComposerPlan plan, params string[] fields) =>
        PlanParser.Forms(JsonNode.Parse($$"""{"forms":[{"ref":"case","title":"فرم","role":"case","sections":[{"fields":[{{string.Join(",", fields)}}]}]}]}"""), plan);

    private static PlanField The(IEnumerable<PlanForm> forms, string label) => forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields).Single(f => f.Label == label);

    /// <summary>«شماره حساب» is asked whatever the amount: the description never says otherwise.</summary>
    [Fact]
    public async Task A_condition_only_the_model_wrote_does_not_hide_a_field()
    {
        var plan = Plan("درخواست وام", [Task("s1", "بررسی درخواست", Person("احمدی"))]);
        plan.Forms = Forms(plan, """{"label":"مبلغ وام","type":"currency","required":true,"step":"start"}""", """{"label":"شماره حساب","type":"text","required":true,"step":"start","when":"[مبلغ وام] > ۱۰۰ میلیون ریال"}""");
        Assert.Equal(["شماره حساب"], PlanParser.KeepSettings(Told(Loan), plan.Forms, new ProcessText(Loan)));
        Assert.Equal(["شماره حساب"], Refused(await Compile(plan), ("مبلغ وام", 1000)));
    }

    /// <summary>The rules read «گواهی پزشک» only for sick leave; a model that says maternity leave does not replace it, and one that says the same is told nothing of.</summary>
    [Theory]
    [InlineData("[نوع مرخصی] = زایمان", 1)]
    [InlineData("[نوع مرخصی] = استعلاجی", 0)]
    [InlineData(null, 0)]
    public void The_condition_the_text_says_wins_over_the_models(string? when, int left)
    {
        var plan = new ComposerPlan { Name = "مرخصی" };
        plan.Forms = Forms(plan, """{"label":"نوع مرخصی","type":"select","required":true,"step":"start","options":["استحقاقی","استعلاجی","زایمان"]}""", """{"label":"تاریخ","type":"date","required":true,"step":"start"}""",
            new JsonObject { ["label"] = "گواهی پزشک", ["type"] = "file", ["required"] = true, ["step"] = "start", ["when"] = when }.ToJsonString());
        Assert.Equal(left, PlanParser.KeepSettings(Told(Sick), plan.Forms, new ProcessText(Sick)).Count);
        Assert.Equal("[نوع مرخصی] = استعلاجی", The(plan.Forms, "گواهی پزشک").When);
    }

    /// <summary>A case the rules did not read stands where a sentence of the text that names the information says it, and nowhere else.</summary>
    [Theory]
    [InlineData("برای مرخصی استعلاجی از کارمند گواهی پزشک خواسته می‌شود.", "[نوع مرخصی] = استعلاجی", true)]
    [InlineData("گواهی پزشک را اگر نوع مرخصی استعلاجی یا زایمان باشد می‌خواهیم.", "[نوع مرخصی] = استعلاجی یا زایمان", true)]
    [InlineData("گواهی پزشک فقط در صورتی که تعداد روز بیشتر از ۳ باشد گرفته می‌شود.", "[تعداد روز] > ۳", true)]
    // («استعلاجی» is only one of the choices; another sentence's case; another amount)
    [InlineData("کارمند نوع مرخصی (استحقاقی، استعلاجی) و گواهی پزشک را ثبت می‌کند.", "[نوع مرخصی] = استعلاجی", false)]
    [InlineData("کارمند گواهی پزشک را پیوست می‌کند. اگر مرخصی استعلاجی بود مدیر درمان هم تأیید می‌کند.", "[نوع مرخصی] = استعلاجی", false)]
    [InlineData("اگر تعداد روز بیشتر از ۳ باشد گواهی پزشک لازم است.", "[تعداد روز] > ۵", false)]
    [InlineData("اگر مرخصی استعلاجی بود گواهی پزشک لازم است.", "وقتی لازم بود", false)]
    public void A_case_the_text_says_beside_it_stands(string text, string when, bool stands)
    {
        var plan = new ComposerPlan { Name = "مرخصی" };
        var forms = Forms(plan, new JsonObject { ["label"] = "گواهی پزشک", ["type"] = "file", ["step"] = "start", ["when"] = when }.ToJsonString());
        Assert.Equal(stands ? [] : ["گواهی پزشک"], PlanParser.KeepSettings([], forms, new ProcessText(text)));
        Assert.Equal(stands ? when : null, The(forms, "گواهی پزشک").When);
    }
}
