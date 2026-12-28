using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Whose each step is, told apart from what is done there (docs/spec/COMPOSER.md §2.1): «مسئول تأیید، مدیر مالی است»، «تأیید را به مدیر مالی بسپار و خرید را به کارپردازان»، «مسئولیت تأیید با مدیر
/// مالی است»، «مرحله اول با کارمند است، مرحله دوم با کارشناس»، «مرحله ۱: ثبت درخواست، مسئول: کارمند، فرم: …». Each becomes what that somebody does («مدیر مالی تأیید می‌کند»), said where the
/// step is told: at the stage of a list, at the sentence that says the work without a doer, else where the sentence stood.
/// </summary>
internal static partial class WhoseText
{
    private const string Nth = @"(?:[0-9۰-۹]{1,2}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|اول|دوم|سوم|چهارم|پنجم|ششم|هفتم|هشتم|نهم|دهم)";
    private const string StageWord = @"(?:مرحله|مرحلهٔ|گام|قدم)";
    private const string Is = @"(?:است|هست|هستند|باشن?د|باشه|می[\s\u200c]?باشن?د|خواهد\s+بود|اند)";
    private const string Head = @"(?:مسئول|مسوول|متولی|مجری|عهده[\s\u200c]?دار|انجام[\s\u200c]?دهنده(?:ٔ|ی)?)";
    private const string Gives = @"(?:بده(?:ید|ین)?|بدهید|بدین|بسپار(?:ید|ین)?|سپرده\s+(?:می[\s\u200c]?)?(?:شود|بشود|بشه|شه)|(?:واگذار|محول|ارجاع|تخصیص|اختصاص|اساین|assign)\s+(?:کن(?:ید|ین)?|بده(?:ید|ین)?|داده\s+(?:می[\s\u200c]?)?شود|(?:می[\s\u200c]?)?(?:شود|گردد|شه)|بشود|بشه|یابد))";
    private const string Puts = @"(?:بگذار(?:ید|ین)?|بذار(?:ید|ین)?|تعیین\s+کن(?:ید|ین)?|انتخاب\s+کن(?:ید|ین)?|مشخص\s+کن(?:ید|ین)?|معرفی\s+کن(?:ید|ین)?|در\s+نظر\s+بگیر(?:ید|ین)?|قرار\s+بده(?:ید|ین)?)";

    [GeneratedRegex(@"(?:مسئول|مسوول|متولی|مجری|عهده|دهنده|مرحله|گام|قدم|بسپار|سپرده|واگذار|محول|بده|بدهید|بدین|assign|اساین|موقع|هنگام|آورد|آورند|نقش|شخص|کاربر|سمت|پست|توسط|→|->|=>|زودتر|وظیفه|تسک|task|کاری?\s|کارتابل|\sاو\s|\sوی\s|ایشان|آن[\u200c]?ها|یکی\s|همان|اگر|اگه)", RegexOptions.IgnoreCase, ReadingTime.PatternMs)] private static partial Regex Any();

