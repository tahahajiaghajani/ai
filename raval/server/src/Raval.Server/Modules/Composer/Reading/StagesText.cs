using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// A process told as a list of works without verbs: «مرحله ۱: ثبت درخواست. مرحله ۲: تأیید مدیر …» in one paragraph, «مراحل: ثبت درخواست توسط کارمند، تأیید مدیر مستقیم، …»،
/// «ثبت درخواست (کارمند) ← تأیید (مدیر)»، «تأیید: مدیر مستقیم». Each stage goes on a line of its own, and one nobody is named for is said as a sentence («صدور کارت» → «کارت
/// صادر می‌شود»), so that it is a step somebody is asked for and never lost.
/// </summary>
internal static partial class StagesText
{
    private const string Ordinal = @"(?:[0-9۰-۹]{1,2}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|اول|دوم|سوم|چهارم|پنجم|ششم|هفتم|هشتم|نهم|دهم|یازدهم|دوازدهم|آخر|نهایی|پایانی)";

    [GeneratedRegex(@"(?<!\s)(?>\s*)(?:←|⟵|⇐|⬅\uFE0F?|<-+)(?>\s*)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Backward();

    [GeneratedRegex($@"(?<=^|\n|[.؛;!:]\s*)(?<l>(?:مرحله|مرحلهٔ|گام|قدم)[ \u200c]*(?:ی[ \u200c])?{Ordinal})\s*[:：\-–]\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Labelled();

    /// <summary>What opens a list of stages said in one line.</summary>
    [GeneratedRegex(@"^(?<i>[^:\n]{0,90}?(?:مراحل|مرحله|ترتیب|گردش[\s\u200c]*کار|روند|روال|فرایند|فرآیند|چرخه|مسیر|جریان[\s\u200c]*کار)[^:\n]{0,60}):[ \t]*(?<l>[^\n]{12,1500})$", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Opens();

    /// <summary>A line of a list, with its mark.</summary>
    [GeneratedRegex(@"^(?<m>(?>[ \t]*)(?:[-–—•▪●*]|\(?[0-9۰-۹]{1,2}(?>[ \t]*)[.)\-–:]|(?:مرحله|مرحلهٔ|گام|قدم)(?>[ \u200c]+)[^\s:：\-–]{1,20}(?>[ \t]*)[:：\-–])(?>[ \t]*))(?<t>\S[^\n]*?)(?<![ \t])(?>[ \t]*)[.؛;،,]?(?>[ \t]*)$", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Item();

    /// <summary>The part of an item that is no work: how long, brackets, a condition.</summary>
    [GeneratedRegex(@"(?<!\s)(?>\s*)(?<r>\(.*|(?<![\p{L}\u200c])(?:ظرف|حداکثر|طی|تا سقف)\s.*|(?<![\p{L}\u200c])(?:در\s{1,3}صورتی?[\s\u200c]{0,3}که|در\s{1,3}صورت|اگر|چنانچه)\s.*)$", RegexOptions.Singleline, ReadingTime.PatternMs)] private static partial Regex Rest();

    [GeneratedRegex(@"^(?:در\s{1,3}صورتی?[\s\u200c]{0,3}که|در\s{1,3}صورت|اگر|چنانچه)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex If();

    /// <summary>What is said of a work done to something: «صدور کارت» → «کارت صادر می‌شود»; the noun itself where it says so («بررسی می‌شود»).</summary>
    private static readonly Dictionary<string, string> Becomes = new[]
    {
        ("صدور", "صادر"), ("انعقاد", "منعقد"), ("برگزاری", "برگزار"), ("انتشار", "منتشر"), ("بستن", "بسته"), ("خرید", "خریداری"), ("تحویل", "تحویل داده"), ("تخصیص", "تخصیص داده"), ("تطبیق", "تطبیق داده"),
        ("نوشتن", "نوشته"), ("گرفتن", "گرفته"), ("انتقال", "منتقل"), ("تایید", "تأیید"), ("تاییدیه", "تأیید"), ("قطع", "قطع"), ("وصل", "وصل"), ("آماده‌سازی", "آماده"), ("فعال‌سازی", "فعال"), ("غیرفعال‌سازی", "غیرفعال"),
        ("مسدودسازی", "مسدود"), ("پاسخ", "پاسخ داده"), ("جذب", "جذب"), ("ابلاغ", "ابلاغ"), ("اخذ", "گرفته"), ("تفکیک", "تفکیک"), ("پذیرش", "پذیرفته"), ("ثبت‌نام", "ثبت‌نام"), ("طراحی", "طراحی"), ("آموزش", "آموزش داده"), ("تولید", "تولید"),
        ("ممیزی", "ممیزی"), ("کارشناسی", "کارشناسی"), ("بازبینی", "بازبینی"), ("راه‌اندازی", "راه‌اندازی"), ("به‌روزرسانی", "به‌روزرسانی"), ("ارجاع", "ارجاع داده"), ("عقد", "منعقد"), ("اعتبارسنجی", "اعتبارسنجی"), ("احراز", "احراز"), ("مذاکره", "مذاکره"), ("مکاتبه", "مکاتبه"), ("رفع", "رفع"),
    }.ToDictionary(x => ComposerText.Norm(x.Item1), x => x.Item2, StringComparer.Ordinal);

    /// <summary>Second halves of the names of works.</summary>
    private static readonly HashSet<string> Made = Lexicon.Set("گذاری سازی سنجی گیری رسانی بندی نویسی کشی برداری یابی دهی اندازی");

    /// <summary>Works that say what is written down: what follows them is information.</summary>
    private static readonly HashSet<string> Writes = Lexicon.Set("ثبت درج تعیین اعلام وارد تکمیل ارائه ارایه");

    /// <summary>The list with its stages on lines and every one of them said of somebody or of something; null when the text is no such list.</summary>
    /// <param name="own">What the list calls a stage nobody is named for, by the sentence written of it here («کارت صادر می‌شود»: «صدور کارت»).</param>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? remarks = null, Dictionary<string, string>? own = null)
    {
        names = DirectoryNames.Of(names);
        var now = Relay(text, names, remarks);
        if (Backward().Matches(now).Count > 0 && !now.Contains('→')) now = Backward().Replace(now, " → ");
        now = People(now, names, remarks);
        now = Lines(now);
        now = OneLine(now);
        now = Ended(now, names);
        now = ByWork(now, names);
        now = Nobody(now, names, own);
        now = Entered(now, names);
        return now == text ? null : now;
    }

    /// <summary>
    /// «کارمند → مدیر مستقیم → معاون → کارگزینی», or these on lines of their own: only through whose hands it goes. Whoever is over others approves, the rest see to it — and the person is told.
    /// </summary>
    private static string People(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? remarks)
    {
        var lines = Item().Matches(text);
        if (lines.Count >= 3 && Bare(text, lines, names) && lines.Select(m => m.Groups["t"].Value.Trim()).ToList() is var each && each.All(x => Whole(x, names)))
        {
            var now = new StringBuilder(text);
            for (var i = lines.Count - 1; i >= 0; i--) now.Remove(lines[i].Groups["t"].Index, lines[i].Groups["t"].Length).Insert(lines[i].Groups["t"].Index, Hand(each[i], i));
            Assumed([.. each.Where((x, i) => !Asks(x, i))], remarks);
            return now.ToString();
        }
        if (Chain().Match(text) is not { Success: true } chain) return text;
        var hands = Forward().Split(chain.Groups["c"].Value).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        if (hands.Count < 3 || !hands.All(x => Whole(x, names))) return text;
        // («… . کارمند نوع مرخصی و تاریخ را وارد می‌کند. مدیر مستقیم ظرف دو روز تأیید می‌کند.»: what is said of each of them after it is said in its place, with what is said of it right after:
        // «اگر استعلاجی بود گواهی پزشک را هم پیوست می‌کند»، «اگر رد کرد به کارمند برمی‌گردد»)
        var after = new StringBuilder(text[(chain.Index + chain.Length)..].TrimStart('.', '؛', ' '));
        var said = Sentences(after.ToString());
        var of = new List<string>[hands.Count];
        var whose = -1;
        foreach (var (at, sentence) in said)
        {
            var hand = hands.FindIndex(h => sentence.StartsWith(h, StringComparison.Ordinal) && sentence.Length > h.Length && char.IsWhiteSpace(sentence[h.Length]));
            whose = hand >= 0 ? hand : whose >= 0 && new ProcessText(sentence) is var more && (Asks(hands[whose], whose) ? Enters(more) is not null : If().IsMatch(sentence)) && Does(more, names).Count == 0 ? whose : -1;
            if (whose < 0) continue;
            (of[whose] ??= []).Add(sentence.Trim());
            for (var i = at; i < at + sentence.Length; i++) after[i] = ' ';
        }
        var told = hands.Select((h, i) => of[i] is { } theirs ? string.Join(' ', theirs) : Hand(h, i));
        if (hands.Where((h, i) => of[i] is null && !Asks(h, i)).ToList() is { Count: > 0 } silent) Assumed(silent, remarks);
        return text[..chain.Index] + "\n" + string.Join('\n', told.Select((x, i) => $"{i + 1}- {x}")) + "\n" + after.ToString().Trim();

        string Hand(string who, int at) => StagesText.Hand(who, at, names);
        bool Asks(string who, int at) => at == 0 && Named(who, names) is { Kind: ActorKinds.Initiator };
    }

    /// <summary>What somebody does who is only named: the first asks, whoever heads others approves, the rest see to it.</summary>
    private static string Hand(string who, int at, IReadOnlyList<(string Kind, string Name)> names) =>
        at == 0 && Named(who, names) is { Kind: ActorKinds.Initiator } ? $"{who} درخواست را ثبت می‌کند" : Over(who) ? $"{who} تأیید می‌کند" : $"{who} رسیدگی می‌کند";

    /// <summary>
    /// «متصدی باجه شروع می‌کند، بعد کارشناس اعتبارات و بعد رئیس شعبه»: whose hands it goes through, told in a sentence; each does it in a sentence of their own.
    /// </summary>
    internal static string Relay(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? remarks) => InTurn().Replace(text, m =>
    {
        var hands = m.Groups["b"].Captures.Select(c => c.Value.Trim()).Prepend(m.Groups["a"].Value.Trim()).ToList();
        if (!hands.All(x => Whole(x, names))) return m.Value;
        Assumed([.. hands.Skip(1)], remarks);
        return $"{hands[0]} درخواست را ثبت می‌کند. {string.Join(". ", hands.Skip(1).Select((x, i) => Hand(x, i + 1, names)))}{(m.Groups["e"].Value.Length > 0 ? m.Groups["e"].Value : ".")}";
    });

    [GeneratedRegex(@"(?<=^|[.\n؛]\s*)(?<a>[^\s.،,؛:()«»][^.،,؛:()«»\n]{1,50}?)(?<!\s)(?>\s+)(?:(?:کار|درخواست|فرایند|پرونده|آن)\s{1,3}را\s{1,3})?(?:شروع|آغاز|ثبت)\s{1,3}می[\s\u200c]?(?:کنن?د|کنه)(?:\s*(?:[،,]|\sو)\s*(?:بعد(?:\s+از\s+آن)?|سپس|بعدش|پس\s+از\s+آن|و\s+بعد|و\s+سپس|در\s+(?:آخر|نهایت|پایان)|آخر)\s+(?<b>[^\s.،,؛:()«»](?:(?!\sو\s(?:بعد|سپس|در\s))[^.،,؛:()«»\n]){1,50})){2,8}\s*(?<e>[.\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InTurn();

    private static bool Over(string who) => ComposerText.Words(who).Select(Lexicon.Read).FirstOrDefault() is "مدیر" or "رییس" or "معاون" or "سرپرست" or "مدیرعامل" or "کمیته" or "کمیسیون" or "هیات" or "شورا" or "شورای" or "مدیران";

    /// <summary>The person is told what was put for those of whom the text says nothing but that it comes to them.</summary>
    private static void Assumed(List<string> hands, List<string>? remarks)
    {
        var (over, others) = (hands.Where(Over).ToList(), hands.Where(x => !Over(x)).ToList());
        remarks?.Add($"شرح فقط می‌گوید پرونده به ترتیب به چه کسانی می‌رسد. {(over.Count > 0 ? $"برای {string.Join("، ", over.Select(x => $"«{x}»"))} «تأیید» گذاشته شد" : "")}{(over.Count > 0 && others.Count > 0 ? " و " : "")}{(others.Count > 0 ? $"برای {string.Join("، ", others.Select(x => $"«{x}»"))} «رسیدگی»" : "")}؛ اگر کار دیگری دارند، بگویید.");
    }

    /// <summary>Somebody's name between two arrows: words, taken whole.</summary>
    private const string Hands = @"(?>[\p{L}\u200c]+(?:[ ]+[\p{L}\u200c]+){0,8})";

    [GeneratedRegex(@"(?=[\p{L}\u200c])(?<=^[ \t]*|\n[ \t]*|:[ \t]*)(?<c>" + Hands + @"(?:\s*(?:→|⟶|⇒|➔|➜|-+>|=+>)\s*" + Hands + @"){2,12})[ \t]*(?=[.؛\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Chain();
    [GeneratedRegex(@"(?<!\s)(?>\s*)(?:→|⟶|⇒|➔|➜|-+>|=+>)(?>\s*)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Forward();

    /// <summary>«مرحله ۱: … . مرحله ۲: …» in one paragraph: each on its line.</summary>
    private static string Lines(string text)
    {
        text = Numbers(text);
        var labels = Labelled().Matches(text);
        if (labels.Count < 2 || labels.All(m => m.Index == 0 || text[..m.Index].TrimEnd(' ', '\t').EndsWith('\n'))) return text;
        return Labelled().Replace(text, m => m.Index == 0 || text[..m.Index].TrimEnd(' ', '\t').EndsWith('\n') ? m.Value : "\n" + m.Groups["l"].Value + ": ");
    }

    /// <summary>«۱) ثبت درخواست ۲) تأیید مدیر ۳) صدور حکم» on one line, each a work: a line for each, the first too («فرایند پرداخت خسارت: ۱- بررسی مدارک …» is a title and its list).</summary>
    private static string Numbers(string text)
    {
        var marks = new List<Match>();
        foreach (Match m in Numbered().Matches(text))
            if (int.TryParse(PersianText.ToLatinDigits(m.Groups["n"].Value), out var n) && n == marks.Count + 1) marks.Add(m);
        bool Opens(Match m) => m.Index == 0 || text.AsSpan(0, m.Index).TrimEnd(" \t") is var before && (before.Length == 0 || before[^1] == '\n');
        if (marks.Count < 3 || marks.All(Opens)) return text;
        for (var i = 0; i < marks.Count; i++)
        {
            var said = text.AsSpan((marks[i].Index + marks[i].Length)..(i + 1 < marks.Count ? marks[i + 1].Index : text.IndexOf('\n', marks[i].Index) is > 0 and var end ? end : text.Length));
            // (what comes after the last one's own sentence is said of the whole)
            if (i == marks.Count - 1) said = said[..Own(said)];
            if (Work(said.ToString().Trim().TrimEnd('.', '،', '؛')) is null) return text;
        }
        var now = new StringBuilder(text);
        for (var i = marks.Count - 1; i >= 0; i--) if (!Opens(marks[i])) now.Insert(marks[i].Index, '\n');
        return now.ToString();
    }

    /// <summary>
    /// Where the first sentence of some words ends: at a stop with more said after it («تأیید مدیر منابع انسانی. اگر رد کرد …»), none inside brackets, and not one with only how long it may take after
    /// it («تأیید مدیر مالی. ظرف دو روز»); their whole length where nothing more is said.
    /// </summary>
    /// <param name="parted">Semicolons part what is listed and end nothing.</param>
    private static int Own(ReadOnlySpan<char> said, bool parted = false)
    {
        var depth = 0;
        for (var i = 0; i < said.Length; i++)
            if (said[i] is '(' or '«') depth++;
            else if (said[i] is ')' or '»') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && i > 0 && i + 1 < said.Length && said[i] is '.' or '!' or '؛' && !(parted && said[i] == '؛') && char.IsWhiteSpace(said[i + 1]) && said[(i + 1)..].TrimStart() is { Length: > 0 } more && !(AlsoTime().IsMatch(more) && !Verbal(more[..(more.IndexOfAny(".؛!\n") is > 0 and var stop ? stop : more.Length)].ToString()))) return i;
        return said.Length;
    }

    [GeneratedRegex(@"^(?:ظرف|حداکثر|طی|تا سقف)\s[^.؛!\n]{2,40}(?:[.؛!\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AlsoTime();

    private static bool Verbal(string said) => ComposerText.Words(said).Select(Lexicon.Read).Any(w => Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w));

    /// <summary>The sentences of a text and where each begins, its stop with it.</summary>
    private static List<(int At, string Said)> Sentences(string text, int from = 0)
    {
        var found = new List<(int, string)>();
        while (from < text.Length)
        {
            if (char.IsWhiteSpace(text[from]) || text[from] is '.' or '؛' or '!') { from++; continue; }
            var line = text.IndexOf('\n', from) is > 0 and var end ? end : text.Length;
            var to = Math.Min(line, from + Own(text.AsSpan(from..line)) + 1);
            found.Add((from, text[from..to]));
            from = to;
        }
        return found;
    }

    /// <summary>
    /// The last stage of a list ends with its own sentence, and what comes after it on its line is said of the whole («… ۳- پرداخت توسط اداره مالی. اگر مبلغ بیشتر از ۵۰ میلیون بود …»): a line of its
    /// own. Only where the others are works alone, and the sentence does not say who does that last stage («۳- خرید کالا. کارشناس خرید سه پیش‌فاکتور می‌گیرد»).
    /// </summary>
    private static string Ended(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var lines = Item().Matches(text);
        if (lines.Count < 3) return text;
        var last = lines[^1].Groups["t"];
        var own = Own(last.ValueSpan);
        if (own >= last.Length || Work(last.Value[..own]) is null || lines.SkipLast(1).Count(m => Work(m.Groups["t"].Value) is not null) * 5 < (lines.Count - 1) * 3) return text;
        // («؛ رد کرد = برگردد …» of notes is read with its stage)
        if (Sentences(last.Value, own) is not [{ Said: var first }, ..] || !Verbal(first) || first.IndexOfAny(['=', '→', '>']) >= 0) return text;
        if (ByWhom(last.Value[..own], names) is null && Does(new ProcessText(first), names) is [{ Actor: { Kind: not ActorKinds.Initiator } next }, ..]
            && !lines.SkipLast(1).Any(m => ByWhom(m.Groups["t"].Value, names) is { } told && Does(new ProcessText(told), names) is [{ } does, ..] && ReadingPlanner.Alike(does.Actor, next))) return text;
        return $"{text[..(last.Index + own + 1)]}\n{text[(last.Index + own + 1)..].TrimStart(' ', '\t')}";
    }

    /// <summary>Whoever does what some sentences say.</summary>
    private static List<SaidActor> Does(ProcessText said, IReadOnlyList<(string Kind, string Name)> names)
    {
        var who = new ActorReader(said, names);
        return [.. said.Clauses.Where(c => !c.IsCondition).SelectMany(c => who.All(c)).Where(a => a.Part is SaidActor.Subject or SaidActor.By)];
    }

    /// <summary>The words of a sentence that only says what is entered or asked for («نوع کارت را انتخاب می‌کند»، «سه پیش‌فاکتور هم لازم است»); null when anything else is done in it.</summary>
    private static ProcessText? Enters(ProcessText said)
    {
        var verbs = 0;
        foreach (var c in said.Clauses.Where(c => !c.IsCondition))
            for (var k = 0; k < c.At.Count; k++)
            {
                var w = said.Word(c.At[k]);
                if (said.Tokens[c.At[k]].InParens || !(Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w))) continue;
                verbs++;
                var noun = k - 1;
                while (noun >= 0 && Lexicon.Continuous.Contains(said.Word(c.At[noun]))) noun--;
                if (!Lexicon.Enter.Contains(w) && !(noun >= 0 && said.Word(c.At[noun]) is var of && (Lexicon.Enter.Contains(of) || of is "انتخاب" or "نوشته" or "لازم" or "الزامی" or "اجباری" or "ضروری"))) return null;
            }
        return verbs > 0 ? said : null;
    }

    /// <summary>What can only be told once it is done («رضایت»، «رسید تحویل»).</summary>
    private static readonly HashSet<string> Afterwards = Lexicon.Set("رضایت رسید نتیجه بازخورد نظر امتیاز نمره");

    /// <summary>
    /// «ثبت درخواست (کارمند) ← تأیید (مدیر مستقیم) ← پرداخت (اداره مالی). کارمند مبلغ و علت را وارد می‌کند. مدیر مستقیم ظرف دو روز تأیید می‌کند.»: what is said of somebody after the list is of the
    /// stage that is theirs — what whoever asks enters is entered with the request, and not once everything is done —, with what is said of it right after («اگر … بود … را هم پیوست می‌کند»، «اگر رد
    /// کرد …»). Where no stage is theirs, whoever asks enters it before the first. What is told of them at the end («سپس …»، «رضایت خود را …») stays there.
    /// </summary>
    private static string Entered(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var lines = Item().Matches(text);
        if (lines.Count < 3 || !Bare(text, lines, names)) return text;
        var said = Sentences(text, lines[^1].Index + lines[^1].Length);
        if (said.Count == 0) return text;
        List<(ProcessText Text, SaidActor? Who)>? stages = null;
        // (what is said in place of a stage, and after it, by its line; before the first: -1)
        var to = new Dictionary<int, (string? Instead, StringBuilder More)>();
        var gone = new List<(int At, int Length)>();
        int? place = null;
        var asks = false;
        foreach (var (at, sentence) in said)
        {
            var read = new ProcessText(sentence);
            var who = Does(read, names);
            var enters = Enters(read) is not null;
            var told = sentence.Trim().TrimEnd('.', '؛', '!');
            var (joins, again) = (false, false);
            // (whoever asks refuses nothing: «کارمند مبلغ را وارد می‌کند. در صورت رد به او پیامک می‌شود»)
            if (who.Count == 0) { if (place is null || !enters && (asks || !If().IsMatch(told))) { place = null; continue; } }
            else
            {
                place = null;
                asks = who[0].Actor.Kind == ActorKinds.Initiator;
                bool Theirs(PlanActor a) => asks ? a.Kind == ActorKinds.Initiator : ReadingPlanner.Alike(a, who[0].Actor);
                if (who.Any(w => !Theirs(w.Actor)) || Enumerable.Range(0, read.Tokens.Count).Any(i => read.Starts(i, Lexicon.AfterThat) > 0 || read.Starts(i, Lexicon.Next) > 0 || read.Word(i) == "در" && read.Word(i + 1) is "پایان" or "نهایت" or "اخر" or "انتها")) continue;
                stages ??= [.. lines.Select(m => new ProcessText(m.Groups["t"].Value[..Own(m.Groups["t"].ValueSpan)])).Select(t => (t, Does(t, names).FirstOrDefault()))];
                // (a stage of theirs, and one only; before the first, where nothing is told before the list and its lines are what people do — not what a form holds)
                var theirs = Enumerable.Range(0, lines.Count).Where(i => stages[i].Who is { } d && Theirs(d.Actor)).ToList();
                if (theirs is [var one]) place = one;
                else if (theirs.Count == 0 && asks && enters && stages.Count(s => s.Who is not null) * 2 >= lines.Count && !Verbal(text[..lines[0].Index])) place = -1;
                if (place is null || place <= 0 && read.Tokens.Any(t => Afterwards.Contains(t.Word))) { place = null; continue; }
                // («مدیر مستقیم ظرف دو روز تأیید می‌کند»: the same work, and more of it)
                again = !enters && !read.Clauses.Any(c => c.IsCondition) && Without(stages[place.Value]).All(Without((read, who[0])).Contains);
                if (!enters && !again) { place = null; continue; }
                // («کارمند درخواست را ثبت می‌کند و نوع کارت را انتخاب می‌کند»: one sentence of theirs with the stage)
                if (!again && place >= 0 && read.Source[(read.Tokens[who[0].To].End)..].Trim().TrimEnd('.', '؛', '!') is { Length: > 0 } rest) (told, joins) = ((read.Source[..read.Tokens[who[0].From].Start].Trim() + " " + rest).Trim(), true);
            }
            var (instead, more) = to.GetValueOrDefault(place!.Value, (null, new StringBuilder()));
            if (again && instead is null) instead = told;
            // (after what was said of it, whose it is is said again)
            else if (joins && !more.ToString().Contains(". ", StringComparison.Ordinal)) more.Append(" و ").Append(told);
            else more.Append(place < 0 && more.Length == 0 ? "" : ". ").Append(sentence.Trim().TrimEnd('.', '؛', '!'));
            to[place.Value] = (instead, more);
            gone.Add((at, sentence.Length));
        }
        if (gone.Count == 0) return text;
        var now = new StringBuilder(text);
        foreach (var (at, length) in Enumerable.Reverse(gone)) now.Remove(at, length);
        foreach (var (line, (instead, more)) in to.OrderByDescending(x => x.Key))
        {
            if (line < 0) { now.Insert(lines[0].Index, more + ".\n"); continue; }
            var (from, own) = (lines[line].Groups["t"].Index, Own(lines[line].Groups["t"].ValueSpan));
            now.Insert(from + own, more);
            if (instead is not null) now.Remove(from, own).Insert(from, instead);
        }
        return now.ToString().TrimEnd();

        // (the words of a sentence but whoever does it)
        static List<string> Without((ProcessText Text, SaidActor? Who) of) => [.. of.Text.Tokens.Where((_, i) => of.Who is not { } w || i < w.From || i > w.To).Select(t => t.Word)];
    }

    [GeneratedRegex(@"(?<=^|[\s.،؛])\(?(?<n>[0-9۰-۹]{1,2})\s*[)\-–.]\s*(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Numbered();

    /// <summary>«مراحل به این صورت است: ثبت درخواست توسط کارمند، تأیید مدیر مستقیم، بررسی منابع انسانی»: each on its line, where every one of them is a work.</summary>
    private static string OneLine(string text)
    {
        // («ثبت درخواست، بررسی کارشناس، تأیید مدیر، پرداخت»، «ابتدا ثبت درخواست توسط کارمند، سپس تأیید مدیر و در نهایت پرداخت توسط امور مالی انجام می‌شود»: a sentence of nothing else)
        text = Sentence().Replace(text, m =>
        {
            var said = IsDone().Replace(m.Groups["s"].Value.Trim(), "", 1).Trim();
            // («فرایند خرید شامل ثبت درخواست توسط کارمند، تأیید مدیر مستقیم و … است»: after its title)
            var title = Includes().Match(said);
            if (title.Success) said = said[title.Length..];
            if (said.Length < 12 || said.Contains(':') || Order().Replace(said, "، ") is not { } list || Listing(list) is not { } all || all.End < list.Length) return m.Value;
            return (m.Index > 0 && text[m.Index - 1] != '\n' ? "\n" : "") + (title.Success ? title.Groups["h"].Value + ":\n" : "") + string.Join('\n', all.Works.Select((x, i) => $"{i + 1}- {x}")) + (m.Index + m.Length < text.Length ? "\n" : "");
        });
        // («گردش کار مرخصی: ثبت درخواست (کارمند) → تأیید (مدیر مستقیم) → …»)
        text = Flow().Replace(text, m => Forward().Split(m.Groups["f"].Value).Select(x => x.Trim()).Where(x => x.Length > 0).ToList() is { Count: >= 3 } flow && flow.All(x => Work(x) is not null && x.IndexOf(':') < 0)
            ? (m.Groups["i"].Success ? m.Groups["i"].Value + ":\n" : "") + string.Join('\n', flow.Select((x, i) => $"{i + 1}- {x}")) : m.Value);
        text = Opens().Replace(text, m =>
        {
            var line = m.Groups["l"].Value.Trim();
            if (Listing(line) is not { } all) return m.Value;
            var numbered = new StringBuilder(m.Groups["i"].Value).Append(':');
            for (var i = 0; i < all.Works.Count; i++) numbered.Append('\n').Append(i + 1).Append("- ").Append(all.Works[i]);
            // (what comes after the list is a sentence of its own)
            if (line[Math.Min(line.Length, all.End + 1)..].Trim() is { Length: > 0 } after) numbered.Append('\n').Append(after);
            return numbered.ToString();
        });
        return Verbless(text);
    }

    /// <summary>
    /// «کارمند درخواست را ثبت می‌کند؛ تأیید مدیر مستقیم؛ استعلام قیمت؛ خرید.»: three stages or more told one after another without a verb, in the line of a sentence before them or alone, are a list too.
    /// </summary>
    private static string Verbless(string text)
    {
        if (text.AsSpan().IndexOfAny('.', '؛') < 0) return text;
        var said = Sentences(text);
        for (var i = said.Count - 1; i >= 0; i--)
        {
            if (Work(Clean(said[i].Said)) is null || said[i].Said.Contains(':')) continue;
            var (last, first) = (i, i);
            while (first > 0 && text.IndexOf('\n', said[first - 1].At, said[first].At - said[first - 1].At) < 0 && !said[first - 1].Said.Contains(':') && Work(Clean(said[first - 1].Said)) is not null) first--;
            i = first;
            // («خرید تجهیزات. ثبت درخواست توسط کارمند. …»: its title)
            if (last > first && !Asks().IsMatch(said[first].Said) && Asks().IsMatch(said[first + 1].Said)) first++;
            if (last - first < 2) continue;
            var (before, after) = (text[..said[first].At].TrimEnd(' ', '\t'), text[(said[last].At + said[last].Said.Length)..].TrimStart(' ', '\t'));
            text = $"{before}{(before.Length == 0 || before[^1] == '\n' ? "" : "\n")}{string.Join('\n', said[first..(last + 1)].Select((x, n) => $"{n + 1}- {Clean(x.Said)}"))}{(after.Length == 0 || after[0] == '\n' ? "" : "\n")}{after}";
        }
        return text;
    }

    /// <summary>
    /// The works a line lists, three at least, and where they end; null when it lists something else. Semicolons part them as commas do («ثبت درخواست؛ تأیید مدیر؛ پرداخت»), alone where what stands
    /// between them has commas of its own; before a sentence one is its stop.
    /// </summary>
    private static (List<string> Works, int End)? Listing(string line)
    {
        var end = Own(line, parted: true);
        foreach (var marks in line.AsSpan(0, end).IndexOfAny('؛', ';') < 0 ? new[] { "،," } : ["،,؛;", "؛;"])
        {
            var parts = Parts(line[..end], marks);
            if (parts.Count >= 2 && Parted([.. parts.Select(p => line[p.From..p.To])]) is { Count: >= 3 } all && all.All(x => Work(x) is not null)) return (all, end);
            var works = parts.TakeWhile(p => Work(Clean(line[p.From..p.To])) is not null).Count();
            if (works >= 3 && works < parts.Count && line[parts[works - 1].To] is '؛' or ';') return ([.. parts.Take(works).Select(p => Clean(line[p.From..p.To]))], parts[works - 1].To);
        }
        return null;
    }

    [GeneratedRegex(@"(?<=^|[.\n]\s*)(?<s>\p{L}[^.\n؟?!]{10,600})(?:\.|(?=\n)|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(@"(?<!\s)(?>\s+)(?:انجام\s{1,3}(?:می[\s\u200c]?شود|می[\s\u200c]?گیرد|شود)|صورت\s{1,3}(?:می[\s\u200c]?گیرد|گیرد)|است|می[\s\u200c]?باشد)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsDone();
    /// <summary>What opens a list told in a sentence of its own: «فرایند خرید شامل …»، «مراحل کار عبارت است از …».</summary>
    [GeneratedRegex(@"^(?<h>(?:این\s{1,3})?(?:مراحل|فرایند|فرآیند|روند|روال|گردش[\s\u200c]?کار|جریان[\s\u200c]?کار|چرخه|پروسه)(?:\s{1,3}[^\s:،,؛]+){0,6}?)\s{1,3}(?:شامل|عبارت\s{1,3}است\s{1,3}از|عبارتند\s{1,3}از|عبارت\u200cاند\s{1,3}از)\s{1,3}(?:(?:این|مراحل|مرحله[\s\u200c]?های|زیر)\s{1,3}){0,3}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Includes();
    /// <summary>What parts the works of a sentence besides its commas.</summary>
    [GeneratedRegex(@"(?<!\s)(?:\s*[،,؛])?\s+(?:و\s*)?(?:سپس|بعد\s+از\s+آن|پس\s+از\s+آن|در\s+نهایت|نهایتاً|در\s+پایان|بعد)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Order();

    /// <summary>Works joined by arrows, after their title or none, up to the end of the last one's sentence.</summary>
    [GeneratedRegex(@"^(?:(?<i>[^:\n→]{2,80}):[ \t]*)?(?<f>[^\n:→]{3,160}(?:→[^\n:→]{2,160}?){2,20})(?=[.؛!][ \t][^\n→]*$|$)", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Flow();

    /// <summary>The parts of a list between its commas, none of them inside brackets.</summary>
    internal static List<string> Split(string list) => Parted([.. Parts(list, "،,").Select(p => list[p.From..p.To])]);

    /// <summary>Where the parts of a list stand between these marks, none of them inside brackets.</summary>
    private static List<(int From, int To)> Parts(string list, string marks)
    {
        var parts = new List<(int, int)>();
        var (depth, from) = (0, 0);
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && marks.Contains(list[i])) { parts.Add((from, i)); from = i + 1; }
        }
        parts.Add((from, list.Length));
        return parts;
    }

    /// <summary>The parts of a list as they are said, the last of them parted at its «و»: «…، بررسی کارشناس و تأیید مدیر»، «…، تأیید و پرداخت» are two works — «بررسی و تأیید مدارک» is one done to the same.</summary>
    private static List<string> Parted(List<string> parts)
    {
        var last = parts[^1];
        bool Alone(string x) => Work(x) is { } work && work.Words >= ComposerText.Words(x).Length;
        if (last.Length <= 400 && And().Matches(last) is { Count: > 0 } ands)
        {
            if (And().Split(Clean(last)) is { Length: >= 2 } each && each.All(Alone)) parts = [.. parts.SkipLast(1), .. each];
            else if (ands.FirstOrDefault(and => Work(last[(and.Index + and.Length)..]) is not null && Work(last[..and.Index]) is not null && ComposerText.Words(last[..and.Index]).Length > 1) is { } two) { parts[^1] = last[..two.Index]; parts.Add(last[(two.Index + two.Length)..]); }
        }
        return [.. parts.Select(Clean).Where(p => p.Length > 0)];
    }

    /// <summary>A part of a list without its stop and what only joins it to the one before («سپس تأیید مدیر.»).</summary>
    private static string Clean(string part) => Then().Replace(part.Trim().TrimEnd('.', '؛', ';', ' '), "", 1).Trim();

    [GeneratedRegex(@"(?<!\s)(?>\s+)و(?>\s+)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex And();
    [GeneratedRegex(@"^(?:و\s+)?(?:سپس|بعد(?:\s+از\s+آن)?|پس\s+از\s+آن|در\s+نهایت|نهایتاً|در\s+پایان|ابتدا|اول)?\s+(?=\p{L})|^و\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Then();

    /// <summary>The work an item begins with («ثبت»، «تأیید نهایی»): its noun, and where what it is done to begins; null for anything else, a sentence too.</summary>
    internal static (string Noun, int Words)? Work(string item)
    {
        var words = ComposerText.Words(Rest().Replace(item, "", 1)).Select(Lexicon.Read).ToArray();
        if (words.Length is 0 or > 14 || words.Any(w => Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) && w is not ("رسید" or "شد")) || words.Contains("را")) return null;
        var noun = words[0] == "امضای" ? "امضا" : words[0];
        // («وثیقه‌گذاری»، «اعتبارسنجی مشتری»، «احراز هویت»)
        var made = words.Length > 1 && Made.Contains(words[1]) || noun == "احراز" && words.Length > 1 && words[1] == "هویت" ? 2 : Made.Any(e => noun.Length > e.Length + 2 && noun.EndsWith(e, StringComparison.Ordinal)) ? 1 : 0;
        if (made > 0) return (string.Join(' ', words[..made]), made);
        if (!(Lexicon.Work.Contains(noun) || Lexicon.WorkToo.Contains(noun) || Lexicon.Approve.Contains(noun) || Lexicon.Review.Contains(noun) || Becomes.ContainsKey(noun) || Lexicon.Inform.Contains(noun) && words.Length > 1) || noun is "پر" or "وارد" or "باز" or "بسته" or "داده" or "زده" or "گرفته" or "رد" or "فعال" or "مسدود" or "نظر" or "مشخص") return null;
        var at = 1;
        while (at < words.Length && words[at] is "نهایی" or "اولیه" or "مقدماتی" or "کارشناسی" or "فنی" or "مجدد" or "دوباره" or "کامل" or "رسمی") at++;
        return (noun, at);
    }

    /// <summary>«تأیید: مدیر مستقیم. پرداخت: خزانه.»: what is done, and by whom.</summary>
    private static string ByWork(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        return Whose().Replace(text, m =>
        {
            var (work, whom) = (m.Groups["w"].Value.Trim(), m.Groups["p"].Value.Trim());
            if (Work(work) is not { } what || ComposerText.Words(work).Length > 4 || !Whole(whom, names)) return m.Value;
            var bare = string.Join(' ', work.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            // («ثبت: کارمند (مبلغ، علت)»: what they write)
            var more = m.Groups["r"].Success ? " " + m.Groups["r"].Value : "";
            return $"{m.Groups["b"].Value}{whom} {(Writes.Contains(what.Noun) || what.Words < ComposerText.Words(work).Length ? Done(work + more, active: true) : bare + " می‌کند" + more)}";
        });
    }

    [GeneratedRegex(@"(?<=^|[\n.؛;])(?<b>(?:[ \t]*(?:[-–—•▪●*]|\(?[0-9۰-۹]{1,2}[ \t]*[.)\-–]))?[ \t]*)(?<w>\p{L}[\p{L}\u200c ]{2,40}?)(?<! )(?>[ \t]*)[:：](?>[ \t]*)(?<p>\p{L}[\p{L}\u200c ٔ]{2,60}?)(?<! )(?>[ \t]*)(?:(?<r>\([^()\n]{2,120}\))(?>[ \t]*))?(?=[.؛;\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whose();

    /// <summary>The words are somebody's name, whole.</summary>
    internal static bool Whole(string words, IReadOnlyList<(string Kind, string Name)> names) => Named(words, names) is not null;

    private static PlanActor? Named(string words, IReadOnlyList<(string Kind, string Name)> names)
    {
        var text = new ProcessText(words);
        if (text.Tokens.Count == 0) return null;
        // («توسط صندوق»)
        if (text.Tokens.Count == 1 && ActorReader.Office(text.Word(0))) return new PlanActor { Text = PersianText.Clean(words), Kind = ActorKinds.Unit, Name = PersianText.Clean(words) };
        return new ActorReader(text, names).NameAt(new Clause { At = [.. Enumerable.Range(0, text.Tokens.Count)] }, 0) is { From: 0 } who && who.To == text.Tokens.Count - 1 ? who.Actor : null;
    }

    /// <summary>A stage of a list that names nobody, as a sentence of what is done: «۳- صدور کارت» → «۳- کارت صادر می‌شود»; the first, where a request is made, is whoever asks.</summary>
    private static string Nobody(string text, IReadOnlyList<(string Kind, string Name)> names, Dictionary<string, string>? own)
    {
        // (stages on one line with their numbers: «۱) … ۲) …»)
        var lines = Item().Matches(text);
        // (the stage is its own sentence; what becomes of it, said after it in its line, is read as it stands: «۱- تأیید مدیر مستقیم. اگر رد کرد …»)
        string Said(Match m) => m.Groups["t"].Value is var t && Own(t) is var end && end < t.Length && Work(t) is not null && If().IsMatch(t[(end + 1)..].TrimStart()) ? t[..end] : t;
        var works = lines.Where(m => Work(Said(m)) is not null || Under(Said(m)) is not null).ToList();
        if (works.Count < 2 || !Bare(text, lines, names)) return text;
        var now = new StringBuilder(text);
        // (most of them are works: so is the rest — «مکاتبات»)
        var most = works.Count >= 2 && works.Count * 5 >= lines.Count * 3;
        works = [.. lines.Where(m => works.Contains(m) || most && Stage(m.Groups["t"].Value) && !Somebody(m.Groups["t"].Value, names))];
        for (var i = works.Count - 1; i >= 0; i--)
        {
            var (at, item, when) = (works[i].Groups["t"].Index, Said(works[i]), "");
            // («۳- اگر مبلغ بیش از ۵۰۰ میلیون بود تأیید کمیته اعتباری»)
            if (Under(item) is { } under) { when = under.When + "، "; at += item.Length - under.Work.Length; item = under.Work; now.Remove(works[i].Groups["t"].Index, at - works[i].Groups["t"].Index).Insert(works[i].Groups["t"].Index, when); at = works[i].Groups["t"].Index + when.Length; }
            if (Work(item) is null) { now.Insert(at + item.Length, " انجام می‌شود"); own?.TryAdd(item + " انجام می‌شود", item); continue; }
            // («۳- ارسال به کارگزینی ۴- ثبت در سیستم»)
            if (i > 0 && when.Length == 0 && Sends().Match(Said(works[i - 1])) is { Success: true } sent && Whole(sent.Groups["p"].Value.Trim(), names) && ByWhom(item, names) is null && !Somebody(item, names) && Work(item) is { } theirs && !Lexicon.Approve.Contains(theirs.Noun))
            {
                now.Remove(at, item.Length).Insert(at, Told(sent.Groups["p"].Value.Trim(), item, ""));
                // (and that it is sent there is no work of theirs besides)
                var before = works[--i].Groups["t"];
                now.Remove(before.Index, Said(works[i]).Length).Insert(before.Index, $"درخواست به {sent.Groups["p"].Value.Trim()} ارسال می‌شود");
                continue;
            }
            if (ByWhom(item, names) is { } told) { now.Remove(at, item.Length).Insert(at, told); continue; }
            // («اطلاع به متقاضی: «…»» is read as it stands)
            if (Work(item) is { } what && Lexicon.Inform.Contains(what.Noun) || Somebody(item, names)) continue;
            var opens = i == 0 && lines[0] == works[0] && when.Length == 0 && Asks().IsMatch(item) ? "درخواست‌کننده " + Done(item, active: true) : null;
            now.Remove(at, item.Length).Insert(at, opens ?? Done(item, active: false, own));
        }
        return now.ToString();
    }

    /// <summary>«اگر مبلغ بیش از ۵۰۰ میلیون بود تأیید کمیته اعتباری»، «در صورت تأیید، صدور کارت»: the condition a stage stands under and its work, a comma between them or none; null for anything else.</summary>
    private static (string When, string Work)? Under(string item)
    {
        if (item.Length > 400 || !If().IsMatch(item)) return null;
        foreach (Match m in IsSo().Matches(item))
            if (item[(m.Index + m.Length)..].TrimStart(' ', '\t', '،', ',') is var work && Work(work) is { } does && !Lexicon.Inform.Contains(does.Noun)) return (item[..(m.Index + m.Length)], work);
        return null;
    }

    /// <summary>Where a condition ends: its verb, or the comma of one without («در صورت تأیید، …»).</summary>
    [GeneratedRegex(@"^در\s{1,3}صورت\s{1,3}[^،,\n]{1,60}(?=[،,])|(?<![\p{L}\u200c])(?:بودند|بود|نبود|باشند|باشد|باشه|نباشد|نباشه|است|نیست|هست|شدند|شد|نشد|شود|نشود|بشود|بشه|داشت|نداشت|دارد|ندارد|رسید|کرد|نکرد|کند|نکند|خواست|گرفت|داد)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsSo();

    /// <summary>
    /// The lines are the stages and nothing else: one kind of mark, nothing under any of them («انجام‌دهنده: …»، «فیلدها: …», lines of their own), and no one named over them («کارشناس
    /// اعتبارات:» and what he does).
    /// </summary>
    private static bool Bare(string text, MatchCollection lines, IReadOnlyList<(string Kind, string Name)> names)
    {
        static char Kind(Match m) => m.Groups["m"].Value.Trim() is { Length: > 0 } mark ? char.IsLetter(mark[0]) ? 'م' : mark.Any(char.IsDigit) ? '1' : '-' : ' ';
        if (lines.Select(Kind).Distinct().Count() > 1) return false;
        for (var i = 0; i + 1 < lines.Count; i++) if (text[(lines[i].Index + lines[i].Length)..lines[i + 1].Index].Trim().Length > 0) return false;
        if (text[(lines[^1].Index + lines[^1].Length)..].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } next && next.IndexOf(':') is > 0 and < 30) return false;
        var over = text[..lines[0].Index].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return over is null || !over.EndsWith(':') || !Whole(over[..^1].Trim(), names);
    }

    /// <summary>«ثبت مبلغ توسط انباردار» → «انباردار مبلغ را ثبت می‌کند»، «تأیید نهایی مدیرعامل» → «مدیرعامل تأیید نهایی می‌کند»; null where nobody is named so.</summary>
    internal static string? ByWhom(string item, IReadOnlyList<(string Kind, string Name)> names)
    {
        // («خرید توسط گروه کارپردازان با فرم شامل شماره فاکتور و مبلغ نهایی»: what they enter there)
        if (WithForm().Match(item) is { Success: true } with && ByWhom(with.Groups["i"].Value, names) is { } fills)
            return $"{fills} و فرم{(with.Groups["n"].Success ? $" «{with.Groups["n"].Value.Trim()}»" : "")} را پر می‌کند: {with.Groups["f"].Value.Trim()}";
        var rest = Rest().Match(item) is { Success: true } r ? r.Groups["r"].Value : "";
        var said = rest.Length > 0 ? item[..^rest.Length].TrimEnd(' ', '.', '؛', '،') : item;
        // («ثبت درخواست (نام کالا، تعداد) توسط کارمند»)
        if (Between().Match(item) is { Success: true } between && Whole(between.Groups["p"].Value.Trim(), names) && Work(between.Groups["w"].Value) is not null) return Told(between.Groups["p"].Value.Trim(), between.Groups["w"].Value.Trim(), between.Groups["b"].Value);
        // («ثبت در دبیرخانه»: by those who are there)
        if (At().Match(said) is { Success: true } there && Named(there.Groups["p"].Value.Trim(), names) is { Kind: ActorKinds.Unit } && Work(there.Groups["w"].Value) is not null) return Told(there.Groups["p"].Value.Trim(), there.Groups["w"].Value.Trim(), rest);
        // («ثبت درخواست (کارمند)»)
        if (Hand0().Match(rest) is { Success: true } hand && Whole(hand.Groups["p"].Value.Trim(), names) && Work(said) is not null)
            // (what else is said after it is read as it stands: «سفارش (رئیس شعبه): تعداد نفرات، فصل …»)
            return rest[hand.Length..].Trim() is var more && (more.Length == 0 || Rest().Match(more) is { Success: true, Index: 0 }) ? Told(hand.Groups["p"].Value.Trim(), said, more) : null;
        if (By().Match(said) is { Success: true } by && (Whole(by.Groups["p"].Value.Trim(), names) || Titled(by.Groups["p"].Value)) && Work(by.Groups["w"].Value) is not null) return Told(by.Groups["p"].Value.Trim(), by.Groups["w"].Value.Trim(), rest);
        // («نظرسنجی از مشتری»: he is who says it)
        if (Polls().Match(said) is { Success: true } polls && (Whole(polls.Groups["p"].Value.Trim(), names) || Titled(polls.Groups["p"].Value))) return $"{polls.Groups["p"].Value.Trim()} نظر خود را ثبت می‌کند{(rest.Length > 0 ? " " + rest : "")}";
        // (the work, and then a name whole: «تأیید مدیر مستقیم»)
        if (Work(said) is not { } work) return null;
        var words = said.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (work.Words >= words.Length || Lexicon.Inform.Contains(work.Noun) || Named(string.Join(' ', words.Skip(work.Words)), names) is not { } who) return null;
        // («اعتبارسنجی مشتری»، «انتخاب فرد»: of them, not by them)
        if (who.Kind == ActorKinds.Initiator && !Lexicon.Approve.Contains(work.Noun) && work.Noun != "امضا") return null;
        return Told(string.Join(' ', words.Skip(work.Words)), string.Join(' ', words.Take(work.Words)), rest);
    }

    internal static string Told(string who, string work, string rest)
    {
        var done = Done(rest.Length > 0 ? work + " " + rest : work, active: true);
        // («در صورتی که … باشد، …»: whoever it is comes after it)
        return If().IsMatch(done) && done.LastIndexOf('،') is > 0 and var comma ? $"{done[..(comma + 1)]} {who}{done[(comma + 1)..]}" : $"{who} {done}";
    }

    [GeneratedRegex(@"^(?<i>[^()«»:]{3,100}?)(?<!\s)(?>\s+)(?:با|به\s{1,3}همراه|از\s{1,3}طریق)(?>\s+)(?:یک\s{1,3})?فرم(?:ی)?(?>\s+)(?:«(?<n>[^«»\n]{2,60})»\s{0,3})?(?:که\s{1,3})?(?:شامل|دارای|حاوی|با\s{1,3}فیلد(?:های)?|با)(?>\s*):?(?>\s+)(?<f>\S[^\n]{2,400})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithForm();
    [GeneratedRegex(@"^(?<w>\S(?:.*?\S)??)(?>\s+)توسط(?>\s+)(?<p>\S.*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    [GeneratedRegex(@"^(?:نظرسنجی|نظرخواهی|رضایت[\s\u200c]*سنجی|نظر[\s\u200c]سنجی)\s+از\s+(?<p>[^()]{2,60})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Polls();

    /// <summary>What stands after «توسط» is a title, also one no list has («اپراتور تماس»).</summary>
    internal static bool Titled(string who) => ComposerText.Words(who).Select(Lexicon.Read).ToArray() is { Length: >= 1 and <= 5 } words && (Lexicon.Jobs.Contains(words[0]) || Lexicon.Professions.Contains(words[0]) || Lexicon.Doer(words[0]))
        && !words.Any(w => w is "و" or "یا" or "در" or "به" or "از" or "با" or "را" or "که" or "برای" || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w));
    [GeneratedRegex(@"^\((?<p>[\p{L}\u200c ]{2,60})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Hand0();
    [GeneratedRegex(@"^(?<w>[^()]{3,80}?)(?<!\s)(?>\s*)(?<b>\([^()]{3,300}\))(?>\s*)توسط(?>\s+)(?<p>[^()]{2,60})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Between();
    [GeneratedRegex(@"^(?<w>[^()]{2,60}?)(?<!\s)(?>\s+)در(?>\s+)(?<p>[^()]{3,40})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex At();

    [GeneratedRegex(@"^(?:ارسال|ارجاع|فرستادن)(?>\s+)(?:[^()]{2,30}(?<!\s)(?>\s+))?(?:به|برای)(?>\s+)(?<p>[^()]{2,60})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sends();

    /// <summary>A line of a list that is no sentence, no heading and no question: a few words.</summary>
    private static bool Stage(string item)
    {
        var words = ComposerText.Words(item).Select(Lexicon.Read).ToArray();
        return words.Length is > 0 and <= 7 && item.IndexOfAny([':', '؟', '?', '=', '|', '/', '+', '→', '«', '"', '(']) < 0 && !words.Any(w => Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w)) && !words.Contains("را")
            && words[0] is not ("اگر" or "در" or "برای" or "با" or "از" or "به" or "مهلت" or "نام" or "شماره" or "تاریخ" or "مبلغ" or "کد" or "پایان" or "شروع" or "فرم") && !Lexicon.Data.Contains(words[0]);
    }

    [GeneratedRegex(@"^(?:ثبت|تکمیل|ارائه|ارسال)\s+(?:فرم\s+)?(?:درخواست|تقاضا|فرم|موضوع|شکایت|گزارش|پیشنهاد|اطلاعات)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asks();

    /// <summary>Somebody is named in an item as who does it or whom it goes to.</summary>
    private static bool Somebody(string item, IReadOnlyList<(string Kind, string Name)> names)
    {
        var text = new ProcessText(item);
        var clause = new Clause { At = [.. Enumerable.Range(0, text.Tokens.Count)] };
        var who = new ActorReader(text, names);
        // («انتخاب فرد»: what it is done to; «صدور کارت مشتری»، «واریز مبلغ به حساب مشتری»، «تأیید درخواست کارمند»: whose it is. Whoever asks does a stage only where «توسط» says so)
        var after = Work(item)?.Words ?? 0;
        var approves = Lexicon.Approve.Contains(text.Word(0));
        return who.All(clause, labelled: true).Any(a =>
        {
            var before = a.From > 0 ? text.Word(a.From - 1) : "";
            // («صدور کارت (مشتری)»، «ارسال: خود کارمند»: a name after a mark is nobody's thing)
            var whose = a.From > 0 && Enumerable.Range(1, a.From).All(i => text.Tokens[i].Before.Length == 0);
            return before is not ("با" or "از") && !(whose && before is "حساب" or "حقوق")
                && !(a.Actor.Kind == ActorKinds.Initiator && before != "توسط" && (before is "به" or "برای" || whose && after > 0 && (a.From > after || a.From == after && !approves)));
        });
    }

    /// <summary>The item as a sentence: «بررسی مدارک و ثبت نتیجه (نتیجه، توضیحات)» → «مدارک بررسی می‌شود و نتیجه و توضیحات ثبت می‌شود».</summary>
    /// <param name="own">What the list calls each work, by the sentence written of it.</param>
    private static string Done(string item, bool active, Dictionary<string, string>? own = null)
    {
        var rest = Rest().Match(item) is { Success: true } r ? r.Groups["r"].Value : "";
        var said = rest.Length > 0 ? item[..^rest.Length].TrimEnd(' ', '.', '؛', '،') : item;
        var parts = Works(said);
        // (what is in the brackets after a work of writing is what is written)
        var last = parts[^1];
        if (rest.StartsWith('(') && Work(last) is { } writes && Writes.Contains(writes.Noun) && !Asks().IsMatch(last) && rest.IndexOf(')') is > 0 and var close && rest[1..close] is var inside && inside.IndexOfAny([':', '؛', ';', '(']) < 0 && !Duration().IsMatch(inside)
            && (inside.IndexOfAny(['،', ',']) > 0 || Lexicon.IsData([.. ComposerText.Words(inside).Select(Lexicon.Read)])))
        {
            parts[^1] = $"{last.Split(' ')[0]} {inside}";
            rest = rest[(close + 1)..].Trim();
        }
        var each = parts.Select(p => One(p, active)).ToList();
        if (own is not null) for (var i = 0; i < parts.Count; i++) own.TryAdd(each[i], parts[i].Trim());
        var body = string.Join(" و ", each);
        if (rest.Length == 0) return body;
        if (If().IsMatch(rest)) return $"{rest}، {body}";
        if (rest.StartsWith('(')) return $"{body} {rest}";
        // («ظرف دو روز کارت صادر می‌شود»: one sentence with how long it may take)
        own?.TryAdd($"{rest} {each[0]}", parts[0].Trim());
        return $"{rest} {body}";
    }

    [GeneratedRegex(@"(?<![0-9۰-۹])[0-9۰-۹]+(?>\s*)(?:روز|ساعت|هفته|دقیقه|ماه)|حداکثر|ظرف|مهلت", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Duration();

    /// <summary>«بررسی مدارک و ثبت نتیجه»: two works; «بررسی و تأیید مدارک» is one done to the same.</summary>
    private static List<string> Works(string said)
    {
        var parts = new List<string>();
        var from = 0;
        foreach (Match and in And().Matches(said))
            // («پرداخت و ثبت شماره حواله»: what is written down is not what is paid)
            if (Work(said[from..and.Index]) is { } before && Work(said[(and.Index + and.Length)..]) is { } after && (before.Words < ComposerText.Words(said[from..and.Index]).Length
                || Writes.Contains(after.Noun) && !Writes.Contains(before.Noun) && !Lexicon.Approve.Contains(before.Noun) && !Lexicon.Review.Contains(before.Noun) && ComposerText.Words(said[(and.Index + and.Length)..]).Select(Lexicon.Read).Skip(after.Words).FirstOrDefault() is { } thing && Lexicon.Data.Contains(thing) && before.Noun != "محاسبه")) { parts.Add(said[from..and.Index]); from = and.Index + and.Length; }
        parts.Add(said[from..]);
        return parts;
    }

    private static string One(string work, bool active)
    {
        var does = active ? "می‌کند" : "می‌شود";
        var words = work.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // («احراز هویت مشتری»)
        if (words.Count > 1 && ComposerText.Norm(words[0]) == "احراز" && ComposerText.Norm(words[1]) == "هویت") { words[0] += "\u00a0" + words[1]; words.RemoveAt(1); }
        // «بررسی و تأیید مدارک»
        var nouns = 1;
        while (nouns + 1 < words.Count && words[nouns] == "و" && Work(string.Join(' ', words.Skip(nouns + 1))) is not null) nouns += 2;
        while (nouns < words.Count && ComposerText.Norm(words[nouns]) is "نهایی" or "اولیه" or "مقدماتی" or "کارشناسی" or "مجدد" or "دوباره" or "کامل") nouns++;
        var thing = string.Join(' ', words.Skip(nouns));
        if (ComposerText.Norm(words[0]) == "امضای") words[0] = "امضا";
        string Verb(string w) => Becomes.GetValueOrDefault(Lexicon.Read(ComposerText.Norm(w)), w) is var said && active && said.EndsWith(" داده", StringComparison.Ordinal) ? said[..^5] : said;
        var noun = string.Join(' ', words.Take(nouns).Select((w, i) => i % 2 == 0 && i < nouns ? Verb(w) : w));
        var gives = active && Becomes.GetValueOrDefault(Lexicon.Read(ComposerText.Norm(words[nouns - 1])))?.EndsWith(" داده", StringComparison.Ordinal) == true;
        if (gives) does = "می‌دهد";
        // («تأیید نهایی»، «پرداخت»: the work alone)
        if (thing.Length == 0) return active ? words is [var alone] && ComposerText.Norm(alone) == "خرید" ? "خرید را انجام می‌دهد" : $"{noun} {does}" : $"{string.Join(' ', words.Take(nouns))} انجام می‌شود";
        // («بازدید از محل»، «مصاحبه با متقاضی»، «اطلاع به مشتری»)
        if (ComposerText.Norm(words[nouns]) is "از" or "با" or "به" or "بر" or "در") return $"{thing} {noun} {(ComposerText.Norm(noun) is "اطلاع" ? active ? "می‌دهد" : "داده می‌شود" : does)}";
        return active ? $"{thing} را {noun} {does}" : $"{thing} {noun} {does}";
    }
}
