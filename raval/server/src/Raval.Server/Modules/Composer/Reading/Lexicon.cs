using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The words the composer reads a description by, in the search form (<see cref="ComposerText.Norm"/>): what ends a Persian
/// clause (its verb), what opens a condition, who a phrase calls the applicant, and the words of approvals, notifications,
/// waits, deadlines and rejections — the words several readers share. A reader's own lists sit beside it in its file
/// (<see cref="FormText"/>, <see cref="LabelReader"/>, <see cref="LadderText"/>, <see cref="ConditionReader"/> …), made with <see cref="Set"/>
/// and <see cref="Phrases"/> too: a wording a reader misses goes into the list that reader uses.
/// </summary>
internal static class Lexicon
{
    public static HashSet<string> Set(string words) =>
        words.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(ComposerText.Norm).Where(w => w.Length > 0).ToHashSet(StringComparer.Ordinal);

    /// <summary>Phrases of several words, the longest first.</summary>
    public static string[][] Phrases(params string[] phrases) =>
        [.. phrases.Select(ComposerText.Words).Where(p => p.Length > 0).OrderByDescending(p => p.Length)];

    // ------------------------------------------------------------------ spoken words

    /// <summary>Spoken forms of the words the reading turns on («رو» → «را»، «اگه» → «اگر»).</summary>
    private static readonly Dictionary<string, string> Spoken = new()
    {
        ["رو"] = "را", ["اگه"] = "اگر", ["یه"] = "یک", ["همون"] = "همان", ["اون"] = "ان", ["اونی"] = "کسی", ["همونی"] = "کسی", ["همانی"] = "کسی", ["بعدش"] = "بعد", ["تومن"] = "تومان", ["دیگه"] = "دیگر", ["واسه"] = "برای",
        ["تو"] = "در", ["بهش"] = "به", ["کدوم"] = "کدام", ["میشه"] = "میشود", ["دوتا"] = "دو", ["خودش"] = "خود", ["اوکی"] = "تایید", ["اکی"] = "تایید", ["ok"] = "تایید",
        ["تموم"] = "تمام", ["خبرم"] = "خبر", ["پیامم"] = "پیام", ["خرج"] = "هزینه", ["خرجش"] = "هزینه", ["بعدم"] = "بعد", ["دونه"] = "دانه", ["میبایست"] = "باید", ["دبیرخونه"] = "دبیرخانه", ["همکارا"] = "همکاران", ["همکارمون"] = "همکارمان", ["میخوام"] = "میخواهم", ["باهاش"] = "با", ["ایشون"] = "ایشان", ["مسیول"] = "مسوول", ["بلیط"] = "بلیت", ["بلیطها"] = "بلیتها", ["اطاق"] = "اتاق", ["کارشناسه"] = "کارشناس", ["شاید"] = "شاید",
        // (words of offices that speak half English)
        ["اپلود"] = "بارگذاری", ["اتچ"] = "پیوست", ["سیو"] = "ثبت", ["سابمیت"] = "ثبت", ["ریجکت"] = "رد", ["اپروو"] = "تایید", ["اپرو"] = "تایید", ["کانفرم"] = "تایید", ["فوروارد"] = "ارسال", ["پرینت"] = "چاپ", ["کنسل"] = "لغو", ["نوتیف"] = "اطلاع", ["ناتیف"] = "اطلاع", ["نوتیفیکیشن"] = "اطلاع", ["ناتیفیکیشن"] = "اطلاع", ["توی"] = "در", ["داخل"] = "در",
    };

    /// <summary>A word as it is read: a spoken form in its written one, and a pronoun ending taken off the words the reading
    /// knows («تأییدش کنه» → «تأیید»، «مدیر مستقیمش» → «مستقیم»).</summary>
    public static string Read(string w) => ReadWord(w).Word;

    /// <summary>The word as <see cref="Read"/> gives it, and the pronoun ending taken off it («مدیرش» → «مدیر» + «ش»).</summary>
    public static (string Word, string? Ending) ReadWord(string w)
    {
        // «بهش خبر بدن»: to them
        if (w is "بهش" or "بهشون" or "براش" or "براشون") return (w.StartsWith("به", StringComparison.Ordinal) ? "به" : "برای", "ش");
        if (Spoken.TryGetValue(w, out var written)) return (written, w == "خودش" ? "ش" : null);
        if (w == "بخشش") return (w, null);
        // «می‌فرستتش»، «می‌بندنش»: the verb without «it»
        if (w.Length > 6 && w.StartsWith("می", StringComparison.Ordinal) && w.EndsWith("تش", StringComparison.Ordinal)) return (w[..^2] + "ه", null);
        if (w.Length > 6 && w.StartsWith("می", StringComparison.Ordinal) && w.EndsWith("نش", StringComparison.Ordinal)) return (w[..^1], null);
        // «کارشناسیه» is «کارشناسی است»
        if (w.EndsWith("یه", StringComparison.Ordinal) && Jobs.Contains(w[..^2])) return (w[..^1], null);
        foreach (var ending in new[] { "شون", "شان", "اش", "ش", "شو" })
            if (w.Length > ending.Length + 1 && w.EndsWith(ending, StringComparison.Ordinal) && w[..^ending.Length] is var stem
                && !Known(w) && (Known(stem) || Callings.Contains(stem) || stem is "ضامن" or "جایگزین" || Return.Contains(stem) || (stem.Length > 2 && stem[0] == 'ب' && Finite.Contains(stem)) || stem is "فرصت" or "طول" or "تمام" or "پول" or "نظر" or "کار" or "عوض" or "ساختمان" or "همراه" or "موبایل" or "تلفن" or "تماس" or "کارت" or "حساب" or "شغل" or "تولد" or "منزل" or "همسر" or "فرزند" or "شیفت" or "گوشی" or "شناسنامه" or "کارنامه" || stem is "مستقیم" or "بالادستی" or "واحد" or "منتشر" or "نویسنده" or "درست" or "رویداد" or "مهلت" or "پیشنهاد")) return (stem, ending);
        return (w, null);
    }

    /// <summary>Words that carry «را» as an ending in speech («کارتو صادر کن»، «شماره پرسنلیشو بزنه»): the word without it, or null.</summary>
    public static string? WithObject(string w)
    {
        if (w.Length > 4 && w.EndsWith("شو", StringComparison.Ordinal) && w[..^2] is var his && !w.StartsWith("شست", StringComparison.Ordinal) && w is not ("پیشو" or "گوشو") && (Held(his) || Work.Contains(his) || his.EndsWith('ی') || his.EndsWith("ها", StringComparison.Ordinal))) return his;
        if (w.Length > 3 && w.EndsWith('و') && w[..^1] is var it && Held(it) && !Held(w)) return it;
        return null;
        static bool Held(string x) => Data.Contains(x) || Things.Contains(x) || x is "کارت" or "کلید" or "پول" or "ماشین" or "عکس" or "مهر" or "وسیله" or "کالا" or "مدرک" or "مدارک" or "رسید" or "کار" or "جنس" or "بسته" or "دستگاه" or "پلاک";
    }

    private static bool Known(string w) => Work.Contains(w) || Jobs.Contains(w) || Approve.Contains(w) || Correct.Contains(w) || Data.Contains(w);

    // ------------------------------------------------------------------ verbs

    /// <summary>Verbs that end a clause without «می»: subjunctive, past and «است/دارد».</summary>
    public static readonly HashSet<string> Finite = Set("""
        کند کنند کنید کرد کردند نکرد نکند بکند بکنند بگذارد بگذارند شود شوند بشود بشوند نشود شد شدند نشد گردد گردند گردید نگردد نگردید
        دهد دهند بدهد بدهند داد دادند نداد ندهد گیرد گیرند بگیرد بگیرند گرفت نگرفت نماید نمایند ننماید نمود
        رسد رسند برسد برسند رسید نرسید رود روند برود بروند رفت یابد یابند است هست هستند نیست نیستند
        بود بودند نبود باشد باشند نباشد نباشند داشت داشتند نداشت دارد دارند ندارد ندارند گذشت بگذرد نگذشت
        زند زنند بزند بزنند زد اید بیاید امد نیامد برگردد برگردند بازگردد بازگردند ماند بماند خورد بخورد بیند ببیند
        سازد بسازد نویسد بنویسد فرستد بفرستد پردازد بپردازد پذیرد بپذیرد گذارد بگذارد اورد بیاورد
        نگیرد نگیرند نرسد نزند نیاید نماند نپذیرد نپذیرفت انجامد بینجامد بیندازد انداخت بردارد بردارند دارم داریم نداریم کنیم کنم شویم
        کنه کنن نکنه نکنن بشه بشن شه نشه باشه نباشه بزنه بزنن بندازه بندازن بشمره بشمرن برداره بردارن بچسبونه برسونه برسونن بریزه بریزن بکنه بکنن بگیره بگیرن برسه برسن بره برن بده بدن بدین بدید نده داره دارن نداره ندارن نیس بنویسه بنویسن بذاره بذارن بفرسته بفرستن بیاد بیان برگردوند برگردوندن اومد اومده نخوند خوند بخونه نخونه بخوند بخوانند بخواند
        ببرد ببرند بخرد بخرند بفروشد بفروشند بداند بیفتد بکشد بکشند بسپارد بسپارند بشمارد بسنجد برساند برسانند بگوید بگویند بپرسد بیاورند بردارند بسازند بنویسیم بمانند ببینند بپذیرند بپردازند بازگرداند برگرداند برگردانند بازگردانند
        تمومه تمامه بیارن بیارند بسازن بسازه میسازن ببنده ببندن ببندد ببندند بفروشه بخرن بشینن بخونن بپرسن ببینن
        شید شوید بشید بشوید شوم بشوم شیم بشیم کافیه لازمه بسه بهتره ضروریه اجباریه اختیاریه
        دید دیدند دیدن ندید ندیدند یافت یافتند ماندند گفت گفتند
        ببره ببرن بیاره بخره بگه بگن بدونه بیفته بپرسه بشینه بمونه مونده نمونده برگرده برگردن
        دهیم بدهیم زنیم بزنیم فرستیم بگیریم بسپار بسپارید بفرست بفرستید نبودند خواست خواستند نخواست بخواهد بخواهند بخواد بخوان
        نکشد نکشه نکشید نکشند نپرسید نپرس نخواهید فرماید فرمایند فرمایید فرمودند بفرمایند بفرمایید نپسندید نپسندد پسندید بپسندد نماند بشمرد بدانند بکشه بروید بیایید
        کن بکن بکنید نکن نکنید کنین بده بدهید بگذار بگذارید بذار بذارید بگیر بگیرید بپرس بپرسید بزن بزنید بردار بردارید برداریم بنویس بنویسید ببر ببرید برسان برسانید بخواه بخواهید بگو بگویید بگذرید بگذریم بگذر بیاور بیاورید
        بساز بسازید بسازین نکنند نکنیم نکنین ندهید ندهند ندهیم ندید ندین ندن نفرست نفرستید نفرستند نفرستن نگذار نگذارید نگذارند نذار نذارید نذارن نزن نزنید نزنند نزنن ننویس ننویسید ننویسند ننویسد ننویسه ننوشت ننوشتند نروند نشوند نشن
        دانست ندانست دانستند ندانستند نداند ندانند دونست ندونست ندونه
        ببینه جداست کجاست کیست چیست نمانند نمونن بمونن بذارم بدیم بگیم بذاریم بخریم ببریم بیاریم بفرستیم بپرسیم
        برنگشت برنگشتند برنگردد برنگردند برنگرده برنگشته نرسیدند نرسه نیامدند نیایند نیاد نیومد نیومدن نپرداخت نپرداختند نپردازد نپردازند نپردازه نپرداخته نیاورد نیاوردند نیاره نیاورده
        نفرستاد نفرستادند نفرستد نفرسته نفرستاده ننوشته نخرید نخرد نخره برنگرداند برنگردانند برنگردوند برنگردانده نساخت نسازد نبست نبندد نگذاشت نگذارد نگرفتند نپذیرفتند نرفت نرود نره نخواند نکردند ندادند نداشتند نرسیده نیامده نشدند
        """);

