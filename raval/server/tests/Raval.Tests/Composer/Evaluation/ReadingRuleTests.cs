using System.Runtime.CompilerServices;
using Raval.Modules.Composer.Reading;
using Raval.Modules.Forms.Services;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>One wording at a time (<c>readings/rules.txt</c>): what the rules make of it, line by line.</summary>
public class ReadingRuleTests
{
    private static readonly Lazy<Dictionary<string, (string Text, List<string> Instructions, List<string> Plan)>> Rules = new(() => Load());

    private static Dictionary<string, (string, List<string>, List<string>)> Load([CallerFilePath] string source = "")
    {
        var file = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "readings", "rules.txt");
        var found = new Dictionary<string, (string, List<string>, List<string>)>(StringComparer.Ordinal);
        foreach (var block in File.ReadAllText(file).ReplaceLineEndings("\n").Split("\n## ").Skip(1))
        {
            var lines = block.TrimEnd('\n').Split('\n');
            found.Add(lines[0], (string.Join('\n', lines.Skip(1).Where(l => !l.StartsWith(">> ", StringComparison.Ordinal) && !l.StartsWith("= ", StringComparison.Ordinal))).Trim('\n'),
                [.. lines.Where(l => l.StartsWith(">> ", StringComparison.Ordinal)).Select(l => l[3..])], [.. lines.Where(l => l.StartsWith("= ", StringComparison.Ordinal)).Select(l => l[2..].TrimEnd())]));
        }
        return found;
    }

    public static TheoryData<string> Names => [.. Rules.Value.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void A_wording_is_read_as_it_is_meant(string name)
    {
        var (text, instructions, plan) = Rules.Value[name];
        var reading = new ProcessReading(text, instructions, ReadingEvaluationTests.Names);
        var read = ReadingPlanner.Make(reading);
        // («noted»: what the plan cannot hold is told)
        if (plan.Contains("noted")) Assert.NotEmpty(read!.Notes);
        Assert.Equal(string.Join('\n', plan.Where(l => l != "noted")), string.Join('\n', PlanLines.Of(reading, read)));
    }

    /// <summary>What a step is called: the work and what it is done on; who does it only where the text names no more, and then so that it is not
    /// read as what is worked on («نصب میز خدمت»).</summary>
    [Theory]
    [InlineData("کارمند درخواست را ثبت می‌کند. میز خدمت فناوری اطلاعات نصب می‌کند.", "نصب توسط میز خدمت فناوری اطلاعات")]
    [InlineData("کارمند درخواست را ثبت می‌کند. اداره حقوقی بررسی می‌کند.", "بررسی اداره حقوقی")]
    [InlineData("کارمند درخواست را ثبت می‌کند. مسئول تدارکات ظرف سه روز کاری صورت اموال باجه را تهیه می‌کند.", "تهیه صورت اموال باجه")]
    [InlineData("کارمند درخواست را ثبت می‌کند. مسئولیت بررسی گزارش بر عهده اداره بازرسی است.", "بررسی گزارش")]
    [InlineData("کارمند درخواست را ثبت می‌کند. اداره مالی پرداخت حق بیمه را انجام می‌دهد.", "پرداخت حق بیمه")]
    [InlineData("کارمند درخواست را ثبت می‌کند. یک نفر که مهارت حقوق قراردادها را در سطح ۳ یا بالاتر دارد، پیش‌نویس قرارداد را بارگذاری می‌کند.", "بارگذاری پیش‌نویس قرارداد")]
    [InlineData("کارمند درخواست را ثبت می‌کند. رئیس شعبه تأیید می‌کند.", "تأیید رئیس شعبه")]
    [InlineData("کارمند درخواست را ثبت می‌کند. کارشناس حقوقی نظر حقوقی را ثبت می‌کند.", "ثبت نظر حقوقی")]
    public void A_step_is_named_by_its_work(string text, string name)
    {
        var reading = new ProcessReading(text, null, ReadingEvaluationTests.Names);
        Assert.Equal(name, Assert.Single(ReadingPlanner.Make(reading)!.Plan.Steps).Name);
    }

    /// <summary>What is asked for names the process, also where only its kinds follow («برای مرخصی درخواست می‌دهد: استحقاقی، …») and where the start is told last.</summary>
    [Theory]
    [InlineData("کارمند برای مرخصی درخواست می‌دهد: استحقاقی، استعلاجی یا بدون حقوق. درخواست استحقاقی را مدیر مستقیم تأیید می‌کند، استعلاجی را کارشناس منابع انسانی و بدون حقوق را مدیر منابع انسانی.", "درخواست مرخصی")]
    [InlineData("مدیر مستقیم درخواست مرخصی را تأیید می‌کند و کارشناس منابع انسانی آن را ثبت می‌کند. کارمند درخواست مرخصی را با تاریخ شروع و تاریخ پایان ثبت می‌کند.", "درخواست مرخصی")]
    public void A_process_is_named_by_what_is_asked_for(string text, string name) =>
        Assert.Equal(name, ReadingPlanner.Make(new ProcessReading(text, null, ReadingEvaluationTests.Names))!.Plan.Name);

    /// <summary>The first word of a label says what it is, whatever it is about.</summary>
    [Theory]
    [InlineData("تعداد همراهان", "number")]
    [InlineData("تاریخ تماس با مشتری", "date")]
    [InlineData("علت تغییر شماره همراه", "textarea")]
    [InlineData("نظر حقوقی", "textarea")]
    [InlineData("شرح درخواست حقوق", "textarea")]
    [InlineData("تصویر کارت ملی", "image")]
    [InlineData("پیش‌نویس قرارداد", "file")]
    [InlineData("شماره کارت پرسنلی", null)]
    [InlineData("نوع پرداخت", null)]
    [InlineData("مبلغ وام", "currency")]
    [InlineData("کد ملی", "nationalCode")]
    [InlineData("شماره همراه", "mobile")]
    public void A_label_says_its_type(string label, string? type) => Assert.Equal(type, FormAi.Suggest(label).Type);

    /// <summary>A field that holds a national code, an IBAN or a bank card is sensitive whatever its type and whatever else it holds; one
    /// about it is not.</summary>
    [Theory]
    [InlineData("کد ملی", true)]
    [InlineData("نام و کد ملی ضامن", true)]
    [InlineData("نام و شماره شبای فروشنده", true)]
    [InlineData("شماره‌شبا", true)]
    [InlineData("تصویر کارت بانکی", true)]
    [InlineData("شماره کارت", true)]
    [InlineData("شماره کارت بانکی مهمان", true)]
    [InlineData("تاریخ تولد و کد ملی", true)]
    [InlineData("متن درخواست تغییر شماره شبا", true)]
    [InlineData("تاریخ انقضای کارت بانکی", false)]
    [InlineData("علت مسدودی شماره کارت", false)]
    [InlineData("تعداد کارت بانکی", false)]
    [InlineData("نوع کارت بانکی", false)]
    [InlineData("شماره کارت پرسنلی", false)]
    [InlineData("شناسه ملی شرکت", false)]
    [InlineData("مبلغ وام", false)]
    public void A_label_says_whether_it_holds_an_identifier(string label, bool sensitive)
    {
        Assert.Equal(sensitive, FormAi.Suggest(label).Sensitive);
        var field = FormAi.Field(label, "text", null, false, [], null, []);
        Assert.Equal((sensitive, sensitive), (field["sensitive"]?.GetValue<bool>() == true, field["mask"] is not null));
    }
}
