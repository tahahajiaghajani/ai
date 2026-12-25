using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

internal sealed partial class WaysText
{
    /// <summary>Everyday turns of phrase (<c>readings/wordings.txt</c> of the tests holds them all), each in the words the rules know best.</summary>
    private static Way[] Everyday() =>
    [
        // ------------------------------------------------------------- approvals
        On("^ {ok} {who} را? لازم/نیاز/احتیاج دارد/دارند/داره/دارن {note$}?", m => Noted(m, $"{m["who"]} تأیید می‌کند")),
        On("^ تاییدکننده/تایید_کننده/تصویبکننده/تصویب_کننده {who} <is> {note$}?", m => Noted(m, $"{m["who"]} تأیید می‌کند")),
        On("^ مرحله {ok} {who} <is> {note$}?", m => m.Approves("who") ? null : Noted(m, $"{m["who"]} تأیید می‌کند")),
        On("می? فرستیم/میفرستیم/فرستند/میفرستند/فرستیمش/دهیم/میدهیم/دیم/میدیم برای/به/پیش/نزد {who} که/تا {ok} <do>", m => $"{m["who"]} تأیید می‌کند"),
        // «درخواست پس از تأیید مدیر مالی ادامه پیدا می‌کند»
        On("^ درخواست/پرونده/فرم/کار/فرایند پس/بعد از {ok} {who} ادامه/پیش/جلو پیدا? می? کند/یابد/رود/میکند/مییابد/میرود/کنه/ره/میره/میکنه {note$}?", m => m.Approves("who") ? null : Noted(m, $"{m["who"]} تأیید می‌کند")),
        // «… و برای خود همکار می‌فرستد تا تأیید کند؛ اگر اصلاح خواست دوباره طرح می‌زند»
        On("و? برای/به/نزد/پیش خود? {app} می? فرستد/میفرستد/بفرستد/فرستند/میفرستند/فرسته/میفرسته تا/که {ok} <do>", m => $". {m["app"]} تأیید می‌کند"),
        On("^ <if> {x}? اصلاح/اصلاحات/تغییر/تغییرات/اصلاحی خواست/داشت/لازم_داشت/لازم_بود/خواستند/بخواهد ،? {y}? دوباره/مجددا/مجدد/از_نو {rest$}", m => m.Approved && m.Words("x").Count() <= 3 && m.Words("y").Count() <= 4 && m.Named("rest") is null ? "اگر رد کرد به مرحله قبل برمی‌گردد" : null),
        // «کارشناس مالی گزارش را برای مدیر مالی ارسال می‌کند تا تأیید کند»: he sends it, the other approves
        On("را برای/به/نزد/پیش {who} ارسال/ارجاع/ارایه/تحویل می? کند/دهد/میکند/میدهد/بکند/بدهد/نماید/کنه/ده/میکنه/میده تا/که {ok} <do>", m => $"را ارسال می‌کند. {m["who"]} تأیید می‌کند"),
        On("را برای/به/نزد/پیش {who} می? فرستد/میفرستد/بفرستد/فرسته/میفرسته/بفرسته تا/که {ok} <do>", m => $"را ارسال می‌کند. {m["who"]} تأیید می‌کند"),
        On("را برای/به/نزد/پیش {who} ارسال/ارجاع/ارایه/تحویل می? کند/دهد/میکند/میدهد/بکند/بدهد/نماید/کنه/ده/میکنه/میده تا/که {w} <do>", m => $"را ارسال می‌کند. {m["who"]} {m["w"]} می‌کند"),
        On("را برای/به/نزد/پیش {who} می? فرستد/میفرستد/بفرستد/فرسته/میفرسته/بفرسته تا/که {w} <do>", m => $"را ارسال می‌کند. {m["who"]} {m["w"]} می‌کند"),
        // «منابع انسانی هم باید موافق باشد»
        On("{who} باید موافق باشد/باشه/باشند/باشن", m => m.Before is "اگر" or "چنانچه" or "وقتی" ? null : $"{m["who"]} تأیید می‌کند"),
        On("{who} هم/نیز باید موافق باشد/باشه/باشند/باشن", m => m.Before is "اگر" or "چنانچه" or "وقتی" ? null : $"{m["who"]} هم تأیید می‌کند"),
        // «تا ۵۰ میلیون … رئیس شعبه …؛ وام‌های بالاتر را مدیر مالی تأیید می‌کند»: than the amount just said
        On("و/ولی/اما? مبالغ/ارقام/موارد/مبلغهای بالاتر/بیشتر/بزرگتر/بزرگ_تر را {who} {rest$}", Higher),
        On("و/ولی/اما? {x} های/ها بالاتر/بیشتر/بزرگتر/بزرگ_تر را {who} {rest$}", m => m.Words("x").Count() == 1 && !Lexicon.Finite.Contains(m.Word("x")) ? Higher(m) : null),
        On("و/ولی/اما? مبالغ/ارقام/موارد/مبلغهای بالاتر/بیشتر/بزرگتر/بزرگ_تر با/بر_عهده/به_عهده {who} <is>? $", Higher),
        On("و/ولی/اما? {x} های/ها بالاتر/بیشتر/بزرگتر/بزرگ_تر با/بر_عهده/به_عهده {who} <is>? $", m => m.Words("x").Count() == 1 && !Lexicon.Finite.Contains(m.Word("x")) ? Higher(m) : null),
        On("و/ولی/اما? مبالغ/ارقام/موارد/مبلغهای بالاتر/بیشتر/بزرگتر/بزرگ_تر به {who} ارجاع/ارسال/فرستاده/داده/سپرده/می_رود/میرود {v$}?", Higher),
        On("و/ولی/اما? {x} های/ها بالاتر/بیشتر/بزرگتر/بزرگ_تر به {who} ارجاع/ارسال/فرستاده/داده/سپرده/می_رود/میرود {v$}?", m => m.Words("x").Count() == 1 && !Lexicon.Finite.Contains(m.Word("x")) ? Higher(m) : null),
        // «هر دو که تأیید کردند، …»
        On("^ هر_دو/هردو/هر_سه که {ok} کردند/کنند/کرده_باشند/دادند/بدهند ،? {rest$}", m => $"وقتی {(m.Sentence("سه") ? "هر سه" : "هر دو")} تأیید کردند، {m["rest"]}"),
        // «وگرنه مدیر مالی کافی است»
        On("<else> {who} کافی/بس <is>", m => $"در غیر این صورت {m["who"]} تأیید می‌کند"),
        On("<else> {who} کافیه/بسه/کفایت_می_کند/کفایت_میکند", m => $"در غیر این صورت {m["who"]} تأیید می‌کند"),
        // «بالاتر از آن نیاز به امضای معاون شعبه دارد»
        On("نیاز/نیازی/احتیاج به امضا/امضای {who}", m => $"نیاز به تأیید {m["who"]}"),
        // «مدیر مالی تا ۵۰ میلیون خودش تأیید کند، بالاتر را بفرستد برای کمیته»
        On("{who} تا {num} را? خودش/خود {ok} <do> ،? و? بالاتر/بیشتر/بقیه/مابقی {x}? را? بفرستد/بفرسته/می_فرستد/میفرستد/میفرسته/ارجاع_دهد/بدهد/بده برای/به/پیش/واسه {who2} $", m => m.Words("x").Count() <= 2 ? $"تا {m["num"]} را {m["who"]} تأیید می‌کند و بیشتر از آن را {m["who2"]}" : null),
        // «رئیس شعبه درخواست را امضا می‌کند»: signing what was asked is approving it, a contract is work
        On("{who} باید? {when}? درخواست/فرم/ان/پرونده? را? امضا <do>", m => m.Words("when").Count() > 6 || m.Has("when") && !m.Holds("when", "روز", "ساعت", "هفته", "کاری") || m.Earlier("قرارداد", "حکم", "سند", "نامه", "چک", "صورتجلسه", "تعهدنامه", "گواهی", "ضمانتنامه", "توافقنامه", "ابلاغ", "صورتحساب", "رسید", "معرفینامه") ? null : $"{m["who"]} {m["when"]} تأیید می‌کند"),
        On("{who} و {who2} هر_دو/هردو? باید? هر_دو/هردو? درخواست/فرم/ان/پرونده? را? امضا <do>", m => m.Earlier("قرارداد", "حکم", "سند", "نامه", "چک", "صورتجلسه", "تعهدنامه", "گواهی", "ضمانتنامه", "توافقنامه", "ابلاغ", "صورتحساب", "رسید", "معرفینامه") ? null : $"{m["who"]} و {m["who2"]} تأیید می‌کنند"),
        // «مدیر مستقیم اگر موجه بداند تأیید می‌کند، اگر نه رد می‌کند و …»: that is what approving is
        On("^ {who} ،? <if> {x} بداند/بدونه/دانست/ببیند/ببینه/دید/دیدند/تشخیص_دهد/تشخیص_بدهد/تشخیص_داد/بود/باشد/باشه ،? {ok} <do> ،? و? <if> نه/نبود/نباشد/ندانست/نباشه ،? رد/مخالفت <do> و {y$}", m => Just(m) ? $"{m["who"]} تأیید می‌کند. در صورت رد {m["y"]}" : null),
        On("^ {who} ،? <if> {x} بداند/بدونه/دانست/ببیند/ببینه/دید/دیدند/تشخیص_دهد/تشخیص_بدهد/تشخیص_داد/بود/باشد/باشه ،? {ok} <do> ،? و? <if> نه/نبود/نباشد/ندانست/نباشه ،? رد/مخالفت <do> $", m => Just(m) ? $"{m["who"]} تأیید می‌کند" : null),
        On("^ {who} ،? <if> {x} بداند/بدونه/دانست/ببیند/ببینه/دید/دیدند/تشخیص_دهد/تشخیص_بدهد/تشخیص_داد/بود/باشد/باشه ،? {ok} <do> ،? و? <else> ،? رد/مخالفت <do> {y$}?", m => Just(m) ? $"{m["who"]} تأیید می‌کند{(m.Has("y") ? ". در صورت رد " + Regex.Replace(m["y"], @"^\s*و\s+", "") : "")}" : null),
        On("^ {who} ،? <if> {x} بداند/بدونه/دانست/ببیند/ببینه/دید/دیدند/تشخیص_دهد/تشخیص_بدهد/تشخیص_داد/بود/باشد/باشه ،? {ok} <do> $", m => Just(m) ? $"{m["who"]} تأیید می‌کند" : null),

        // «رئیس شعبه ظرف دو روز موافقت خودش را اعلام می‌کند»
        On("{who} {when}? موافقت/رضایت/تایید/نظر_موافق یا? مخالفت/عدم_موافقت/عدم_تایید? خود/خودش/خویش/خودشان را اعلام/ابراز/ثبت/اظهار <do>", m => m.Words("when").Count() > 6 || m.Has("when") && !m.Holds("when", "روز", "ساعت", "هفته", "کاری", "باید") ? null : $"{m["who"]} {m["when"]} تأیید می‌کند"),
        // «مدیر بازرسی گزارش را تأیید و پرونده را می‌بندد»: the second verb is no verb of the first
        On("{who} {x}? {ok} و {y} را {z}? می? بندد/ببندد/میبندد/بنده/ببنده/میبنده/نویسد/بنویسد/مینویسد/فرستد/بفرستد/میفرستد/گذارد/بگذارد/میگذارد $", m => m.Words("x").Count() <= 8 && m.Words("y").Count() <= 6 && m.Words("z").Count() <= 5 && !m.Holds("x", "و", "که", "از", "با") && !m.Holds("y", "و", "که") ? $"{m["who"]} {m["x"]} تأیید می‌کند و {m.Whole[(m.Whole.IndexOf(" و ", StringComparison.Ordinal) + 3)..]}" : null),

        // «رئیس شعبه رفع سوء اثر را تأیید و به مشتری پیامک ارسال می‌شود»: they approve, and then it is sent
        On("{who} {x}? {ok} و به {app} پیامک/ایمیل/پیام/اطلاع/خبر {v$}", m => m.Words("x").Count() <= 8 && !m.Holds("x", "و", "که", "از", "با", "به") && m.Words("v").Count() <= 5 && !m.Holds("v", "که", "اگر") ? $"{m["who"]} {m["x"]} تأیید می‌کند و به {m["app"]} {m.Channel} ارسال می‌شود" : null),
        // «اگر تا ۳ روز جواب نداد خودکار تأیید شده حساب می‌شود»: nothing approves by itself
        On("^ <if> {a} نداد/ندهد/نده/نکرد/نکند/نکنه/نرسید/نبود ،? {b}? {ok} شده? {c}? حساب/تلقی/محسوب/فرض/منظور می? شود/میشود/بشود/بشه/میشه/شه/گردد/میگردد $", Silence),
        On("^ <if> {a} نداد/ندهد/نده/نکرد/نکند/نکنه/نرسید/نبود ،? خودکار/خودبه_خود/اتوماتیک/به_صورت_خودکار/به_طور_خودکار {ok} می? شود/میشود/بشود/بشه/میشه/شه/گردد/میگردد $", Silence),
        On("^ عدم_پاسخ/سکوت/پاسخ_ندادن/جواب_ندادن {a}? به_منزله/به_منزله_ی/به_معنی/به_معنای/یعنی {ok} <is>? $", Silence),

        // ------------------------------------------------------------- work
        // «کمیته اعتباری درباره پرداخت قسط بعدی تصمیم می‌گیرد: پرداخت، تعلیق یا فسخ»
        On("^ {who} {x}? تصمیم می? گیرد/بگیرد/میگیرد/گیرند/میگیرند/بگیرند/گیره/میگیره ، {list$}", Decides),
        // «۱۰ روز مهلت ارسال پیشنهاد است»: the case waits for them
        On("و? {dur} مهلت/فرصت/زمان/وقت ارسال/دریافت/ارایه/تحویل پیشنهاد/پیشنهادها/پیشنهاد_ها/مدارک/رزومه/رزومهها/رزومه_ها/پاکت/پاکتها/پاکت_ها/قیمت/درخواست <is>", m => $". {m["dur"]} صبر می‌کنیم"),
        // «موضوع در کمیته استان مطرح می‌شود. پس از تصویب، …»
        On("{x}? در {who} مطرح/طرح <done>", m => m.Words("x").Count() <= 6 && m.Who("who")?.Actor.Kind == ActorKinds.Group ? $"{m["who"]} {(m.Decided ? "تأیید می‌کند" : "بررسی می‌کند")}" : null),
        // «نامه نقص می‌زند»
        On("نامه {x}? می? زند/میزند/بزند/زنند/میزنند/بزنند/زنه/میزنه/بزنه $", m => m.Words("x").Count() <= 3 && !m.Holds("x", "را", "به", "و") ? $"نامه {m["x"]} را ارسال می‌کند" : null),
        // «صدور حکم و اطلاع به مدیر واحد»: a title of two
        On("^ {w} {x}? و اطلاع/اطلاعرسانی/اطلاع_رسانی/ابلاغ به {app} $", m => m.Words("x").Count() <= 5 && !m.Holds("x", "و", "را", "توسط") ? $"{m["w"]} {m["x"]}. به {m["app"]} اطلاع داده می‌شود" : null),
        On("^ {w} {x}? و اطلاع/اطلاعرسانی/اطلاع_رسانی/ابلاغ به {who} $", m => m.Words("x").Count() <= 5 && !m.Holds("x", "و", "را", "توسط") ? $"{m["w"]} {m["x"]}. به {m["who"]} اطلاع داده می‌شود" : null),
        // «… نام پروژه را تعیین می‌کند و یک کارشناس فنی معرفی می‌شود»: by whoever does the rest
        On("و یک {who} انتخاب/تعیین/معرفی/مشخص <done>", m => $"و {m["who"]} را تعیین می‌کند"),
        // «… و نام کاربری را به کارمند اعلام می‌کند»: whoever tells it writes it down
        On("و {l} را به {app} اعلام/اطلاع می? کند/دهد/میکند/میدهد/کنه/ده/میکنه/میده/کنند/دهند/میکنند/میدهند $", m => Value(m) ? $"و {m["l"]} را ثبت می‌کند. به {m["app"]} اطلاع داده می‌شود" : null),
        On("^ {who} {l} را به {app} اعلام/اطلاع می? کند/دهد/میکند/میدهد/کنه/ده/میکنه/میده/کنند/دهند/میکنند/میدهند $", m => Value(m) ? $"{m["who"]} {m["l"]} را ثبت می‌کند. به {m["app"]} اطلاع داده می‌شود" : null),

        On("{who} {when}? پس/بعد از انجام کار/ان/این_کار/ان_کار/کارها/کارش ،? {rest$}", m => m.Has("when") && (m.Words("when").Count() > 6 || !m.Holds("when", "روز", "ساعت", "هفته", "ماه")) || m.Named("rest") is not null ? null : $"{m["who"]} {m["when"]} {m["rest"]}"),

        On("^ وارد/ثبت/درج/نوشتن/تکمیل/پر کردن? {l} با/بر_عهده/به_عهده/کار/وظیفه {who} <is> {note$}?", m => m.Named("l") is null && m.Words("l").Count() <= 8 ? Noted(m, $"{m["who"]} {m["l"]} را ثبت می‌کند") : null),

        // «بعد از تأیید | اداره حقوقی شماره سند را ثبت می‌کند»: whoever approves nothing does not end the opening
        On("^ پس/بعد از {ok} {who} ،? {rest$}", m => m.Approves("who") || !m.Approved || m.Named("rest") is not null || !Works(m.Words("rest")) ? null : $"سپس {m["who"]} {m["rest"]}"),
        On("^ بعد/وقتی که? {ok} شد/کرد/گرفت {who} ،? {rest$}", m => m.Named("rest") is not null || !Works(m.Words("rest")) || !m.Approved ? null : $"سپس {m["who"]} {m["rest"]}"),
        // «به کارشناس حقوقی داده می‌شود تا نظرش را بنویسد»
        On("^ {x}? به {who} تحویل? داده/سپرده/فرستاده/واگذار/ارسال/ارجاع/محول <done> تا/که/و {rest$}", m => m.Named("rest") is not null || !Enters(m.Words("rest")) ? null : Sent(m)),
        On("^ {x}? در اختیار {who} قرار می? گیرد/میگیرد/بگیرد/گیره/میگیره تا/که/و {rest$}", m => m.Named("rest") is null && Works(m.Words("rest")) ? Sent(m) : null),
        On("^ نفر/مرحله/قدم/گام/کار بعد/بعدی {who} <is> که/و/تا? {rest$}", m => Works(m.Words("rest")) ? $"سپس {m["who"]} {m["rest"]}" : null),
        On("^ قدم/گام/مرحله/کار بعد/بعدی ، {who} {rest$}", m => Works(m.Words("rest")) ? $"سپس {m["who"]} {m["rest"]}" : null),
        On("^ {n}? برمی_گردد/برمیگردد/برگردد/برمی_گرده/برمیگرده به {who} تا/که/و {rest$}", m => m.Words("n").Count() <= 2 && Again(m) ? $"سپس {m["who"]} {Done(Bare(m["rest"]))}." : null),
        On("^ {n}? به {who} برمی_گردد/برمیگردد/برگردد/برمی_گرده/برمیگرده تا/که/و {rest$}", m => m.Words("n").Count() <= 2 && Again(m) ? $"سپس {m["who"]} {Done(Bare(m["rest"]))}." : null),
        On("^ {n}? به {app} برمی_گردد/برمیگردد/برگردد/برمی_گرده/برمیگرده تا/که/و {rest$}", m => m.Words("n").Count() <= 2 && Again(m) ? $"سپس {m["app"]} {Done(Bare(m["rest"]))}." : null),
        On("^ وقتی/وقتی_که/بعد_از_این_که/بعد_از_اینکه {dur} گذشت/بگذرد/سپری_شد ،? {who} {rest$}", m => m.Words("rest").Any(Lexicon.Negative.Contains) ? null : $"{m["dur"]} بعد، {m["who"]} {m["rest"]}"),

        // «از راننده توضیح خواسته می‌شود»
        On("از {who} {x} خواسته/گرفته/پرسیده <done> $", m => m.Words("x").Count() <= 3 && (m.Holds("x", "توضیح", "توضیحات", "دلیل", "علت", "مدرک", "مدارک", "نظر") || Lexicon.IsData([.. m.Words("x")])) ? $"{m["who"]} {m["x"]} را ثبت می‌کند" : null),
        On("از {app} {x} خواسته/گرفته/پرسیده <done> $", m => m.Words("x").Count() <= 3 && (m.Holds("x", "توضیح", "توضیحات", "دلیل", "علت", "مدرک", "مدارک", "نظر") || Lexicon.IsData([.. m.Words("x")])) ? $"{m["app"]} {m["x"]} را ثبت می‌کند" : null),
        // «دبیرخانه پیشنهاد را به واحد مربوطه می‌فرستد. مدیر واحد مربوطه …»: which unit it is, whoever sends it says
        On("{who} {x}? به واحد/شعبه/اداره/بخش مربوطه/مربوط/ذیربط/ذی_ربط ارسال/ارجاع/معرفی? می? کند/میکند/کنه/میکنه/دهد/میدهد/بده/میده/فرستد/میفرستد/بفرستد/میفرسته $", m => m.Words("x").Count() <= 7 && !m.Holds("x", "که", "اگر") ? $"واحد مربوطه را {m["who"]} مشخص می‌کند" : null),
        // «مسئول املاک سه ماه مانده به پایان قرارداد مشخصات ملک و … را وارد می‌کند»: when it is begun
        On("^ {who} {dur} مانده/باقی_مانده/قبل_از/پیش_از به? پایان/اتمام/انقضای/انقضا/سررسید قرارداد/مدت_قرارداد/اعتبار/بیمه_نامه/مدت/دوره/سال {rest$}", m => m.Word("rest") is "و" or "به" || !m.Early0 ? null : Begun(m)),

        // «وگرنه کارمند در لیست انتظار قرار می‌گیرد»: whoever works on it puts them there
        On("{app} در لیست/فهرست/صف/نوبت {x} قرار می? گیرد/میگیرد/بگیرد/گیره/میگیره $", m => m.Words("x").Count() <= 2 ? $"درخواست در {m.Whole[m.Whole.IndexOf(" در ", StringComparison.Ordinal)..][4..].Split(" قرار")[0]} ثبت می‌شود" : null),

        // ------------------------------------------------------------- what is entered, and its choices
        // «مدیر واحد نام کارمند، سمت پیشنهادی و دلیل را پیشنهاد می‌دهد»
        On("^ {who} {l} را پیشنهاد می? دهد/میدهد/بدهد/میده/کند/میکند $", m => m.Named("l") is null && (m["l"].Contains('،') || m.Holds("l", "و")) && Lexicon.IsData([.. m.Words("l")]) ? $"{m["who"]} {m["l"]} را ثبت می‌کند" : null),
        // «امتیاز بالای ۷۰ پاداش دارد: اداره مالی …»
        On("^ {l} <over> {num} {x} دارد/داره/می_گیرد/میگیرد ، {rest$}", m => m.Words("l").Count() <= 3 && m.Words("x").Count() <= 2 && m.Whole.Split(m["rest"])[0].Contains(':') && m.Words("rest").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) ? $"اگر {m["l"]} بیشتر از {m["num"]} باشد، {m["rest"]}" : null),
        // «هر کسی می‌تواند گزارش بدهد. موضوع، شرح و تاریخ وقوع را می‌گیرد»: the form asks it of whoever starts
        On("^ {l} را می? گیرد/میگیرد/بگیرد/گیریم/میگیریم/گیرند/میگیرند/پرسد/میپرسد/بپرسد/پرسیم/میپرسیم/خواهد/میخواهد/خواهیم/میخواهیم $", m => m.Early && m["l"].Contains('،') && m.Named("l") is null && Lexicon.IsData([.. m.Words("l")]) ? $"متقاضی {m["l"]} را ثبت می‌کند" : null),
        On("^ {l} یکی/یک_مورد? از {a} است/باشد/می_باشد/هست $", m => m.Labelled("l") && Several(m, "a") is { } of ? $"{m["l"]} {of} است." : null),
        On("^ گزینه_های/گزینهها/حالت_های/مقادیر/انواع {l} {a} هستند/است/می_باشند/عبارتند_از? $", m => m.Labelled("l") && Several(m, "a") is { } of ? $"{m["l"]} {of} است." : null),
        On("و {l} را از بین/میان {a} انتخاب <do>", m => m.Words("l").Count() <= 5 && Several(m, "a") is { } of ? $"و {m["l"]} ({of}) را وارد می‌کند" : null),
        On("^ {app} {l} را از بین/میان {a} انتخاب <do>", m => m.Words("l").Count() <= 5 && Several(m, "a") is { } of ? $"{m["app"]} {m["l"]} ({of}) را وارد می‌کند" : null),
        On("مشخص/تعیین/معلوم/اعلام <do> که? {x} {a} است/باشد/هست یا {b} $", m => m.Words("x").Count() == 1 && m.Words("a").Count() <= 2 && m.Words("b").Count() <= 2 && !m.Holds("b", "نه", "خیر", "نیست") ? $"نوع {m["x"]} ({m["a"]}، {m["b"]}) را وارد می‌کند" : null),
        On("و {l} است/هست که {a} یا {b} است/باشد/هست $", m => m.Words("l").Count() <= 4 && m.Words("a").Count() <= 2 && m.Words("b").Count() <= 2 && Lexicon.IsData([.. m.Words("l")]) ? $"و {m["l"]} ({m["a"]}، {m["b"]}) است" : null),
        On("و/یا در_صورت نیاز/تمایل/لزوم/وجود/امکان/داشتن {l} را? ثبت/وارد/درج {v$}", m => m.Named("l") is null && m.Words("l").Count() <= 5 && Lexicon.IsData([.. m.Words("l")]) ? $"و {m["l"]} (اختیاری) {(m.Whole.Contains(" را ", StringComparison.Ordinal) ? "را " : "")}ثبت {m["v"]}" : null),
        On("^ {a$} . <if> خواست/بخواهد/لازم_بود/لازم_باشد/مایل_بود/دوست_داشت ،? {l} را هم/نیز? {v$}", m => m.Named("l") is null && m.Words("l").Count() <= 5 && Lexicon.IsData([.. m.Words("l")]) ? $"{Bare(m["a"])} و می‌تواند {m["l"]} را هم وارد کند." : null),