    /// <summary>«توسط نقش مدیر مالی»، «به شخص خانم رضایی»: what kind of a name it is.</summary>
    [GeneratedRegex(@"(?<=(?:(?:^|[\s(،:])(?:توسط|به|با|عهدهٔ|عهدهی|عهده|مسئول)|[:،(])\s*)(?:نقش|شخص|کاربر|سمت|پست(?:\s+سازمانی)?)\s*:?\s+(?<p>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,5})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Kind();

    [GeneratedRegex(@"(?=[^\s،,؛:()؟])(?<=(?:فرم|فیلد)[^.\n؟]{0,300}?(?:[:：،,]\s*|شامل\s+|\sو\s+))(?<q>[^،,؛:()\n؟]{3,60}?)\s*؟\s*(?:\(\s*(?:بله|بلی|آره)\s*(?:/|،|,|یا|-)\s*(?:خیر|نه)\s*\))?(?=\s*(?:[،,؛.\n]|$|\sو\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asked();
    [GeneratedRegex(@"\s+(?:و\s+)?هر\s*(?:کدام(?:\s*شان)?|کس|که|کسی\s+که|یک)\s+(?:که\s+)?زودتر\s+(?:برداشت|بردارد|برداره|گرفت|رسید|دید|توانست)\s*[،,]?\s*(?:همان\s+|او\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sooner();
    [GeneratedRegex(@"(?<=\s)(?<x>(?:همان|همین)\s+(?:موارد|معیار[\s\u200c]?ها|شاخص[\s\u200c]?ها|محور[\s\u200c]?ها|آیتم[\s\u200c]?ها|سؤال(?:ات|[\s\u200c]?ها)|سوال(?:ات|[\s\u200c]?ها)|ملاک[\s\u200c]?ها|عوامل))\s+(?:را|رو)\s+(?=(?:هم\s+|نیز\s+|دوباره\s+)?(?:نمره|امتیاز)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SameMarks();
    [GeneratedRegex(@"(?<=\s)(?:همان|همین)\s+(?:امتیاز(?:ات|[\s\u200c]?ها)|نمر(?:ات|ه[\s\u200c]?ها))\s+(?:را|رو)\s+(?:(?:هم|نیز|دوباره|خودش|جداگانه|از\s+نظر\s+خود(?:ش)?)\s+)*(?:وارد|ثبت)\s+(?:می[\s\u200c]?)?(?:کنن?د|بکنن?د|کنه|بکنه)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MarksOver();
    [GeneratedRegex(@"(?<![\p{L}\u200c])یکی\s+از\s+(?<s>(?<w>کارشناس|متصدی|بازرس|حسابدار|کارپرداز|تکنسین|ارزیاب|راننده|کتابدار|انباردار)(?:ان|[\u200c]?ها|[\u200c]?یان|گان))\s+(?<x>(?!را\s|رو\s|خود|ما\s|به\s|که\s|از\s|در\s|هم\s|باید|این\s|آن\s|بانک|شعبه|واحد|اداره|بخش)[\p{L}\u200c]{3,})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneOfThem();
    [GeneratedRegex(@"(?<=(?:^|[.\n؛])\s*(?:[0-9۰-۹]{1,2}\s*[-–.)]\s*|[-–•*]\s*)?)(?<x>\p{L}[^.،,؛:\n]{1,40}?)\s+(?:اگر|اگه)\s+(?<v>(?:بود|باشد|باشه|داشت|دارد|داره|شد|بشه|بشود|نبود|نداشت|نشد|پیدا\s+شد|پیش\s+آمد|وجود\s+داشت|لازم\s+(?:بود|شد)))\s*[،,]?\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Late();
    /// <summary>«ثبت درخواست، مسئول: کارمند، فرم: …»، «ثبت درخواست (مسئول: کارمند - فرم: …)».</summary>
    [GeneratedRegex(@"^(?<b>\s*(?:[-–—•▪●*]\s*)?(?:(?:" + StageWord + @"[\s\u200c]*" + Nth + @"|\(?[0-9۰-۹]{1,2})\s*[:：.)\-–]\s*)?)(?<w>[^\s:：()\n،,؛][^:：()\n،,؛]{1,59}?)\s*(?<o>[،,؛(\-–])\s*(?:" + Head + @"|نقش|سمت|assignee|owner)\s*[:：]\s*(?<p>[^\s،,؛:()\-–\n][^،,؛:()\-–\n]{1,59}?)\s*(?:(?<c>\))\s*(?<r>.*)|[،,؛\-–]\s*(?<r>\S(?:.*?\S)?)\s*(?:\)\s*)?)?$", RegexOptions.IgnoreCase, ReadingTime.PatternMs)] private static partial Regex Keyed();
    /// <summary>«مرحله «ثبت سفارش»: نقش فروشنده، فرم شامل …»، «مرحله ثبت سفارش: فروشنده».</summary>
    // (the blanks after the ordinal are taken once but the last, what stands in a run of blanks begins with one blank at most, and the blanks
    // around it are taken once: R7-COST-3)
    [GeneratedRegex(@"^(?<b>(?>\s*(?:[-–—•▪●*]\s*)?))(?:" + StageWord + @")\s*(?:" + Nth + @"(?>(?:\s(?=\s))*)\s?(?:[:،,]\s*)?)?(?:«\s*(?<w>[^«»\n]{2,60})\s*»|(?<w>(?!\s\s)[^«»:：()\n،,؛]{2,60}?))\s*[:：]\s*(?:(?:" + Head + @"(?:[\s\u200c]?(?:ش|آن|شان))?|نقش|شخص|سمت)(?>\s*(?:[:：]\s*)?))?(?<p>(?!\s\s)[^،,؛:()\n]{2,60}?)(?>\s*)(?:[،,؛]\s*(?<r>.+?)(?:(?<=\S)|(?!\s)))?(?>\s*)[.؛]?(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Quoted();
    [GeneratedRegex(@"^(?<b>\s*(?:[-–—•▪●*]\s*|\(?[0-9۰-۹]{1,2}\s*[.)\-–:]\s*)?)(?<w>[^\s:：()\n،,؛→>←<][^:：()\n،,؛→>←<]{1,59}?)\s*(?:(?<r>\([^()\n]{2,200}\))\s*)?(?:→|⟶|⇒|➔|➜|-+>|=+>)\s*(?<p>[^\s،,؛:()\n→>←<][^،,؛:()\n→>←<]{1,59}?)\s*(?:(?<r>\([^()\n]{2,200}\))\s*)?(?:[.؛]\s*)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Arrow();
    [GeneratedRegex(@"^(?:با\s+)?(?:فرم(?:ش|\s+آن)?|فیلد[\s\u200c]?ها(?:ی(?:ش|\s+آن))?|فیلدهاش|اطلاعات)\s*(?:(?:شامل|دارای|حاوی|با)\s*)?[:：]?\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ItsForm();
    [GeneratedRegex(@"^(?:فقط\s+|تنها\s+)?(?:تأیید|تایید|تصویب)\s*(?:یا|/|و)\s*(?:رد|عدم\s+(?:تأیید|تایید))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex YesOrNo();

    // (a lead that stays before what comes of the sentence: «بعد از تأیید، …»)
    private const string Lead = @"^(?<l>\s*(?:و\s+)?(?:(?:سپس|بعد|بعدش|در\s+ادامه|پس\s+از\s+آن|بعد\s+از\s+آن|در\s+(?:نهایت|پایان|آخر))[\s،,]+|(?:بعد|پس)\s+از\s+[^،,.\n]{2,50}[،,]\s*)?)";
    /// <summary>«مسئول تأیید، مدیر مالی است»، «مسئولیت تأیید با مدیر مالی است».</summary>
    [GeneratedRegex(Lead + @"(?:" + Head + @"|مسئولیت|مسوولیت)\s+(?:انجام\s+|اجرای\s+)?(?<m>[^.\n؛:]{4,120}?)(?:\s+" + Is + @")?(?:\s+(?:و|که)\s+(?<t>[^\n]+))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Responsible();
    /// <summary>«مدیر مالی مسئول تأیید است»، «مدیر مالی مسئولیت تأیید را بر عهده دارد».</summary>
    [GeneratedRegex(Lead + @"(?<p>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+(?:" + Head + @"\s+(?:انجام\s+|اجرای\s+)?(?<s>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+" + Is + @"|(?:مسئولیت|مسوولیت|وظیفهٔ?|وظیفه‌ی)\s+(?<s>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+(?:را|رو)\s+(?:(?:بر|به)\s+عهده\s+)?(?:دارن?د|داره|می[\s\u200c]?گیرن?د))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bears();
    /// <summary>«تأیید را به مدیر مالی بسپار»، «مرحله سوم به گروه حقوقی سپرده شود تا …».</summary>
    [GeneratedRegex(Lead + @"(?<s>[^\s.\n؛:][^.\n؛:]{1,59}?)\s+(?:(?:را|رو)\s+)?(?:هم\s+)?به\s+(?<p>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+" + Gives + @"(?:\s*(?:[،,]\s*)?(?:تا|که)\s+(?<t>\S[^\n]*))?\s*$", RegexOptions.IgnoreCase, ReadingTime.PatternMs)] private static partial Regex Handed();
    /// <summary>«کاری برای رئیس شعبه ساخته شود تا تأیید کند»، «برای خانم رضایی کار ایجاد شود که …».</summary>
    [GeneratedRegex(Lead + @"(?:(?:یک\s+)?(?:کار|کاری|وظیفه|وظیفه[\s\u200c]?ای|تسک|تسکی|task)\s+(?:برای|به)\s+(?<p>[^.\n؛:،,]{2,60}?)|(?:برای|به)\s+(?<p>[^.\n؛:،,]{2,60}?)\s+(?:یک\s+)?(?:کار|کاری|وظیفه|وظیفه[\s\u200c]?ای|تسک|تسکی|task))\s+(?:ایجاد|ساخته|تعریف|باز|داده|ثبت|ارسال|درست)\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه|بشه|کن|کنید)\s*[،,]?\s*(?:که|تا)\s+(?<t>[^\n]+?)\s*$", RegexOptions.IgnoreCase, ReadingTime.PatternMs)] private static partial Regex Task();
    /// <summary>«مرحله دوم دست مسئول رفاه باشد که مدارک را کنترل کند».</summary>
    [GeneratedRegex(Lead + @"(?:(?<s>" + StageWord + @"\s[^\s.\n؛:،,][^.\n؛:،,]{1,39}?)\s+(?:هم\s+|نیز\s+)?(?:دست|مال|مخصوص|متعلق\s+به|بر\s+عهده(?:ٔ|ی|\u200cی)?|به\s+عهده(?:ٔ|ی|\u200cی)?)|(?<s>[^\s.\n؛:،,][^.\n؛:،,]{1,39}?)\s+دست)\s+(?<p>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+" + Is + @"(?:\s*[،,])?\s+(?:که|و|تا)\s+(?<t>\S(?:[^\n]*\S)?)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InHand();
    /// <summary>«تأییدکننده مدیر واحد است»، «مجری کارشناس فناوری اطلاعات است که …».</summary>
    [GeneratedRegex(Lead + @"(?:(?<s>تأیید|تایید|تصویب|بررسی|پیگیری|امضا|پرداخت|ارسال|کنترل)[\s\u200c]?کننده|(?<do>مجری|انجام[\s\u200c]?دهنده|اجرا[\s\u200c]?کننده))\s*(?:[،,:]\s*)?(?:هم\s+)?(?<p>[^.\n؛:]{2,60}?)\s+" + Is + @"(?:\s*[،,]?\s+(?:که|و)\s+(?<t>[^\n]+?))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Doing();
    /// <summary>«سه نقش داریم: درخواست‌کننده، تأییدکننده و مجری».</summary>
    [GeneratedRegex(@"^\s*(?:[^.\n:]{0,50}?\s)?(?:دو|سه|چهار|پنج|شش|[0-9۰-۹]{1,2})\s+(?:نقش|نفر|گروه|سمت|نوع\s+کاربر)\s+(?:داریم|دارد|دارند|داره|وجود\s+دارد|هست(?:ند)?|لازم\s+است|درگیر(?:ند|\s+هستند|\s+است|\s+دارد)?)\s*[:：]\s*(?<l>[^.\n]{5,200})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Roles();
    [GeneratedRegex(@"(?<=(?:^|[.\n]\s*)(?:درخواست[\s\u200c]?کننده|متقاضی|درخواست[\s\u200c]?دهنده|ثبت[\s\u200c]?کننده))\s*[،,]?\s+که\s+(?:می[\s\u200c]?تواند\s+)?هر\s+(?:کارمندی|کسی|همکاری|فردی|شخصی|کاربری|یک\s+از\s+(?:کارکنان|همکاران|کارمندان))\s+(?:می[\s\u200c]?تواند\s+)?باشد\s*[،,]?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Anyone();
    /// <summary>«کارمند در مرحله اول نام همسر و … را وارد کند»: who, and what they do.</summary>
    [GeneratedRegex(@"(?=[^\s.،؛:])(?<=^|[.\n؛]\s*)(?<p>[^.\n،؛:]{2,60}?)\s+در\s+" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?:" + Nth + @"|آخر|آخرین|نهایی|پایانی)\s+(?=\p{L}[^.\n]{4,400}\s(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AtStage();
    /// <summary>«مرحله سوم معاون منابع انسانی امضا کند»، «در مرحله آخر مسئول رفاه … را بنویسد»: the stage and then who.</summary>
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?:و\s+)?(?:در\s+)?" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?:(?<n>" + Nth + @")|آخر|آخرین|نهایی|پایانی|بعد|بعدی)\s*[،,]?\s+(?<r>\p{L}[\p{L}\u200c]*(?:\s[\p{L}\u200c]+){1,7})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageThen();
    [GeneratedRegex(StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?:آخر|آخرین|نهایی|پایانی)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex LastStage();
    [GeneratedRegex(@"(?<![\p{L}\u200c])به\s+(?:همان\s+|همین\s+)?" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + Nth + @")\s+(?=(?:باز|بر)[\s\u200c]?(?:می[\s\u200c]?)?گرد|برمی|بازمی|ارجاع|عودت|فرستاده|ارسال|می[\s\u200c]?رود|برود)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex BackTo();
    [GeneratedRegex(@"(?<=\p{L})\s*[،,]?\s+و\s+(?=(?:در\s+)?" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?" + Nth + @"\s+(?:هم\s+|نیز\s+)?(?:با|مال|دست|بر\s+عهده|به\s+عهده|توسط|مخصوص|متعلق)(?![\p{L}\u200c]))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AndStage();
    [GeneratedRegex(@"(?<=^|[.\n؛،]\s*(?:و\s+)?)(?:در\s+)?" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + Nth + @")(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageNumber();
    /// <summary>«بودجه بالای ۲۰۰ میلیون تومان باید مدیر مالی هم تأیید کند»: only then.</summary>
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?<x>(?!اگر|اگه|برای|چنانچه|در\s|و\s)[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,3}?)\s+(?<c>بالای|بیش\s+از|بیشتر\s+از|بالاتر\s+از|زیر|کمتر\s+از)\s+(?<n>[0-9۰-۹][0-9۰-۹.,٬/]*(?:\s*(?:هزار|میلیون|میلیارد))*(?:\s*(?:تومان|تومن|ریال|روز|نفر|درصد|ساعت|عدد))?)\s+(?:(?:را|رو)\s+)?(?:هم\s+)?باید\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Over();
    /// <summary>«کار از کارشناس بازاریابی شروع می‌شود؛ او …»، «شروع کار با اداره بازرسی است که …».</summary>
    [GeneratedRegex(@"^\s*(?:(?:این\s+)?(?:کار|فرایند|فرآیند|درخواست|پرونده|روال|گردش\s+کار|همه[\s\u200c]?چیز)\s+)?(?:از|با)\s+(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{1,60}?)\s+(?:شروع|آغاز)\s+(?:می[\s\u200c]?)?(?:شود|شه|بشود|بشه|گردد)\s*(?:(?:که|و|،|:)\s*)?(?<r>[^\n]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex From();
    [GeneratedRegex(@"^\s*(?:و\s+)?(?:او|اون|ایشان|ایشون|وی)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex He();
    /// <summary>«اداره پشتیبانی یک نفر را برای بازدید تعیین کند. آن شخص …»: somebody chosen, by what they are chosen for.</summary>
    [GeneratedRegex(@"\s(?:یک\s+(?:نفر|کارشناس|نیرو|نماینده|همکار|بازرس)|یکی|کسی|فردی|شخصی|نفری)\s+(?:را|رو)\s+(?:برای|جهت)\s+(?<w>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,2}?)\s+(?<v>(?:تعیین|مشخص|انتخاب|معرفی)\s+(?:می[\s\u200c]?)?(?:کنن?د|بکنن?د|کنه|بکنه))(?<e>[.؛،]?\s+(?:و\s+|بعد\s+|سپس\s+)?)(?:آن|این|همان|اون)\s+(?:شخص|نفر|فرد|کارشناس|نماینده|همکار|بازرس)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Chosen();
    [GeneratedRegex(@"(?<=\s)(?<x>(?:مشخصات|اطلاعات|جزئیات|جزییات|داده[\s\u200c]?های)(?:\s[\p{L}\u200c]+){0,3}\s*\((?:[^()]|\([^()]*\)){6,400}\))\s*(?:را|رو)\s+(?:هم\s+)?(?:می[\s\u200c]?|ب)?(?:دهن?د|ده|دن)(?=\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Gives0();
    [GeneratedRegex(@"(?<x>(?:کپی|تصویر|عکس|اسکن|فایل|نسخه|مدارک|مستندات|سند|رسید|فاکتور|گواهی|رزومه|پیوست)(?:[\u200c ](?!را\s|رو\s)[\p{L}\u200c]+){0,4})\s+(?:را|رو)\s+(?:هم\s+)?(?:(?:می[\s\u200c]?گذار(?:ن)?د|بگذار(?:ن)?د|گذارد|می[\s\u200c]?ذاره|بذاره|می[\s\u200c]?ذارن|بذارن))(?=\s*(?:[.؛،\n]|$|\sو\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Leaves();
    [GeneratedRegex(@"(?<=\([^()\n]{3,300}?،\s*)(?<l>[^\s،:()\n][^،:()\n]{1,30}?)\s*[:：]\s*(?<o>[^\s،:()\n][^،:()\n]{0,24}(?:\s*،\s*[^\s،:()\n][^،:()\n]{0,24}){1,8})(?=\s*\))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex LastChoices();
    [GeneratedRegex(@"(?<![\p{L}\u200c])پس\s+(?:می[\s\u200c]?فرستد|بفرستد|می[\s\u200c]?فرسته|بفرسته|فرستد)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SendsBack();
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)آخرِ?\s+(?<x>\p{L}{3,})\s+هم\s+(?<r>\p{L}[\p{L}\u200c]*(?:\s[\p{L}\u200c]+){1,5})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AtTheEnd();
    /// <summary>«هر شعبه‌ای خرابی داشت رئیس شعبه درخواست ثبت کند»: when.</summary>
    [GeneratedRegex(@"(?<=^|[.\n:؛]\s*)هر\s+(?<x>[\p{L}\u200c]{2,20}?)[\u200c]?(?:ای|ی)\s+(?:که\s+)?(?<y>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,3}?)\s+(?<v>داشت|دارد|داشته\s+باشد|دید|خواست|می[\s\u200c]?خواهد|لازم\s+داشت|پیدا\s+کرد)\s*[،,]?\s+(?<n>\p{L}[\p{L}\u200c]*(?:\s[\p{L}\u200c]+){1,5})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whenever();

    /// <summary>«به کارتابل یکی از کارشناسان کارت برود و او کارت را مسدود کند».</summary>
    [GeneratedRegex(Lead + @"(?:به|در|وارد|برای)\s+(?:(?:کارتابل|میز|صندوق|صف)\s+)?(?<one>یکی\s+از\s+)?(?<p>[^.\n؛:،,]{2,60}?)\s+(?:می[\s\u200c]?رود|برود|می[\s\u200c]?ره|بره|می[\s\u200c]?رسد|برسد|(?:ارجاع|ارسال|فرستاده|سپرده|داده|منتقل|واگذار)\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه|بشه))\s*[،,]?\s+(?:و|تا|که)\s+(?:او|ایشان|وی|اون|ایشون|آن[\s\u200c]?ها|همان\s+(?:نفر|شخص|فرد))\s+(?:هم\s+|نیز\s+|باید\s+)*(?<t>[^\n]+?)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ToHim();

    /// <summary>«برای مرحله تأیید، مدیر مالی را بگذار».</summary>
    [GeneratedRegex(Lead + @"(?:برای|واسه)\s+(?:انجام\s+)?(?<m>[^.\n؛:]{4,120}?)\s+(?:(?:را|رو)\s+)?" + Puts + @"\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Placed();
    /// <summary>«مرحله «تأیید» را مدیر مالی انجام می‌دهد و فرم آن … دارد».</summary>
    [GeneratedRegex(Lead + @"(?<s>" + StageWord + @"\s[^.\n؛:،,]{2,60}?)\s+(?:را|رو)\s+(?<p>[^.\n؛:،,]{2,60}?)\s+(?:باید\s+)?(?:انجام\s+(?:می[\s\u200c]?)?(?:دهن?د|بدهن?د|ده|بده|دن|بدن)|(?:بر|به)\s+عهده\s+دارن?د)(?:\s+و\s+(?<t>[^\n]+))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Done();
    /// <summary>«مرحله اول با کارمند است»: by its number, where the stages are told in a list.</summary>
    [GeneratedRegex(Lead + @"(?<s>" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?" + Nth + @")\s+(?:با|بر\s+عهده(?:ٔ|ی|\u200cی)?|به\s+عهده(?:ٔ|ی|\u200cی)?|مال|توسط)\s+(?<p>[^.\n؛:،,]{2,60}?)(?:\s+(?:" + Is + @"|انجام\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه)))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfHim();
    /// <summary>«تأیید باید توسط احمد احمدی انجام شود».</summary>
    [GeneratedRegex(Lead + @"(?<s>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+(?:هم\s+)?(?:باید\s+)?(?:توسط|به\s+وسیلهٔ?|به‌وسیله)\s+(?<p>[^\s.\n؛:،,][^.\n؛:،,]{1,59}?)\s+(?:باید\s+)?(?:انجام|صورت)\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه|بشه|گیرد|پذیرد)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    /// <summary>«گام دوم تأیید است که مدیر مالی انجام می‌دهد و فیلدهایش … است».</summary>
    [GeneratedRegex(@"^\s*" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?" + Nth + @"\s*[،,:]?\s+(?<s>[^.\n؛:،,]{2,60}?)\s+" + Is + @"\s*[،,]?\s+(?:که\s+(?:(?:توسط|با)\s+(?<p>[^.\n؛:،,]{2,60}?)\s+(?:انجام\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه|گیرد)|" + Is + @")|(?<p>[^.\n؛:،,]{2,60}?)\s+(?:آن\s+را\s+)?(?:باید\s+)?انجام\s+(?:می[\s\u200c]?)?(?:دهن?د|بدهن?د|ده|بده|دن|بدن))|و\s+(?:توسط|با)\s+(?<p>[^.\n؛:،,]{2,60}?)\s+(?:انجام\s+(?:می[\s\u200c]?)?(?:شود|بشود|شه|گیرد)|" + Is + @")|و\s+مسئول(?:ش|\s+آن)\s+(?<p>[^.\n؛:،,]{2,60}?)\s+" + Is + @")(?:\s+و\s+(?<t>[^\n]+))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Which();

    [GeneratedRegex(@"^(?:" + StageWord + @")[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + Nth + @")$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ByNumber();
    [GeneratedRegex(@"^(?:این|همین|آن|همان)\s+(?:مرحله|گام|قدم|کار|بخش|قسمت)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex This();
    [GeneratedRegex(@"^(?:(?:مرحله|مرحلهٔ|گام|قدم|بخش|قسمت|کار)\s+)?(?:«\s*(?<w>[^«»]{2,60})\s*»|(?<w>[^«»]{2,60}))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bare();
    [GeneratedRegex(@"^فرم[\s\u200c]+(?:«\s*)?(?<n>[^«»]{2,50}?)(?:\s*»)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfForm();
    /// <summary>«فرم آن عنوان و مبلغ دارد»، «فیلدهایش عنوان و مبلغ است»، «فرمی دارد با فیلدهای …».</summary>
    [GeneratedRegex(@"^(?:فرم(?:ش|شان|ی)?(?:\s+آن)?|فیلدهای(?:ش|شان|\s+آن)|فیلدهاش)\s+(?:(?:دارد|داره|دارند)\s+(?:با|شامل)\s+)?(?:شامل\s+|دارای\s+)?(?:فیلدهای\s+)?(?<f>\S[^\n]{2,400}?)(?:\s+(?:را\s+)?(?:دارن?د|داره|" + Is + @"))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithForm();
    /// <summary>«باید مقصد، تاریخ و ساعت را پر کند».</summary>
    [GeneratedRegex(@"^(?:باید\s+)?(?<f>\S[^\n]{2,400}?)\s+(?:را|رو)\s+(?:باید\s+)?(?:پر|تکمیل|وارد|ثبت|مشخص)\s*(?:می[\s\u200c]?)?(?:کنن?د|بکنن?د|کنه|بکنه|نمایند?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FillsIn();

    [GeneratedRegex(@"(?:اگر|اگه|چنانچه|در\s+صورت|وقتی)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex When();
    [GeneratedRegex(@"(?=\p{L})(?<=^\s*(?:[^.\n]{3,80}[.:\n]\s*)?)(?:(?:هر\s+یک\s+از|هر|همه|تمام)\s*)?[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?\s+که\s+(?:بخواهن?د|می[\s\u200c]?خواهن?د|لازم\s+دارن?د|قصد\s+دارن?د|نیاز\s+دارن?د)\s+[^.\n]{3,120}?\s+باید\s+(?:مجوز|اجازه|درخواست|فرم|تأییدیه|تاییدیه|هماهنگی)(?:\s+[\p{L}\u200c]+){0,2}?\s+(?:بگیرن?د|بدهن?د|پر\s+کنن?د|ثبت\s+کنن?د|بنویسن?د)\s*\.\s+(?=[^.\n]{5,400}(?:ثبت|وارد|پر|تکمیل|نویسد))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Need();
    // (f begins with one blank at most, and the blanks after it are taken once: R7-COST-3)
    [GeneratedRegex(@"(?<=\s)و\s+(?:در\s+(?:آن|این|درخواست(?:ش|\s+خود)?|فرم(?:ش|\s+خود)?)\s+)?(?<f>(?!\s\s)[^.؛\n]{3,300}?)(?>\s+)(?:را|رو)\s+(?:هم\s+)?(?:می[\s\u200c]?آورن?د|می[\s\u200c]?آره|بیاورن?د|بیاره)(?=\s*(?:[.؛\n]|$)|\s+و\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Brings();
    [GeneratedRegex(@"(?<v>(?<w>(?:ثبت|وارد|درج|مشخص|تعیین|اعلام|بارگذاری|پیوست|یادداشت|تأیید|تایید|بررسی)\s+(?:می[\s\u200c]?)?(?:کنن?د|کنه|کنن|نمایند?))|(?<w>(?:می[\s\u200c]?|ب)نویسن?د))\s*[،,]?\s+و\s+(?<z>[^.؛\n:]{3,200}?)\s+(?:را|رو)\s*(?=[.؛\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex VerbOnce();
    private const string Time = @"(?:در\s+)?(?:موقع|هنگام|زمان|وقت)\s+(?:خروج|ورود|برگشت|بازگشت|تحویل|مراجعه|شروع|پایان|دریافت|اعزام|حرکت|رسیدن|نصب|بازدید|رفتن|برگشتن)";
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?<p>[^\s.،؛:\n][^.،؛:\n]{1,50}?)\s+" + Time + @"\s*[،,]?\s+(?<x>[^.؛\n]{3,160}?\s(?:می[\s\u200c]?|ب)?(?:کنن?د|نویسن?د|کنه|نویسه))\s*[،,]?\s+و\s+" + Time + @"\s*[،,]?\s+(?<y>[^.؛\n]{3,200})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Then2();
    [GeneratedRegex(@"(?<=^|[.\n؛]\s*(?:سپس\s+|بعد\s+)?)(?<p>[^\s.،؛:\n][^.،؛:\n]{1,50}?)\s+" + Time + @"\s*[،,]?\s+(?=[^.؛\n]{2,160}\s(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AtTime();
    /// <summary>«درخواست بررسی می‌شود»: something done, by nobody named.</summary>
    [GeneratedRegex(@"\s(?<v>\S+\s+(?:می[\s\u200c]?)?(?:شود|گردد|شه|شوند|گیرد))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Passive();
    /// <summary>The same anywhere in a sentence, what is done together with it too («بررسی و تأیید می‌شود»).</summary>
    [GeneratedRegex(@"(?<!\s)(?>\s+)(?<v>(?:(?:بررسی|کنترل|ارزیابی|بازبینی|رسیدگی|تأیید|تایید)(?>\s+)و(?>\s+))?(?<n>[\p{L}\u200c]+)(?>\s+)(?:می[\s\u200c]?)?(?:شود|گردد|شه|شوند|گیرد))(?=(?>\s*)(?:$|[،,])|(?>\s+)و(?>\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex PassiveIn();
    [GeneratedRegex(@"[،,](?>\s*)(?:و(?>\s+))?|(?<!\s)(?>\s+)و(?>\s+)(?=(?:سپس|بعد|پس(?>\s+)از|در(?>\s+)نهایت|در(?>\s+)پایان)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Parts();
    /// <summary>«فرایند چهار مرحله دارد: ثبت درخواست، بررسی مدارک، تأیید و پرداخت», «مراحل: …».</summary>
    [GeneratedRegex(@"^(?<i>[^:\n]{0,80}?(?:مراحل|مرحله|گام)[^:\n]{0,40})[:：][ \t]*(?<l>[^\n.]{8,600})(?<e>\.?)[ \t]*(?=$|\s)", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Told();
    [GeneratedRegex(@"(?<=^|[\s:：.،؛])\(?(?<n>[0-9۰-۹]{1,2})\s*[)\-–.]\s*(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Counted();
    [GeneratedRegex(@"(?<!\s)\s*[،,]\s*(?:و\s+)?|(?<!\s)\s+و\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Between();

    [GeneratedRegex(@"^\s*[^:：.\n]{3,80}[:：]\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Title();
    [GeneratedRegex(@"(?:به|از|تا|قبل\s+از|بعد\s+از|پس\s+از)\s+" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?" + Nth + @"|(?:مهلت|مسئول|فرم|فیلدهای)\s+" + StageWord, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Referred();

    private sealed record Given(string Stage, string Who, string Lead, string? Tail);

    private sealed class Piece
    {
        public required string Said { get; set; }
        public required string End { get; set; }
    }

    private static readonly string[] Ordinals = ["", "اول", "دوم", "سوم", "چهارم", "پنجم", "ششم", "هفتم", "هشتم", "نهم", "دهم"];
    private static readonly string[] Cardinals = ["", "یک", "دو", "سه", "چهار", "پنج", "شش", "هفت", "هشت", "نه", "ده"];

    private static int Number(string said) =>
        int.TryParse(PersianText.ToLatinDigits(said), out var n) ? n : Math.Max(Array.IndexOf(Ordinals, said.Trim()), Array.IndexOf(Cardinals, said.Trim()));

    /// <summary>The text with everybody said to do what is theirs; null when it tells nobody's part apart.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var said0 = Everyday(text, names);
        if (!Any().IsMatch(said0) && !said0.Contains(':')) return said0 == text ? null : said0;
        // («توسط نقش مدیر مالی»)
        var now = Kind().Replace(said0, m => Prefix(m.Groups["p"].Value, names) ? m.Groups["p"].Value : m.Value);
        // («فرم شامل موجودی کافی است؟ (بله/خیر)، توضیحات»: a question among what is entered)
        if (now.Contains('؟')) now = Asked().Replace(now, "${q} یا نه");
        now = Anyone().Replace(now, " ");
        // («(نام، بودجه، کانال تبلیغ: پیامک، بنر، شبکه اجتماعی)»: the choices of the last of them)
        now = LastChoices().Replace(now, m => Items(m.Groups["o"].Value) is { Count: >= 2 } ways && ways.All(x => !Lexicon.IsData([.. ComposerText.Words(x).Select(Lexicon.Read)]) && !Sentential(x)) ? $"{m.Groups["l"].Value.Trim()} ({m.Groups["o"].Value.Trim()})" : m.Value);
        // («اگر ناقص بود پس بفرستد»)
        now = SendsBack().Replace(now, m => m.Value.Contains("می", StringComparison.Ordinal) ? "برمی‌گرداند" : "برگرداند");
        // («آخر کمپین هم کارشناس بازاریابی …»)
        now = AtTheEnd().Replace(now, m => Prefix(m.Groups["r"].Value, names) ? $"در پایان {m.Groups["x"].Value}، {m.Groups["r"].Value}" : m.Value);
        // («مشخصات کمپین (نام کمپین، بودجه) رو می‌ده»: he writes these)
        now = Gives0().Replace(now, "${x} را ثبت می‌کند");
        // («کپی شناسنامه را هم بگذارد»)
        now = Leaves().Replace(now, "${x} را بارگذاری می‌کند");
        now = Chosen().Replace(now, m => StagesText.Work(m.Groups["w"].Value) is null ? m.Value : $" مسئول {m.Groups["w"].Value} را {m.Groups["v"].Value}{(m.Groups["e"].Value.Trim() is "." ? m.Groups["e"].Value : ". ")}مسئول {m.Groups["w"].Value} ");
        now = Over().Replace(now, m => $"اگر {m.Groups["x"].Value} {m.Groups["c"].Value} {m.Groups["n"].Value} بود، ");
        now = Whenever().Replace(now, m => Prefix(m.Groups["n"].Value, names) ? $"وقتی {m.Groups["x"].Value} {m.Groups["y"].Value} {m.Groups["v"].Value}، {m.Groups["n"].Value}" : m.Value);
        // («کارمند در مرحله اول … . مرحله سوم معاون امضا کند. در مرحله آخر …»: some of them by their number, so that they part nothing; all of them in order are stages, which the readers after this know)
        // («… تصمیم می‌گیرد و مرحله چهارم هم مال واحد فناوری است که …»: a sentence of its own)
        now = AndStage().Replace(now, ". ");
        var counted = StageNumber().Matches(now).Select(m => Number(m.Groups["n"].Value)).ToHashSet();
        // («اگر رد کرد به مرحله اول برمی‌گردد» where the first has no number: to whoever began; «به مرحله دوم»: to whoever does it)
        if (counted.Count > 0 && !counted.Contains(1))
        {
            var whose = StageThen().Matches(now).Where(m => m.Groups["n"].Success).GroupBy(m => Number(m.Groups["n"].Value)).ToDictionary(g => g.Key, g => First(g.First().Groups["r"].Value, names));
            now = BackTo().Replace(now, m => Number(m.Groups["n"].Value) is var n && n == 1 ? "به متقاضی " : whose.GetValueOrDefault(n) is { } him ? $"به {him} " : m.Value);
        }
        // («رئیس شعبه … ثبت می‌کند. در مرحله سوم معاون تصمیم می‌گیرد»: the first of them is told without its number)
        if (!Referred().IsMatch(now) && (AtStage().Matches(now).Any(m => Somebody(m.Groups["p"].Value, names)) || LastStage().IsMatch(now) || counted.Count > 0 && !counted.Contains(1)))
        {
            now = AtStage().Replace(now, m => Somebody(m.Groups["p"].Value, names) ? m.Groups["p"].Value + " " : m.Value);
            now = StageThen().Replace(now, m => Prefix(m.Groups["r"].Value, names) && !Stage(m.Groups["r"].Value) ? m.Groups["r"].Value : m.Value);
        }
        // («یکی از کارشناسان کارت آن را مسدود می‌کند», where there is no such group)
        now = OneOfThem().Replace(now, m => names.Any(n => ComposerText.ContainsWords(n.Name, m.Groups["s"].Value + " " + m.Groups["x"].Value)) ? m.Value : m.Groups["w"].Value + " " + m.Groups["x"].Value);
        // («اختلاف نظر اگر بود کمیته تصمیم بگیرد»: the condition first)
        now = Late().Replace(now, m => StagesText.Whole(m.Groups["x"].Value.Trim(), names) || StagesText.Titled(m.Groups["x"].Value) || Sentential(m.Groups["x"].Value) || ComposerText.Words(m.Groups["x"].Value).Length > 5 ? m.Value : $"اگر {m.Groups["x"].Value.Trim()} {m.Groups["v"].Value}، ");
        // («… و هر کدام زودتر برداشت»: how a work of several is taken anyway)
        now = Sooner().Replace(now, " و ");
        if (NextStage().Matches(now).Count > 0) now = StageEnds().Replace(NextStage().Replace(now, "\n"), "${s}\n");
        var staged = false;
        now = string.Join('\n', now.Split('\n').Select(l => { var told = Line(l, names, !staged); staged |= l.Trim().Length > 0; return told; }));
        // («تأیید -> مدیر مالی» on each line: what is done, and by whom)
        if (now.Split('\n').Select(l => (Line: l, To: To(l, names))).ToList() is var lines && lines.Count(l => l.To is not null) is >= 2 and var arrows)
        {
            // (with no mark of their own they are counted, so that each is a stage)
            var block = lines.SkipWhile(l => l.To is null).TakeWhile(l => l.To is not null || l.Line.Trim().Length == 0).ToList();
            var (bare, n) = (block.Where(l => l.To is not null).All(l => Arrow().Match(l.Line).Groups["b"].Value.Trim().Length == 0) && arrows == block.Count(l => l.To is not null), 0);
            now = string.Join('\n', lines.Select(l => l.To is null ? l.Line : bare ? $"{++n}- {l.To.Trim()}" : l.To));
        }
        now = Told2(Notes(Blocks(now), names), names);
        var pieces = Pieces(now);
        var done = false;
        if (pieces.Count > 0 && From().Match(pieces[0].Said) is { Success: true } from && Somebody(from.Groups["p"].Value, names))
        {
            var rest = from.Groups["r"].Value.Trim();
            if (rest.Length == 0 && pieces.Count > 1 && He().IsMatch(pieces[1].Said)) { rest = pieces[1].Said.Trim(); pieces[0].End = pieces[1].End; pieces.RemoveAt(1); }
            (pieces[0].Said, done) = (rest.Length > 0 ? $"{from.Groups["p"].Value.Trim()} {He().Replace(rest, "", 1)}" : $"{from.Groups["p"].Value.Trim()} شروع می‌کند", true);
        }
        // («سه نقش داریم: درخواست‌کننده، تأییدکننده و مجری. …»: each of them is told of after it)
        foreach (var p in pieces.Where(p => Roles().IsMatch(p.Said)).ToList())
        {
            var each = Between().Split(Roles().Match(p.Said).Groups["l"].Value.Trim()).Where(x => x.Trim().Length > 1).ToList();
            if (each.Count < 2 || !each.All(x => pieces.Any(q => q != p && ComposerText.ContainsWords(q.Said, x)))) continue;
            if (p.End.Contains('\n') && pieces.IndexOf(p) is > 0 and var here) pieces[here - 1].End = pieces[here - 1].End.TrimEnd() + "\n";
            pieces.Remove(p);
            done = true;
        }
        for (var i = 0; i < pieces.Count; i++)
        {
            // («فرایند تحویل خودرو: مسئول فرم درخواست، کارمند است و …»: after its title)
            var over = "";
            if (Parse(pieces[i].Said, names) is not { Count: > 0 } all)
            {
                if (Title().Match(pieces[i].Said) is not { Success: true } title || Parse(pieces[i].Said[title.Length..], names) is not { Count: > 0 } under) continue;
                (over, all) = (title.Value, under);
            }
            var said = new List<string>();
            var left = false;
            foreach (var g in all)
            {
                if (Attach(pieces, i, g, names)) continue;
                if (Sentence(g, names) is { } sentence) said.Add(sentence);
                else left = true;
            }
            // (a stage by its number that no list has is read as it stands)
            if (left) continue;
            done = true;
            pieces[i].Said = over + string.Join(". ", said);
            if (over.Length > 0) continue;
            if (pieces[i].Said.Length == 0) pieces[i].End = pieces[i].End.Contains('\n') ? "\n" : "";
            // («مدیر مالی مسئول تأیید است. کارمند درخواست را ثبت می‌کند. …»: whose it is told before anything is done)
            else if (pieces.Take(i).All(p => p.Said.Trim().Length == 0) && all.All(g => !Asks(g.Stage)) && pieces.Skip(i + 1).Any(p => p.Said.Trim().Length > 0)) Later(pieces, i, all);
        }
        var made = done ? string.Concat(pieces.Select(p => p.Said + p.End)) : now;
        return made == text ? null : made;
    }

    /// <summary>A sentence in which works are given to people one after another.</summary>
    [GeneratedRegex(@"(?<=^|[.\n؛]\s{0,3})(?=[^\s.؛:\n()])(?<x>[^.؛:\n()]{12,300}?)(?=(?<e>)\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Several();
    [GeneratedRegex(@"^(?<w>[^\s].{2,60}?)\s+(?:هم\s+)?(?:با|بر\s+عهده(?:ٔ|ی|\u200cی)?|به\s+عهده(?:ٔ|ی|\u200cی)?|دست|کار|وظیفه(?:ٔ|ی|\u200cی)?)\s+(?:خود\s+)?(?<p>.{2,60}?)(?:\s+" + Is + @"|\u200cه)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheirPart();
    [GeneratedRegex(@"\((?<l>[^()\n]{2,300})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Listed();

    /// <summary>Each with what is theirs, as sentences; null where not all of the sentence is that, or where the works are of the kinds of something («صدور کارت نقدی با … و صدور کارت اعتباری با …»: <see cref="ChoiceText"/>).</summary>
    private static List<string>? Theirs(string said, string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var parts = Between().Split(said);
        // («چاپ کارت کار متصدی باجه است»: one alone; «… با متصدی است» is read as it stands)
        var one = said.Contains(" کار ", StringComparison.Ordinal) || said.Contains(" وظیفه", StringComparison.Ordinal);
        if (parts.Length < 2 && !one || !one && !said.Contains(" با ", StringComparison.Ordinal) && !said.Contains("عهده", StringComparison.Ordinal) && !said.Contains(" دست ", StringComparison.Ordinal)) return null;
        var each = new List<(string Who, string Work)>();
        var now = "";
        foreach (var part in parts)
        {
            // («اداره پشتیبانی و تدارکات»: one name)
            now = now.Length == 0 ? part.Trim() : $"{now} و {part.Trim()}";
            if (TheirPart().Match(now) is not { Success: true } m || StagesText.Work(m.Groups["w"].Value.Trim()) is null || !StagesText.Whole(m.Groups["p"].Value.Trim(), names)) continue;
            each.Add((m.Groups["p"].Value.Trim(), m.Groups["w"].Value.Trim()));
            now = "";
        }
        if (now.Length > 0 || each.Count < (one ? 1 : 2)) return null;
        var kinds = Listed().Matches(text).SelectMany(m => Between().Split(m.Groups["l"].Value).SelectMany(x => x.Split(" یا "))).Select(x => x.Trim()).Where(x => x.Length > 1).ToList();
        return each.Any(x => kinds.Any(k => ComposerText.ContainsWords(x.Work, k))) ? null : [.. each.Select(x => StagesText.Told(x.Who, x.Work, ""))];
    }

    /// <summary>What people leave out or say another way, put as whole sentences before anything else is looked for.</summary>
    private static string Everyday(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var now = text;
        // («تمدید بیمه‌نامه شعب با اداره پشتیبانی است. کارشناس پشتیبانی فرم … را پر می‌کند»: whose process it is, and what it is called)
        now = Owner().Replace(now, m => StagesText.Work(m.Groups["x"].Value.Trim()) is { } work && !Lexicon.Approve.Contains(work.Noun) && Somebody(m.Groups["p"].Value, names) ? $"عنوان فرایند: {m.Groups["x"].Value.Trim()}\n" : m.Value, 1);
        // («بررسی مدارک با کارشناس حقوقی است، صدور قرارداد با مسئول قراردادها و پرداخت با صندوق»)
        now = Several().Replace(now, m => Theirs(m.Groups["x"].Value, now, names) is { } each ? string.Join(". ", each) + (m.Groups["e"].Value.Length > 0 ? m.Groups["e"].Value : "") : m.Value);
        // («هر واحدی که بخواهد تجهیزات را خارج کند باید مجوز بگیرد. درخواست را مسئول واحد ثبت می‌کند …»: what it is for, before anybody does anything)
        now = Need().Replace(now, "", 1);
        // («درخواست را ثبت می‌کند و در آن نوع تجهیزات و شماره اموال را می‌آورد»)
        now = Brings().Replace(now, m => Between().Split(m.Groups["f"].Value).Any(x => Lexicon.IsData([.. ComposerText.Words(x).Select(Lexicon.Read)])) && !Sentential(m.Groups["f"].Value) ? $"و {m.Groups["f"].Value} را ثبت می‌کند" : m.Value);
        // («نگهبان ساعت خروج را ثبت می‌کند و موقع برگشت ساعت ورود را.»: the verb is said once)
        now = VerbOnce().Replace(now, m => Sentential(m.Groups["z"].Value) ? m.Value : $"{m.Groups["v"].Value} و {m.Groups["z"].Value} را {m.Groups["w"].Value}");
        // («نگهبان موقع خروج ساعت خروج را ثبت می‌کند و موقع برگشت ساعت ورود را ثبت می‌کند»: once now and once then)
        now = Then2().Replace(now, m => Prefix(m.Groups["p"].Value, names) && StagesText.Whole(m.Groups["p"].Value.Trim(), names) ? $"{m.Groups["p"].Value} {m.Groups["x"].Value}. سپس {m.Groups["p"].Value} {m.Groups["y"].Value}" : m.Value);
        now = AtTime().Replace(now, m => StagesText.Whole(m.Groups["p"].Value.Trim(), names) ? m.Groups["p"].Value + " " : m.Value);
        // («کمیسیون تصمیم به فروش یا نگهداری می‌گیرد»، «بین فروش و نگهداری تصمیم می‌گیرد»: one of the two)
        now = Decides().Replace(now, m => Sentential(m.Groups["a"].Value) || Sentential(m.Groups["b"].Value) ? m.Value : $"تصمیم ({m.Groups["a"].Value.Trim()}، {m.Groups["b"].Value.Trim()}) را ثبت می‌کند");
        return now;
    }

    [GeneratedRegex(@"^\s*(?<x>[^\s.،؛:\n][^.،؛:\n]{3,60}?)\s+(?:با|بر\s+عهده(?:ٔ|ی|\u200cی)?|به\s+عهده(?:ٔ|ی|\u200cی)?|کار|وظیفه(?:ٔ|ی|\u200cی)?|در\s+حوزه(?:ٔ|ی|\u200cی)?)\s+(?<p>(?:اداره|واحد|بخش|دایره|معاونت|مدیریت|دبیرخانه|حوزه)\s[^.،؛:\n]{2,50}?)\s+" + Is + @"\s*\.\s*(?=[^.\n]{5,400}(?:ثبت|وارد|پر|تکمیل|نویسد))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Owner();
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?:تصمیم\s+به\s+(?<a>[^\s.،؛:\n()][^.،؛:\n()]{1,30}?)\s+یا\s+(?:به\s+)?(?<b>[^\s.،؛:\n()][^.،؛:\n()]{1,30}?)|(?:درباره(?:ٔ|ی|\u200cی)?\s+|در\s+مورد\s+)?بین\s+(?<a>[^\s.،؛:\n()][^.،؛:\n()]{1,30}?)\s+و\s+(?<b>[^\s.،؛:\n()][^.،؛:\n()]{1,30}?)\s+تصمیم)\s+(?:می[\s\u200c]?گیرن?د|بگیرن?د|می[\s\u200c]?گیره|بگیره)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Decides();

    /// <summary>«همان معیارها را نمره می‌دهد»، «همان امتیازها را دوباره وارد می‌کند»: a mark of theirs for each, in the words the rest of the reading knows. (After the forms' names are out of the way.)</summary>
    public static string Marks(string text) => MarksOver().Replace(SameMarks().Replace(text, "به ${x} "), "به همان موارد امتیاز می‌دهد");

    /// <summary>
    /// «مرحله ۲ / انجام‌دهنده: مدیر مالی / عملیات: تأیید یا رد»: what is done goes to the stage's own line («مرحله ۲: تأیید»), and whoever does it is «مسئول» by every word for it.
    /// </summary>
    private static string Blocks(string text)
    {
        if (!Does().IsMatch(text) && !Hands().IsMatch(text)) return text;
        var lines = text.Split('\n').ToList();
        var stage = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (Opening().Match(lines[i]) is { Success: true }) { stage = i; continue; }
            if (lines[i].Trim().Length == 0) { stage = -1; continue; }
            if (Hands().Match(lines[i]) is { Success: true } hands) { lines[i] = $"{hands.Groups["b"].Value}مسئول: {hands.Groups["r"].Value}"; continue; }
            if (stage < 0 || Does().Match(lines[i]) is not { Success: true } does) continue;
            var (work, title) = (does.Groups["r"].Value.Trim().TrimEnd('.'), Opening().Match(lines[stage]));
            if (YesOrNo().IsMatch(work)) work = "تأیید";
            if (StagesText.Work(work) is null) continue;
            // (a stage with a title of its own keeps it: «مرحله ۲: بررسی مالی / عملیات: تأیید»)
            if (title.Groups["t"].Value.Trim().Length > 0 && StagesText.Work(title.Groups["t"].Value.Trim()) is null) continue;
            if (title.Groups["t"].Value.Trim().Length == 0) lines[stage] = $"{title.Groups["m"].Value.TrimEnd(' ', ':', '：', '-', '–', '.', ')')}: {work}";
            lines.RemoveAt(i--);
        }
        return string.Join('\n', lines);
    }

    [GeneratedRegex(@"^(?<b>[^\S\n]*(?:[-–•▪●*]\s*)?)(?:انجام[\s\u200c]?دهنده|اقدام[\s\u200c]?کننده|مجری|متولی|مسئول\s+(?:انجام|اجرا|مرحله)|assignee)\s*[:：]\s*(?<r>\S.*)$", RegexOptions.IgnoreCase | RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Hands();
    [GeneratedRegex(@"^[^\S\n]*(?:[-–•▪●*]\s*)?(?:عملیات|اقدام|کار|وظیفه|شرح\s+وظیفه|نوع\s+کار)\s*[:：]\s*(?<r>\S.*)$", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Does();
    [GeneratedRegex(@"^\s*(?<m>(?:" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?" + Nth + @"|\(?[0-9۰-۹]{1,2}\s*[.)\-–])\s*[:：\-–.)]?)\s*(?<t>.*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Opening();

    /// <summary>
    /// «کارشناس امنیت: ارزیابی ریسک (کم، متوسط، زیاد)، نظر»، «اگر ریسک زیاد بود مدیر فناوری: تأیید»: a line for each somebody, what they do and what they enter — each a sentence. Only where two of them
    /// at least are told so.
    /// </summary>
    private static string Notes(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        // («۱) متقاضی: … ۲) مدیر مستقیم: …» on one line)
        var lines = text.Split('\n').SelectMany(l => Apart(l, names)).ToList();
        var told = lines.Select(l => Note(l, names)).ToList();
        return told.Count(x => x is not null) < 2 ? text : string.Join('\n', lines.Select((l, i) => told[i] ?? l));
    }

    private static IEnumerable<string> Apart(string line, IReadOnlyList<(string Kind, string Name)> names)
    {
        var marks = new List<Match>();
        foreach (Match m in Counted().Matches(line)) if (Number(m.Groups["n"].Value) == marks.Count + 1) marks.Add(m);
        if (marks.Count < 2) return [line];
        var parts = marks.Select((m, i) => line[m.Index..(i + 1 < marks.Count ? marks[i + 1].Index : line.Length)].Trim()).ToList();
        if (parts.Count(p => Note(p, names) is not null) * 2 < parts.Count) return [line];
        return line[..marks[0].Index].Trim() is { Length: > 0 } before ? [before, .. parts] : parts;
    }

    [GeneratedRegex(@"^(?<b>\s*(?:[-–—•▪●*]\s*|\(?[0-9۰-۹]{1,2}\s*[.)\-–]\s*|" + StageWord + @"[\s\u200c]*" + Nth + @"\s*[:：\-–]\s*)?)(?<p>[^\s:：\n(«][^:：\n(«]{1,139}?)\s*(?:(?<k>\((?:فقط\s+)?(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که|وقتی)\s[^()\n]{3,100}\))\s*)?[:：]\s*(?<r>\S[^\n]{0,598}?\S)\s*(?:[.؛]\s*)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Colon();
    [GeneratedRegex(@"^(?<p>[^\s()][^()]{1,79}?)\s*(?:[،,]\s*)?\(?(?:هم\s+)?(?:(?:فقط|تنها)\s+)?(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که|وقتی(?:\s+که)?)\s+(?<c>[^\s()][^()]{2,99}?)\)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhoIf();
    [GeneratedRegex(@"^(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که|وقتی)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex If();
    [GeneratedRegex(@"\s*\((?<c>(?:فقط\s+)?(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که|وقتی)\s[^()]{3,100})\)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IfLast();
    [GeneratedRegex(@"\s*[\(،,؛\-–]\s*(?:در\s+صورت\s+(?:رد|عدم\s+(?:تأیید|تایید|موافقت)|مخالفت)|(?:اگر|اگه)\s+(?:رد|مخالفت)\s+(?:شد|شود|کرد|کند)|رد(?:\s+شد)?\s*[:：=])\s*[،,:：]?\s*(?:(?:برگشت|بازگشت|برگردد|بازگردد|عودت|ارجاع|برود)\s+به\s+(?<p>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,6})|(?:پایان|خاتمه|اتمام|بستن|بایگانی)(?:\s+(?:کار|فرایند|پرونده|درخواست))?)\s*\)?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Refused();
    [GeneratedRegex(@"^(?:(?:مهلت|حداکثر|ظرف|طی)\s*:?\s*)(?<d>.*(?:روز|ساعت|هفته|دقیقه|ماه).*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Within();
    [GeneratedRegex(@"^(?<w>[^()]+?)\s*\((?<i>[^()]+)\)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bracketed();

    /// <summary>A line «who: what» as a sentence; null when it is none.</summary>
    private static string? Note(string line, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (Colon().Match(line) is not { Success: true } colon) return null;
        var (who, rest, when) = (colon.Groups["p"].Value.Trim(), colon.Groups["r"].Value.Trim(), "");
        // («مدیر مالی فقط وقتی مبلغ از ۵۰ میلیون تومان بیشتر است: تأیید»، «مدیر مالی (اگر مبلغ بیشتر از … بود): تأیید»)
        if (WhoIf().Match(who + (colon.Groups["k"].Success ? " " + colon.Groups["k"].Value : "")) is { Success: true } whom && StagesText.Whole(whom.Groups["p"].Value.Trim(), names) && Verbal(whom.Groups["c"].Value))
            (who, when) = (whom.Groups["p"].Value.Trim(), $"اگر {whom.Groups["c"].Value.Trim()}، ");
        else if (colon.Groups["k"].Success) return null;
        if (If().IsMatch(who))
        {
            // (the name is the longest at its end)
            var words = who.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var from = Enumerable.Range(2, Math.Max(0, words.Length - 2)).FirstOrDefault(n => StagesText.Whole(string.Join(' ', words.Skip(n)).Trim('،', ','), names) && Verbal(string.Join(' ', words.Take(n)).TrimEnd('،', ',')), -1);
            if (from < 0) return null;
            (when, who) = (string.Join(' ', words.Take(from)).TrimEnd('،', ',') + "، ", string.Join(' ', words.Skip(from)).Trim('،', ','));
        }
        if (ComposerText.Words(who) is not { Length: > 0 and <= 7 } called || Lexicon.Keys.Any(k => k.Words.Any(w => w.SequenceEqual(called))) || called is ["مسوول" or "نقش" or "متولی"]) return null;
        // («انبار، فناوری اطلاعات و حراست: هم‌زمان تحویل وسایل را تأیید می‌کنند»: a sentence of theirs)
        if (Verbal(rest) && Sentential(rest) && Ending(rest) && !If().IsMatch(rest) && Somebody(who, names) && !Prefix(string.Join(' ', rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6)), names)) return $"{colon.Groups["b"].Value}{when}{who} {rest}";
        if (!StagesText.Whole(who, names)) return null;
        var then = "";
        // («تأیید (در صورت رد، برگشت به کارشناس آموزش)»)
        if (Refused().Match(rest) is { Success: true } refused)
            (then, rest) = (refused.Groups["p"].Success ? $". در صورت رد به {refused.Groups["p"].Value.Trim()} برمی‌گردد" : ". در صورت رد پرونده بسته می‌شود", rest[..refused.Index]);
        else if (IfLast().Match(rest) is { Success: true } last && when.Length == 0)
        {
            // («تأیید (اگر رد شد برگردد به کارشناس آموزش)»: what comes of it, a sentence of its own)
            var (told, verb) = (last.Groups["c"].Value, ComposerText.Words(last.Groups["c"].Value).Select(Lexicon.Read).ToList() is var w ? w.FindIndex(x => Lexicon.Finite.Contains(x) && !Lexicon.NounVerbs.Contains(x) || Lexicon.JoinedVerb(x)) : -1);
            if (verb >= 0 && w.Skip(verb + 1).Any(x => Lexicon.Finite.Contains(x) && !Lexicon.NounVerbs.Contains(x) || Lexicon.JoinedVerb(x))) then = ". " + told;
            else when = told + "، ";
            rest = rest[..last.Index];
        }
        var (works, fields, within) = (new List<string>(), new List<string>(), "");
        foreach (var item in Items(rest))
        {
            if (Within().Match(item) is { Success: true } due) { within = $"ظرف {due.Groups["d"].Value.Trim()} "; continue; }
            if (YesOrNo().IsMatch(item)) { works.Add("تأیید"); continue; }
            // (a sentence is read as it stands, and whose approval how much needs too)
            if (Sentential(item) || Limit().IsMatch(item)) return null;
            var (bare, inside) = Bracketed().Match(item) is { Success: true } b ? (b.Groups["w"].Value.Trim(), b.Groups["i"].Value.Trim()) : (item, null);
            var data = Lexicon.IsData([.. ComposerText.Words(bare).Select(Lexicon.Read)]);
            if (StagesText.Work(bare) is { } work && !(data && works.Count + fields.Count > 0) && !(data && work.Words >= ComposerText.Words(bare).Length && !Lexicon.Approve.Contains(work.Noun)))
            {
                if (ComposerText.Words(bare) is ["تکمیل" or "پر", "فرم", ..]) return null;
                works.Add(bare);
                if (inside is null) continue;
                // («بررسی مدارک (۳ روز کاری)»)
                if (Length().Match(inside) is { Success: true } takes) { within = $"ظرف {takes.Groups["d"].Value.Trim()} "; continue; }
                // («ثبت درخواست (عنوان، مبلغ)»: what is entered; «ارزیابی ریسک (کم، متوسط، زیاد)»: what it may be)
                var listed = Items(inside);
                var thing = string.Join(' ', bare.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(work.Words));
                if (listed.Count(x => Lexicon.IsData([.. ComposerText.Words(x).Select(Lexicon.Read)]) || LabelTypes.Of(x) is not null) * 2 >= listed.Count) fields.AddRange(listed);
                else if (thing.Length > 0 && listed.Count > 1) fields.Add($"{thing} ({inside})");
                else return null;
                continue;
            }
            fields.Add(item);
        }
        if (works.Count + fields.Count == 0) return null;
        // (one word nobody enters: «مدیر مالی: مهم»)
        if (works.Count == 0 && fields.Count == 1 && !Lexicon.IsData([.. ComposerText.Words(Bracketed().Match(fields[0]) is { Success: true } only ? only.Groups["w"].Value : fields[0]).Select(Lexicon.Read)])) return null;
        var said = works.Count > 0 ? StagesText.Told(who, string.Join(" و ", works), "") : who;
        if (within.Length > 0) said = $"{who} {within}{said[who.Length..].TrimStart()}";
        return $"{colon.Groups["b"].Value}{when}{said}{(fields.Count == 0 ? "" : $"{(works.Count > 0 ? " و" : "")} فرم را پر می‌کند: {string.Join("، ", fields)}")}{then}";
    }

    [GeneratedRegex(@"^(?:مهلت|حداکثر|ظرف|طی)?\s*:?\s*(?<d>(?:[0-9۰-۹]+|یک|دو|سه|چهار|پنج|شش|هفت|ده)\s*(?:روز|ساعت|هفته|دقیقه|ماه)(?:\s*(?:کاری|اداری))?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Length();
    [GeneratedRegex(@"(?:تومان|تومن|ریال|میلیون|میلیارد)|(?<![\p{L}\u200c])(?:بالاتر|بیشتر|کمتر|پایین[\s\u200c]?تر|بالای|زیر|تا\s+سقف)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Limit();

    /// <summary>The last word is a verb.</summary>
    private static bool Ending(string said) => ComposerText.Words(said) is [.., var last] && Lexicon.Read(last) is var w && (Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.JoinedVerb(w));

    private static bool Sentential(string item) => ComposerText.Words(item).Select(Lexicon.Read).Any(w => Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || w is "را" or "که" or "اگر");

    /// <summary>The parts of a list between its commas, none of them inside brackets.</summary>
    private static List<string> Items(string list)
    {
        var parts = new List<string>();
        var (depth, from) = (0, 0);
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && list[i] is '،' or ',' or '؛' or '+') { parts.Add(list[from..i]); from = i + 1; }
        }
        parts.Add(list[from..]);
        return [.. parts.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }

    /// <summary>One line of a list with whose it is in it: «مرحله ۱: ثبت درخواست، مسئول: کارمند، فرم: …» → «مرحله ۱: ثبت درخواست توسط کارمند، فرم: …».</summary>
    private static string Line(string line, IReadOnlyList<(string Kind, string Name)> names, bool first)
    {
        // («شروع: کارشناس خرید (نام شرکت، شناسه ملی)»)
        if (first && Begins().Match(line) is { Success: true } begins && Somebody(begins.Groups["p"].Value, names))
        {
            var fields = begins.Groups["f"].Success ? begins.Groups["f"].Value : begins.Groups["r"].Success ? begins.Groups["r"].Value : "";
            fields = ItsForm().Match(fields) is { Success: true, Length: > 0 } its && its.Length < fields.Length ? fields[its.Length..] : fields;
            if (!Sentential(fields)) return $"{begins.Groups["b"].Value}{begins.Groups["p"].Value.Trim()} {(fields.Trim().Length > 0 ? $"فرم را پر می‌کند: {fields.Trim()}" : "درخواست را ثبت می‌کند")}{begins.Groups["e"].Value}";
        }
        if (Keyed().Match(line) is { Success: true } keyed && StagesText.Work(keyed.Groups["w"].Value.Trim()) is not null && Somebody(keyed.Groups["p"].Value, names))
            return $"{keyed.Groups["b"].Value}{keyed.Groups["w"].Value.Trim()} توسط {keyed.Groups["p"].Value.Trim()}{Form(keyed.Groups["r"].Value)}";
        // (one match of the line for the three readings of it)
        var stageLine = Quoted().Match(line);
        if (stageLine is { Success: true } asks && (first || asks.Groups["w"].Value.Trim() != "ثبت") && Asks2().IsMatch(asks.Groups["w"].Value.Trim()) && Somebody(asks.Groups["p"].Value, names)) return $"{asks.Groups["b"].Value}ثبت درخواست توسط {asks.Groups["p"].Value.Trim()}{Form(asks.Groups["r"].Value)}";
        // («مرحله رسید: مسئولش متقاضی، تأیید دریافت»: the work is told after who)
        if (stageLine is { Success: true } late && StagesText.Work(late.Groups["w"].Value.Trim()) is null && StagesText.Work(late.Groups["r"].Value.Trim().TrimEnd('.')) is not null && Somebody(late.Groups["p"].Value, names)) return $"{late.Groups["b"].Value}{late.Groups["r"].Value.Trim().TrimEnd('.')} توسط {late.Groups["p"].Value.Trim()}";
        if (stageLine is { Success: true } quoted && StagesText.Work(quoted.Groups["w"].Value.Trim()) is not null && Somebody(quoted.Groups["p"].Value, names))
            return $"{quoted.Groups["b"].Value}{quoted.Groups["w"].Value.Trim()} توسط {quoted.Groups["p"].Value.Trim()}{Form(quoted.Groups["r"].Value)}";
        return line;

        static string Form(string rest) => rest.Trim().TrimEnd('.') is not { Length: > 0 } r || YesOrNo().IsMatch(r) ? "" : ItsForm().Match(r) is { Success: true, Length: > 0 } form && form.Length < r.Length ? "، فرم: " + r[form.Length..]
            // («کارشناس فنی، امتیاز فنی از ۱۰۰ و توضیحات»: what is entered, though no form is named)
            : (StagesText.Work(r) is null && !Sentential(r) && Between().Split(r).Count(x => Lexicon.IsData([.. ComposerText.Words(x).Select(Lexicon.Read)])) * 2 >= Between().Split(r).Length ? "، فرم: " : "، ") + r;
    }

    [GeneratedRegex(@"^(?:درخواست|ثبت|شروع|آغاز|تقاضا|ثبت\s+اولیه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asks2();
    [GeneratedRegex(@"^(?<b>\s*(?:[^.:\n]{3,60}\.\s+)?(?:[-–—•▪●*]\s*)?)(?:شروع|آغاز)(?:\s+(?:فرایند|فرآیند|کار|با))?\s*[:：]\s*(?<p>[^،,؛:()\n]{2,60}?)\s*(?:\((?<f>[^()\n]{2,300})\)|[،,]\s*(?<r>[^.\n]{2,300}?))?\s*(?<e>[.؛]?\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Begins();
    /// <summary>«مرحله درخواست: … . مرحله تأیید: … .» on one line.</summary>
    [GeneratedRegex(@"(?<=[.؛])[ \t]+(?=" + StageWord + @"\s+[^.\n:：]{2,60}[:：]\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NextStage();

    /// <summary>«مرحله ارزیابی مالی: کارشناس مالی، امتیاز مالی. این دو …»: what is said after the last of them.</summary>
    [GeneratedRegex(@"(?<=^|\n)(?<s>[ \t]*" + StageWord + @"\s+[^.\n:：]{2,60}[:：]\s[^.\n]{2,300}[.؛])[ \t]+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageEnds();

    private static string? To(string line, IReadOnlyList<(string Kind, string Name)> names) =>
        Arrow().Match(line) is { Success: true } to && StagesText.Work(to.Groups["w"].Value.Trim()) is not null && Somebody(to.Groups["p"].Value, names) ? $"{to.Groups["b"].Value}{to.Groups["w"].Value.Trim()} توسط {to.Groups["p"].Value.Trim()}{(to.Groups["r"].Success ? " " + to.Groups["r"].Value : "")}" : null;

    /// <summary>«فرایند چهار مرحله دارد: ثبت درخواست، بررسی مدارک، تأیید و پرداخت. مسئول مرحله اول …»: a line for each stage, where they are spoken of by their number.</summary>
    private static string Told2(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (Told().Match(text) is not { Success: true } told) return text;
        var after = text[(told.Index + told.Length)..];
        var most = Patterns.Matches(after, StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + Nth + @")(?![\p{L}\u200c])").Select(m => Number(m.Groups["n"].Value)).DefaultIfEmpty(0).Max();
        if (most < 2) return text;
        var list = told.Groups["l"].Value.Trim();
        var marks = new List<Match>();
        foreach (Match m in Counted().Matches(list)) if (Number(m.Groups["n"].Value) == marks.Count + 1) marks.Add(m);
        var items = marks.Count >= 2 ? [.. marks.Select((m, i) => list[(m.Index + m.Length)..(i + 1 < marks.Count ? marks[i + 1].Index : list.Length)].Trim().TrimEnd('،', '؛', '-', '–', ' '))] : StagesText.Split(list);
        // («…، تأیید و پرداخت»: as many as are spoken of)
        if (items.Count == most - 1 && Between().Matches(items[^1]) is { Count: 1 } and && StagesText.Work(items[^1][..and[0].Index]) is not null && StagesText.Work(items[^1][(and[0].Index + and[0].Length)..]) is not null)
            items = [.. items.SkipLast(1), items[^1][..and[0].Index], items[^1][(and[0].Index + and[0].Length)..]];
        if (items.Count < most || !items.All(x => StagesText.Work(x) is not null)) return text;
        return text[..told.Index] + told.Groups["i"].Value.TrimEnd() + ":\n" + string.Join('\n', items.Select((x, i) => $"{i + 1}- {x}")) + "\n" + after.TrimStart();
    }

    /// <summary>What a sentence says of whose the steps are, each of them; null when it says anything else.</summary>
    private static List<Given>? Parse(string said, IReadOnlyList<(string Kind, string Name)> names)
    {
        var s = said.Trim();
        if (s.Length is < 6 or > 700 || !Any().IsMatch(s) || When().IsMatch(s)) return null;
        // («مسئول تأیید رئیس شعبه، بررسی کارشناس حقوقی و پرداخت مدیر مالی است»: whose it is, said once for all of them)
        var once = Patterns.Match(s, "^" + Head + @"(?>\s+)").Value;
        if (once.Length > 0 && Each(s, once, names) is { } several) return several;
        return One(s, null, names) is { } one ? [one] : Each(s, once, names);
    }

    /// <summary>Several of them in one sentence.</summary>
    /// <param name="once">«مسئول», where it is said of the first alone.</param>
    private static List<Given>? Each(string s, string once, IReadOnlyList<(string Kind, string Name)> names)
    {
        // («مسئول مرحله اول کارمند، مسئول مرحله دوم کارشناس و … است»، «تأیید را به مدیر مالی بسپار و خرید را به کارپردازان»: the verb is said once)
        var cuts = Between().Matches(s).ToList();
        if (cuts.Count is 0 or > 24) return null;
        var found = new List<Given>();
        var from = 0;
        string? verb = null;
        for (var i = 0; i <= cuts.Count; i++)
        {
            var part = s[from..(i < cuts.Count ? cuts[i].Index : s.Length)];
            // («… | مرحله دوم مسئول تدارکات، | … و مرحله چهارم کارپردازان است»)
            var given = One(part, verb, names) ?? (found.Count > 0 && once.Length > 0 ? One(once + part.TrimStart(), verb, names) : null);
            if (given is null) continue;
            if (Patterns.Match(part, @"\s(?<v>" + Gives + @")\s*$", RegexOptions.IgnoreCase) is { Success: true } gives) verb = gives.Groups["v"].Value;
            found.Add(given);
            from = i < cuts.Count ? cuts[i].Index + cuts[i].Length : s.Length;
        }
        return found.Count > 1 && from == s.Length ? found : null;
    }

    private static Given? One(string said, string? verb, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (verb is not null && Patterns.IsMatch(said, @"\s(?:را|رو)\s+(?:هم\s+)?به\s")) said = said.TrimEnd() + " " + verb;
        if (Which().Match(said) is { Success: true } which && Stage(which.Groups["s"].Value) && Somebody(which.Groups["p"].Value, names)) return Make(which, which.Groups["s"].Value, which.Groups["p"].Value);
        if (Handed().Match(said) is { Success: true } handed && (Stage(handed.Groups["s"].Value) || Numbered(handed.Groups["s"].Value)) && Somebody(handed.Groups["p"].Value, names)) return Make(handed, handed.Groups["s"].Value, handed.Groups["p"].Value);
        if (ToHim().Match(said) is { Success: true } him && Verbal(him.Groups["t"].Value) && Somebody(him.Groups["p"].Value, names)) return new("", OneOf(him.Groups["p"].Value.Trim(), names), him.Groups["l"].Value.TrimStart(), him.Groups["t"].Value.Trim());
        if (InHand().Match(said) is { Success: true } hand && (Stage(hand.Groups["s"].Value) || Numbered(hand.Groups["s"].Value)) && Verbal(hand.Groups["t"].Value) && Somebody(hand.Groups["p"].Value, names)) return new(Numbered(hand.Groups["s"].Value) ? "" : hand.Groups["s"].Value.Trim(), hand.Groups["p"].Value.Trim(), hand.Groups["l"].Value.TrimStart(), hand.Groups["t"].Value.Trim());
        if (Doing().Match(said) is { Success: true } doing && Somebody(doing.Groups["p"].Value, names) && (doing.Groups["s"].Success || doing.Groups["t"].Success)) return doing.Groups["s"].Success ? Make(doing, doing.Groups["s"].Value, doing.Groups["p"].Value)
            : Verbal(doing.Groups["t"].Value) ? new("", doing.Groups["p"].Value.Trim(), doing.Groups["l"].Value.TrimStart(), doing.Groups["t"].Value.Trim()) : null;
        if (Task().Match(said) is { Success: true } task && Verbal(task.Groups["t"].Value) && Somebody(task.Groups["p"].Value, names)) return new("", task.Groups["p"].Value.Trim(), task.Groups["l"].Value.TrimStart(), task.Groups["t"].Value.Trim());
        if (Done().Match(said) is { Success: true } does && (Stage(does.Groups["s"].Value) || Numbered(does.Groups["s"].Value)) && Somebody(does.Groups["p"].Value, names)) return Make(does, does.Groups["s"].Value, does.Groups["p"].Value);
        if (Bears().Match(said) is { Success: true } bears && Stage(bears.Groups["s"].Value) && Somebody(bears.Groups["p"].Value, names)) return Make(bears, bears.Groups["s"].Value, bears.Groups["p"].Value);
        if (By().Match(said) is { Success: true } by && Stage(by.Groups["s"].Value) && Somebody(by.Groups["p"].Value, names)) return Make(by, by.Groups["s"].Value, by.Groups["p"].Value);
        if (OfHim().Match(said) is { Success: true } his && Somebody(his.Groups["p"].Value, names)) return Make(his, his.Groups["s"].Value, his.Groups["p"].Value);
        foreach (var how in new[] { Responsible(), Placed() })
        {
            if (how.Match(said) is not { Success: true } m) continue;
            // (where the stage ends and the name begins: the longest name)
            var both = m.Groups["m"].Value.Trim();
            for (var cut = both.IndexOf(' '); cut > 0; cut = both.IndexOf(' ', cut + 1))
            {
                var (stage, who) = (both[..cut].Trim(' ', '،', ',', ':'), With().Replace(both[cut..].Trim(' ', '،', ',', ':'), "", 1));
                if ((Stage(stage) || Numbered(stage) || This().IsMatch(stage) || OfForm().IsMatch(stage)) && Somebody(who, names)) return Make(m, stage, who);
            }
        }
        return null;

        // (what comes after it is what they do there, or their form; anything else is another of them)
        static Given? Make(Match m, string stage, string who) => m.Groups["t"].Success && !(Verbal(m.Groups["t"].Value) && !Another2().IsMatch(m.Groups["t"].Value) || WithForm().IsMatch(m.Groups["t"].Value.Trim())) ? null
            : new(stage.Trim(' ', '،', ','), who.Trim(), m.Groups["l"].Value.TrimStart(), m.Groups["t"].Success ? m.Groups["t"].Value.Trim() : null);
    }

    /// <summary>«کارشناسان کارت», whom the organisation has no such group of: one of them is «کارشناس کارت».</summary>
    private static string OneOf(string who, IReadOnlyList<(string Kind, string Name)> names)
    {
        var n = ComposerText.Norm(who);
        if (names.Any(x => ComposerText.ContainsWords(x.Name, n) || ComposerText.ContainsWords(n, x.Name))) return who;
        return Plural().Replace(who, "${w}", 1);
    }

    [GeneratedRegex(@"^(?<w>کارشناس|کارمند|متصدی|بازرس|مدیر|معاون|همکار|حسابدار|مأمور|مامور|کارپرداز|تکنسین|مسئول|پزشک|کارگر)(?:ان|ین|ها|[\u200c]ها|[\u200c]?یان)(?=\s|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Plural();
    [GeneratedRegex(@"^(?:با|بر\s+عهده(?:ٔ|ی|\u200cی)?|به\s+عهده(?:ٔ|ی|\u200cی)?|مال)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex With();
    /// <summary>«… و مسئول پرداخت خزانه است»، «… و مرحله سوم با مدیر مالی است».</summary>
    [GeneratedRegex(@"^\s*(?:" + Head + @"|مسئولیت|" + StageWord + @")\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Another2();

    private static bool Numbered(string stage) => ByNumber().IsMatch(stage.Trim());

    /// <summary>The words name a work («مرحله «تأیید نهایی»»، «بررسی مدارک»).</summary>
    private static bool Stage(string stage) => !This().IsMatch(stage.Trim()) && Bare().Match(stage.Trim()) is { Success: true } bare && !Numbered(stage) && StagesText.Work(bare.Groups["w"].Value.Trim()) is not null && bare.Groups["w"].Value.Split(' ').Length <= 8;

    private static bool Asks(string stage) => Numbered(stage) || ComposerText.Words(stage).Any(w => w is "درخواست" or "شروع" or "تقاضا" or "اغاز");

    private static bool Somebody(string who, IReadOnlyList<(string Kind, string Name)> names) => Self().Replace(who.Trim(), "", 1) is { Length: > 1 } w && !Another().IsMatch(w) && (StagesText.Whole(w, names) || StagesText.Titled(w) || Between().Split(w) is { Length: > 1 and <= 4 } several && several.All(x => StagesText.Whole(x, names)));

    [GeneratedRegex(@"^خود\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Self();
    /// <summary>«کارمند، مسئول مرحله دوم …»: the next of them.</summary>
    [GeneratedRegex(StageWord + @"(?![\p{L}\u200c])|[،,]\s*" + Head + @"\s|\sو\s+" + Head + @"\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Another();

    /// <summary>The name the words begin with, the longest; null for none.</summary>
    private static string? First(string words, IReadOnlyList<(string Kind, string Name)> names)
    {
        var each = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(1, each.Length).Reverse().Select(n => string.Join(' ', each.Take(n))).FirstOrDefault(x => StagesText.Whole(x, names));
    }

    /// <summary>The words begin with somebody's name.</summary>
    private static bool Prefix(string words, IReadOnlyList<(string Kind, string Name)> names)
    {
        var each = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Enumerable.Range(1, each.Length).Any(n => StagesText.Whole(string.Join(' ', each.Take(n)), names));
    }

    /// <summary>What they do, in a sentence; null for a stage that is only counted.</summary>
    private static string? Sentence(Given g, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (g.Stage.Length == 0 || Numbered(g.Stage))
            // («مرحله اول را خود کارمند انجام می‌دهد و فرمی دارد با فیلدهای مبلغ و تعداد اقساط»)
            return g.Tail is { } itsForm && WithForm().Match(itsForm) is { Success: true } has ? $"{g.Lead}{g.Who} فرم را پر می‌کند: {has.Groups["f"].Value.Trim()}" : g.Tail is { } does && Verbal(does) ? $"{g.Lead}{g.Who} {does}" : null;
        if (This().IsMatch(g.Stage)) return null;
        // («مسئول فرم درخواست خودرو، کارمند است و باید مقصد و تاریخ را پر کند»)
        if (OfForm().Match(g.Stage) is { Success: true } form)
            return g.Tail is { } fills && FillsIn().Match(fills) is { Success: true } f ? $"{g.Lead}{g.Who} فرم «{form.Groups["n"].Value.Trim()}» را پر می‌کند: {f.Groups["f"].Value.Trim()}" : $"{g.Lead}{g.Who} فرم «{form.Groups["n"].Value.Trim()}» را پر می‌کند{(g.Tail is { } more ? " و " + more : "")}";
        var work = Bare().Match(g.Stage).Groups["w"].Value.Trim();
        var said = g.Lead + StagesText.Told(g.Who, work, "");
        if (g.Tail is not { } tail) return said;
        if (WithForm().Match(tail) is { Success: true } with) return $"{said} و فرم را پر می‌کند: {with.Groups["f"].Value.Trim()}";
        // («تأیید را به مدیر مالی بسپار تا بررسی و تأیید کند»: the same work in other words)
        return !Verbal(tail) ? said : Same(work, tail) ? $"{g.Lead}{g.Who} {tail}" : $"{said} و {tail}";
    }

    private static bool Verbal(string said) => ComposerText.Words(said).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.JoinedVerb(w));

    private static bool Same(string work, string tail) => StagesText.Work(work) is { } w && ComposerText.Words(tail).Select(Lexicon.Read).Any(x => x == Lexicon.Read(w.Noun) || Lexicon.Approve.Contains(x) && Lexicon.Approve.Contains(w.Noun) || Lexicon.Review.Contains(x) && Lexicon.Review.Contains(w.Noun));

    /// <summary>Put beside what is said to be done there: the stage of a list, the sentence with the work and no doer, the sentence before («این مرحله»). False where there is none.</summary>
    private static bool Attach(List<Piece> pieces, int at, Given g, IReadOnlyList<(string Kind, string Name)> names)
    {
        var tail = g.Tail is { } t && WithForm().Match(t) is { Success: true } with ? "، فرم: " + with.Groups["f"].Value.Trim() : null;
        if (g.Stage.Length == 0 || g.Tail is not null && tail is null && !Numbered(g.Stage)) return false;
        if (This().IsMatch(g.Stage))
        {
            if (pieces.Take(at).LastOrDefault(p => p.Said.Trim().Length > 0) is not { } before) return false;
            if ((Doer(before.Said, names) ?? (before.Said.IndexOf(':') is > 0 and var title ? Doer(before.Said[(title + 1)..], names) : null)) is { } who) return ComposerText.Norm(who) == ComposerText.Norm(g.Who) || ComposerText.ContainsWords(who, g.Who) || ComposerText.ContainsWords(g.Who, who);
            if (Passive().Match(before.Said) is not { Success: true } passive) return false;
            before.Said = $"{before.Said[..passive.Index]} توسط {g.Who} {passive.Groups["v"].Value}";
            return true;
        }
        if (Numbered(g.Stage))
        {
            var n = Number(ByNumber().Match(g.Stage.Trim()).Groups["n"].Value);
            if (g.Tail is not null && tail is null) return false;
            var item = pieces.Take(at).Concat(pieces.Skip(at + 1)).FirstOrDefault(p => Mark().Match(p.Said) is { Success: true } mark && Number(mark.Groups["n"].Value) == n && StagesText.Work(p.Said[mark.Length..].Trim()) is not null);
            if (item is null) return false;
            item.Said = $"{item.Said.TrimEnd()} توسط {g.Who}{tail}";
            return true;
        }
        var work = Bare().Match(g.Stage).Groups["w"].Value.Trim();
        var words = ComposerText.Norm(work);
        foreach (var p in pieces)
        {
            if (p == pieces[at] || p.Said.Trim().Length == 0) continue;
            var body = Mark().Match(p.Said) is { Success: true } mark ? p.Said[mark.Length..] : p.Said;
            // («۳- تأیید»)
            if (body.Length < p.Said.Length && ComposerText.Norm(body) == words) { p.Said = $"{p.Said.TrimEnd()} توسط {g.Who}{tail}"; return true; }
            // («سپس درخواست تأیید می‌شود. مسئول تأیید مدیر مالی است»، «ابتدا درخواست بررسی و تأیید می‌شود | و سپس مبلغ پرداخت می‌شود»: in the part of the sentence that says it)
            if (tail is null && StagesText.Work(work) is { } w && w.Words >= ComposerText.Words(work).Length)
                foreach (Match done in PassiveIn().Matches(p.Said))
                {
                    if (Lexicon.Read(ComposerText.Words(done.Groups["n"].Value)[0]) != Lexicon.Read(w.Noun)) continue;
                    var part = Parts().Matches(p.Said[..done.Index]).LastOrDefault() is { } cut ? cut.Index + cut.Length : 0;
                    if (Doer(p.Said[part..(done.Index + done.Length)], names) is not null) continue;
                    p.Said = $"{p.Said[..done.Index]} توسط {g.Who} {p.Said[done.Groups["v"].Index..]}";
                    return true;
                }
        }
        return false;
    }

    [GeneratedRegex(@"^\s*(?:" + StageWord + @"[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + Nth + @")\s*[:：\-–.)،]|\(?(?<n>[0-9۰-۹]{1,2})\s*[)\-–.])\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Mark();

    /// <summary>What was told before anything is done stands before what comes «بعد از …» it, else after whoever starts.</summary>
    private static void Later(List<Piece> pieces, int at, List<Given> all)
    {
        var it = pieces[at];
        var nouns = all.Select(g => ComposerText.Norm(Bare().Match(g.Stage).Groups["w"].Value)).Where(x => x.Length > 0).ToList();
        var to = pieces.FindIndex(at + 1, p => After().Match(p.Said) is { Success: true } after && nouns.Any(n => ComposerText.Norm(after.Groups["w"].Value).StartsWith(n, StringComparison.Ordinal)));
        if (to < 0) to = pieces.FindIndex(at + 1, p => p.Said.Trim().Length > 0) + 1;
        if (to <= at + 1) return;
        if (pieces[to - 1].End.Trim().Length == 0 && !pieces[to - 1].End.Contains('\n')) pieces[to - 1].End = ". ";
        if (it.End.Trim().Length == 0 && !it.End.Contains('\n')) it.End = ". ";
        else if (!it.End.Contains('\n')) it.End = it.End.TrimEnd() + " ";
        pieces.RemoveAt(at);
        pieces.Insert(to - 1, it);
    }

    [GeneratedRegex(@"^\s*(?:بعد|پس)\s+از\s+(?<w>[^،,.\n]{2,50})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex After();

    /// <summary>Whoever a sentence says does it; null for nobody.</summary>
    private static string? Doer(string said, IReadOnlyList<(string Kind, string Name)> names)
    {
        var text = new ProcessText(said);
        if (text.Clauses.Count == 0) return null;
        var who = new ActorReader(text, names);
        return text.Clauses.Where(c => c is { HasVerb: true, IsCondition: false, IsTime: false }).Select(c => who.Performers(c).FirstOrDefault()?.Actor.Text).FirstOrDefault(x => x is not null);
    }

    /// <summary>The sentences and lines, each with what ends it.</summary>
    private static List<Piece> Pieces(string text)
    {
        var pieces = new List<Piece>();
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '\n' or '؟' or '?' or '!' or '؛') || text[i] == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])) continue;
            // («۱. ثبت درخواست»: the mark of a stage ends nothing)
            if (text[i] == '.' && text[from..i].Trim() is { Length: > 0 and <= 3 } mark && mark.All(c => char.IsDigit(c) || c == '(')) continue;
            var end = i + 1;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            pieces.Add(new Piece { Said = text[from..i], End = text[i..end] });
            from = end;
            i = end - 1;
        }
        if (from < text.Length) pieces.Add(new Piece { Said = text[from..], End = "" });
        return pieces;
    }
}
