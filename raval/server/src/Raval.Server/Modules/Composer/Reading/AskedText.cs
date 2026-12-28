using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Information that is told as a question or a clause (docs/spec/COMPOSER.md §2.1): «بنویسد مشکل چه بود و دستگاه چه ساعتی راه افتاد»، «می‌گوید چند نفرند و شهر محل خدمتش کجاست»، «بنویسد چه مبلغی را قبول دارد»،
/// «… و اینکه کم آورده یا زیاد را می‌نویسد»، «کاری که دارند». Each becomes the name of what is written down («مشکل، ساعت راه افتادن دستگاه را بنویسد»), so that no verb of it is taken for what somebody does. Information
/// somebody may not have («نام تحویلدار (اگر بداند)»، «عکس را هم اگر داشت بگذارد») may be left empty.
/// </summary>
internal static partial class AskedText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string May = @"(?:می[\s\u200c]?)?";

    /// <summary>Whoever writes, says or makes clear something, and what follows it.</summary>
    [GeneratedRegex(Begin + @"(?<v>(?:(?:باید|بایستی)\s+)?(?:ب?نویس(?:د|ند|ه|ن|م)|می[\s\u200c]?نویس(?:د|ند|ه|ن|م)|بگو(?:ید|یند|یم)|بگ(?:ه|ن|م)|می[\s\u200c]?گو(?:ید|یند|یم)|می[\s\u200c]?گ(?:ه|ن|م)|(?:مشخص|معلوم|تعیین|اعلام|ثبت|یادداشت)\s+" + May + @"ب?کن(?:د|ند|ه|ن|م)|تشخیص\s+(?:می[\s\u200c]?|ب)?ده(?:د|ند|م)?))\s+(?:که\s+)?(?<q>[^.؛\n]{3,260})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Telling();
    [GeneratedRegex(Begin + @"(?:چی|چیه|چیست|چه|چند|چندتا|چندتاست|چندتاس|چنده|چقدر|چقد|چقدره|کجا|کجاست|کجاس|کی|کیه|کیست|کدام|کدوم|چرا|چطور|چگونه|چشه|یا\s+(?:نه|خیر))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asks();
    [GeneratedRegex(@"\s*[،,]\s*(?:و\s+)?|\s+و\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Between();

    /// <summary>«مشکل چه بود»، «علت چیست».</summary>
    [GeneratedRegex(@"^(?<n>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,3}?)\s+(?:(?:چی|چیه|چیست|چه|کی|چقدر|چقد|چندتا)(?:\s+(?:بود|بوده|است|هست|بوده\s+است|شد|شده|شده\s+است|می[\s\u200c]?شود|می[\s\u200c]?شه))?|چقدره|چندتاست|چندتاس|چنده|کیه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhatIs();
    /// <summary>«دستگاه چه ساعتی راه افتاد»، «چه تاریخی به کارکنانش گفته است».</summary>
    [GeneratedRegex(@"^(?:(?<n>(?!(?:از|در|تا|برای|به)\s)[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,2}?)\s+)?(?:از\s+|در\s+|تا\s+|برای\s+)?چه\s+(?<t>ساعت|تاریخ|روز|زمان|وقت)ی?\s+(?<v>[^،,]{2,60})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhenIs();
    [GeneratedRegex(@"^(?:چه\s+(?:کار(?:ی|هایی)?\s+)?(?:کرده|کرد|انجام\s+داد(?:ه)?)(?:\s+است|\s+اند)?|چی?کار\s+کرد(?:ه)?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhatDone();
    [GeneratedRegex(@"^(?:چشه|چش\s?شده|چی\s?شده|چه\s+شده(?:\s+است)?|چه\s+(?:مشکلی|ایرادی|خرابی[\s\u200c]?ای|اتفاقی)\s+(?:دارد|داره|افتاده|پیش\s+آمده)(?:\s+است)?|(?:مشکل|ایراد|خرابی)(?:ش|شان|ش\s?ان)?\s+(?:چیه|چیست|چه\s+(?:است|بوده?)))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Matter();
    /// <summary>«چه مبلغی را قبول دارد»، «چه چیزهایی پس گرفته».</summary>
    [GeneratedRegex(@"^چه\s+(?<n>[\p{L}]{2,}?)(?:[\u200c\s]?ها(?:یی|ئی)|ی)?\s+(?:(?:را|رو)\s+)?(?<v>[^،,]{2,50})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhatOf();
    /// <summary>«شهر محل خدمتش کجاست».</summary>
    [GeneratedRegex(@"^(?<n>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,3}?)\s+(?:کجاست|کجاس|کجا\s+(?:است|هست|بوده?))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhereIs();
    /// <summary>«معرفی‌نامه برای کجاست».</summary>
    [GeneratedRegex(@"^(?<n>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,2}?)\s+(?:برای|به)\s+(?:کجاست|کجاس|کجا(?:\s+(?:است|هست|می[\s\u200c]?رود))?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhereFor();
    /// <summary>«چه کسی باید جبران کند».</summary>
    [GeneratedRegex(@"^(?:کی|چه\s+کسی|کدوم[\s\u200c]?شون)\s+باید\s+(?<w>[^،,]{2,30}?)\s+(?:کند|کنه|بدهد|بده|شود|بشه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhoMust();
    /// <summary>«خانه شخصی دارد یا نه».</summary>
    [GeneratedRegex(@"^(?:آیا\s+|ایا\s+)?(?<x>[^،,]{3,70}?)\s+(?<v>دارد|داره|دارند|هست|است|بوده|شده|کرده|داده|گرفته|می[\s\u200c]?خواهد|می[\s\u200c]?خواد)\s+یا\s+(?:نه|خیر)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex YesOrNo();
    /// <summary>«بینشان رایانه یا هارد هست یا نه».</summary>
    [GeneratedRegex(@"^(?:آیا\s+|ایا\s+)?(?:(?:بین|میان|توی|داخل|در)[\s\u200c]?(?:شان|شون|ش|\s+(?:آن|این|اون)[\s\u200c]?ها|\s+(?:وسایل|مدارک|اقلام|پرونده))\s+)(?<x>[^،,]{3,90}?)\s+(?:هست|وجود\s+دارد|پیدا\s+می[\s\u200c]?شود)\s+یا\s+(?:نه|خیر)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AnyThere();
    [GeneratedRegex(@"\s+یا\s+(?:هر\s+)?چیز(?:ی|\s+دیگری)?\s+که\s+.+$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OrTheLike();
    /// <summary>«کم آورده یا زیاد»، «کامل است یا ناقص»، «یکجا بدهد یا قسطی».</summary>
    [GeneratedRegex(@"^(?<p>برای\s+|با\s+|از\s+)?(?<a>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,2}?)\s+(?<v>است|هست|بوده|بود|باشد|باشه|آورده|اورده|آمده|اومده|شده|بدهد|بده|پرداخت\s+کند|بپردازد)\s+یا\s+(?<b>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?)(?:\s+یا\s+(?<c>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?))?(?:\s+(?:است|هست|باشد))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Either();

    /// <summary>«اینکه کم آورده یا زیاد»، «اینکه دسته‌چک قبلی را پس داده یا نه», among what is written down.</summary>
    [GeneratedRegex(Begin + @"این[\s\u200c]?که\s+(?<q>[^،,.؛\n()]{3,70}?\s(?:یا)\s+(?:نه|خیر|[\p{L}\u200c]+))(?=\s*(?:[،,]|$)|\s+(?:و|را|رو)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whether();
    [GeneratedRegex(@"\s+یا\s+(?:نه|خیر)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OrNo();
    [GeneratedRegex(@"^(?<x>[^،,]{2,40}?)\s+(?:را|رو)\s+(?<v>[^،,]{2,30}?)(?:\s+(?:است|باشد|باشه))?\s+یا\s+(?:نه|خیر)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Handed();
    /// <summary>«حدس خودش که کجا اشتباه شده»: his guess.</summary>
    [GeneratedRegex(Begin + @"(?<n>حدس|نظر|توضیح|پیشنهاد|برآورد|علت|دلیل)(?:\s+(?:خودش|خود|خودشان))?\s+که\s+(?:کجا|چرا|چه|چی|چطور|کی|چقدر)\s+[^،,.؛\n()]{2,40}?(?=\s*(?:[،,]|$)|\s+(?:و|را|رو)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Guess();
    /// <summary>«کاری که دارند»، «آخرین روزی که سر کار می‌آید», among other information.</summary>
    [GeneratedRegex(@"(?<=[(،,:]\s*|\sو\s|\sبا\s)(?<n>(?:(?:آخرین|اخرین|اولین|تنها)\s)?[\p{L}]{2,}?)(?:\u200cای|ی)\s+که\s+(?<v>[^،,()؛.\n]{0,40}?)(?<e>" + May + @"(?:دارد|دارند|داره|دارن|آید|اید|آیند|ایند|اد|کند|کنند|رود|روند|خواهد|خواهند|شود|دهد|گیرد|است|هست|بوده|گرفته|داده|کرده))(?=\s*[،,)]|\s+و\s|\s+(?:را|رو)\s|\s+(?:ب?فرست|ارسال|ثبت|وارد|می|پر|تکمیل|درج|اعلام))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Relative();

    /// <summary>«نام تحویلدار (اگر بداند)»، «شماره بخشنامه قبلی (اگر قرار است لغو شود)»: whether there is one, or it is known.</summary>
    [GeneratedRegex(@"\s*\(\s*(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]?که|در\s+صورت)\s+(?:(?:او|مشتری|متقاضی)\s+)?(?:بداند|می[\s\u200c]?داند|می[\s\u200c]?دانست|بدونه|می[\s\u200c]?دونه|داشت|دارد|داره|داشته\s+باش(?:د|ه)|بود|باشد|باشه|لازم\s+(?:بود|باشد|باشه|شد)|وجود\s+(?:داشت|دارد|داشته\s+باش(?:د|ه))|وجود|موجود\s+(?:بود|باشد)|قرار\s+است[^()\n0-9۰-۹]{0,40}|نیاز(?:\s+(?:بود|باشد|شد))?)\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IfKnown();
    /// <summary>«نوع مرخصی، تاریخ شروع، گواهی پزشک فقط برای مرخصی استعلاجی»: the one case it is asked in, said right after it.</summary>
    [GeneratedRegex(@"(?<=[،,(:]\s?|\sو\s)(?<f>[^\s،,؛;.()\n:][^،,؛;.()\n:]{1,50}?)\s{1,3}(?<c>(?:فقط|تنها|صرفاً?)\s{1,3}(?:برای|در\s{1,3}صورت|در\s{1,3}مورد|وقتی|اگر|ویژه|مخصوص)\s{1,3}[^\s،,؛;.()\n:][^،,؛;.()\n:]{1,60}?)(?=\s{0,3}[،,)]|\s{1,3}(?:را|رو)\s|\s{1,3}و\s[^،,؛;.()\n:]{2,60}?\s(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneCase();
    /// <summary>«… شماره گذرنامه (در صورت خارجی بودن) …»، «(فقط اگر خارجی باشد)».</summary>
    [GeneratedRegex(@"(?<=[،,(:]\s?|\sو\s)(?<f>[^\s،,؛;.()\n:][^،,؛;.()\n:]{1,50}?)\s{0,3}\(\s{0,3}(?:(?:فقط|تنها|صرفاً?)\s{1,3})?(?:در\s{1,3}صورتی\s{1,3}که|در\s{1,3}صورت|اگر|اگه|وقتی|چنانچه)\s{1,3}(?!(?:نیاز|لزوم|وجود|تمایل|امکان|داشتن|نداشتن|موجود|رد|تأیید|تایید|ثبت|تغییر)(?!\p{L}))(?<x>[^\s()\n؛.،,][^()\n؛.،,]{1,50}?)(?:\s{1,3}(?:بودن|باشد|باشه|بود|است|هست))?\s{0,3}\)(?=\s{0,3}[،,)]|\s{1,3}(?:و|را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InCase();
    /// <summary>A name of information, by its first word or by the paper it is.</summary>
    private static bool Told1(string said) => ComposerText.Words(said).Select(Lexicon.Read).ToArray() is { Length: > 0 and <= 6 } f && (Lexicon.IsData(f) || Lexicon.Handed(f[0], f.Length > 1 ? f[1] : "") || LabelTypes.Of(said) is not null);
    /// <summary>«شماره حساب اگر در نامه آمده باشد» in a list.</summary>
    [GeneratedRegex(@"(?<=[،,]\s*|\sو\s|\sبا\s)(?<f>[^\s،,()؛.\n][^،,()؛.\n]{1,38}?)\s+(?:اگر|اگه)\s+(?<c>[^،,()؛.\n]{0,46}?\s?(?:بداند|بدونه|داشت|داشته\s+باش(?:د|ه)|آمده\s+باش(?:د|ه)|امده\s+باشد|ذکر\s+شده\s+باش(?:د|ه)|موجود\s+(?:بود|باشد)|وجود\s+داشت(?:ه\s+باشد)?))(?=\s*[،,]|\s+و\s|\s+(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IfThere();
    /// <summary>«عکس صفحه را هم اگر داشت بگذارد».</summary>
    [GeneratedRegex(@"(?<f>[^\s،,()؛.\n][^،,()؛.\n]{1,38}?)\s+(?<ra>را|رو)\s+(?<h>هم\s+)?(?:اگر|اگه)\s+(?:داشت|داشته\s+باش(?:د|ه)|بود|موجود\s+بود|لازم\s+(?:بود|شد)|می[\s\u200c]?دانست|بداند|خواست)\s+(?<v>(?:" + May + @"|ب)?(?:گذار(?:د|ند)|ذار(?:ه|ن)|نویس(?:د|ه|ند)|زن(?:د|ه)|فرست(?:د|ه)|ده(?:د)?)|(?:پیوست|ثبت|وارد|ضمیمه|بارگذاری)\s+" + May + @"ب?کن(?:د|ه|ند))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IfHas();

    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?:(?:و|ضمنا|ضمناً|راستی|در\s+ضمن)\s*[،,]?\s+)?فرم\s+(?:اول|اولیه|درخواست|ثبت\s+درخواست|تقاضا|ابتدایی)\s+(?:هم\s+)?(?:(?:این|اینا)(?:[\s\u200c]?ها)?\s+(?:را|رو)\s+|این\s+(?:موارد|اطلاعات|فیلدها)\s+(?:را|رو)\s+)?(?:لازم\s+(?:دارد|داره)|می[\s\u200c]?خوا(?:هد|د)|نیاز\s+(?:دارد|داره)|دارد|داره|داشته\s+باش(?:د|ه))\s*:\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FirstForm();
    [GeneratedRegex(Begin + @"فرم\s+(?:دوم|سوم|بعدی|شماره)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Second();
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?:و\s+)?در\s+(?:تقاضا|درخواست|فرم\s+(?:درخواست|تقاضا))(?:[\s\u200c]?نامه)?\s+(?:باید\s+|بایستی\s+|می[\s\u200c]?بایست\s+)?(?<f>[^.\n]{4,240}?)\s+(?:نوشته|درج|ذکر|وارد|ثبت|قید|آورده)\s+(?:شود|شوند|گردد|بشه|می[\s\u200c]?شود)(?=\s*[.\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InRequest();

    /// <summary>«شماره و تاریخ صورت‌جلسه هم می‌زند»: with no «را» between.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.\n؛،,]|" + Begin + @"(?:و|که))\s*)(?<f>(?:شماره|تاریخ|کد|مبلغ|سریال|ساعت|تعداد|نام|علت|دلیل|نظر|توضیح|سند)" + End + @"(?!\s+(?:را|رو)\s)(?:\s+(?!(?:را|رو|که|به|از|در|هم|نیز)" + End + @")[\p{L}\u200c]+){0,5}?)\s+(?:(?<h>هم|نیز)\s+)?(?<v>(?:می[\s\u200c]?|ب)(?:زن(?:د|ه|ند)|نویس(?:د|ه|ند)|گذار(?:د|ند)|ذار(?:ه|ن)))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Without();
    [GeneratedRegex(@"\s(?:را|رو|با|شامل)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Told0();
    /// <summary>«… منتقل می‌کند و | شماره سند می‌زند»: what was before is done.</summary>
    [GeneratedRegex(@"(?:(?:می[\s\u200c]?|ب)\p{L}+|کند|کنند|شود)\s+و\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Went();
    /// <summary>«فیشش را می‌گذارد»، «واریز می‌کنه و فیشش رو می‌ذاره»: the paper is attached.</summary>
    [GeneratedRegex(@"(?<w>(?:واریز|پرداخت)\s+(?:می[\s\u200c]?|ب)?کن(?:د|ه|ند)\s+و\s+)?(?<=" + Begin + @"(?:و\s+)?)(?:(?<p>فیش|رسید|تصویر|فاکتور|گواهی|اسکن|حکم|نسخه|برگه|صورتجلسه|صورت\u200cجلسه|نامه)(?:[\s\u200c]?(?:ش|اش|شان|شون))\s+(?:را|رو)|(?<p>گزارش)(?:[\s\u200c]?(?:ش|شان|شون))?(?:\s+(?:را|رو))?)\s+(?<h>هم\s+)?(?<v>می[\s\u200c]?|ب)(?:گذار|ذار)(?<e>د|ه|ند|ن)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Puts();
    /// <summary>«دوباره می‌شمارد و عدد خودش را می‌زند»: what he counted.</summary>
    [GeneratedRegex(@"(?<c>(?:می[\s\u200c]?شمار(?:د|ه)|می[\s\u200c]?شمر(?:د|ه)|شمارش\s+می[\s\u200c]?کن(?:د|ه))\s+و\s+)(?:عدد|مبلغ|رقم|نتیجه)(?:\s?(?:ی|ٔ))?(?:\s+(?:خودش|خود)|[\s\u200c]?(?:اش|ش))\s+(?:را|رو)\s+(?:هم\s+)?(?:می[\s\u200c]?|ب)?(?:زن|نویس|ثبت\s+(?:می[\s\u200c]?)?کن)(?<e>د|ه|ند)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Counts();
    /// <summary>«می‌برد به حساب فزونی صندوق»: moved there.</summary>
    [GeneratedRegex(@"(?:(?:آن|ان|اون|مبلغ)\s+(?:را|رو)\s+)?می[\s\u200c]?بر(?<e>د|ه)(?:[\s\u200c]?(?:ش|شون|شان))?\s+به\s+(?<h>حساب\s+[^.\n،,]{2,40}?)(?=\s*(?:[.\n،,]|$)|\s+و\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MovesTo();

    /// <summary>«تشخیص بدهد که با بدرفتاری طرف هستیم، با اشتباه در تراکنش، یا خدای نکرده با سوءاستفاده مالی»: which of them it is.</summary>
    [GeneratedRegex(Begin + @"تشخیص\s+(?<v>ب|می[\s\u200c]?)?ده(?<e>د|ند|ه|م)?\s+(?:که\s+)?(?<l>[^.؛\n:()]{4,80}?(?:\s*[،,]\s*[^.؛\n:(),،]{3,60}?){0,4}\s*[،,]?\s+یا\s+[^.؛\n:(),،]{3,60}?)(?=\s*(?:[.؛\n]|$)|\s*[،,]\s*(?:و|بعد|سپس)\s|\s+و\s+(?:می|ب|بعد|سپس))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Diagnoses();
    [GeneratedRegex(@"\s*[،,]\s*(?:یا\s+)?|\s+یا\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Ors();
    [GeneratedRegex(@"^(?:(?:این\s+)?(?:خدای\s+نکرده|خدایی\s+نکرده|احتمالا|احتمالاً|شاید|مثلا|مثلاً|واقعا|واقعاً|فقط|صرفا|صرفاً)\s+|با\s+(?:یک\s+|یه\s+)?|موضوع\s+(?=\p{L}+\s+(?:است|باشد)))+|(?<!\s)\s{1,3}(?:(?:طرف|روبه[\s\u200c]?رو|مواجه|سر[\s\u200c]?و[\s\u200c]?کار)\s{1,3})?(?:هستیم|هستید|است|هست|ایم|دارند|داریم|بوده(?:\s+است)?|باشد|باشه|بود)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Around();
    /// <summary>What such a finding is of.</summary>
    [GeneratedRegex(Begin + @"(?<w>شکایت|خرابی|مشکل|ایراد|نقص|حادثه|خطا|تخلف|مغایرت|درخواست|موضوع)(?:ات|ها)?" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FoundOf();

    /// <summary>«رضایتش را از یک تا پنج می‌پرسد و ثبت می‌کند»: a mark.</summary>
    [GeneratedRegex(@"(?<f>رضایت|امتیاز|نمره|کیفیت|نظر|عملکرد)(?<o>\s+[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?)??(?:[\s\u200c]?(?:اش|ش|شان))?\s+(?:را|رو)\s+(?:با\s+(?:عدد|نمره)\s+)?(?:از|بین)\s+(?<a>" + Small + @")\s+(?:تا|و)\s+(?<b>" + Small + @")\s+(?:می[\s\u200c]?پرس(?:د|ه)|بپرس(?:د|ه))(?:\s+و\s+(?:ثبت|یادداشت|وارد)\s+(?:می[\s\u200c]?|ب)?کن(?:د|ه)|\s+و\s+(?:می[\s\u200c]?|ب)نویس(?:د|ه))?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Marks();
    private const string Small = @"(?:[0-9۰-۹]{1,3}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|صد)";

    /// <summary>«می‌رود بازرسی و آن‌ها ده روز وقت دارند گزارش را پیوست کنند»، «می‌رود روی میز مدیر امور مشتریان که خودش تصمیم نهایی را بگیرد»: to them.</summary>
    [GeneratedRegex(Begin + @"(?<d>(?:مستقیم(?:ا|اً)?|بعد|سپس|یک[\s\u200c]?راست)\s+)?می[\s\u200c]?ر(?:ود|ه)\s+(?:روی\s+میز|پیش|سراغ|نزد|دست|به\s+دست|زیر\s+دست|برای|به)?\s*(?<w>(?:بازرسی|حراست|حسابداری|خزانه|بایگانی|دبیرخانه|کارگزینی|تدارکات|(?:مدیر|رئیس|معاون|کارشناس|مسئول|سرپرست|اداره|واحد|کمیته|کمیسیون|دایره|مرکز)" + End + @"(?:\s+(?!(?:که|تا|و|را|رو)" + End + @")[\p{L}\u200c]+){0,4}?))\s+(?:و\s+(?:آن[\s\u200c]?ها|اون[\s\u200c]?ها|اونا|او|ایشان)\s+(?<t>[^.؛\n،,]{2,20}?(?:روز|ساعت|هفته|ماه)(?:\s+کاری)?)\s+(?:وقت|فرصت|مهلت)\s+(?:دارند|دارد|دارن|داره)\s+(?:که\s+|تا\s+)?|(?:که|تا)\s+(?:خودش\s+|خودشان\s+)?)(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnTheDesk();

    /// <summary>«از سه به بالا پرونده بسته می‌شود، کمتر از سه …»: of the mark just told of.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?:(?:از\s+)?(?<a>" + Small + @")\s+(?:به\s+)?(?<u>بالا|پایین)|(?<l>کمتر|بیشتر)\s+از\s+(?<a>" + Small + @"))\s+(?:هم\s+)?(?<x>[^.؛\n]{4,160}?)(?:\s*[،,]\s*(?:و\s+|ولی\s+|اما\s+)?(?:(?<l2>کمتر|بیشتر)\s+از\s+(?<a2>" + Small + @")|(?:از\s+)?(?<a2>" + Small + @")\s+(?:به\s+)?(?<u2>بالا|پایین))\s+(?<y>[^.؛\n]{4,200}))?(?=\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ByMark();
    [GeneratedRegex(Begin + @"(?<f>(?:رضایت|امتیاز|نمره|کیفیت|نظر|عملکرد)(?:\s+[\p{L}\u200c]+){0,3}?)\s*\(\s*[0-9۰-۹\p{L}]+\s+تا\s+[0-9۰-۹\p{L}]+\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Marked();

    /// <summary>«نتیجه را هم به تحویلدار بگید هم به رئیس صندوق»، «آخرش به کارمند بگویید»: they are told.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.\n؛])\s*)(?<l>(?:(?:آخرش|آخر\s+سر|در\s+(?:پایان|نهایت|آخر)|بعدش|بعد|سپس)\s*[،,]?\s+)?)(?:(?<x>نتیجه|موضوع|پاسخ|جواب|این)\s+(?:(?:را|رو)\s+)?)?(?:هم\s+)?به\s+(?<a>[^.\n،,]{2,40}?)\s+(?:هم\s+)?(?:بگ(?:ید|ویید|وئید|ین)|(?:خبر|اطلاع)\s+(?:بدهید|بدید|بدین|دهید))(?:\s*[،,]?\s*(?:و\s+)?(?:هم\s+)?به\s+(?<b>[^.\n،,]{2,40}?)(?:\s+هم)?)?(?=\s*(?:[.\n؛]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Tell();

    /// <summary>«سند اصلاحی می‌زند»، «سند خروج را بزند»: it is made out.</summary>
    [GeneratedRegex(Begin + @"(?<!(?:شماره|تاریخ|کد|مبلغ|تصویر|فایل|نوع|عکس|اسکن)\s)(?<s>سند(?:\s+(?!(?:را|رو|به|از|با|در|و|هم)" + End + @")[\p{L}\u200c]+){0,2}?)\s+(?:(?:را|رو)\s+)?(?<h>هم\s+)?(?<v>می[\s\u200c]?|ب)زن(?<e>د|ند|ه|ن)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Voucher();

    /// <summary>«وسایل سر جایشان می‌مانند»: nothing is done with them.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.\n؛،,:]|" + Begin + @"(?:کرد|نکرد|کردند|شد|نشد|بود|نبود|داد|نداد|باشد|نباشد|شود|نشود|کند|نکند))\s*)(?:(?!(?:اگر|اگه|و|که|چنانچه|در)" + End + @")[\p{L}\u200c]+\s+){1,3}?(?:(?:هم|همان[\s\u200c]?جا)\s+)?(?:سر\s+جا(?:ی\s+(?:خود(?:ش|شان|شون)?)|یش(?:ان)?|ش(?:ان|ون)?|شون)|همان[\s\u200c]?جا)\s+(?:می[\s\u200c]?|ب)?مان(?:د|ند|ه|ن)(?<m>\s+و\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Stay();

    /// <summary>The text with what is asked said as the name of it; the same text where nothing is told that way.</summary>
    /// <param name="whole">The description with what <see cref="TodayText"/> took from it: what a finding is of may be told there.</param>
    public static string Rewrite(string text, string? whole = null, List<string>? notes = null)
    {
        // («مدیرعامل فقط برای مبالغ بالای … تأیید می‌کند»: whose work is no information)
        text = OneCase().Replace(text, m => Told1(m.Groups["f"].Value) && !ComposerText.Words(m.Groups["c"].Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Approve.Contains(w)) ? $"{m.Groups["f"].Value} ({m.Groups["c"].Value})" : m.Value);
        text = Secret().Replace(text, m =>
        {
            notes?.Add($"شرح می‌گوید «{m.Groups["s"].Value.Trim()}»؛ این در طرح جایی ندارد. در تنظیمات فرایند ببینید چه کسانی پرونده را می‌بینند.");
            return m.Groups["e"].Success ? " " : "";
        });
        text = Puts().Replace(text, m => $"{m.Groups["w"].Value}{m.Groups["p"].Value}{(m.Groups["w"].Success && m.Groups["p"].Value is "فیش" or "رسید" ? " واریز" : "")} را {m.Groups["h"].Value}پیوست {(m.Groups["v"].Value == "ب" ? "" : "می‌")}کن{m.Groups["e"].Value}");
        text = Counts().Replace(text, m => $"{m.Groups["c"].Value}نتیجه شمارش را ثبت می‌کن{m.Groups["e"].Value}");
        text = MovesTo().Replace(text, m => $"آن را به {m.Groups["h"].Value} منتقل می‌کن{m.Groups["e"].Value}");
        text = Tell().Replace(text, m => $"{m.Groups["l"].Value}{(m.Groups["x"].Success ? "نتیجه " : "")}به {m.Groups["a"].Value}{(m.Groups["b"].Success ? " و " + m.Groups["b"].Value : "")} اطلاع داده می‌شود");
        // («علتش را با تاریخ و ساعت ورود بنویسد»: with what was said before it)
        // («شماره رهگیریشو می‌زنه»: «را» is in the word)
        text = Without().Replace(text, m => m.Groups["f"].Value.EndsWith('و') || !m.Groups["h"].Success && Told0().IsMatch(text[(text.LastIndexOfAny(['.', '\n', '؛', '،', ','], Math.Max(0, m.Index - 1)) + 1)..m.Index]) && !Went().IsMatch(text[..m.Index]) ? m.Value : $"{m.Groups["f"].Value} را {(m.Groups["h"].Success ? m.Groups["h"].Value + " " : "")}{(m.Groups["v"].Value is var v && v.Contains("زن", StringComparison.Ordinal) ? v.StartsWith('ب') ? "ثبت کند" : "ثبت می‌کند" : v)}");
        text = Stay().Replace(text, "پرونده بسته می‌شود${m}");
        text = Diagnoses().Replace(text, m =>
        {
            var ways = Ors().Split(m.Groups["l"].Value).Select(x => Around().Replace(Around().Replace(x.Trim(), ""), "").Trim()).ToList();
            if (ways.Count < 2 || ways.Any(w => w.Length < 2 || ComposerText.Words(w).Length > 5 || ComposerText.Words(w).Select(Lexicon.Read).Any(x => Lexicon.Finite.Contains(x) || x is "نه" or "خیر"))) return m.Value;
            var of = FoundOf().Matches(text[..m.Index]).LastOrDefault()?.Groups["w"].Value ?? (whole is null ? null : FoundOf().Match(whole) is { Success: true } there ? there.Groups["w"].Value : null) ?? "موضوع";
            return $"نوع {of} ({string.Join("، ", ways)}) را مشخص {(m.Groups["v"].Value == "ب" ? "" : "می‌")}کن{(m.Groups["e"].Value is { Length: > 0 } e ? e : "د")}";
        });
        text = Marks().Replace(text, m => $"{m.Groups["f"].Value}{m.Groups["o"].Value} ({Digits(m.Groups["a"].Value)} تا {Digits(m.Groups["b"].Value)}) را ثبت می‌کند");
        text = OnTheDesk().Replace(text, m => $"{m.Groups["d"].Value}به {m.Groups["w"].Value} می‌رود تا {(m.Groups["t"].Success ? "ظرف " + m.Groups["t"].Value + " " : "")}");
        text = ByMark().Replace(text, m =>
        {
            if (Marked().Matches(text[..m.Index]).LastOrDefault() is not { } mark) return m.Value;
            string Case(string a, string l, string u, string does) => $"اگر {mark.Groups["f"].Value} {(u == "بالا" ? $"حداقل {a}" : u == "پایین" ? $"حداکثر {a}" : $"{l} از {a}")} باشد، {does.Trim()}";
            var first = Case(m.Groups["a"].Value, m.Groups["l"].Value, m.Groups["u"].Value, m.Groups["x"].Value);
            return m.Groups["y"].Success ? $"{first}. {Case(m.Groups["a2"].Value, m.Groups["l2"].Value, m.Groups["u2"].Value, m.Groups["y"].Value)}" : first;
        });
        text = ListsThem().Replace(text, m => $"فهرست {m.Groups["n"].Value} را ثبت {m.Groups["v"].Value}");
        text = Voucher().Replace(text, m => $"{m.Groups["s"].Value} را {m.Groups["h"].Value}صادر {(m.Groups["v"].Value == "ب" ? "" : "می‌")}کن{m.Groups["e"].Value}");
        // what may be left empty
        text = IfKnown().Replace(text, " (اختیاری)");
        text = IfThere().Replace(text, m => ComposerText.Words(m.Groups["f"].Value).Select(Lexicon.Read).ToArray() is [var first, ..] f && Lexicon.Data.Contains(first) && !f.Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) ? $"{m.Groups["f"].Value} (اختیاری)" : m.Value);
        text = IfHas().Replace(text, "${f} (اختیاری) ${ra} ${h}${v}");
        // («شماره گذرنامه (در صورت خارجی بودن)»، «(فقط اگر خارجی باشد)»: the case it is asked in, with no verb between what is written down)
        text = InCase().Replace(text, m => Told1(m.Groups["f"].Value) ? $"{m.Groups["f"].Value} (فقط برای {m.Groups["x"].Value})" : m.Value);
        // «فرم اول این‌ها را لازم دارد: …»، «در تقاضا شماره پرونده و سال سند نوشته شود»: of the form it begins with, wherever that is told
        if (!Second().IsMatch(text)) text = FirstForm().Replace(text, "فرم شروع این فیلدها را داشته باشد: ");
        text = InRequest().Replace(text, m => m.Index == 0 || !text[..m.Index].Contains('.') ? m.Value : $"فرم شروع این فیلدها را داشته باشد: {m.Groups["f"].Value}");
        // clauses among what is written down
        text = Whether().Replace(text, m =>
        {
            var said = m.Groups["q"].Value;
            if (!OrNo().IsMatch(said)) return Label(said) ?? m.Value;
            // («اینکه دسته‌چک قبلی را پس داده یا نه»: «پس دادن دسته‌چک قبلی»; without «را» it is read as it stands)
            return Handed().Match(said) is { Success: true } handed && Deed(handed.Groups["v"].Value) is { Length: > 2 } deed && deed != handed.Groups["v"].Value ? $"{deed} {handed.Groups["x"].Value} (بله/خیر)" : m.Value;
        });
        text = Guess().Replace(text, "${n}");
        // (not «با فرمی که مبلغ و علت دارد»، «واحدی که نیرو می‌خواهد»، «کارمندی که …»)
        text = Relative().Replace(text, m => ComposerText.Norm(m.Groups["n"].Value) is var n0 && (n0 is "فرم" or "برگه" or "سند" or "فرد" or "شخص" or "کس" or "واحد" or "شعبه" or "اداره" or "گروه" or "حساب" or "وقت" or "زمان" or "موقع" or "صورت" || Lexicon.People(n0) || Lexicon.Jobs.Contains(n0)) || m.Groups["v"].Value.Contains(" و ", StringComparison.Ordinal) ? m.Value : m.Groups["v"].Value.Trim() is { Length: > 0 } more ? $"{m.Groups["n"].Value} {more}" : ComposerText.Norm(m.Groups["n"].Value) == "کار" ? "شرح کار" : m.Groups["n"].Value);
        // «بنویسد چه کرده و …»
        var known = IAm().IsMatch(text);
        // («برای همه‌شان نام و کد ملی را می‌نویسد»: of whom says nothing of what is written)
        return OfWhom().Replace(Told(text), m => ComposerText.Words(m.Groups["f"].Value).Select(Lexicon.Read).ToArray() is { Length: > 0 } f && (Lexicon.IsData(f) || Lexicon.Paper(f[0], f.Length > 1 ? f[1] : "")) ? "" : m.Value);
        string Told(string text) => Telling().Replace(text, m =>
        {
            var (verb, said) = (m.Groups["v"].Value, m.Groups["q"].Value);
            var first = Between().Split(said)[0].Trim();
            // («… را ثبت می‌کند و از او می‌پرسد …»، «فهرست وسایل را می‌نویسد که چه چیزهایی دستش بوده»: it has what it writes; whoever writes of themselves: SpokenText, unless the text says who that is)
            if (said.StartsWith("و ", StringComparison.Ordinal) || Object().IsMatch(text[..m.Index]) || !known && Mine().IsMatch(verb)) return On();
            // («مشخص می‌کند موجود است یا نه» alone is read by the rules after this)
            if (!Question().IsMatch(first) && !AnyThere().IsMatch(first) && !WantsOne().IsMatch(first) && !(Writes().IsMatch(verb) && Either().Match(first) is { Success: true } or && or.Groups["b"].Value is not ("نه" or "خیر"))) return On();
            var (at, labels) = (0, new List<string>());
            while (at < said.Length)
            {
                var next = Between().Match(said, at) is { Success: true } b ? b : null;
                var part = said[at..(next?.Index ?? said.Length)].Trim();
                if (part.Contains('(') || Label(part) is not { } label) break;
                labels.Add(label);
                at = next is null ? said.Length : next.Index + next.Length;
            }
            if (labels.Count == 0) return On();
            var rest = said[at..].Trim();
            // («معلوم می‌کند» is «مشخص می‌کند», and what somebody says of it «می‌نویسد», to the rules after this)
            return $"{string.Join("، ", labels)} را {Say().Replace(Patterns.Replace(verb, @"معلوم(?=\s)", "مشخص"), m => $"{m.Groups["p"].Value}نویس{m.Groups["e"].Value switch { "وید" => "د", "ویند" => "ند", "ویم" => "یم", var e => e }}")}{(rest.Length > 0 ? "، " + rest : "")}";
            // («ارزش را می‌نویسد و معلوم می‌کند بینشان رایانه هست یا نه»: the second of them too)
            string On() => m.Value[..^said.Length] + Told(said);
        });
    }

    /// <summary>«برای همه‌شان نام …»، «برای هر سه نوع شماره سند …»، «از همه مشتریان نام …», before what is written down (not «برای هر کالا نام و تعداد», which are the lines of a table).</summary>
    [GeneratedRegex(Begin + @"(?:برای|واسه|از)\s+(?:هم(?:ه|گی)(?:[\u200c\s]?(?:شان|شون)|(?:[\u200cٔ]?ی)?\s+(?:آن|این|اون|ان)[\u200c\s]?ها|(?:[\u200cٔ]?ی)?\s+(?:مشتری(?:ان|\u200c?ها)|متقاضی(?:ان|\u200c?ها)|کارکنان|کارمندان|موارد|حالت\u200c?ها|نوع\u200c?ها|انواع))?|هر\s+(?:دو|سه|چهار|پنج)(?:[\s\u200c]?تا)?(?:\s+(?:نوع|حالت|دسته|گروه|مورد|صورت|جور))?(?:[\u200c]?(?:شان|شون))?|(?:آن|ان|این|او|اون)(?:[\s\u200c]?ها)?)\s+(?=(?<f>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?)(?:\s*[،,]|\s)[^.؛\n]{0,240}?(?<![\p{L}\u200c])(?:را|رو)\s+(?:(?:هم|باید|کامل|دقیق)\s+){0,2}(?:(?:می[\s\u200c]?|ب)نویس|(?:ثبت|وارد|پر|تکمیل|یادداشت|درج|بارگذاری|پیوست|ضمیمه)\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfWhom();
    /// <summary>«محتویاتش را قلم به قلم صورت‌برداری کند»، «وسایلش را یکی‌یکی لیست می‌کند»: a list of them.</summary>
    [GeneratedRegex(Begin + @"(?<n>(?:محتویات|محتوا|وسایل|اقلام|موجودی|اشیا|اشیاء|اموال|کالاها|لوازم|تجهیزات|اجناس)(?:ی?(?:\s(?!(?:را|رو|و|به|از|در)\s)[\p{L}]{3,}){1,2})?)[\u200c]?(?:ش|شان|شون|یش|یشان|یشون)?\s{1,3}(?:را|رو)\s{1,3}(?:(?:(?:قلم|دانه|دونه|تک|یک)[\s\u200c]{0,2}(?:به[\s\u200c]{0,2})?(?:قلم|دانه|دونه|تک|یک)|یکی[\s\u200c]{0,2}یکی|کامل|ریز|دقیق)\s{1,3}(?:و\s{1,3}کامل\s{1,3})?)?(?:صورت[\s\u200c]?برداری|فهرست[\s\u200c]?برداری|سیاهه[\s\u200c]?برداری|لیست|فهرست|صورت|سیاهه)\s{1,3}(?<v>(?:می[\s\u200c]?|ب)?کن(?:د|ند|ه|ن)|(?:می[\s\u200c]?)?شود)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ListsThem();
    [GeneratedRegex(@"^\s*من\s[^.\n]{2,60}?\sهستم\s*\.", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IAm();
    [GeneratedRegex(@"(?:را|رو)\s+(?:هم\s+|نیز\s+)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Object();
    [GeneratedRegex(@"(?:م|یم)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Mine();
    [GeneratedRegex("نویس|گو|گه|گن|گم", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Writes();
    [GeneratedRegex(@"(?<p>ب|می[\s\u200c]?)گ(?<e>وید|ویند|ویم|ه|ن|م)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Say();
    [GeneratedRegex(Begin + @"(?:چی|چیه|چیست|چه|چند|چندتا|چندتاست|چقدر|چقد|چقدره|کجا|کجاست|کجاس|کی|کیه|کیست|کدام|کدوم|چرا|چطور|چگونه|چشه)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Question();

    /// <summary>«سوءاستفاده اما نباید به گوش شعبه برسد»: who may not hear of it.</summary>
    [GeneratedRegex(@"\s+(?:اما\s+|ولی\s+|هم\s+)?(?<s>نباید\s+به\s+(?:گوش|دست|اطلاع)\s+[^،,.؛\n]{2,30}?\s+(?:برسد|برسه|بیفتد|بیفته))(?<e>\s*(?:[،,]\s*(?:و\s+)?|\s+و\s+))?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Secret();

    private static string Digits(string number) => Compile.PersianAmount.TryParse(number, out var n) ? Core.Persian.PersianText.ToPersianDigits(n.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture)) : number;

    /// <summary>What an answer to it is called; null for what asks nothing.</summary>
    private static string? Label(string part)
    {
        var p = Patterns.Replace(part.Trim(), @"^(?:که|هم|و)\s+", "");
        if (p.Length < 3) return null;
        if (FromTo().Match(p) is { Success: true } span) return ComposerText.Norm(span.Groups["t"].Value) is "ساعت" ? "ساعت شروع، ساعت پایان" : "تاریخ شروع، تاریخ پایان";
        if (HowMany().Match(p) is { Success: true } many && ComposerText.Norm(many.Groups["n"].Value) is var n && !n.StartsWith("نفر", StringComparison.Ordinal) && n is not ("ساعت" or "روز" or "روزه" or "ماه" or "ماهه" or "دقیقه" or "عدد" or "دونه" or "دانه" or "تا" or "سال" or "ساله" or "وقت")) return $"تعداد {many.Groups["n"].Value}";
        // («بگه چشه»: what is the matter with it)
        if (Matter().IsMatch(p)) return "شرح مشکل";
        if (WhatDone().IsMatch(p)) return "اقدام انجام‌شده";
        if (WhoMust().Match(p) is { Success: true } who) return $"نام مسئول {who.Groups["w"].Value}";
        // («بینشان رایانه یا هارد یا چیزی که اطلاعات بانک رویش باشد هست یا نه»: whether there is any)
        if (AnyThere().Match(p) is { Success: true } there && !Asks().IsMatch(there.Groups["x"].Value)) return $"وجود {OrTheLike().Replace(there.Groups["x"].Value, " یا موارد مشابه")} (بله/خیر)";
        // («تو اون شهر خونه شخصی داره یا نه»: where was told just before it)
        p = There().Replace(p, "");
        if (YesOrNo().Match(p) is { Success: true } either) return Asks().IsMatch(either.Groups["x"].Value) ? null : $"{either.Groups["x"].Value} {Plain(either.Groups["v"].Value)} (بله/خیر)";
        if (Either().Match(p) is { Success: true } or && !Asks().IsMatch(p))
        {
            var ways = new[] { or.Groups["a"].Value, or.Groups["b"].Value, or.Groups["c"].Value }.Where(x => x.Length > 0).Select(x => Patterns.Replace(x, @"^(?:برای|با|از)\s+", "")).ToList();
            var name = or.Groups["p"].Value.Trim() == "برای" ? "برای چه کسی" : or.Groups["v"].Value is "بدهد" or "بده" or "بپردازد" || or.Groups["v"].Value.StartsWith("پرداخت", StringComparison.Ordinal) ? "نحوه پرداخت" : "وضعیت";
            return $"{name} ({string.Join("، ", ways)})";
        }
        if (WantsOne().Match(p) is { Success: true } wants && !Asks().IsMatch(p))
        {
            var ways = new[] { wants.Groups["a"].Value, wants.Groups["b"].Value, wants.Groups["c"].Value }.Where(x => x.Length > 0).ToList();
            return $"{(ways.Any(w => Sizes.Contains(ComposerText.Norm(w))) ? "اندازه" : "نوع")} {wants.Groups["x"].Value} ({string.Join("، ", ways)})";
        }
        if (ForHowLong().Match(p) is { Success: true } lasts) return $"مدت به {lasts.Groups["u"].Value}";
        if (!Asks().IsMatch(p)) return null;
        // («می‌گوید کدام واحد و با چه اجاره‌ای»: which one, by its name)
        if (WhichPlace().Match(p) is { Success: true } place0) return "نام " + place0.Groups["n"].Value;
        if (WhereFor().Match(p) is { Success: true } goes) return "مقصد " + Its(goes.Groups["n"].Value);
        if (WhereIs().Match(p) is { Success: true } where) return Its(where.Groups["n"].Value) is var place && Place().IsMatch(place) ? place : "محل " + place;
        if (WhatIs().Match(p) is { Success: true } what && ComposerText.Norm(what.Groups["n"].Value) is not ("برای" or "به" or "از" or "با")) return Its(what.Groups["n"].Value);
        if (WhenIs().Match(p) is { Success: true } when)
        {
            if (Needs().IsMatch(when.Groups["v"].Value.Trim())) return $"{(when.Groups["t"].Value is "ساعت" ? "ساعت" : "تاریخ")} مورد نیاز{(when.Groups["n"].Value.Length > 0 ? " " + Its(when.Groups["n"].Value) : "")}";
            var (time, deed) = (when.Groups["t"].Value is "وقت" ? "زمان" : when.Groups["t"].Value is "روز" ? "تاریخ" : when.Groups["t"].Value, Deed(when.Groups["v"].Value));
            return string.Join(' ', new[] { time, deed, when.Groups["n"].Value }.Where(x => x.Length > 0));
        }
        if (WhatOf().Match(p) is { Success: true } of && of.Groups["n"].Value is not ("کار" or "کس" or "شخص" or "موقع" or "دلیل" or "علت" or "منظور"))
        {
            var name = ComposerText.Norm(of.Groups["n"].Value) is "چیز" ? "موارد" : of.Groups["n"].Value;
            var does = of.Groups["v"].Value.Trim();
            if (Accepts().Match(does) is { Success: true } accepts) return $"{name} مورد {accepts.Groups["w"].Value}";
            if (Taken().IsMatch(does)) return $"{name} {does} شده";
            return SpokenText.Questions(new ProcessText(p), 0, new ProcessText(p).Tokens.Count - 1) is [var one] ? one : name;
        }
        var read = new ProcessText(p);
        return read.Tokens.Count > 0 && SpokenText.Questions(read, 0, read.Tokens.Count - 1) is [var asked] ? asked : null;
    }

    [GeneratedRegex(@"^(?:تو|توی|در)\s+(?:آن|ان|اون|این|همان|همون|همین)\s+[\p{L}\u200c]+\s+(?=[^،,]{3,60}\s(?:دارد|داره|دارند|دارن|هست|است)\s+یا\s+(?:نه|خیر)$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex There();
    /// <summary>«صندوق کوچک می‌خواهد یا متوسط یا بزرگ».</summary>
    [GeneratedRegex(@"^(?<x>[\p{L}]{2,}(?:\s[\p{L}\u200c]{2,})?)\s+(?<a>[\p{L}\u200c]+)\s+(?:می[\s\u200c]?خوا(?:هد|هند|د|ن)|لازم\s+(?:دارد|داره))\s+یا\s+(?<b>[\p{L}\u200c]+)(?:\s+یا\s+(?<c>[\p{L}\u200c]+))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WantsOne();
    private static readonly HashSet<string> Sizes = Lexicon.Set("کوچک متوسط بزرگ کوچیک خیلی");
    /// <summary>«برای چند سال».</summary>
    [GeneratedRegex(@"^برای\s+چند\s+(?<u>سال|ماه|روز|هفته)(?:\s+(?:است|هست|می[\s\u200c]?خواهد|می[\s\u200c]?خواد))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ForHowLong();

    [GeneratedRegex(@"^(?:از|به|در)?\s*(?:کدام|کدوم)\s+(?<n>واحد|شعبه|اداره|بخش|دفتر|باجه|انبار)(?:\s+(?:است|هست|باشد|باشه))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhichPlace();
    /// <summary>«از چه تاریخی تا چه تاریخی می‌خواهد».</summary>
    [GeneratedRegex(@"^از\s+چه\s+(?<t>تاریخ|روز|ساعت|وقت|زمان)ی?\s+(?:می[\s\u200c]?خواهد\s+)?تا\s+(?:چه\s+(?:تاریخ|روز|ساعت|وقت|زمان)ی?|کی)(?:\s+[^،,]{2,20})?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FromTo();
    [GeneratedRegex(@"^چند\s+(?:تا\s+)?(?<n>\p{L}{2,})(?:\s+(?:است|هست|بود|بدهد|بده|دارد|داره|می[\s\u200c]?خواهد|می[\s\u200c]?خواد))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex HowMany();
    [GeneratedRegex(@"^(?:شهر|محل|مکان|آدرس|ادرس|نشانی|استان|منطقه|کشور|شعبه|مقصد|مبدا)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Place();
    [GeneratedRegex(@"^(?:(?:لازم|نیاز)\s?(?:دارد|داره|دارند|است|ه)|لازمش\s+(?:دارد|داره)|می[\s\u200c]?خواهد|می[\s\u200c]?خواد|می[\s\u200c]?خواهند)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Needs();
    [GeneratedRegex(@"^(?<w>قبول|تأیید|تایید|نیاز|نظر|درخواست)\s+(?:دارد|داره|دارند|کرده|می[\s\u200c]?کند|است)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Accepts();
    [GeneratedRegex(@"^(?:[\p{L}\u200c]+\s)?(?:گرفته|داده|کرده|خریده|فروخته|آورده|برده|فرستاده|نوشته)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Taken();

    /// <summary>«شهر محل خدمتش»: without whose it is.</summary>
    private static string Its(string noun) => Patterns.Replace(noun.Trim(), @"(?<=\p{L}{3})(?:\u200c?(?:ش|شان|شون|اش))$", m => Patterns.IsMatch(noun, @"(?:ارش|یرش|رزش|وزش|روش|ایش|اهش|وهش|ردش|انش|نجش|وشش|کشش|ترش|خش|قش|فش)$") ? m.Value : "");

    private static string Plain(string verb) => verb switch { "داره" => "دارد", "هست" => "است", "می‌خواد" or "می خواد" or "میخواد" => "می‌خواهد", _ => verb };

    private static readonly Dictionary<string, string> Infinitive = new(StringComparer.Ordinal)
    {
        ["افتاد"] = "افتادن", ["افتاده"] = "افتادن", ["شد"] = "شدن", ["شده"] = "شدن", ["امد"] = "آمدن", ["امده"] = "آمدن", ["اومد"] = "آمدن", ["رسید"] = "رسیدن", ["رسیده"] = "رسیدن", ["رفت"] = "رفتن", ["رفته"] = "رفتن", ["گفته"] = "گفتن", ["گفت"] = "گفتن",
        ["کرد"] = "کردن", ["کرده"] = "کردن", ["داد"] = "دادن", ["داده"] = "دادن", ["گرفت"] = "گرفتن", ["گرفته"] = "گرفتن", ["بود"] = "", ["بوده"] = "", ["برگشت"] = "برگشت", ["برگشته"] = "برگشت", ["خواهد"] = "", ["خواد"] = "", ["دهد"] = "دادن", ["کند"] = "", ["شود"] = "شدن", ["رود"] = "رفتن", ["اید"] = "آمدن",
    };

    /// <summary>«راه افتاد» → «راه افتادن»، «به کارکنانش گفته است» → «گفتن به کارکنانش».</summary>
    private static string Deed(string said)
    {
        var words = Patterns.Replace(said.Trim(), @"\s+(?:است|بود|اند|هست)$", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0) return "";
        var last = ComposerText.Norm(words[^1]);
        if (last.StartsWith("می", StringComparison.Ordinal) && last.Length > 4) last = last[2..].Trim();
        if (!Infinitive.TryGetValue(last, out var noun)) return string.Join(' ', words);
        words.RemoveAt(words.Count - 1);
        if (words.Count > 0 && words[^1] == "می") words.RemoveAt(words.Count - 1);
        // («به کارکنانش | گفتن»: the deed first)
        return (words.Count > 0 && words[0] is "به" or "از" or "با" ? $"{noun} {string.Join(' ', words)}" : $"{string.Join(' ', words)} {noun}").Trim();
    }
}