        // «سه پیش‌فاکتور می‌گیرد و بارگذاری می‌کند (با قیمت پیشنهادی)»
        On("^ {who} {x} می? گیرد/میگیرد/بگیرد/گیره/میگیره/بگیره و بارگذاری/پیوست/ضمیمه/ثبت <do> {rest$}?", m => m.Words("x").Count() <= 5 && !m.Holds("x", "از", "با", "و", "را") && !m.Has("rest") || m.Word("rest") == "با" && m.Words("rest").Count() <= 7 && !m.Holds("rest", "که")
            ? $"{m["who"]} {Counted(m["x"])}{(m.Has("rest") ? " و " + m.Cut("rest", "با")!.Value.After : "")} را بارگذاری می‌کند." : null),

        // «مدیر پشتیبانی عملکرد پیمانکار را از ۱ تا ۵ امتیاز می‌دهد»
        On("^ {who} به? {x} را? از {num} تا {num2} امتیاز/نمره <do>", m => m.Words("x").Count() <= 5 && m.Named("x") is null or { Guess: true } ? $"{m["who"]} امتیاز {m["x"]} را ثبت می‌کند" : null),
        // «پرداخت با کارشناس مالی است که شماره پیگیری را ثبت می‌کند»
        On("^ {w} {x}? با/بر_عهده/به_عهده/کار/وظیفه {who} <is> که/و {rest$}", m => m.Words("x").Count() <= 3 && m.Named("rest") is null && Works(m.Words("rest")) && !Lexicon.Approve.Contains(m.Word("w")) && !m.Holds("x", "و", "که") ? $"{m["who"]} {m["w"]} {m["x"]} را انجام می‌دهد و {m["rest"]}" : null),
        // «کارمند اگر بخواهد دوره آموزشی برود نام دوره را وارد می‌کند»: whoever wants it asks for it
        On("^ {app} <if> بخواهد/خواست/می_خواهد/بخواد/قصد_داشته_باشد/نیاز_داشته_باشد/لازم_داشته_باشد {x} برود/بگیرد/بره/بگیره/کند/بکند/کنه/بکنه/شود/بشود/داشته_باشد/استفاده_کند ،? {rest$}", m => m.Words("x").Count() <= 7 && Works(m.Words("rest")) ? $"{m["app"]} {m["rest"]}" : null),

