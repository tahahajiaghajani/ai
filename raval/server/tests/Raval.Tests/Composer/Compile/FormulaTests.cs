using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>What nobody enters (<see cref="PlanField.Formula"/>): «مبلغ کل = تعداد × قیمت واحد» as a formula of the form builder, read-only wherever it is shown,
/// known where the last of its parts is entered, and compared like any other number.</summary>
public class FormulaTests
{
    private static PlanField Made(string label, string formula, string type = "number", string? step = null) => new() { Label = label, Type = type, Formula = formula, Step = step };

    private static IEnumerable<JsonObject> Definitions(Composition c) => c.Forms.Where(f => f.Schema is not null).SelectMany(f => SchemaFields(f.Schema!));

    private static JsonObject Definition(Composition c, string label) => Definitions(c).Single(d => d["label"]!.GetValue<string>() == label);

    private static Dictionary<string, string> Start(Composition c) => Model(c) is var m ? States(c, m, m.Nodes.Values.First(n => n.Type == "startEvent").Id) : [];
    private static Dictionary<string, string> At(Composition c, string step) => States(c, Model(c), Step(c, step).NodeId);

    /// <summary>What the form itself works out from these values, by labels.</summary>
    private static double? Works(Composition c, string label, params (string Label, JsonNode? Value)[] values)
    {
        var data = new JsonObject();
        foreach (var (l, v) in values) data[FieldOf(c, l).Key] = v;
        var schema = ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!);
        return new FormValidator(new ExprRunner(Expressions)).ApplyCalcs(schema, data)[FieldOf(c, label).Key] is { } value ? double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture) : null;
    }

    [Fact]
    public async Task A_total_is_worked_out_by_the_form_and_nobody_enters_it()
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Field("تعداد", "number", true, "start"), Field("قیمت واحد", "currency", true, "start"),
            Made("مبلغ کل", "[تعداد] * [قیمت واحد]", "currency", "start")));
        Clean(c);
        var total = Definition(c, "مبلغ کل");
        Assert.Equal("currency", total["type"]!.GetValue<string>());
        Assert.Equal("true", total["readOnlyIf"]!.GetValue<string>());
        Assert.Equal("خودکار حساب می‌شود: «تعداد» × «قیمت واحد»", total["help"]!.GetValue<string>());
        Assert.Equal(6_000_000, Works(c, "مبلغ کل", ("تعداد", 3), ("قیمت واحد", 2_000_000)));
        Assert.Equal(0, Works(c, "مبلغ کل"));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("«مبلغ کل» را کسی وارد نمی‌کند"));
        Assert.Equal("readonly", Start(c)["مبلغ کل"]);
        Assert.Equal("required", Start(c)["تعداد"]);
    }

    /// <summary>«بیشتر از ۵۰ میلیون تومان» of a total in rials.</summary>
    [Fact]
    public async Task A_condition_reads_the_total_in_its_own_unit()
    {
        var more = Approval("b", "تأیید مدیر", Person("احمدی"));
        more.OnlyIf = When("مبلغ کل", "gt", "۵۰ میلیون تومان");
        var c = await Compile(Plan("خرید", [more, Task("a", "خرید", Person("احمدی"))], Field("تعداد", "number", true, "start"), Field("قیمت واحد", "currency", true, "start"), Made("مبلغ کل", "[تعداد] * [قیمت واحد]", "currency", "start")));
        Clean(c);
        var flow = Model(c).Flows.Values.Single(f => f.Expression?.Contains(FieldOf(c, "مبلغ کل").Key) == true).Expression!;
        Assert.True(Holds(flow, new Dictionary<string, object> { [FieldOf(c, "مبلغ کل").Key] = 500_000_001 }));
        Assert.False(Holds(flow, new Dictionary<string, object> { [FieldOf(c, "مبلغ کل").Key] = 500_000_000 }));
        Assert.False(Holds(flow, new Dictionary<string, object>()));
    }

    [Fact]
    public async Task A_total_of_marks_two_people_give_is_known_after_the_second()
    {
        var c = await Compile(Plan("ارزیابی", [Task("a", "ارزیابی فنی", Person("احمدی"), "امتیاز فنی"), Task("b", "ارزیابی مالی", Person("احمدی"), "امتیاز مالی", "مجموع امتیاز"), Task("z", "ثبت", Person("احمدی"))],
            Field("عنوان", "text", true, "start"), Field("امتیاز فنی", "number", true, "a"), Field("امتیاز مالی", "number", true, "b"), Made("مجموع امتیاز", "[امتیاز فنی] + [امتیاز مالی]")));
        Clean(c);
        Assert.Equal(["hidden", "hidden", "readonly", "readonly"], new[] { Start(c), At(c, "a"), At(c, "b"), At(c, "z") }.Select(s => s["مجموع امتیاز"]));
        Assert.Equal(70, Works(c, "مجموع امتیاز", ("امتیاز فنی", 40), ("امتیاز مالی", 30)));
    }

    /// <summary>«اگر بیشتر از ۴ ساعت بود»: from one time to another, over midnight too.</summary>
    [Theory]
    [InlineData("08:30", "13:00", 4.5)]
    [InlineData("08:00", "12:00", 4)]
    [InlineData("22:30", "06:00", 7.5)]
    [InlineData("08:00", null, 0)]
    public async Task Hours_between_two_times(string from, string? to, double hours)
    {
        var more = Approval("b", "تأیید مدیر", Person("احمدی"));
        more.OnlyIf = When("تعداد ساعت", "gt", "۴ ساعت");
        var c = await Compile(Plan("اضافه‌کار", [more, Task("a", "محاسبه", Person("احمدی"))], Field("ساعت شروع", "time", true, "start"), Field("ساعت پایان", "time", true, "start"), Made("تعداد ساعت", "[ساعت پایان] - [ساعت شروع]", step: "start")));
        Clean(c);
        Assert.Equal(hours, Works(c, "تعداد ساعت", ("ساعت شروع", from), ("ساعت پایان", to)));
        var flow = Model(c).Flows.Values.Single(f => f.Expression?.Contains(FieldOf(c, "تعداد ساعت").Key) == true).Expression!;
        Assert.Equal(hours > 4, Holds(flow, new Dictionary<string, object> { [FieldOf(c, "تعداد ساعت").Key] = hours }));
    }

    [Fact]
    public async Task Times_are_only_taken_from_one_another()
    {
        var c = await Compile(Plan("اضافه‌کار", [Task("a", "محاسبه", Person("احمدی"))], Field("ساعت شروع", "time", true, "start"), Field("ساعت پایان", "time", true, "start"), Made("تعداد ساعت", "[ساعت پایان] * [ساعت شروع]", step: "start")));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«تعداد ساعت» محاسباتی نشد"));
    }

    [Theory]
    [InlineData("[تاریخ پایان] - [تاریخ شروع] + 1", 5)]
    [InlineData("[تاریخ پایان] - [تاریخ شروع]", 4)]
    public async Task Days_are_counted_from_one_date_to_the_other(string formula, int days)
    {
        var c = await Compile(Plan("مرخصی", [Task("a", "ثبت", Person("احمدی"))], Field("تاریخ شروع", "date", true, "start"), Field("تاریخ پایان", "date", true, "start"), Made("تعداد روز", formula, step: "start")));
        Clean(c);
        Assert.Equal(days, Works(c, "تعداد روز", ("تاریخ شروع", "2025-03-20"), ("تاریخ پایان", "2025-03-24")));
        Assert.Equal(0, Works(c, "تعداد روز", ("تاریخ شروع", "2025-03-20")));
    }

    [Theory]
    [InlineData("[مبلغ] * 9 / 100", 90)]
    [InlineData("[مبلغ] * [درصد تخفیف]", 100)]
    [InlineData("[مبلغ] / [تعداد]", 333)]
    [InlineData("([مبلغ] + 200) / 2", 600)]
    public async Task Shares_quotients_and_averages_are_worked_out(string formula, double result)
    {
        var c = await Compile(Plan("فاکتور", [Task("a", "ثبت", Person("احمدی"))], Field("مبلغ", "currency", true, "start"), Field("درصد تخفیف", "percent", true, "start"), Field("تعداد", "number", true, "start"), Made("حاصل", formula, "currency", "start")));
        Clean(c);
        Assert.Equal(result, Works(c, "حاصل", ("مبلغ", 1000), ("درصد تخفیف", 10), ("تعداد", 3)));
        // (nothing is divided by nothing)
        Assert.Equal(formula.Contains("تعداد") ? 0 : result, Works(c, "حاصل", ("مبلغ", 1000), ("درصد تخفیف", 10)));
    }

    /// <summary>What cannot be worked out is entered as any other, and the person is told why.</summary>
    [Theory]
    [InlineData("[تعداد] * [نرخ]", "«نرخ» در فرم")]
    [InlineData("[تعداد] * [عنوان]", "«عنوان» عدد نیست")]
    [InlineData("[تعداد] ** 2 $", "خوانا نیست")]
    [InlineData("[تعداد] *", "")]
    [InlineData("[مبلغ کل] + [تعداد]", "به خودش برمی‌گردد")]
    [InlineData("2 + 2", "از هیچ اطلاعاتی")]
    public async Task What_cannot_be_worked_out_is_entered(string formula, string why)
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Field("عنوان", "text", true, "start"), Field("تعداد", "number", true, "start"), Made("مبلغ کل", formula, "currency", "start")));
        Clean(c);
        Assert.Null(Definition(c, "مبلغ کل")["calc"]);
        Assert.Equal("editable", Start(c)["مبلغ کل"]);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«مبلغ کل» محاسباتی نشد") && i.Message.Contains(why));
    }

    [Fact]
    public async Task One_formula_may_read_another_and_two_may_not_read_each_other()
    {
        var c = await Compile(Plan("فاکتور", [Task("a", "ثبت", Person("احمدی"))], Field("مبلغ", "currency", true, "start"), Made("قابل پرداخت", "[مبلغ] + [مالیات]", "currency", "start"), Made("مالیات", "[مبلغ] * 10 / 100", "currency", "start")));
        Clean(c);
        Assert.Equal(1100, Works(c, "قابل پرداخت", ("مبلغ", 1000)));
        c = await Compile(Plan("فاکتور", [Task("a", "ثبت", Person("احمدی"))], Field("مبلغ", "currency", true, "start"), Made("قابل پرداخت", "[مبلغ] + [مالیات]", "currency", "start"), Made("مالیات", "[قابل پرداخت] * 10 / 100", "currency", "start")));
        Clean(c);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("به خودش برمی‌گردد"));
        Assert.Single(Definitions(c), d => d["calc"] is not null);
    }

    [Fact]
    public async Task What_is_worked_out_from_a_sensitive_number_is_sensitive_too()
    {
        var pay = Field("حقوق پایه", "currency", true, "start");
        pay.Sensitive = true;
        var c = await Compile(Plan("وام", [Task("a", "ثبت", Person("احمدی"))], pay, Field("مزایا", "currency", true, "start"), Made("جمع حقوق", "[حقوق پایه] + [مزایا]", "currency", "start")));
        Clean(c);
        Assert.True(Definition(c, "جمع حقوق")["sensitive"]!.GetValue<bool>());
    }

    /// <summary>«تعداد تأییدشده نباید از تعداد درخواستی بیشتر باشد»: checked where it is entered, in words the person reads.</summary>
    [Theory]
    [InlineData("number", "<=", 5, 5, true)]
    [InlineData("number", "<=", 5, 6, false)]
    [InlineData("number", ">", 5, 5, false)]
    [InlineData("date", ">=", "2026-03-01", "2026-03-01", true)]
    [InlineData("date", ">=", "2026-03-01", "2026-02-28", false)]
    [InlineData("date", "<", "2026-03-01", "2026-02-28", true)]
    public async Task A_value_is_held_to_another_of_its_form(string type, string op, object other, object value, bool holds)
    {
        var c = await Compile(Plan("کالا", [Task("a", "ثبت", Person("احمدی"))], Field("اولی", type, true, "start"), new PlanField { Label = "دومی", Type = type, Required = true, Step = "start", Check = $"{op} [اولی]" }));
        Clean(c);
        var schema = ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!);
        var errors = new FormValidator(new ExprRunner(Expressions)).Validate(schema, new JsonObject { [FieldOf(c, "اولی").Key] = JsonValue.Create(other), [FieldOf(c, "دومی").Key] = JsonValue.Create(value) }, null);
        Assert.Equal(holds, errors.Count == 0);
        if (!holds) Assert.Contains("«دومی»", errors[FieldOf(c, "دومی").Key][0]);
        Assert.Contains("«اولی»", Assert.Single(FieldOf(c, "دومی").Settings));
        // (nothing to hold it to yet)
        Assert.DoesNotContain(FieldOf(c, "دومی").Key, new FormValidator(new ExprRunner(Expressions)).Validate(schema, new JsonObject { [FieldOf(c, "دومی").Key] = JsonValue.Create(value) }, null).Keys);
    }

    [Fact]
    public async Task What_is_held_to_nothing_of_its_kind_is_told()
    {
        var c = await Compile(Plan("کالا", [Task("a", "ثبت", Person("احمدی"))], Field("عنوان", "text", true, "start"), new PlanField { Label = "تعداد", Type = "number", Step = "start", Check = "<= [عنوان]" }, new PlanField { Label = "مدت", Type = "number", Step = "start", Check = "<= [سقف]" }));
        Clean(c);
        Assert.Equal(2, c.Issues.Count(i => i.Severity == ComposerIssue.Warning && i.Message.Contains("سنجیده نمی‌شود")));
        Assert.Null(Definition(c, "تعداد")["validation"]);
    }

    /// <summary>«تاریخ شروع مرخصی» and «تاریخ پایان مرخصی» are the two ends of one thing: the end is not before the beginning, said or not.</summary>
    [Fact]
    public async Task The_end_of_a_thing_is_not_before_its_beginning()
    {
        var c = await Compile(Plan("مرخصی", [Task("a", "ثبت", Person("احمدی"))], Field("تاریخ شروع مرخصی", "date", true, "start"), Field("تاریخ پایان مرخصی", "date", true, "start"), Field("تاریخ پایان قرارداد", "date", true, "start")));
        Clean(c);
        Assert.Equal("«تاریخ پایان مرخصی» نباید پیش از «تاریخ شروع مرخصی» باشد.", Definition(c, "تاریخ پایان مرخصی")["validation"]!["exprMessage"]!.GetValue<string>());
        Assert.Null(Definition(c, "تاریخ پایان قرارداد")["validation"]);
        Assert.Null(Definition(c, "تاریخ شروع مرخصی")["validation"]);
    }

    /// <summary>The other settings of a field: how long a text, what stands there at first.</summary>
    [Fact]
    public async Task Lengths_and_first_values_are_put_on_the_field()
    {
        var c = await Compile(Plan("انتقال", [Task("a", "ثبت", Person("احمدی"))],
            new PlanField { Label = "دلیل", Type = "textarea", Required = true, Step = "start", MinLength = 50, MaxLength = 500 },
            new PlanField { Label = "فوریت", Type = "select", Options = ["عادی", "فوری"], Step = "start", Default = "عادی" },
            new PlanField { Label = "تعداد نسخه", Type = "number", Step = "start", Default = "۱", Min = 1 },
            new PlanField { Label = "تاریخ درخواست", Type = "date", Step = "start", Default = "امروز" },
            new PlanField { Label = "نیاز به پذیرایی", Type = "checkbox", Step = "start", Default = "بله" },
            new PlanField { Label = "کد ملی", Type = "nationalCode", Step = "start", MinLength = 10, MaxLength = 10 }));
        Clean(c);
        Assert.Equal((50, 500), (Definition(c, "دلیل")["validation"]!["minLength"]!.GetValue<int>(), Definition(c, "دلیل")["validation"]!["maxLength"]!.GetValue<int>()));
        var urgency = Definition(c, "فوریت");
        Assert.Equal(urgency["options"]![0]!["value"]!.GetValue<string>(), urgency["default"]!.GetValue<string>());
        Assert.Equal(1, Definition(c, "تعداد نسخه")["default"]!.GetValue<decimal>());
        Assert.Equal(1, Definition(c, "تعداد نسخه")["validation"]!["min"]!.GetValue<decimal>());
        Assert.Equal("today()", Definition(c, "تاریخ درخواست")["defaultExpr"]!.GetValue<string>());
        Assert.True(Definition(c, "نیاز به پذیرایی")["default"]!.GetValue<bool>());
        // whoever checks the draft reads them in words
        Assert.Equal(["از ۵۰ تا ۵۰۰ نویسه"], FieldOf(c, "دلیل").Settings);
        Assert.Equal(["در آغاز: عادی"], FieldOf(c, "فوریت").Settings);
        Assert.Equal(["دست‌کم ۱", "در آغاز: ۱"], FieldOf(c, "تعداد نسخه").Settings);
        Assert.Equal(["در آغاز: امروز"], FieldOf(c, "تاریخ درخواست").Settings);
        Assert.Empty(FieldOf(c, "کد ملی").Settings);
        // (a national code has a check of its own)
        Assert.Null(Definition(c, "کد ملی")["validation"]?["minLength"]);
        Assert.DoesNotContain(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Code?.StartsWith("lint:", StringComparison.Ordinal) != true);
    }

    [Fact]
    public async Task A_first_value_that_is_none_of_the_choices_is_told_and_left_out()
    {
        var c = await Compile(Plan("خرید", [Task("a", "ثبت", Person("احمدی"))], new PlanField { Label = "فوریت", Type = "select", Options = ["عادی", "فوری"], Step = "start", Default = "خیلی فوری" }));
        Clean(c);
        Assert.Null(Definition(c, "فوریت")["default"]);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«خیلی فوری»"));
    }
}