    /// <summary>Verbs that say something did not happen.</summary>
    public static readonly HashSet<string> Negative = Set("""
        نشد نشود نشه نشده نکرد نکند نکنه نکرده نبوده نداشته نگرفته نداده نرسیده نگرفت نگیرد نداد ندهد نده نبود نباشد نباشه نرسید نرسد نداشت ندارد نداره ندارند نیست نیستند نپذیرفت نپذیرد نگذشت ننماید ننمود نپذیرند نپذیره نخوند نخونه نبود نبودند نکشد نکشه نکشید نپسندید نپسندد نماند نپرسید نپرس نیاید نیامد نیامده
        نکن نکنید نکنند نکنیم نکنین نکنن ندهید ندهند ندهیم ندید ندین ندن نفرست نفرستید نفرستند نفرستن نگذار نگذارید نگذارند نذار نذارید نذارن نزن نزنید نزنند نزنن ننویس ننویسید ننویسند ننویسد ننویسه ننوشت ننوشتند نروند نشوند نشدند نشن نباشند نگیرند نگیره
        ندانست ندانستند نداند ندانند ندونست ندونه
        برنگشت برنگشتند برنگردد برنگردند برنگرده برنگشته نرسیدند نرسه نیامدند نیایند نیاد نیومد نیومدن نپرداخت نپرداختند نپردازد نپردازند نپردازه نپرداخته نیاورد نیاوردند نیاره نیاورده
        نفرستاد نفرستادند نفرستد نفرسته نفرستاده ننوشته نخرید نخرد نخره برنگرداند برنگردانند برنگردوند برنگردانده نساخت نسازد نبست نبندد نگذاشت نگذارد نگرفتند نپذیرفتند نرفت نرود نره نخواند نکردند ندادند نداشتند
        """);

    /// <summary>Verbs that say in one word that something did not come, was not brought, sent or paid, and what is said when it was.</summary>
    public static readonly Dictionary<string, string> Came = new(StringComparer.Ordinal)
    {
        ["برنگشت"] = "برگشت", ["برنگشتند"] = "برگشتند", ["برنگردد"] = "برگشت", ["برنگردند"] = "برگشتند", ["برنگرده"] = "برگشت", ["برنگشته"] = "برگشته", ["نرسید"] = "رسید", ["نرسیدند"] = "رسیدند", ["نرسد"] = "رسید", ["نرسه"] = "رسید",
        ["نرسیده"] = "رسیده", ["نیامد"] = "آمد", ["نیامدند"] = "آمدند", ["نیاید"] = "آمد", ["نیایند"] = "آمدند", ["نیاد"] = "آمد", ["نیومد"] = "آمد", ["نیومدن"] = "آمدند", ["نیامده"] = "آمده", ["نپرداخت"] = "پرداخت", ["نپرداختند"] = "پرداختند",
        ["نپردازد"] = "پرداخت", ["نپردازند"] = "پرداختند", ["نپردازه"] = "پرداخت", ["نپرداخته"] = "پرداخته", ["نیاورد"] = "آورد", ["نیاوردند"] = "آوردند", ["نیاره"] = "آورد", ["نیاورده"] = "آورده", ["نفرستاد"] = "فرستاد", ["نفرستادند"] = "فرستادند",
        ["نفرستد"] = "فرستاد", ["نفرسته"] = "فرستاد", ["نفرستاده"] = "فرستاده", ["ننوشت"] = "نوشت", ["ننویسد"] = "نوشت", ["ننوشته"] = "نوشته", ["نخرید"] = "خرید", ["نخرد"] = "خرید", ["نخره"] = "خرید", ["برنگرداند"] = "برگرداند",
        ["برنگردانند"] = "برگرداندند", ["برنگردوند"] = "برگرداند", ["برنگردانده"] = "برگردانده", ["نساخت"] = "ساخت", ["نسازد"] = "ساخت", ["نبست"] = "بست", ["نبندد"] = "بست", ["نگذاشت"] = "گذاشت", ["نگذارد"] = "گذاشت", ["نگرفت"] = "گرفت",
        ["نگیرد"] = "گرفت", ["نگرفتند"] = "گرفتند", ["نرفت"] = "رفت", ["نرود"] = "رفت", ["نره"] = "رفت",
    };

    /// <summary>Participles that end «همان کسی که … ثبت کرده».</summary>
    public static readonly HashSet<string> Done = Set("کرده داده زده گرفته نوشته شده گذاشته خوانده دیده فرستاده آورده نموده رسانده آمده رفته خواسته سپرده ساخته مانده");

    /// <summary>Past stems after «می»: how something used to be («نامه می‌زدیم», «امضا می‌کرد»), not what is to be done.</summary>
    public static readonly HashSet<string> UsedTo = Set("کرد کردند کردیم زد زدند زدیم داد دادند دادیم شد شدند آمد آمدند رفت رفتند رفتیم گرفت گرفتند گرفتیم نوشت نوشتند بود ماند ماندند فرستاد فرستادند فرستادیم گفت گفتند کشید کشیدند خورد");

    /// <summary>Verbs of going or coming back, said before where it goes («برود برای تأیید …», «برگردد دست خود کارمند»).</summary>
    public static readonly HashSet<string> Leads2 = Set("رود روند برود بروند بره برن ره بیاید بیاد میاد آید رسد برسد برسه برگردد برگردند برگرده برمیگردد برمیگرده گردد گرده بازگردد فرستد بفرستد بفرسته فرسته");

    /// <summary>Past verbs that are also nouns, or end a noun, in a list («رسید نصب»، «تاریخ رفت»).</summary>
    public static readonly HashSet<string> NounVerbs = Set("رفت داد گرفت زد خورد گذشت رسید نوشت دید دیدن یافت");

    /// <summary>What somebody is to do, said with nothing but its verb right after the condition («اگر ناقص بود برگرداند»، «اگر کامل بود بپذیرد»).</summary>
    public static bool Does(string w) => Finite.Contains(w) && Doings.Contains(w);

    private static readonly HashSet<string> Doings = Set("""
        برگرداند برگردانند بازگرداند بازگردانند برگردونه برگردونن بپذیرد بپذیرند بفرستد بفرستند بفرسته بفرستن بپردازد بپردازند بنویسد بنویسند بنویسه بنویسن بگیرد بگیرند بدهد بدهند بخرد بخرند بسازد بسازند ببندد ببندند بخواهد بپرسد بگوید بگویند
        """);

    /// <summary>A spoken verb of going, said before where it goes («میره اداره بازرسی»).</summary>
    public static readonly HashSet<string> Goes = Set("میره میرسه میاد برمیگرده میرن");

    /// <summary>The verb after «می» is a modal: the clause goes on to its real verb («می‌تواند تأیید کند»).</summary>
    public static readonly HashSet<string> Modal = Set("تواند توانند توانست تونه تونن خواهد خواهند خواد خوان بایست بایستی خواهیم");
    /// <summary>«می‌خواهیم هر کسی …»، «ساعت حرکت را نمی‌خواهیم»: what one wants is a clause («خواهیم کرد» is not).</summary>
    public static readonly HashSet<string> Wants = Set("خواهیم خواهم خوایم خوام");

    /// <summary>«می» and its forms, written apart from the verb (a half-space is a space in the search form).</summary>
    public static readonly HashSet<string> Continuous = Set("می نمی همی برمی بازمی درمی فرامی نمیشه");

    /// <summary>Nouns that begin like a verb with «می».</summary>
    private static readonly HashSet<string> NotVerbs = Set("""
        میز میزان میلیون میلیونی میلیارد میلیاردی میان میانگین میدان میهمان میهن میراث میثاق میل میلاد میانه میانی میزبان میکرو مینی
        میوه مینا میرزا میلی میخ میثم میانگین میزان
        """);

    /// <summary>What was done, as what is to be done («داد» of «دهد»).</summary>
    private static readonly Dictionary<string, string> Present = new(StringComparer.Ordinal)
    {
        ["داد"] = "دهد", ["کرد"] = "کند", ["اورد"] = "اورد", ["فرستاد"] = "فرستد", ["گرفت"] = "گیرد", ["شد"] = "شود", ["زد"] = "زند", ["نوشت"] = "نویسد", ["پرداخت"] = "پردازد", ["گذاشت"] = "گذارد", ["دادند"] = "دهند", ["کردند"] = "کنند", ["ده"] = "دهد", ["کنه"] = "کند", ["بره"] = "برد", ["دن"] = "دهند", ["کنن"] = "کنند", ["نویسه"] = "نویسد", ["گیره"] = "گیرد", ["زنه"] = "زند", ["فرسته"] = "فرستد", ["ندازه"] = "اندازد",
    };

    /// <summary>«برگرداند» ↔ «برنگرداند»، «بدهد» ↔ «نداد»: the one says that the other was not done.</summary>
    public static bool Negates(string does, string not)
    {
        string? Base(string w, bool denied)
        {
            foreach (var part in new[] { "بر", "باز", "در" })
                if (w.Length > part.Length + 3 && w.StartsWith(part, StringComparison.Ordinal)) return denied ? w[part.Length..].StartsWith("نمی", StringComparison.Ordinal) ? part + w[(part.Length + 3)..] : w[part.Length] == 'ن' ? part + w[(part.Length + 1)..] : null : part + (w[part.Length..].StartsWith("می", StringComparison.Ordinal) ? w[(part.Length + 2)..] : w[part.Length..]);
            var bare = denied ? w.StartsWith("نمی", StringComparison.Ordinal) ? w[3..] : w.Length > 2 && w[0] == 'ن' ? w[1..] : null : w.StartsWith("می", StringComparison.Ordinal) && w.Length > 4 ? w[2..] : w.Length > 3 && w[0] == 'ب' || w is "بده" or "بدن" ? w[1..] : w;
            // («نیاورد» of «بیاورد»)
            if (bare is { Length: > 3 } && bare[0] == 'ی' && bare[1] == 'ا') bare = bare[1..];
            return bare is null ? null : Present.GetValueOrDefault(bare, bare);
        }
        return Base(does, false) is { Length: > 1 } a && Base(not, true) is { } b && a == b;
    }

