using System.Text.RegularExpressions;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What is said of a piece of information beside its name (docs/spec/COMPOSER.md §2.1): whether it must be filled, how it is entered, from where to
/// where it may be, how long, what it is counted in, its choices or its list, what stands there at first — in brackets («تعداد (عدد، حداقل ۱)»), after
/// the name («توضیحات که اختیاری است»، «فوریت با گزینه‌های عادی و فوری»: <see cref="Beside"/>) or in a sentence of its own («همهٔ فیلدها اجباری‌اند»،
/// «مدت نباید بیشتر از ۱۲ باشد»: <see cref="Said"/>).
/// </summary>
internal sealed partial record FieldRule
{
    /// <summary>The kind of field (<c>FieldTypes</c>).</summary>
    public string? Kind { get; init; }
    public bool? Must { get; init; }
    public decimal? Min { get; init; }
    public decimal? Max { get; init; }
    /// <summary>The fewest and the most letters or digits.</summary>
    public int? Least { get; init; }
    public int? Most { get; init; }
    public string? Unit { get; init; }
    /// <summary>What stands there at first.</summary>
    public string? Given { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public string? List { get; init; }
    /// <summary>How it must stand to other information, and the words that name that («نباید از تعداد درخواستی بیشتر باشد»: at most as much); no words: to
    /// the day it is entered («از امروز به بعد»: <see cref="Day"/>).</summary>
    public (string Op, IReadOnlyList<int> Than)? Against { get; init; }
    /// <summary>To that day, so much after or before it («حداقل ۳ روز بعد از امروز»: «+ P3D»).</summary>
    public string? Shift { get; init; }

    /// <summary>What a check names the day something is entered by («&gt;= [امروز]»).</summary>
    public const string Today = "امروز";

    private static readonly HashSet<string> Musts = Lexicon.Set("اجباری الزامی ضروری"), Mays = Lexicon.Set("اختیاری دلخواه غیراجباری غیرالزامی غیرضروری");
    private static readonly HashSet<string> Letters = Lexicon.Set("کاراکتر کارکتر نویسه حرف رقم رقمی کلمه");
    private static readonly HashSet<string> Is = Lexicon.Set("باشد باشه باشند باشن است هست هستند میباشد میباشند اند شود بشود بشه شوند");

    /// <summary>How something is entered, by any name for it (their words joined: «چند انتخابی» is «چندانتخابی»).</summary>
    private static readonly Dictionary<string, string> Kinds = Names(
        ("text", "متن|متنی|متن کوتاه|متن ساده|تک خطی|یک خطی|رشته"), ("textarea", "متن بلند|متن طولانی|متن چندخطی|چندخطی|چند خط|متن آزاد|متن مفصل|جعبه متن"),
        ("number", "عدد|عددی|عدد صحیح|عدد اعشاری|رقم|فقط عدد|به عدد"), ("currency", "مبلغ|مبلغی|ریالی|مبلغ ریالی|پول|مبلغ به ریال|تومانی"), ("percent", "درصدی"),
        ("date", "تاریخ|تاریخ شمسی|تاریخ جلالی|تقویم|انتخاب تاریخ"), ("datetime", "تاریخ و ساعت|تاریخ و زمان"), ("time", "زمان|ساعت و دقیقه"),
        ("file", "فایل|فایلی|پیوست|ضمیمه|آپلود|آپلود فایل|بارگذاری|بارگذاری فایل|پی دی اف|pdf|فایل پیوست|یک فایل"), ("files", "چند فایل|فایل ها|چند پیوست|چندفایلی"), ("image", "عکس|تصویر|تصویری"),
        ("checkbox", "تیک|چک باکس|تیک زدنی|تیکی|بله خیر|بله یا خیر|بلی خیر|بله و خیر|بله نه|آره یا نه|دو حالته"), ("switch", "روشن خاموش|کلید"),
        ("multiselect", "چندانتخابی|چندگزینه ای|چندتایی|انتخاب چندتایی|انتخاب چندگانه|انتخاب چند مورد|چند مورد|چند گزینه"), ("radio", "رادیویی|رادیو|دکمه رادیویی"),
        ("select", "کشویی|فهرست کشویی|لیست کشویی|منوی کشویی|منو|انتخابی|تک انتخابی|تک گزینه ای|گزینه ای|لیستی|فهرست|لیست|کمبو|کومبو|از لیست|از فهرست"),
        ("user", "شخص|کاربر|انتخاب کاربر|انتخاب شخص|انتخاب همکار|انتخاب کارمند|از کاربران|از بین کاربران|از همکاران|از بین همکاران|از کارکنان|از بین کارکنان|یکی از همکاران|یکی از کارکنان|یکی از پرسنل|یکی از کارمندان|یکی از کاربران|یک نفر از همکاران|یک نفر از کارکنان|از پرسنل|از کارمندان|یک همکار"),
        ("orgUnit", "واحد سازمانی|انتخاب واحد|از واحدهای سازمانی|از بین واحدهای سازمانی|از چارت سازمانی"), ("mobile", "موبایل|شماره موبایل|تلفن همراه|شماره همراه"), ("nationalCode", "کد ملی"), ("email", "ایمیل"),
        ("signature", "امضا"), ("rating", "ستاره|ستاره ای|امتیاز ستاره ای"));

    private static Dictionary<string, string> Names(params (string Kind, string Said)[] of) =>
        of.SelectMany(k => k.Said.Split('|').Select(s => (Said: Joined(ComposerText.Words(s).Select(Lexicon.Read)), k.Kind))).DistinctBy(x => x.Said).ToDictionary(x => x.Said, x => x.Kind, StringComparer.Ordinal);

    private static string Joined(IEnumerable<string> words) => string.Concat(words);

    /// <summary>One chosen among others.</summary>
    private static bool Chooses(string? kind) => kind is "select" or "radio" or "multiselect";

    // ================================================================== in brackets

    /// <summary>What brackets beside a label say of it; null when they hold something else (its details, choices alone).</summary>
    public static FieldRule? Of(ProcessText text, IReadOnlyList<int> at)
    {
        if (at.Count is 0 or > 60) return null;
        var rule = new FieldRule();
        var known = 0;
        var rest = new List<int>();
        var pieces = Pieces(text, at);
        // («مبلغ حواله (به یورو)»; «(یورو، دلار)» are choices)
        if (pieces is [var only] && only.Select(text.Word).SkipWhile(w => w is "به" or "بر" or "حسب").ToList() is [var coin] && LabelReader.Currencies.Contains(coin)) return new() { Unit = coin };
        // («(۴ تا ۶ سال، ۷ تا ۹ سال)»، «(زیر ۵ سال، بالای ۵ سال)»: what there is to choose from, not from where to where it may be)
        var spans = pieces.Where(p => Piece(text, p) is { } r && (r.Min ?? r.Max) is not null).ToList();
        var bands = spans.Count > 1 && (spans.Skip(1).Aggregate(Piece(text, spans[0]), (all, p) => all?.And(Piece(text, p)!)) is not { } joined || joined.Min >= joined.Max)
            || spans.Count > 0 && pieces.Any(p => p.Any(i => text.Tokens[i].Number) && Piece(text, p) is null);
        // («نوع وام (ضروری، ازدواج، مسکن)»: one of the kinds, not that it must be filled in)
        var kinds = pieces.Any(p => p.Count == 1 && LabelReader.Ordinary.Contains(text.Word(p[0])));
        foreach (var piece in pieces)
        {
            if (bands && spans.Contains(piece) || kinds && piece.Count == 1 && text.Word(piece[0]) == "ضروری") rest.AddRange(piece);
            else if (Piece(text, piece) is { } one && rule.And(one) is { } both) { rule = both; known++; }
            // («عدد و اجباری»)
            else if (piece.FindIndex(1, i => text.Word(i) == "و") is > 0 and var and && and + 1 < piece.Count && Piece(text, piece[..and]) is { } left && Piece(text, piece[(and + 1)..]) is { } right && rule.And(left)?.And(right) is { } all) { rule = all; known++; }
            else rest.AddRange(piece);
        }
        if (known == 0) return null;
        if (rest.Count == 0) return rule;
        // what is left are its choices («کشویی: عادی، فوری»، «عادی، فوری، اجباری»), or the brackets say something else besides
        var options = LabelReader.Options(text, rest);
        return options.Count >= 2 && options.All(o => ComposerText.Words(o).Length <= 5) && (rule.Kind is null || Chooses(rule.Kind)) ? rule with { Options = options } : null;
    }

    /// <summary>What stands between its commas; the choices after «کشویی:» apart from it.</summary>
    private static List<List<int>> Pieces(ProcessText text, IReadOnlyList<int> at)
    {
        var pieces = new List<List<int>> { new() };
        foreach (var i in at)
        {
            var t = text.Tokens[i];
            if (pieces[^1].Count > 0 && (t.Comma || t.Before.Contains('؛') || t.Before.Contains(';') || t.Before.Contains('/') || (t.Colon || t.Before.Contains('-') || t.Before.Contains('–')) && !First(pieces[^1]).StartsWith("پیش", StringComparison.Ordinal))) pieces.Add([]);
            pieces[^1].Add(i);
        }
        return pieces;
        string First(List<int> piece) => text.Word(piece[0]);
    }

    /// <summary>One thing said of it.</summary>
    private static FieldRule? Piece(ProcessText text, List<int> at)
    {
        var w = at.Select(text.Word).ToList();
        var from = 0;
        var to = w.Count;
        while (from < to)
        {
            // («یک روز»: a length of time)
            if (w[from] == "یک" && from + 1 < to && LabelReader.Measures.Contains(w[from + 1])) break;
            if (w[from] is "فیلد" or "باید" or "فقط" or "حتما" or "الزاما" or "بصورت" or "و" or "نوع" or "یک" or "مقدار" && !(from + 1 < to && w[from + 1] is "پیش" or "پیشفرض") || w[from] is "گزینه" && from + 1 < to && w[from + 1] is "ها" or "های") from += w[from] == "گزینه" ? 2 : 1;
            else if (from + 1 < to && (w[from] == "از" && w[from + 1] == "نوع" || w[from] == "به" && w[from + 1] is "صورت" or "شکل" or "شکلی")) from += 2;
            else break;
        }
        while (to > from && Is.Contains(w[to - 1])) to--;
        if (from == to) return null;
        w = w[from..to];
        at = at[from..to];
        // «اجباری»، «غیر اجباری»، «اجباری نیست»، «می‌تواند خالی باشد»
        if (w is [var one] && (Musts.Contains(one) || Mays.Contains(one))) return new() { Must = Musts.Contains(one) };
        if (w is ["غیر", var un] && Musts.Contains(un) || w is [var non, "نیست" or "نیستند" or "نباشد" or "نباشه" or "نباشند"] && Musts.Contains(non)) return new() { Must = false };
        if (w is ["پر", "کردن", .., var asked] && w.Count <= 5 && (Musts.Contains(asked) || Mays.Contains(asked))) return new() { Must = Musts.Contains(asked) };
        if (w is ["می" or "میتواند" or "میتونه", .., "خالی"] or ["می" or "میتواند" or "میتونه", .., "خالی", "بماند" or "بمونه" or "گذاشته"]) return new() { Must = false };
        if (w is ["خالی", "نباشد" or "نباشه" or "نماند" or "نمونه"]) return new() { Must = true };
        if (Kinds.TryGetValue(Joined(w), out var kind)) return new() { Kind = kind };
        // «پیش‌فرض: عادی»، «مقدار پیش‌فرض ۱»، «عادی پیش‌فرض»
        var given = w[0] == "مقدار" ? 1 : 0;
        given = w.Count > given && w[given] == "پیشفرض" ? given + 1 : w.Count > given + 1 && w[given] == "پیش" && w[given + 1] == "فرض" ? given + 2 : 0;
        if (given > 0)
        {
            while (given < w.Count && w[given] is "ان" or "برابر" or "با" or "ش" or "اش") given++;
            return given < w.Count && w.Count - given <= 6 ? new() { Given = text.Raw(at.Skip(given).ToList()).Trim(' ', ':', '«', '»') } : null;
        }
        // «از فهرست شعب»، «انتخاب از لیست انواع وام»
        var chosen = w[0] == "انتخاب" ? 1 : 0;
        if (w.Count > chosen + 2 && w[chosen] == "از" && (w[chosen + 1] is "فهرست" or "لیست" || w[chosen + 1] == "بین" && w[chosen + 2] is "فهرست" or "لیست"))
        {
            // («… از فهرست انواع وام | انتخاب می‌کند»)
            var list = at.Skip(chosen + (w[chosen + 1] == "بین" ? 3 : 2)).TakeWhile(i => text.Word(i) is not ("انتخاب" or "میشود" or "شود" or "باشد" or "است" or "می")).ToList();
            var named = Joined(list.Select(text.Word));
            // («از فهرست واحدها»، «از لیست کارکنان»: the organisation's own)
            if (named is "واحدها" or "واحدهایسازمانی" or "واحدهاسازمانی" or "واحدهایسازمان" or "واحدهایبانک" or "ادارات" or "ادارهها") return new() { Kind = "orgUnit" };
            if (named is "کارکنان" or "همکاران" or "کاربران" or "پرسنل" or "کارمندان" or "کارکنانبانک" or "پرسنلبانک") return new() { Kind = "user" };
            return list.Count is > 0 and <= 6 ? new() { List = text.Raw(list) } : null;
        }
        // «۱۰ رقمی»، «حداکثر ۲۰۰ کاراکتر»
        if (w.Count > 1 && Letters.Contains(w[^1]))
        {
            if (w[^1] == "کلمه") return null;
            if (w.Count == 2 && PersianAmount.TryParse(w[0], out var exact) && exact.Value is >= 1 and <= 4000) return new() { Least = (int)exact.Value, Most = (int)exact.Value };
            return LabelReader.Limits(text, at.SkipLast(1).ToList()) is { } length && (length.Max ?? 1) is >= 1 and <= 4000 && (length.Min ?? 1) is >= 0 and <= 4000 ? new() { Least = (int?)length.Min, Most = (int?)length.Max } : null;
        }
        if (Day(w) is { } day) return new() { Against = (day, []) };
        if (FromToday(w) is { } so) return so;
        if (LabelReader.Limits(text, at) is { } limits)
            // («بیشتر از صفر»: one at least)
            return new() { Min = limits.Min == 0 && w[0] is "بیشتر" or "بیش" or "بزرگتر" or "بزرگ" or "بالاتر" or "بالای" ? 1 : limits.Min, Max = limits.Max, Unit = LabelReader.Measures.Contains(w[^1]) && !(w[^1] is "عدد") ? w[^1] : null };
        // «به ماه»، «ساعت»
        if (w is [var alone] && LabelReader.Measures.Contains(alone) || w is ["به" or "بر" or "حسب", var measure] && LabelReader.Measures.Contains(measure) || w is ["بر", "حسب", var by] && LabelReader.Measures.Contains(by)) return new() { Unit = w[^1] };
        return null;
    }

    /// <summary>«از امروز به بعد»، «نباید قبل از امروز باشد»، «نباید در گذشته باشد»، «تا امروز»: how a date stands to the day it is entered; null for anything else.</summary>
    private static string? Day(IReadOnlyList<string> said)
    {
        var w = said.Where(x => !Is.Contains(x) && x is not ("تاریخ" or "حتما" or "فقط" or "باید" or "ان" or "روز")).ToList();
        var not = w.Count > 0 && w[0] is "نباید" or "نمیتواند" or "نمیتونه" ? 1 : w.Count > 1 && w[0] == "نمی" && w[1] is "تواند" or "تونه" ? 2 : 0;
        w = [.. w.Skip(not)];
        if (w.Count > 1 && w[^1] == "تر") w = [.. w.SkipLast(2), w[^2] + "تر"];
        return (not > 0, w) switch
        {
            (true, ["قبل" or "پیش" or "زودتر" or "کمتر", "از", "امروز"] or ["از", "امروز", "قبلتر" or "عقبتر" or "زودتر" or "کمتر" or "قبل" or "گذشته"]) => ">=",
            (true, ["بعد" or "پس" or "دیرتر" or "بیشتر", "از", "امروز"] or ["از", "امروز", "جلوتر" or "بعدتر" or "دیرتر" or "بیشتر"]) => "<=",
            (true, ["گذشته"] or ["در" or "برای" or "از", "گذشته"] or ["مربوط", "به", "گذشته"] or ["گذشته", "ها"]) => ">=",
            (true, ["اینده"] or ["در" or "برای" or "از", "اینده"] or ["مربوط", "به", "اینده"]) => "<=",
            (false, ["از", "امروز", "به", "بعد"] or ["امروز", "به", "بعد"] or ["امروز", "یا", "بعد", ..] or ["حداقل", "امروز"]) => ">=",
            (false, ["از", "فردا", "به", "بعد"] or ["فردا", "به", "بعد"] or ["بعد" or "پس" or "دیرتر", "از", "امروز"] or ["حداقل", "فردا"] or ["در", "اینده"] or ["اینده"]) => ">",
            (false, ["تا", "امروز"] or ["حداکثر", "امروز"] or ["حداکثر", "تا", "امروز"] or ["امروز", "یا", "قبل", ..] or ["در", "گذشته"] or ["گذشته"]) => "<=",
            (false, ["قبل" or "پیش" or "زودتر", "از", "امروز"]) => "<",
            _ => null,
        };
    }

    /// <summary>«حداقل ۳ روز بعد از امروز»، «حداکثر یک ماه بعد از تاریخ درخواست»، «نباید زودتر از ۳ روز بعد از امروز باشد»: how long after or before the day it is entered; null for anything else.</summary>
    private static FieldRule? FromToday(IReadOnlyList<string> said)
    {
        if (Span().Match(string.Join(' ', said.Where(x => !Is.Contains(x) && x is not ("حتما" or "فقط")))) is not { Success: true } m) return null;
        if (PlanParser.Duration(m.Groups["n"].Value + " " + m.Groups["u"].Value) is not { } length || !Bpm.Calendar.IsoDuration.TryParse(length, out var by) || by.IsZero) return null;
        var (least, after) = (m.Groups["q"].Value is "حداقل" or "دستکم" or "لااقل" or "نباید کمتر از" or "نباید زودتر از", m.Groups["s"].Value is "بعد" or "پس" or "دیرتر");
        // (a week before it at least is no later than that)
        return new() { Against = (least == after ? ">=" : "<=", []), Shift = $"{(after ? '+' : '-')} {length}" };
    }

    [GeneratedRegex(@"^(?:باید )?(?<q>حداقل|دستکم|لااقل|حداکثر|حداکثر تا|تا|نباید کمتر از|نباید زودتر از|نباید بیشتر از|نباید دیرتر از) (?<n>\S+(?: و \S+)?) (?<u>روز|هفته|ماه)(?: کاری)? (?<s>بعد|پس|دیرتر|قبل|پیش|زودتر) از (?:تاریخ |روز |زمان )?(?:امروز|درخواست|ثبت|ثبت درخواست)$", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Span();

    /// <summary>Both; null when they say two different things of one.</summary>
    private FieldRule? And(FieldRule o)
    {
        if (Kind is not null && o.Kind is not null && Kind != o.Kind || Must is not null && o.Must is not null && Must != o.Must || Unit is not null && o.Unit is not null && Unit != o.Unit || Given is not null && o.Given is not null || Against is not null && o.Against is not null || List is not null && o.List is not null
            // («(۴ تا ۶ سال، ۷ تا ۹ سال)»: choices)
            || Min is not null && o.Min is not null || Max is not null && o.Max is not null || Least is not null && o.Least is not null || Most is not null && o.Most is not null) return null;
        return this with
        {
            Kind = o.Kind ?? Kind, Must = o.Must ?? Must, Min = o.Min ?? Min, Max = o.Max ?? Max, Least = o.Least ?? Least, Most = o.Most ?? Most, Unit = o.Unit ?? Unit, Given = o.Given ?? Given, List = o.List ?? List, Against = o.Against ?? Against, Shift = o.Shift ?? Shift,
            Options = o.Options.Count > 0 ? o.Options : Options,
        };
    }

    /// <summary>The information with what is said of it.</summary>
    public SaidLabel On(SaidLabel l) => l with
    {
        Optional = Must is { } must ? !must : l.Optional, Must = Must ?? l.Must, Kind = Kind ?? (Options.Count > 0 && l.Kind is not null && !Chooses(l.Kind) ? null : l.Kind), Min = Min ?? l.Min, Max = Max ?? l.Max, Least = Least ?? l.Least, Most = Most ?? l.Most,
        Unit = Unit ?? l.Unit, Given = Given ?? l.Given, List = List ?? l.List, Check = Against is { Than.Count: 0 } day ? $"{day.Op} [{Today}]{(Shift is null ? "" : " " + Shift)}" : l.Check, Options = Options.Count > 0 ? Options : l.Options, YesNo = Kind is "checkbox" or "switch" || Kind is null && Options.Count == 0 && l.YesNo,
    };

    // ================================================================== after the name

    private const string Stop = @"(?:(?:و|یا|را|رو|که|باشد|باشه|باشند|است|هست|دارد|داره|داشته|انتخاب|ثبت|وارد|مشخص|تعیین|اعلام|تکمیل|پر|بگذار|بگذارید|اضافه|تعریف|برای|در)(?![\p{L}\u200c])|ن?می(?=[\s\u200c]))";
    private const string Item = @"(?!" + Stop + @")[\p{L}\p{N}][\p{L}\p{N}\u200c]*(?:[ \u200c]+(?!" + Stop + @")[\p{L}\p{N}][\p{L}\p{N}\u200c]*){0,3}";
    private const string KindWords = @"(?:(?:فهرست|لیست|منوی)\s+)?کشویی|چند[\s\u200c]*انتخابی|چند[\s\u200c]*گزینه[\s\u200c]*ای|تک[\s\u200c]*انتخابی|رادیویی|عدد(?:ی|\s+صحیح)?|مت(?:ن|نی)(?:\s+(?:بلند|کوتاه|آزاد))?|تاریخ(?:\s+و\s+ساعت)?|فایل(?:ی|\s+پیوست)?|عکس|تصویر|تیک(?:ی|\s*زدنی)?|چک[\s\u200c]*باکس|بله[\s/،]*(?:یا|و)?\s*خیر|مبلغ|درصد|ساعت";
    /// <summary>What may follow what is said of one: its end, or the sentence going on.</summary>
    private const string Ends = @"(?=\s*(?:[،,؛;.:)\n]|$)|\s+(?:و|را|رو|که|باشد|باشه|است|وارد|ثبت|انتخاب|پر)(?!\p{L}))";

    /// <summary>«فوریت با گزینه‌های عادی و فوری».</summary>
    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<ra>\s+(?:را|رو))?\s+(?:با|دارای)\s+(?:گزینه|حالت|انتخاب|مقدار)[\s\u200c]*های(?:\s+زیر)?\s*:?\s*(?<x>" + Item + @")(?:\s*(?:[،,/]\s*(?:(?:و|یا)\s+)?|\s(?:و|یا)\s+)(?<x>" + Item + @"))+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithChoices();
    /// <summary>«نوع مرخصی به صورت کشویی (استحقاقی، استعلاجی)»، «تعداد از نوع عدد».</summary>
    [GeneratedRegex(@"(?<=[\p{L}\p{N}])(?<ra>\s+(?:را|رو))?\s+(?:از\s+نوع|به[\s\u200c]*صورت|به\s+شکل)\s+(?<k>" + KindWords + @")(?:\s*\((?<in>[^()\n]*)\))?" + Ends, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfKind();
    /// <summary>«توضیحات که اختیاری است»، «کد ملی که پر کردنش الزامی است».</summary>
    [GeneratedRegex(@"(?<close>\))?\s+که\s+(?:پر\s*کردن(?:ش|\s+آن)?\s+)?(?<k>اختیاری|اجباری|الزامی|ضروری|دلخواه)(?<is>\s*(?:است|هست|باشد|باشه|نیست|نباشد)|[\s\u200c]?ه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asked();
    /// <summary>«مدت که حداکثر ۱۲ ماه است».</summary>
    [GeneratedRegex(@"(?<=(?<w>[\p{L}\u200c]+))\s+که\s+(?:باید\s+)?(?<l>(?:حداقل|حداکثر|بین|از)\s+[^،,.؛;()\n]{1,40}?)\s+(?:باشد|باشه|است)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bounded();
    /// <summary>«مدت که بیشتر از ۱۲ نشود»، «تعداد که نباید از ۵ کمتر باشد».</summary>
    [GeneratedRegex(@"(?<=(?<w>[\p{L}\u200c]+))\s+که\s+(?:(?<not>نباید)\s+)?(?:(?<m>بیشتر|بالاتر|فراتر|بزرگ[\s\u200c]?تر|کمتر|پایین[\s\u200c]?تر|کوچک[\s\u200c]?تر)\s+از\s+(?<n>" + Amount + @")|از\s+(?<n>" + Amount + @")\s+(?<m>بیشتر|بالاتر|فراتر|بزرگ[\s\u200c]?تر|کمتر|پایین[\s\u200c]?تر|کوچک[\s\u200c]?تر))\s+(?<is>نباشد|نباشه|نشود|نشه|باشد|باشه|شود|بشود|بشه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NotOver();
    /// <summary>«تاریخ نیاز که نباید قبل از امروز باشد».</summary>
    [GeneratedRegex(@"(?<=(?<w>[\p{L}\u200c]+))\s+که\s+(?<r>(?:(?:باید|نباید)\s+)?(?:(?:حداقل|حداکثر|از|تا|قبل|بعد|پس|پیش|در|مربوط|به|دیرتر|زودتر|تاریخ)\s+){0,4}(?:امروز|فردا|گذشته|آینده)(?:\s+(?:به\s+بعد|[\p{L}\u200c]+تر))?)\s+(?:باشد|باشه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfDay();
    /// <summary>«تعداد که نباید صفر باشد»، «مبلغ که باید بزرگ‌تر از صفر باشد».</summary>
    [GeneratedRegex(@"(?<=(?<w>[\p{L}\u200c]+))\s+که\s+(?:نباید\s+(?:صفر|۰|0)|(?:باید\s+)?(?:بیشتر|بزرگ[\s\u200c]?تر|بالاتر)\s+از\s+(?:صفر|۰|0))\s+(?:باشد|باشه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfZero();
    private const string Amount = @"(?:[0-9۰-۹]|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود|صد|هزار|دوازده|پانزده|بیست)(?:[^،,.؛;()\n]{0,40}?)";

    /// <summary>«نتیجه مصاحبه را قبول یا رد ثبت کند»، «سطح ریسک را کم، متوسط یا زیاد مشخص می‌کند».</summary>
    [GeneratedRegex(@"(?<l>(?<!\p{L})(?:نتیجه|نتیجهٔ|نتیجه‌ی|وضعیت|سطح|نوع|درجه|رتبه|اولویت|فوریت|شدت|رأی|رای|نظر)(?:\s+(?!را(?!\p{L})|و(?!\p{L}))[\p{L}\u200c]+){0,3}?)\s+(?:را|رو)\s+(?:به[\s\u200c]*صورت\s+)?(?<x>" + Item + @")(?:\s*[،,]\s*(?<x>" + Item + @"))*\s*(?:[،,]\s*)?\s(?:یا|و\s+یا)\s+(?<x>" + Item + @")\s+(?<v>ثبت|وارد|مشخص|تعیین|اعلام|انتخاب|می[\s\u200c]?نویسد|می[\s\u200c]?نویسه|بنویسد|بنویسه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Either();

    /// <summary>«درصد پیشرفت را از ۰ تا ۱۰۰ ثبت می‌کند».</summary>
    [GeneratedRegex(@"\s+(?:را|رو)\s+(?<r>(?:از|بین)\s+[0-9۰-۹]+\s+(?:تا|و)\s+[0-9۰-۹]+)\s+(?=(?:ثبت|وارد|مشخص|تعیین|اعلام|می[\s\u200c]?نویس|بنویس)(?!\p{L}{4}))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Ranged();

    [GeneratedRegex(@"(\s*،\s*(?:و\s+)?|\s+و\s+)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Items();
    /// <summary>«امتیاز سرعت، امتیاز برخورد و امتیاز کیفیت را هر کدام از ۱ تا ۵ می‌دهد»: each of them.</summary>
    [GeneratedRegex(@"(?<![^\s.؛:()])(?<l>(?:[^\s.؛:()\n]+[ ]+){1,40}?[^\s.؛:()\n]+)\s+(?:را|رو)\s+(?:هر[\s\u200c]?(?:کدام|یک|کدوم)|همگی|همه)\s+(?<r>(?:از|بین)\s+[0-9۰-۹]+\s+(?:تا|و)\s+[0-9۰-۹]+)\s+(?<v>(?:می[\s\u200c]?|ب)(?:دهد|دهند|ده|دن)(?!\p{L}))?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EachRanged();
    /// <summary>«نمره عملکرد را از ۲۰ وارد می‌کند»: out of so many.</summary>
    [GeneratedRegex(@"(?<=(?:نمره|نمرهٔ|نمره‌ی|امتیاز)(?:\s+(?!را(?!\p{L}))[\p{L}\u200c]+){0,3})\s+(?:را|رو)\s+از\s+(?<n>[0-9۰-۹]+)\s+(?=(?:ثبت|وارد|مشخص|تعیین|اعلام|می[\s\u200c]?(?:نویس|ده)|بنویس|بده))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OutOf();
    /// <summary>«درصد سپرده را تعیین می‌کند (حداقل ۱۰ درصد)»: the brackets after the verb are of what was entered (a length of time there is by when).</summary>
    [GeneratedRegex(@"\s+(?<ra>را|رو)\s+(?<v>(?:(?:ثبت|وارد|تعیین|مشخص|اعلام|درج)\s+(?:می[\s\u200c]?)?(?:کند|کنه|کنند|نماید)|می[\s\u200c]?(?:نویسد|نویسه|دهد|ده)|بنویسد|بدهد))\s*\((?![^()\n]*(?:روز|ساعت|هفته|ماه|دقیقه|سال))(?<r>(?:حداقل|حداکثر|دست[\s\u200c]?کم|بین|از|بیشتر از|کمتر از)\s[^()\n]{1,40})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AfterVerb();
    /// <summary>«پیشنهادش را اگر خواست می‌نویسد»: it may be left empty.</summary>
    [GeneratedRegex(@"\s+(?<ra>را|رو)\s+(?:هم\s+)?(?:اگر|اگه|در\s+صورت)\s+(?:(?:خواست|بخواهد|بخواد|خواستند|دوست\s+داشت|مایل\s+بود|لازم\s+بود|لازم\s+دید|تمایل(?:\s+داشت)?))\s*،?\s+(?=(?:ثبت|وارد|مشخص|اعلام|می[\s\u200c]?(?:نویس|ده|زن)|بنویس|بده|بزن))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IfWanted();

    /// <summary>The text with what is said of a name after it put in brackets beside it («فوریت (عادی، فوری)»، «توضیحات (اختیاری)»).</summary>
    public static string Beside(string text)
    {
        text = EachRanged().Replace(text, m => string.Concat(Items().Split(m.Groups["l"].Value).Select((x, n) => n % 2 == 0 ? $"{x} ({m.Groups["r"].Value})" : x)) + (m.Groups["v"].Success ? " را ثبت می‌کند" : " را "));
        text = OutOf().Replace(text, m => $" (۰ تا {m.Groups["n"].Value}) را ");
        text = AfterVerb().Replace(text, " (${r}) ${ra} ${v}");
        text = IfWanted().Replace(text, " (اختیاری) ${ra} ");
        text = Ranged().Replace(text, " (${r}) را ");
        text = Either().Replace(text, m =>
        {
            var said = m.Groups["x"].Captures.Select(c => c.Value.Trim()).ToList();
            var label = m.Groups["l"].Value;
            // («نظرش را کتبی یا شفاهی اعلام می‌کند»: how, not what)
            if (said.Any(o => ComposerText.Words(o) is not { Length: >= 1 and <= 3 } w || w.Any(x => Lexicon.Finite.Contains(Lexicon.Read(x)))) || ComposerText.Words(label)[0] is "نظر" or "رای" && !said.All(o => ComposerText.Words(o)[^1] is "موافق" or "مخالف" or "مثبت" or "منفی" or "قبول" or "رد" or "تایید" or "ممتنع" or "مشروط")) return m.Value;
            return $"{label} ({string.Join("، ", said)}) را {m.Groups["v"].Value}";
        });
        if (!text.Contains("که ", StringComparison.Ordinal) && !text.Contains("های", StringComparison.Ordinal) && !text.Contains("نوع", StringComparison.Ordinal) && !text.Contains("صورت", StringComparison.Ordinal) && !text.Contains("شکل", StringComparison.Ordinal)) return text;
        text = WithChoices().Replace(text, m =>
        {
            var said = m.Groups["x"].Captures;
            var n = 1;
            for (bool commas = false, ended = false; n < said.Count; n++)
            {
                var between = text[(said[n - 1].Index + said[n - 1].Length)..said[n].Index];
                var comma = between.AsSpan().IndexOfAny("،,/") >= 0;
                // («… عادی و فوری، تاریخ شروع»: «و» came before the last; a name of information is none of them)
                if (ended && (commas || comma) || comma && between.Contains('و') && n > 1 || Names(said[n].Value) && !Names(said[0].Value)) break;
                commas |= comma;
                ended |= !comma;
            }
            if (n < 2) return m.Value;
            var last = said[n - 1].Index + said[n - 1].Length;
            return $" ({string.Join("، ", said.Take(n).Select(c => c.Value.Trim()))}){m.Groups["ra"].Value}{text[last..(m.Index + m.Length)]}";
        });
        text = OfKind().Replace(text, m => $" ({m.Groups["k"].Value}{(m.Groups["in"].Success ? "، " + m.Groups["in"].Value : "")}){m.Groups["ra"].Value}");
        text = Asked().Replace(text, m => $"{(m.Groups["close"].Success ? "، " : " (")}{(m.Groups["is"].Value.Contains("نیست", StringComparison.Ordinal) || m.Groups["is"].Value.Contains("نباشد", StringComparison.Ordinal) ? "اختیاری" : m.Groups["k"].Value)})");
        text = OfDay().Replace(text, m => Verb(m.Groups["w"].Value) ? m.Value : $" ({m.Groups["r"].Value})");
        text = OfZero().Replace(text, m => Verb(m.Groups["w"].Value) ? m.Value : " (بیشتر از ۰)");
        // («مدت که بیشتر از ۱۲ نشود»: one «نه» of the two makes it a limit)
        text = NotOver().Replace(text, m => m.Groups["not"].Success == m.Groups["is"].Value.StartsWith('ن') || Verb(m.Groups["w"].Value) ? m.Value : $" ({(m.Groups["m"].Value[0] is 'ک' or 'پ' ? "حداقل" : "حداکثر")} {m.Groups["n"].Value})");
        return Bounded().Replace(text, m => Verb(m.Groups["w"].Value) ? m.Value : $" ({m.Groups["l"].Value})");
        static bool Verb(string words) => ComposerText.Words(words) is [.., var before] && (Lexicon.Finite.Contains(Lexicon.Read(before)) || Lexicon.JoinedVerb(Lexicon.Read(before)));
        static bool Names(string words) => ComposerText.Words(words) is [var first, ..] && Lexicon.Data.Contains(Lexicon.Read(first));
    }

    // ================================================================== in a sentence of its own

    /// <summary>What a sentence says of information and of nothing else.</summary>
    /// <param name="Names">The words that name each; none for what was entered last.</param>
    /// <param name="All">All of it («همهٔ فیلدها»), <paramref name="Rest"/> all that nothing was said of («بقیه»).</param>
    public sealed record Sentence(List<List<int>> Names, bool All, bool Rest, FieldRule Rule);

    /// <summary>«همهٔ فیلدها اجباری‌اند»، «نام کالا و تعداد الزامی است»، «مدت نباید بیشتر از ۱۲ باشد»، «می‌تواند چند سامانه را انتخاب کند»؛ null for
    /// any other sentence.</summary>
    /// <param name="known">Whether some words name information the text has.</param>
    public static Sentence? Said(ProcessText text, IReadOnlyList<int> clause, Func<IReadOnlyList<int>, bool> known)
    {
        var at = clause.ToList();
        while (at.Count > 1 && text.Starts(at[0], Lexicon.Leads) is > 0 and var lead && lead < at.Count && text.Word(at[0]) is not ("مقدار" or "برای")) at.RemoveRange(0, lead);
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        if (at.Count is < 2 or > 30) return null;
        // «… که نباید بیشتر از ۱۲ باشد»، «نباید خالی باشد»
        if (W(0) == "که") return Ruled(text, at[1..], known) is { } last ? new([], false, false, last) : null;
        if (Opens(0) && !text.Tokens[at[0]].Number && Ruled(text, at, known) is { } before) return new([], false, false, before);
        // «همهٔ فیلدها اجباری‌اند»، «بقیه اختیاری است»
        if (W(0) is "همه" or "تمام" or "تمامی" or "کلیه" or "بقیه" or "سایر" or "باقی")
        {
            var k = 1;
            while (W(k) is "ی" or "این" or "ان" or "فیلد" or "ها" or "های" or "فیلدها" or "فیلدهای" or "موارد" or "اطلاعات" or "اینها" or "انها" or "فرم" or "شروع" or "بالا" or "فوق" or "اقلام" or "شون" or "شان" or "هم" or "را" or "موردها") k++;
            // («همهٔ فیلدها به جز شرح اجباری‌اند»)
            if (W(k) is "بجز" or "مگر" || W(k) is "به" or "غیر" && W(k + 1) is "جز" or "غیر" or "از") while (k < at.Count && !Musts.Contains(W(k)) && !Mays.Contains(W(k)) && !(W(k) == "غیر" && Musts.Contains(W(k + 1)))) k++;
            return Ruled(text, at[k..], known) is { Must: not null } every ? new([], true, W(0) is "بقیه" or "سایر" or "باقی", every) : null;
        }
        // «می‌تواند چند سامانه را انتخاب کند»، «انتخاب چند سامانه ممکن باشد»
        var many = at.FindIndex(i => text.Word(i) is "چند" or "چندین") is >= 0 and var some ? some : at.FindIndex(i => text.Word(i) == "بیش" || text.Word(i) == "بیشتر") is >= 0 and var over && W(over + 1) == "از" && W(over + 2) == "یک" ? over + 2 : -1;
        if (many >= 0 && at.Any(i => text.Word(i) == "انتخاب") && at.Any(i => text.Word(i) is "تواند" or "توانند" or "میتواند" or "میتوانند" or "بتواند" or "بتوانند" or "بتوان" or "میتوان" or "توان" or "میتونه" or "میتونن" or "بتونه" or "تونه" or "امکان" or "ممکن" or "مجاز" or "میشود" or "بشود" or "قابل"))
        {
            var of = at.Skip(many + 1).SkipWhile(i => text.Word(i) is "تا" or "مورد").TakeWhile(i => text.Word(i) is not ("را" or "رو" or "انتخاب" or "همزمان" or "با" or "ممکن" or "مجاز" or "وجود" or "باشد" or "است" or "هم" or "می" or "میشود" or "بشود")).ToList();
            return of.Count <= 4 ? new(of.Count == 0 || text.Word(of[0]) is "گزینه" or "مورد" ? [] : [of], false, false, new() { Kind = "multiselect" }) : null;
        }
        // «پیش‌فرض فوریت عادی باشد»
        var given = W(0) == "مقدار" ? 1 : 0;
        given = W(given) == "پیشفرض" ? given + 1 : W(given) == "پیش" && W(given + 1) == "فرض" ? given + 2 : 0;
        if (given > 0)
            for (var n = Math.Min(5, at.Count - given - 1); n > 0; n--)
                if (known(at.GetRange(given, n)) && at.Skip(given + n).Where(i => !Is.Contains(text.Word(i)) && text.Word(i) is not ("برابر" or "با")).ToList() is { Count: > 0 and <= 5 } value) return new([at.GetRange(given, n)], false, false, new() { Given = text.Raw(value).Trim(' ', ':', '،', '«', '»') });
        // «نام کالا و تعداد اجباری باشند»، «تعداد باید عدد و حداقل ۱ باشد»
        var from = W(0) == "فیلد" ? W(1) is "های" or "ها" ? 2 : 1 : W(0) == "فیلدهای" ? 1 : 0;
        for (var k = from + 1; k < at.Count && k - from <= 16; k++)
        {
            if (!Opens(k)) continue;
            // («پر کردن کد ملی الزامی است»)
            var named = at.GetRange(from, k - from);
            if (named.Count > 2 && text.Word(named[0]) is "پر" or "وارد" or "ثبت" && text.Word(named[1]) is "کردن" or "نمودن") named.RemoveRange(0, 2);
            else if (named.Count > 1 && text.Word(named[0]) is "تکمیل" or "ثبت" or "درج" or "ورود" && !known(named)) named.RemoveAt(0);
            while (named.Count > 1 && text.Word(named[^1]) is "هم" or "نیز" or "را" or "فقط" or "حتما" or "به" or "باید") named.RemoveAt(named.Count - 1);
            var names = Apart(named);
            if (names.Count > 0 && names.All(known) && Ruled(text, at[k..], known) is { } rule) return new(names, false, false, rule);
        }
        return null;

        bool Opens(int k) => Musts.Contains(W(k)) || Mays.Contains(W(k)) || W(k) is "غیر" or "باید" or "نباید" or "حداقل" or "حداکثر" or "بین" or "بصورت" or "کشویی" or "چندانتخابی" or "چند" or "عدد" or "عددی" or "متن" or "متنی" or "تاریخ" or "فایل" or "پیشفرض" or "نمیتواند" or "میتواند" or "فقط" or "رادیویی" or "خالی" or "نمیشود" or "نمیتونه" or "میتونه"
            || W(k) is "از" or "تا" && W(k + 1) is "امروز" or "فردا" || W(k) == "از" && W(k + 1) is "نوع" or "فهرست" or "لیست" || W(k) is "دست" && W(k + 1) == "کم" || W(k) == "به" && W(k + 1) is "صورت" or "شکل" or "طور" || W(k) is "می" or "نمی" && W(k + 1) is "تواند" or "توانند" or "شود" or "تونه" || W(k) == "پیش" && W(k + 1) == "فرض" || text.Tokens[at[k]].Number;
        List<List<int>> Apart(List<int> words)
        {
            var parts = new List<List<int>> { new() };
            if (known(words)) return [words];
            foreach (var i in words)
            {
                if (parts[^1].Count > 0 && (text.Tokens[i].Comma || text.Word(i) == "و" && known(parts[^1]))) parts.Add([]);
                if (text.Word(i) == "و" && parts[^1].Count == 0) continue;
                parts[^1].Add(i);
            }
            return [.. parts.Where(p => p.Count > 0)];
        }
    }

    /// <summary>«نباید از تعداد درخواستی بیشتر باشد»، «باید بعد از تاریخ شروع باشد»، «نباید قبل از تاریخ شروع باشد»: held to other information.</summary>
    private static FieldRule? Held(ProcessText text, List<int> at, Func<IReadOnlyList<int>, bool> known)
    {
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        var not = W(0) is "نباید" or "نمیتواند" or "نمیتونه" ? 1 : W(0) == "نمی" && W(1) is "تواند" or "توانند" or "تونه" ? 2 : 0;
        var rest = at.Skip(not > 0 ? not : W(0) is "باید" or "حتما" or "الزاما" ? 1 : 0).Where(i => !Is.Contains(text.Word(i))).ToList();
        if (rest.Count < 3) return null;
        static int Side(string w) => w switch { "بیشتر" or "بیش" or "بزرگتر" or "بالاتر" or "بعد" or "پس" or "دیرتر" => 1, "کمتر" or "کوچکتر" or "پایینتر" or "قبل" or "پیش" or "زودتر" => -1, _ => 0 };
        var (first, last) = (Side(text.Word(rest[0])), Side(text.Word(rest[^1])));
        var than = first != 0 && text.Word(rest[1]) == "از" ? rest[2..] : last != 0 && text.Word(rest[0]) == "از" ? rest[1..^1] : [];
        // (a total is made of the others later; what the text does not have at all is told: ProcessReading.HeldToTotals)
        if (than.Count is 0 or > 6 || than.Any(i => text.Tokens[i].Number) || !known(than) && !(text.Word(than[0]) is "جمع" or "مجموع" or "سقف" || Lexicon.Data.Contains(text.Word(than[0])) && than.Count > 1)) return null;
        var more = (first != 0 && text.Word(rest[1]) == "از" ? first : last) > 0;
        return new() { Against = (not > 0 ? more ? "<=" : ">=" : more ? ">" : "<", than) };
    }

    /// <summary>What the words after a name say of it («باید عدد و حداقل ۱ باشد»، «نباید بیشتر از ۱۲ باشد»، «نمی‌تواند خالی بماند»).</summary>
    private static FieldRule? Ruled(ProcessText text, List<int> at, Func<IReadOnlyList<int>, bool> known)
    {
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        if (Held(text, at, known) is { } held) return held;
        if (Day([.. at.Select(text.Word)]) is { } day) return new() { Against = (day, []) };
        if (FromToday([.. at.Select(text.Word)]) is { } so) return so;
        var not = W(0) is "نباید" or "نمیتواند" or "نمیشود" or "نمیتونه" ? 1 : W(0) == "نمی" && W(1) is "تواند" or "توانند" or "شود" or "تونه" ? 2 : 0;
        if (not == 0) return at.Count == 0 ? null : Of(text, W(0) == "باید" ? [at[0], .. Turned(at[1..])] : at);
        var rest = Turned(at[not..]);
        if (rest.Count > 0 && text.Word(rest[0]) == "خالی" && rest.Count <= 2) return new() { Must = true };
        if (rest.Count == 1 && text.Word(rest[0]) == "منفی") return new() { Min = 0 };
        if (rest.Count == 1 && text.Word(rest[0]) is "صفر" or "0") return new() { Min = 1 };
        // «نباید بیشتر از ۱۲ باشد» is «حداکثر ۱۲»
        return rest.Count > 1 && Piece(text, rest) is { } limit && (limit.Min is null) != (limit.Max is null) && text.Word(rest[0]) is "بیشتر" or "بیش" or "کمتر" or "بالای" or "زیر" or "بزرگتر" or "بزرگ" or "کوچکتر" or "کوچک" or "بالاتر" or "پایینتر" or "پایین"
            ? limit with { Min = limit.Max, Max = limit.Min } : null;

        // «از ۵۰ میلیون تومان بیشتر» is «بیشتر از ۵۰ میلیون تومان»
        List<int> Turned(List<int> of) => of.Where(i => !Is.Contains(text.Word(i))).ToList() is { Count: > 2 } w && text.Word(w[0]) == "از" && text.Word(w[^1]) is "بیشتر" or "کمتر" or "بالاتر" or "پایینتر" ? [w[^1], .. w[..^1]] : [.. of.Where(i => !Is.Contains(text.Word(i)))];
    }
}