        // ------------------------------------------------------------- how long: of what they do elsewhere
        On("^ {who} باید? حداکثر? ظرف/حداکثر/تا/طی/در_مدت/در_عرض {dur} این/ان? کار/کارش/کارشان را? انجام <do> $", m => m.Acts("who") ? $"{m["who"]} {m["dur"]} مهلت دارد" : null),
        On("^ {who} باید? حداکثر? ظرف/حداکثر/تا/طی/در_مدت/در_عرض {dur} پاسخ/جواب/پاسخش/جوابش/نظر/نظرش را? <do> $", m => m.Acts("who") ? $"{m["who"]} {m["dur"]} مهلت دارد" : null),
        On("^ همه/تمام/کل این/ان مراحل/کارها/مرحله_ها باید? {x}? {dur} {v$}", m => m.Holds("v", "تمام", "انجام", "طی", "پایان") && m.Words("x").Count() <= 3 ? $"کل فرایند باید ظرف {m["dur"]} تمام شود" : null),

        // «اگر رد شد تمام»
        On("^ <if> {x}? رد/مخالفت شد/کرد/بشه/بشود/شود ،? تمام/تمومه/تموم/پایان/خلاص $", m => m.Words("x").Count() <= 3 ? $"اگر {m["x"]} رد شد فرایند پایان می‌یابد" : null),