    /// <summary>A verb with «می» written in one word («میکند», «میره»).</summary>
    public static bool JoinedVerb(string w) =>
        w.Length >= 4 && (w.StartsWith("می", StringComparison.Ordinal) || w.StartsWith("نمی", StringComparison.Ordinal) || (w.Length >= 6 && (w.StartsWith("درمی", StringComparison.Ordinal) || w.StartsWith("برمی", StringComparison.Ordinal) || w.StartsWith("بازمی", StringComparison.Ordinal))))
        && (w[^1] is 'د' or 'ه' or 'ن' or 'م') && !NotVerbs.Contains(w);

    /// <summary>The noun half of the verbs of work («بررسی می‌کند», «پرداخت شود»): it ends the subject or an object before it.</summary>
    public static readonly HashSet<string> Work = Set("""
        بررسی تایید تصویب ثبت ارسال اعلام امضا پر تکمیل صدور صادر پرداخت واریز اطلاع تحویل دریافت کنترل محاسبه انجام رسیدگی موافقت ارجاع
        مشاهده تهیه اقدام پیگیری مطالعه درج وارد اظهار تصمیم مرور ارزیابی تطبیق اصلاح ابلاغ تعیین مشخص بارگذاری پیوست ضمیمه ایجاد نصب
        برگزار اجرا بازدید شمارش بایگانی مصاحبه معرفی انتخاب تنظیم تدوین بازبینی استعلام تخصیص اختصاص تقسیم واگذار سپرده فرستاده داده زده
        گرفته منتشر منعقد اماده منتقل حسابرسی مقایسه تست ازمون رد خرید فراهم تامین یاداوری تماس هماهنگ هماهنگی فعال مسدود باز بسته اعمال استخراج مستقر
        """);

    /// <summary>Work named by a word that is information too («تغییر را برآورد می‌کند»): a step's name may hold it, nothing else
    /// turns on it.</summary>
    public static readonly HashSet<string> WorkToo = Set("برآورد پیش‌بینی راه‌اندازی تحلیل چاپ باطل ابطال شارژ رزرو سفارش تعمیر حمل تخلیه اسکن تمدید تعویض پخش توزیع نظافت امحا معدوم بسته‌بندی ترخیص پلمب برچسب پلاک تفکیک ترجمه جابجایی جابه‌جایی جمع‌آوری کالیبره طراحی مونتاژ تشکیل حل رفع برطرف گشایش افتتاح تسویه کسر فسخ فک بازسازی ویرایش تایپ پیاده‌سازی به‌روزرسانی خریداری اعتبارسنجی احراز رتبه‌بندی صلاحیت‌سنجی مصاحبه ریست بازنشانی غیرفعال نظرسنجی");

    /// <summary>What a thing is, and what it is when it is not («سالم» ↔ «معیوب»): each word with those that deny it.</summary>
    private static readonly Dictionary<string, HashSet<string>> Denied = new[]
    {
        ("سالم", "معیوب خراب ناسالم اسیب دیده شکسته"), ("کامل", "ناقص ناکامل"), ("معتبر", "نامعتبر بی‌اعتبار باطل"), ("موفق", "ناموفق"), ("درست", "نادرست غلط اشتباه خراب"), ("صحیح", "ناصحیح غلط نادرست اشتباه"),
        ("مجاز", "غیرمجاز"), ("کافی", "ناکافی"), ("موجود", "ناموجود"), ("مثبت", "منفی"), ("باز", "بسته"), ("فعال", "غیرفعال"), ("راضی", "ناراضی"), ("مناسب", "نامناسب"), ("واقعی", "جعلی صوری"), ("اصیل", "جعلی"), ("منطبق", "مغایر نامنطبق"),
        ("یکسان", "متفاوت"), ("قبول", "مردود"), ("خوانا", "ناخوانا"), ("مرتب", "نامرتب"), ("عادی", "غیرعادی"), ("واجد", "فاقد"), ("تکراری", "جدید"), ("داخلی", "خارجی"), ("خالی", "پر"), ("حاضر", "غایب"), ("قابل", "غیرقابل"),
    }.SelectMany(x => ComposerText.Words(x.Item2).SelectMany(no => new[] { (x.Item1, no), (no, x.Item1) })).GroupBy(x => ComposerText.Norm(x.Item1), x => ComposerText.Norm(x.Item2)).ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

    /// <summary>One of the two says what the other denies.</summary>
    public static bool Deny(string a, string b) => Denied.TryGetValue(a, out var no) && no.Contains(b);

    /// <summary>A word that says what a thing is, or is not («کافی»، «ناقص»).</summary>
    public static bool State(string w) => Denied.ContainsKey(w);

    /// <summary>A noun of work and the noun half of its verb («صدور» ↔ «صادر»).</summary>
    private static readonly HashSet<(string, string)> Pairs = [.. new[]
    {
        ("صدور", "صادر"), ("انتشار", "منتشر"), ("برگزاری", "برگزار"), ("تعیین", "مشخص"), ("تکمیل", "پر"), ("انتقال", "منتقل"), ("نوشته", "نویسد"), ("نوشتن", "نویسد"), ("نوشته", "بنویسد"), ("ارسال", "فرستاده"), ("ارسال", "بفرستد"),
        ("معرفی", "پیمانکار"), ("شمارش", "شمارد"), ("راه اندازی", "بیندازد"), ("اجرا", "اجرای"), ("انعقاد", "منعقد"), ("بستن", "بسته"), ("واریز", "پرداخت"), ("تأیید", "موافقت"), ("وصول", "دریافت"),
        ("خرید", "خرد"), ("خرید", "بخرد"), ("خرید", "می‌خره"), ("خرید", "بخره"), ("خرید", "خریداری"), ("فروش", "فروشد"), ("فروش", "بفروشد"), ("ساخت", "سازد"), ("ساخت", "بسازد"), ("ارسال", "فرستد"), ("پرداخت", "پردازد"), ("پرداخت", "بپردازد"),
        ("مطالعه", "خواند"), ("مطالعه", "بخواند"), ("شمارش", "بشمارد"), ("انعقاد", "بندد"), ("انعقاد", "ببندد"),
    }.Select(p => (ComposerText.Norm(p.Item1), ComposerText.Norm(p.Item2)))];

    public static bool SameWork(string a, string b) => Pairs.Contains((a, b)) || Pairs.Contains((b, a));

    /// <summary>A state as a noun and as what something is («امکان تعمیر» ↔ «تعمیر ممکن است»، «رضایت» ↔ «راضی»).</summary>
    private static readonly HashSet<(string, string)> States = [.. new[]
    {
        ("امکان", "ممکن"), ("رضایت", "راضی"), ("موافقت", "موافق"), ("لزوم", "لازم"), ("ضرورت", "ضروری"), ("کفایت", "کافی"), ("صحت", "صحیح"), ("سلامت", "سالم"), ("اعتبار", "معتبر"), ("تمایل", "مایل"), ("نقص", "ناقص"), ("تکرار", "تکراری"),
    }.Select(p => (ComposerText.Norm(p.Item1), ComposerText.Norm(p.Item2)))];

    public static bool SameState(string a, string b) => States.Contains((a, b)) || States.Contains((b, a));

    /// <summary>Verbs that enter information: «… را ثبت می‌کند».</summary>
    public static readonly HashSet<string> Enter = Set("ثبت وارد درج مشخص تعیین اعلام ارائه ارایه بارگذاری پیوست ضمیمه پر تکمیل ذکر قید اظهار یادداشت مینویسد بنویسد نویسد بنویسه مینویسه بنویسن مینویسن نویسند بنویسند");

    // ------------------------------------------------------------------ openings

    /// <summary>«هر سه ماه یک بار»، «ماهی یک بار»، «روزانه»: how often it is done, said before who does it.</summary>
    public static readonly string[][] Often = Phrases([
        .. from n in new[] { "", "دو ", "سه ", "چهار ", "پنج ", "شش ", "ده ", "پانزده ", "2 ", "3 ", "4 ", "5 ", "6 ", "10 ", "15 " } from unit in new[] { "روز", "هفته", "ماه", "سال", "فصل" } from times in new[] { "", " یک بار", " یکبار", " دو بار" } select $"هر {n}{unit}{times}",
        .. from part in new[] { "صبح", "عصر", "شب", "ظهر", "اول وقت", "اخر وقت", "پایان وقت" } from every in new[] { "هر روز", "هر" } select $"{every} {part}",
        .. from unit in new[] { "روزی", "هفته‌ای", "ماهی", "سالی", "فصلی" } from times in new[] { "یک بار", "یکبار", "دو بار", "سه بار" } select $"{unit} {times}",
        .. from at in new[] { "اول", "ابتدای", "اخر", "پایان", "در پایان", "در ابتدای", "در اول", "در اخر" } from unit in new[] { "هفته", "ماه", "سال", "فصل" } select $"{at} هر {unit}",
        "روزانه", "هفتگی", "ماهانه", "ماهیانه", "سالانه", "سالیانه", "به صورت روزانه", "به صورت هفتگی", "به صورت ماهانه", "به صورت سالانه", "به طور ماهانه", "به طور هفتگی", "به طور روزانه"]);

    /// <summary>A day of the calendar something is done on («آخر ماه»، «پایان سال»).</summary>
    public static readonly string[][] Days = Phrases([.. from at in new[] { "اول", "ابتدای", "اخر", "پایان", "اواخر", "اوایل" } from every in new[] { "", "هر " } from unit in new[] { "هفته", "ماه", "سال", "فصل" } from before in new[] { "", "در " } select $"{before}{at} {every}{unit}"]);

