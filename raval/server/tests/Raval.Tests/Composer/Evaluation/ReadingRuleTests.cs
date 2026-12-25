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
        Assert.Equal(string.Join('\n', plan), string.Join('\n', PlanLines.Of(reading, ReadingPlanner.Make(reading))));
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
}
