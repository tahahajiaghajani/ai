using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The kinds of a thing told in a sentence of their own (docs/spec/COMPOSER.md §2.1): «مرخصی سه نوع است: استحقاقی، استعلاجی و بدون حقوق»، «نوع شکایت: کارت، تسهیلات، سایر»،
/// «دو نوع وام داریم: ضروری و مسکن»، «حساب‌ها جاری، پس‌انداز یا سپرده هستند». They are the choices of a piece of information — «نوع مرخصی (استحقاقی، استعلاجی، بدون حقوق)» —, which stands
/// beside its name where it is entered already, else with what whoever starts enters. What becomes of each kind is read afterwards (<see cref="WaysText"/>, <see cref="ChoiceText"/>).
/// </summary>
internal static partial class KindsText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Word = @"[\p{L}\u200c]+";
    private const string Count = @"(?:دو|سه|چهار|پنج|شش|هفت|چند|[2-7۲-۷])";
    private const string Kind = @"(?:نوع|دسته|گروه|حالت|صورت|شکل|مدل|طبقه|قسم|جور|سطح|رده|منظور|هدف|روش|شیوه)";
    private const string Is = @"(?:[\u200c\s]?(?:ه[\u200c\s]?)?(?:اند|ند|هستند|هستن|است|هست|ست|دارد|دارند|داره|دارن|داریم|باشند|باشد)|\s+(?:تقسیم|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی)\s+(?:می[\s\u200c]?شوند|می[\s\u200c]?شود|می[\s\u200c]?شن|شده[\s\u200c]?اند)|\s+وجود\s+دارد)(?![\p{L}])";
    /// <summary>What is done with things of a kind, where a sentence only tells the kinds («به سه منظور انجام می‌شود»).</summary>
    private const string Done = @"(?:انجام|ثبت|صادر|ارائه|ارایه|درخواست|اعلام|تقسیم|تعریف|مطرح|برگزار|بررسی|پذیرفته|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی)\s+(?:می[\s\u200c]?(?:شوند|شود|شن|شه|گیرد|گیرند)|شده[\s\u200c]?(?:اند|است))";
    /// <summary>One kind: a few words, no verb and nothing that joins.</summary>
    private const string One = @"(?:(?:پاسخ|اعتراض|رسیدگی|دسترسی|کمک|ورود|مراجعه)\s+به\s+" + Word + @"|(?!(?:و|یا|را|رو|به|از|که|تا|برای|با|در|هستند|هستن|است|هست|باشند|باشد|دارد|دارند|می|اگر|توسط|باید)" + End + @")" + Word + @")(?:\s+(?:(?!(?:و|یا|را|رو|به|که|تا|برای|با|هستند|هستن|است|هست|باشند|باشد|دارد|دارند|می|اگر|توسط|باید)" + End + @")" + Word + @"|[0-9۰-۹]{1,3}(?![0-9۰-۹]))){0,3}";
    private const string List = One + @"(?:\s*[،,/]\s*" + One + @"){0,7}?\s*(?:(?:[،,]\s*)?(?:و|یا)\s+|[،,/]\s*)" + One;
    /// <summary>What a choice is called by its first word.</summary>
    private const string Named = @"(?:نوع|اولویت|فوریت|وضعیت|درجه|سطح|رده|گروه|دسته|طبقه|علت|دلیل|روش|شیوه|نحوه|کانال|حوزه|موضوع|شدت|اهمیت|رتبه|شیفت|جنسیت|واحد\s+پول|ارز)";

    /// <summary>«مرخصی سه نوع است: …»، «درخواست‌ها دو دسته‌اند: …»، «مأموریت‌ها به دو صورت داخلی و خارجی هستند»، «خرابی‌ها بر اساس شدت به سه سطح تقسیم می‌شوند: …»، «حواله ارزی به سه منظور انجام می‌شود: …».</summary>
    [GeneratedRegex(@"^\s*(?:(?:این|همه[\u200cٔ]?ی?|کلا|معمولا|برای|در)\s+)?(?<x>(?!(?:برای|در|به|ما)" + End + ")" + Word + @"(?:\s+(?!(?:به|بر|از)" + End + "|" + Count + End + ")" + Word + @"){0,2}?)\s+(?:(?:بر[\s\u200c]?اساس|از\s+نظر|از\s+لحاظ|به\s+لحاظ|بر[\s\u200c]?حسب|از\s+حیث)\s+(?<y>" + Word + @"(?:\s+" + Word + @")??)\s+)?(?:(?:به|در|بر)\s+)?" + Count + @"\s+(?<k>" + Kind + @")(?:ی|ٔ)?(?:" + Is + @"|\s+" + Done + @")?\s*[:،؛]?\s*(?<l>" + List + @")(?:\s+(?:هستند|هستن|است|باشند|وجود\s+دارند|دارند|" + Done + @"))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Counted();
    /// <summary>«دو نوع وام داریم: …»، «ما دو جور پروژه داریم، کوچک و بزرگ».</summary>
    [GeneratedRegex(@"^\s*(?:(?:ما|کلا|در\s+بانک|اینجا|(?:در|برای)\s+این\s+(?:فرایند|روال|کار|بخش|بانک))\s+)?" + Count + @"\s+" + Kind + @"\s+(?<x>" + Word + @"(?:\s+" + Word + @")?)\s+(?:داریم|وجود\s+دارد|هست|است)\s*[:،]\s*(?<l>" + List + @")\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WeHave();
    /// <summary>«دستورها از چهار حالت خارج نیست: مسدودی کامل، توقیف مبلغ معین، رفع مسدودی و استعلام گردش حساب».</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+(?!از" + End + ")" + Word + @"){0,2}?)\s+از\s+(?:این\s+)?" + Count + @"\s+(?<k>" + Kind + @")(?:ی|ٔ)?\s+(?:خارج|بیرون)\s+(?:نیست|نیستند|نمی[\s\u200c]?شود)\s*[:،]\s*(?<l>" + List + @")\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NoOther();
    /// <summary>«درخواست‌های تجهیزات به شکل خرید نو، تعمیر یا جابجایی ثبت می‌شود», told without how many: only where what is told later goes by them.</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+(?!(?:به|بر|از)" + End + ")" + Word + @"){0,2}?)\s+به\s+(?<k>شکل|صورت|منظور|روش|شیوه)(?:[\u200c\s]?های?)?\s+(?<l>" + List + @")\s+(?:هستند|است|" + Done + @")\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InForms();
    /// <summary>«اعتراض می‌تواند مربوط به خودپرداز، پایانه فروش یا اینترنت بانک باشد»، «دلیل انتقال ممکن است درخواست شخصی، نیاز سازمان یا ارتقا باشد».</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+(?!(?:می|ممکن)" + End + ")" + Word + @"){0,2}?)\s+(?:می[\s\u200c]?توان(?:د|ند)|می[\s\u200c]?تون(?:ه|ن)|ممکن\s+است|ممکنه)\s+(?:(?:مربوط\s+به|درباره[ٔ\u200c]?ی?|راجع\s+به|از\s+نوع|به\s+صورت|برای|از)\s+)?(?<l>" + List + @")\s+(?:باشد|باشه|باشند|است|هستند)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex CanBe();
    /// <summary>«چک یا شخصی است یا شرکتی»، «سفر زیارتی، سیاحتی یا کاری است».</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @")\s+(?:یا\s+)?(?<l>" + One + @"(?:(?:\s+(?:هستند|هستن|است))?\s*(?:[،,/]|(?:[،,]\s*)?یا\s)\s*" + One + @"){0,7}?(?:\s+(?:هستند|هستن|است))?\s*(?:[،,]\s*)?یا\s+" + One + @")(?<c>\s+(?:هستند|هستن|است))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsOne();
    /// <summary>«ضمانت‌نامه‌ها از نظر نوع به شرکت در مناقصه، حسن انجام تعهدات و پیش‌پرداخت تقسیم می‌شوند».</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+(?!(?:به|بر|از)" + End + ")" + Word + @"){0,2}?)\s+(?:(?:بر[\s\u200c]?اساس|از\s+نظر|از\s+لحاظ|به\s+لحاظ|بر[\s\u200c]?حسب|از\s+حیث)\s+(?<y>" + Word + @"(?:\s+" + Word + @")??)\s+)?به\s+(?<l>" + List + @")\s+(?:تقسیم|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی|تفکیک)\s+(?:می[\s\u200c]?(?:شوند|شود|شن|شه)|شده[\s\u200c]?(?:اند|است))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex PartsInto();
    /// <summary>«سطح دسترسی سه‌تاست: عادی، ویژه و مدیر سیستم».</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+(?!" + Count + ")" + Word + @"){0,3}?)\s+" + Count + @"[\s\u200c]?(?:تا(?:ست|\s+است|\s+هست|\s+هستند|یند)?|مورد\s+(?:است|هستند|دارد|داریم))\s*[:،]\s*(?<l>" + List + @")\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SoMany();
    /// <summary>«بیمه‌نامه‌های کارکنان: عمر، درمان، حوادث»: only where what is told later goes by them.</summary>
    [GeneratedRegex(@"^\s*(?<x>" + Word + @"[\u200c\s]?ها(?:ی)?(?:\s+" + Word + @"){0,2})\s*:\s*(?<l>" + List + @")\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Several();
    /// <summary>«نوع شکایت: کارت، تسهیلات»، «اولویت‌ها: بحرانی، بالا، عادی»، «انواع مرخصی: …»، «گزینه‌های نوع درخواست: …».</summary>
    [GeneratedRegex(@"^\s*(?:گزینه[\s\u200c]?های\s+)?(?<x>(?:" + Named + @"|انواع)(?:[\u200c\s]?ها)?(?:ی)?(?:\s+" + Word + @"){0,3}?)\s*(?::|عبارتند\s+از\s*:?|عبارت\s+است\s+از\s*:?|شامل)\s*(?<l>" + List + @")(?:\s+(?:است|هستند|می[\s\u200c]?باشد|می[\s\u200c]?شود))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Titled();
    /// <summary>«حساب‌ها جاری، پس‌انداز یا سپرده بلندمدت هستند»، «خریدها یا کالا هستند یا خدمات»، «وام‌ها یا ضروری‌اند یا ازدواج یا مسکن»، «نامه‌های وارده عادی یا محرمانه هستند»، «نوع درخواست عادی یا ضروری است».</summary>
    [GeneratedRegex(@"^\s*(?<x>(?:" + Word + @"ها(?:ی(?:\s+" + Word + @")?)?|" + Named + @"\s+" + Word + @")(?:\s+" + Word + @")??)\s+(?:می[\s\u200c]?توان(?:ند|د)\s+|(?:یا|یکی\s+از)\s+)?(?<l>" + One + @"(?:(?:\s+(?:هستند|هستن|است))?\s*(?:[،,/]|(?:[،,]\s*)?یا\s)\s*" + One + @"){0,7}?(?:\s+(?:هستند|هستن|است))?\s*(?:[،,]\s*)?یا\s+" + One + @")(?:\s+(?:هستند|هستن|است|باشند|باشد|می[\s\u200c]?باشند))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Either();
    /// <summary>«نوع کارت را انتخاب می‌کند که می‌تواند نقدی، هدیه یا اعتباری باشد».</summary>
    [GeneratedRegex(Begin + @"(?<x>" + Named + @"(?:\s+(?!را|رو)" + Word + @"){0,2})(?<m>\s+(?:را|رو)\s+[^.؛;،,\n()]{3,40}?(?:می[\s\u200c]?(?:کند|کنه|نویسد|نویسه|زند|دهد)|کند|بکند|بنویسد))\s*[،,]?\s*(?:که\s+)?(?:می[\s\u200c]?(?:تواند|تونه)|یا|یکی\s+از|شامل|ممکن\s+است)\s+(?<l>" + List + @")\s+(?:باشد|باشه|است|هست)(?=\s*(?:[.؛;،,\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MayBe();
    /// <summary>«نوع ضمانت‌نامه را مشخص می‌کند که یکی از این‌هاست: …»، «شدت خرابی را می‌نویسد: کم، متوسط یا زیاد».</summary>
    [GeneratedRegex(Begin + @"(?<x>(?:" + Named + @"|میزان|مقدار|اندازه)(?:\s+(?!(?:را|رو|و|به|از|با)" + End + ")" + Word + @"){0,2})(?<m>\s+(?:را|رو)\s+(?:" + Word + @"\s+){0,2}?(?:می[\s\u200c]?(?:کند|کنه|کنند|نویسد|نویسه|نویسند|گوید|گه|گویند|زند|دهد|دهند)|کند|بکند|بنویسد|بگوید))\s*(?:[،,]?\s*(?:که\s+)?(?:یکی\s+از\s+(?:این[\s\u200c]?ها|این\s+موارد|موارد\s+زیر)(?:[\s\u200c]?(?:ست|است|هست))?)\s*)?[:،]\s*(?<l>" + List + @")(?=\s*(?:[.؛;\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneOfThese();
    /// <summary>«نوع مرخصی را از بین استحقاقی، استعلاجی و زایمان انتخاب می‌کند».</summary>
    [GeneratedRegex(Begin + @"(?<x>(?:" + Named + @"|میزان|مقدار|اندازه)(?:\s+(?!(?:را|رو|و|به|از|با)" + End + ")" + Word + @"){0,2})\s+(?:را|رو)\s+(?:هم\s+)?(?:از\s+(?:بین|میان)|یکی\s+از|بین)\s+(?<l>" + List + @")\s+(?<v>(?:انتخاب|مشخص|تعیین|معلوم)\s+(?:می[\s\u200c]?)?(?:کند|کنه|کنند))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Among();
    /// <summary>«نوع خسارت را از فهرست (آتش‌سوزی، سرقت) انتخاب می‌کند».</summary>
    [GeneratedRegex(Begin + @"(?<x>(?:" + Named + @"|میزان|مقدار|اندازه)(?:\s+(?!(?:را|رو|و|به|از|با)" + End + ")" + Word + @"){0,2})\s+(?:را|رو)\s+(?:از\s+)?(?:(?:بین|میان|فهرست|لیست|گزینه[\s\u200c]?های|یکی\s+از)\s*)+(?<l>\([^()\n]{3,200}\))\s+(?<v>(?:انتخاب|مشخص|تعیین|معلوم|وارد|ثبت)\s+(?:می[\s\u200c]?)?(?:کند|کنه|کنند))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FromBrackets();
    /// <summary>«خسارت را گزارش می‌کند و میزانش را می‌گوید: …»: of what was just told.</summary>
    [GeneratedRegex(Begin + @"(?<o>" + Word + @")(?<a>\s+(?:را|رو)\s+[^.؛;:\n()]{2,50}?\s)(?<x>" + Named + @"|میزان|مقدار|اندازه)[\u200c]?(?:ش|اش|ٔ?\s+(?:آن|ان))(?=\s+(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Its();
    /// <summary>«شکایت را بررسی و دسته‌بندی می‌کند: …»: whoever looks at it says of which kind it is.</summary>
    [GeneratedRegex(Begin + @"(?<o>" + Word + @")\s+(?:را|رو)\s+(?:(?<w>" + Word + @")\s+(?:می[\s\u200c]?(?:کند|کنه)\s+)?و\s+)?(?:دسته|طبقه|گروه)[\s\u200c]?بندی\s+می[\s\u200c]?(?:کند|کنه|کنند)\s*[:،]\s*(?<l>" + List + @")(?=\s*(?:[.؛;\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sorts();
    [GeneratedRegex(Begin + @"(?:(?:مشخص|تعیین|اعلام|معلوم)\s+می[\s\u200c]?(?:کند|کنه)|می[\s\u200c]?(?:گوید|گه|نویسد|نویسه))\s+(?:که\s+)?(?:(?!(?:آن|ان|این)" + End + ")" + Word + @"\s+)??(?<a>" + Word + @")\s+(?:است|هست)\s+یا\s+(?:نه|خیر)(?:\s+(?:است|هست))?(?=\s*(?:[.؛;،,\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsOrNot();
    /// <summary>What is most often said to be of one kind or another.</summary>
    private const string Asked = "(?<x>درخواست|سفر|مأموریت|ماموریت|خرید|شکایت|مرخصی|خودرو|پروژه|کالا|قرارداد|مشتری|حساب|کارت|وام)";
    /// <summary>«مشخص می‌کند داخلی است یا خارجی».</summary>
    [GeneratedRegex(@"(?<v>(?:مشخص|تعیین|اعلام|انتخاب|معلوم)\s+می[\s\u200c]?(?:کند|کنه))\s+(?:که\s+)?(?<a>" + One + @")\s+(?:است|هست)\s+یا\s+(?<b>" + One + @")(?:\s+(?:است|هست))?(?=\s*(?:[.؛;،,\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Which();

    /// <summary>«شکایت‌های کارت می‌رود به اداره بانکداری الکترونیک، …»: with its verb where it belongs (not «می‌ره پیش اداره حقوقی تأیید کنه»).</summary>
    [GeneratedRegex(Begin + @"(?<v>(?:می[\s\u200c]?)?(?:رود|روند|ره|رن|رسد|رسه|برود|بروند|بره|برن))\s+(?:به|برای|پیش|نزد)\s+(?<w>[^،,.؛;\n]{2,40}?)(?=\s*(?:[،,.؛;\n]|$)|\s+و\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex GoesTo();

    /// <summary>A sentence or a line, without the mark that ends it.</summary>
    [GeneratedRegex(@"[^.؟!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    /// <summary>Whoever starts enters something in this sentence.</summary>
    [GeneratedRegex(Begin + @"(?:درخواست|تقاضا)\s+[^.؛\n]{0,40}?(?:می[\s\u200c]?)?(?:دهد|دهند|ده|دن|بدهد|کند|کنند|کنه|دارد|داره|زند|زنه)" + End + "|" + Begin + @"(?:ثبت|وارد|پر|تکمیل|درخواست|تقاضا|اعلام|ارسال|تشکیل)\s+(?:را\s+)?(?:می[\s\u200c]?)?(?:کند|کنند|کنه|کنن|نماید|نمایند|دهد|دهند|ده|دن|بدهد|بکند|شود|زند|زنه)|" + Begin + @"می[\s\u200c]?(?:نویسد|نویسند|نویسه|زند)|" + Begin + @"ثبت\s+" + Word, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Enters();
    /// <summary>Whether it speaks of kinds at all.</summary>
    [GeneratedRegex(Kind + "|انواع|گزینه|اولویت|فوریت|وضعیت|ها\\s|یا\\s|شدت|رتبه", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Any();

    /// <summary>Words no kind is («نام، شماره و تاریخ» after a colon are information).</summary>
    private static bool Information(string one) => ComposerText.Words(one).Select(Lexicon.Read).ToArray() is [var first, ..] && (Lexicon.Data.Contains(first) && first is not ("کارت" or "حساب" or "مدارک" or "سند" or "کالا") || first is "اسم" or "عدد" or "متن" or "اختیاری" or "اجباری" or "الزامی" or "لازم" || Verb(first));

    /// <summary>What is always written down of a thing, and never one of its kinds.</summary>
    private static bool Written(string one) => ComposerText.Words(one).Select(Lexicon.Read).FirstOrDefault() is null or "نام" or "تاریخ" or "شماره" or "مبلغ" or "کد" or "تعداد" or "عنوان" or "شرح" or "توضیح" or "توضیحات" or "ادرس" or "نشانی" or "تلفن" or "ساعت" or "مدت" or "میزان" or "مقدار" or "امضا" or "اختیاری" or "اجباری" or "الزامی" or "لازم";

    /// <summary>«وام ضروری تا سقف ۵۰ میلیون تومان»: what one of the kinds says more of itself.</summary>
    [GeneratedRegex(@"\s+(?<d>(?:تا\s+سقف|با\s+سقف|تا\s+مبلغ|حداکثر|بالای|زیر|تا)\s+[^،,.؛;\n]{0,60}?(?:تومان|تومن|ریال|روز|ماه|سال|ساعت|هفته|درصد|نفر))(?=\s*(?:[،,.؛;]|و\s|یا\s|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Detail();

    /// <summary>«توقیف مبلغ معین (که مبلغش هم باید ثبت شود)».</summary>
    [GeneratedRegex(@"(?<k>(?<=[:،,]\s{0,3}|\sو\s|\sیا\s)\p{L}[^،,:()\n]{1,39}?)\s{0,3}\(\s{0,3}که\s+(?<f>[\p{L}]+?)(?:ش|\s+آن|\s+ان)?\s+(?:هم\s+|نیز\s+)?(?:باید\s+)?(?:ثبت|نوشته|وارد|درج|ذکر|مشخص|قید)\s+(?:شود|بشه|می[\s\u200c]?شود|گردد)\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithIts();

    /// <summary>The text with its kinds beside what they are of; the same text where it tells of none.</summary>
    /// <param name="notes">What a kind said of itself that is in no choice.</param>
    /// <param name="amounts">Kinds that are only amounts (<see cref="Bands"/>): nobody chooses them.</param>
    /// <param name="held">Words said to be an amount in a way that was not read: nobody chooses these either.</param>
    /// <param name="unsure">What is told of one kind and could not be said whole.</param>
    public static string Rewrite(string text, List<string>? notes = null, IReadOnlyList<(string Label, string Option)>? amounts = null, IReadOnlyList<string>? held = null, List<string>? unsure = null)
    {
        var known = (amounts?.Select(a => a.Option) ?? []).Concat(held ?? []).Select(ComposerText.Norm).ToHashSet(StringComparer.Ordinal);
        text = Whose(OneByOne(ByLines(text, amounts ?? [], [.. (held ?? []).Select(ComposerText.Norm)], unsure)));
        if (Any().IsMatch(text)) text = Listed(text, notes, known);
        for (var pass = 0; pass < 3; pass++)
        {
            var next = ByUse(text, known);
            if (next == text) break;
            text = next;
        }
        text = ByCases(text, known);
        text = AskedOfSome(Needs(Called(Ordinals(text))));
        return Patterns.IsMatch(text, @"\([^()\n]{2,80}،") ? GoesTo().Replace(text, m => ComposerText.Words(m.Groups["w"].Value).Select(Lexicon.Read).Any(w => Verb(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "تا" or "که") ? m.Value : $"به {m.Groups["w"].Value} {m.Groups["v"].Value}") : text;
    }

    /// <summary>A choice of words that are its kinds: «نوع دستور (مسدودی کامل، توقیف مبلغ معین، …)».</summary>
    [GeneratedRegex(Begin + @"(?:نوع|علت|دلیل|موضوع|وضعیت|دسته|دسته[\s\u200c]?بندی|گروه|طبقه|طبقه[\s\u200c]?بندی|سطح|شدت|اولویت|فوریت|هدف|منظور|روش)(?:\s" + Word + @"){0,3}\s\((?<l>[^()\n]{5,240})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Choice();

    /// <summary>
    /// «مسدودی و توقیف را مرکز عملیات اجرا می‌کند»، «استعلام به شعبه می‌رود» of «مسدودی کامل»، «توقیف مبلغ معین»، «استعلام گردش حساب»: kinds called by their first word, where no other begins with it, are told by the
    /// whole of their names. Only where a case may stand: at the beginning of a sentence, after a comma, «و» or «برای».
    /// </summary>
    private static string Called(string text)
    {
        foreach (var list in Choice().Matches(text).Select(m => (At: m.Index + m.Length, Kinds: Items(m.Groups["l"].Value))).Where(x => x.Kinds.Count >= 2).ToList())
        {
            foreach (var kind in list.Kinds.Where(k => k.Contains(' ')))
            {
                var first = kind[..kind.IndexOf(' ')];
                if (first.Length < 3 || NoWord.Contains(ComposerText.Norm(first)) || ComposerText.Norm(first) is "غیر" or "بدون" or "بیش" or "کمتر" or "نامه" or "درخواست" || Lexicon.TitleHeads.Contains(ComposerText.Norm(first)) || list.Kinds.Count(k => k == first || k.StartsWith(first + " ", StringComparison.Ordinal)) > 1) continue;
                var at = text.IndexOf(kind, StringComparison.Ordinal);
                if (at < 0) continue;
                // (a mention with the whole name is left as it is)
                text = text[..(at + kind.Length)] + Patterns.Replace(text[(at + kind.Length)..], @"(?<=(?:^|[.؛\n،,:]\s{0,3}|(?<![\p{L}\u200c])(?:و|ولی|اما|برای|در|اگر)\s))" + Regex.Escape(first) + "(?!" + Regex.Escape(kind[first.Length..]) + End + ")" + @"(?=\s(?:را|رو|هم|نیز|اما|ولی|باید|به|با|باشد|بود|است|و\s" + Word + @"\s(?:را|رو|هم|به|باید)|مستقیم|فقط)" + End + ")", kind);
            }
            // «بدرفتاری را می‌دهد به رئیس شعبه که پیگیری کند، اشتباه در تراکنش را به معاون شعبه که سند اصلاحی را صادر کند»: it goes to them, for that
            foreach (var kind in list.Kinds)
                text = Patterns.Replace(text, @"(?<=(?:^|[.؛\n،,])\s{0,3}(?:و\s+)?)" + Regex.Escape(kind) + @"\s+(?:را|رو)\s+(?:(?:هم|نیز)\s+)?(?:" + Gives + @"\s+(?:به|دست)\s+(?<w>[^.؛\n،,]{3,50}?)|(?:به|دست)\s+(?<w>[^.؛\n،,]{3,50}?)(?:\s+" + Gives + @")?)\s+(?:که|تا)\s+(?=\p{L})", m => $"{kind} به {m.Groups["w"].Value} می‌رود تا ");
        }
        return text;
    }
    private const string Gives = @"(?:می[\s\u200c]?(?:ده(?:د|ند)?|سپار(?:د|ند|ه)|فرست(?:د|ند|ه))|ارجاع\s+(?:می[\s\u200c]?)?(?:ده(?:د|ند)?|کن(?:د|ه)|شود|شه))";

    /// <summary>The kinds a sentence lists.</summary>
    private static string Listed(string text, List<string>? notes, HashSet<string> known)
    {
        // «مشخص می‌کند داخل شهر است یا خارج شهر»
        // «می‌گوید فوری است یا نه. خرابی فوری را … خرابی غیرفوری …»: two kinds of it
        text = IsOrNot().Replace(text, m => m.Groups["a"].Value is var a && Patterns.Match(text[(m.Index + m.Length)..], Begin + @"(?<t>" + Word + @")\s+غیر[\s\u200c]?" + Regex.Escape(a) + End) is { Success: true } not && Used(text[(m.Index + m.Length)..], not.Groups["t"].Value + " " + a) && Label(not.Groups["t"].Value) is { } which
            ? $"{which} ({a}، غیر{a}) را مشخص می‌کند" : m.Value);
        // (not «مشخص می‌کند که خودرو آسیب دیده است یا نه»، «سالم است یا معیوب»: what it is found to be)
        text = Which().Replace(text, m =>
        {
            var (one, other) = (m.Groups["a"].Value, m.Groups["b"].Value);
            // («نشانی و عنوان پروژه را می‌نویسد و مشخص می‌کند درخواست عادی است یا فوری»: of what is said there, not of what was told before it)
            var thing = Patterns.Match(one, "^" + Asked + @"\s+(?=\S)") is { Success: true } there ? there : Patterns.Match(text[..m.Index], Asked + End + @"[^.\n]*$");
            if (thing.Success && thing.Index == 0 && one.StartsWith(thing.Value, StringComparison.Ordinal)) one = one[thing.Length..];
            return !thing.Success || ComposerText.Norm(other) is "نه" or "خیر" || Lexicon.State(ComposerText.Norm(one)) && ComposerText.Norm(one) is not ("داخلی" or "خارجی" or "عادی") ? m.Value : $"نوع {thing.Groups["x"].Value} ({one}، {other}) را {m.Groups["v"].Value}";
        });
        text = Its().Replace(text, m => Lexicon.Finite.Contains(ComposerText.Norm(m.Groups["o"].Value)) ? m.Value : $"{m.Groups["o"].Value}{m.Groups["a"].Value}{m.Groups["x"].Value} {m.Groups["o"].Value}");
        text = MayBe().Replace(text, m => m.Groups["x"].Value.Contains('(') || Items(m.Groups["l"].Value) is not { Count: >= 2 } of ? m.Value : $"{m.Groups["x"].Value} ({string.Join("، ", of)}){m.Groups["m"].Value}");
        // («… را می‌گوید: …»: what somebody says of it is entered)
        text = OneOfThese().Replace(text, m => m.Groups["x"].Value.Contains('(') || Items(m.Groups["l"].Value) is not { Count: >= 2 } of || !of.All(Plain) ? m.Value : $"{m.Groups["x"].Value} ({string.Join("، ", Told(of))}){Says().Replace(m.Groups["m"].Value, "مشخص می‌کند")}");
        text = FromBrackets().Replace(text, m => $"{m.Groups["x"].Value} {m.Groups["l"].Value} را {m.Groups["v"].Value}");
        text = Among().Replace(text, m => Items(m.Groups["l"].Value) is not { Count: >= 2 } of || !of.All(Plain) ? m.Value : $"{m.Groups["x"].Value} ({string.Join("، ", Told(of))}) را {m.Groups["v"].Value}");
        text = Sorts().Replace(text, m => Items(m.Groups["l"].Value) is not { Count: >= 2 } of || !of.All(Plain) || Label(m.Groups["o"].Value) is not { } label ? m.Value
            : $"{m.Groups["o"].Value} را {(m.Groups["w"].Success ? m.Groups["w"].Value : "بررسی")} می‌کند و {label} ({string.Join("، ", Told(of))}) را مشخص می‌کند");
        for (var pass = 0; pass < 4; pass++)
        {
            var next = OneOf(text, notes, known);
            if (next == text) break;
            text = next;
        }
        return text;
    }

    /// <summary>«نوع آن»، «سطحش»، «گروه آن»: of what was just spoken of.</summary>
    [GeneratedRegex(Begin + @"(?<h>نوع|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی|دسته|طبقه|گروه|رده|سطح|درجه|شدت|اولویت|فوریت|اندازه|میزان)(?:[\u200c]?(?:ش|اش)|ٔ?\s+(?:آن|ان|این))(?=\s*(?:[،,.]|$)|\s+(?:را|رو|و|هم)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Pronoun();
    [GeneratedRegex(Begin + @"(?:درخواست|تقاضای?)\s+(?<t>(?!(?:می|را|رو|خود|و|به|از|با)" + End + ")" + Word + @")|" + Begin + @"(?:(?<a>" + Word + @")\s+)?(?<t>(?!(?:می|را|رو|خود|و|به|از|با)" + End + ")" + Word + @")(?:\s+(?:خود|خودش))?\s+(?:را|رو|و)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Spoken();

    /// <summary>«دبیرخانه موضوع نامه و گروه آن را ثبت می‌کند»: «گروه نامه».</summary>
    private static string Whose(string text)
    {
        for (var pass = 0; pass < 3 && Pronoun().Match(text) is { Success: true } m; pass++)
        {
            var from = text.LastIndexOfAny(['.', '\n', '؛'], Math.Max(0, m.Index - 1)) + 1;
            // (the last thing named there: «موضوع نامه و»، «پیش‌نویس قرارداد را»، «درخواست دسترسی می‌دهد و»; else in the sentence before: «کارمند خرابی را گزارش می‌کند. کارشناس سطحش را …»)
            var before = from > 1 ? text.LastIndexOfAny(['.', '\n', '؛'], from - 2) + 1 : 0;
            var of = SpokenOf(text[from..m.Index]) ?? (from > 0 ? SpokenOf(text[before..from]) : null);
            if (of is null) return text;
            text = $"{text[..m.Index]}{m.Groups["h"].Value} {Singular(of)}{text[(m.Index + m.Length)..]}";
        }
        return text;
    }

    private static string? SpokenOf(string here) => Spoken().Matches(here).Select(x => x.Groups["t"].Value).LastOrDefault(t => ComposerText.Norm(t) is var n && !NoThing(n) && !Lexicon.Jobs.Contains(n) && !Lexicon.TitleHeads.Contains(n) && !Lexicon.Work.Contains(n) && !Lexicon.Enter.Contains(n) && !Lexicon.Approve.Contains(n) && !Lexicon.Applicants.Any(a => a is [var one] && one == n));

    private static string OneOf(string text, List<string>? notes, HashSet<string> known)
    {
        foreach (Match s in Sentence().Matches(text))
        {
            // (a line of a list, or of a form's fields, is read where it stands)
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (Bullet().IsMatch(text.AsSpan(line, Math.Min(6, text.Length - line)))) continue;
            // («وام ضروری تا سقف ۵۰ میلیون تومان و وام مسکن»: how much of one is no part of its name)
            var said = KindWord().IsMatch(s.Value) ? Detail().Replace(s.Value, "") : s.Value;
            // («توقیف مبلغ معین (که مبلغش هم باید ثبت شود)»: information of that kind alone)
            var alone = new List<string>();
            if (KindWord().IsMatch(said)) said = WithIts().Replace(said, m => { alone.Add($"{m.Groups["f"].Value} (فقط برای {m.Groups["k"].Value.Trim()})"); return m.Groups["k"].Value; });
            if (said.Contains('(')) continue;
            var before = text[..s.Index];
            var after = text[(s.Index + s.Length)..].TrimStart('.', '؛', ';', ' ');
            foreach (var way in new[] { WeHave(), NoOther(), SoMany(), Counted(), Titled(), PartsInto(), CanBe(), Either(), IsOne(), InForms(), Several() })
            {
                if (way.Match(said) is not { Success: true } m) continue;
                var (thing, list) = (m.Groups["x"].Value, Items(m.Groups["l"].Value));
                // («نامه‌های | وارده عادی، محرمانه یا …», of which «نامه عادی» is told later: «وارده» is of the thing)
                if (list.Count >= 2 && list[0].Split(' ') is [_, _, ..] parts && !Used(after, list[0]) && Enumerable.Range(1, parts.Length - 1).FirstOrDefault(n => Used(after, string.Join(' ', parts.Skip(n)))) is > 0 and var over)
                {
                    thing = $"{thing} {string.Join(' ', parts.Take(over))}";
                    list[0] = string.Join(' ', parts.Skip(over));
                }
                if (list.Count < 2 || !list.All(Plain)) continue;
                // (told without how many: only where what is told later goes by them)
                if (way == InForms() || way == Several()) { if (list.Count(o => AsCase(after, Bare(o, thing))) < 2) continue; }
                else if (way == IsOne() || way == CanBe())
                {
                    if (list.Any(Somebody) || NoThing(ComposerText.Norm(thing)) && !Patterns.IsMatch(thing, "^" + Named) || way == IsOne() && !m.Groups["c"].Success && !m.Groups["l"].Value.Contains(" است", StringComparison.Ordinal) || !list.Any(o => AsCase(after, Bare(o, thing)))) continue;
                }
                // («متقاضیان دو دسته‌اند: دانشجو و کارمند. اولی باید …»: people too, where what is told later goes by their kinds)
                if (Label(thing, m.Groups["k"].Value, m.Groups["y"].Value, m.Groups["k"].Success || way == WeHave() || way == SoMany() ? () => Nth().IsMatch(after) || list.Count(o => AsCase(after, Bare(o, thing))) >= 2 : null) is not { } label) continue;
                var of = Told(list);
                // («سطح ۱، سطح ۲»: by the word they are counted with)
                // («قراردادها خرید، خدمات یا اجاره‌اند»: said to be the kinds; after a colon alone they may be information)
                var listed = way == Titled() || way == Several();
                if (of.Count < 2 || of.Any(o => (listed ? Information(o) : Written(o)) && !(m.Groups["k"].Success && ComposerText.Words(o)[0] == ComposerText.Norm(m.Groups["k"].Value)))) continue;
                // («خرید دو نوع است: جزئی و عمده. تا ۵۰ میلیون تومان جزئی است و …»: the amount says which it is; whoever begins says so only where that is asked)
                if (known.Count > 0 && of.All(o => known.Contains(ComposerText.Norm(Bare(o, thing)))) && Field(before + "\u0001" + after, label, thing, m.Groups["k"].Value) is null) return $"{before.TrimEnd()} {after}".Trim();
                if (Detail().IsMatch(s.Value) && KindWord().IsMatch(s.Value)) notes?.Add($"شرح می‌گوید «{s.Value.Trim()}»؛ {string.Join("، ", Detail().Matches(s.Value).Select(d => $"«{d.Groups["d"].Value}»"))} در فرم نیامده است. اگر فرم نباید بیش از آن بپذیرد، حد مجاز را در تنظیمات فیلد بگذارید.");
                if (Beside(before, after, label, thing, of, m.Groups["k"].Value, itself: way == IsOne() || way == CanBe() || way == Either()) is not { } placed) return text;
                var told = $"{label} ({string.Join("، ", of)})";
                if (alone.Count > 0 && placed.IndexOf(told, StringComparison.Ordinal) is >= 0 and var stands) placed = placed.Insert(stands + told.Length, "، " + string.Join("، ", alone));
                return placed;
            }
        }
        return text;
    }

    /// <summary>The kinds beside the information they are of, where it is entered already («نوع شکایت»، «طبقه‌بندی»), else with what whoever starts enters: right after the first sentence that enters something.</summary>
    /// <param name="named">The text names the information itself: no other that is only called «موضوع» or «دسته» is it.</param>
    private static string? Beside(string before, string after, string label, string thing, List<string> kinds, string kind = "", bool itself = false, bool named = false)
    {
        var choices = $" ({string.Join("، ", kinds)})";
        if (before.Length > 0 && !char.IsWhiteSpace(before[^1])) before += " ";
        var marked = before + "\u0001" + after;
        if (Field(marked, label, thing, kind, itself, named) is { } at) return marked.Insert(at, choices).Replace("\u0001", "", StringComparison.Ordinal);
        var whole = before + after;
        // (before anything is told of one of them: «رئیس شعبه درخواست را با شرح می‌فرستد. نظر مشورتی را …»)
        var told = Sentence().Matches(whole).ToList();
        var cases = told.FindIndex(x => kinds.Any(k => AsCase(x.Value.Trim(), k)));
        if ((told.FirstOrDefault(x => Enters().IsMatch(x.Value)) is { } enters && (cases < 1 || told.IndexOf(enters) < cases) ? enters
            : cases > 0 ? told.Take(cases).LastOrDefault(x => DoesSomething().IsMatch(x.Value)) : null) is not { } starts)
            // («متقاضیان دو دسته‌اند: دانشجو و کارمند. اولی باید …»: they are who begins, and nothing else is told of it)
            return before.Trim().Length == 0 && cases <= 0 && OfPeople(Singular(ComposerText.Words(thing)[0])) is var who && Lexicon.Applicants.Any(a => a is [var one] && one == ComposerText.Norm(who)) ? $"{who} {label}{choices} را ثبت می‌کند. {after.TrimStart()}".TrimEnd() : null;
        var end = starts.Index + starts.Length;
        while (end < whole.Length && whole[end] is '.' or '؛' or ';') end++;
        return $"{whole[..(starts.Index + starts.Length)].TrimEnd()}. فرم شروع این فیلد را هم داشته باشد: {label}{choices}. {whole[end..].TrimStart()}".TrimEnd();
    }

    /// <summary>Information that has choices by its name and is entered somewhere without them: «نوع وام»، «منظور حواله»، «طبقه‌بندی»، «اندازه پروژه».</summary>
    private const string Typed = @"(?:نوع|دلیل|علت|موضوع|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی|دسته|طبقه|گروه|رده|سطح|درجه|شدت|اولویت|فوریت|اندازه|منظور|هدف|میزان|حالت|شکل|روش|شیوه|نحوه)";
    [GeneratedRegex(Begin + @"(?<!(?:هر|دو|سه|چهار|پنج|شش|چند|همه|همین|این|آن|ان)\s)(?<h>" + Typed + @")(?:\s+(?!(?:و|را|رو|هم|نیز|به|در|با|از|که|یا|ثبت|وارد|پر|تکمیل|مشخص|انتخاب|تعیین|درخواست\s+(?:می|را))" + End + ")(?<w>" + Word + @")(?:\s+(?!(?:و|را|رو|هم|نیز|به|در|با|از|که|یا|ثبت|وارد|پر|تکمیل|مشخص|انتخاب|تعیین)" + End + ")(?<w>" + Word + @"))?)?(?!\s*\()(?=\s*(?:[،,.؛;\n]|$)|\s+(?:و|را|رو|هم|نیز|ثبت|وارد|پر|تکمیل|مشخص|انتخاب|تعیین)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Fields();

    /// <summary>Where the name of the information ends that these kinds are of; null when none is entered.</summary>
    private static int? Field(string text, string label, string thing, string kind = "", bool itself = false, bool named = false)
    {
        var said = Patterns.Match(text, Begin + string.Join(@"[\s\u200c]+", ComposerText.Words(label).Select(Regex.Escape)) + End + @"(?!\s*\()(?=\s*(?:[،,.]|(?:و|را|رو|هم|ثبت|وارد|پر|تکمیل|درخواست|ارسال)\s))");
        if (said.Success && Entered(text, said.Index)) return said.Index + said.Length;
        // (not of «ما دو جور پروژه داریم», which are kinds of a thing)
        if (itself && Own(text, thing) is { } own) return own;
        var (its, about) = (ComposerText.Words(label), ComposerText.Words(thing).SelectMany(w => new[] { w, Lexicon.Singular(w), Patterns.Replace(w, "ها(?:ی)?$", "") }).ToHashSet(StringComparer.Ordinal));
        var fields = Fields().Matches(text).Where(m => Entered(text, m.Index)).Select(m => (At: m.Index + m.Length, Head: ComposerText.Norm(m.Groups["h"].Value), Of: m.Groups["w"].Captures.Select(c => ComposerText.Norm(c.Value)).ToList())).ToList();
        bool Of(List<string> words) => words.All(w => about.Contains(w) || its.Contains(w));
        // («منظور حواله» of «حواله ارزی به سه منظور»; «اندازه پروژه» of «دو جور پروژه»; «نوع بیمه» of «بیمه‌نامه‌ها»)
        foreach (var fits in new Func<(int At, string Head, List<string> Of), bool>[] { f => f.Head == its[0] && Of(f.Of), f => f.Head == ComposerText.Norm(kind) && Of(f.Of), f => f.Of.Count > 0 && Of(f.Of) && f.Head is not ("هدف" or "منظور" or "میزان" or "روش" or "شیوه" or "نحوه" or "شدت" or "اولویت" or "فوریت"), f => f.Head == "نوع" && f.Of.Count > 0 && about.Any(w => w.StartsWith(f.Of[0], StringComparison.Ordinal)) })
            if (fields.Where(fits).ToList() is { Count: > 0 } some) return some[0].At;
        if (named) return null;
        // («… با شماره، تاریخ و طبقه‌بندی ثبت می‌کند»)
        return fields.Where(f => f.Of.Count == 0 && f.Head is not ("هدف" or "منظور" or "میزان" or "روش" or "شیوه" or "نحوه" or "شدت" or "اولویت" or "فوریت")).ToList() is [var one] ? one.At : null;
    }

    /// <summary>«کاربری ملک را می‌نویسد. کاربری یا مسکونی است یا تجاری»: what the kinds are of is itself what is entered, with whose it is beside it.</summary>
    private static int? Own(string text, string thing)
    {
        if (thing.Contains(' ') || Lexicon.Goods.Contains(ComposerText.Norm(thing)) || Lexicon.Things.Contains(ComposerText.Norm(thing))) return null;
        var m = Patterns.Matches(text, Begin + Regex.Escape(thing) + @"\s+(?!(?:و|یا|را|رو|هم|به|در|با|از|که|است|هست)" + End + ")" + Word + @"(?!\s*\()(?=\s*[،,]|\s+(?:و|را|رو|ثبت|وارد|پر|تکمیل|مشخص|انتخاب|تعیین)" + End + ")").FirstOrDefault(x => Entered(text, x.Index) && !Patterns.IsMatch(text[..x.Index], @"(?:درخواست|تقاضای?)\s+$"));
        return m is null ? null : m.Index + m.Length;
    }

    /// <summary>The words stand elsewhere in the text.</summary>
    private static bool Used(string text, string words) => words.Length > 1 && Patterns.IsMatch(text, Begin + string.Join(@"[\s\u200c]+", words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + @"(?:[\s\u200c]?ها)?" + End);

    /// <summary>Something is told of this kind alone: «برای بیمه درمان …»، «تعمیر را پشتیبانی …»، «خرید نو باید …».</summary>
    private static bool AsCase(string text, string kind, bool strict = false)
    {
        if (strict && ComposerText.Words(kind).Select(Lexicon.Read).ToArray() is var said && (said.Length == 0 || said.Any(NoWord.Contains) || said.All(w => w.Length < 3))) return false;
        var words = string.Join(@"[\s\u200c]+", kind.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + @"(?:[\s\u200c]?ها(?:ی)?)?" + End;
        return Patterns.IsMatch(text, @"(?:^|[.؛;\n،,]\s{0,3}|(?<![\p{L}\u200c])(?:و|ولی|اما)\s+)(?:(?:اگر|اگه|چنانچه|برای|در)\s+)?(?:" + Word + @"\s+){0,2}?" + words + @"\s+(?:را|رو|حتما|باید|به|با|باشد|بود|است|نیاز|نیازی|فقط|و|یا|توسط|رد)" + End)
            || Patterns.IsMatch(text, Begin + @"(?:اگر|اگه|چنانچه|برای)\s+(?:" + Word + @"\s+){0,2}?" + words)
            // («کارشناس اعتبارات کارت نقدی را تأیید می‌کند»، «در کارت نقدی کارشناس …»)
            || Patterns.IsMatch(text, Begin + @"(?<!(?:درخواست|تقاضای?|فرم)\s+)" + Word + @"\s+" + words + @"\s+(?:را|رو)" + End) || Patterns.IsMatch(text, @"(?:^|[.؛;\n،,]\s{0,3})(?:و\s+)?در\s+(?:" + Word + @"\s+)??" + words);
    }

    /// <summary>The kinds as choices: without what each begins with («شکایت از کارکنان، شکایت از خدمات»، «وام ضروری، وام مسکن»).</summary>
    private static List<string> Told(List<string> list)
    {
        var all = list.Select(x => x.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var same = 0;
        while (all.All(w => w.Length > same + 1 && w[same] == all[0][same])) same++;
        // («سطح ۱، سطح ۲»: a number alone tells nothing)
        if (same > 0 && !all.Any(w => char.IsDigit(w[same][0]))) return [.. all.Select(w => string.Join(' ', w.Skip(same))).Distinct()];
        // («استعلام حساب، انسداد یا رفع انسداد»: as they are said, where only one of them has it)
        return [.. list.Distinct()];
    }

    /// <summary>No verb is in it: «رد می‌شوند» is no kind.</summary>
    private static bool Plain(string kind) => !ComposerText.Words(kind).Any(w => Verb(Lexicon.Read(w)) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w));

    /// <summary>A verb, and no noun («خرید»، «ساخت»).</summary>
    private static bool Verb(string w) => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) && w is not ("خرید" or "ساخت" or "پرداخت");

    [GeneratedRegex("نوع|دسته|گروه|سطح|حالت|جور|منظور", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex KindWord();
    [GeneratedRegex(@"می[\s\u200c]?(?:گوید|گه|گویند)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Says();

    [GeneratedRegex(@"^\s*(?:[-–•*●▪]|[0-9۰-۹]{1,2}\s*[-–.)])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bullet();

    [GeneratedRegex(Begin + @"(?:مشخص|تعیین|انتخاب|معلوم|ذکر|اظهار)\s+(?:می[\s\u200c]?)?(?:کند|کنند|کنه|کنن|بکند|شود)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Chooses();

    /// <summary>The name stands in a sentence where something is written down.</summary>
    internal static bool Entered(string text, int at)
    {
        var from = text.LastIndexOfAny(['.', '\n', '؛', '\u0001'], Math.Max(0, at - 1)) + 1;
        var to = text.IndexOfAny(['.', '\n', '؛'], at);
        var said = text[from..(to < 0 ? text.Length : to)];
        return (Enters().IsMatch(said) || Chooses().IsMatch(said) || said.Contains("فرم شروع این فیلد", StringComparison.Ordinal)) && !Patterns.IsMatch(said, @"^\s*(?:و\s+)?(?:اگر|اگه|چنانچه|بسته\s+به|برای)" + End);
    }

    private static List<string> Items(string list) => [.. Patterns.Split(list, @"\s*[،,/]\s*(?:(?:و|یا)\s+)?|\s+(?:و|یا)\s+").Select(x => Patterns.Replace(x.Trim(), @"\s+(?:هستند|هستن|است|هست)$|[\s\u200c]اند$|^یا\s+", "")).Where(x => x.Length > 0)];

    [GeneratedRegex(@"^\s*(?<x>" + Word + @"(?:\s+" + Word + @"){0,4}?)\s+(?:(?:به|در|بر)\s+)?" + Count + @"\s+" + Kind + @"(?:ی|ٔ)?(?:" + Is + @"|\s+" + Done + @")?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex HowMany();
    /// <summary>What a sentence that only says how many kinds there are is about: «درخواست پشتیبانی» of «درخواست‌های پشتیبانی دو دسته‌اند»; null for other words.</summary>
    public static string? Thing(string words) => HowMany().Match(words) is { Success: true } m ? Patterns.Replace(Patterns.Replace(m.Groups["x"].Value, @"\s+(?:بر[\s\u200c]?اساس|از\s+نظر|از\s+لحاظ|به\s+لحاظ|بر[\s\u200c]?حسب|از\s+حیث)\s.*$", ""), @"^(\p{L}+)[\u200c]?ها(?:ی)?(?=\s|$)", "$1") : null;

    /// <summary>What the choice is called: «نوع مرخصی» of «مرخصی سه نوع است»، «اولویت» of «اولویت‌ها».</summary>
    /// <param name="people">Whether the kinds of people are a choice here.</param>
    private static string? Label(string of, string kind = "", string by = "", Func<bool>? people = null)
    {
        var words = PersianText.Clean(of).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => ComposerText.Norm(w) is not ("هم" or "نیز" or "کلا" or "معمولا")).ToList();
        if (words.Count == 0) return null;
        if (words[0] == "انواع") return words.Count > 1 ? "نوع " + string.Join(' ', words.Skip(1).Select((w, i) => i == 0 ? Singular(w) : w)) : null;
        if (Patterns.IsMatch(ComposerText.Norm(words[0]), "^" + Named + "(?:\\s?ها)?$")) { words[0] = Singular(words[0]); return string.Join(' ', words); }
        // (somebody is no thing of kinds: «کارکنان دو گروه‌اند»)
        var one = OfPeople(Singular(words[0]));
        if (Lexicon.People(ComposerText.Norm(one)) && people?.Invoke() != true || Lexicon.Finite.Contains(ComposerText.Norm(one)) || ComposerText.Norm(one) is "ما" or "من" or "این" or "ان" or "فرم" or "فرایند" or "مرحله" or "مراحل" or "کار" or "وقت") return null;
        // («خرابی‌ها بر اساس شدت به سه سطح …»، «حواله به سه منظور …»)
        if (by.Trim() is { Length: > 1 } what) return $"{what} {one}";
        return (ComposerText.Norm(kind) is "منظور" or "هدف" or "روش" or "شیوه" or "سطح" or "رده" ? ComposerText.Norm(kind) : "نوع") + " " + one;
    }

    /// <summary>«متقاضیان»، «کارکنان» as one of them.</summary>
    private static string OfPeople(string word) => ComposerText.Norm(word) is "کارکنان" or "پرسنل" or "کارمندان" ? "کارمند" : word.EndsWith("یان", StringComparison.Ordinal) && word.Length > 5 ? Patterns.Replace(word, "(?<=[وا])یان$|ان$", "")
        : word.EndsWith("ان", StringComparison.Ordinal) && word.Length > 5 && Lexicon.People(ComposerText.Norm(word[..^2])) ? word[..^2] : word;

    internal static string Singular(string word)
    {
        var w = Patterns.Replace(word, @"(?:\u200c|(?<=\p{L}))ها(?:ی)?$", "");
        return w == word && Lexicon.Singular(ComposerText.Norm(word)) is var known && known != ComposerText.Norm(word) ? known : w;
    }

    /// <summary>A kind without the name of the thing («وام مسکن» of «نوع وام»: «مسکن»).</summary>
    private static string Bare(string kind, string label)
    {
        var (words, of) = (kind.Split(' ', StringSplitOptions.RemoveEmptyEntries), ComposerText.Words(label));
        return words.Length > 1 && of.Length > 1 && ComposerText.Norm(words[0]) == of[^1] ? string.Join(' ', words.Skip(1)) : kind;
    }
}
