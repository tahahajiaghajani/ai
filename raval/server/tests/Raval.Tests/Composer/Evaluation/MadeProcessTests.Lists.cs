using Raval.Tests.Infrastructure;
using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>Processes told as a list of works in one line, with more said after it, played to their end: the last stage is done in every case, and nothing is asked once it is over.</summary>
public partial class MadeProcessTests
{
    /// <summary>Whoever a case comes to, step by step, by what the preview calls them.</summary>
    private static async Task<List<string>> Comes(MadeProcess p, Guid id, string? refused = null)
    {
        var done = await p.Play(id, (step, before) => step == refused && before == 0);
        Assert.Equal("completed", await p.Status(id));
        return [.. done.Select(d => p.Made.Steps.First(s => s.Id == d.Step).Actor ?? "")];
    }

    [DbFact]
    public async Task A_numbered_list_then_a_condition_pays_every_approved_loan()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "فرایند وام: کارمند مبلغ وام و تعداد اقساط را ثبت می‌کند. مراحل: ۱- تأیید مدیر مستقیم ۲- تأیید رئیس شعبه ۳- پرداخت توسط اداره مالی. اگر مبلغ وام بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند.");
        // a loan of 20 million tomans, approved by both, is paid as one of 200 million is
        foreach (var rials in new[] { 200_000_000L, 2_000_000_000L })
            Assert.Contains("کارکنان اداره مالی", await Comes(p, await p.Start(starter, MadeProcess.Labels(("مبلغ وام", rials), ("تعداد اقساط", 12)))));
    }

    [DbFact]
    public async Task A_refusal_said_after_a_numbered_list_pays_the_approved_not_the_refused()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند مبلغ وام و علت را ثبت می‌کند. مراحل بعد: ۱- تأیید مدیر مستقیم ۲- تأیید مدیر منابع انسانی ۳- واریز توسط اداره مالی. در صورت رد درخواست، به کارمند پیامک می‌شود.");
        var hr = p.Made.Steps.First(s => s.Kind == StepKinds.Approval && s.Name.Contains("منابع انسانی")).Id;
        Assert.Contains("کارکنان اداره مالی", await Comes(p, await p.Start(starter)));
        Assert.DoesNotContain("کارکنان اداره مالی", await Comes(p, await p.Start(starter), refused: hr));
    }

    [DbFact]
    public async Task What_the_requester_enters_after_a_list_is_not_asked_after_the_payment()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "ثبت درخواست تنخواه (کارمند) ← تأیید (مدیر مستقیم) ← پرداخت (مسئول تدارکات). کارمند مبلغ و شرح هزینه را وارد می‌کند.");
        var done = await p.Play(await p.Start(starter));
        Assert.DoesNotContain(done, d => d.By == starter);
        Assert.Equal(2, done.Count);
    }
}
