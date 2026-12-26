using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// The plan without a model (<see cref="HeuristicPlanner"/>): what the process agent and the composer fall back to when the rules read
/// no plan, so it reads any text the API takes in a moment.
/// </summary>
public class HeuristicPlannerTests
{
    [Fact]
    public void An_amount_condition_names_its_field_in_as_many_words_as_it_is_written()
    {
        var c = HeuristicPlanner.Condition("اگر مبلغ وام درخواستی بیش از ۵۰۰ میلیون ریال بود رئیس شعبه تأیید می‌کند");
        Assert.Equal(("مبلغ وام درخواستی", ConditionOps.Gt, "۵۰۰ میلیون ریال"), (c!.Field, c.Op, c.Value));
        // spaces of any kind and number between the words
        c = HeuristicPlanner.Condition("چنانچه  مبلغ\u00a0\u00a0کل   حداکثر ۲۰ درصد باشد");
        Assert.Equal(("مبلغ\u00a0\u00a0کل", ConditionOps.Lte, "۲۰ درصد"), (c!.Field, c.Op, c.Value));
        // up to twelve words; a comma ends it
        c = HeuristicPlanner.Condition("اگر جمع مبلغ اقساط معوق و جریمه‌های تأخیر پرونده‌های باز مشتری در شعبه‌ها بیشتر از ۳ میلیارد ریال شد");
        Assert.Equal("جمع مبلغ اقساط معوق و جریمه‌های تأخیر پرونده‌های باز مشتری در شعبه‌ها", c!.Field);
        Assert.Null(HeuristicPlanner.Condition("اگر جمع مبلغ اقساط معوق و جریمه‌های تأخیر پرونده‌های باز مشتری در همهٔ شعبه‌ها بیشتر از ۳ میلیارد ریال شد"));
        Assert.Null(HeuristicPlanner.Condition("اگر مبلغ، بیش از ۵ میلیون بود"));
    }

    /// <summary>The longest text the API takes, made to be slow: a run of spaces after «اگر» once took a processor minutes for every way of
    /// cutting it in three (the field before the comparison was any letters, spaces included).</summary>
    [Fact]
    public async Task A_text_made_to_be_slow_is_planned_in_a_moment()
    {
        var max = ComposerService.MaxDescription;
        string[] texts =
        [
            "اگر" + new string(' ', max - 8) + "تأیید",
            "اگر" + new string('\u00a0', max - 8) + "تأیید",
            "اگر " + string.Concat(Enumerable.Repeat("مبلغ  ", (max - 4) / 6)),
            string.Concat(Enumerable.Repeat("اگر ", max / 4)),
            string.Concat(Enumerable.Repeat("اگر مبلغ بیش از ", max / 16)),
            "رئیس شعبه تأیید می‌کند. اگر " + new string(' ', max - 40) + "بیش از ۵",
        ];
        var run = Task.Run(() =>
        {
            foreach (var text in texts)
            {
                HeuristicPlanner.Condition(text);
                Assert.NotEmpty(HeuristicPlanner.Plan(text, [], null, null).Steps);
            }
        });
        // (milliseconds alone; the suite runs others beside it on every processor)
        await run.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void A_plan_stops_when_its_caller_has_gone()
    {
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        Assert.Throws<OperationCanceledException>(() => HeuristicPlanner.Plan("کارمند درخواست را ثبت می‌کند. رئیس شعبه تأیید می‌کند.", [], null, null, gone.Token));
    }
}