    /// <summary>What a clause may start with before it says anything.</summary>
    public static readonly string[][] Leads = [.. Often, .. Days, .. Phrases("و سپس", "و بعد", "و", "سپس", "بعد", "بعدش", "انگاه", "ان گاه", "هم چنین", "و همچنین", "و نیز", "نیز", "همچنین", "ولی", "اما", "لیکن", "ضمنا",
        "در نهایت", "و در نهایت", "نهایتا", "سرانجام", "در پایان", "و در پایان", "در انتها", "در اخر", "در ادامه", "پس از ان", "بعد از ان", "پس از این", "بعد از این",
        "روز جلسه", "روز مصاحبه", "روز بازدید", "روز مراسم", "در روز جلسه", "در روز مصاحبه", "در پایان دوره", "در پایان جلسه", "در پایان کار", "در پایان پروژه", "در پایان ماموریت", "در پایان مراسم", "در پایان بازدید", "در پایان کلاس", "در انتهای دوره", "در انتهای کار", "در انتهای جلسه", "در طول دوره", "در طول ماموریت", "در شروع کار", "در اغاز کار", "در ابتدای کار", "در شروع دوره", "در ابتدای دوره",
        "در این فرایند", "در این روال", "در این روند", "در این گردش کار", "در این پروسه", "در این مرحله", "در مرحله بعد", "در مرحله بعدی", "مرحله بعد", "در گام بعد", "هم زمان", "همزمان", "به طور هم زمان", "به طور همزمان", "به صورت هم زمان", "به صورت همزمان",
        "به موازات", "به طور موازی", "به صورت موازی", "ابتدا", "نخست", "اول", "در ابتدا", "حالا", "حال", "اکنون", "هم اکنون", "الان", "در حال حاضر", "بلافاصله", "بلافاصله پس از ان", "که", "تا", "یا", "هم", "لازم است", "باید", "بعد هم",
        "یکی این که", "یکی اینکه", "یکی هم این که", "یکی هم اینکه", "دیگری این که", "دیگری اینکه", "دوم این که", "دوم اینکه", "اول این که", "اول اینکه", "در کنار ان", "دوم", "سوم", "و دوم", "و سوم", "بعد از همه", "همچنین در پایان", "بعد از این همه", "از ان به بعد", "از این به بعد", "از اینجا به بعد", "از این جا به بعد", "از ان پس", "از این پس",
        "متعاقبا", "البته", "در خاتمه", "اخر سر", "اخر کار", "در اخر کار", "شایان ذکر است", "لازم به ذکر است", "گفتنی است", "علاوه بر ان", "علاوه بر او", "به علاوه", "علاوه بر این", "علاوه بر این دو", "اخر ماه", "اخر هر ماه", "پایان ماه", "پایان هر ماه", "در پایان ماه", "در پایان هر ماه", "اول ماه", "اول هر ماه", "ابتدای ماه", "ابتدای هر ماه", "هر ماه", "اخر هفته", "پایان هفته", "اخر سال", "پایان سال", "در پایان سال", "همان روز", "فردای ان روز", "روز بعد", "همان لحظه", "در همان روز", "علاوه بر این دو نفر", "علاوه بر ان دو", "علاوه بر ان دو نفر", "علاوه بر انها", "علاوه بر ان ها", "علاوه بر اینها", "علاوه بر این ها", "علاوه بر ایشان", "افزون بر این", "افزون بر ان", "دوباره", "مجددا", "در هر سه حالت", "در هر دو حالت", "در هر حال", "در هر صورت", "در هر دو صورت", "از این پس", "ازین پس", "از این به بعد", "از این ببعد", "زین پس", "از امروز", "از فردا", "یعنی", "به ترتیب", "دست اخر", "و به ترتیب", "برای همین", "به همین دلیل", "از این رو", "بنابراین", "لذا", "در نتیجه", "به این منظور", "بدین منظور", "در همان حال", "در همین حال", "همان اول", "همان ابتدا", "همان موقع", "در همان زمان", "و در همان حال", "از این جا", "ازاین پس", "اخرش", "اخرش هم", "اخر", "اخر هم", "بعد از او", "بعد از ایشان", "و بعد از او", "خوب", "سلام", "اها", "خب", "خلاصه", "راستی", "راستش", "یادم رفت", "ضمن اینکه", "ضمن این که", "در ضمن", "ان وقت", "انوقت", "در ان صورت", "در این صورت", "از ان جا", "از انجا", "ان وقت است که", "در قدم بعد", "در قدم بعدی", "قدم بعد", "قدم بعدی", "در گام بعدی")];

    /// <summary>Openings that put what follows after what was said («سپس اگر …»: a new step, not another case of the one before).</summary>
    public static readonly string[][] Next = Phrases("سپس", "و سپس", "بعد", "و بعد", "بعدش", "بعد هم", "پس از ان", "بعد از ان", "و پس از ان", "و بعد از ان", "پس از این", "بعد از این", "در ادامه", "و در ادامه", "در مرحله بعد", "در مرحله بعدی", "مرحله بعد", "در گام بعد", "در گام بعدی", "در قدم بعد", "در قدم بعدی",
        "انگاه", "ان گاه", "حالا", "بلافاصله پس از ان", "متعاقبا", "در پایان", "در نهایت", "در انتها", "در اخر");

    public static readonly string[][] Together = Phrases("هم زمان", "همزمان", "به موازات", "موازی", "هم‌زمان", "با هم", "باهم", "در یک زمان", "در همان حال", "در همین حال", "همان موقع", "در همان زمان");

    /// <summary>Openings that carry their own clause with a verb («اگر مبلغ بیش از … باشد»).</summary>
    public static readonly string[][] If = Phrases("اگر", "اگه", "چنانچه", "چنان چه", "هرگاه", "هر گاه", "در صورتی که", "در صورتیکه", "درصورتی که", "درصورتیکه", "به شرطی که",
        "به شرط ان که", "به شرط انکه", "در حالتی که", "در مواردی که", "در مواردیکه", "برای مواردی که", "در موردی که", "در شرایطی که", "در صورت ان که", "در صورت انکه", "تنها اگر", "فقط اگر", "ولی اگر", "فقط وقتی", "تنها وقتی", "فقط در صورتی که", "وقتی", "وقتی که", "هنگامی که", "زمانی که", "وقتی این که", "تنها در صورتی که", "از وقتی", "از وقتی که", "از زمانی که", "همین که", "به محض این که", "به محض اینکه", "به محض ان که", "به محض انکه");

    /// <summary>Openings that only say when, whatever follows («هر وقت مساعده بخواهند»).</summary>
    public static readonly string[][] Whenever = Phrases("هر وقت", "هر وقت که", "هر بار که", "هر دفعه که", "هر زمان که", "هر زمان", "هر موقع", "هر موقع که", "هربار که");

    /// <summary>Openings that usually say when, not whether («وقتی هر دو تمام شد»).</summary>
    public static readonly string[][] When = Phrases("وقتی", "وقتی که", "هنگامی که", "زمانی که", "از وقتی", "از وقتی که", "از زمانی که", "همین که", "به محض این که", "به محض اینکه", "به محض ان که", "به محض انکه");
    public static readonly HashSet<string> Finished = Set("تمام انجام کامل رسید اماده تایید پایان ثبت دریافت مشخص نهایی حاضر");

    /// <summary>Openings followed by a noun («در صورت تأیید، …»).</summary>
    public static readonly string[][] InCase = Phrases("در صورت", "درصورت", "به شرط", "مشروط به", "فقط در صورت", "تنها در صورت");

    /// <summary>What after «در صورت» makes it no condition («در صورت‌جلسه»).</summary>
    public static readonly HashSet<string> NotCase = Set("جلسه جلسات حساب وضعیت سود مجلس مجلسات");

    /// <summary>What a clause may be placed against: «قبل از تأیید رئیس شعبه»، «پس از تنظیم قرارداد»، «به شرط تأیید مدیر مالی».</summary>
    public static readonly string[][] BeforeThat = Phrases("قبل از", "پیش از", "تا قبل از", "تا پیش از", "درست قبل از", "درست پیش از", "دقیقا قبل از", "دقیقا پیش از", "بلافاصله قبل از", "بلافاصله پیش از");
    public static readonly string[][] AfterThat = Phrases("پس از", "بعد از", "بلافاصله پس از", "بلافاصله بعد از", "درست پس از", "درست بعد از", "دقیقا پس از", "دقیقا بعد از", "با پایان", "با اتمام", "با تمام شدن", "با انجام", "با تکمیل", "با وصول", "با رسیدن", "به محض");
    /// <summary>It needs that approval first.</summary>
    public static readonly string[][] Given = Phrases("به شرط", "مشروط به", "منوط به", "با", "پس از اخذ", "بعد از گرفتن", "پس از کسب", "با کسب", "با اخذ", "علاوه بر");

    /// <summary>Conditions that say when something does not happen («مگر این‌که …»، «به‌جز آن‌هایی که …»).</summary>
    public static readonly string[][] Unless = Phrases("مگر", "مگر این که", "مگر اینکه", "مگر ان که", "مگر انکه", "به جز وقتی که", "به جز", "بجز", "به جز ان هایی که", "به جز انهایی که", "بجز انهایی که", "غیر از", "غیر از ان هایی که", "غیر از انهایی که", "به استثنای",
        "به استثنای ان هایی که", "به استثنای انهایی که", "به غیر از", "به غیر از انهایی که", "به غیر از ان هایی که", "به جز مواردی که", "به جز در مواردی که", "به جز زمانی که");

    /// <summary>Verbs of duty that need another verb («موظف است … ثبت نماید»), and words of time given («فرصت دارد که …»).</summary>
    public static readonly HashSet<string> Duty = Set("موظف مکلف ملزم مجاز متعهد قادر فرصت وقت مهلت");

    public static readonly string[][] Else = Phrases("در غیر این صورت", "در غیر اینصورت", "درغیراینصورت", "در غیر ان صورت", "وگرنه", "والا", "در سایر موارد", "در بقیه موارد", "برای بقیه", "برای سایر موارد", "برای هر نتیجه دیگری", "برای هر نتیجه دیگر", "برای هر حالت دیگری", "در هر حالت دیگری", "در هر صورت دیگری", "برای موارد دیگر", "برای باقی", "در باقی موارد", "در حالت های دیگر", "برای سایر نتایج");

    /// <summary>Comparisons said without a condition word («برای مبالغ بالای ۵۰۰ میلیون»).</summary>
    public static readonly string[][] More = Phrases("بیش از", "بیشتر از", "بالای", "بالاتر از", "فراتر از", "بزرگ تر از", "بزرگتر از", "مازاد بر", "افزون بر");
    public static readonly string[][] AtLeast = Phrases("حداقل", "دست کم", "دستکم", "یا بیشتر", "یا بالاتر", "به بالا", "و بالاتر", "و بیشتر");
    public static readonly string[][] Less = Phrases("کمتر از", "کم تر از", "پایین تر از", "پایینتر از", "زیر", "کوچکتر از", "کوچک تر از");
    public static readonly string[][] AtMost = Phrases("حداکثر", "تا سقف", "یا کمتر", "به پایین", "و کمتر");
    /// <summary>Those of them that stand before the number («مبالغ حداقل ۵۰ میلیون تومان»).</summary>
    public static readonly string[][] Limits = Phrases("حداقل", "دست کم", "دستکم", "حداکثر", "تا سقف");

    // ------------------------------------------------------------------ who

