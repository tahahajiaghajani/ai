using System.Text.Json.Nodes;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A table of a form (<see cref="PlanField.Columns"/>): «جدول هزینه‌ها (تاریخ، شرح، مبلغ)» as the form builder's repeating table — typed columns, what each row
/// comes to, and its totals, which the form works out and the process compares.</summary>
public class TableTests
{
    private static PlanField Table(string label, params PlanField[] columns) => new() { Label = label, Type = "grid", Required = true, Step = "start", Columns = [.. columns] };

    private static PlanField Expenses() => Table("جدول هزینه‌ها", Field("تاریخ", "date", true), Field("شرح هزینه", "text", true), Field("مبلغ", "currency", true), Field("تصویر فاکتور", "image"));

    private static PlanField Items() => Table("اقلام", Field("نام کالا", "text", true), Field("تعداد", "number", true), Field("قیمت واحد", "currency", true),
        new PlanField { Label = "مبلغ ردیف", Type = "currency", Formula = "[تعداد] * [قیمت واحد]" });

    private static JsonObject Definition(Composition c, string label) =>
        c.Forms.Where(f => f.Schema is not null).SelectMany(f => SchemaFields(f.Schema!)).Single(d => d["label"]!.GetValue<string>() == label);

    private static Dictionary<string, JsonObject> Columns(Composition c, string table) => ((JsonArray)Definition(c, table)["components"]!).OfType<JsonObject>().ToDictionary(x => x["label"]!.GetValue<string>());

    private static double Number(JsonNode? value) => double.Parse(value!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    private static JsonObject Worked(Composition c, JsonObject data) =>
        new FormValidator(new ExprRunner(Expressions)).ApplyCalcs(ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!), data);

    [Fact]
    public async Task A_table_is_made_with_a_column_of_its_own_kind_for_each_thing_a_row_holds()
    {
        var c = await Compile(Plan("مأموریت", [Task("a", "بررسی", Person("احمدی"))], Field("شهر مقصد", "text", true, "start"), Expenses()));
        Clean(c);
        var table = Definition(c, "جدول هزینه‌ها");
        Assert.Equal("grid", table["type"]!.GetValue<string>());
        // (a table that must be filled has a row)
        Assert.Equal(1, table["minRows"]!.GetValue<int>());
        var columns = Columns(c, "جدول هزینه‌ها");
        Assert.Equal(["تاریخ:date", "شرح هزینه:textarea", "مبلغ:currency", "تصویر فاکتور:image"], columns.Select(x => $"{x.Key}:{x.Value["type"]!.GetValue<string>()}"));
        Assert.True(columns["مبلغ"]["required"]!.GetValue<bool>());
        Assert.Null(columns["تصویر فاکتور"]["required"]);
        // the money is added up under the table
        Assert.Equal([columns["مبلغ"]["key"]!.GetValue<string>()], ((JsonArray)table["totals"]!).Select(x => x!.GetValue<string>()));
        // the draft says what its rows hold
        Assert.Contains("ستون‌ها: تاریخ (تاریخ)، شرح هزینه (متن بلند)، مبلغ (مبلغ)، تصویر فاکتور (تصویر)", FieldOf(c, "جدول هزینه‌ها").Settings);
        Assert.Empty(FieldOf(c, "جدول هزینه‌ها").Options);
    }

