using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Services;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>«مبلغ حواله (به یورو)»، «مبلغ ارزی»: a field of money is in rials — «ریال» beside its box, the amount in words with «ریال» — so an amount in another money is a number that says
/// of what, whatever the organisation calls «مبلغ».</summary>
public class OtherMoneyTests
{
    private static async Task<JsonObject> Made(PlanField field, CatalogSnapshot? catalog = null)
    {
        var c = await Compile(Plan("حواله", [Task("a", "بررسی", Person("احمدی"))], field), catalog);
        Clean(c);
        return SchemaFields(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!).Single(f => f["label"]!.GetValue<string>() == field.Label);
    }

    private static PlanField Amount(string label, string? help, string type = "number") => new() { Label = label, Type = type, Required = true, Step = "start", Help = help };

    [Theory]
    [InlineData("مبلغ حواله", "به یورو", "number")]
    [InlineData("مبلغ", "به دلار", "number")]
    [InlineData("قیمت", "یورو", "number")]
    [InlineData("مبلغ ارزی", null, "number")]
    [InlineData("قیمت به دلار", null, "text")]
    [InlineData("معادل یورویی", null, "number")]
    // (a model's own type for it)
    [InlineData("مبلغ حواله (به درهم)", null, "currency")]
    [InlineData("مبلغ حواله", "به یورو وارد شود", "currency")]
    public async Task An_amount_in_another_money_is_a_number_of_it(string label, string? help, string type)
    {
        var amount = await Made(Amount(label, help, type));
        Assert.Equal("number", amount["type"]!.GetValue<string>());
        Assert.Null(amount["showWords"]);
        Assert.Equal(help, amount["help"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("مبلغ حواله", null)]
    [InlineData("مبلغ وام", "به ریال")]
    [InlineData("معادل ریالی مبلغ ارزی", null)]
    [InlineData("مبلغ قرارداد", "به نرخ روز دلار حساب می‌شود")]
    public async Task An_amount_in_rials_stays_money(string label, string? help) => Assert.Equal("currency", (await Made(Amount(label, help)))["type"]!.GetValue<string>());

    [Theory]
    [InlineData("نرخ تبدیل")]
    [InlineData("نرخ برابری ارز")]
    public void A_rate_of_exchange_is_no_percentage(string label) => Assert.Equal("number", FormAi.Suggest(label).Type);

    /// <summary>The organisation's own «مبلغ» is in rials: it is not taken for one in dollars, neither the field nor the form that has it.</summary>
    [Fact]
    public async Task The_organisations_field_of_money_is_not_taken_for_it()
    {
        JsonObject Rials() => new() { ["type"] = "currency", ["showWords"] = true };
        var amount = await Made(Amount("مبلغ", "به دلار"), Catalog(fields: [Known("مبلغ", "amount", "currency", Rials(), "وام"), Known("مبلغ ارز", "amount2", "currency", Rials(), "ارز")]));
        Assert.Equal(("number", "به دلار"), (amount["type"]!.GetValue<string>(), amount["help"]!.GetValue<string>()));
        Assert.Equal("currency", (await Made(Amount("مبلغ", null), Catalog(fields: [Known("مبلغ", "amount", "currency", Rials(), "وام")])))["type"]!.GetValue<string>());

        var plan = Plan("ارز مسافرتی", [Task("a", "بررسی", Person("احمدی"))], Amount("مبلغ", "به دلار"), Field("کشور مقصد", "text", true, "start"), Field("تاریخ سفر", "date", true, "start"));
        plan.Forms[0].Existing = "travel";
        var catalog = Catalog(forms: [CatalogForm("travel", "ارز مسافرتی", "form", CatalogField("amount", "مبلغ", "currency"), CatalogField("country", "کشور مقصد"), CatalogField("on", "تاریخ سفر", "date"))]);
        var asked = Assert.Single((await Compile(plan, catalog)).Questions);
        Assert.Contains("«مبلغ»", asked.Text);
        var copy = await Compile(plan, catalog, answers: [Answer(asked.Id, "new")]);
        Clean(copy);
        Assert.Equal("number", FieldOf(copy, "مبلغ").Type);
        Assert.Equal(["کشور مقصد", "تاریخ سفر", "مبلغ"], copy.Forms.Single().Fields.Select(f => f.Label));
    }
}