    /// <summary>Whoever starts a case, in the words descriptions use.</summary>
    public static readonly string[][] Applicants = Phrases("متقاضی", "درخواست کننده", "درخواستکننده", "درخواست دهنده", "درخواستدهنده", "اغازکننده", "اغاز کننده", "اغازگر", "کارمند", "همکار",
        "مشتری", "کاربر", "ثبت کننده", "صاحب حساب", "ارباب رجوع", "داوطلب", "پذیرنده", "گزارش دهنده", "پیشنهاد دهنده", "پیشنهاددهنده", "اعلام کننده", "شکایت کننده", "شاکی", "تقاضا کننده", "دانشجو", "کاراموز", "وراث", "ورثه", "سپرده گذار", "وام گیرنده", "تسهیلات گیرنده", "امانت گیرنده", "هنرجو", "کارورز", "موجر", "مستاجر", "ذی نفع", "ذینفع", "مسافر", "زیان دیده", "زیاندیده", "بیمه گذار", "بیمهگذار", "بازنشسته", "دارنده کارت", "دارنده حساب", "مستمری بگیر");

    /// <summary>People the organisation serves, not its own.</summary>
    public static readonly HashSet<string> Outside = Set("مشتری مشتریان پذیرنده ارباب داوطلب شاکی صاحب شرکت فروشنده پیمانکار تامینکننده میهمان مهمان خبرنگار دانشجو وراث ورثه سپرده موجر مستاجر ذینفع ذی مسافر زیاندیده بازنشسته");

    /// <summary>Of them, those the organisation asks something of: nobody a case is about.</summary>
    public static readonly HashSet<string> Suppliers = Set("شرکت فروشنده پیمانکار تامینکننده");
    public static bool Supplier(string name) => ComposerText.Words(name) is [var head, ..] words && (Suppliers.Contains(head) || words is ["تامین", "کننده", ..]);

    /// <summary>Whoever it is that starts, said before anyone is named («هر کسی کلید لازم دارد …»، «همکارمان شماره پرونده را …»).</summary>
    public static readonly string[][] Anyone = Phrases("هر کی", "هرکی", "هر کس", "هرکس", "هر کسی", "هرکسی", "هر همکاری", "هر نفر", "هر کارمندی", "هر یک از کارکنان", "هر یک از همکاران", "هریک از کارکنان", "همکارمان", "همکاران", "کارکنان", "پرسنل", "طرف", "شخص", "فرد", "یک نفر",
        "یکی از کارکنان", "یکی از همکاران", "هر واحدی", "هر واحد", "هر شعبه ای", "هر شعبه", "هر اداره ای", "هر اداره", "هر فردی", "هر شخصی", "کارمندان", "مشتریان", "واحد متقاضی", "واحد درخواست کننده");

    /// <summary>Words that carry no information about who («خود کارمند», «شخص متقاضی»).</summary>
    public static readonly HashSet<string> Self = Set("خود همان شخص فرد نفر این ان یک");

    public static readonly HashSet<string> Heads = Set("مدیر رییس سرپرست مسوول");

    /// <summary>Whoever is above somebody («مدیر او»، «سرپرست کارمند»).</summary>
    public static readonly HashSet<string> Manages = Set("مدیر مدیران رییس سرپرست مافوق مدیرش");

    /// <summary>Somebody of the organisation a case may be about while another starts it («کارشناس منابع انسانی … برای کارمند …»).</summary>
    public static readonly HashSet<string> Employees = Set("کارمند همکار پرسنل نیرو کارگر کاراموز فرد شخص نفر طرف");

    public static bool Employee(string w) => Employees.Contains(Singular(w)) || w.EndsWith('ی') && Employees.Contains(w[..^1]);

    /// <summary>One of them, or somebody by what happened to them or what they get («حادثه‌دیده»، «تحویل‌گیرنده»، «ارزیابی‌شونده»).</summary>
    public static bool Somebody(string[] words) => words.Length > 0 && Employee(words[^1]) || words is [.., var first, var second] && Twofold(first, second) > 0;

    /// <summary>First names that are hardly anything else in a text about work.</summary>
    public static readonly HashSet<string> FirstNames = Set("""
        محمد علی حسین حسن رضا احمد مهدی محسن مجید حمید سعید امیر مسعود محمود داود داوود یوسف یونس ابراهیم اسماعیل عباس اصغر اکبر جواد کاظم قاسم مصطفی مرتضی مجتبی هادی حامد فرهاد فریدون کیومرث کوروش داریوش اردشیر بهرام بهزاد بهنام بهروز بابک آرش سیاوش سهراب رستم منوچهر هوشنگ جمشید خسرو پرویز ایرج تورج نادر ناصر منصور شهرام شاهین کامران کاوه کیوان فرشید فرزاد فرامرز مهران مهرداد شهریار پدرام پویا سینا نیما میلاد مرتضا غلامرضا محمدرضا علیرضا حمیدرضا امیرحسین محمدحسین محمدعلی محمدمهدی عبدالله
        زهرا فاطمه مریم زینب معصومه نرگس لیلا سمیه سارا نسرین نازنین شیرین پروین مهین مهناز فرزانه فرشته سمانه سکینه رقیه طاهره طیبه صدیقه اعظم اکرم مینا مژگان مژده آزاده آرزو الهام الهه هانیه هدی شهلا شهناز شهره سوسن نسترن نیلوفر یاسمن پریسا پریسا ندا
        """);

    /// <summary>A word that can be a family name: it ends like one, and is nothing else the reading knows.</summary>
    public static bool Surname(string w) => w.Length >= 4 && w is not ("وقتی" or "زمانی" or "هنگامی" or "موقعی" or "روزی" or "جایی" or "گاهی" or "کسانی" or "افرادی" or "مواردی" or "بعضی" or "برخی" or "خیلی" or "حتی" or "یعنی") && !Known(w) && !Finite.Contains(w) && !Things.Contains(w) && !JoinedVerb(w) && !Continuous.Contains(w)
        && (w[^1] == 'ی' || w.EndsWith("زاده", StringComparison.Ordinal) || w.EndsWith("پور", StringComparison.Ordinal) || w.EndsWith("نژاد", StringComparison.Ordinal) || w.EndsWith("یان", StringComparison.Ordinal) || w.EndsWith("فر", StringComparison.Ordinal) || w.EndsWith("نیا", StringComparison.Ordinal)
            || w.EndsWith("لو", StringComparison.Ordinal) || w.EndsWith("راد", StringComparison.Ordinal) || w.EndsWith("منش", StringComparison.Ordinal) || w.EndsWith("وند", StringComparison.Ordinal) || w.EndsWith("دوست", StringComparison.Ordinal));

    public static readonly HashSet<string> Courtesy = Set("اقای اقا خانم جناب سرکار دکتر مهندس حاج");

    /// <summary>Words a performer starts with, when the organisation has no name for them.</summary>
    public static readonly HashSet<string> Jobs = Set("""
        کارشناس کارشناسان مسوول مسوولین متصدی متصدیان مدیر مدیران رییس روسا معاون معاونت سرپرست دبیر دبیرخانه عضو اعضا اعضای کمیته کمیسیون هیات هیئت شورا شورای کارگروه مدیریت سرپرستی
        اداره واحد بخش دایره گروه تیم شعبه دفتر حسابدار حسابداری حسابرس حسابرسی بازرس بازرسی کارمند کارکنان نماینده مشتری متقاضی بایگان بایگانی کارپرداز کارپردازی
        ناظر تحلیلگر پشتیبان پشتیبانی امین تحویلدار صندوقدار کارگزینی خزانه حراست روابط امور منابع راننده تکنسین نصاب داور ارزیاب کارفرما پیمانکار فروشنده ادمین راهبر سرتیم سرشیفت سرپرستار
        """);

    /// <summary>Jobs that are whole by their one word: what follows is what they work on («بایگان | کالا را تحویل می‌گیرد»).</summary>
    public static readonly HashSet<string> Professions = Set("حسابدار حسابرس بایگان کارپرداز تحویلدار صندوقدار راننده ارزیاب داور سرتیم سرشیفت سرپرستار گرافیست مترجم عکاس ویراستار برنامه‌نویس نقشه‌بردار");

    /// <summary>Heads of a title that say of what office somebody is («مسئول باجه»، «کارشناس خرید»).</summary>
    public static readonly HashSet<string> TitleHeads = Set("مسوول متصدی مدیر سرپرست رییس معاون دبیر ناظر اپراتور تحلیلگر کارشناس نماینده مامور تکنسین مشاور بازرس ادمین راهبر مسوولین متصدیان مدیران کارشناسان");

    /// <summary>Offices, by words that name nothing else.</summary>
    public static readonly string[][] Offices = Phrases("باجه", "شبکه", "جذب", "جذب و استخدام", "استخدام", "انبار", "امنیت", "امنیت اطلاعات", "امنیت شبکه", "ایمنی", "ایمنی و بهداشت", "بهداشت", "برنامه‌ریزی", "برنامه‌ریزی و بودجه", "بودجه", "بودجه و برنامه", "بازرگانی",
        "اعتبارات", "اعتباری", "ارزی", "ریالی", "حقوقی", "مالی", "اداری", "فنی", "اداری و مالی", "مالی و اداری", "فنی و مهندسی", "اداری مالی", "مالی اداری", "فنی مهندسی", "فنی و اجرایی", "فنی اجرایی", "توسعه و منابع", "توسعه مدیریت و منابع", "پشتیبانی", "حسابداری", "رفاه", "رفاهی", "بازاریابی", "بازاریابی و فروش", "حراست", "خزانه", "خزانه‌داری", "دبیرخانه", "تدارکات", "تسهیلات",
        "مطالبات", "وصول مطالبات", "تشریفات", "ترابری", "نقلیه", "حمل و نقل", "روابط عمومی", "روابط بین‌الملل", "امور بین‌الملل", "بین‌الملل", "منابع انسانی", "فناوری اطلاعات", "امور اداری", "امور مالی", "امور مشتریان", "امور رفاهی", "امور قراردادها", "امور ارزی", "امور حقوقی",
        "ارتباط با مشتری", "ارتباط با مشتریان", "بانکداری الکترونیک", "بانکداری اختصاصی", "بانکداری شرکتی", "بانکداری دیجیتال", "مبارزه با پولشویی", "پولشویی", "تطبیق مقررات", "کشف تقلب", "کنترل کیفیت", "تضمین کیفیت", "مدیریت ریسک", "نگهداری و تعمیرات", "نگهداری",
        "خدمات بانکی", "خدمات مشتریان", "خدمات الکترونیک", "خدمات اداری", "صدور کارت", "صدور چک", "صدور ضمانت‌نامه", "حقوق و دستمزد", "حضور و غیاب", "رسیدگی به شکایات", "ارزیابی عملکرد", "سرمایه‌گذاری", "اتاق سرور", "مرکز داده", "زیرساخت", "شعب", "صندوق امانات", "صندوق رفاه", "صندوق بازنشستگی", "صندوق قرض‌الحسنه", "صندوق کارکنان", "صندوق پس‌انداز", "صندوق حمایت", "صندوق ذخیره", "تأسیسات", "طرح و برنامه", "برنامه و بودجه", "طرح و توسعه", "نظارت و بازرسی", "بازرسی و نظارت", "بهداشت و ایمنی", "تحقیق و توسعه", "آموزش و پژوهش", "خرید و تدارکات", "تدارکات و خرید", "سازمان و روش‌ها", "سازمان و روشها", "پشتیبانی و خدمات", "خدمات و پشتیبانی", "آمار و اطلاعات", "اسناد و املاک", "وصول و پیگیری", "املاک و مستغلات", "فروش و بازاریابی", "رفاه و خدمات", "تبلیغات و روابط عمومی", "اموال و انبار", "تعمیر و نگهداری", "تعمیرات و نگهداری", "حسابداری و مالی", "پول و اعتبار", "ارزیابی و نظارت");

