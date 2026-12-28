using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds no sentence lists, known only by what is told of each: «کارمند نوع وام را انتخاب می‌کند. اگر ضروری باشد صندوق رفاه … اگر مسکن باشد هیئت‌مدیره …»، «کارمند درخواست خرید می‌دهد. خرید جزئی را
/// رئیس واحد و خرید عمده را کمیسیون معاملات تأیید می‌کند»، «برای خرید سه حالت داریم. اگر خرید جزئی باشد …». Two at least: one alone may be a remark about the thing.
/// </summary>
internal static partial class KindsText
{
    private const string Ask = @"(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]?که)";
    private const string Been = @"(?:باشد|باشه|باشند|بود|بودند|است|هست|بودن)";
    /// <summary>Words that tell of a kind nothing: when it came, or how it stands.</summary>
    private static readonly HashSet<string> NoKind = Lexicon.Set("اولیه نهایی اول دوم سوم چهارم آخر جدید قبلی بعدی اصلی مذکور مربوطه مربوط فوق زیر خود من ما او آن این همه هر یک دو سه چند بقیه سایر دیگر مورد کامل ناقص موجود ناموجود لازم آماده مشخص معلوم قبول صحیح درست سالم کافی موافق مخالف تکراری قدیمی شده نشده بالا پایین اش شان ها های هم نیز مثبت منفی ممکن بیشتر کمتر بیش خارج داخل بالاتر پایین‌تر پایینتر قبل بعد پس غیر ناشی جدا بالای حداکثر حداقل");

    /// <summary>Words that are in no kind of a list («مشتریان ویژه، عادی و جدید» are kinds, where they are listed).</summary>
    private static readonly HashSet<string> NoWord = Lexicon.Set("اول دوم سوم چهارم خود من ما او آن این همه هر یک دو سه چند بقیه سایر دیگر مورد مذکور فوق زیر اش شان ها های هم نیز");