        // ------------------------------------------------------------- the deadline passed
        On("^ با/در پایان/اتمام/گذشت/گذشتن/انقضای/سپری_شدن مهلت/موعد/فرصت {x}? ،? به {rest$}", m => m.Words("x").Count() <= 2 && !m.Holds("x", "به") ? $"اگر مهلت گذشت به {m["rest"]}" : null),
        On("^ <if> به_موقع/بموقع/سر_وقت/به_وقت/سر_موقع/سر_موعد/در_موعد {x}? <didnt> ،? {rest$}", m => m.Words("x").Count() <= 3 ? $"اگر مهلت گذشت {m["rest"]}" : null),
        On("^ <if> به_موقع/بموقع/سر_وقت/به_وقت/سر_موقع/سر_موعد/در_موعد {x}? <isnt> ،? {rest$}", m => m.Words("x").Count() <= 3 ? $"اگر مهلت گذشت {m["rest"]}" : null),
        On("^ در_صورت عدم اقدام/پاسخ/انجام/پاسخگویی/جواب/رسیدگی/بررسی ظرف/تا/طی/در_مدت/در_عرض/در {dur} ،? {rest$}", m => $"اگر تا {m["dur"]} انجام نشد {m["rest"]}"),
        On("^ در_صورت عدم اقدام/پاسخ/انجام/پاسخگویی/جواب/رسیدگی/بررسی {x}? در/تا/ظرف پایان? مهلت/موعد مقرر/تعیینشده/تعیین_شده? ،? {rest$}", m => m.Words("x").Count() <= 2 ? $"اگر مهلت گذشت {m["rest"]}" : null),