    /// <summary>Offices whose names are work or things too («خرید»، «کارت»).</summary>
    public static readonly string[][] OfficeWords = Phrases("نظام پیشنهادها", "نظام پیشنهادات", "ریسک", "خسارت", "پوز", "خودپرداز", "تدوین", "رسیدگی", "پاسخگویی", "مالیات", "کارمزد", "تجهیزات", "تضمینات", "خرید", "فروش", "پرداخت", "پرداخت‌ها", "وصول", "آموزش", "خدمات", "آمار", "قراردادها", "ضمانت‌نامه", "ضمانت‌نامه‌ها", "اعتبار اسنادی", "چک", "کارت", "صندوق", "بایگانی", "وثایق", "املاک", "ساختمان", "تعمیرات", "پذیرایی", "ریسک", "تطبیق", "تقلب",
        "کیفیت", "پروژه", "پروژه‌ها", "طراحی", "توسعه", "تولید", "نرم‌افزار", "سخت‌افزار", "سامانه", "سامانه‌ها", "داده", "صدور", "ارزیابی", "حسابرسی", "بازرسی", "پذیرش", "انتشارات", "چاپ", "تبلیغات", "رسانه", "محتوا", "بیمه", "کنترل", "پیگیری", "ثبت", "ارسال", "مراسلات", "تحویل", "رزرو", "شکایات", "سفارش", "سفارش‌ها");

    /// <summary>Words before a unit's name that mean its people («بچه‌های تدارکات»).</summary>
    public static bool People(string w) => w is "کارکنان" or "همکاران" or "اعضای" or "بچه" or "های" or "پرسنل" or "کارشناسان";

    /// <summary>A word for several things («مطالب»، «درخواست‌های»).</summary>
    public static bool Plural(string w) => Plurals.ContainsKey(w) || w is "ها" or "های" or "هایی" or "مطالب" or "محتوای" or "محتواهای" or "اخبار" || w.Length > 4 && (w.EndsWith("های", StringComparison.Ordinal) || w.EndsWith("ها", StringComparison.Ordinal) || w.EndsWith("ات", StringComparison.Ordinal));

    /// <summary>Words of a question that do not tell what is looked for («سابقه چک برگشتی دارد»: the cheques do).</summary>
    public static readonly HashSet<string> Loose = Set("سابقه سوابق مورد موردی موارد وضعیت وضع گذشته قبلی");

    /// <summary>A word made for somebody by what they do («انباردار»، «تحویل‌دهنده»، «نگهبان»).</summary>
    public static bool Doer(string w) => !Work.Contains(w) && !Data.Contains(w) && !Finite.Contains(w)
        && (Callings.Contains(w) || w.Length >= 5 && MadeOf(w));

    /// <summary>Second halves of the names of callings («تنخواه‌گردان»، «بایگانی‌دار»).</summary>
    public static readonly HashSet<string> Makes = Set("گردان دار گذار بان پرداز یار گیر رسان کار ور");

    /// <summary>What people are by their calling.</summary>
    private static readonly HashSet<string> Callings = Set("""
        مترجم ویراستار منشی مشاور وکیل پزشک مدرس سرایدار نگهبانی طراح نویسنده مدیرعامل مامور اپراتور تحویلدار معلم استاد معمار مربی پیک ممیز نقاش عکاس فیلمبردار خیاط آشپز پرستار بهیار داروساز روانشناس سردفتر سردبیر سرگروه سرشیفت
        ذیحساب مجری گزارشگر دندانپزشک دامپزشک حسابرس کتابدار مدیرکل دستیار فرماندار بخشدار شهردار امدادگر آتش‌نشان متخصص نجار مکانیک داور جانشین مخترع ارزیاب ضامن شاهد گرافیست برنامه‌نویس خبرنگار تدوینگر عکاس نقشه‌بردار انیماتور صداگذار مجسمه‌ساز باغبان نظافتچی تاسیسات‌کار برقکار لوله‌کش
        """);

    /// <summary>Callings that are a post, wherever they stand («پاسخ را مدیرعامل امضا می‌کند»، «نامه به امضای مدیرعامل می‌رسد»).</summary>
    public static readonly HashSet<string> Chiefs = Set("مدیرعامل مدیرکل ذیحساب شهردار فرماندار بخشدار سردفتر سردبیر");

    /// <summary>Callings of two words: how many words a calling that begins with these is of; 0 for none.</summary>
    public static int Twofold(string first, string second) => (first, second) is ("قایم", "مقام") or ("اتش", "نشان") or ("دست", "یار") or ("تحویل", "گیرنده") or ("حادثه" or "اسیب" or "خسارت", "دیده") or ("ارزیابی" or "مصاحبه", "شونده") ? 2 : 0;

    /// <summary>Whoever works for somebody: whose they are is a part of what they are called («منشی مدیرعامل»، «جانشین مدیر شعبه»).</summary>
    public static readonly HashSet<string> Seconds = Set("منشی دستیار جانشین مشاور راننده");

    /// <summary>Words that only press («حتماً»، «شخصاً»): they say nothing of who does what, and stand between the words that do.</summary>
    public static readonly HashSet<string> Pressing = Set("حتما شخصا قطعا لزوما الزاما راسا ضرورتا اجبارا یقینا کاملا");

    /// <summary>How something is done, between the thing and who does it («نامه را فوراً مدیر مالی تأیید می‌کند»).</summary>
    public static readonly HashSet<string> Manner = Set("فورا سریعا بلافاصله مستقیما حضوری تلفنی کتبا مستقلا جداگانه صرفا سریع فوری مجددا");

    /// <summary>What is looked at in something: such a word after a title begins what is worked on («کارشناس کیفیت | صحت گزارش را»).</summary>
    public static readonly HashSet<string> Qualities = Set("کارکرد عملکرد صحت اصالت سلامت کمیت درستی صلاحیت هویت مفاد محتوا محتوای مطابقت انطباق");

    /// <summary>«… می‌فرستد»: something goes to somebody.</summary>
    public static readonly HashSet<string> Sends = Set("فرستد میفرستد بفرستد فرستند میفرستند بفرستند فرسته میفرسته بفرسته");

    /// <summary>Verbs of «ما».</summary>
    public static readonly HashSet<string> Ours = Set("خواهیم میخواهیم خوایم میخوایم داریم کنیم بکنیم میکنیم نماییم مینماییم دهیم بدهیم میدهیم بدیم میدیم گیریم بگیریم میگیریم زنیم بزنیم میزنیم فرستیم بفرستیم میفرستیم گذاریم بگذاریم میگذاریم بذاریم میذاریم سازیم بسازیم میسازیم نویسیم بنویسیم مینویسیم خریم بخریم میخریم");

    /// <summary>A calling by itself («مدیرعامل»), not only a word that is made like one.</summary>
    public static bool Calling(string w) => Callings.Contains(w);

    /// <summary>What an engineer, a doctor is of («مهندس ناظر»، «دکتر درمانگاه»): their work, not their name.</summary>
    public static readonly HashSet<string> Fields = Set("دوره کلاس درس ساختمان ناظر طراح برق عمران تاسیسات شبکه نرم‌افزار سخت‌افزار مکانیک صنایع معمار فروش پروژه درمانگاه بیمارستان بانک شرکت شعبه معتمد مقیم کشیک اداره واحد ایمنی بهداشت کارخانه کارگاه مرکز مجله نشریه روزنامه خبرنامه سایت پورتال کتابخانه موزه سالن باشگاه استخر رستوران مهدکودک");

    private static bool MadeOf(string w) => (w.EndsWith("دار", StringComparison.Ordinal) && w is not ("مقدار" or "دیدار" or "پایدار" or "ناپایدار" or "هشدار" or "سردار") || w.EndsWith("دهنده", StringComparison.Ordinal) || w.EndsWith("کننده", StringComparison.Ordinal) || w.EndsWith("گیرنده", StringComparison.Ordinal)
            || w.EndsWith("بان", StringComparison.Ordinal) && w is not ("خیابان" or "زبان" or "پشتیبان") || w.EndsWith("کار", StringComparison.Ordinal) && w is not ("اشکار" or "ابتکار" or "افکار" or "شکار" or "انکار" or "همکار" or "پیکار" or "بدهکار" or "بستانکار" or "خودکار" or "سروکار" or "دستکار")
            || w.EndsWith("گر", StringComparison.Ordinal) && w is not ("دیگر" or "یکدیگر" or "همدیگر" or "لشگر" or "نمایشگر") || w.EndsWith("چی", StringComparison.Ordinal) && w is not ("هیچی" or "سرپیچی") || w.EndsWith("نگار", StringComparison.Ordinal) || w.EndsWith("دبیر", StringComparison.Ordinal) && w != "تدبیر" || w.EndsWith("پرداز", StringComparison.Ordinal)
            || w is "چاپخانه" or "نقلیه" or "ابدارخانه" or "انبارداری" or "داروخانه"
            );

    /// <summary>What a «گروه» of is information, not people («گروه خونی»، «گروه کالا»).</summary>
    public static readonly HashSet<string> Grouped = Set("خونی سنی شغلی کالا کالایی کالاها حساب حسابها مشتری مشتریان هدف اصلی فرعی درآمدی دارایی تحصیلی محصول محصولات");

    /// <summary>Which unit it is, by what the case says of it («رئیس شعبهٔ مقصد»: of the branch chosen in «شعبهٔ مقصد»).</summary>
    public static readonly HashSet<string> WhichUnit = Set("مقصد مبدا جدید فعلی قبلی درخواستی انتخابی منتخب موردنظر پذیرنده تحویل‌گیرنده مسئول متولی نگهدارنده صادرکننده");

    // ------------------------------------------------------------------ what

