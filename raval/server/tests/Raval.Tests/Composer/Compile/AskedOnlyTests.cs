using System.Text.Json.Nodes;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A field that is asked only in one case (<see cref="PlanField.When"/>): «گواهی پزشک» only for «[نوع مرخصی] = استعلاجی», as the form's own condition — shown then, and
/// required then.</summary>
public class AskedOnlyTests
{
    private static PlanField Leave(params string[] kinds) => new() { Label = "نوع مرخصی", Type = "select", Required = true, Step = "start", Options = [.. kinds.Length > 0 ? kinds : ["استحقاقی", "استعلاجی", "زایمان"]] };

    private static PlanField Only(string label, string type, string when, string step = "start") => new() { Label = label, Type = type, Required = true, Step = step, When = when };

    private static ParsedSchema Schema(Composition c) => ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!);

    /// <summary>What the form refuses of these values, by label.</summary>
    private static List<string> Refused(Composition c, params (string Label, JsonNode? Value)[] data)
    {
        var schema = Schema(c);
        var o = new JsonObject();
        foreach (var (label, value) in data) o[FieldOf(c, label).Key] = value;
        return [.. new FormValidator(new ExprRunner(Expressions)).Validate(schema, o, null).Keys.Select(k => schema.ByKey[k].Field.Label!)];
    }

    private static string Choice(Composition c, string label, string option) => Schema(c).Fields.Single(f => f.Label == label).Options!.Single(o => o.Label == option).Value;

    private static Task<Composition> Made(params PlanField[] fields) => Compile(Plan("مرخصی", [Task("a", "بررسی", Person("احمدی"))], fields));

    [Fact]
    public async Task A_paper_of_one_kind_is_asked_and_required_only_for_it()
    {
        var c = await Made(Leave(), Only("گواهی پزشک", "file", "[نوع مرخصی] = استعلاجی"));
        Clean(c);
        Assert.Equal(["گواهی پزشک"], Refused(c, ("نوع مرخصی", Choice(c, "نوع مرخصی", "استعلاجی"))));
        Assert.Empty(Refused(c, ("نوع مرخصی", Choice(c, "نوع مرخصی", "استحقاقی"))));
        // (nothing chosen yet: only the choice is asked)
        Assert.Equal(["نوع مرخصی"], Refused(c));
        // the draft says when
        Assert.Contains("فقط وقتی نوع مرخصی برابر استعلاجی", FieldOf(c, "گواهی پزشک").Settings);
        Assert.DoesNotContain(FieldOf(c, "نوع مرخصی").Settings, s => s.Contains("فقط وقتی"));
    }

    [Theory]
    [InlineData("[نوع مرخصی] = استعلاجی یا زایمان", "استعلاجی", true)]
    [InlineData("[نوع مرخصی] = استعلاجی یا زایمان", "زایمان", true)]
    [InlineData("[نوع مرخصی] = استعلاجی یا زایمان", "استحقاقی", false)]
    [InlineData("[نوع مرخصی] != استحقاقی", "زایمان", true)]
    [InlineData("[نوع مرخصی] != استحقاقی", "استحقاقی", false)]
    public async Task Several_choices_or_all_but_one(string when, string kind, bool asked)
    {
        var c = await Made(Leave(), Only("گواهی", "text", when));
        Clean(c);
        Assert.Equal(asked ? ["گواهی"] : [], Refused(c, ("نوع مرخصی", Choice(c, "نوع مرخصی", kind))));
    }

    /// <summary>An amount in tomans over a field in rials; an empty amount asks nothing more, whichever way it is compared.</summary>
    [Fact]
    public async Task Over_an_amount_one_more_is_asked()
    {
        var c = await Made(Field("مبلغ", "currency", true, "start"), Only("پیش‌فاکتور", "file", "[مبلغ] > ۵۰ میلیون تومان"), Only("دلیل مبلغ کم", "text", "[مبلغ] < ۱ میلیون تومان"));
        Assert.DoesNotContain(c.Issues, i => i.Severity == ComposerIssue.Error);
        Assert.Equal(["پیش‌فاکتور"], Refused(c, ("مبلغ", 500_000_001)));
        Assert.Empty(Refused(c, ("مبلغ", 500_000_000)));
        Assert.Equal(["دلیل مبلغ کم"], Refused(c, ("مبلغ", 9_999_999)));
        Assert.Equal(["مبلغ"], Refused(c));
    }

    [Fact]
    public async Task A_yes_and_two_conditions_together()
    {
        var c = await Made(Leave(), Field("خسارت مالی دارد", "checkbox", false, "start"), Only("مبلغ خسارت", "currency", "[خسارت مالی دارد] = بله"), Only("دلیل نداشتن خسارت", "text", "[خسارت مالی دارد] = خیر و [نوع مرخصی] = زایمان"));
        Clean(c);
        var (sick, birth) = (Choice(c, "نوع مرخصی", "استعلاجی"), Choice(c, "نوع مرخصی", "زایمان"));
        Assert.Equal(["مبلغ خسارت"], Refused(c, ("نوع مرخصی", sick), ("خسارت مالی دارد", true)));
        Assert.Empty(Refused(c, ("نوع مرخصی", sick), ("خسارت مالی دارد", false)));
        Assert.Equal(["دلیل نداشتن خسارت"], Refused(c, ("نوع مرخصی", birth)));
        Assert.Contains("فقط وقتی خسارت مالی دارد زده نشده باشد و نوع مرخصی برابر زایمان", FieldOf(c, "دلیل نداشتن خسارت").Settings);
    }

    /// <summary>What a later step enters is asked under what is known by then: of the start, or of the step itself.</summary>
    [Fact]
    public async Task A_step_asks_more_by_what_it_or_whoever_came_before_entered()
    {
        var c = await Compile(Plan("خرید", [Task("a", "بررسی", Person("احمدی")), Task("b", "خرید", Person("احمدی"))], Leave(),
            new PlanField { Label = "نتیجه", Type = "select", Required = true, Step = "a", Options = ["مناسب", "نامناسب"] }, Only("دلیل", "text", "[نتیجه] = نامناسب", "a"), Only("شماره نامه", "text", "[نوع مرخصی] = زایمان", "b")));
        Clean(c);
        var schema = Schema(c);
        List<string> At(string step, params (string Label, JsonNode? Value)[] data)
        {
            var o = new JsonObject();
            foreach (var (label, value) in data) o[FieldOf(c, label).Key] = value;
            var states = Model(c).Nodes.Values.Single(n => n.Name == step).Config["fieldStates"]!.AsObject().ToDictionary(x => x.Key, x => x.Value!.GetValue<string>());
            return [.. new FormValidator(new ExprRunner(Expressions)).Validate(schema, o, states).Keys.Select(k => schema.ByKey[k].Field.Label!)];
        }
        Assert.Equal(["دلیل"], At("بررسی", ("نتیجه", Choice(c, "نتیجه", "نامناسب"))));
        Assert.Empty(At("بررسی", ("نتیجه", Choice(c, "نتیجه", "مناسب"))));
        Assert.Equal(["شماره نامه"], At("خرید", ("نوع مرخصی", Choice(c, "نوع مرخصی", "زایمان")), ("نتیجه", Choice(c, "نتیجه", "مناسب"))));
    }

    /// <summary>A condition nothing can be made of leaves the field asked of everybody, and to be left empty: the person is told, and nothing is refused.</summary>
    [Theory]
    [InlineData("[نوع بیمه] = تکمیلی", "«نوع بیمه» در فرم")]
    [InlineData("[نوع مرخصی] = تشویقی", "«تشویقی»")]
    [InlineData("وقتی لازم بود", "خوانا نیست")]
    public async Task What_it_cannot_be_asked_under_is_told(string when, string said)
    {
        var c = await Made(Leave(), Only("گواهی پزشک", "file", when));
        Assert.DoesNotContain(c.Issues, i => i.Severity == ComposerIssue.Error);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«گواهی پزشک» همیشه پرسیده می‌شود") && i.Message.Contains(said));
        Assert.Empty(Refused(c, ("نوع مرخصی", Choice(c, "نوع مرخصی", "استعلاجی"))));
        Assert.Null(Schema(c).Fields.Single(f => f.Label == "گواهی پزشک").VisibleIf);
    }

    /// <summary>What comes of a later step is not known when whoever starts fills in the form.</summary>
    [Fact]
    public async Task Nothing_is_asked_under_what_is_entered_later()
    {
        var c = await Compile(Plan("خرید", [Task("a", "بررسی", Person("احمدی"))], Leave(), new PlanField { Label = "نتیجه", Type = "select", Required = true, Step = "a", Options = ["مناسب", "نامناسب"] }, Only("دلیل", "text", "[نتیجه] = نامناسب")));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«نتیجه» هنوز وارد نشده است"));
        Assert.Empty(Refused(c, ("نوع مرخصی", Choice(c, "نوع مرخصی", "استعلاجی")), ("نتیجه", Choice(c, "نتیجه", "نامناسب"))));
    }

    /// <summary>A condition of the process over it does not take it for granted: a case that never asked it has none.</summary>
    [Fact]
    public async Task A_decision_over_it_does_not_take_it_for_granted()
    {
        var more = Approval("b", "تأیید مدیر", Person("احمدی"));
        more.OnlyIf = When("مبلغ خسارت", "gt", "۵ میلیون ریال");
        var c = await Compile(Plan("حادثه", [Task("a", "بررسی", Person("احمدی")), more], Field("خسارت مالی دارد", "checkbox", false, "start"), Only("مبلغ خسارت", "currency", "[خسارت مالی دارد] = بله")));
        Clean(c);
        var key = FieldOf(c, "مبلغ خسارت").Key;
        Assert.StartsWith($"typeof {key} !== \"undefined\" && {key} != null", Model(c).Flows.Values.Single(f => f.Expression?.Contains(key) == true).Expression!);
    }
}
