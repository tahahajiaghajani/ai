using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Which form is filled in at which step, and what it holds, as people tell it (docs/spec/COMPOSER.md §2.1): «کارشناس خرید فرم استعلام قیمت را پر می‌کند که در آن نام فروشنده و قیمت هست»،
/// «فرم مأموریت (مقصد، تاریخ رفت) را ثبت می‌کند»، «دو فرم لازم است. فرم اول «ثبت شکایت» که مشتری پر می‌کند و شامل موضوع و شرح است. فرم دوم …»، a list of the forms before how it goes
/// («فرم‌ها: ۱- فرم درخواست وام (مبلغ، مدت) ۲- فرم ارزیابی (امتیاز)»), a form told in a sentence of its own. Each becomes one plain sentence where the form is filled in: whoever does it, the
/// form's name in quotes — so that no word of it is taken for a work or a person — and after a colon what it holds.
/// </summary>
internal static partial class FormsText
{
    private const string Form = @"(?:فرم|برگه|کاربرگ|پرسشنامه|پرسش[\u200c]نامه)(?:(?:شان|شون|اش|ش)(?![\p{L}\u200c]))?";
    private const string OrdinalWord = @"(?:اول|دوم|سوم|چهارم|پنجم|ششم|یک|دو|سه|چهار|پنج|شش|شماره[\s\u200c]*[0-9۰-۹]{1,2}|[0-9۰-۹]{1,2})";
    /// <summary>The verb of whoever fills it in.</summary>
    private const string Fills = @"(?:پر|تکمیل|ثبت|کامل|وارد|ارائه|ارسال)\s*(?:می[\s\u200c]?کنن?د|بکنن?د|کنن?د|می[\s\u200c]?نمایند?|نمایند?|می[\s\u200c]?کنه|می[\s\u200c]?کنن|بکنه|کنه|می[\s\u200c]?دهن?د|بدهن?د|دهن?د)(?![\p{L}\u200c])";
    private const string Filled = @"(?:پر|تکمیل|ثبت|کامل|وارد)\s*(?:می[\s\u200c]?شود|بشود|شود|می[\s\u200c]?گردد|گردد|می[\s\u200c]?شه|بشه|شه)(?![\p{L}\u200c])";
    /// <summary>What says that something stands in it.</summary>
    private const string Stands = @"(?:هست(?:ند)?|است|باشن?د|باشه|می[\s\u200c]?باشن?د|بیاید|آمده\s+(?:است|باشد)|وجود\s+(?:دارن?د|داشته\s+باشن?د)|(?:وارد|ثبت|درج|نوشته|مشخص|تعیین|پرسیده|ذکر|قید|تکمیل|انتخاب|اعلام|پر|گرفته|خواسته)\s+(?:می[\s\u200c]?شون?د|بشون?د|شون?د|شده\s+(?:است|باشد)|می[\s\u200c]?کنن?د|کنن?د|می[\s\u200c]?گردد|گردد|می[\s\u200c]?شه|بشه|می[\s\u200c]?کنه|کنه)|می[\s\u200c]?نویسن?د|بنویسن?د)(?![\p{L}\u200c])";
    /// <summary>«شامل فیلدهای»، «با این موارد:».</summary>
    private const string Holds = @"(?:(?:که\s+|و\s+)?(?:شامل|حاوی|دربرگیرنده|دربرگیرندهٔ|دارای|با)(?=\s|:))";
    /// <summary>What stands before the list and is none of it («فیلدهای»، «موارد زیر:»، «این اطلاعات:»; «مشخصات فردی»، «اطلاعات تماس» are information).</summary>
    private const string Heads = @"(?:(?:(?:این|تمام|همه)\s*)?(?:(?:فیلد|مورد|قسمت)(?:[\s\u200c]?های|[\s\u200c]?ها)|موارد)(?:ی?\s+زیر)?\s*:?\s+|(?:این\s+)?(?:مشخصات|اطلاعات)(?:ی?\s+زیر)?\s*:\s*|(?:مشخصات|اطلاعات)ی?\s+زیر\s*:?\s+|این\s+(?:مشخصات|اطلاعات)\s*:?\s+|(?:دو|سه|چهار|پنج|شش|هفت|هشت|[0-9۰-۹]{1,2})\s+(?:خانه|فیلد|مورد|قسمت|بخش|ستون|سؤال|سوال)\s*:?\s+)";