    public static readonly HashSet<string> Approve = Set("تایید تصویب موافقت اجازه قبول");
    public static readonly HashSet<string> Decide = Set("تصمیم");
    public static readonly HashSet<string> Inform = Set("اطلاع اطلاعرسانی پیامک ایمیل رایانامه اعلان پیام خبر نوتیفیکیشن sms email پیامکی ایمیلی پیامی خبردار مطلع باخبر آگاه");
    /// <summary>What is said to somebody so that they do not forget or are warned: a notice, where nobody is late (<see cref="Remind"/>).</summary>
    public static readonly HashSet<string> Warn = Set("هشدار تذکر یادآوری");
    public static readonly HashSet<string> Waiting = Set("صبر منتظر انتظار توقف مکث");
    public static readonly HashSet<string> Review = Set("بررسی ارزیابی مرور بازبینی کنترل تطبیق کارشناسی مطالعه اظهارنظر نظر رسیدگی");
    public static readonly HashSet<string> Correct = Set("اصلاح ویرایش تکمیل بازنگری تصحیح");
    public static readonly HashSet<string> Return = Set("اعاده مرجوع مسترد برگردد برمیگردد گردد بازگردد عودت بازگشت برگشت برگردانده بازگردانده ارجاع");
    /// <summary>A person's «no».</summary>
    public static readonly HashSet<string> Refusal = Set("رد مخالفت منفی ردشده");

    /// <summary>Words of greeting, thanks and requests that carry no work («پیشاپیش سپاسگزارم»).</summary>
    public static readonly HashSet<string> Polite = Set("سلام احترام سپاس سپاسگزارم سپاسگزاریم سپاسگذارم تشکر متشکرم متشکریم ممنون ممنونم خسته پیشاپیش ببخشید خواهشمند خواهشمندم خواهشمندیم راستی لطفا جنابعالی");

    /// <summary>Words that make the sentence about the paper itself («این بخشنامه جایگزین …»).</summary>
    public static readonly HashSet<string> Papers = Set("بخشنامه آیین‌نامه دستورالعمل شیوه‌نامه روال فرایند سند ضوابط مقررات");

    /// <summary>Words of how things are or were, not of what is done here («پیش‌تر»، «تا امروز»، «همچنان»).</summary>
    public static readonly HashSet<string> Background = Set("همچنان پیشتر قبلا سابقا تاکنون امروزه معمولا گاهی");
    /// <summary>What someone finds wanting: a reason to send a case back, or a fact others act on.</summary>
    /// <summary>«کد تأیید می‌فرستد»، «پیامک تأیید ارسال می‌شود»: something sent, nobody's approval («کد تأیید می‌شود» is one).</summary>
    public static bool CodeOf(string before, string approve, string next, string after) => before is "کد" or "رمز" or "پیامک" or "پیام" or "ایمیل" or "لینک" && Approve.Contains(approve)
        && (next == "می" ? after : next.StartsWith("می", StringComparison.Ordinal) ? next[2..] : next) is not ("کند" or "کنند" or "شود" or "شوند" or "گردد" or "نماید" or "شد" or "شده" or "کرد" or "کنه" or "شه" or "بشود" or "بکند");

    /// <summary>Work that finds out what something costs, or whom it goes to.</summary>
    public static readonly HashSet<string> Finds = Set("استعلام براورد محاسبه انتخاب خرید مذاکره پیشفاکتور پیشفاکتورها فاکتور پیشنهادها پیشنهادات توافق شمارش مزایده مناقصه برنده قیمت قیمتها");

    /// <summary>What sets some of them apart («اسناد محرمانه»): a question of its own.</summary>
    public static readonly HashSet<string> Marked = Set("محرمانه سری حساس مهم ویژه خاص فوری");

    /// <summary>Of what kind papers and the like are: never the name of a piece of information by themselves.</summary>
    public static readonly HashSet<string> Kinds = Set("هویتی شغلی مالی محتوایی فنی اداری حقوقی تحصیلی پزشکی بانکی ثبتی مالیاتی شخصی ریالی ارزی کمی کیفی عملیاتی اجرایی علمی عملی کتبی شفاهی داخلی خارجی رسمی عمومی تخصصی");

    /// <summary>What is looked at in a thing («اصالت چک»): of what is worked on, never of who works.</summary>
    public static readonly HashSet<string> Aspects = Set("اصالت کیفیت صحت کفایت درستی سلامت تطابق سازگاری اصل موجودی مانده ارتباط انطباق تناسب ضرورت لزوم حضور غیبت صلاحیت اهلیت هویت مالکیت مشارکت");

    /// <summary>What is wrong with a thing, said as its quality («پیشنهادهای تکراری»), and what the others are called.</summary>
    public static readonly HashSet<string> Flaws = Set("معیوب تکراری ناقص نامعتبر نامرتبط بیربط غیرمرتبط غیرمجاز نادرست غلط اشتباه مخدوش جعلی نامناسب مبهم ناخوانا منقضی مشکوک");
    public static readonly HashSet<string> Soundness = ["جدید", "تازه", "نو", "غیرتکراری", "غیر تکراری", "کامل", "معتبر", "درست", "صحیح", "مرتبط", "مجاز", "سالم", "مناسب", "واجد شرایط", "دیگر", "تاییدشده", "پذیرفته شده"];
    /// <summary>What is said of a thing where nothing is wrong with it («همه چیز درست بود»).</summary>
    public static readonly HashSet<string> Fine = Set("درست صحیح کامل خوب معتبر بلامانع اوکی مطابق مناسب سالم صحت درستی تکمیل بینقص");

    public static readonly HashSet<string> Findings = Set("ایراد اشکال نقص ناقص کسری مغایرت نقصی ایرادی اشکالی مغایرتی مشکل مشکلی");
    public static readonly HashSet<string> Route = Set("رود روند برود بروند میره بره ره ارجاع ارسال فرستاده تقسیم سپرده واگذار تخصیص اختصاص محول رسد برسد میرسه رسه تحویل میاد بیاد بیاید آید");
    public static readonly HashSet<string> Remind = Set("یاداوری هشدار تذکر اطلاع ارجاع واگذار پیگیری سپرده محول خبردار مطلع باخبر آگاه خبر");
    /// <summary>Broken plurals, as their singular («ساعات» → «ساعت»).</summary>
    private static readonly Dictionary<string, string> Plurals = new()
    {
        ["ساعات"] = "ساعت", ["موارد"] = "مورد", ["مدارک"] = "مدرک", ["اسناد"] = "سند", ["وثایق"] = "وثیقه", ["مبالغ"] = "مبلغ", ["مراحل"] = "مرحله", ["نظرات"] = "نظر", ["اقلام"] = "قلم", ["وجوه"] = "وجه", ["املاک"] = "ملک",
        ["روسا"] = "رییس", ["روسای"] = "رییس", ["مدارس"] = "مدرسه", ["وظایف"] = "وظیفه", ["نواقص"] = "نقص", ["مشاغل"] = "شغل", ["مناطق"] = "منطقه", ["اعضا"] = "عضو", ["اعضای"] = "عضو",
        ["نتایج"] = "نتیجه", ["شعب"] = "شعبه", ["تصاویر"] = "تصویر", ["تواریخ"] = "تاریخ", ["علل"] = "علت", ["دلایل"] = "دلیل", ["ادارات"] = "اداره", ["قطعات"] = "قطعه", ["خدمات"] = "خدمت", ["امور"] = "امور", ["افراد"] = "فرد", ["ارقام"] = "رقم",
        ["اقساط"] = "قسط", ["سوابق"] = "سابقه", ["انواع"] = "نوع", ["اجناس"] = "جنس", ["اشخاص"] = "شخص", ["شکایات"] = "شکایت", ["پیشنهادات"] = "پیشنهاد", ["گزارشات"] = "گزارش", ["دفاتر"] = "دفتر", ["تخلفات"] = "تخلف",
        ["حوادث"] = "حادثه", ["اسناد"] = "سند", ["مشکلات"] = "مشکل", ["اتفاقات"] = "اتفاق", ["تراکنشات"] = "تراکنش", ["مکاتبات"] = "مکاتبه", ["ضایعات"] = "ضایعه",
        ["معاملات"] = "معامله", ["نقاط"] = "نقطه", ["اعداد"] = "عدد", ["مقادیر"] = "مقدار",
    };

    public static string Singular(string w) => Plurals.GetValueOrDefault(w, w);

    /// <summary>What things are counted in: no amount of money.</summary>
    public static readonly HashSet<string> Counted = Set("روز ساعت هفته ماه سال دقیقه قسط نفر درصد عدد مورد بار فقره دستگاه متر کیلومتر امتیاز برگ جلد");

    public static readonly HashSet<string> Units = Set("روز روزه ساعت ساعته هفته ماه ماهه دقیقه سال ساله روزی");

    /// <summary>The first words of a label that is information («پیش‌نویس نامه» too).</summary>
    public static bool IsData(IReadOnlyList<string> words) => words.Count > 0 && (Data.Contains(words[0]) || Data.Contains(Singular(words[0])) || Data.Any(d => words[0] == d + "ها" || words[0] == d + "های") || words.Count > 1 && Paired(words[0], words[1]));

    /// <summary>Information named by two words, the first of which names none («پیش‌نویس»، «راه‌حل»، «حق بیمه»، «گروه شغلی»، «سال ساخت»).</summary>
    public static bool Paired(string first, string second) => (first, second) is ("پیش", "نویس" or "پرداخت" or "فاکتور" or "قسط" or "دریافت") or ("گردش", "حساب" or "مالی") or ("راه", "حل") or ("شیفت", "کاری") or ("جمع", "کل") or ("سرجمع", "کل") or ("جمع", "مبلغ" or "مبالغ" or "هزینه" or "هزینهها" or "هزینه‌ها" or "روزها" or "ساعات" or "امتیازات" or "امتیازها" or "نمرات") or ("مجموع", not ("" or "این"))
        || first == "حق" && second is "بیمه" or "ماموریت" or "عضویت" or "الزحمه" or "حضور" or "السعی" or "تالیف" or "مشاوره" or "داوری" or "مسکن" or "اولاد" or "کارشناسی" or "شارژ" or "الوکاله" or "ثبت"
        || first == "گروه" && Grouped.Contains(second) || first == "سال" && second is "ساخت" or "تولید" or "تولد" or "تاسیس" or "مالی" or "خرید" or "نصب";

    /// <summary>What a case is about: such a word after an unknown job title is what is worked on, not part of the title
    /// («کارشناس شعبه اطلاعات چک …»).</summary>
    public static readonly HashSet<string> Things = Set("درخواست فرم شکایت پرونده پیش گزارش اطلاعات فهرست تقاضا یافته تغییر چک دستور خبر قرارداد نامه سند پیشنهاد");

    /// <summary>The office somebody is of by their calling («بازرس» of «بازرسی»).</summary>
    public static string? Office(string calling) => calling switch
    {
        "بازرس" => "بازرسی", "حسابرس" => "حسابرسی", "حسابدار" => "حسابداری", "انباردار" => "انبار", "صندوقدار" => "صندوق", "بایگان" => "بایگانی", "نگهبان" => "نگهبانی", "کارپرداز" => "کارپردازی", "دبیر" => "دبیرخانه", _ => null,
    };

