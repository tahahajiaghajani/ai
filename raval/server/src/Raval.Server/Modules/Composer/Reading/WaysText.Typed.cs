using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

// How somebody who wants a process types it at a stretch: what the form asks, who may fill it in, where it goes and what is done there.
internal sealed partial class WaysText
{
    private const string Wants = "می? خواهم/خواهیم/خوام/خوایم/میخواهم/میخواهیم/میخوام/میخوایم/دارم/داریم/بساز/بسازید";

    private static Way[] Typed() =>
    [
        // «ورکفلوی خرید تجهیزات می‌خواهم که در آن کارمند درخواست بدهد …»: what is wanted, and then how it goes
        On($"^ {{x}} {Wants} که در/توی/داخل ان ،? {{rest$}}", m => m.Holds("x", "ورکفلوی", "فلوی", "گردشکار", "کار", "فرم") && !m.Holds("x", "را", "که", "برای") && m.Words("x").Count() >= 2 ? $"{m["x"]} می‌خواهم. {m["rest"]}" : null),
        // «وقتی کسی از پرسنل خرابی سیستم دارد فرم پر کند. در فرم نوع خرابی را انتخاب کند: …»: whoever has it fills in the form
        On("^ من? می? خواهم/خواهیم/خوام/خوایم/میخواهم/میخواهیم/میخوام/میخوایم وقتی/هر_وقت/هروقت/هر_کس/هرکس {x} فرم/فرمی/درخواست/یک_فرم را? پر/ثبت/تکمیل/وارد <do> .", m => m.Early0 && m.Words("x").Count() <= 10 ? "" : null),
        On("^ وقتی/هر_وقت/هروقت/هر_کس/هرکس/هر_گاه/هرگاه کسی/یکی {x} فرم/فرمی/یک_فرم را? پر/تکمیل <do> .", m => m.Early0 && m.Words("x").Count() <= 10 ? "" : null),
        // «در فرم نوع خرابی را انتخاب کند: سخت‌افزار، نرم‌افزار، شبکه»
        On("^ در/داخل/توی ان/این/همین? فرم/برگه ،? {l} را انتخاب/مشخص/تعیین/وارد/ثبت <do> ، {list$}", m => m.Words("l").Count() <= 5 && Listing(m, "list") is { } of ? $"{m["l"]} ({of}) را ثبت می‌کند" : null),
        On("^ در/داخل/توی ان/این/همین? فرم/برگه ،? {l} را انتخاب/مشخص/تعیین/وارد/ثبت/بنویسد/مینویسد <do>? $", m => m.Early && m.Told("l") ? $"{m["l"]} را ثبت می‌کند" : null),
        // «هر کارمندی بتواند آن را پر کند»: who may start it, no step of its own
        On("^ {x} بتواند/بتوانند/می_تواند/میتواند/می_توانند/میتوانند/بتونه/میتونه ان/این/فرم/درخواست_را/فرم_را را? پر/ثبت/تکمیل/وارد/شروع/ارسال <do>", m => Whoever(m) ? "" : null),
        // «مشتری از طریق کارشناس ارزی شعبه درخواست خود را ثبت می‌کند»: whoever sits at the system does it
        On("^ {app} از_طریق/توسط/به_وسیله/به_کمک/با_کمک/به_واسطه {who} {l} را ثبت/ارایه/ارائه/تحویل/ارسال/اعلام/مطرح/وارد <do>", m => m.Early0 && m.Words("l").Count() <= 14 ? $"{m["who"]} {(m.Holds("l", "خود", "خودش") && m.Words("l").Count() <= 3 ? $"درخواست {m["app"]}" : m["l"])} را ثبت می‌کند" : null),
        // «کمیته تصمیم می‌گیرد که انجام شود یا نه»: a yes or a no, and nothing else is written down
        On("{who} تصمیم می? گیرد/میگیرد/بگیرد/گیرند/میگیرند/بگیرند/گیره/میگیره/بگیره که {x}? انجام/اجرا/تصویب/پذیرفته/قبول/تایید/عملی/برگزار/منتشر/خریداری/خرید شود/بشود/می_شود/میشود/بشه/میشه/شوند/بشوند یا نه/خیر/نشود/نشه", m => m.Words("x").Count() <= 5 && m.Named("x") is null or { Guess: true } ? $"{m["who"]} تأیید می‌کند" : null),
        // «رئیس شعبه مبلغ مورد نیاز و تاریخ و ساعت مورد نظر را درخواست می‌دهد»: what they ask for is what they write down
        On("^ {who} {l} را درخواست <do>", m => m.Early0 && m.Told("l") ? $"{m["who"]} {m["l"]} را ثبت می‌کند" : null),
        On("^ {app} {l} را درخواست <do>", m => m.Early0 && m.Told("l") ? $"{m["app"]} {m["l"]} را ثبت می‌کند" : null),
        On("^ {who} {l} را درخواست می? دهد/میدهد/بدهد/ده/میده/بده", m => m.Early0 && m.Told("l") ? $"{m["who"]} {m["l"]} را ثبت می‌کند" : null),
        On("^ {app} {l} را درخواست می? دهد/میدهد/بدهد/ده/میده/بده", m => m.Early0 && m.Told("l") ? $"{m["app"]} {m["l"]} را ثبت می‌کند" : null),
        // «کارمند درخواست مساعده را با مبلغ و علت می‌دهد»: what a request is given with is what they write down
        On("^ {who} {x} را/رو با {l} می? دهد/میدهد/بدهد/ده/میده/بده", m => m.Early0 && m.Word("x") is "درخواست" or "تقاضا" or "تقاضای" && m.Told("l") ? $"{m["who"]} {m["x"]} را با {m["l"]} ثبت می‌کند" : null),
        On("^ {app} {x} را/رو با {l} می? دهد/میدهد/بدهد/ده/میده/بده", m => m.Early0 && m.Word("x") is "درخواست" or "تقاضا" or "تقاضای" && m.Told("l") ? $"{m["app"]} {m["x"]} را با {m["l"]} ثبت می‌کند" : null),
        // «… و هر کارمندی بتواند آن را پر کند»: the same, at the end of what the form holds
        On("و هر/همه/تمام/تمامی/کلیه {x} بتواند/بتوانند/می_تواند/میتواند/می_توانند/میتوانند/بتونه/میتونه ان/این/ان_فرم/این_فرم/فرم را? پر/ثبت/تکمیل/وارد/شروع/ارسال <do>", m => m.Words("x").Count() <= 3 && !m.Holds("x", Chiefs) ? "." : null),
        // «بعد برود واحد خرید که سه پیش‌فاکتور پیوست کنند و قیمت را وارد کنند»: they do it («در مرحله بعد می‌رود …» says when)
        On("بعد/سپس/بعدش/و_بعد/و_سپس/بعد_هم می? رود/میرود/برود/بره/میره/ره به/برای/پیش/نزد/سراغ? {who} که/تا {rest$}", m => m.Before is not ("مرحله" or "گام" or "قدم" or "نوبت" or "دفعه" or "بار" or "روز" or "هفته" or "ماه" or "سال") && Works(m.Words("rest")) && m.Named("rest") is null ? $"سپس {m["who"]} {m["rest"]}" : null),
        // «درخواست برود برای گروه پشتیبانی. اگر اولویت فوری بود ظرف ۴ ساعت و اگر عادی بود ظرف ۲ روز باید رسیدگی شود»: how long, by what it is
        .. from sent in new[] { ("^ {n}? می? رود/میرود/برود/بره/میره/ارسال_شود/ارسال_می_شود/ارجاع_شود/ارجاع_می_شود/فرستاده_شود به/برای/پیش/نزد {who} .", false), ("^ {n}? به/برای/پیش/نزد {who} می? رود/میرود/برود/بره/میره/ارسال_شود/ارسال_می_شود/ارجاع_شود/ارجاع_می_شود/فرستاده_شود .", false), ("^ {who} {y} .", true) }
           from other in new[] { "<if> {c2} <is> ،?", "<else>" }
           from form in new[] { $"{sent.Item1} <if> {{c}} <is> ،? {Within} {{dur}} ،? و? {other} {Within} {{dur2}} {{v$}}", $"{sent.Item1} <if> {{c}} <is> ،? {Within} {{dur}} {{v}} و? {other} {Within} {{dur2}} {{v$}}" }
           select On(form, m => Timed(m, sent.Item2)),
        // «گروه پشتیبانی ظرف ۴ ساعت برای فوری و ۲ روز برای عادی رسیدگی می‌کند»
        On($"^ {{who}} {Within}? {{dur}} برای {{opt}} و/، {Within}? {{dur2}} برای {{opt2}} {{y$}}", m => m.Label("opt") is { Length: > 0 } of && of == m.Label("opt2") ? $"اگر {of} {m.Option("opt")} باشد {m["who"]} ظرف {m["dur"]} {Bare(m["y"])}. اگر {of} {m.Option("opt2")} باشد {m["who"]} ظرف {m["dur2"]} {Bare(m["y"])}" : null),
        On($"^ {{who}} برای {{opt}} {Within}? {{dur}} و/، برای {{opt2}} {Within}? {{dur2}} {{y$}}", m => m.Label("opt") is { Length: > 0 } of && of == m.Label("opt2") ? $"اگر {of} {m.Option("opt")} باشد {m["who"]} ظرف {m["dur"]} {Bare(m["y"])}. اگر {of} {m.Option("opt2")} باشد {m["who"]} ظرف {m["dur2"]} {Bare(m["y"])}" : null),
        // «بعد از تصویب قرارداد توسط کارشناس حقوقی تنظیم و پیوست می‌شود»: what is made then, by whom
        On("بعد_از/پس_از {ok} {obj} توسط {who} {w} و پیوست/بارگذاری/ضمیمه/آپلود <done>", m => Made(m) ? $"پس از {m["ok"]}، {m["who"]} {m["obj"]} را {m["w"]} و {m["obj"]} را بارگذاری می‌کند" : null),
        On("بعد_از/پس_از {ok} {obj} توسط {who} {w} <done>", m => Made(m) ? $"پس از {m["ok"]}، {m["who"]} {m["obj"]} را {m["w"]} می‌کند" : null),
        // «بعد از تأیید کارمزد دریافت می‌شود»: what is taken then, not what is approved
        On("بعد_از/پس_از {ok} {obj} {w} <done>", m => m.Words("obj").Count() <= 3 && Made(m) && !m.Holds("obj", "نهایی", "مدیر", "رییس", "معاون", "کمیته", "درخواست", "پرونده", "فرم") ? $"پس از {m["ok"]}، {m["obj"]} {m["w"]} می‌شود" : null),
        On("^ {obj} توسط {who} {w} و پیوست/بارگذاری/ضمیمه/آپلود <done>", m => Made(m) ? $"{m["who"]} {m["obj"]} را {m["w"]} و {m["obj"]} را بارگذاری می‌کند" : null),
        // «پیشنهادها (نام شرکت، مبلغ پیشنهادی) توسط دبیر کمیسیون ثبت می‌شود»: what is entered, by whom
        On("{obj} توسط {who} ثبت/وارد/درج/تکمیل/پیوست/بارگذاری <done>", m => Rows(m["obj"]) && !m.Holds("obj", "را", "که", "به") && m.Named("obj") is null or { Guess: true } ? $"{m["who"]} {m["obj"]} را ثبت می‌کند" : null),
        // «مدارک را بررسی می‌کند. اگر کامل بود تأیید و اگر ناقص بود رد می‌کند»: whoever looks at it decides, and a «no» ends it
        On($"<if> {{c}} {Was} ،? {{ok}} <do>? ،? و? <if> {{c2}} {Was} ،? {It}? رد <do>", m => Judged(m, "c") && Judged(m, "c2") ? $"اگر {m["c2"]} {m.WasOf("c2")} درخواست رد می‌شود" : null),
        On($"<if> {{c}} {Was} ،? {{ok}} <do> ،? و? <else> {It}? رد <do>", m => Judged(m, "c") ? "در صورت ایراد درخواست رد می‌شود" : null),
        On($"<if> {{c}} {Was} ،? {{ok}} و? <else> {It}? رد <do>", m => Judged(m, "c") ? "در صورت ایراد درخواست رد می‌شود" : null),
        // «… را بررسی می‌کند و اگر تکراری بود رد می‌کند»، «… و در صورت نقص آن را رد می‌کند»
        On($"<if> {{c}} {Was} ،? {It}? رد <do>", m => m.Words("c").Count() <= 9 && m.Named("c") is null ? $"اگر {m["c"]} {m.WasOf("c")} درخواست رد می‌شود" : null),
        On($"در_صورت {{c}} ،? {It} رد <do>", m => m.Words("c").Count() <= 4 && m.Named("c") is null && !m.Holds("c", "که", "تایید", "رد") ? $"در صورت {m["c"]}، درخواست رد می‌شود" : null),
        On("در_صورت {c} ،? رد <do>", m => m.Words("c").Count() <= 3 && m.Named("c") is null && !m.Holds("c", "که", "تایید", "رد") ? $"در صورت {m["c"]}، درخواست رد می‌شود" : null),
        // «… را بررسی می‌کند. اگر کافی بود یافته بسته می‌شود و اگر کافی نبود به مسئول اقدام برمی‌گردد»: whoever looks at it decides; what is not right goes back, and the rest goes on
        .. from second in new[] { $"<if> {{c2}} {Was} ،? {{b$}}", "<else> {b$}" }
           from first in new[] { $"<if> {{c}} {Was} ،? {{a}}", "<if> {ok} <did> ،? {a}" }
           from stop in new[] { "،? و?", "." }
           select On($"^ {first} {stop} {second}", m => GoesBack(m)),
        // «سقف مساعده ۵ میلیون تومان است»، «حداقل مبلغ وام ۱۰ میلیون تومان است»: a limit of what is entered
        On("^ سقف/حداکثر/بیشترین {x} برابر? {num} <is> $", m => Limited(m) ? $"{m["x"]} حداکثر {m["num"]} باشد" : null),
        On("^ حداقل/کمترین/کف {x} برابر? {num} <is> $", m => Limited(m) ? $"{m["x"]} حداقل {m["num"]} باشد" : null),
        // «کارمند باید تا پایان مدت سند را برگرداند. اگر برنگرداند به مدیرش اطلاع داده شود»: not done in time
        On("^ <if> {n} ،? {rest$}", m => m.Undone("n") ? $"اگر مهلت گذشت {m["rest"]}" : null),
        // «هر کدام نظر خود را می‌نویسند. اگر یکی از آن‌ها ایراد گرفت …»: whichever of them says no
        On("<if> یکی/یکیشان/هر_کدام/هر_یک/هرکدام/هریک/کسی از? انها/ان_ها/اینها/این_ها/این_دو/ان_دو/ایشان/دو_واحد/واحدها/اعضا? ایراد/اشکال/نقص/مشکل/ایرادی/اشکالی {x}? گرفت/بگیرد/گرفتند/بگیرند/داشت/داشتند/داشته_باشد/داشته_باشند/دید/دیدند/ببیند/ببینند/اعلام_کرد/اعلام_کردند/اعلام_کند/اعلام_کنند/کرد/کردند/کند/کنند", m => m.Words("x").Count() <= 2 ? "اگر یکی از آن‌ها رد کند" : null),
        // «بعد از مدیر مالی، مدیرعامل تأیید می‌کند» where nothing else is said of the first: both do it, in turn
        On("^ بعد/پس از {who} ،? {who2} {v$}", InTurn),
        On("^ بعد/پس از {who} ،? نوبت {who2} است/هست/میشود/می_شود که/تا? {v$}", InTurn),
        // «از کارشناس حقوقی استعلام می‌شود»: they answer
        On("از {who} استعلام/نظرخواهی/نظر_خواهی می? شود/میشود/بشود/بشه/میشه/گردد/میگردد", Asked0),
        On("از {who} استعلام/نظرخواهی/نظر_خواهی گرفته/انجام می? شود/میشود/بشود/بشه/میشه/گردد/میگردد", Asked0),
        // «قرارداد بسته می‌شود»: it is made, the case is not over
        On("قرارداد/قراردادی/تفاهمنامه/تفاهم_نامه {x}? بسته می? شود/میشود/بشود/بشه/میشه/گردد", m => m.Words("x").Count() <= 3 && !m.Holds("x", "و", "را") ? $"قرارداد {m["x"]} منعقد می‌شود" : null),
        // «درخواست به کارتابل مدیر مالی می‌رود»: to whom it goes
        On("به/در/وارد کارتابل/کارتابلِ/میز/صف {who} می? رود/میرود/برود/بره/میره/ره/ارسال_شود/ارسال_می_شود/ارسال_میشود/ارجاع_شود/ارجاع_می_شود/ارجاع_میشود/فرستاده_شود/فرستاده_می_شود/فرستاده_میشود/قرار_می_گیرد/قرار_میگیرد/قرار_گیرد/منتقل_می_شود/منتقل_میشود/می_افتد/میافتد/بیفتد", m => $"به {m["who"]} ارجاع می‌شود"),
        // «مدیر مستقیم به همان موارد امتیاز می‌دهد»: the same marks again, as they see it
        On($"{{who}} هم/نیز? به همان/همین/این/ان {MarkedThings} هم/نیز? {Mark} {Gives}", MarksAgain),
        On($"{{who}} هم/نیز? به همان/همین/این/ان {MarkedThings} هم/نیز? از/بین? {{num}} تا/الی {{num2}} {Mark} {Gives}", MarksAgain),
        On($"{{who}} هم/نیز? {{list}} را هم/نیز? {Mark} {Gives}", m => m.Holds("list", "همان", "همین") && m.Words("list").Count() <= 3 ? MarksAgain(m) : null),
        // «امتیاز از ۱ تا ۲۰ می‌دهد»، «به کیفیت کار امتیاز ۱ تا ۵ می‌دهد»: a mark is written down, between these
        // «کارمند به کیفیت کار، نظم و همکاری خود از ۱ تا ۱۰ امتیاز می‌دهد»: a mark for each
        On($"به {{x}} {Mark} از/بین? {{num}} تا/الی {{num2}} {Gives}", MarkedEach),
        On($"به {{x}} از/بین? {{num}} تا/الی {{num2}} {Mark} {Gives}", MarkedEach),
        On($"به {{x}} {Mark} {Gives}", MarkedEach),
        On($"به {{x}} {Mark} از/بین? {{num}} تا/الی {{num2}} {Gives}", m => Marked(m) is { } of ? $"{Said0(m)}{of} ({m["num"]} تا {m["num2"]}) را ثبت می‌کند" : null),
        On($"به {{x}} از/بین? {{num}} تا/الی {{num2}} {Mark} {Gives}", m => Marked(m) is { } of ? $"{Said0(m)}{of} ({m["num"]} تا {m["num2"]}) را ثبت می‌کند" : null),
        On($"به {{x}} {Mark} {Gives}", m => Marked(m) is { } of ? $"{Said0(m)}{of} را ثبت می‌کند" : null),
        On($"{Mark} {{a}}? از/بین? {{num}} تا/الی {{num2}} {Gives}", m => m.Words("a").Count() <= 2 && !m.Holds("a", "را", "به", "و") ? $"{Said0(m)}{(m.Has("a") ? " " + m["a"] : "")} ({m["num"]} تا {m["num2"]}) را ثبت می‌کند" : null),
        // «برای مدیر مستقیم او برود تا تأیید یا رد کند. اگر تأیید کرد و … برای معاون منابع انسانی هم برود»: for the same
        On("^ <if> {ok} <did> و {cond} <is> ،? به/برای/پیش/نزد {who2} هم/نیز می? رود/میرود/برود/بره/میره/ره/ارسال_شود/فرستاده_شود/ارجاع_شود $", m => m.Words("cond").Count() <= 12 ? $"اگر {m["cond"]} باشد {m["who2"]} هم تأیید می‌کند" : null),
        On("^ <if> {cond} <is> ،? به/برای/پیش/نزد {who2} هم/نیز می? رود/میرود/برود/بره/میره/ره/ارسال_شود/فرستاده_شود/ارجاع_شود $", m => m.Words("cond").Count() <= 12 && m.Approved ? $"اگر {m["cond"]} باشد {m["who2"]} هم تأیید می‌کند" : null),
    ];

