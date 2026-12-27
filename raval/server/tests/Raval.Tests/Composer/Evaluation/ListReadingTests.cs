using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>A process told as a list of works (<see cref="StagesText"/>): where the list begins and ends, whose each stage is, what each is called, and what a list costs.</summary>
public class ListReadingTests
{
    private static (List<string> Lines, ReadingPlanner Read) Of(string text)
    {
        var reading = new ProcessReading(text, null, ReadingEvaluationTests.Names);
        var read = ReadingPlanner.Make(reading)!;
        return (PlanLines.Of(reading, read), read);
    }

    private static string Plan(string text) => string.Join('\n', Of(text).Lines);

    /// <summary>What is said after a list told in one line is no condition of its last stage.</summary>
    [Theory]
    [InlineData("کارمند مبلغ وام و علت را ثبت می‌کند. مراحل بعد: ۱- تأیید مدیر مستقیم ۲- بررسی سوابق توسط کارشناس منابع انسانی ۳- تأیید مدیر منابع انسانی. اگر مبلغ وام بیشتر از ۱۰۰ میلیون تومان بود مدیر مالی هم تأیید می‌کند. در آخر اداره مالی وام را واریز می‌کند و به کارمند پیامک می‌شود.", "approval role مدیر منابع انسانی")]
    [InlineData("کارمند مبلغ وام و علت را ثبت می‌کند. مراحل بعد: ۱- تأیید مدیر مستقیم ۲- بررسی سوابق توسط کارشناس منابع انسانی ۳- تأیید مدیر منابع انسانی. اگر رد کرد به کارمند اطلاع داده می‌شود.", "approval role مدیر منابع انسانی")]
    [InlineData("کارمند مبلغ وام و علت را ثبت می‌کند. مراحل بعد: ۱- تأیید مدیر مستقیم ۲- تأیید مدیر منابع انسانی ۳- واریز توسط اداره مالی. در صورت رد درخواست، به کارمند پیامک می‌شود.", "task unit اداره مالی")]
    [InlineData("فرایند وام: کارمند مبلغ وام و تعداد اقساط را ثبت می‌کند. مراحل: ۱- تأیید مدیر مستقیم ۲- تأیید رئیس شعبه ۳- پرداخت توسط اداره مالی. اگر مبلغ وام بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند.", "task unit اداره مالی")]
    [InlineData("ثبت درخواست وام (مشتری) → بررسی (کارشناس اعتبارات) → پرداخت (اداره مالی). اگر مبلغ وام بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند.", "task unit اداره مالی")]
    [InlineData("مرحله ۱: ثبت درخواست وام توسط کارمند. مرحله ۲: تأیید مدیر مستقیم. مرحله ۳: پرداخت توسط اداره مالی. اگر مبلغ وام بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند.", "task unit اداره مالی")]
    public void The_last_stage_of_a_list_is_done_whatever_is_said_after_it(string text, string stage)
    {
        var lines = Of(text).Lines;
        Assert.Contains(lines, l => l.StartsWith(stage, StringComparison.Ordinal) && !l.Contains(" if ", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("notify to role", StringComparison.Ordinal));
    }

    /// <summary>What the requester is said to enter after a list of works is entered with the request, not in a step of their own after the last stage.</summary>
    [Theory]
    [InlineData("ثبت درخواست تنخواه (کارمند) ← تأیید (مدیر مستقیم) ← پرداخت (مسئول تدارکات). کارمند مبلغ و شرح هزینه را وارد می‌کند.", "start: مبلغ، شرح هزینه")]
    [InlineData("مراحل: ثبت درخواست توسط کارمند، تأیید مدیر بخش ظرف دو روز، صدور کارت توسط کارشناس فناوری اطلاعات. کارمند نوع کارت را انتخاب می‌کند.", "start: نوع کارت")]
    [InlineData("فرایند درخواست مرخصی: ۱- ثبت درخواست توسط کارمند ۲- تأیید مدیر بخش ۳- ثبت در سیستم توسط کارشناس منابع انسانی. کارمند نوع مرخصی (استحقاقی، استعلاجی) و تاریخ شروع و تاریخ پایان را وارد می‌کند. اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند.",
        "start: نوع مرخصی[استحقاقی/استعلاجی]، تاریخ شروع، تاریخ پایان، گواهی پزشک when [نوع مرخصی] = استعلاجی")]
    [InlineData("- ثبت درخواست توسط کارمند\n- تأیید مدیر مستقیم\n- پرداخت توسط اداره مالی\nکارمند مبلغ و علت را وارد می‌کند.", "start: مبلغ، علت")]
    [InlineData("فرایند تنخواه: ۱- تأیید مدیر مستقیم ۲- بررسی مسئول تدارکات ۳- پرداخت توسط اداره مالی. کارمند مبلغ و شرح هزینه را وارد می‌کند.", "start: مبلغ، شرح هزینه")]
    [InlineData("کارمند → مدیر مستقیم → کارگزینی. کارمند نوع مرخصی (استحقاقی، استعلاجی) و تاریخ را وارد می‌کند. اگر استعلاجی بود گواهی پزشک را هم پیوست می‌کند.", "start: نوع مرخصی[استحقاقی/استعلاجی]، تاریخ، گواهی پزشک when [نوع مرخصی] = استعلاجی")]
    public void What_the_requester_enters_after_a_list_is_entered_with_the_request(string text, string start)
    {
        var lines = Of(text).Lines;
        Assert.Equal(start, lines[0]);
        Assert.DoesNotContain(lines, l => l.StartsWith("task initiator", StringComparison.Ordinal));
    }

    /// <summary>What they are said to do once it is over stays at the end, and more of somebody's own stage is said of that stage.</summary>
    [Theory]
    [InlineData("ثبت درخواست کالا (کارمند) ← تأیید (مدیر مستقیم) ← تحویل کالا (انباردار). در پایان کارمند رضایت خود را ثبت می‌کند.", "task initiator {رضایت}")]
    [InlineData("ثبت درخواست کالا (کارمند) ← تأیید (مدیر مستقیم) ← تحویل کالا (انباردار). مدیر مستقیم ظرف دو روز تأیید می‌کند.", "task role انباردار")]
    public void The_end_of_a_list_stays_its_end(string text, string last)
    {
        var lines = Of(text).Lines;
        Assert.Equal(last, lines[^1]);
        Assert.Single(lines, l => l.StartsWith("approval ", StringComparison.Ordinal));
    }

    [Fact]
    public void A_numbered_line_after_a_title_keeps_its_first_stage()
    {
        var (lines, read) = Of("فرایند پرداخت خسارت: ۱- بررسی مدارک توسط کارشناس حقوقی ۲- تأیید رئیس شعبه ۳- پرداخت توسط اداره مالی");
        Assert.Equal(["start:", "task role کارشناس حقوقی", "approval role رئیس شعبه", "task unit اداره مالی"], lines);
        Assert.Equal("پرداخت خسارت", read.Plan.Name);
    }

    [Theory]
    [InlineData("فرایند درخواست مرخصی: ۱- ثبت درخواست توسط کارمند ۲- تأیید مدیر بخش ۳- ثبت در سیستم توسط کارشناس منابع انسانی.", "درخواست مرخصی")]
    [InlineData("مراحل درخواست خرید: ۱. ثبت درخواست توسط کارمند (شرح کالا، مبلغ) ۲. تأیید مدیر مالی ۳. خرید توسط مسئول تدارکات.", "درخواست خرید")]
    [InlineData("درخواست کارت هدیه: ۱- ثبت درخواست ۲- تأیید مدیر ۳- صدور کارت ۴- تحویل کارت به مشتری", "درخواست کارت هدیه")]
    public void A_list_is_no_part_of_the_name(string text, string name) => Assert.Equal(name, Of(text).Read.Plan.Name);

    /// <summary>A list parted by semicolons is read as the same list parted by commas, also with a sentence after it.</summary>
    [Theory]
    [InlineData("مراحل فرایند به این صورت است: ثبت درخواست توسط کارمند، تایید مدیر مستقیم، بررسی کارشناس منابع انسانی، تایید نهایی مدیرعامل.")]
    [InlineData("فرایند خرید این مراحل را دارد: ثبت درخواست توسط کارمند، تأیید مدیر مستقیم، استعلام قیمت، تأیید مدیر مالی، خرید، تحویل به انبار.")]
    [InlineData("مراحل: ثبت درخواست، بررسی مدارک، تأیید رئیس شعبه، پرداخت وام. در پایان به مشتری پیامک می‌شود.")]
    [InlineData("ثبت درخواست، بررسی، تأیید، پرداخت")]
    public void A_list_parted_by_semicolons_is_read_as_one_parted_by_commas(string commas)
    {
        Assert.Equal(Plan(commas), Plan(commas.Replace('،', '؛')));
        Assert.DoesNotContain(Of(commas).Lines, l => l == "(null)");
    }

    /// <summary>The last two works of a bare list joined by «و» are two stages, as with a comma; two works done to one thing are one.</summary>
    [Fact]
    public void The_last_two_works_of_a_bare_list_joined_by_and_are_two_stages()
    {
        Assert.Equal(Plan("ثبت درخواست، بررسی، تأیید، پرداخت"), Plan("ثبت درخواست، بررسی، تأیید و پرداخت"));
        Assert.Equal(Plan("مراحل: ثبت درخواست، تأیید مدیر، صدور حکم، ابلاغ"), Plan("مراحل: ثبت درخواست، تأیید مدیر، صدور حکم و ابلاغ"));
        Assert.Equal(["ثبت درخواست", "تأیید مدیر", "بررسی و تأیید مدارک"], StagesText.Split("ثبت درخواست، تأیید مدیر، بررسی و تأیید مدارک"));
    }

    /// <summary>A listed work done to what is the customer's is a stage of nobody named, like the same work without its owner: never lost.</summary>
    [Theory]
    [InlineData("۱- ثبت درخواست توسط مشتری\n۲- تأیید رئیس شعبه\n۳- صدور کارت مشتری\n۴- ارسال پیامک به مشتری", "صدور کارت مشتری")]
    [InlineData("۱- ثبت درخواست وام توسط متقاضی\n۲- بررسی مدارک توسط کارشناس اعتبارات\n۳- تأیید رئیس شعبه\n۴- واریز مبلغ وام به حساب مشتری", "واریز مبلغ وام به حساب مشتری")]
    [InlineData("۱- ثبت درخواست بستن حساب توسط مشتری\n۲- تسویه بدهی‌های مشتری\n۳- تأیید رئیس شعبه\n۴- بستن حساب مشتری", "بستن حساب مشتری")]
    [InlineData("۱- ثبت درخواست تسویه توسط کارمند\n۲- کسر از حقوق کارمند\n۳- تأیید مدیر مالی", "کسر از حقوق کارمند")]
    public void A_listed_work_done_to_what_is_the_customers_is_a_stage(string text, string work)
    {
        var read = Of(text).Read;
        Assert.Empty(read.Unread);
        Assert.Contains(PlanParser.Flatten(read.Plan.Steps), s => s.Name == work);
    }

    /// <summary>A listed approval said after its condition is kept with the condition, a comma between them or none.</summary>
    [Theory]
    [InlineData("اگر مبلغ وام بیش از ۵۰۰ میلیون ریال بود تأیید کمیته اعتباری", "approval group کمیته اعتباری if [مبلغ وام gt ۵۰۰ میلیون ریال]")]
    [InlineData("در صورتی که مبلغ وام بیشتر از ۵۰۰ میلیون ریال باشد تأیید مدیر مالی", "approval role مدیر مالی if [مبلغ وام gt ۵۰۰ میلیون ریال]")]
    [InlineData("چنانچه مبلغ وام بیشتر از ۵۰۰ میلیون ریال باشد، تأیید رئیس شعبه", "approval role رئیس شعبه if [مبلغ وام gt ۵۰۰ میلیون ریال]")]
    [InlineData("اگر مبلغ وام بیشتر از ۵۰۰ میلیون ریال بود بررسی کارشناس حقوقی", "task role کارشناس حقوقی if [مبلغ وام gt ۵۰۰ میلیون ریال]")]
    public void A_listed_stage_after_its_condition_is_kept(string item, string line)
    {
        var (lines, read) = Of($"۱- ثبت درخواست وام توسط متقاضی (مبلغ وام، مدت وام)\n۲- بررسی مدارک توسط کارشناس اعتبارات\n۳- {item}\n۴- پرداخت وام");
        Assert.Empty(read.Unread);
        Assert.Contains(line, lines);
    }

    /// <summary>«ثبت: کارمند (…)» first among «work: who» lines is the start, with what stands in its brackets.</summary>
    [Theory]
    [InlineData("(مبلغ، علت)", "start: مبلغ، علت")]
    [InlineData("(مبلغ و علت)", "start: مبلغ، علت")]
    [InlineData("(مبلغ مساعده، علت درخواست)", "start: مبلغ مساعده، علت درخواست")]
    [InlineData("(مبلغ)", "start: مبلغ")]
    [InlineData("", "start:")]
    public void Whoever_registers_in_a_list_of_works_is_whoever_starts(string enters, string start) =>
        Assert.Equal([start, "approval their manager", "task unit اداره مالی"], Of($"درخواست مساعده\nثبت: کارمند {enters}\nتأیید: مدیر مستقیم\nپرداخت: اداره مالی").Lines);

    /// <summary>A listed work is called by its own words, not by those of the sentence it was written out in; and so it is quoted.</summary>
    [Theory]
    [InlineData("۱- ثبت درخواست وام خودرو توسط متقاضی (مبلغ وام، مدل خودرو)\n۲- بررسی مدارک توسط کارشناس اعتبارات\n۳- تأیید رئیس شعبه\n۴- اخذ ۲۰ درصد پیش‌پرداخت\n۵- پرداخت وام", "اخذ ۲۰ درصد پیش‌پرداخت")]
    [InlineData("مراحل رسیدگی به شکایت:\n۱- ثبت شکایت توسط مشتری\n۲- بررسی شکایت توسط کارشناس روابط عمومی\n۳- پاسخ به مشتری\n۴- بستن پرونده", "پاسخ به مشتری")]
    [InlineData("درخواست کارت هدیه: ۱- ثبت درخواست ۲- تأیید مدیر ۳- صدور کارت ۴- تحویل کارت به مشتری", "تحویل کارت به مشتری")]
    [InlineData("۱- ثبت درخواست توسط کارمند\n۲- تأیید مدیر مستقیم\n۳- صدور کارت برای مشتری", "صدور کارت برای مشتری")]
    public void A_listed_work_is_named_and_quoted_by_its_own_words(string text, string name)
    {
        var read = Of(text).Read;
        Assert.Contains(PlanParser.Flatten(read.Plan.Steps), s => s.Name == name);
        Assert.NotEmpty(read.Doubts);
        Assert.All(read.Doubts, d => Assert.Contains(ComposerText.Norm(d), ComposerText.Norm(text), StringComparison.Ordinal));
    }

    /// <summary>Each stage nobody is named for is asked by itself (docs/spec/COMPOSER.md §2.1, 4): whoever took the down payment is not taken for whoever pays the loan.</summary>
    [Fact]
    public void Each_stage_nobody_is_named_for_is_asked_by_itself()
    {
        var steps = PlanParser.Flatten(Of("۱- ثبت درخواست وام توسط متقاضی\n۲- تأیید رئیس شعبه\n۳- اخذ پیش‌پرداخت\n۴- پرداخت وام\n۵- بایگانی پرونده").Read.Plan.Steps).ToList();
        Assert.Equal(4, steps.Count);
        Assert.DoesNotContain(steps, s => s.Actor?.Kind == ActorKinds.SameAs);
    }

    /// <summary>The second person gives every mark the first gives, however long their title is, and the steps are called after all of the marks.</summary>
    [Theory]
    [InlineData("مدیر منابع انسانی", "نظم، کیفیت کار و همکاری", "امتیاز کیفیت کار")]
    [InlineData("کارشناس منابع انسانی", "رعایت مقررات سازمان، کیفیت کار و همکاری", "امتیاز رعایت مقررات سازمان")]
    [InlineData("مدیر مالی", "نظم، دقت و سرعت", "امتیاز دقت")]
    public void The_same_marks_by_a_second_person_are_each_asked(string who, string marks, string one)
    {
        var (lines, read) = Of($"ارزیابی عملکرد: کارمند نام و دوره ارزیابی را ثبت می‌کند. مدیر مستقیم به {marks} امتیاز ۱ تا ۵ می‌دهد. {who} هم به همان موارد امتیاز می‌دهد. میانگین امتیازها حساب شود.");
        var second = lines.Single(l => l.StartsWith($"task role {who}", StringComparison.Ordinal));
        Assert.Contains($"{one} از نظر {who} <1..5>", second);
        Assert.Equal(6, second[second.IndexOf("میانگین امتیازها =", StringComparison.Ordinal)..].Split("[امتیاز").Length - 1);
        Assert.Equal(["ثبت امتیازها", $"ثبت امتیازهای {who}"], read.Plan.Steps.Select(s => s.Name));
    }

    /// <summary>A heading of a remark, a day or a person before a colon is no name of the process.</summary>
    [Theory]
    [InlineData("توجه: همه فیلدها اجباری است. کارمند مبلغ و شرح را وارد می‌کند. مدیر مالی تأیید می‌کند.")]
    [InlineData("نکته: کارمند مبلغ و شرح را وارد می‌کند و مدیر مالی تأیید می‌کند.")]
    [InlineData("نکته مهم: کارمند مبلغ و شرح را وارد می‌کند. مدیر مالی تأیید می‌کند.")]
    [InlineData("فوری: کارمند مبلغ را وارد می‌کند و رئیس شعبه تأیید می‌کند.")]
    [InlineData("۱۴۰۵/۰۲/۰۱: کارمند درخواست را ثبت می‌کند و رئیس شعبه تأیید می‌کند.")]
    [InlineData("یک فرایند برای خانم رضایی می‌خواهم: کارمند مبلغ را وارد می‌کند و رئیس شعبه تأیید می‌کند.")]
    public void What_heads_a_remark_is_no_name(string text)
    {
        Assert.Null(ProcessName.Of(text));
        var name = Of(text).Read.Plan.Name;
        Assert.DoesNotContain(new[] { "توجه", "نکته", "فوری", "۱۴۰۵", "رضایی" }, x => name.Contains(x, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("مساعده: کارمند مبلغ و علت را ثبت می‌کند. مدیر مالی تأیید می‌کند.", "مساعده")]
    [InlineData("یادداشت تفاهم: کارمند مبلغ و علت را ثبت می‌کند. مدیر مالی تأیید می‌کند.", "یادداشت تفاهم")]
    public void A_title_stays_the_name(string text, string name) => Assert.Equal(name, ProcessName.Of(text));

    /// <summary>The note of a chain of hands names every work it put, the first hand's too, and nobody the text says the work of.</summary>
    [Fact]
    public void A_chain_note_names_every_work_it_put()
    {
        var (lines, read) = Of("کارشناس اعتبارات → رئیس اداره اعتبارات → معاون اعتباری → مدیرعامل");
        Assert.Contains("task role کارشناس اعتبارات", lines);
        Assert.Contains(read.Notes, n => n.Contains("برای «کارشناس اعتبارات» «رسیدگی»", StringComparison.Ordinal));
        read = Of("کارمند → مدیر مستقیم → مدیر مالی → کارگزینی. کارمند مبلغ را وارد می‌کند. مدیر مالی ظرف دو روز تأیید می‌کند.").Read;
        Assert.Contains(read.Notes, n => n.Contains("برای «مدیر مستقیم» «تأیید» گذاشته شد و برای «کارگزینی» «رسیدگی»", StringComparison.Ordinal));
    }

    private static readonly string[] Heads = ["کارشناس", "مدیر", "رئیس", "معاون", "مسئول", "متصدی", "کارمند", "دبیر", "سرپرست", "ناظر"];
    private static readonly string[] Fields = ["اعتبارات", "حقوقی", "مالی", "فناوری", "منابع", "تدارکات", "بازرسی", "امنیت", "آموزش", "ارزی", "حسابداری", "خزانه", "پشتیبانی", "روابط", "بیمه", "وصول", "انبار", "عملیات", "ریسک", "تطبیق"];

    /// <summary>The names of the tests and as many as <c>ComposerDirectory.Names</c> gives of a large organisation: 2000 roles, 2000 skills.</summary>
    private static readonly (string Kind, string Name)[] Large = [.. ReadingEvaluationTests.Names,
        .. Enumerable.Range(0, 2000).Select(i => ("role", $"{Heads[i % Heads.Length]} {Fields[i / Heads.Length % Fields.Length]} سطح{i}")), .. Enumerable.Range(0, 2000).Select(i => ("skill", $"مهارت {Fields[i % Fields.Length]} شماره{i}"))];

    /// <summary>A list costs what it says, not what the organisation has: a pass over thousands of names for each of its lines took seconds.</summary>
    [Theory]
    [InlineData("- ثبت درخواست\n", 160)]
    [InlineData("- ثبت درخواست توسط کارمند\n- تأیید مدیر مستقیم\n- بررسی کارشناس اعتبارات\n- صدور کارت مشتری\n", 40)]
    public void A_list_of_stages_costs_what_it_says_not_the_directory(string lines, int times)
    {
        var text = string.Concat(Enumerable.Repeat(lines, times));
        double Seconds((string, string)[] names)
        {
            var watch = Stopwatch.StartNew();
            StagesText.Rewrite(text, names, []);
            return watch.Elapsed.TotalSeconds;
        }
        Seconds(ReadingEvaluationTests.Names);
        // (the best of three: other tests run beside it)
        var (few, many) = (Enumerable.Range(0, 3).Min(_ => Seconds(ReadingEvaluationTests.Names)), Enumerable.Range(0, 3).Min(_ => Seconds(Large)));
        Assert.True(many < few * 4 + 0.5, $"{many:0.00} s with {Large.Length} names, {few:0.00} s with {ReadingEvaluationTests.Names.Length}");
    }

    /// <summary>The same words find the same names however many there are besides, in the order they were looked for one by one: the longest first, a role before a group before the rest.</summary>
    [Fact]
    public void Names_are_found_by_their_first_word_as_one_by_one()
    {
        var names = new DirectoryNames(Large);
        foreach (var word in Large.Select(n => ComposerText.Words(n.Name)[0]).Concat(["شعب", "کارشناسان", "رییس", "مدیرها", "حقوقي", "تدارکات", "گروه", "کارپرداز"]).Distinct())
        {
            var found = names.Like(word);
            Assert.Equal(found.OrderBy(n => n.Order), found);
            var every = Large.Where(n => ProcessText.SameWord(word, ComposerText.Words(n.Name)[0])).Select(n => n.Name).ToHashSet();
            Assert.Superset(every, found.Select(n => n.Name).ToHashSet());
        }
        Assert.Equal(Large.Length, names.Count);
        Assert.True(names.Holds("رييس شعبه") && names.Has("رئیس شعبه") && !names.Has("شعبه"));
    }

    /// <summary>No pattern of the lists tries a long run of blanks (or joiners, digits, commas) more than one way, wherever it stands: twice the run takes about twice as long.</summary>
    [Fact]
    public void No_pattern_of_a_list_cuts_a_long_run_every_way()
    {
        var patterns = typeof(StagesText).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0).Select(m => (m.Name, Made: (Regex)m.Invoke(null, null)!)).ToList();
        Assert.True(patterns.Count > 20, $"{patterns.Count}");
        const int most = ComposerService.MaxDescription;
        string[] before = ["", "۱- ثبت درخواست", "مرحله", "مرحله ۱: ثبت", "مراحل: ثبت", "کارمند درخواست را ثبت می‌کند.", "ثبت (", "تأیید: مدیر", "کارمند شروع می‌کند، بعد", "ثبت درخواست با فرم", "ثبت و", "اگر"];
        var slow = new List<string>();
        foreach (var (name, made) in patterns)
            foreach (var text in before.SelectMany(b => new[] { ' ', '\t', '\n', '\u200c', '۱', '،' }.Select(run => b + new string(run, most - 40) + "تأیید")))
            {
                var watch = Stopwatch.StartNew();
                _ = made.Matches(text).Count;
                // (some milliseconds alone; a run cut every way took seconds)
                if (watch.ElapsedMilliseconds > 700) slow.Add($"{name}: {watch.ElapsedMilliseconds} ms on «{text[..Math.Min(30, text.Length)]}…»");
            }
        Assert.True(slow.Count == 0, string.Join('\n', slow));
    }
}