    [GeneratedRegex(@"(?:فرم|برگه|کاربرگ|پرسش)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Any();

    /// <summary>«کارشناس خرید | فرم استعلام قیمت | (…) را پر می‌کند | که شامل … است»: a form that is filled in, and the rest of what is said there.</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]*?(?<![\p{L}\u200c]))" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛;:()«»][^.،,؛;:()«»\n]{0,60}?))\s*(?:\((?<b>(?:[^()]|\([^()]*\)){2,600})\)\s*)?(?:(?<=[\s»)])(?:را|رو)\s+(?:با\s+" + Heads + @"?(?<f>[^.\n]{2,600}?)\s+(?=" + Fills + @")|(?<m>(?:[^\s.،,؛:()«»]+\s+){0,5}?))(?<v>" + Fills + @"))(?<r>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Used();

    /// <summary>What somebody does with information («وارد می‌کند»، «می‌نویسد»).</summary>
    private const string Enters = @"(?:(?:پر|تکمیل|ثبت|کامل|وارد|درج|مشخص|اعلام|تعیین|انتخاب|معلوم|یادداشت|ذکر|قید)\s*(?:می[\s\u200c]?کنن?د|بکنن?د|کنن?د|می[\s\u200c]?نمایند?|نمایند?|می[\s\u200c]?کنه|می[\s\u200c]?کنن|بکنه|کنه)|(?:می[\s\u200c]?|ب)(?:نویسن?د|نویسه|نویسن|زنن?د|زنه))";
    /// <summary>«انبار | در فرم تحویل، تاریخ تحویل و شماره حواله را | ثبت می‌کند»، «مدیر مالی در فرم جداگانه‌ای مبلغ پرداخت را وارد می‌کند».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{2,160}?(?<![\p{L}\u200c]))(?:در|توی?|داخل|(?<with>با))\s+(?:یک\s+)?" + Form + @"(?:ی(?=\s))?[\u200c ]*(?<r>[^\s\u200c][\s\S]{2,600}?)\s+(?:را|رو)\s+(?:(?:هم|نیز|باید)\s+)*(?<v>" + Enters + @")(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InForm();
    [GeneratedRegex(@"^(?<o>(?:جداگانه|جدا|مجزا|مستقل|دیگر)(?:[\s\u200c]*ا?ی(?![\p{L}\u200c]))?|(?:خود(?:ش|شان)?|مربوطه?|مخصوص(?:\s+(?:به\s+)?خود(?:ش)?)?)(?![\p{L}\u200c]))\s*[،,:]?\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whichever();
    [GeneratedRegex(@"\s+(?:به[\s\u200c]?(?:طور|صورت)\s+)?(?:جداگانه|جدا|مجزا|مستقل)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Separately();
    /// <summary>«در همان فرم نظر خود را می‌نویسد»: the form there is.</summary>
    [GeneratedRegex(@"(?<=\s)(?:در|توی?|داخل)\s+(?:همان|همین|این|آن|اون)\s+" + Form + @"\s*[،,]?\s+(?=[^.\n]{2,300}\s(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InSame();
    [GeneratedRegex(@"(?<=\s(?:را|رو)\s+(?:هم\s+)?)(?:در|توی?|داخل)\s+(?:همان|همین|این|آن|اون)\s+" + Form + @"\s+(?=(?:هم\s+)?\S+\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InSameToo();
    /// <summary>«رسید انبار را | در فرم رسید | ثبت می‌کند».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{3,300}?\s(?:را|رو))\s+(?:(?:هم|نیز|باید)\s+)*(?:در|توی?|داخل)\s+" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?))\s+(?<v>" + Enters + @"|(?:نمره|امتیاز)\s*(?:می[\s\u200c]?|ب)?دهن?د)(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IntoForm();
    /// <summary>«سه پیش‌فاکتور | در فرم استعلام | وارد می‌کند: نام فروشنده و قیمت هر کدام»، «در فرم ارزیابی وارد می‌کند: امتیاز، نظر».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{2,300}?(?<![\p{L}\u200c]))(?:در|توی?|داخل)\s+" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?))\s+(?<v>" + Enters + @")\s*(?:[:：]\s*(?<f>[^.\n]{2,600})|\((?<f>(?:[^()]|\([^()]*\)){2,600})\))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InFormThen();
    /// <summary>«خزانه | با فرم پرداخت که تاریخ پرداخت و شماره سند دارد | پرداخت را انجام می‌دهد».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{2,160}?(?<![\p{L}\u200c]))با\s+(?:یک\s+)?" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?))\s+که\s+(?:در\s+(?:آن|اون)\s+)?(?:(?:شامل|دارای|حاوی)\s+)?(?<f>\S[^.؛\n]{2,400}?)\s+(?:دارن?د|داره|است|هست|باشن?د|باشه)\s*[،,]?\s+(?<d>[^.\n]{4,300})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithForm();
    /// <summary>«فرم گزارش بازدید شامل نام شعبه و تاریخ بازدید را ثبت می‌کند».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{0,160}?(?<![\p{L}\u200c]))" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?))\s*[،,]?\s+(?:شامل|حاوی|دارای|دربرگیرنده)\s*[:：]?\s*" + Heads + @"?(?<f>[^\s.؛][^.؛\n]{2,400}?)\s+(?:را|رو)\s+(?:باید\s+)?(?<v>" + Fills + @")(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Holding();
    /// <summary>«فرم خرید را که شامل فروشنده و قیمت است تکمیل می‌کند».</summary>
    [GeneratedRegex(@"^(?<w>[^«»()\n]{0,160}?(?<![\p{L}\u200c]))" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?))\s+(?:(?:را|رو)\s*[،,]?\s*)?که\s+(?:در\s+(?:آن|اون)\s+)?(?:(?:شامل|دارای|حاوی|دربرگیرنده)\s+" + Heads + @"?)?(?<f>[^\s.؛][^.؛\n]{2,400}?)\s+(?:است|هست|باشن?د|باشه|دارن?د|داره|می[\s\u200c]?باشن?د)\s*[،,]?\s+(?:(?:را|رو)\s+)?(?:باید\s+)?(?<v>" + Fills + @")(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Midway();

    /// <summary>«فرم اول «ثبت شکایت» …», «مرحله سوم فرم ثبت کارگزینی …»: a form that is told whole — who fills it in, what it holds, that it stands apart — in any order.</summary>
    [GeneratedRegex(@"^(?<w>(?:و\s+)?(?:(?:مرحله|مرحلهٔ|گام|قدم)[\s\u200c]*" + OrdinalWord + @"\s*[:،,]?\s*|\(?[0-9۰-۹]{1,2}\s*[-–.)]\s*|[-–•▪●*]\s*)?)(?:\((?<p>[^()\n]{2,60})\)\s*[:：]?\s*|(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{1,60}?)\s*[:：]\s*)?" + Form + @"[\u200c ]*(?:" + OrdinalWord + @"(?![\p{L}\u200c])\s*[:،,]?\s*)?(?:" + Form + @"\s+)?(?:«\s*(?<q>[^«»\n]{2,60})\s*»)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Opens();
    [GeneratedRegex(@"^\s*(?:(?:است|هست|هم|نیز)(?![\p{L}\u200c])\s*)+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Is();
    [GeneratedRegex(@"^\s*(?:[،؛,]\s*)?(?:و\s+)?(?:هم\s+)?(?:یک\s+)?(?:فرم\s+)?(?:جداست|جداگانه(?:[\u200c ]?ا?ی)?(?:\s+است)?|جدا(?:\s+است)?|مجزاست|مجزا(?:\s+است)?|مستقل(?:\s+است)?)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Apart();
    /// <summary>«فرم نیازسنجی توسط مدیر واحد (…)»: whoever it is, without a verb.</summary>
    [GeneratedRegex(@"^\s*(?:[-–—،,]\s*)?(?:توسط|مسئول\s*:)\s+(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{2,60}?)\s*(?=\(|[:：]|\s(?:شامل|با)\s|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Through();
    [GeneratedRegex(@"^\s*(?:[،؛,]\s*)?(?:(?:که|و)\s+)?(?:(?:آن|اون|این)\s+را\s+)?(?:را\s+)?(?:توسط\s+)?(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{2,60}?)\s+(?:(?:آن|اون|این)\s+را\s+|باید\s+)*(?:" + Fills + "|" + Filled + @")(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    /// <summary>«فرم دوم مال کارشناس حقوقی است و …».</summary>
    [GeneratedRegex(@"^\s*(?:[،؛,]\s*)?(?:و\s+|که\s+)?(?:مال|متعلق\s+به|مربوط\s+به|مخصوص|برای)\s+(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{2,60}?)\s+(?:است|هست|می[\s\u200c]?باشد)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Of0();
    /// <summary>A list up to whoever fills it in («نوع جایزه، ارزش جایزه و تاریخ اهدا | که مسئول تدارکات پر می‌کند»), up to «است», or to the end.</summary>
    [GeneratedRegex(@"^\s*(?:[،؛,]\s*)?(?:(?:و|که)\s+)?(?:(?:شامل|حاوی|دارای|با)(?=[\s:])|در\s+(?:آن|اون)|[:：]|(?=\())\s*[:：]?\s*" + Heads + @"?(?:\((?<b>(?:[^()]|\([^()]*\)){2,600})\)|(?<f>[^\s(][\s\S]{2,600}?)(?=\s+(?:است|هست|هستند|باشد|باشه|می[\s\u200c]?باشد)(?![\p{L}\u200c])|\s*[،,]?\s+(?:که|توسط)\s+[^،,\n]{2,60}\s(?:" + Fills + "|" + Filled + @")|\s*(?:[-–—،,]|\s)\s*(?:توسط|مسئول\s*:)\s+[^،,\n()]{2,60}\s*$|\s*$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex What();

    // What is told of a form after it is named, up to where its list ends.
    [GeneratedRegex(@"^\s*[:：]\s*(?<f>[\s\S]+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AfterColon();
    [GeneratedRegex(@"^\s*\((?<f>(?:[^()]|\([^()]*\)){2,600})\)\s*(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InBrackets();
    /// <summary>«… پر کند؛ برآورد هزینه و مدت انجام کار در این فرم باشد».</summary>
    [GeneratedRegex(@"^\s*(?:[؛،]\s*)?(?:و\s+)?(?<f>\S[^.؛\n]{2,600}?)\s+(?:(?:هم|باید|نیز)\s+)*(?:در|توی?|داخل)\s+(?:این|آن|همین|همان)\s+" + Form + @"\s+(?:(?:هم|باید|نیز)\s+)*" + Stands + @"(?<t>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InThis();
    /// <summary>«فرم بازدید را کارشناس پر می‌کند؛ ارزش ملک و عکس‌ها».</summary>
    [GeneratedRegex(@"^\s*؛\s*(?<f>\S[\s\S]{4,600})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Beside();
    [GeneratedRegex(@"^\s*(?:[،,]\s*)?" + Holds + @"\s*:?\s*" + Heads + @"?(?<f>\S[\s\S]{2,600}?)(?:\s+(?:است|هستند|هست|باشد|باشه|می[\s\u200c]?باشد|می[\s\u200c]?شود|بشود|می[\s\u200c]?شه))?(?<t>\s*(?:و\s+(?=[^،]{3,80}\s(?:می[\s\u200c]|تأیید|تایید))[\s\S]*)?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Containing();
    // (the blanks after «توش» are taken once, Heads' with them, and f begins with what is not one: R7-COST-2)
    [GeneratedRegex(@"^\s*(?:[،,]\s*)?(?:(?:که|و)\s+)?(?:باید\s+)?(?:در\s+(?:آن|اون|این\s+فرم|آن\s+فرم)|توی?\s+(?:آن|اون|این\s+فرم)|توش|درش|داخلش|داخل\s+(?:آن|اون|این\s+فرم))(?>\s*(?:[،,]\s*)?)(?:باید\s+)?" + Heads + @"?(?<f>\S[\s\S]{2,600}?)\s+(?:(?:را|رو)\s+)?(?:باید\s+)?" + Stands + @"(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Inside();
    /// <summary>«… که فهرست حاضران و ساعت برگزاری در آن است».</summary>
    [GeneratedRegex(@"^\s*(?:[،,]\s*)?(?:که|و)\s+(?<f>\S[^.\n]{2,600}?)\s+(?:(?:را|رو)\s+)?(?:باید\s+)?(?:در|توی?|داخل)\s+(?:آن|اون)\s+(?:باید\s+)?" + Stands + @"(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Therein();
    [GeneratedRegex(@"^\s*(?:[،,]\s*)?(?:که\s+)?(?:باید\s+)?" + Heads + @"?(?<f>\S[\s\S]{2,600}?)\s+(?:(?:را|رو)\s+)?(?:دارن?د|داشته\s+باشن?د|داره|دارا\s+(?:است|باشد))(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Having();
    /// <summary>«در این فرم | نام تجهیز، تعداد و فوریت باشد».</summary>
    [GeneratedRegex(@"^\s*(?:[،,]\s*)?(?:باید\s+)?" + Heads + @"?(?<f>\S[\s\S]{2,600}?)(?<!\s)\s+(?:(?:را|رو)\s+)?(?:باید\s+)?" + Stands + @"(?<t>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Standing();
    [GeneratedRegex(@"^\s*(?:این|دارای\s+این)?\s*(?:فیلد|مورد|موارد|اطلاعات)(?:[\s\u200c]?ها)?(?:ی?\s+زیر)?\s*(?:(?:را|رو)\s+)?(?:دارد|داشته\s+باشد|داره|لازم\s+(?:دارد|است)|می[\s\u200c]?خواهد|باشد|باشه|هست|است|بیاید|وجود\s+(?:دارد|داشته\s+باشد)|(?:وارد|ثبت|پرسیده|نوشته|پر|تکمیل)\s+(?:می[\s\u200c]?شود|شود|بشود|می[\s\u200c]?شه|بشه))\s*[:：]\s*(?<f>[\s\S]+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex These();

    /// <summary>«فیلدهای فرم ارزیابی: …»، «در فرم ارزیابی، … ثبت می‌شود»، «این فرم …»: what a form holds, said by itself.</summary>
    [GeneratedRegex(@"^(?:و\s+)?(?:(?:فیلد|مورد|موارد|اطلاعات|مشخصات)(?:[\s\u200c]?های|ی)?\s+|(?:در|توی?|داخل)\s+)?(?:(?<this>(?:این|آن|همین|همان)\s+" + Form + @"|" + Form + @"(?=\s*$))|" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\n]+?)))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Subject();

    [GeneratedRegex(@"^(?:فرم[\s\u200c]?ها(?:ی?\s+(?:مورد\s+نیاز|لازم|این\s+فرایند|فرایند|ما|کار))?|فرم[\s\u200c]?های\s+[^:\n]{2,40})\s*(?:عبارتند\s+از|عبارت\s+است\s+از|این[\s\u200c]?ها\s+(?:است|هستند)|به\s+(?:این|شرح)\s+[^:\n]{2,12})?\s*[:：]\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lists();
    /// <summary>One form of a list of them.</summary>
    [GeneratedRegex(@"(?:^|(?<=[\s؛;،,.)]))(?:[-–•*]\s*|\(?[0-9۰-۹]{1,2}\s*[-–.)]\s*)?" + Form + @"[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛;:()«»][^.،,؛;:()«»\n]{1,60}?))\s*(?:\((?<f>(?:[^()]|\([^()]*\)){2,600})\)|[:：]\s*(?<f>[^\n؛;]{2,600}?)(?=\s*(?:\n|؛|;|$|[0-9۰-۹]{1,2}\s*[-–)])))\s*[.؛;،,]?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Item();
    /// <summary>«دو فرم لازم است»، «این فرایند دو فرم دارد»: how many, before each of them.</summary>
    [GeneratedRegex(@"^(?:[^.\n]{0,80}?\s)?(?:یک|دو|سه|چهار|پنج|شش|چند|[0-9۰-۹]{1,2})[\s\u200c]*(?:تا\s+|عدد\s+)?" + Form + @"[\s\u200c]*(?:داریم|دارد|دارند|داره|لازم\s+(?:است|داریم|دارد|داره|دارم)|نیاز\s+(?:است|داریم|دارد|دارم)|می[\s\u200c]?خواهیم|می[\s\u200c]?خواهم|می[\s\u200c]?خوام|می[\s\u200c]?خوایم|هست|وجود\s+دارد|باید\s+پر\s+شود)\s*(?:[:：]\s*(?:(?:[-–،,و]\s*)?" + Form + @"[\u200c ]*(?:«[^«»\n]{1,60}»|[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?)\s*(?=[،,]|\sو\s|$)[،,]?\s*){0,8})?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex HowMany();
    /// <summary>What else than its name may be said of a form.</summary>
    [GeneratedRegex(@"^(?:جداگانه|جدا|مجزا|مستقل|دیگر|دیگری|شروع|اول|دوم|سوم|خود|مربوطه|مربوط|زیر|بالا|فوق|مذکور|مورد\s+نظر|الکترونیکی?|کاغذی|خالی|ها|های|هایی|ی|یک|این|آن|همان|همین|آنلاین)(?:[\s\u200c]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NoName();
    [GeneratedRegex(@"^" + Heads, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Head();

    /// <summary>How far into a sentence the name of a form may end.</summary>
    private const int LongestName = 110;

    private sealed class Piece
    {
        public required string Said { get; set; }
        /// <summary>What ends it, with the space after it.</summary>
        public required string End { get; set; }
        /// <summary>The form it says somebody fills in; null when it says something else.</summary>
        public string? Name { get; set; }
        public string? Holds { get; set; }
        public string Rest { get; set; } = "";
        public bool Told { get; set; }
        /// <summary>The lines it was made of («فرم ارزیابی:» and what it holds a line each), as they stood, where nothing came of it.</summary>
        public string? Was { get; set; }
    }

    /// <summary>«برای هر مرحله فرم جدا می‌خواهم»: whatever a step enters is a form of its own.</summary>
    [GeneratedRegex(@"^(?:و\s+)?(?:(?:برای|در)\s+)?هر\s+(?:مرحله|گام|قسمت|نفر|کس)(?:[\u200c ]?ای)?\s+(?:باید\s+)?(?:یک\s+)?" + Form + @"\s+(?:جدا|جداگانه|مجزا|مستقل|(?:مخصوص\s+)?(?:به\s+)?خود(?:ش)?)(?:[\u200c ]?ا?ی)?\s*(?:(?:را|رو)\s+)?(?:می[\s\u200c]?خوا\p{L}+|دارد|دارند|داشته\s+باشد|داریم|لازم\s+(?:است|داریم|دارد)|باشد|باشه|است|بساز\p{L}*|طراحی\s+\p{L}+)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EachApart();
    /// <summary>«کارمند در فرم اول عنوان طرح را می‌نویسد»: a form that is only counted.</summary>
    [GeneratedRegex(@"(?<=\s)(?:در|توی?|داخل)\s+" + Form + @"\s+" + OrdinalWord + @"(?![\p{L}\u200c])\s*[،,]?\s+(?=[^.\n]{2,300}\s(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InCounted();
    /// <summary>«شروع کار با کارمند است که فرم ترک کار را پر می‌کند»: wherever that is said, it is what comes first.</summary>
    [GeneratedRegex(@"^(?:شروع|آغاز)\s+(?:(?:این\s+)?(?:کار|فرایند|فرآیند|درخواست|پرونده|روال|گردش\s+کار|آن)\s+)?(?:هم\s+)?(?:با|توسط)\s+(?<p>[^\s.،,؛:()«»][^.،,؛:()«»\n]{1,60}?)\s+(?:است|هست|می[\s\u200c]?باشد)\s*(?:(?:که|و|؛|،)\s*)?(?<r>[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Begins();

    /// <summary>The text with every form told where it is filled in; null when it tells of none that way.</summary>
    /// <param name="each">Whether every step is to have a form of its own.</param>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? remarks, out bool each)
    {
        each = false;
        if (!Any().IsMatch(text)) return null;
        var pieces = Pieces(StagesText.Relay(text, names, remarks));
        if (pieces.RemoveAll(p => EachApart().IsMatch(p.Said.Trim())) > 0) each = true;
        foreach (var p in pieces) p.Said = Short(InSameToo().Replace(InSame().Replace(InCounted().Replace(p.Said, ""), ""), ""));
        if (pieces.FindIndex(p => Begins().Match(p.Said.Trim()) is { Success: true } b && StagesText.Whole(b.Groups["p"].Value.Trim(), names)) is >= 0 and var first)
        {
            var b = Begins().Match(pieces[first].Said.Trim());
            pieces[first].Said = b.Groups["r"].Value.Trim() is { Length: > 0 } does ? $"{b.Groups["p"].Value.Trim()} {does}" : $"{b.Groups["p"].Value.Trim()} شروع می‌کند";
            if (first > 0) { var it = pieces[first]; pieces.RemoveAt(first); pieces.Insert(0, it); if (it.End.Length == 0) it.End = ". "; }
        }
        ByWhom(pieces, names);
        for (var i = 0; i < pieces.Count; i++)
        {
            Use(pieces[i], names, first: i == 0);
            // («… که ساعت برگزاری در آن است و شرکت‌کننده‌ها فرم ارزیابی را پر می‌کنند»: the next of them)
            if (pieces[i].Name is null || !Any().IsMatch(pieces[i].Rest)) continue;
            pieces.Insert(i + 1, new Piece { Said = Joins().Replace(pieces[i].Rest.Trim(), "", 1), End = pieces[i].End });
            (pieces[i].Rest, pieces[i].End) = ("", ". ");
        }
        Whose(pieces, names);
        var uses = pieces.Where(p => p.Name is not null).ToList();
        if (uses.Count == 0) return each || pieces.Count > 0 && string.Concat(pieces.Select(p => p.Said + p.End)) is var plain && plain != text ? string.Concat(pieces.Select(p => p.Said + p.End)) : null;
        for (var i = 0; i < pieces.Count; i++) if (pieces[i].Name is null) Tell(pieces, i, uses);
        Placed(pieces, uses, names);
        if (uses.All(p => !p.Told && p.Holds is null) && string.Concat(pieces.Select(p => p.Said + p.End)) == text) return null;
        // («دو فرم لازم است.»: each of them is told; «فرم‌ها:» of which none is left)
        if (uses.Count >= 2) pieces.RemoveAll(p => p.Name is null && HowMany().IsMatch(p.Said.Trim()));
        for (var i = pieces.Count - 1; i >= 0; i--)
            if (pieces[i].Name is null && Lists().Match(pieces[i].Said.Trim() + ":") is { Success: true } && Lists().Match(pieces[i].Said.Trim()) is { Success: true } only && only.Length == pieces[i].Said.Trim().Length
                && !pieces.Skip(i + 1).Any(p => p.Name is null && p.Said.Trim().Length > 0 && Told(p.Said.Trim()) is not null)) pieces.RemoveAt(i);
        var now = new StringBuilder();
        foreach (var p in pieces)
        {
            if (p.Was is not null && p.Name is null && p.Said.Length > 0) { now.Append(p.Was); continue; }
            if (p.Name is null || p.Holds is null && !p.Told) { now.Append(p.Said).Append(p.End); continue; }
            now.Append(p.Said).Append(p.Holds is { } holds ? ": " + holds : "");
            if (p.Rest.Trim() is { Length: > 0 } rest) now.Append(". ").Append(Joins().Replace(rest, "", 1));
            // (what the form holds ends there, also where the sentence went on)
            now.Append(p.Holds is not null && Joins().IsMatch(p.End.TrimStart()) ? ". " : p.End);
        }
        var said = now.ToString();
        return said == text ? null : said;
    }

    [GeneratedRegex(@"^(?:و|،|,)\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Joins();

    /// <summary>«این فرم را کارمند پر می‌کند»، «این فرم توسط کارگزینی تکمیل می‌شود»، «پرکننده: رئیس شعبه»: whose the form is that was told of right before.</summary>
    [GeneratedRegex(@"^\s*(?:و\s+)?(?:(?:این|آن|همین)\s+" + Form + @"\s+(?:را\s+(?:هم\s+)?(?<p>[^.\n،:]{2,60}?)\s+(?:باید\s+)?" + Fills + @"|(?:هم\s+)?(?:توسط|به\s+وسیلهٔ?)\s+(?<p>[^.\n،:]{2,60}?)\s+" + Filled + @"|(?:مال|متعلق\s+به|مربوط\s+به|برای|با)\s+(?<p>[^.\n،:]{2,60}?)\s+(?:است|هست|می[\s\u200c]?باشد))|(?:پر[\s\u200c]?کننده|تکمیل[\s\u200c]?کننده)\s*[:：]\s*(?<p>[^.\n،:]{2,60}?))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whom();

    /// <summary>What a form holds told first, and then who fills it in: one sentence of both.</summary>
    private static void ByWhom(List<Piece> pieces, IReadOnlyList<(string Kind, string Name)> names)
    {
        for (var i = 1; i < pieces.Count; i++)
        {
            if (Whom().Match(pieces[i].Said) is not { Success: true } whom || !(StagesText.Whole(whom.Groups["p"].Value.Trim(), names) || StagesText.Titled(whom.Groups["p"].Value))) continue;
            var at = pieces.FindLastIndex(i - 1, p => p.Said.Trim().Length > 0);
            if (at < 0 || Told(pieces[at].Said.Trim()) is not { Name: { } name } told) continue;
            pieces[at] = new Piece { Said = $"{whom.Groups["p"].Value.Trim()} فرم «{name}» را پر می‌کند: {told.Holds}", End = pieces[i].End };
            pieces.RemoveAt(i--);
        }
    }

    [GeneratedRegex(@"^(?:(?:و|سپس|بعد|بعدش|بعداً|ابتدا|اول|در\s+(?:نهایت|پایان|آخر|ادامه)|آخر(?:ش|\s+کار)?|هم)[\s،,]+)+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Leads();

    /// <summary>Between two things done, where a form is filled in and another is told of after it.</summary>
    [GeneratedRegex(@"(?<=" + Form + @"[^.،,\n]{2,60}\s(?:را|رو)\s[^،,\n]{0,40}?" + Fills + @")(?:\s*[،,؛]\s*(?:و\s+)?(?:سپس\s+|بعد\s+)?|\s+و\s+(?:سپس\s+|بعد\s+)?)(?=[^.\n]{2,80}\s(?:می[\s\u200c]?|تأیید|تایید|را(?:\s|$)))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Next();
    [GeneratedRegex(@"(?<=^|[\s:：])\(?(?<n>[0-9۰-۹]{1,2})\s*[)\-–]\s*(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Counted();
    [GeneratedRegex(@"^\S[^.،,\n]{1,60}?\s" + Form + @"\s[^.،,\n]{1,60}?\sرا\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Silent();
    [GeneratedRegex(Fills, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Verb();

    /// <summary>The sentences and lines, each with what ends it.</summary>
    private static List<Piece> Pieces(string text)
    {
        var pieces = new List<Piece>();
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('.' or '\n' or '؟' or '?' or '!') || text[i] == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])) continue;
            var end = i + 1;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            pieces.Add(new Piece { Said = text[from..i], End = text[i..end] });
            from = end;
            i = end - 1;
        }
        if (from < text.Length) pieces.Add(new Piece { Said = text[from..], End = "" });
        // («۱) فرم نیازسنجی توسط مدیر واحد (…) ۲) تأیید واحد آموزش»: a piece each)
        for (var i = 0; i < pieces.Count; i++)
        {
            var marks = new List<Match>();
            foreach (Match m in Counted().Matches(pieces[i].Said)) if (int.TryParse(PersianText.ToLatinDigits(m.Groups["n"].Value), out var n) && n == marks.Count + 1) marks.Add(m);
            if (marks.Count < 2 || !Any().IsMatch(pieces[i].Said)) continue;
            var (said, end) = (pieces[i].Said, pieces[i].End);
            var cuts = marks.Select(m => m.Index).Where(x => x > 0).ToList();
            if (cuts.Count == 0) continue;
            pieces.RemoveAt(i);
            for (var k = 0; k <= cuts.Count; k++) pieces.Insert(i + k, new Piece { Said = said[(k == 0 ? 0 : cuts[k - 1])..(k < cuts.Count ? cuts[k] : said.Length)].TrimEnd(), End = k < cuts.Count ? "\n" : end });
            i += cuts.Count;
        }
        // («کارمند فرم درخواست را پر می‌کند، کارشناس فرم ارزیابی را پر می‌کند و مدیر تأیید می‌کند»: a piece each)
        for (var i = 0; i < pieces.Count; i++)
        {
            if (Next().Match(pieces[i].Said) is not { Success: true } next) continue;
            var (said, end) = (pieces[i].Said, pieces[i].End);
            (pieces[i].Said, pieces[i].End) = (said[..next.Index], next.Value);
            var then = said[(next.Index + next.Length)..];
            // («… پر می‌کند و مدیرش فرم تأیید را»: the verb is said once)
            if (Silent().IsMatch(then) && Verb().Matches(pieces[i].Said).LastOrDefault() is { } verb) then = then.TrimEnd() + " " + verb.Value;
            pieces.Insert(i + 1, new Piece { Said = then, End = end });
        }
        // («فرم‌ها به این شکل باشند: فرم درخواست: مبلغ، مدت»: what the list is, and its first)
        for (var i = 0; i < pieces.Count; i++)
            if (Lists().Match(pieces[i].Said) is { Success: true } list && pieces[i].Said[list.Length..].Trim() is { Length: > 0 } one && Told(one) is not null)
            {
                pieces.Insert(i + 1, new Piece { Said = one, End = pieces[i].End });
                (pieces[i].Said, pieces[i].End) = (list.Value.TrimEnd(), "\n");
                i++;
            }
        // («فرم ارزیابی:» and what it holds a line each)
        for (var i = 0; i < pieces.Count; i++)
        {
            var head = pieces[i].Said.Trim();
            if (!head.EndsWith(':') || !pieces[i].End.Contains('\n') || Subject().Match(head[..^1]) is not { Success: true } subject || subject.Groups["this"].Success) continue;
            var items = new List<string>();
            var to = i + 1;
            for (; to < pieces.Count; to++)
            {
                if (pieces[to].Said.Trim() is not { Length: > 0 } line || line.EndsWith(':') || Any().IsMatch(line) || Fields(Mark().Replace(line, "", 1).Trim(), one: true) is not { } holds) break;
                items.Add(holds);
                if (pieces[to].End.Count(c => c == '\n') > 1) { to++; break; }
            }
            if (items.Count < 2) continue;
            var was = string.Concat(pieces.Skip(i).Take(to - i).Select(p => p.Said + p.End));
            pieces[i] = new Piece { Said = head + " " + string.Join("، ", items), End = "\n", Was = was };
            pieces.RemoveRange(i + 1, to - i - 1);
        }
        return pieces;
    }

    [GeneratedRegex(@"(?<=(?<![\p{L}\u200c])(?:توش|درش|داخلش|توی?\s+(?:اون|این\s+فرم|فرم))\s[^.\n]{3,600}?[\s\u200c])(?<w>\p{L}{2,})ه(?=\s*(?:$|[،,]\s*که\s|\sو\s[^.\n]{3,80}\s(?:می[\s\u200c]?|باید)))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Being();

    /// <summary>«توش اسم تجهیز، تعداد و دلیل نیازه»: «… نیاز هست», where the word is one with «ه» alone.</summary>
    private static string Short(string said) => Being().Replace(said, m => ComposerText.Norm(m.Groups["w"].Value) is var bare && Known(bare) && !Known(bare + "ه") ? m.Groups["w"].Value + " هست" : m.Value);

    private static bool Known(string word) => Lexicon.Read(word) is var w && (Lexicon.Data.Contains(w) || Lexicon.Work.Contains(w) || Lexicon.Things.Contains(w) || Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w) || Lexicon.WorkToo.Contains(w) || Lexicon.Enter.Contains(w) || Lexicon.Goods.Contains(w) || w is "نیاز" or "خرید" or "تحویل" or "ارسال" or "مصرف" or "سفر" or "شروع" or "پایان" or "تولد" or "بانک" or "شعبه" or "نامه" or "پروژه" or "دوره" or "هزینه" or "جلسه");

    /// <summary>A sentence in which somebody fills in a form: made plain, with what it says the form holds.</summary>
    private static void Use(Piece p, IReadOnlyList<(string Kind, string Name)> names, bool first)
    {
        if (Any().IsMatch(p.Said) && Entered(p, names, first)) return;
        if (Given(p.Said, names) is { } given)
        {
            // («فرم توسط مدیر واحد خرید تکمیل می‌شود»: what «توسط» opens is who fills it in, no name of the form)
            var (called, who) = (given.Name, given.Who);
            if (ComposerText.Words(called) is var words && Array.IndexOf(words, "توسط") is >= 0 and var by && called.IndexOf("توسط", StringComparison.Ordinal) is >= 0 and var from)
                (called, who) = (called[..from].Trim(), by + 1 < words.Length ? $"{called[(from + "توسط".Length)..].Trim()} {who}" : who);
            (p.Name, p.Holds, p.Rest, p.Told) = (called, given.Holds, given.Then, true);
            var lead = given.Lead.TrimEnd();
            if (lead.Length > 0) lead = Stage().IsMatch(lead) ? lead + ": " : lead + " ";
            p.Said = $"{lead}{who} فرم {(given.Own ? "جداگانه " : "")}{(called.Length > 0 ? $"«{called}» " : "")}را پر می‌کند";
            return;
        }
        if (Used().Match(p.Said) is not { Success: true } used || Called(used) is not { } name) return;
        var (more, tail) = After(used.Groups["r"].Value);
        // («فرم را با دقت پر می‌کند»: how)
        var how = used.Groups["m"].Value;
        var own = false;
        if (used.Groups["b"].Success || used.Groups["f"].Success)
        {
            // («با امتیاز و نظر خود جداگانه پر می‌کند»: the form stands apart)
            var with = used.Groups[used.Groups["b"].Success ? "b" : "f"].Value;
            if (Separately().Match(with) is { Success: true } alone) (with, own) = (with[..alone.Index], true);
            if (Fields(with) is { } inside) (more, tail) = (inside, used.Groups["r"].Value);
            else if (used.Groups["b"].Success || with.Contains('،') || with.Contains(" و ", StringComparison.Ordinal)) return;
            else how = $"با {used.Groups["f"].Value} ";
        }
        (p.Name, p.Holds, p.Rest) = (name, more, more is null ? "" : tail);
        var said = $"{used.Groups["w"].Value}فرم {(own ? "جداگانه " : "")}«{name}» را {how}{used.Groups["v"].Value}";
        // («فرم درخواست (…) را سرپرست پر کند»: whoever it is comes first)
        if (used.Groups["m"].Value.Trim() is { Length: > 1 } whose && Leads().Replace(used.Groups["w"].Value[(used.Groups["w"].Value.LastIndexOf(':') + 1)..].Trim() + " ", "", 1).Trim().Length == 0 && (StagesText.Whole(whose, names) || StagesText.Titled(whose))) said = $"{used.Groups["w"].Value}{whose} فرم {(own ? "جداگانه " : "")}«{name}» را {used.Groups["v"].Value}";
        // (where nothing is told of what it holds the sentence stays as it is, until something is)
        p.Said = more is null ? p.Said : said;
        if (more is null) p.Rest = "";
    }

    /// <summary>
    /// «انبار در فرم تحویل، تاریخ تحویل و شماره حواله را ثبت می‌کند»، «رسید را در فرم رسید ثبت می‌کند»، «خزانه با فرم پرداخت که تاریخ و شماره سند دارد پرداخت را انجام می‌دهد»،
    /// «فرم خرید را که شامل فروشنده و قیمت است تکمیل می‌کند»: the form beside what is entered in it. The form of the request, the same form and «فرم مربوطه» are the case's own: only the information is
    /// told of them.
    /// </summary>
    private static bool Entered(Piece p, IReadOnlyList<(string Kind, string Name)> names, bool first)
    {
        if ((Midway().Match(p.Said) is { Success: true } said ? said : Holding().Match(p.Said)) is { Success: true } midway && Called(midway) is { } filled && Fields(midway.Groups["f"].Value) is { } has)
        {
            (p.Said, p.Name, p.Holds, p.Rest, p.Told) = ($"{midway.Groups["w"].Value}فرم «{filled}» را {midway.Groups["v"].Value}", filled, has, midway.Groups["t"].Value, true);
            return true;
        }
        if (WithForm().Match(p.Said) is { Success: true } with && Called(with) is { } by && Fields(with.Groups["f"].Value) is { } inside && Ends(with.Groups["d"].Value) && Doer(with.Groups["w"].Value + " ثبت می‌کند", names) is not null)
        {
            (p.Said, p.Name, p.Holds, p.Told) = ($"{with.Groups["w"].Value}{with.Groups["d"].Value.Trim()} و فرم «{by}» را پر می‌کند", by, inside, true);
            return true;
        }
        if (IntoForm().Match(p.Said) is { Success: true } into && Called(into) is { } put && !Request(put, first) && (into.Groups["t"].Value.Trim().Length == 0 || Goes().IsMatch(into.Groups["t"].Value.Trim()) && Ends(into.Groups["t"].Value) && !Any().IsMatch(into.Groups["t"].Value)))
        {
            (p.Said, p.Name, p.Told) = ($"{into.Groups["w"].Value} {into.Groups["v"].Value}{into.Groups["t"].Value.TrimEnd()} و فرم «{put}» را پر می‌کند", put, true);
            return true;
        }
        if (InFormThen().Match(p.Said) is { Success: true } then && Called(then) is { } into1 && Fields(then.Groups["f"].Value, one: true) is { } those && Doer(then.Groups["w"].Value + " ثبت می‌کند", names) is not null)
        {
            // (beside the form something else is entered: «سه پیش‌فاکتور»)
            var who = then.Groups["w"].Value.TrimEnd();
            var alone = StagesText.Whole(Leads().Replace(who, "", 1).Trim(), names);
            (p.Said, p.Name, p.Holds, p.Told) = (alone ? $"{who} فرم «{into1}» را پر می‌کند" : $"{who} را {then.Groups["v"].Value} و فرم «{into1}» را پر می‌کند".Replace(" را را ", " را ", StringComparison.Ordinal), into1, those, true);
            return true;
        }
        if (InForm().Match(p.Said) is not { Success: true } entered || Doer(entered.Groups["w"].Value + " ثبت می‌کند", names) is null) return false;
        var (list, own, name) = (entered.Groups["r"].Value.Trim(), false, "");
        if (Whichever().Match(list) is { Success: true } whichever) (list, own) = (list[whichever.Length..].Trim(), whichever.Value[0] is 'ج' or 'م' && !whichever.Value.StartsWith("مر", StringComparison.Ordinal) && !whichever.Value.StartsWith("مخ", StringComparison.Ordinal) || whichever.Value.StartsWith("دیگر", StringComparison.Ordinal));
        if (list.StartsWith('«') && list.IndexOf('»') is > 2 and var close) (name, list) = (PersianText.Clean(list[1..close]).Trim(), list[(close + 1)..].TrimStart(' ', '،', ',', ':'));
        else if (ComposerText.Words(list) is not [var begins, ..] || !Lexicon.Data.Contains(Lexicon.Read(begins)) || entered.Groups["with"].Success || Namers.Contains(Lexicon.Read(begins)) && list.IndexOf('،') is > 0 and var pause && ComposerText.Words(list[..pause]).Length > 1)
        {
            // (its name is what stands before a comma, or before the first piece of information: «استعلام | نام فروشنده، قیمت»)
            var ends = -1;
            for (var cut = 1; cut < Math.Min(list.Length, 70) && ends < 0; cut++)
                if (list[cut] is '،' or ',' or ':' || list[cut] == ' ' && ComposerText.Words(list[cut..Math.Min(list.Length, cut + 40)]) is [var next, ..] && Lexicon.Data.Contains(Lexicon.Read(next)) && !list[..cut].EndsWith(" و", StringComparison.Ordinal)) ends = cut;
            // («توی فرم شعبه فعلی، شعبه مقصد و دلیل جابجایی را پر می‌کند»: the first of them, no name)
            // («با فرم رسید، …»: that is always one)
            if (ends > 0 && Proper(list[..ends]) is { } called && (list[ends] is ' ' or ':' || entered.Groups["with"].Success || ComposerText.Words(called).Select(Lexicon.Read).Any(w => LabelReader.Deed(w) || Namers.Contains(w)))) (name, list) = (called, list[ends..].TrimStart(' ', '،', ',', ':'));
            else if (!own) return false;
        }
        if (Fields(list, one: true) is not { } holds) return false;
        // («در فرم مبلغ و تاریخ را پر می‌کند»: as it stands)
        if (!own && name.Length == 0 && entered.Groups["v"].Value[0] is 'پ' or 'ت') return false;
        if (!own && (name.Length == 0 || Request(name, first))) { p.Said = $"{entered.Groups["w"].Value}{list} را {entered.Groups["v"].Value}{entered.Groups["t"].Value}"; return false; }
        (p.Said, p.Name, p.Holds, p.Rest, p.Told) = ($"{entered.Groups["w"].Value}فرم {(own ? "جداگانه " : "")}{(name.Length > 0 ? $"«{name}» " : "")}را پر می‌کند", name, holds, entered.Groups["t"].Value, true);
        return true;

        // («مدیر مالی در فرم درخواست مبلغ مصوب را وارد می‌کند»: the form that came to him)
        static bool Request(string name, bool first) => !first && ComposerText.Words(name) is ["درخواست" or "تقاضا", ..];
    }

    /// <summary>
    /// «فرم اول «ثبت شکایت» که مشتری پر می‌کند و شامل موضوع و شرح است»، «فرم سوم «جایزه» هم جداست: نوع جایزه و تاریخ اهدا که مسئول تدارکات پر می‌کند»، «فرم ارزیابی (امتیاز، نظر) توسط
    /// کارشناس پر می‌شود»: who fills it in, what it holds and whether it stands apart, in any order; null where nobody is said to fill it in.
    /// </summary>
    private static (string Lead, string Who, string Name, string? Holds, bool Own, string Then)? Given(string said, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (Opens().Match(said) is not { Success: true } opens) return null;
        var rest = said[opens.Length..];
        // («مرحله ۱ (کارمند): فرم درخواست خرید شامل …»، «کارمند: فرم درخواست (…)»)
        var before = opens.Groups["p"].Success ? opens.Groups["p"].Value.Trim() : null;
        if (before is not null && !StagesText.Whole(before, names)) return null;
        if (opens.Groups["q"].Success) return Parts(PersianText.Clean(opens.Groups["q"].Value), rest);
        // («فرم اول: شهر مقصد، تاریخ رفت – توسط کارمند»: a form that is only counted)
        if (Counting0().IsMatch(opens.Value) && Parts("", opens.Value.TrimEnd().EndsWith(':') ? ": " + rest : rest) is { } counted) return counted;
        // (the name is the shortest beginning after which the rest says who and what)
        for (var cut = rest.IndexOf(' ', Math.Min(1, rest.Length)); cut > 0 && cut <= 70; cut = rest.IndexOf(' ', cut + 1))
            if (rest[..cut].TrimEnd('،', ':', ' ') is var name && name.IndexOfAny(['،', '.', '؛', ':', '(', ')', '«', '»']) < 0 && Proper(name) is { } whole && Parts(whole, rest[name.Length..]) is { } told) return told;
        return null;

        (string, string, string, string?, bool, string)? Parts(string name, string of)
        {
            string? who = before, holds = null;
            var own = false;
            while (of.Trim().Length > 0)
            {
                if (Is().Match(of) is { Success: true, Length: > 0 } being) { of = of[being.Length..]; continue; }
                if (!own && Apart().Match(of) is { Success: true } apart) { (own, of) = (true, of[apart.Length..]); continue; }
                if (who is null && By().Match(of) is { Success: true } by && StagesText.Whole(by.Groups["p"].Value.Trim(), names)) { (who, of) = (by.Groups["p"].Value.Trim(), of[by.Length..]); continue; }
                if (who is null && Through().Match(of) is { Success: true } through && ComposerText.Words(through.Groups["p"].Value).Length <= 5) { (who, of) = (through.Groups["p"].Value.Trim(), of[through.Length..]); continue; }
                if (who is null && Of0().Match(of) is { Success: true } whose && StagesText.Whole(whose.Groups["p"].Value.Trim(), names)) { (who, of) = (whose.Groups["p"].Value.Trim(), of[whose.Length..]); continue; }
                if (holds is null && Kept().Match(of) is { Success: true } kept && Fields(kept.Groups["f"].Value) is { } has) { (holds, of) = (has, of[kept.Length..]); continue; }
                if (holds is null && What().Match(of) is { Success: true } what && Fields(what.Groups[what.Groups["b"].Success ? "b" : "f"].Value) is { } list) { (holds, of) = (list, of[what.Length..]); continue; }
                break;
            }
            // (what is said after all that goes on by itself, or it was not read)
            var then = of.Trim();
            if (who is null || then.Length > 0 && !(holds is not null && Goes().IsMatch(then))) return null;
            return (opens.Groups["w"].Value, who, name, holds, own, then);
        }
    }

    [GeneratedRegex(Form + @"[\u200c ]*" + OrdinalWord + @"\s*[:،,]?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Counting0();

    /// <summary>«… و شماره قرارداد و فایل قرارداد دارد».</summary>
    [GeneratedRegex(@"^\s*(?:[،؛,]\s*)?(?:(?:و|که)\s+)?" + Heads + @"?(?<f>[^\s:،؛(][^:؛\n]{2,600}?)\s+(?:(?:را|رو)\s+)?(?:دارد|داشته\s+باشد|داره|دارا\s+است)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Kept();

    [GeneratedRegex(@"^(?:مرحله|مرحلهٔ|گام|قدم)[^:]*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Stage();
    [GeneratedRegex(@"^(?:و|،|؛)\s+\S", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Goes();

    [GeneratedRegex(@"^(?:مرحله|مرحلهٔ|گام|قدم)[\s\u200c]*(?:ی[\s\u200c])?(?<n>" + OrdinalWord + @")$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageNo();
    [GeneratedRegex(@"^(?:مرحله|مرحلهٔ|گام|قدم|بخش|کار)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageOf();
    [GeneratedRegex(@"^\s*(?:(?:مرحله|مرحلهٔ|گام|قدم)[\s\u200c]*(?<n>" + OrdinalWord + @")(?![\p{L}\u200c])\s*[:،,\-–]?|\(?(?<n>[0-9۰-۹]{1,2})\s*[-–.)])\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Numbered();
    /// <summary>«کارشناس بررسی می‌کند (فرم: نتیجه، مبلغ)».</summary>
    [GeneratedRegex(@"\s*\(\s*(?:" + Form + @"(?:[\u200c ]*(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,60}?)))?|فیلدها|فیلدهای\s+فرم)\s*(?:[:：]\s*(?<f>(?:[^()]|\([^()]*\)){2,600}))?\)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bracketed();
    /// <summary>«ثبت شکایت توسط اپراتور، فرم: نام مشتری، شرح»، «… تأیید می‌کند - فرم نظر: …».</summary>
    [GeneratedRegex(@"\s*(?:[،,؛]|\s[-–—])\s*(?:با\s+)?(?:" + Form + @"(?:[\u200c ]+(?:«\s*(?<q>[^«»\n]{2,60})\s*»|(?<n>[^\s.،,؛:()«»][^.،,؛:()«»\n]{0,40}?)))?|فیلدها|فیلدهای\s+فرم)\s*[:：]\s*(?<f>\S[^\n]{2,600})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Trailing();

    private static readonly string[] Counting = ["", "اول", "دوم", "سوم", "چهارم", "پنجم", "ششم", "هفتم", "هشتم", "نهم", "دهم"];
    private static readonly string[] Cardinal = ["", "یک", "دو", "سه", "چهار", "پنج", "شش", "هفت", "هشت", "نه", "ده"];

    private static int Ordinal(string said)
    {
        var n = PersianText.ToLatinDigits(said).Replace("شماره", "", StringComparison.Ordinal).Trim(' ', '\u200c');
        return int.TryParse(n, out var number) ? number : Math.Max(Array.IndexOf(Counting, n), Array.IndexOf(Cardinal, n));
    }

    /// <summary>
    /// «فرم مرحله ۲: نتیجه بررسی، مبلغ پیشنهادی»، «فرم کارشناس اعتبارات: …»، «فرم شروع: …», told apart from what is done: the stage it is of, by its number or by who does it, enters these
    /// too («… بررسی می‌کند و فرم را پر می‌کند: نتیجه بررسی، مبلغ پیشنهادی»).
    /// </summary>
    private static void Whose(List<Piece> pieces, IReadOnlyList<(string Kind, string Name)> names)
    {
        foreach (var p in pieces)
            if (p.Name is null && (Bracketed().Match(p.Said) is { Success: true, Index: > 3 } within ? within : Trailing().Match(p.Said)) is { Success: true, Index: > 3 } beside)
            {
                var named = beside.Groups["q"].Success || beside.Groups["n"].Success ? Called(beside) : null;
                var does = p.Said[..beside.Index];
                if (beside.Groups["f"].Success ? Fields(beside.Groups["f"].Value, one: true) is not { } : named is null || !Ends(does)) continue;
                // («- ثبت شکایت توسط اپراتور»: as a sentence)
                var mark = Mark().Match(does) is { Success: true } marked ? marked.Length : Numbered().Match(does) is { Success: true } numbered ? numbered.Length : 0;
                if (!Ends(does)) { if (StagesText.ByWhom(does[mark..], names) is { } sentence) does = does[..mark] + sentence; else continue; }
                Fill(p, does, beside.Groups["f"].Success ? Fields(beside.Groups["f"].Value, one: true) : null, named);
            }
        var told = new List<(int At, string Name, string Holds)>();
        for (var i = 0; i < pieces.Count; i++)
        {
            var said = pieces[i].Said.Trim();
            if (pieces[i].Name is not null || said.Length == 0 || !Any().IsMatch(said) || Lists().IsMatch(said)) continue;
            if (Told(said) is { Name: { } name } it && !pieces.Any(p => p.Name is not null && ComposerText.Norm(p.Name) == ComposerText.Norm(name))) told.Add((i, name, it.Holds));
        }
        if (told.Count == 0) return;
        // (who does what, in order; what the forms hold is nobody's work)
        var doing = Enumerable.Range(0, pieces.Count).Where(i => told.All(t => t.At != i)).Select(i => (At: i, Who: Doer(pieces[i].Said, names))).Where(x => x.Who is not null).ToList();
        foreach (var (at, name, holds) in told)
        {
            var target = -1;
            string? called = null;
            if (StageNo().Match(name) is { Success: true } no && Ordinal(no.Groups["n"].Value) is > 0 and var number)
            {
                target = Enumerable.Range(0, pieces.Count).FirstOrDefault(i => i != at && Numbered().Match(pieces[i].Said) is { Success: true } mark && Ordinal(mark.Groups["n"].Value) == number, -1);
                if (target < 0 && doing.Count >= number && !pieces.Any(p => Numbered().IsMatch(p.Said))) target = doing[number - 1].At;
            }
            else if (name is "شروع" or "آغاز" or "ابتدا" or "درخواست‌کننده" or "متقاضی" && doing.Count > 0) target = doing[0].At;
            else
            {
                var whose = ComposerText.Norm(StageOf().Replace(name, "", 1));
                if (StagesText.Whole(StageOf().Replace(name, "", 1), names) || doing.Any(d => ComposerText.Norm(d.Who) == whose || ComposerText.Norm(d.Who).StartsWith(whose + " ", StringComparison.Ordinal)))
                    target = doing.Where(d => ComposerText.Norm(d.Who) == whose || ComposerText.Norm(d.Who).StartsWith(whose + " ", StringComparison.Ordinal)).Select(d => d.At).FirstOrDefault(-1);
                // («کارشناس اعتبارات اعتبارسنجی می‌کند. فرم اعتبارسنجی: …»، «کارمند درخواست می‌دهد. … فرم درخواست: …»: the form of what is done there)
                else if (Proper(name) is { } proper && ComposerText.Words(name).Select(Lexicon.Read).ToList() is { Count: > 0 } telling
                    && doing.Where(d => new ProcessText(pieces[d.At].Said) is var there && telling.All(w => there.Tokens.Any(t => ProcessText.SameWord(t.Word, w)))).Select(d => d.At).FirstOrDefault(-1) is >= 0 and var named) (target, called) = (named, proper);
            }
            if (target < 0 || pieces[target].Name is not null) continue;
            // («درخواست را متصدی باجه ثبت می‌کند و رئیس شعبه …»: what the first form holds is not of the last who is told of there; WaysText puts it where the case begins)
            if (name is "شروع" or "آغاز" or "ابتدا" or "درخواست‌کننده" or "متقاضی" && new ProcessText(pieces[target].Said) is var sentence0 && sentence0.Clauses.Count(c => c is { HasVerb: true, IsCondition: false }) > 1) continue;
            var mark0 = Numbered().Match(pieces[target].Said) is { Success: true } m ? m.Length : 0;
            // («۲- بررسی کارشناس اعتبارات»: as a sentence)
            var does = pieces[target].Said[mark0..].TrimEnd();
            if (!Ends(does)) { if (StagesText.ByWhom(does, names) is { } sentence) does = sentence; else continue; }
            Fill(pieces[target], pieces[target].Said[..mark0] + does, holds, called);
            (pieces[at].Said, pieces[at].End) = ("", pieces[at].End.Contains('\n') ? "\n" : "");
        }

        static void Fill(Piece p, string does, string? holds, string? called = null)
        {
            p.Said = $"{does.TrimEnd()} و فرم {(called is null ? "" : $"«{called}» ")}را پر می‌کند";
            (p.Name, p.Holds, p.Told) = (called ?? "", holds, true);
        }
    }

    /// <summary>The words end with a verb.</summary>
    private static bool Ends(string said) => ComposerText.Words(said) is [.., var last] && Lexicon.Read(last) is var w && (Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.JoinedVerb(w));

    /// <summary>«بین فرم دوم و سوم مدیر مالی تأیید کند»، «بعد از فرم بررسی فنی، مدیر مالی …»، «قبل از فرم خرید …»: where among the forms that is.</summary>
    [GeneratedRegex(@"^(?:و\s+)?(?:(?<p>بین|میان|مابین)|(?<a>بعد|پس)\s+از|(?<b>قبل|پیش)\s+از)\s+(?:پر\s+(?:شدن|کردن)\s+|تکمیل\s+|ثبت\s+)?" + Form + @"(?:[\s\u200c]*های)?[\u200c ]*(?<r>\S[\s\S]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Beside0();
    [GeneratedRegex(@"^(?<n>" + OrdinalWord + @")(?![\p{L}\u200c])\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Nth();

    /// <summary>What is said to happen between two forms, or before or after one of them, put there.</summary>
    private static void Placed(List<Piece> pieces, List<Piece> uses, IReadOnlyList<(string Kind, string Name)> names)
    {
        foreach (var p in pieces.Where(p => p.Name is null).ToList())
        {
            if (Beside0().Match(p.Said.Trim()) is not { Success: true } beside) continue;
            var rest = beside.Groups["r"].Value;
            if (One(ref rest) is not { } one) continue;
            var before = beside.Groups["b"].Success ? one : null;
            if (beside.Groups["p"].Success)
            {
                if (!rest.StartsWith("و ", StringComparison.Ordinal)) continue;
                rest = FormWord().Replace(rest[2..].TrimStart(), "", 1);
                if (One(ref rest) is not { } other || pieces.IndexOf(other) <= pieces.IndexOf(one)) continue;
                before = other;
            }
            rest = rest.TrimStart(' ', '،', ',');
            if (rest.Length < 4 || Doer(rest, names) is null) continue;
            pieces.Remove(p);
            var to = before is not null ? pieces.IndexOf(before) : pieces.IndexOf(one) + 1;
            // (what is at the end of the text has no mark or no space after it)
            if (to < pieces.Count && !p.End.Contains('\n')) p.End = p.End.Trim() is { Length: > 0 } mark ? mark + " " : ". ";
            if (to > 0 && pieces[to - 1].End.Trim().Length == 0 && !pieces[to - 1].End.Contains('\n')) pieces[to - 1].End = ". ";
            p.Said = rest;
            pieces.Insert(to, p);
        }

        // (a form by its number among them, or by its name)
        Piece? One(ref string rest)
        {
            if (Nth().Match(rest) is { Success: true } nth && Ordinal(nth.Groups["n"].Value) is > 0 and var n && n <= uses.Count) { rest = rest[nth.Length..]; return uses[n - 1]; }
            var r = rest;
            if (uses.Where(u => u.Name!.Length > 1).OrderByDescending(u => u.Name!.Length).FirstOrDefault(u => ComposerText.Norm(r.TrimStart('«')).StartsWith(ComposerText.Norm(u.Name) + " ", StringComparison.Ordinal)) is not { } named) return null;
            // (as many letters of it as its name has)
            var cut = 1;
            while (cut < rest.Length && ComposerText.Norm(rest[..cut]) != ComposerText.Norm(named.Name)) cut++;
            rest = rest[cut..].TrimStart('»', ' ', '،', ',');
            return named;
        }
    }

    [GeneratedRegex(@"^" + Form + @"\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FormWord();

    /// <summary>Whoever a sentence or an item of a list says does it; null for nobody.</summary>
    private static string? Doer(string said, IReadOnlyList<(string Kind, string Name)> names)
    {
        var does = Numbered().Replace(said, "", 1).Trim();
        if (does.Length == 0) return null;
        if (!Ends(does)) does = StagesText.ByWhom(does, names) ?? does;
        var text = new ProcessText(does);
        if (text.Clauses.Count == 0) return null;
        var who = new ActorReader(text, names);
        return text.Clauses.Where(c => c is { HasVerb: true, IsCondition: false, IsTime: false }).Select(c => who.Performers(c).FirstOrDefault()?.Actor.Text).FirstOrDefault(x => x is not null);
    }

    /// <summary>What a sentence says that a form holds, and which form that is («فرم مرحله دوم شامل نتیجه و مبلغ است»); null for any other.</summary>
    private static (string? Name, string Holds)? Told(string said)
    {
        foreach (var how in Within().IsMatch(said) ? new[] { AfterColon(), These(), Standing() } : [AfterColon(), These(), Containing(), Inside(), Having()])
            for (var cut = 1; cut < Math.Min(said.Length, LongestName); cut++)
            {
                if (said[cut] is not (' ' or ':' or '،' or '(' or '：')) continue;
                if (Subject().Match(said[..cut]) is not { Success: true } subject || subject.Groups["this"].Success) continue;
                if (how.Match(said[cut..]) is not { Success: true } of || of.Groups["t"].Success && of.Groups["t"].Value.Trim().Length > 0 || Fields(of.Groups["f"].Value) is not { } holds) continue;
                var name = PersianText.Clean(subject.Groups["q"].Success ? subject.Groups["q"].Value : subject.Groups["n"].Value).Trim();
                // («تو فرم باید نام دوره، تاریخ … باشه»: no name of a form)
                if (name.Length == 0 || !StageNo().IsMatch(name) && name is not ("شروع" or "آغاز" or "ابتدا" or "درخواست‌کننده" or "متقاضی") && Proper(name) is null) continue;
                return (name, holds);
            }
        return null;
    }

    /// <summary>What forms are called after, beside the works («فرم اقدام اصلاحی»).</summary>
    private static readonly HashSet<string> Namers = Lexicon.Set("اقدام کارشناسی ارزیابی ارزشیابی داوری غربالگری مصاحبه بازدید بازرسی رسید صدور تحویل استعلام سفارش پرداخت پیگیری پاسخ معرفی تسویه قبول پذیرش انتخاب برنامه گزارش صورتجلسه تحلیل نیازسنجی نظرسنجی رضایت قرارداد حکم مجوز بررسی تعهد تعهدنامه تاییدیه اعلام ابلاغ افتتاح ممیزی کنترل آزمون");

    /// <summary>What another sentence or line says that a form holds, put where that form is filled in.</summary>
    private static void Tell(List<Piece> pieces, int at, List<Piece> uses)
    {
        var said = pieces[at].Said.Trim();
        if (said.Length == 0 || !Any().IsMatch(said)) return;
        // «فرم‌ها: ۱- فرم درخواست وام (مبلغ، مدت) ۲- فرم ارزیابی (امتیاز)», in one line or with each on its own
        if (Lists().Match(said) is { Success: true } lists)
        {
            var one = said[lists.Length..].Trim();
            var lines = new List<int>();
            if (one.Length == 0) for (var j = at + 1; j < pieces.Count && (pieces[j].Said.Trim().Length == 0 || Item().Match(pieces[j].Said.Trim()) is { Success: true, Index: 0 }); j++) lines.Add(j);
            var from = one.Length > 0 ? [one] : lines.Select(j => pieces[j].Said.Trim()).Where(x => x.Length > 0).ToList();
            var all = from.SelectMany(x => Item().Matches(x)).ToList();
            var told = all.Select(m => (Use: Named(Called(m), uses), Holds: Fields(m.Groups["f"].Value))).ToList();
            if (told.Count == 0 || told.Any(x => x.Use is null || x.Holds is null)) return;
            foreach (var (use, holds) in told) Put(use!, holds!);
            foreach (var j in lines.Append(at)) (pieces[j].Said, pieces[j].End) = ("", "");
            return;
        }
        // («نام تجهیز و تعداد در این فرم باشد»: of the one told of before)
        if (InThis().Match(said) is { Success: true } inThis && pieces.Take(at).LastOrDefault(p => p.Name is not null) is { } last && Fields(inThis.Groups["f"].Value) is { } these)
        {
            Put(last, these);
            (pieces[at].Said, pieces[at].End) = ("", pieces[at].End.Contains('\n') ? "\n" : "");
            return;
        }
        var within = Within().IsMatch(said);
        foreach (var how in within ? new[] { AfterColon(), These(), Standing() } : [AfterColon(), These(), Containing(), Inside(), Having()])
        {
            // (the words before the list name the form: the shortest beginning that does)
            for (var cut = 0; cut < Math.Min(said.Length, LongestName); cut++)
            {
                if (cut > 0 && said[cut] is not (' ' or ':' or '،' or '(' or '：')) continue;
                if (Subject().Match(said[..cut]) is not { Success: true } subject) continue;
                var use = subject.Groups["this"].Success ? pieces.Take(at).LastOrDefault(p => p.Name is not null) : Named(Called(subject), uses);
                if (use is null || use.Holds is not null && subject.Groups["this"].Success && !said[..cut].TrimStart().StartsWith("این", StringComparison.Ordinal)) continue;
                if (how.Match(said[cut..]) is not { Success: true } of || of.Groups["t"].Success && of.Groups["t"].Value.Trim().Length > 0 || Fields(of.Groups["f"].Value) is not { } holds) continue;
                Put(use, holds);
                (pieces[at].Said, pieces[at].End) = ("", pieces[at].End.Contains('\n') ? "\n" : "");
                return;
            }
        }
    }

    [GeneratedRegex(@"^(?:و\s+)?(?:در|توی?|داخل)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Within();
    [GeneratedRegex(@"^(?:[-–—•▪●*]|\(?[0-9۰-۹]{1,2}\s*[.)\-–])\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Mark();

    private static void Put(Piece use, string holds)
    {
        if (!use.Told && use.Holds is null && Used().Match(use.Said) is { Success: true } used)
            use.Said = $"{used.Groups["w"].Value}فرم «{use.Name}» را {used.Groups["m"].Value}{used.Groups["v"].Value}" + used.Groups["r"].Value;
        use.Holds = use.Holds is null ? holds : $"{use.Holds}، {holds}";
        use.Told = true;
    }

    /// <summary>The form's name of a match, in quotes or not; null where the words are none («فرم جداگانه»، «فرم شروع»).</summary>
    private static string? Called(Match m)
    {
        return Proper(m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["n"].Value);
    }

    private static string? Proper(string said)
    {
        var name = PersianText.Clean(said).Trim();
        if (name.Length == 0 || name.Length == 1 && !char.IsAsciiLetterOrDigit(name[0]) && !char.IsDigit(name[0]) || NoName().IsMatch(name)) return null;
        var words = ComposerText.Words(name).Select(Lexicon.Read).ToArray();
        return words.Length is > 0 and <= 8 && !words.Any(w => w is "را" or "رو" or "که" or "باید" or "بایستی" or "شامل" or "دارای" || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w)) ? name : null;
    }

    /// <summary>The form that is filled in by this name, or the only one whose name it is a part of.</summary>
    private static Piece? Named(string? name, List<Piece> uses)
    {
        if (name is null) return null;
        var n = ComposerText.Norm(name);
        if (uses.FirstOrDefault(u => ComposerText.Norm(u.Name) == n) is { } same) return same;
        var near = uses.Where(u => ComposerText.ContainsWords(u.Name!, n) || ComposerText.ContainsWords(name, ComposerText.Norm(u.Name))).ToList();
        return near.Count == 1 ? near[0] : null;
    }

    /// <summary>What follows «… را پر می‌کند»: what the form holds, and what else is said there.</summary>
    private static (string? Holds, string Then) After(string rest)
    {
        if (rest.Trim().Length == 0) return (null, "");
        foreach (var how in new[] { AfterColon(), InBrackets(), Containing(), Inside(), Therein(), InThis(), Having(), Beside() })
            if (how.Match(rest) is { Success: true } m && Fields(m.Groups["f"].Value) is { } holds) return (holds, m.Groups["t"].Value);
        return (null, rest);
    }

    /// <summary>A list of information («نام کالا، تعداد و علت خرید»), as it is said; null for anything else.</summary>
    private static string? Fields(string said, bool one = false)
    {
        var s = Head().Replace(said.Trim().Trim('،', ',', ':', '؛', ' ', '.'), "", 1).Trim();
        if (s.Length < 2) return null;
        // («اولویت: بالا/متوسط/پایین»: its choices)
        s = Slashed().Replace(s, m => $"{m.Groups["l"].Value.Trim()} ({string.Join("، ", m.Groups["o"].Value.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))})");
        // («موافق/مخالف، توضیح»: what they think)
        s = EitherOr().Replace(s, m => $"نظر ({string.Join("، ", m.Value.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))})");
        s = Only().Replace(s, "");
        var items = Items(s);
        foreach (var item in items)
        {
            var bare = Brackets().Replace(item, " ").Trim();
            // («موجودی کافی است یا نه»)
            if (OrNot().IsMatch(bare)) continue;
            var words = ComposerText.Words(bare).Select(Lexicon.Read).ToArray();
            if (words.Length is 0 or > 9 || words[0] is "به" or "برای" or "در" or "توسط" or "اگر" or "که" or "سپس" or "بعد") return null;
            if (words.Any(w => w is "را" or "رو" or "که" or "توسط" || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w))) return null;
        }
        return items.Count > 1 || one || items.Count == 1 && (Lexicon.IsData([.. ComposerText.Words(Brackets().Replace(items[0], " ")).Select(Lexicon.Read)]) || LabelTypes.Of(Brackets().Replace(items[0], " ").Trim()) is not null) ? s : null;
    }

    [GeneratedRegex(@"(?<=^|[،,]\s*|\sو\s)(?:فقط|تنها|صرفاً?)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Only();
    [GeneratedRegex(@"\([^()]*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Brackets();
    [GeneratedRegex(@"^[^\n]{3,70}\s+یا\s+(?:نه|خیر)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OrNot();
    [GeneratedRegex(@"(?<=^|[،,]\s*|\sو\s)(?:موافق(?:ت|م)?|تأیید|تایید|قبول|بله)\s*/\s*(?:مخالف(?:ت|م)?|رد|عدم\s+(?:تأیید|تایید)|خیر|نه)(?:\s*/\s*[\p{L}\u200c]+)?(?=\s*(?:[،,]|$|\sو\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EitherOr();
    [GeneratedRegex(@"(?<=^|[،,]\s*|\sو\s)(?<l>[^\s،,:()/][^،,:()/]{1,40}?)\s*(?::\s*|\s(?=\S+/))(?<o>[^\s،,:()/][^،,:()/]{0,30}(?:\s*/\s*[^\s،,:()/][^،,:()/]{0,30}){1,8})(?=\s*(?:[،,]|$|\sو\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Slashed();

    /// <summary>The parts of a list between its commas and «و», none of them inside brackets.</summary>
    private static List<string> Items(string list)
    {
        var parts = new List<string>();
        var (depth, from) = (0, 0);
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && list[i] is '،' or ',' or '؛' or '\n') { parts.Add(list[from..i]); from = i + 1; }
            else if (depth == 0 && list[i] == 'و' && i > 0 && i + 1 < list.Length && char.IsWhiteSpace(list[i - 1]) && char.IsWhiteSpace(list[i + 1])) { parts.Add(list[from..i]); from = i + 1; }
        }
        parts.Add(list[from..]);
        return [.. parts.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }
}