    private const string Mark = "امتیاز/نمره", Gives = "می? دهد/میدهد/بدهد/ده/میده/بده/دهند/میدهند/بدهند";
    private const string MarkedThings = "موارد/معیارها/معیار_ها/شاخصها/شاخص_ها/محورها/ایتمها/ایتم_ها/سوالات/سوالها/بندها/ملاکها/موضوعات/عوامل";

    /// <summary>«کارمند خودارزیابی می‌کند (امتیاز نظم، امتیاز همکاری …). مدیر به همان موارد امتیاز می‌دهد»: a mark of theirs for each of them, beside the first ones — never over them.</summary>
    private static string? MarksAgain(Said m)
    {
        var marks = m.MarksBefore();
        if (marks.Count is 0 or > 12) return null;
        // («مدیر مستقیم او»: «از نظر مدیر»)
        var who = Lexicon.Manages.Contains(m.Word("who")) && m.Words("who").Skip(1).All(w => w is "مستقیم" or "او" or "وی" or "خود" or "خودش" or "واحد" or "متقاضی" or "کارمند" or "بلافصل") ? ComposerText.Words(m["who"])[0] : m["who"];
        return $"{m["who"]} {string.Join("، ", marks.Select(x => $"{x.What} از نظر {who}{(m.Has("num") && m.Has("num2") ? $" ({m["num"]} تا {m["num2"]})" : x.Limits)}"))} را ثبت می‌کند";
    }

