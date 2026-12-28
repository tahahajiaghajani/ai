using System.Text.RegularExpressions;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>What becomes of something that is not done in time.</summary>
internal sealed partial class WaysText
{
    /// <summary>Most things of one text that are not done in time.</summary>
    private const int MaxTimes = 8;

    /// <summary>What stands before how long somebody waits («تا ۳ روز»، «ظرف یک هفته»، «بعد از گذشت ۱۰ روز»).</summary>
    private static readonly string[][] HowLong = Lexicon.Phrases("تا", "ظرف", "طی", "در مدت", "در عرض", "در طول", "حداکثر", "حداکثر تا", "تا حداکثر", "حداکثر ظرف", "ظرف حداکثر", "ظرف مدت", "طی مدت", "بعد از", "پس از", "بعد از گذشت", "پس از گذشت", "با گذشت", "در");
    /// <summary>What may stand after it («۱۰ روز بعد هم»، «۳ روز دیگر»).</summary>
    private static readonly string[][] AfterIt = Lexicon.Phrases("بعد هم", "دیگر هم", "بعد", "دیگر", "بعد از ان هم", "پس از ان هم", "بعد از ان", "پس از ان", "هم");

    /// <summary>What is said to be missing with «نبود»، «نداشت» when nothing came («خبری نبود»، «آماده نبود»).</summary>
    private static readonly HashSet<string> Ready = Lexicon.Set("خبری خبر پاسخی پاسخ جوابی جواب اقدامی اماده حاضر تمام کامل انجام");

    /// <summary>What is not done, said of any work at all: whoever was given it last is late.</summary>
    private static readonly HashSet<string> AnyWork = Lexicon.Set("انجام انجامش پاسخ پاسخی پاسخش جواب جوابی جوابش اقدام اقدامی نظر نظری نظرش نظرشان رسیدگی تصمیم تصمیمی خبری تکلیف بررسی تایید تصویب امضا موافقت ثبت اماده تمام");
    /// <summary>Of them, what is awaited from whoever was written to («نامه را به بانک مرکزی می‌فرستد. اگر تا ۱۰ روز پاسخ نرسید …»).</summary>
    private static readonly HashSet<string> Answers = Lexicon.Set("پاسخ پاسخی پاسخش جواب جوابی جوابش خبری نظر نظری");
    private static readonly HashSet<string> SentOut = Lexicon.Set("ارسال فرستد میفرستد بفرستد فرستاده ارسالی استعلام تماس نامه مکاتبه پیامک ایمیل اعلام خواهد میخواهد بخواهد درخواست سفارش");

    /// <summary>Works that are one («خرابی را تعمیر می‌کند. اگر تا ۴ ساعت درست نشد …»).</summary>
    private static readonly HashSet<string>[] OneWork =
    [
        Lexicon.Set("رفع حل برطرف درست تعمیر راهاندازی وصل اصلاح"),
        Lexicon.Set("برگشت برنگشت برگردد برنگردد برگشته برنگشته بازگشت برگرداند برنگرداند برگردانده عودت مرجوع برگشتی برگرده برنگرده ورود مراجعت"),
        Lexicon.Set("پرداخت نپرداخت نپردازد پردازد بپردازد واریز تسویه وصول"),
        Lexicon.Set("ارسال فرستد نفرستاد نفرستد بفرستد میفرستد فرستاده"),
        Lexicon.Set("تکمیل کامل"),
        Lexicon.Set("صدور صادر"),
        Lexicon.Set("خرید نخرید نخرد خریداری بخرد"),
        Lexicon.Set("نوشت ننوشت ننویسد نویسد بنویسد تنظیم تهیه"),
    ];

    /// <summary>The same work, however it is said.</summary>
    private static bool OneWorkOf(string a, string b) => ProcessText.SameWord(a, b) || Lexicon.SameWork(a, b) || OneWork.Any(x => x.Contains(a) && x.Contains(b));

    /// <summary>What somebody has some days for that is theirs to do or leave («۱۰ روز فرصت اعتراض دارد»).</summary>
    private const string Objection = "اعتراض/تجدیدنظر/تجدیدنظرخواهی/تجدید_نظر/تجدید_نظرخواهی/انصراف/واخواهی/شکایت/لغو/کنسلی/درخواست_تجدیدنظر/درخواست_بازبینی";
    private const string Hold = "فرصت/مهلت/وقت/زمان";