        // ------------------------------------------------------------- how much, said first
        On("^ حداقل/دست_کم {num} را? {who} هم/نیز? باید? {rest$}", m => First(m, "num", "حداقل ")),
        On("^ حداقل/دست_کم {dur} را? {who} هم/نیز? باید? {rest$}", m => First(m, "dur", "حداقل ")),
        On("^ {ok} {who} هم/نیز? فقط/تنها/صرفا وقتی/زمانی/هنگامی/در_صورتی لازم/ضروری/الزامی است/هست که {cond$}", m => m.Approves("who") ? null : $"اگر {Bare(m["cond"])}، {m["who"]} تأیید می‌کند."),

        // ------------------------------------------------------------- not needed: «برای مبلغ کمتر از ۵۰ میلیون تومان تأیید مدیر مالی لازم نیست»
        On("^ برای {cond} {ok} {who} لازم/ضروری/الزامی/نیاز نیست $", m => m.Holds("cond", "کمتر", "زیر", "پایینتر", "بیشتر", "بیش", "بالای", "بالاتر", "تا") ? $"{m["cond"]} نیازی به تأیید {m["who"]} ندارند." : null),
        On("^ {ok} {who} برای {cond} لازم/ضروری/الزامی/نیاز نیست $", m => m.Holds("cond", "کمتر", "زیر", "پایینتر", "بیشتر", "بیش", "بالای", "بالاتر", "تا") ? $"{m["cond"]} نیازی به تأیید {m["who"]} ندارند." : null),
        On("^ <if> {cond} <is> ،? {ok} {who} لازم/ضروری/الزامی/نیاز نیست $", m => $"اگر {m["cond"]} باشد نیازی به تأیید {m["who"]} نیست."),
        On("^ <if> {cond} <is> ،? به {ok} {who} نیازی/نیاز/احتیاج نیست/ندارد $", m => $"اگر {m["cond"]} باشد نیازی به تأیید {m["who"]} نیست."),
        On("^ {who} {things} {cond} را نمی? بیند/نمیبیند/بینه/نمیبینه/بینند $", m => m.Approves("who") && m.Whole.Contains("نمی", StringComparison.Ordinal) ? $"{m["things"]} {m["cond"]} نیازی به تأیید {m["who"]} ندارند." : null),

        // ------------------------------------------------------------- only some of them: «اقلامی که موجود است تحویل داده می‌شود»
        On("^ برای? {x} که {cond} است/باشد/هست/هستند/باشند/می_باشد/باشه/دارد/دارند/داره ،? {rest$}", m => Some(m, false)),
        On("^ برای? {x} که {cond} نیست/نباشد/نیستند/نباشند/نباشه/ندارد/ندارند/نداره ،? {rest$}", m => Some(m, true)),
        // «سقف اعتبار کارمند ۲۰ میلیون تومان است؛ بیشتر از آن قبول نمی‌شود»
        On("^ سقف/حداکثر {x}? {num} <is> . بیشتر/بالاتر/بیش از ان/این {y$}", m => m.Holds("y", "رد", "قبول", "پذیرفته", "مجاز") && m.Words("y").Count() <= 5 ? $"اگر {(m.Words("num").Any(w => w is "روز" or "ساعت" or "نفر") ? "" : "مبلغ ")}بیشتر از {m["num"]} باشد پرونده بسته می‌شود." : null),
        On("با ذکر/نوشتن/اعلام/بیان دلیل/علت/دلایل ،? رد/مردود <done>", _ => "پرونده بسته می‌شود"),