    /// <summary>Somebody named only as who comes before another: they do the same, first.</summary>
    private static string? InTurn(Said m)
    {
        var does = m.Words("v").ToList();
        if (does.Count is 0 or > 6 || m.Elsewhere("who") || !(does.Any(Lexicon.Approve.Contains) || does.Any(Lexicon.Review.Contains) || does.Contains("امضا")) || does.Any(w => w is "اگر" or "را" && does.Count > 5)) return null;
        return $"{m["who"]} {m["v"].TrimEnd('.')}. سپس {m["who2"]} {m["v"]}";
    }

    /// <summary>Somebody of the organisation who is asked («از واحد حقوقی استعلام می‌شود»): what they answer is written down. «از بانک مرکزی …»، «از اداره گذرنامه …» is asked outside.</summary>
    private static string? Asked0(Said m) => m.Words("who").Any(w => w is "مرکزی" or "احوال" or "سازمان" or "شرکت" or "پلیس" or "دادگستری" or "بیمه") || !(Lexicon.TitleHeads.Contains(m.Word("who")) || Lexicon.Jobs.Contains(m.Word("who")) || Lexicon.Calling(m.Word("who"))) || !m.InHouse("who") ? null
        : $"{m["who"]} پاسخ استعلام را ثبت می‌کند";