    [Fact]
    public async Task What_each_row_comes_to_and_the_total_of_the_table_are_worked_out_by_the_form()
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Items(), new PlanField { Label = "جمع کل", Type = "currency", Step = "start", Formula = "[اقلام › مبلغ ردیف]" }));
        Clean(c);
        var columns = Columns(c, "اقلام");
        string Key(string label) => columns[label]["key"]!.GetValue<string>();
        Assert.Equal("true", columns["مبلغ ردیف"]["readOnlyIf"]!.GetValue<string>());
        Assert.Equal("خودکار حساب می‌شود: «تعداد» × «قیمت واحد»", columns["مبلغ ردیف"]["help"]!.GetValue<string>());
        var table = FieldOf(c, "اقلام").Key;
        JsonObject Row(int many, int price) => new() { [Key("نام کالا")] = "کاغذ", [Key("تعداد")] = many, [Key("قیمت واحد")] = price };
        var done = Worked(c, new JsonObject { [table] = new JsonArray(Row(2, 1_000), Row(3, 500)) });
        Assert.Equal([2_000d, 1_500d], ((JsonArray)done[table]!).Select(r => Number(r![Key("مبلغ ردیف")])));
        Assert.Equal(3_500d, Number(done[FieldOf(c, "جمع کل").Key]));
        Assert.Equal(0d, Number(Worked(c, [])[FieldOf(c, "جمع کل").Key]));
        // (the price of one is no total: only what the rows come to is)
        Assert.Equal([Key("مبلغ ردیف")], ((JsonArray)Definition(c, "اقلام")["totals"]!).Select(x => x!.GetValue<string>()));
        Assert.Equal("خودکار حساب می‌شود: جمع «مبلغ ردیف» در «اقلام»", Definition(c, "جمع کل")["help"]!.GetValue<string>());
        Assert.Contains(FieldOf(c, "اقلام").Settings, s => s.Contains("مبلغ ردیف (خودکار: «تعداد» × «قیمت واحد»)"));
    }

    /// <summary>A total in rials, compared with an amount in tomans.</summary>
    [Fact]
    public async Task A_condition_reads_the_total_of_a_table()
    {
        var more = Approval("b", "تأیید مدیر", Person("احمدی"));
        more.OnlyIf = When("جمع کل هزینه‌ها", "gt", "۵ میلیون تومان");
        var c = await Compile(Plan("مأموریت", [more, Task("a", "پرداخت", Person("احمدی"))], Expenses(), new PlanField { Label = "جمع کل هزینه‌ها", Type = "currency", Step = "start", Formula = "[جدول هزینه‌ها › مبلغ]" }));
        Clean(c);
        var key = FieldOf(c, "جمع کل هزینه‌ها").Key;
        var flow = Model(c).Flows.Values.Single(f => f.Expression?.Contains(key) == true).Expression!;
        Assert.True(Holds(flow, new Dictionary<string, object> { [key] = 50_000_001 }));
        Assert.False(Holds(flow, new Dictionary<string, object> { [key] = 50_000_000 }));
    }

    [Fact]
    public async Task A_total_over_a_column_the_table_does_not_have_is_told_and_entered()
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Items(), new PlanField { Label = "جمع وزن", Type = "number", Step = "start", Formula = "[اقلام › وزن]" }));
        Clean(c);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«جمع وزن» محاسباتی نشد"));
        Assert.Null(Definition(c, "جمع وزن")["calc"]);
    }

    /// <summary>A formula over what is no column of the row, or no number, leaves the column to be entered.</summary>
    [Theory]
    [InlineData("[تعداد] * [وزن]")]
    [InlineData("[تعداد] * [نام کالا]")]
    [InlineData("[تعداد] *")]
    public async Task A_row_formula_that_cannot_be_leaves_its_column_to_be_entered(string formula)
    {
        var table = Items();
        table.Columns[^1].Formula = formula;
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], table));
        Clean(c);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("ستون «مبلغ ردیف» جدول «اقلام» محاسباتی نشد"));
        Assert.Null(Columns(c, "اقلام")["مبلغ ردیف"]["calc"]);
    }

    /// <summary>A national code in a row is as sensitive as one in the form, and a column the organisation knows is its own.</summary>
    [Fact]
    public async Task A_column_is_as_sensitive_as_the_field_it_is_and_the_organisations_own_where_it_has_one()
    {
        var known = Known("شغل", "jobTitle", "select", new JsonObject { ["type"] = "select", ["options"] = new JsonArray(new JsonObject { ["value"] = "clerk", ["label"] = "کارمند" }, new JsonObject { ["value"] = "free", ["label"] = "آزاد" }) }, "مشتریان");
        var c = await Compile(Plan("وام", [Task("a", "بررسی", Person("احمدی"))], Field("مبلغ وام", "currency", true, "start"), Table("ضامن‌ها", Field("نام", "text", true), Field("کد ملی", "nationalCode", true), Field("شغل", "text", true))), Catalog(fields: [known]));
        Clean(c);
        var columns = Columns(c, "ضامن‌ها");
        Assert.True(columns["کد ملی"]["sensitive"]!.GetValue<bool>());
        Assert.Equal("last4", columns["کد ملی"]["mask"]!.GetValue<string>());
        Assert.Equal("jobTitle", columns["شغل"]["key"]!.GetValue<string>());
        Assert.Equal(["کارمند", "آزاد"], ((JsonArray)columns["شغل"]["options"]!).Select(o => o!["label"]!.GetValue<string>()));
        Assert.True(FieldOf(c, "ضامن‌ها").Sensitive);
    }

    /// <summary>The columns' keys are none of the form's: a row's formula reads its own row.</summary>
    [Fact]
    public async Task A_column_named_as_a_field_of_the_form_has_a_key_of_its_own()
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Field("تعداد", "number", true, "start"), Items()));
        Clean(c);
        Assert.NotEqual(FieldOf(c, "تعداد").Key, Columns(c, "اقلام")["تعداد"]["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_table_without_columns_is_a_long_text()
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], Table("اقلام")));
        Clean(c);
        Assert.Equal("textarea", Definition(c, "اقلام")["type"]!.GetValue<string>());
        Assert.Contains(c.Issues, i => i.Message.Contains("ستون‌های جدول «اقلام» گفته نشده است"));
    }

    /// <summary>«تاریخ نیاز از امروز به بعد»: held to the day it is entered.</summary>
    [Theory]
    [InlineData(">=", 0, true)]
    [InlineData(">=", -1, false)]
    [InlineData(">", 0, false)]
    [InlineData(">", 1, true)]
    [InlineData("<=", 0, true)]
    [InlineData("<=", 1, false)]
    [InlineData("<", -1, true)]
    // «حداقل سه روز قبل از تاریخ شروع درخواست شود»، «حداکثر ۵ روز بعد از پایان سفر»: so long after it, or before
    [InlineData(">=", 3, true, "+ P3D")]
    [InlineData(">=", 2, false, "+ P3D")]
    [InlineData("<=", 7, true, "+ P1W")]
    [InlineData("<=", 8, false, "+ P1W")]
    [InlineData(">=", -5, true, "- P5D")]
    [InlineData(">=", -6, false, "- P5D")]
    public async Task A_date_is_held_to_the_day_it_is_entered(string op, int days, bool holds, string shift = "")
    {
        var c = await Compile(Plan("خرید", [Task("a", "خرید", Person("احمدی"))], new PlanField { Label = "تاریخ نیاز", Type = "date", Required = true, Step = "start", Check = $"{op} [امروز] {shift}".Trim() }));
        Clean(c);
        var key = FieldOf(c, "تاریخ نیاز").Key;
        var schema = ParsedSchema.Parse(c.Forms.Single(f => f.Role == FormRoles.Case).Schema!);
        var today = DateOnly.FromDateTime(Raval.Core.Persian.Jalali.ToTehran(DateTime.UtcNow));
        JsonObject On(DateOnly day) => new() { [key] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };
        var validator = new FormValidator(new ExprRunner(Expressions));
        // (a day later at midnight: asked again on the new day)
        var errors = validator.Validate(schema, On(today.AddDays(days)), null);
        if (DateOnly.FromDateTime(Raval.Core.Persian.Jalali.ToTehran(DateTime.UtcNow)) is var now && now != today) errors = validator.Validate(schema, On(now.AddDays(days)), null);
        Assert.Equal(holds, errors.Count == 0);
        Assert.Contains("امروز باشد", Assert.Single(FieldOf(c, "تاریخ نیاز").Settings));
        // a later step shows it read-only, and what is read-only is not asked again
        Assert.Empty(validator.Validate(schema, On(today.AddDays(days)), new Dictionary<string, string> { [key] = "readonly" }));
    }
}
