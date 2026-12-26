using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Modules.Forms.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>What never reaches a model from the organisation (docs/spec/COMPOSER.md §2, §3.3): names of people the description did not
/// name, and what a field marked sensitive may hold; and the mark of a field taken from a form stays whatever becomes of the form.</summary>
public class PrivateToModelTests
{
    private static JsonObject Secret(params string[] options) => new()
    {
        ["sensitive"] = true, ["mask"] = "all",
        ["options"] = new JsonArray([.. options.Select((o, i) => (JsonNode?)new JsonObject { ["value"] = "o" + (i + 1), ["label"] = o })]),
    };

    [Fact]
    public async Task The_critic_reads_whom_a_notice_is_for_in_the_descriptions_words()
    {
        var plan = Plan("درخواست وام",
        [
            Task("s1", "بررسی کارشناس", Person("احمدی")),
            new PlanStep { Id = "s2", Name = "اطلاع به مدیر اداره مالی", Kind = StepKinds.Notify, Notice = new PlanNotice { To = new PlanActor { Text = "مدیر اداره مالی", Kind = ActorKinds.Person, Name = "احمدی" }, Message = "وام" } },
            new PlanStep { Id = "s3", Name = "اطلاع به متقاضی", Kind = StepKinds.Notify, Notice = new PlanNotice { To = new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator }, Message = "وام" } },
        ], Field("مبلغ وام"));
        var c = await Compile(plan);
        // the preview shows whom the directory found …
        Assert.Equal("احمد احمدی", c.Steps.Single(s => s.Id == "s2").Actor);
        // … the model the words of the description
        var summary = ComposerAgents.Summary(c, plan);
        Assert.DoesNotContain("احمد احمدی", summary);
        Assert.Contains("«اطلاع به مدیر اداره مالی» (اطلاع‌رسانی) — انجام‌دهنده: مدیر اداره مالی", summary);
        Assert.Contains("انجام‌دهنده: آغازکنندهٔ درخواست", summary);
    }

    [Fact]
    public void What_a_sensitive_field_may_hold_is_in_no_hint()
    {
        var catalog = Catalog(fields:
        [
            Known("سابقه کیفری", "record", "select", Secret("محکومیت مالی", "محکومیت جزایی"), "پرونده پرسنلی"),
            Known("نوع استخدام", "contract", "select", new JsonObject { ["options"] = new JsonArray(new JsonObject { ["value"] = "a", ["label"] = "قراردادی" }) }, "پرونده پرسنلی"),
        ]);
        var hints = CatalogHints.ForForms(catalog, "سابقه کیفری و نوع استخدام کارمند ثبت شود", 2000);
        Assert.Contains("فیلد: سابقه کیفری (select، حساس)", hints);
        Assert.DoesNotContain("محکومیت", hints);
        Assert.Contains("قراردادی", hints);
    }

    private static CatalogSnapshot WithForm() => Catalog(forms:
    [
        CatalogForm("personnel-file", "پرونده پرسنلی", "form", CatalogField("fullName", "نام"),
            CatalogField("record", "سابقه کیفری", "select", definition: Secret("محکومیت مالی", "محکومیت جزایی"))),
    ]);

    /// <summary>A form of the organisation the text names is in the plan with its fields; the plan is stored, so what is private of them must
    /// not be in it, and their mark must be.</summary>
    [Fact]
    public async Task A_field_taken_from_a_form_keeps_its_mark_when_the_form_is_gone()
    {
        var plan = Plan("پرونده پرسنلی", [Task("s1", "بررسی کارشناس", Person("احمدی"))]);
        Assert.True(KnownForms.AtStart(plan, WithForm(), "کارمند پرونده پرسنلی را ثبت می‌کند"));
        var field = plan.Forms[0].Sections[0].Fields.Single(f => f.Label == "سابقه کیفری");
        Assert.True(field.Sensitive);
        Assert.Empty(field.Options);
        Assert.DoesNotContain("محکومیت", PlanParser.FormsJson(plan).ToJsonString(ComposerJson.Options));

        // reused as it is while they may see it
        var reused = await Compile(plan, WithForm());
        Assert.Equal(("existing", true), (reused.Forms[0].Status, FieldOf(reused, "سابقه کیفری").Sensitive));

        // deleted, or no longer theirs to see: a new form, its field as private as it was
        var gone = await Compile(plan, Catalog());
        Assert.Equal("new", gone.Forms[0].Status);
        Assert.True(FieldOf(gone, "سابقه کیفری").Sensitive);
        var made = SchemaFields(gone.Forms[0].Schema!).Single(f => J.Str(f, "label") == "سابقه کیفری");
        Assert.True(J.Bool(made, "sensitive"));
        Assert.NotNull(J.Str(made, "mask"));
    }

    [Fact]
    public void A_model_cannot_say_a_field_is_from_a_private_form()
    {
        var plan = Plan("الف", [Task("s1", "بررسی", Person("احمدی"))]);
        var forms = PlanParser.Forms(JsonNode.Parse("""{"forms":[{"ref":"case","title":"فرم","role":"case","sections":[{"fields":[{"label":"رنگ","type":"text","sensitive":true}]}]}]}""")!, plan);
        Assert.False(Assert.Single(forms!).Sections[0].Fields[0].Sensitive);
    }
}