        // ------------------------------------------------------------- which kind: «برای درخواست‌های فوری»
        On("^ برای {things} {opt} {who} ،? و برای? <rest> {more}? {who2} {rest$}", m => m.Words("more").Count() > 2 ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {m["rest"]}، در غیر این صورت {m["who2"]} {m["rest"]}"),
        // «برای اسناد مالی، مدیر مالی و برای اسناد حقوقی، مدیر اداره حقوقی باید تأیید کند»
        On("^ برای {things} {opt} ،? {who} ،? و? برای {things2} {opt2} ،? {who2} هم/نیز? باید? {rest$}", m => m.Label("opt").Length == 0 || m.Label("opt2").Length == 0 || m.Holds("rest", "برای", "بقیه", "سایر") ? null
            : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {Done(Bare(m["rest"]))}. اگر {m.Label("opt2")} {m.Option("opt2")} باشد {m["who2"]} {Done(Bare(m["rest"]))}."),
        On("^ برای/در {things} {opt} ،? {who} هم/نیز? {rest$}", m => Kind(m)),
        On("^ در/برای حالت/مورد/موارد/شرایط {opt} ،? {who} هم/نیز? {rest$}", m => Kind(m)),
        // «خرابی سخت‌افزاری به مسئول تدارکات می‌رود تا …» where «نوع خرابی» was asked
        On("^ {x} {opt} به {who} {rest$}", m => m.Words("x").Count() <= 2 && m.Label("opt") is { Length: > 0 } of && m.Words("x").All(w => ComposerText.Words(of).Select(Lexicon.Read).Any(l => ProcessText.SameWord(l, w))) && !m.Holds("rest", "بقیه", "برای") ? $"اگر {of} {m.Option("opt")} باشد به {m["who"]} {m["rest"]}" : null),
        // «رتبه الف: رئیس شعبه تأیید کند» where «رتبه (الف، ب، ج)» was entered
        On("^ {x} {opt} ، {rest$}", m => m.Words("x").Count() <= 3 && m.Label("opt") is { Length: > 0 } of && m.Whole.Split(m["rest"])[0].Contains(':') && m.Words("x").All(w => w is "حالت" or "نوع" or "مورد" or "برای" or "در" || ComposerText.Words(of).Select(Lexicon.Read).Any(l => ProcessText.SameWord(l, w))) ? Case(m, of) : null),
        On("^ {opt} ، {rest$}", m => m.Label("opt") is { Length: > 0 } of && m.Whole.Split(m["rest"])[0].Contains(':') ? Case(m, of) : null),
        // «برای استعلاجی: بررسی گواهی پزشکی توسط کارشناس منابع انسانی»
        On("^ برای/در {opt} ، {rest$}", m => m.Label("opt").Length == 0 || m.Holds("rest", "برای", "بقیه") ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["rest"]}{(m.Words("rest").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) ? "" : " انجام می‌شود")}"),
        On("^ {things} {opt} نیاز/نیازی/احتیاج به {ok} {who} هم/نیز? دارند/دارد/دارن/داره $", m => Kind(m, " تأیید می‌کند")),
        On("^ {things} {opt} باید? به {ok} {who} هم/نیز? نیاز/احتیاج دارند/دارد/دارن/داره $", m => Kind(m, " تأیید می‌کند")),
        On("^ {things} {opt} باید? به {ok} {who} هم/نیز? می? رسند/رسد/میرسند/میرسد/برسند/برسد $", m => Kind(m, " تأیید می‌کند")),
        On("^ درخواست/پرونده/تقاضا/مورد {opt} را باید? {who} هم/نیز? باید? {rest$}", m => Kind(m)),

        // «… تأیید می‌کنند و اگر کاهش باشد فقط رئیس شعبه»: the same as was just done
        On("<if> {cond} <is> ،? فقط/تنها/همان/خود {who} $", m => m.Words("cond").Count() <= 6 && m.Approved && m.Named("cond") is null ? $"اگر {m["cond"]} باشد {m["who"]} تأیید می‌کند" : null),
        // «… باید تأیید کنند، در بقیه موارد فقط رئیس شعبه»
        On("<else> ،? فقط/تنها/همان/خود {who} $", m => m.Approved ? $"در غیر این صورت {m["who"]} تأیید می‌کند" : null),
        // «منابع انسانی چک کند وام فعال نداشته باشند. اگر داشتند رد شود»
        On("^ {who} چک/بررسی/کنترل/نگاه <do> که? {x} نداشته_باشد/نداشته_باشند/نداشته_باشن/نداشته_باشه/ندارد/ندارند/ندارن/نداره $", m => m.Words("x").Count() <= 6 && !m.Holds("x", "را", "و", "یا") ? $"{m["who"]} مشخص می‌کند {m["x"]} دارد یا نه" : null),
        On("<if> داشت/داشتن/داشتند/دارد/دارند/داره/دارن ،? رد/حذف شود/بشود/بشه/شد/می_شود/میشود/میشه", _ => "اگر داشت پرونده بسته می‌شود"),

        // ------------------------------------------------------------- or else
        // (after a yes/no, «اگر نبود» is its «no»)
        On("^ <if> {a$} . <if> نه/نبود/نیست/نباشد/نبودند/نباشه ،? {who} {rest$}", m => m.Holds("a", "اگر", "چنانچه", "وگرنه") || !m.Compares("a") ? null : $"اگر {Bare(m["a"])}. در غیر این صورت {m["who"]} {m["rest"]}"),
        On("^ <if> {a} ،? و/ولی/اما? <if> نه/نبود/نیست/نباشد/نبودند/نباشه ،? {who} {rest$}?", m => m.Holds("a", "اگر", "چنانچه", "وگرنه") || !m.Compares("a") ? null : $"اگر {m["a"]}، در غیر این صورت {m["who"]} {m["rest"]}"),
        On("^ <if> {cond} <is> ،? {who} ،? و? <else> ،? {who2} {rest$}", m => m.Holds("cond", "اگر") || !m.Words("rest").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Continuous.Contains(w)) ? null : $"اگر {m["cond"]} باشد {m["who"]} {m["rest"]}، در غیر این صورت {m["who2"]} {m["rest"]}"),

