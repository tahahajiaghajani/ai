using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Modules.Composer.Store;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>The person's own words beside each step of the preview (docs/spec/COMPOSER.md §7): found by the words they share, as they were written.</summary>
public class SaidInTests
{
    private static PlanStep Step(string id, string name, string? actor = null, params string[] fills) =>
        new() { Id = id, Name = name, Actor = actor is null ? null : new PlanActor { Text = actor }, Fills = [.. fills] };

    private static Dictionary<string, string> Of(string description, IReadOnlyList<string> instructions, params PlanStep[] steps) =>
        SaidIn.Of(new ComposerPlan { Steps = [.. steps] }, description, instructions);

    [Fact]
    public void A_step_is_found_by_its_name_who_does_it_and_what_is_entered()
    {
        var said = Of("کارمند درخواست خرید را با نام کالا ثبت می‌کند. مدیر مالی بودجه را بررسی می‌کند؛ کارپرداز کالا را می‌خرد و شماره فاکتور را وارد می‌کند.\nدر پایان به کارمند پیامک می‌رود.", [],
            Step("s1", "بررسی بودجه", "مدیر مالی"), Step("s2", "خرید کالا", "کارپرداز", "شماره فاکتور"));
        Assert.Equal("مدیر مالی بودجه را بررسی می‌کند", said["s1"]);
        Assert.Equal("کارپرداز کالا را می‌خرد و شماره فاکتور را وارد می‌کند", said["s2"]);
    }

    [Fact]
    public void Of_a_long_sentence_only_the_part_that_says_it_is_shown()
    {
        const string text = "کارمند درخواست خرید را با نام کالا، تعداد و دلیل نیاز ثبت می‌کند و مدیر مستقیم آن را تأیید می‌کند و بعد کارپرداز از سه فروشنده استعلام قیمت می‌گیرد و پیش‌فاکتورها را بارگذاری می‌کند و در پایان مدیر مالی پرداخت را تأیید می‌کند";
        var said = Of(text, [], Step("s1", "استعلام قیمت", "کارپرداز"), Step("s2", "تأیید پرداخت", "مدیر مالی"));
        Assert.Equal("بعد کارپرداز از سه فروشنده استعلام قیمت می‌گیرد", said["s1"]);
        Assert.Equal("در پایان مدیر مالی پرداخت را تأیید می‌کند", said["s2"]);
    }

    [Fact]
    public void What_a_later_instruction_says_is_quoted_and_what_nobody_said_is_not()
    {
        var said = Of("کارمند علت را ثبت می‌کند. رئیس شعبه تأیید می‌کند.", ["کارشناس حقوقی هم قرارداد را بررسی کند."],
            Step("s1", "تأیید رئیس شعبه", "رئیس شعبه"), Step("s2", "بررسی قرارداد", "کارشناس حقوقی"), Step("s3", "بایگانی پرونده", "دبیرخانه"));
        Assert.Equal("رئیس شعبه تأیید می‌کند", said["s1"]);
        Assert.Equal("کارشناس حقوقی هم قرارداد را بررسی کند", said["s2"]);
        Assert.False(said.ContainsKey("s3"));
    }

    [Fact]
    public void A_point_in_a_number_ends_no_sentence_and_the_number_of_a_line_is_no_part_of_it()
    {
        var said = Of("1. کارمند مبلغ را ثبت می‌کند.\n2. برای مبلغ بیشتر از 2.5 میلیارد تومان کمیته اعتباری تصمیم می‌گیرد.", [], Step("s1", "تصمیم کمیته اعتباری", "کمیته اعتباری"));
        Assert.Equal("برای مبلغ بیشتر از 2.5 میلیارد تومان کمیته اعتباری تصمیم می‌گیرد", said["s1"]);
    }

    /// <summary>What the rules read a step from decides where it was said, whatever plain words they read it in; a model's plan has none.</summary>
    [Fact]
    public void The_words_a_step_was_read_from_come_before_its_name()
    {
        const string text = "پشتیبان بررسی می‌کند. اگر توانست راه‌حل را می‌نویسد، وگرنه به کارشناس ارشد می‌دهد. کارشناس ارشد راه‌حل را می‌نویسد.";
        var plan = new ComposerPlan { Steps = [Step("s1", "نوشتن راه‌حل", "پشتیبان", "راه‌حل")] };
        Assert.Equal("اگر توانست راه‌حل را می‌نویسد، وگرنه به کارشناس ارشد می‌دهد", SaidIn.Of(plan, text, [], new Dictionary<string, string> { ["s1"] = "اگر توانست راه‌حل را می‌نویسد" })["s1"]);

        var preview = new Composition { Steps = [new ComposedStep { Id = "start" }, new ComposedStep { Id = "s1" }, new ComposedStep { Id = "s1_rework" }] };
        ComposerPipeline.Quote(preview, new ComposerState { Plan = plan, FromText = true, Quotes = new() { ["start"] = "متقاضی درخواست می‌دهد", ["s1"] = "می‌نویسد" } }, text);
        Assert.Equal(["متقاضی درخواست می‌دهد", "می‌نویسد", null], preview.Steps.Select(s => s.Said));
        // (a model's plan, or one changed by it)
        ComposerPipeline.Quote(preview, new ComposerState { Plan = plan }, text);
        Assert.Equal([null, "کارشناس ارشد راه‌حل را می‌نویسد", null], preview.Steps.Select(s => s.Said));
    }
}