    /// <summary>Two ends of one thing, the kind said once for both («تاریخ شروع و پایان»، «ساعت ورود و خروج»).</summary>
    public static bool Pair(string first, string second) => first switch
    {
        "شروع" or "اغاز" or "ابتدا" or "ابتدای" => second is "پایان" or "خاتمه" or "اتمام" or "انتها" or "انتهای",
        "اولین" or "نخستین" => second == "اخرین",
        "اول" or "ابتدایی" => second is "اخر" or "انتهایی" or "دوم",
        // («رقم کنتور برق و گاز»)
        "برق" => second is "گاز" or "اب", "گاز" => second is "برق" or "اب", "اب" => second is "برق" or "گاز",
        "ورود" => second == "خروج",
        "خروج" => second is "ورود" or "بازگشت" or "برگشت",
        "رفت" or "اعزام" or "حرکت" => second is "برگشت" or "بازگشت" or "رسیدن" or "ورود",
        "تحویل" or "دریافت" => second is "برگشت" or "بازگشت" or "عودت" or "تحویل" or "پرداخت",
        "مبدا" => second == "مقصد",
        "قبلی" or "فعلی" or "قدیم" or "قدیمی" => second is "جدید" or "پیشنهادی" or "درخواستی",
        "صدور" => second is "انقضا" or "انقضای" or "اعتبار" or "سررسید",
        "تولد" => second is "وفات" or "فوت",
        "پدر" => second == "مادر",
        "قوت" => second == "ضعف",
        "مثبت" => second == "منفی",
        "خرید" => second == "فروش",
        "واریز" => second == "برداشت",
        "اولیه" => second == "نهایی",
        "حداقل" => second == "حداکثر",
        _ => false,
    };

    /// <summary>Papers people hand in: such a word after a title is what is handed in («کارشناس | گواهی پزشک را …»، «متصدی | کارت ملی را …»).</summary>
    public static bool Paper(string word, string next) => Papery.Contains(word) || word == "کارت" && next is "ملی" or "بانکی" or "شناسایی" or "ورود" or "پرسنلی" or "اعتباری" or "هدیه" or "سوخت" or "پایان" or "دانشجویی" or "دانشاموزی" or "اقامت" or "بازرگانی" or "عضویت" or "معافیت" or "گارانتی" or "بیمه" or "خدمت";

    /// <summary>What is given into a form as a paper: also what a title may go by («متصدی ضمانت‌نامه»), and what is written in two parts («بیمه‌نامه»).</summary>
    public static bool Handed(string word, string next) => Paper(word, next) || Letters.Contains(word) || next == "نامه" && Lettered.Contains(word);

    private static readonly HashSet<string> Letters = Set("بیمهنامه ضمانتنامه وصیتنامه اظهارنامه گواهینامه عقدنامه قولنامه مبایعهنامه اجارهنامه تفاهمنامه موافقتنامه دعوتنامه اقرارنامه کارنامه قباله بنچاق پروانه جواز سفته");
    private static readonly HashSet<string> Lettered = Set("معرفی وکالت رضایت بیمه ضمانت وصیت اظهار گواهی اجاره مبایعه تفاهم موافقت دعوت اقرار تعهد عقد قول توافق استشهاد");

    private static readonly HashSet<string> Papery = Set("گواهی شناسنامه گذرنامه پاسپورت اساسنامه فیش قبض مجوز حکم رزومه بارنامه وکالتنامه رضایتنامه معرفینامه تعهدنامه اگهی مدرک مدارک مستندات تصویر عکس اسکن کپی");

    /// <summary>What work is done on or with, handed over and made: never part of who does it («شعبه | کارت جدید صادر می‌کند»).</summary>
    public static readonly HashSet<string> Goods = Set("کارت کارتها دستگاه کالا حساب کلید وسیله وسایل تجهیزات خودرو دسته چک دستهچک رمز توکن پول وجه وام تسهیلات بلیت بسته مشتری مرسوله ضمانتنامه گواهی حواله رسید سفته دسترسی قطعه لوازم اقلام صندوق قبض اسکناس");

    /// <summary>Nouns that name a piece of information by themselves («نظر», «رأی», «تاریخ …»).</summary>
    public static readonly HashSet<string> Data = Set("""
        نظر نتیجه مبلغ تاریخ شماره علت دلیل توضیح توضیحات گزارش امتیاز رای وضعیت کد نام نشانی ادرس پیشنهاد براورد قیمت هزینه درصد نرخ میزان تعداد مدت شرح متن فایل
        تصویر عکس پیوست سقف نوع عنوان موضوع شناسه تلفن موبایل ایمیل زمان ساعت محل مقصد مبدا سمت صورتجلسه نمره رتبه سطح اولویت سابقه مشخصات فهرست لیست
        رقم ساعات مبالغ دلایل نظرات نتایج مقادیر اقدامات اصلاحیه
        اقدام برنامه لینک تصمیم مانده ریسک لاگ اسامی مستندات مدارک اندازه مدت سند حقوق پاسخ سریال ودیعه رزومه
        بودجه کیلومتر ارزش موجودی حوزه ظرفیت وزن ابعاد مساحت متراژ مقدار سهم طبقه فوریت شدت هدف مسیر پلاک مشخصات اجاره بها نسخه جواب اسم ماه وضعیت هویت ملاحظات قیمتها رسید موقعیت رمز بارنامه اظهارات نظرات شرایط پیوند امار ارقام مفاد خلاصه جزییات اظهارنظر جمع‌بندی دستور نقشه تاییدیه رسید فاکتور دلیل ساعت بازه حجم رنگ مدل درآمد معادل کارکرد درجه بهای بدهی طلب جریمه کارمزد سود دستمزد کسری مازاد اقساط قسط سررسید مالیات عوارض مدرک رشته شغل ملیت جنسیت تجهیزات قطعه وسیله تضمین وثیقه یافته توصیه نقاط مزایا کسورات خسارت وضع نسبت برند تیراژ متراژ سن تحصیلات تخصص کرایه حواله سنوات میانگین معدل پرسش‌های پرسش جنس محدوده نیازهای
        """);

    /// <summary>Words of a label that name nothing alone, left out when it is compared with the text.</summary>
    public static readonly HashSet<string> Filler = Set("""
        و از به با در را که این ان برای یا تا هر ها های خود مربوطه مربوط مورد نظر شده می است یک تر ترین نامه ی هم نیز بر اطلاعات فرم مرحله
        """);

    // ------------------------------------------------------------------ headings

    /// <summary>Headings of a paper under which nothing to do is said («هدف»، «دامنهٔ کاربرد»، «سوابق»).</summary>
    public static readonly string[][] Aside = Phrases("هدف", "اهداف", "هدف و دامنه", "مقصود", "مقدمه", "پیشگفتار", "دامنه", "دامنه کاربرد", "دامنه شمول", "دامنه اجرا", "حوزه شمول", "تعاریف", "تعاریف و اصطلاحات", "تعریف ها", "اصطلاحات", "مراجع", "منابع", "مستندات مرتبط",
        "سوابق", "پیوست ها", "پیوستها", "کلیات", "زمینه", "پیشینه", "نظارت", "ضمانت اجرا", "اعتبار", "تاریخ اجرا", "بازنگری", "توزیع نسخ", "گیرندگان", "حاضران", "حاضرین", "غایبان", "دستور جلسه", "مشکل", "مشکل فعلی", "وضعیت موجود", "وضع موجود", "وضعیت فعلی", "وضع فعلی", "چرا");

    /// <summary>Headings that only introduce what follows («شرح کار»، «مهلت‌ها»، «یادداشت‌ها»).</summary>
    public static readonly string[][] Heading = Phrases("شرح", "شرح کار", "شرح فرایند", "شرح روال", "شرح اقدامات", "شرح عملیات", "شرح مراحل", "روش کار", "روش انجام", "روش انجام کار", "روش اجرا", "نحوه انجام کار", "نحوه انجام", "نحوه اجرا", "مراحل", "مراحل کار", "مراحل انجام کار", "مراحل فرایند", "مراحل اجرا",
        "گردش کار", "ترتیب کار", "ترتیب انجام کار", "اقدامات", "اغاز کار", "شروع کار", "شروع", "اغاز", "جدول مسوولیت ها", "جدول مسوولیتها", "مسوولیت ها", "مسوولیتها", "جدول کارها", "یادداشت ها", "یادداشتها", "یادداشت", "نکات", "نکته", "نکته ها", "نکتهها", "توضیحات", "توضیح", "توضیح ها",
        "مهلت ها", "مهلتها", "زمان بندی", "زمانبندی", "زمان ها", "اطلاع رسانی", "اطلاعرسانی", "پایان کار", "خاتمه کار", "خاتمه", "ضوابط", "شرایط", "موارد خاص", "استثناها", "گردش", "فرم ها", "فرمها");

    // ------------------------------------------------------------------ labelled lines

    /// <summary>What a labelled line of a structured description gives («مسئول: رئیس شعبه»).</summary>
    public static readonly (string Kind, string[][] Words)[] Keys =
    [
        ("actor", Phrases("مسوول", "مسوول انجام", "مسوول مرحله", "مسوول این مرحله", "انجام دهنده", "مجری", "اقدام کننده", "تایید کننده", "تاییدکننده", "توسط", "نقش", "سمت", "شخص مسوول", "مسوولیت")),
        ("due", Phrases("مهلت", "مهلت انجام", "مهلت پاسخ", "زمان", "زمان انجام", "حداکثر زمان", "موعد", "sla", "مدت انجام")),
        ("fields", Phrases("فرم جداگانه", "فرم مرحله", "این اطلاعات", "به شرح زیر", "فرم", "فیلدها", "فیلد", "فیلد ها", "فیلدهای فرم", "فیلدهای مرحله", "فیلدهای این مرحله", "اطلاعات", "اطلاعات فرم", "اطلاعات لازم", "ورودی", "ورودی ها", "موارد", "اقلام", "اقلام اطلاعاتی", "فیلدهای لازم", "شامل", "اطلاعات ورودی")),
        ("reject", Phrases("در صورت رد", "رد", "در صورت عدم تایید", "اگر رد شد", "عدم تایید", "در صورت رد شدن", "نتیجه رد")),
        ("when", Phrases("شرط", "شرط انجام", "شرط ورود", "شرط اجرا")),
        ("notify", Phrases("اطلاع رسانی", "اعلان", "پیامک", "ایمیل")),
        ("escalation", Phrases("در صورت تاخیر", "تاخیر", "اگر دیر شد", "پس از مهلت")),
        ("name", Phrases("موضوع", "عنوان", "عنوان فرایند", "نام فرایند", "نام روال", "فرایند", "روال")),
        ("letter", Phrases("از", "به", "رونوشت", "حاضران", "حاضرین", "غایبان", "شرکت کنندگان", "تهیه کننده", "تصویب کننده", "ویرایش", "نسخه", "شماره نامه", "شماره سند", "شماره", "تاریخ", "پیوست", "گیرنده", "فرستنده", "هدف", "دامنه کاربرد", "دامنه")),
    ];
}