        // ------------------------------------------------------------- notices
        // «مدیر فناوری اطلاعات بلافاصله پیامک می‌گیرد و باید ظرف یک ساعت تصمیم بگیرد»
        On("{who} {x}? پیامک/ایمیل/پیام/هشدار/اعلان می? گیرد/میگیرد/بگیرد/گیره/میگیره و باید {rest$}", m => m.Words("x").Count() <= 2 && !m.Holds("x", "از", "به") && m.Named("rest") is null ? $"به {m["who"]} {m.Channel} ارسال می‌شود و {m["who"]} باید {m["rest"]}" : null),
        On("{who} {x}? پیامک/ایمیل/پیام/هشدار/اعلان می? گیرد/میگیرد/بگیرد/گیره/میگیره $", m => m.Words("x").Count() <= 2 && !m.Holds("x", "از", "به") ? $"به {m["who"]} {m.Channel} ارسال می‌شود" : null),
        On("اطلاع/اطلاعرسانی رسانی? <done>", m => m.Whole.Contains("رسان", StringComparison.Ordinal) ? "اطلاع داده می‌شود" : null),
        On("اطلاع/اطلاعرسانی رسانی? کن/کنید/کنیم/می_کنیم/میکنیم/بکنید", m => m.Whole.Contains("رسان", StringComparison.Ordinal) ? "اطلاع داده شود" : null),
        // «پول که واریز شد یه پیامک بهشون بره» («بهشون» is read as «به» with an ending)
        On("یک/یه? پیامک/ایمیل/پیام/خبر/اطلاع هم? به/برای بره/برود/بزن/بزنید/بزنیم/بده/بدید/بدین/بدیم/بدهید/بدهیم/بفرست/بفرستید/بفرستیم/می_رود/میرود/میره/می_ره/داده_شود/ارسال_شود/زده_شود", m => $"به متقاضی {m.Channel} ارسال شود"),
        On("به/برای یک/یه? پیامک/ایمیل/پیام/خبر/اطلاع بره/برود/بزن/بزنید/بزنیم/بده/بدید/بدین/بدیم/بدهید/بدهیم/بفرست/بفرستید/بفرستیم/می_رود/میرود/میره/می_ره/داده_شود/ارسال_شود/زده_شود", m => $"به متقاضی {m.Channel} ارسال شود"),
        On("یک/یه پیامک/ایمیل/پیام {x}? به/برای {app} بفرست/بفرستید/بفرستین/بزن/بزنید/بده/بدهید", m => m.Words("x").Count() <= 3 ? $"به {m["app"]} {m.Channel} ارسال شود" : null),
        On("یک/یه پیامک/ایمیل/پیام {x}? به/برای {who} بفرست/بفرستید/بفرستین/بزن/بزنید/بده/بدهید", m => m.Words("x").Count() <= 3 ? $"به {m["who"]} {m.Channel} ارسال شود" : null),
    ];

    /// <summary>The same, of what a person asks for after they saw the first result.</summary>
    private static Way[] EverydayLater() =>
    [
        On("^ دیگر/دیگه? {who} دیگر/دیگه? {x}? {ok} نکند/نکنند/نکنه/نکنن/نمی_کند/نمیکند/نمی_کنند/نمیکنند/نمی_کنه/نمیکنه $", m => m.Words("x").Count() <= 2 && m.Approves("who") ? $"تأیید {m["who"]} لازم نیست." : null),
        On("^ یک/یه? مرحله/کار/گام بعد/پس/قبل/پیش از {ok}? {who} اضافه/ایجاد کن/کنید/شود که {rest$}", m => $"{(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["who"]}، {m["rest"]}"),
        On("^ در/به/توی مرحله/تایید/کار/بخش/فرم {who} ،? {l} را? هم/نیز? بپرس/بپرسید/بگیر/بگیرید/بگیرند/اضافه_کن/اضافه_کنید/وارد_شود/ثبت_شود/بخواه $", m => m.Named("l") is null && !m.Holds("l", "فیلد") ? $"{m["who"]} {m["l"]} را هم ثبت کند." : null),
        On("^ از {who} {l} را? هم/نیز? بپرس/بپرسید/بگیر/بگیرید/بخواه/بخواهید $", m => m.Named("l") is null && m.Acts("who") ? $"{m["who"]} {m["l"]} را هم ثبت کند." : null),
        On("^ به_جای/بجای/جای {who} ،? {who2} را? بگذار/بگذارید/بذار/بذارید/قرار_بده/قرار_بدهید/قرار_دهید/باشد/بیاید/بیاد/بشود/بنویس $", m => $"{m["who"]} را به {m["who2"]} تغییر بده."),
        On("^ {ok} با/بر_عهده/به_عهده {who} باشد/باشه/است نه {who2} $", m => $"به‌جای {m["who2"]}، {m["who"]} تأیید کند."),
        On("^ تاییدکننده/تایید_کننده {who} باشد/باشه/بشود/شود/بشه ،? به_جای/بجای/جای/نه {who2} $", m => $"به‌جای {m["who2"]}، {m["who"]} تأیید کند."),
        On("^ قبل/بعد/پیش/پس از {ok}? {who} ،? یک/یه? مرحله? {ok2} برای/توسط/با {who2} را? هم/نیز? اضافه/ایجاد/گذاشته کن/کنید/شود/بشود $", m => $"{(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["who"]}، {m["who2"]} هم تأیید کند."),
        On("^ همه/تمام? مرحله_ها/مرحله_های_فرایند/گام_ها/گامها/مرحلهها {dur} {rest$}", m => $"هر مرحله {m["dur"]} {m["rest"]}"),
        On("^ به/در/توی فرم درخواست/شروع/اول/ثبت_درخواست {l} را? هم/نیز? اضافه/وارد کن/کنید/شود/بشود/بشه $", m => m.Named("l") is null ? $"{m["l"]} را هم اضافه کن." : null),
        On("^ یک/یه? فیلد/خانه/جا/ستون برای {l} اضافه/ایجاد/درست کن/کنید/شود/بشود/بشه $", m => m.Named("l") is null ? $"فیلد {m["l"]} را هم اضافه کن." : null),
        On("^ {l} هم/نیز لازم/نیاز/ضروری/الزامی است/هست/داریم $", m => m.Named("l") is null && m.Words("l").ToList() is { Count: <= 6 } l && Lexicon.IsData(l) && !l.Any(w => Lexicon.Approve.Contains(w)) ? $"{m["l"]} را هم بپرس." : null),
        On("^ از {app} {l} را? هم/نیز? بپرس/بپرسید/بگیر/بگیرید/بخواه/بخواهید $", m => m.Named("l") is null ? $"{m["l"]} را هم بپرس." : null),
        On("^ وقتی/هر_وقت/زمانی_که/هنگامی_که {who} رد/مخالفت <did> ،? {rest$}", m => $"اگر {m["who"]} رد کرد {m["rest"]}"),
        On("^ رد/مخالفت {who} باعث/موجب/سبب برگشت/بازگشت/برگشتن به {to} شود/بشود/باشد/بشه $", m => $"اگر {m["who"]} رد کرد به {m["to"]} برگردد."),
        On("^ در_صورت رد/عدم_تایید/مخالفت/عدم_موافقت توسط/از_طرف/از_سوی? {who} ،? {rest$}", m => $"اگر {m["who"]} رد کرد {m["rest"]}"),
        On("^ {ok} {who} و {who2} را? هم_زمان/همزمان/با_هم/باهم/موازی کن/کنید/بکن/بکنید/انجام_شود/انجام_بده $", m => $"{m["who"]} و {m["who2"]} هم‌زمان تأیید کنند."),
        On("^ اول/ابتدا {who} {ok} <do> ،? و? بعد/سپس/بعدش {who2} $", m => $"اول {m["who"]} تأیید کند، بعد {m["who2"]} تأیید کند."),
        On("^ <if> {who} نبود/نباشد/نباشه/حضور_نداشت/غایب_بود/مرخصی_بود/در_مرخصی_بود/نیامد ،? {who2} هم/نیز? {ok} <do>", Substitute),
    ];

    /// <summary>The plain form with what is said after it («(مهلت: ۲ روز)»، «و مهلت آن ۲ روز است»، «، حداکثر ظرف یک هفته»); null when something else is.</summary>
    private static string? Noted(Said m, string plain)
    {
        if (!m.Has("note")) return plain + ".";
        if (m.InParentheses("note")) return $"{plain} ({m["note"]}).";
        var words = m.Words("note").ToList();
        return words.Any(w => w is "روز" or "ساعت" or "هفته" or "ماه") && words.Count <= 12 ? $"{plain}{(m.After("note") ? "،" : "")} {m["note"]}" : null;
    }

    /// <summary>«اگر تا ۳ روز جواب نداد خودکار تأیید شده حساب می‌شود»: a reminder instead, and the person is told.</summary>
    private static string? Silence(Said m)
    {
        m.Note($"شرح می‌گوید «{PersianText.Clean(m.Whole)}»؛ سامانه با گذشتن مهلت کسی را خودکار تأییدکننده حساب نمی‌کند. به‌جای آن در پایان مهلت یادآوری گذاشته شد.");
        return "اگر مهلت گذشت به او یادآوری می‌شود";
    }

    private static string? Begun(Said m)
    {
        m.Note($"شرح می‌گوید این کار «{m["dur"]} مانده به پایان» شروع می‌شود. سامانه پرونده را خودش شروع نمی‌کند؛ «{m["who"]}» باید در آن زمان آن را شروع کند.");
        return $"{m["who"]} {m["rest"]}";
    }

    /// <summary>«اقلامی که موجود است …»، «برای مواردی که مدارک ندارند …»: what is done with some of them, under what they are.</summary>
    private static string? Some(Said m, bool no)
    {
        var x = m.Words("x").ToList();
        if (m.First || x.Count is 0 or > 2 || !x[^1].EndsWith('ی') || x.Any(w => w is "کسی" or "فردی" or "شخصی" or "همکاری" or "کارمندی" or "کسانی" or "افرادی" or "زمانی" or "هنگامی" or "صورتی" or "حالتی" or "شرطی" or "وقتی" or "جایی" or "روزی" or "مرحلهای" or "نامهای" or "فرمی" or "اونی" or "انی" or "انهایی" or "یکی" or "در" or "تا" or "به" or "از" or "با") || m.Named("x") is not null) return null;
        if (m.Words("cond").Count() > 5 || m.Words("cond").Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || w is "را" or "باید" or "که") || !m.Words("rest").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) || m.Word("rest") is "و" or "یا" or "را" or "،") return null;
        var thing = Regex.Replace(m["x"].Trim(), @"(?:[\u200c\s]*(?:هایی|های|ها)|ی)$", "");
        var verb = m.Whole.Contains("دار", StringComparison.Ordinal) && ComposerText.Words(m.Whole).Any(w => w is "دارد" or "دارند" or "داره" or "ندارد" or "ندارند" or "نداره") ? no ? "ندارد" : "دارد" : no ? "نباشد" : "باشد";
        return $"اگر {thing} {m["cond"]} {verb} {m["rest"]}";
    }

    /// <summary>«موجه»، «صلاح»، «مناسب»: only the judgment that approving is, no fact somebody enters.</summary>
    /// <summary>A number, a name, a time …: whoever tells it is who knows it, so it is written down there («نتیجه را اعلام می‌کند» only tells).</summary>
    private static bool Value(Said m) => m.Word("l") is "نام" or "شماره" or "کد" or "رمز" or "تاریخ" or "ساعت" or "زمان" or "مبلغ" or "قیمت" or "محل" or "نشانی" or "ادرس" or "لینک" or "شناسه" && m.Words("l").Count() <= 6 && !m.Holds("l", "را", "که", "به", "از");

    private static string? Decides(Said m)
    {
        var ways = m["list"].Trim(' ', '،', ':', '.', '(', ')').Split(['،', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(p => p.Split([" یا ", " و "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (m.Words("x").Count() > 8 || m.Holds("x", "که", "را") || ways.Count is < 2 or > 6 || ways.Any(w => ComposerText.Words(w) is not { Length: >= 1 and <= 3 } said || said.Any(x => Lexicon.Finite.Contains(x) || Lexicon.Continuous.Contains(x) || Lexicon.Jobs.Contains(x)))) return null;
        return $"{m["who"]} تصمیم ({string.Join("، ", ways)}) را ثبت می‌کند";
    }

    private static string? Higher(Said m) => !m.AmountBefore || m.Holds("v", "که", "تا", "و") ? null : $". اگر بیشتر باشد {m["who"]} {(m.Has("rest") ? m["rest"] : "تأیید می‌کند")}";

    private static bool Just(Said m) => m.Words("x").ToList() is { Count: >= 1 and <= 4 } x && x.All(w => w is "موجه" or "صلاح" or "مناسب" or "درست" or "لازم" or "منطقی" or "معقول" or "قابل" or "قبول" or "را" or "ان" or "درخواست" or "خوب" or "کافی" or "مدارک" or "همه" or "چیز" or "موافق" or "دلیل" or "علت");

    /// <summary>A verb of something still to be done («پاسخ بدهد»، «نظرش را بنویسد»).</summary>
    private static bool ToDo(IEnumerable<string> words) => words.Any(w => w is "پاسخ" or "جواب" or "نظر" or "نظرش" or "تماس" || w.Length > 2 && w[0] == 'ب' && Lexicon.Finite.Contains(w) && w is not ("باشد" or "باشند" or "باشه" or "بود" or "بودند" or "باید" or "بشود" or "بشه" or "بشوند" or "بشن" or "بازگردد" or "برگردد" or "برگرده"));

    private static bool Works(IEnumerable<string> words) => words.Any(w => Lexicon.Enter.Contains(w) || Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w) || Lexicon.Review.Contains(w)) && words.Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Continuous.Contains(w));
    private static bool Enters(IEnumerable<string> words) => words.ToList() is var w && w.Contains("را") && Works(w) || w.Contains("نظر") && Works([.. w, "بررسی"]);

    /// <summary>«سه تا پیش‌فاکتور» → «پیش‌فاکتور»: how many of them is no part of the name.</summary>
    private static string Counted(string s) => HowMany().Replace(s, "");
    [GeneratedRegex(@"^\s*(?:[\d۰-۹]+|یک|یه|دو|سه|چهار|پنج|چند|حداقل|دست‌کم)(?:\s*(?:تا|عدد|فقره|برگ))?\s+(?:(?:دو|سه|چهار|پنج)\s*(?:تا)?\s+)?")] private static partial Regex HowMany();

    /// <summary>It comes to somebody again for work of theirs, no refusal.</summary>
    private static bool Again(Said m) => !m.Holds("rest", "اصلاح", "تکمیل", "ویرایش", "بازنگری", "تصحیح", "دوباره") && m.Named("rest") is null && Enters(m.Words("rest"));

    /// <summary>«عادی و فوری» → «عادی یا فوری»: the choices of something, two at least.</summary>
    private static string? Several(Said m, string name)
    {
        var words = m[name].Split(['،', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).SelectMany(x => System.Text.RegularExpressions.Regex.Split(x, @"\s+(?:و|یا)\s+")).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        return words.Count is >= 2 and <= 12 && words.All(w => w.Split(' ').Length <= 4) ? string.Join("، ", words.Take(words.Count - 1)) + " یا " + words[^1] : null;
    }

    /// <summary>What is done in one of the cases, said after a colon: a sentence, a refusal, or work with who does it.</summary>
    private static string? Case(Said m, string of)
    {
        var words = m.Words("rest").ToList();
        if (words.Count == 0 || words.Any(w => w is "برای" or "بقیه" or "اگر")) return null;
        var when = $"اگر {of} {m.Option("opt")} باشد ";
        if (words[0] == "رد" && words.Count <= 3) return when + "پرونده بسته می‌شود.";
        if (words.Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Continuous.Contains(w))) return when + m["rest"];
        // «تأیید رئیس شعبه»، «رئیس شعبه»
        return m.Named("rest") is { } who && words.Count <= 8 && words.Any(Lexicon.Approve.Contains) && !words.Contains("و") ? $"{when}{PersianText.Clean(who.Actor.Text)} تأیید می‌کند." : null;
    }

    /// <summary>«برای درخواست‌های فوری مدیر مالی هم تأیید می‌کند»: under that choice.</summary>
    private static string? Kind(Said m, string? does = null)
    {
        if (m.Label("opt").Length == 0 || m.Holds("rest", "برای", "بقیه", "مابقی", "سایر")) return null;
        var rest = does ?? " " + Done(Bare(m["rest"]));
        if (does is null && !m.Words("rest").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Continuous.Contains(w))) return null;
        return $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]}{(m.Whole.Contains(" هم ", StringComparison.Ordinal) || m.Whole.Contains(" نیز ", StringComparison.Ordinal) ? " هم" : "")}{rest}.";
    }
}