    /// <summary>How long somebody has, and what becomes of it when that time is over, in everyday words.</summary>
    private static Way[] Whens() =>
    [
        // «… باید تا دو روز جواب بدهد، اگر نداد خودکار تأیید شود»
        On("، و/ولی/اما? <if> {n} ،? {rest$}", m => m.Undone("n") ? $"اگر مهلت گذشت {m["rest"]}" : null),
        // «یک هفته وقت دارد. اگر نتوانست، سه روز دیگر هم مهلت دارد و مدیر تدارکات باخبر می‌شود»
        On($"<if> نتوانست/نتونست/نتواند/نرسید/نرسد/نشد/نکرد/نداد/تمام_نشد/انجام_نشد/کامل_نشد/اماده_نشد ،? {{dur}} دیگر/بیشتر/اضافه? هم/نیز? {Hold} دارد/داره/دارند/می_گیرد/میگیرد/داده_شود/داده_می_شود/می_دهیم/میدهیم/بدهید و {{rest$}}", m =>
        {
            if (!m.TimedBefore) return null;
            m.Note($"شرح می‌گوید کاری که در مهلت تمام نشود {m["dur"]} دیگر هم مهلت دارد. مرحله بعد از پایان مهلت هم باز می‌ماند و می‌توان آن را تمام کرد؛ برای مهلت دوم زمان‌سنج جدا گذاشته نشد.");
            return $"اگر مهلت گذشت {m["rest"]}";
        }),
        // «اگر سه روز گذشت و کاری نکرد، پرونده را از او بگیرید و به رئیس حسابداری بدهید»
        On("پرونده/کار/درخواست/موضوع/ان/این/تیکت/وظیفه را/رو از او/وی/ایشان/انها/خودش/دست_او می? بگیرید/بگیرند/گیرند/گرفته_شود/گرفته_می_شود/بگیرین/بگیر/بگیریم/گیریم/میگیرند و به {who} می? بدهید/بدهند/دهند/داده_شود/داده_می_شود/بده/بدین/بسپارید/بسپارند/سپرده_شود/سپرده_می_شود/بدهیم/دهیم/ارجاع_دهید/ارجاع_شود/میدهند", m => $"پرونده به {m["who"]} ارجاع شود"),
        // «هر کدام در مهلت خود بررسی نکنند، موضوع به معاون فنی اعلام می‌شود»: a condition without its «if»
        On("^ هر_کدام/هرکدام/هر_یک/هریک/هر_کس/هرکس/هر_واحد/هر_شخص {x}? در/تا/ظرف/سر/طی مهلت/موعد/زمان/وقت {y} ،? {rest$}", m => m.Words("x").Count() <= 3 && m.Words("y").Count() <= 7 && Lexicon.Negative.Contains(m.Words("y").Last()) ? $"اگر هر کدام در مهلت انجام نداد {m["rest"]}" : null),
        // «واحد مالی، انبار و حراست هر کدام دو روز برای تأیید وقت دارند»
        On($"^ {{x}} هر_کدام/هرکدام/هر_یک/هریک حداکثر/تا/ظرف? {{dur}} برای {{w}} {Hold} <has>", m => m.Words("x").Count(w => w == "و") == 1 && m.After("x") is false && !m.Holds("x", "را", "که", "به") ? $"{m["x"]} هر کدام ظرف {m["dur"]} {m["w"]} می‌کنند" : null),
        // «کارمند ۱۰ روز فرصت اعتراض دارد»: whether they do is asked of them, for so long
        .. from whose in new[] { "{who}", "{app}" }
           from said in new[] { $"^ {whose} حداکثر/تا/ظرف/فقط/نهایتا? {{dur}} {Hold} {{n}} <has>", $"^ {whose} حداکثر/تا/ظرف/فقط/نهایتا? {{dur}} برای {{n}} {Hold} <has>", $"^ {whose} می? تواند/میتواند/بتواند/می_توانند/میتوانند حداکثر/تا/ظرف/طی/فقط/نهایتا? {{dur}} {{n}} کند/کنند/بکند/بدهد/نماید" }
           select On(said, m => Objects(m, whose[1..^1])),
        On("<if> {n} کرد/کند/کردند/کنند/داد/دهد/داشت/داشته_باشد/نمود/نماید", m => m.Whether("n") is { } n ? $"اگر {n} داشت" : null),
        On("^ <if> در/طی/تا? این/ان/همین? مدت/مهلت/فرصت/زمان/موعد {n} نکرد/نکند/نکردند/نداشت/نداشته_باشد/نداد/ندهد/نرسید/نشد/نشده_باشد/وجود_نداشت ،? {rest$}", m => m.Whether("n") is null ? null
            : ComposerText.Words(m["rest"]).Any(w => w is "بسته" or "مختومه" or "خاتمه" or "پایان" or "تمام" or "قطعی" && !m.Holds("rest", "به")) ? $"در غیر این صورت {m["rest"].TrimEnd(' ', '.')}. اگر مهلت گذشت پرونده بسته می‌شود" : $"در غیر این صورت {m["rest"].TrimEnd(' ', '.')}. اگر مهلت گذشت بدون او به مرحله بعد می‌رود"),
        // «گروه پشتیبانی موارد فوری را ظرف ۲ ساعت و موارد عادی را ظرف ۲ روز رفع می‌کند»: one piece of work with two deadlines, by what it is
        .. from order in new[]
           {
               $"^ {{things}} {{opt}} را/رو {{who}} باید/بایستی? {Within} {{dur}} و/، {{things2}}? {{opt2}} را/رو? باید? {Within}? {{dur2}} {{v$}}",
               $"^ {{who}} باید/بایستی? {{things}} {{opt}} را/رو {Within} {{dur}} و/، {{things2}}? {{opt2}} را/رو? {Within}? {{dur2}} {{v$}}",
               $"^ {{things}} {{opt}} باید/بایستی? {Within} {{dur}} و/، {{things2}}? {{opt2}} باید? {Within}? {{dur2}} توسط {{who}} {{v$}}",
               $"^ {{things}} {{opt}} باید/بایستی? {Within} {{dur}} توسط {{who}} و/، {{things2}}? {{opt2}} باید? {Within}? {{dur2}} {{v$}}",
           }
           select On(order, m => m.Label("opt") is { Length: > 0 } of && of == m.Label("opt2") && m.Words("v").Count() <= 6 && !m.Holds("v", "اگر", "که", "به") && Works(m.Words("v"))
               ? $"اگر {of} {m.Option("opt")} باشد {m["who"]} ظرف {m["dur"]} {Bare(m["v"])}. اگر {of} {m.Option("opt2")} باشد {m["who"]} ظرف {m["dur2"]} {Bare(m["v"])}" : null),
        // «کارمند خودش را در شعبه جدید معرفی می‌کند»: «خود را» beside its verb, so that nobody is «کارمند خودش»
        .. from whose in new[] { "{app}", "{who}" }
           select On(whose + " خودش/خود/خودشان را/رو {x} معرفی <do>", m => m.Words("x").Count() <= 6 && !m.Holds("x", "را", "که", "و") && !(m.Has("who") && m.Words("who").Last() is "نظر" or "نماینده" or "جانشین" or "پیشنهاد") ? $"{(m.Has("app") ? m["app"] : m["who"])} {m["x"]} خود را معرفی می‌کند" : null),
        // «متقاضی وام مدارک را بارگذاری می‌کند»، «متقاضی کارت اعتباری نوع کارت (…) و سقف را وارد می‌کند»: what they ask for, not what they enter
        .. from kind in new[] { "", "{kind} " }
           select On("^ متقاضی/درخواست_کننده/متقاضیان وام/تسهیلات/کارت/ضمانت_نامه/حساب/مرخصی/انتقال/مساعده/بیمه/اعتبار/مجوز/خسارت/حواله/دسته_چک " + kind + "{x$}", m => m.Word("x") is not ("را" or "رو" or "و" or "به" or "از" or "با" or "در" or "که" or "هم") && !m.After("x") && m.Words("x").Any(w => w is "را" or "رو")
               && (!m.Has("kind") || m.Words("kind").Count() == 1 && m.Word("kind") is "اعتباری" or "بانکی" or "نقدی" or "هدیه" or "مسکن" or "ازدواج" or "ضروری" or "خودرو" or "ارزی" or "ریالی" or "جاری" or "خرد" or "کلان" or "بدون" or "استعلاجی" or "استحقاقی" or "درمانی" or "تکمیلی")
               && (Lexicon.Data.Contains(m.Word("x")) || Lexicon.Things.Contains(m.Word("x")) || m.Word("x") is "مدارک" or "فرم" or "درخواست" or "مشخصات" or "اطلاعات" or "تصویر") ? $"متقاضی {m["x"]}" : null),
        // «رئیس شعبه فعلی باید حداکثر در ۳ روز نظر بدهد و رئیس شعبه مقصد حداکثر در ۵ روز»: the same work, with their own deadline
        On($"^ {{who}} باید/بایستی? {Within} {{dur}} {{v}} و/، {{who2}} هم/نیز? باید/بایستی? {Within}? {{dur2}} $", m => m.Words("v").Count() <= 8 && !m.Holds("v", "اگر", "که", "به") && (Works(m.Words("v")) || m.Holds("v", "نظر", "پاسخ", "جواب", "تایید")) && m.Words("v").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w))
            ? $"{m["who"]} ظرف {m["dur"]} {m["v"]}. {m["who2"]} ظرف {m["dur2"]} {m["v"]}" : null),
        // «… بنر را روی سایت می‌گذارد و سی روز بعد برمی‌دارد»: the same thing
        .. from whose in new[] { "{who} ", "{app} ", "^ " }
           select On(whose + "{obj} را/رو {v} و/سپس/بعد {dur} بعد {v2} $", m => m.Words("obj").Count() is >= 1 and <= 4 && m.Words("v2").Count() <= 3 && !m.Holds("obj", "که", "به", "و") && OnlyVerb(m.Words("v2").ToList())
               ? $"{(m.Has("who") ? m["who"] + " " : m.Has("app") ? m["app"] + " " : "")}{m["obj"]} را {m["v"]} و {m["dur"]} بعد {m["obj"]} را {m["v2"]}" : null),
        // «یادآوری: ۴ ساعت قبل از پایان هر مهلت به مسئول همان مرحله»: a line of settings
        On("^ یادآوری/یادآوری_ها/یادآوریها/هشدار/هشدارها/تذکر ، {dur} قبل_از/پیش_از/مانده_به {rest$}", m => m.Words("rest").Any(w => Lexicon.Finite.Contains(w)) ? null
            : m.Holds("rest", "هر", "همه", "تمام", "مراحل") ? $"در هر مرحله {m["dur"]} قبل از پایان مهلت به مسئولش یادآوری شود" : $"{m["dur"]} قبل از {m["rest"].TrimEnd(' ', '.')} یادآوری شود"),
        // «… فرصت بررسی دارد که با تأیید رئیس شعبه تا ۵ روز دیگر قابل تمدید است»
        On($"^ {{who}} {{mid}}? {{dur}} {{x}}? {Hold} {{y}}? <has> ،? و/که/ولی/اما? {{z}} قابل_تمدید/تمدیدپذیر <is>", m =>
        {
            if (m.Words("mid").Count() > 3 || m.Words("x").Count() > 4 || m.Words("y").Count() > 3 || m.Words("z").Count() > 14) return null;
            m.Note($"شرح می‌گوید مهلت «{m["who"]}» {m["z"]} قابل تمدید است. تمدید مهلت در فرایند نیامده است؛ مرحله بعد از پایان مهلت هم باز می‌ماند و می‌توان آن را تمام کرد.");
            return $"{m["who"]} {(m.Has("mid") ? m["mid"] + " " : "")}{m["dur"]} {(m.Has("x") ? m["x"] + " " : "")}فرصت {(m.Has("y") ? m["y"] + " " : "")}دارد";
        }),
        // «خود کارمند باید بتواند ببیند که درخواستش عقب افتاده»: whoever started sees it in the page of their cases
        On("{app} می? باید? تواند/بتواند/میتواند/بتونه/میتونه ببیند/ببینه/مشاهده_کند/دنبال_کند/پیگیری_کند {x$}", m => Follows(m)),
    ];

    /// <summary>Words that are a verb and nothing it is done on («می‌بندد»، «پس می‌گیرد»، «قطع می‌کند»).</summary>
    private static bool OnlyVerb(List<string> words) => words.Count > 0 && (Lexicon.Finite.Contains(words[^1]) || Lexicon.JoinedVerb(words[^1]) || words.Count > 1 && Lexicon.Continuous.Contains(words[^2]))
        && words.Take(words.Count - 1).All(w => Lexicon.Continuous.Contains(w) || Lexicon.Finite.Contains(w) || w is "بر" or "باز" or "پس" or "برمی" or "جمع" or "قطع" or "حذف" or "باطل" or "غیرفعال" or "تحویل" or "لغو" or "مسدود");

    /// <summary>«کارمند ۱۰ روز فرصت اعتراض دارد»: asked of them for so long, yes or no; null for work they are given.</summary>
    private static string? Objects(Said m, string who)
    {
        if (m.Words("n").Count() > 3 || !Objection.Split('/').Any(o => ComposerText.ContainsWords(m["n"], o.Replace('_', ' ')))) return null;
        var n = m["n"].Trim();
        if (n.StartsWith("برای ", StringComparison.Ordinal)) n = n[5..];
        return $"{m[who]} ظرف {m["dur"]} مشخص می‌کند که {n} دارد یا نه";
    }

    /// <summary>What somebody follows of their own case is on their page already; the person is told.</summary>
    private static string? Follows(Said m)
    {
        if (!m.Holds("x", "درخواستش", "درخواست", "وضعیت", "پرونده", "پروندهاش", "مرحله", "عقب", "کجاست")) return null;
        m.Note("آغازکننده وضعیت پرونده‌اش را — این‌که اکنون در کدام مرحله است و مهلت آن گذشته یا نه — در صفحهٔ «درخواست‌های من» می‌بیند؛ برای آن مرحله‌ای لازم نیست.");
        return m.Has("x") && m["x"] is var x && Patterns.Match(x, @"\s+و\s+(?=(?:هم\s+)?به\s)") is { Success: true } and0 ? x[(and0.Index + and0.Length)..] : "";
    }

    /// <summary>
    /// «اگر تا ۳۰ روز مراجعه نکرد، …»: what becomes of something that is not done in time. Where it is the work just given to somebody («تکنسین خرابی را رفع
    /// می‌کند. اگر تا ۴ ساعت رفع نشد …»), they are late (<see cref="ProcessReading.Late"/>). Anything else — what a customer or a seller is to do, what is to arrive —
    /// nobody of the system does: the case waits that long, and then somebody says whether it was.
    /// </summary>
    private string? Timed()
    {
        for (var n = 0; n < _text.Clauses.Count; n++)
        {
            var c = _text.Clauses[n];
            if (!c.IsCondition || c.Part != 0 || c.At.Count is < 3 or > 24 || c.At[^1] - c.At[0] != c.At.Count - 1 || !Undone(c.At[^1], c.At[0])) continue;
            var opens = c.At.FindIndex(i => _text.Starts(i, Lexicon.If) > 0);
            // («اگر ۴ ساعت پس از پایان مهلت هم گزارش نرسید»: past a deadline that was given)
            if (opens is < 0 or > 3 || c.At.Any(i => Word(i) is "مهلت" or "موعد" or "فرصت")) continue;
            var said = c.At[opens] + _text.Starts(c.At[opens], Lexicon.If);
            if (_text.Durations.Where(d => d.From >= said && d.To < c.At[^1]).ToList() is not [var time]) continue;
            var (from, to) = (time.From, time.To);
            for (var k = Math.Max(said, from - 4); k < from; k++) if (_text.Starts(k, HowLong, from) is > 0 and var w && k + w == from) { from = k; break; }
            // («۲۰ روز بعد از تماس هم»: after what was done then)
            if (Word(to + 1) is "بعد" or "پس" && Word(to + 2) == "از" && Enumerable.Range(to + 3, 4).FirstOrDefault(k => k < c.At[^1] && Word(k) == "هم", -1) is > 0 and var too && !Enumerable.Range(to + 3, too - to - 3).Any(k => Pause(k) || Lexicon.Finite.Contains(Word(k)))) to = too;
            else if (to + 1 < c.At[^1] && _text.Starts(to + 1, AfterIt) is > 0 and var after && to + after < c.At[^1]) to += after;
            else if (from == time.From && time.From > said) continue;
            // (what comes of it is said after it)
            var end = SentenceEnd(c.At[^1]);
            if (c.At[^1] + 1 >= end) continue;
            var words = Enumerable.Range(said, from - said).Concat(Enumerable.Range(to + 1, c.At[^1] - to)).ToList();
            // («اگر ۳ روز مرخصی نداشت»: nothing that was to be done)
            if (Word(c.At[^1]) is "نبود" or "نباشد" or "نباشه" or "نیست" or "نداشت" or "ندارد" or "نداره" or "نداشته" && !words.Any(i => Ready.Contains(Word(i)))) continue;
            // whoever was last said to do something, and all that was said of it since
            var (doer, work, started) = Doing(n);
            var outside = _text.Starts(said, Lexicon.Applicants) > 0 || Lexicon.Outside.Contains(Word(said)) || Lexicon.Supplier(Word(said) + " " + Word(said + 1));
            var theirs = outside ? null : NamedIn(c).FirstOrDefault(a => a.From >= said && a.Part is not SaidActor.Toward);
            // (somebody else of the organisation: a step of theirs told before, or told of here first)
            if (theirs is not null && Word(theirs.From - 1) != "از" && (doer is null || !Said.Alike(theirs.Actor, doer.Actor)))
            {
                if (Given(c, theirs, words, time, n) is { } first) return first;
                // («راننده خودرو را تحویل می‌گیرد. مسئول نقلیه تأیید می‌کند. اگر راننده تا فردا خودرو را پس نداد …»: something else than what they were given to do)
                var deed = Word(Deed(words));
                if (AnyWork.Contains(deed) || _text.Clauses.Any(x => x != c && x is { IsCondition: false, IsTime: false } && x.At.Count > 0 && (x.At[0] > c.At[^1] || x.At.Any(i => OneWorkOf(deed, Word(i))) && !Takes(x)) && DoersOf(x).Any(a => Said.Alike(a.Actor, theirs.Actor)))) continue;
                outside = true;
            }
            if (!started && doer is not null && Own(words, doer, work, outside)) continue;
            var length = _text.Raw(time.From, time.To);
            var not = string.Join(' ', new[] { said < from ? _text.Raw(said, from - 1) : "", to < c.At[^1] ? _text.Raw(to + 1, c.At[^1]) : "" }.Where(x => x.Length > 0));
            var start = c.At[opens] > 0 && Word(c.At[opens] - 1) is "و" or "ولی" or "اما" or "حالا" or "لیکن" && _text.SentenceOf(c.At[opens] - 1) == _text.SentenceOf(c.At[opens]) ? c.At[opens] - 1 : c.At[opens];
            var before = _text.Source[.._text.Tokens[start].Start];
            var kept = before.TrimEnd(' ', '،', ',', '؛');
            var line = _text.Tokens[start].Line && start > 0 ? before[kept.Length..] : kept.Length == 0 ? "" : kept[^1] is '.' or '\n' or ':' or '؟' or '!' ? " " : ". ";
            // «اگر تا دو هفته کتاب برنگشت به کارمند پیامک برود. کتابدار برگشت کتاب را ثبت می‌کند»: what is awaited is what the next one does, who is late then
            if (Tells(c.At[^1] + 1, end) && end < Count && _text.Clauses.FirstOrDefault(x => x.At.Count > 1 && x.At[0] >= end) is { IsCondition: false, IsTime: false, HasVerb: true, Part: 0 } next && next.At[0] - end < 3 && !_text.Tokens[next.At[0]].Line && DoersOf(next).Count > 0
                && Deed(words) is var awaited && next.At.Any(i => OneWorkOf(Word(awaited), Word(i))))
            {
                var stop = _text.Tokens[SentenceEnd(end) - 1].End;
                while (stop < _text.Source.Length && _text.Source[stop] is not ('.' or '\n' or '؟' or '!') && char.IsPunctuation(_text.Source[stop])) stop++;
                return $"{kept}{line}{_text.Source[_text.Tokens[end].Start..stop].TrimEnd()}. اگر تا {length} انجام نشد {_text.Raw(c.At[^1] + 1, end - 1)}{_text.Source[stop..]}";
            }
            // («اگر ۱۰ روز بعد هم پرداخت نشد»: asked once before)
            var again = !not.Contains("باز هم", StringComparison.Ordinal) && Enumerable.Range(time.To + 1, Math.Max(0, to - time.To)).Any(i => Word(i) == "هم") ? "باز هم " : "";
            return kept + line + $"{length} صبر می‌کنیم. اگر {again}{not}، {_text.Source[_text.Tokens[c.At[^1] + 1].Start..]}";
        }
        return null;
    }

    [GeneratedRegex(@"(?<![\p{L}\u200c])در\s+صورت\s+عدم\s+(?<w>[\p{L}\u200c]+)(?<x>(?:\s+(?!تا\s|ظرف\s|طی\s|در\s|پس\s|بعد\s|حداکثر\s)[\p{L}\u200c]+){0,5}?)\s+(?<t>(?:(?:تا|ظرف|طی|در\s+مدت|در\s+عرض|پس\s+از|بعد\s+از|حداکثر\s+تا|حداکثر)\s+)(?:گذشت\s+)?(?:[0-9۰-۹]+|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|پانزده|بیست|سی|چهل|شصت)(?:\s+و\s+\p{L}+)?\s+(?:روز|ساعت|هفته|ماه|دقیقه)(?:\s+(?:کاری|اداری))?)\s*[،,]?\s+(?=\S)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lacking();

    /// <summary>«… تأیید می‌کند (اگر تا ۲ روز جواب نداد خودکار تأیید شود)»: what stands in brackets after a verb, with a time, is a sentence of its own.</summary>
    [GeneratedRegex(@"(?<=[\p{L}\u200c](?:کند|کنند|دهد|دهند|شود|شوند|کنه|کنن|ده|شه|گیرد|نویسد))\s*\(\s*(?<c>[^()\n]{8,120})\)\s*[.،]?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Aside();
    [GeneratedRegex(@"(?<=[\p{L}\u200c](?:کند|کنند|دهد|دهند|شود|شوند|کنه|کنن|ده|شه|گیرد|نویسد))\s*\(\s*(?<c>(?:اگر|اگه|چنانچه|در\s+صورتی\s+که|در\s+صورت|وگرنه)\s[^()\n]{8,200}?(?:کند|کنند|دهد|دهند|شود|شوند|کنه|کنن|ده|شه|بشه|رود|گردد|برود|بره))\s*\)\s*[.،]?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bracketed();

    /// <summary>«مدیر مستقیم یک روز، مدیر واحد دو روز و مدیرعامل سه روز برای تأیید وقت دارند»، «مهلت تأیید برای مدیر مستقیم یک روز و برای مدیر واحد دو روز است»: each their own.</summary>
    private string? EachTime()
    {
        for (var at = 0; at < Count; at = _ends[at])
        {
            var end = _ends[at];
            var i = After(at);
            string? work = null;
            var limit = Word(i) is "مهلت" or "فرصت" or "زمان" or "وقت";
            if (limit) { i++; if (i < end && WorkAt(i).Any()) { work = _text.Raw(i, i); i++; } }
            var each = new List<(int From, int To, string Time)>();
            while (i < end)
            {
                if (Word(i) == "برای") i++;
                // (a name ends where the time begins: «مدیر واحد | دو روز»)
                if (i >= end || Someone(i) is null || _text.Durations.FirstOrDefault(d => d.From > i && d.From - i <= 7) is not { } length || length.To + 1 >= end) break;
                var to = length.From;
                while (to - 1 > i && Word(to - 1) is "هم" or "نیز" or "تا" or "حداکثر" or "ظرف" or "نهایتا") to--;
                if (Enumerable.Range(i + 1, to - i - 1).Any(k => Pause(k) || Word(k) is "و" or "را" or "به" or "که")) break;
                each.Add((i, to - 1, _text.Raw(length.From, length.To)));
                i = length.To + 1;
                if (Word(i) == "و") i++;
            }
            if (each.Count < 2) continue;
            if (Word(i) == "برای" && i + 1 < end && WorkAt(i + 1).Any()) { work = _text.Raw(i + 1, i + 1); i += 2; }
            else if (WorkAt(i).Any() && i + 1 < end && Word(i + 1) is "وقت" or "فرصت" or "مهلت" or "زمان") { work = _text.Raw(i, i); i++; }
            if (Word(i) is "وقت" or "فرصت" or "مهلت" or "زمان") { limit = true; i++; }
            if (!limit || i != end - 1 || Word(i) is not ("دارند" or "دارد" or "داره" or "دارن" or "است" or "هست" or "باشد" or "باشه")) continue;
            var said = string.Join(" ", each.Select(x =>
            {
                var who = Named(x.From, x.To + 1);
                var does = who is not null && _text.Clauses.Any(c => c is { IsCondition: false, IsTime: false } && c.At.Count > 0 && (c.At[^1] < at || c.At[0] >= end) && Doers(c).Any(a => Said.Alike(a.Actor, who.Actor)));
                return does || work is null ? $"{_text.Raw(x.From, x.To)} {x.Time} وقت دارد." : $"{_text.Raw(x.From, x.To)} ظرف {x.Time} {work} می‌کند.";
            }));
            var stop = _text.Tokens[end - 1].End;
            while (stop < _text.Source.Length && _text.Source[stop] is '.' or ' ') stop++;
            return _text.Source[.._text.Tokens[at].Start] + said + " " + _text.Source[stop..];
        }
        return null;
    }

    /// <summary>«در صورت عدم مراجعه مشتری تا ۳۰ روز، …»: with its verb («اگر مشتری تا ۳۰ روز مراجعه نکرد، …»).</summary>
    private static string InVerbs(string text) => Bracketed().Replace(Aside().Replace(!text.Contains("عدم", StringComparison.Ordinal) ? text : Lacking().Replace(text, m =>
    {
        var (work, about) = (m.Groups["w"].Value, m.Groups["x"].Value.Trim());
        var words = ComposerText.Words(about).Select(Lexicon.Read).ToList();
        if (words.Count > 0 && words[0] == "توسط") { about = about[(about.IndexOf(' ') + 1)..]; words.RemoveAt(0); }
        // whoever it is, or what it is done on
        var somebody = words.Count > 0 && (Lexicon.Outside.Contains(words[0]) || Lexicon.Suppliers.Contains(words[0]) || Lexicon.Jobs.Contains(words[0]) || Lexicon.Heads.Contains(words[0]) || words[0] is "متقاضی" or "کارمند" or "کاربر" or "همکار" or "درخواست" && words.Count > 1 && words[1] is "کننده" or "دهنده");
        var verb = ComposerText.Norm(work) is "پاسخ" or "جواب" or "تحویل" && (somebody || words.Count == 0) ? "نداد" : ComposerText.Norm(work) is "دریافت" or "تکمیل" or "تایید" or "پرداخت" or "انجام" or "رفع" or "تحویل" or "ارسال" or "بازگشت" && !somebody ? "نشد" : "نکرد";
        if (ComposerText.Norm(work) is "بازگشت" or "برگشت") (work, verb) = ("برنگشت", "");
        else if (ComposerText.Norm(work) is "وصول" or "رسیدن") (work, verb) = ("نرسید", "");
        return $"اگر {(about.Length > 0 ? about + " " : "")}{m.Groups["t"].Value} {work}{(verb.Length > 0 ? " " + verb : "")}، ";
    }), m => Told(m.Groups["c"].Value) is { } told ? $". {told}." : m.Value), m => ComposerText.Words(m.Groups["c"].Value).Any(w => Lexicon.Units.Contains(w) || w == "مهلت") ? $". {m.Groups["c"].Value}." : m.Value);

    /// <summary>A reminder in brackets («۲۴ ساعت قبل از پایان مهلت پیامک یادآوری»), as a sentence with its verb; null for anything else that stands there.</summary>
    private static string? Told(string said)
    {
        var words = ComposerText.Words(said).Select(Lexicon.Read).ToList();
        if (!words.Any(w => w is "یاداوری" or "هشدار" or "تذکر") || !words.Any(w => Lexicon.Units.Contains(w) || w is "مهلت" or "روزانه" or "سررسید") || words[0] is "اگر" or "چنانچه") return null;
        return Lexicon.Finite.Contains(words[^1]) || Lexicon.JoinedVerb(words[^1]) ? said : said.TrimEnd() + " فرستاده شود";
    }

    /// <summary>«اگر رئیس شعبه ظرف دو روز تأیید نکرد، درخواست رد می‌شود», and nobody said before that he does: that is his step, with its deadline.</summary>
    private string? Given(Clause c, SaidActor who, List<int> words, SaidDuration time, int at)
    {
        if (_text.Clauses.Where((x, k) => k != at && x.At.Count > 0).Any(x => NamedIn(x).Any(a => Said.Alike(a.Actor, who.Actor)))) return null;
        var deed = Deed(words);
        var verb = Word(words[^1]) switch
        {
            "نکرد" or "نکند" or "نکرده" or "نکنه" or "نکردند" => "می‌کند", "نداد" or "ندهد" or "نداده" or "نده" or "ندادند" => "می‌دهد", "نشد" or "نشود" or "نشه" or "نشده" => "می‌کند", "نگرفت" or "نگیرد" => "می‌گیرد", _ => null,
        };
        if (verb is null || deed == words[^1] || !(AnyWork.Contains(Word(deed)) || Lexicon.Work.Contains(Word(deed)) || Lexicon.WorkToo.Contains(Word(deed)))) return null;
        // («درخواست را تأیید نکرد»: what it is done on goes with it)
        var on = words.Where(i => i > who.To && i < deed && i < words[^1]).ToList();
        var thing = on.Count is > 0 and <= 6 && on[^1] - on[0] == on.Count - 1 ? _text.Raw(on[0], on[^1]) + " " : "";
        return $"{_text.Source[.._text.Tokens[c.At[0]].Start]}{_text.Raw(who.From, who.To)} ظرف {_text.Raw(time.From, time.To)} {thing}{_text.Raw(deed, deed)} {verb}. اگر مهلت گذشت {_text.Source[_text.Tokens[c.At[^1] + 1].Start..]}";
    }

    /// <summary>«تحویل می‌گیرد»: they get it; to give it back is another thing.</summary>
    private bool Takes(Clause c) => c.At.Any(i => Word(i) == "تحویل") && Word(c.At[^1]) is "گیرد" or "میگیرد" or "بگیرد" or "گیرند" or "میگیرند" or "گیره" or "میگیره" or "بگیره" || c.At.Any(i => Word(i) == "تحویل" && c.At.Contains(i + 1) && Word(i + 1) is "می" && c.At.Contains(i + 2) && Word(i + 2) is "گیرد" or "گیرند" or "گیره");

    /// <summary>The word that says what was not done («پاسخ داده نشد»، «جوابش را نداد»: the work beside its verb).</summary>
    private int Deed(List<int> words)
    {
        var verb = words[^1];
        if (Word(verb) is "باشد" or "بود" or "باشه" or "باشند" or "است" && words.Count > 1) verb = words[^2];
        return Lexicon.Came.ContainsKey(Word(verb)) && Word(verb) is not ("نگرفت" or "نگیرد" or "نگرفتند") ? verb
            : words.Where(i => i < verb && Word(i) is not ("داده" or "کرده" or "شده" or "را" or "رو" or "هم" or "هنوز" or "باز")).DefaultIfEmpty(verb).Last();
    }

    /// <summary>All that is said to come of it is that somebody is told.</summary>
    private bool Tells(int from, int end) => Enumerable.Range(from, end - from).ToList() is { Count: > 2 and < 16 } at && at.Any(i => Lexicon.Inform.Contains(Word(i)) || Lexicon.Warn.Contains(Word(i))) && !at.Any(i => Word(i) is "را" or "رو")
        && _text.Clauses.Count(c => c.At.Count > 0 && c.At[0] >= from && c.At[^1] < end) == 1;

    /// <summary>What was not done is what whoever did something last was to do.</summary>
    private bool Own(List<int> words, SaidActor doer, List<int> work, bool outside)
    {
        var deed = Deed(words);
        var any = words.LastOrDefault(i => AnyWork.Contains(Word(i)), -1);
        // («پاسخی از بانک مرکزی نرسید»)
        if (words.FindIndex(i => Word(i) == "از") is >= 0 and var of && of + 1 < words.Count && Someone(words[of + 1]) is not null) outside = true;
        // («نامه را به بانک مرکزی می‌فرستد. اگر پاسخ نرسید …»: of whoever it was sent to)
        if (any >= 0 && Answers.Contains(Word(any)) && doer.Part is SaidActor.Subject or SaidActor.By && work.Any(k => SentOut.Contains(Word(k))) && !work.Any(k => Lexicon.Approve.Contains(Word(k)) || Lexicon.Review.Contains(Word(k)))) outside = true;
        if (outside) return doer.Actor.Kind == ActorKinds.Initiator && work.Any(k => OneWorkOf(Word(deed), Word(k)));
        // («گزارش را بارگذاری می‌کند. اگر تا ۲ روز گزارش نرسید …»: what they were to give)
        return any >= 0 || work.Any(k => OneWorkOf(Word(deed), Word(k)))
            || Word(deed) is "نرسید" or "نرسد" or "نرسه" or "نیامد" or "نیاید" or "نیاد" or "نفرستاد" && !work.Any(k => SentOut.Contains(Word(k))) && words.Any(i => i != deed && Word(i).Length > 2 && !Lexicon.Filler.Contains(Word(i)) && work.Any(k => ProcessText.SameWord(Word(i), Word(k))));
    }

    /// <summary>The words end by saying that something was not done («… پرداخت نشد»، «… نرسیده باشد»).</summary>
    private bool Undone(int last, int first) =>
        Lexicon.Negative.Contains(Word(last)) || last > first && Word(last) is "باشد" or "بود" or "باشه" or "باشند" or "است" && Lexicon.Negative.Contains(Word(last - 1));

    /// <summary>Whoever was last said to do something before a clause, the words of it and of all that is said of it since, and whether that is how the case starts.</summary>
    private (SaidActor? Who, List<int> Work, bool Started) Doing(int clause)
    {
        var work = new List<int>();
        for (var k = clause - 1; k >= 0; k--)
        {
            var x = _text.Clauses[k];
            if (x.IsCondition || x.IsTime || x.Part != 0) continue;
            // (whoever does it is no part of what they do: «کارشناس وصول»)
            var named = NamedIn(x);
            work.AddRange(x.At.Where(i => !named.Any(a => i >= a.From && i <= a.To)));
            if (DoersOf(x) is not { Count: > 0 } who) continue;
            var started = !_text.Clauses.Take(k).Any(y => y is { IsCondition: false, IsTime: false, Part: 0 } && DoersOf(y).Count > 0);
            return (who[^1], work, started && (who[^1].Actor.Kind == ActorKinds.Initiator || x.At.Any(i => Lexicon.Enter.Contains(Word(i)))));
        }
        return (null, work, true);
    }
}