    /// <summary>«برای درخواست‌های خرید سه حالت داریم»: how many, and nothing of which they are.</summary>
    [GeneratedRegex(@"^\s*(?:(?:ما|برای|در|درباره[ٔ\u200c]?ی?)\s+)?(?:(?<x>" + Word + @"(?:\s+(?!" + Count + End + ")" + Word + @"){0,2}?)\s+)?" + Count + @"\s+" + Kind + @"(?:ی|ٔ)?(?:\s+(?<x>" + Word + @"))?\s*(?:داریم|دارد|دارند|داره|وجود\s+دارد|هست|هستند|است|[\u200c\s]?اند)\s*[:،]?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnlyCount();
    /// <summary>The thing whoever starts asks for or registers: «درخواست خرید»، «خرید را ثبت می‌کند».</summary>
    [GeneratedRegex(Begin + @"(?:درخواست|تقاضای?|فرم)\s+(?<t>(?!(?:می|را|رو|خود|و|به|از|با)" + End + ")" + Word + @")|" + Begin + @"(?<t>" + Word + @")\s+(?:خود\s+)?(?:را|رو)\s+(?:ثبت|وارد|اعلام|گزارش)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AskedFor();

    private static string ByCases(string text, HashSet<string> known)
    {
        // «برای خرید سه حالت داریم»: said for nothing where they are found, and a doubt of nobody's where they are not
        foreach (Match s in Sentence().Matches(text))
            if (OnlyCount().Match(s.Value) is { Success: true } m && m.Groups["x"].Success)
            {
                var words = m.Groups["x"].Captures.SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Select(Singular).ToList();
                var thing = words.FirstOrDefault(w => ComposerText.Norm(w) is not ("درخواست" or "تقاضا" or "درخواستها" or "انواع" or "موضوع")) ?? words[0];
                var rest = text[..s.Index] + text[(s.Index + s.Length)..].TrimStart('.', '؛', ' ');
                if (CasesOf(rest, thing, -1, known) is { Count: >= 2 } kinds && Label(thing) is { } label && Beside("", rest, label, thing, kinds) is { } told) return told;
            }
        // «نوع وام» entered without choices, and what is done with each told after it
        foreach (Match f in Fields().Matches(text))
        {
            if (!Entered(text, f.Index)) continue;
            var of = f.Groups["w"].Captures.Select(c => c.Value).ToList();
            var ends = text.IndexOfAny(['.', '؛', '\n'], f.Index + f.Length);
            if (ends < 0) continue;
            // (its kinds stand beside another name of it already)
            if (of.Count > 0 && Patterns.IsMatch(text, Begin + Typed + @"\s+" + Regex.Escape(of[^1]) + @"\s*\(")) continue;
            // («هدف مأموریت»، «علت خرید»: no kind of the thing)
            var kinds = CasesOf(text, of.Count > 0 && ComposerText.Norm(f.Groups["h"].Value) is not ("هدف" or "منظور" or "دلیل" or "علت" or "موضوع" or "روش" or "شیوه" or "نحوه" or "میزان") ? of[^1] : null, ends, known);
            if (kinds.Count >= 2) return text.Insert(f.Index + f.Length, $" ({string.Join("، ", kinds)})");
        }
        // «کارمند درخواست خرید می‌دهد. خرید جزئی را … و خرید عمده را …»
        if (Sentence().Matches(text).FirstOrDefault(x => Enters().IsMatch(x.Value)) is { } first && AskedFor().Match(first.Value) is { Success: true } asked && !Patterns.IsMatch(text, Begin + Typed + @"\s+" + Regex.Escape(asked.Groups["t"].Value) + End)
            && ComposerText.Norm(asked.Groups["t"].Value) is not ("درخواست" or "فرم" or "اطلاعات" or "مدارک" or "پرونده" or "مشخصات" or "مبلغ" or "تاریخ" or "شماره" or "نام") && Label(asked.Groups["t"].Value) is { } name
            && CasesOf(text, asked.Groups["t"].Value, -1, known) is { Count: >= 2 } two) return Beside("", text, name, asked.Groups["t"].Value, two) ?? text;
        return text;
    }

    /// <summary>The kinds of a thing that something is told of, in their order: «خرید جزئی را»، «برای وام مسکن»، «اگر خرید عمده باشد»; and right after the sentence it is entered in also «اگر ضروری باشد …».</summary>
    private static List<string> CasesOf(string text, string? thing, int after, HashSet<string> known)
    {
        var found = new List<(int At, string Kind)>();
        if (thing is { Length: > 1 })
        {
            var its = (Singular(thing) is var one && one != thing ? $"(?:{Regex.Escape(thing)}|{Regex.Escape(one)})" : Regex.Escape(thing)) + @"(?:[\u200c\s]?ها(?:ی)?|[\u200c]?ی)?";
            // («وام خرید کالا را …»: all up to «را»; without it, one word)
            foreach (Match m in Patterns.Matches(text, @"(?:^|[.؛،\n]\s{0,3}|(?<![\p{L}\u200c])(?:و|ولی|اما)\s+|(?<![\p{L}\u200c])(?:" + Ask + @"|برای|در)\s+)" + its + @"\s+(?<o>(?!(?:را|رو|و|یا|به|که|از|با|در|برای)" + End + ")" + Word + @"(?:\s+(?!(?:را|رو|و|یا|به|که|از|با|برای|باید)" + End + ")" + Word + @"){0,2}?)\s+(?:را|رو|" + Been + ")" + End)) found.Add((m.Groups["o"].Index, m.Groups["o"].Value));
            foreach (Match m in Patterns.Matches(text, @"(?:^|[.؛،\n]\s{0,3}|(?<![\p{L}\u200c])(?:و|ولی|اما)\s+|(?<![\p{L}\u200c])(?:" + Ask + @"|برای|در)\s+)(?:(?:تأیید|تایید|تصویب|بررسی|صدور|پرداخت|انجام|ثبت)\s+)?" + its + @"\s+(?<o>(?!(?:را|رو|و|یا|به|که|از|با|در|برای)" + End + ")" + Word + @")\s+(?:باید|به|با|از|در|نیاز|نیازی|فقط|تنها|حتما|تأیید|تایید|موافقت|اول|ابتدا|توسط)" + End)) found.Add((m.Groups["o"].Index, m.Groups["o"].Value));
            // («مدیر مالی وام ضروری را تأیید می‌کند»: whoever does it said first)
            foreach (Match m in Patterns.Matches(text, Begin + @"(?<!(?:درخواست|تقاضای?|فرم|برای|در|کارشناس|مدیر|مسئول|رئیس|رییس|معاون|معاونت|سرپرست|متصدی|اداره|واحد|بخش|دایره|امور|کمیته|صندوق|گروه|تیم|شرکت|مرکز)\s+)" + its + @"\s+(?<o>(?!(?:را|رو|و|یا|به|که|از|با|در|برای)" + End + ")" + Word + @")\s+(?:را|رو)" + End)) if (found.All(f => f.At != m.Groups["o"].Index)) found.Add((m.Groups["o"].Index, m.Groups["o"].Value));
            foreach (Match m in Patterns.Matches(text, @"(?<![\p{L}\u200c])(?:برای|در)\s+" + its + @"\s+(?<o>(?!(?:را|رو|و|یا|به|که|از|با|در|برای)" + End + ")" + Word + @")(?=\s)")) found.Add((m.Groups["o"].Index, m.Groups["o"].Value));
        }
        // («نوع وام را انتخاب می‌کند. | اگر ضروری باشد … اگر مسکن باشد …»: each sentence after it, as long as they go by the kinds)
        if (after >= 0)
        {
            var at = after + 1;
            foreach (Match s in Sentence().Matches(text, Math.Min(at, text.Length)))
            {
                var here = Patterns.Matches(s.Value, @"(?:^\s*|[،]\s*|(?<![\p{L}\u200c])(?:و|ولی|اما)\s+)" + Ask + @"\s+(?:" + (thing is null ? "" : Regex.Escape(thing) + @"\s+") + @")?(?<o>" + One + @")\s+" + Been + End).ToList();
                if (here.Count == 0) break;
                found.AddRange(here.Select(m => (s.Index + m.Groups["o"].Index, m.Groups["o"].Value)));
            }
        }
        var kinds = found.OrderBy(f => f.At).Select(f => f.Kind.Trim()).DistinctBy(ComposerText.Norm).Where(k => Plain(k) && !Information(k)).ToList();
        if (kinds.Any(k => ComposerText.Words(k).Select(Lexicon.Read).ToArray() is var w && (w.Any(NoKind.Contains) || Lexicon.Negative.Contains(w[0]) || Lexicon.Approve.Contains(w[0]) || Lexicon.Jobs.Contains(w[0]) || Lexicon.TitleHeads.Contains(w[0]) || Lexicon.Applicants.Any(a => a.SequenceEqual(w))))) return [];
        if (kinds.Any(k => known.Contains(ComposerText.Norm(k)))) return [];
        // («اگر موجود بود … اگر ناموجود بود …»: what it is found to be)
        return kinds is [var a, var b] && Lexicon.Deny(ComposerText.Norm(a), ComposerText.Norm(b)) && ComposerText.Norm(a) is not ("داخلی" or "خارجی" or "عادی") ? [] : kinds;
    }
}