    /// <summary>A mark for each of several things («به کیفیت کار، نظم و همکاری خود»); null where it is one thing, or people.</summary>
    private static string? MarkedEach(Said m)
    {
        if (m.Bracketed || m.Words("x").Count() > 30 || m.Holds("x", "را", "که", "تا", "باید") || System.Text.RegularExpressions.Regex.IsMatch(m["x"], @"(?<!\p{L})به\s")) return null;
        var said = System.Text.RegularExpressions.Regex.Replace(m["x"], @"^(?:هر\s*یک|هر\s*کدام|همه|تمام|موارد)\s+(?:از\s+)?(?:موارد\s+)?", "");
        var things = said.Split(['،', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (things.Count == 0) return null;
        things = [.. things.SkipLast(1), .. things[^1].Split(" و ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        things = [.. things.Select(x => System.Text.RegularExpressions.Regex.Replace(x.StartsWith("و ", StringComparison.Ordinal) ? x[2..] : x, @"\s+(?:خود|خودش|او|وی|کارمند|متقاضی)$", ""))];
        // («به خرید و انبار نمره می‌دهند»: offices, not what is judged of them)
        if (things.Count is < 2 or > 12 || things.Any(x => ComposerText.Words(x) is { Length: 0 or > 5 } or ["درخواست" or "پرونده" or "طرح" or "پیشنهاد", ..]) || m.Named("x") is { Guess: false }) return null;
        var limits = m.Has("num") && m.Has("num2") ? $" ({m["num"]} تا {m["num2"]})" : "";
        return $"{string.Join("، ", things.Select(x => $"{Said0(m)} {x}{limits}"))} را ثبت می‌کند";
    }

    /// <summary>What a mark is of («کیفیت کار»): nothing for the case itself; null for whoever it is given to.</summary>
    private static string? Marked(Said m) => m.Words("x").Count() > 5 || m.Word("x") is "همان" or "همین" or "این" or "ان" && m.Words("x").Skip(1).Any(MarkedThings.Replace('_', ' ').Split('/').Contains) || m.Bracketed || m.Holds("x", "را", "که", "و", "از") || m.Named("x") is { Guess: false } ? null
        : m.Word("x") is "درخواست" or "پرونده" or "ان" or "او" or "وی" or "هر" or "همان" or "این" or "متقاضی" or "کارمند" or "طرح" or "پیشنهاد" or "نامزد" or "داوطلب" or "شرکت" or "نفر" or "فرد" or "مشتری" or "همکار" ? "" : " " + m["x"];
    private static string Said0(Said m) => m.Holds0("نمره") ? "نمره" : "امتیاز";

    private const string Was = "بود/باشد/باشه/است/هست/بودند/باشند/داشت/دارد/داره/داشته_باشد/داشته_باشه/نداشت/نداشته_باشد/نبود/نباشد/نباشه/نیست";
    private const string It = "ان_را/انها_را/ان_ها_را/درخواست_را/پرونده_را/مدارک_را/این_را/درخواست/ان_رو/درخواست_رو";

    /// <summary>
    /// A finding with two ways, one of which goes back: «اگر کامل بود به رئیس شعبه می‌رود و اگر ناقص بود به کارمند برمی‌گردد» is «اگر ناقص بود به کارمند برمی‌گردد. سپس به رئیس
    /// شعبه می‌رود» — whoever looked at it is who sends it back; an end stays the other way of it. Null for a choice of the form or an amount, and when both ways go on.
    /// </summary>
    private static string? GoesBack(Said m)
    {
        if (m.Has("c") && (!Judged(m, "c") || m.Label("c") is { Length: > 0 }) || m.Has("c2") && (!Judged(m, "c2") || m.Label("c2") is { Length: > 0 })) return null;
        bool Back(string of) => m.Words(of).Count() <= 12 && m.Words(of).Any(w => Lexicon.Return.Contains(w) && w is not ("گردد" or "ارجاع") || w is "برمیگرداند" or "برگرداند" or "برمیگرده" or "برگرده" or "برمیگردونه" or "برگردونه" or "برمیگردانند" or "برمی" or "بر")
            // («مبلغ به حساب مشتری برگردانده می‌شود»، «به فروشنده برگردانده می‌شود»: money and goods, not the case)
            && !m.Holds(of, "اگر", "چنانچه", "وگرنه", "مبلغ", "وجه", "پول", "حساب", "کالا", "جنس", "فروشنده", "کننده", "کارمزد", "وثیقه", "هزینه", "انبار");
        var (a, b) = (Back("a"), Back("b"));
        if (a == b) return null;
        // (what goes back, and when: the first way of it said the other way round when only that is told)
        var (goes, back) = a ? (m["b"], m["a"]) : (m["a"], m["b"]);
        var no = a ? m.Has("c") ? $"اگر {m["c"]} {m.WasOf("c")}" : $"اگر {m["ok"]} کرد" : m.Has("c2") ? $"اگر {m["c2"]} {m.WasOf("c2")}" : m.Has("c") ? Otherwise(m.WasOf("c")) is { } denied ? $"اگر {m["c"]} {denied}" : "" : $"اگر {m["ok"]} نکرد";
        if (no.Length == 0 || goes.Contains("اگر", StringComparison.Ordinal)) return null;
        goes = goes.Trim(' ', '،', '.');
        return ComposerText.Words(goes).Any(w => w is "بسته" or "مختومه" or "خاتمه" or "پایان" or "تمام") ? $"{no} {back.Trim(' ', '،', '.')}. در غیر این صورت {goes}" : $"{no} {back.Trim(' ', '،', '.')}. سپس {goes}";
    }

    /// <summary>Some information by its name, and nothing else said of it.</summary>
    private static bool Limited(Said m) => m.Words("x").Count() is >= 1 and <= 4 && !m.Holds("x", "را", "که", "به", "تا", "از", "و", "برای") && m.Named("x") is null or { Guess: true }
        // («…؛ بیشتر از آن قبول نمی‌شود»: what comes of more is said)
        && m.Next is not ("بیشتر" or "بیش" or "بالاتر" or "مازاد" or "کمتر" or "پایینتر");

    /// <summary>A name of a few words and, in brackets, the information it holds («پیشنهادها (نام شرکت، مبلغ پیشنهادی)»).</summary>
    private static bool Rows(string said) => said.IndexOf('(') is > 0 and var opens && !said[..opens].Contains('،') && ComposerText.Words(said[..opens]) is { Length: >= 1 and <= 4 } name && !name.Any(w => w is "و" or "شده" or "شد" || Lexicon.Finite.Contains(Lexicon.Read(w)))
        && Informed([.. said[(opens + 1)..].Trim(' ', ')').Split(['،', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]);

    /// <summary>«بود» ↔ «نبود»: what a finding is when it is not so.</summary>
    private static string? Otherwise(string was) => ComposerText.Norm(was) switch
    {
        "بود" or "بودند" => "نبود", "باشد" or "باشند" or "باشه" => "نباشد", "است" or "هست" => "نیست", "داشت" => "نداشت", "دارد" or "داره" => "ندارد", "داشته باشد" or "داشته باشه" => "نداشته باشد",
        "نبود" => "بود", "نباشد" or "نباشه" => "باشد", "نیست" => "است", "نداشت" => "داشت", "نداشته باشد" => "داشته باشد", _ => null,
    };

    /// <summary>What somebody finds a thing to be («کامل»، «بدون ایراد»), nothing that is compared.</summary>
    // («موافق بود»: whoever approves, not what is looked at; «یک روز به پایان مهلت مانده بود»: when, not how it was found)
    private static bool Judged(Said m, string name) => m.Words(name).Count() is >= 1 and <= 6 && !m.Compares(name) && m.Named(name) is null && !m.Words(name).All(w => w is "موافق" or "راضی")
        && !m.Words(name).Any(w => Lexicon.Units.Contains(w) || w is "مهلت" or "موعد" or "سررسید" or "فرصت" or "وقت");

    private const string Within = "ظرف/طی/در/تا/حداکثر/حداکثر_ظرف/حداکثر_تا/ظرف_مدت/در_مدت/باید_ظرف/باید_تا/باید_حداکثر/نهایتا_تا/نهایتا";
    private static readonly string[] Chiefs = ["مدیر", "رییس", "معاون", "مدیران", "کارشناس", "واحد", "شعبه", "بخش", "مرحله", "درخواست", "فرم"];

    /// <summary>One piece of work with two deadlines, by what the case is: whoever it goes to (or who was said to do it) does it in the one way or the other.</summary>
    private static string? Timed(Said m, bool does)
    {
        if (m.Words("c").Count() > 7 || m.Words("c2").Count() > 7 || m.Words("n").Count() > 3 || does && (m.Words("y").Count() > 10 || m.Holds("y", "اگر", "چنانچه", "که") || !Works(m.Words("y"))) || !does && !m.Words("v").Any(w => Lexicon.Work.Contains(w) || Lexicon.Review.Contains(w) || w is "پاسخ" or "انجام" or "تمام" or "جواب" or "حل" or "رفع")) return null;
        var work = does ? Bare(m["y"]) : m.Holds("v", "پاسخ", "جواب") ? "پاسخ می‌دهد" : m.Holds("v", "تایید") ? "تأیید می‌کند" : m.Holds("v", "حل", "رفع") ? "مشکل را رفع می‌کند" : "رسیدگی می‌کند";
        return $"اگر {m["c"]} باشد {m["who"]} ظرف {m["dur"]} {work}. {(m.Has("c2") ? $"اگر {m["c2"]} باشد" : "در غیر این صورت")} {m["who"]} ظرف {m["dur2"]} {work}";
    }

    /// <summary>A paper that is made: a few words, nobody in them.</summary>
    private static bool Made(Said m) => m.Words("obj").Count() is >= 1 and <= 4 && !m.Holds("obj", "را", "و", "که", "به", "از") && m.Named("obj") is null or { Guess: true };

    /// <summary>What is listed after a colon («سخت‌افزار، نرم‌افزار، شبکه»): choices, with commas between them; null when it is a sentence.</summary>
    private static string? Listing(Said m, string name)
    {
        var said = m[name].Trim(' ', '.', '،');
        return (said.Contains('،') || m.Words(name).Contains("یا")) && !m.Words(name).Any(w => w is "را" or "که" or "به" || Lexicon.Finite.Contains(w)) ? said : null;
    }

    /// <summary>Everybody, or whoever works there («هر کارمندی»، «همه کارکنان»، «هر کسی»).</summary>
    private static bool Whoever(Said m) => m.Words("x").Count() <= 5 && m.Word("x") is "هر" or "هرکس" or "هرکسی" or "همه" or "تمام" or "کلیه" or "همکاران" or "کارکنان" or "پرسنل" or "کارمندان" && !m.Holds("x", "مدیر", "رییس", "معاون", "مدیران", "کارشناس", "واحد", "شعبه", "بخش");
}
