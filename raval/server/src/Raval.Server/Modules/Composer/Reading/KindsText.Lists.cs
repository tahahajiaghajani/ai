using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds told in any sentence at all: a list of words of each of which something is told later, alone — «… مشخص می‌کند خرابی برقی است، مکانیکی است یا ساختمانی. برقی‌ها را برقکار، مکانیکی‌ها را تعمیرکار و …»،
/// «کارمند برای پارکینگ درخواست می‌دهد: روزانه، ماهانه یا سالانه. درخواست روزانه را نگهبانی …»، «مشتری‌ها را در یکی از سه دسته خوش‌حساب، عادی و بدحساب قرار می‌دهد. خوش‌حساب‌ها را …». What is told of them later says
/// what they are, however the sentence that lists them is put.
/// </summary>
internal static partial class KindsText
{
    private readonly record struct Bit(string Text, int From, int To);

    [GeneratedRegex(@"[\p{L}\p{M}\u200c]+|[0-9۰-۹]+|[^\s]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bits();
    /// <summary>«بقیه را …»: what is done with all that nothing was told of.</summary>
    [GeneratedRegex(@"(?:^|[.؛;\n،,]\s{0,3}|(?<![\p{L}\u200c])و\s+)(?:(?:برای|در)\s+)?(?:بقیه|سایر|مابقی|باقی)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Rest();
    /// <summary>Words that are in no kind.</summary>
    private static readonly HashSet<string> Between = Lexicon.Set("را رو که تا به برای با اگر اگه توسط باید چون زیرا هم نیز می در بین هر");
    private static readonly HashSet<string> Copulas = Lexicon.Set("است هست هستند هستن اند باشد باشه باشند");

    private static string ByUse(string text, HashSet<string> known)
    {
        foreach (Match s in Sentence().Matches(text))
        {
            var said = s.Value;
            if (said.Contains('(') || said.Length > 400) continue;
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (Bullet().IsMatch(text.AsSpan(line, Math.Min(6, text.Length - line)))) continue;
            var (before, after) = (text[..s.Index], text[(s.Index + s.Length)..].TrimStart('.', '؛', ';', ' '));
            foreach (var (from, to, kinds, thing) in ListsIn(said, after))
                // («مشتری گواهی انحصار وراثت و تعهدنامه را می‌آورد»: papers somebody brings are no kinds of them)
                if (Patterns.IsMatch(said[Math.Min(to, said.Length)..], @"^\s{0,3}(?:را|رو)" + End) && kinds.All(k => ComposerText.Words(k).Select(Lexicon.Read).ToArray() is { Length: > 0 } w && Lexicon.Handed(w[0], w.Length > 1 ? w[1] : ""))) continue; else
                // (a sentence that stays tells them once)
                if (!kinds.Any(k => known.Contains(ComposerText.Norm(k))) && !text.Contains("(" + string.Join("، ", Told(kinds)), StringComparison.Ordinal) && Instead(before, said, after, from, to, kinds, thing) is { } told) return told;
        }
        return text;
    }

    /// <summary>The lists of a sentence whose words are told of later: where they stand, the kinds, and what they are kinds of as it is said there.</summary>
    private static IEnumerable<(int From, int To, List<string> Kinds, string? Thing)> ListsIn(string said, string later)
    {
        var bits = Bits().Matches(said).Select(m => new Bit(m.Value, m.Index, m.Index + m.Length)).ToList();
        string W(int i) => i >= 0 && i < bits.Count ? ComposerText.Norm(bits[i].Text) : "";
        bool Comma(int i) => i >= 0 && i < bits.Count && bits[i].Text is "،" or "," or "/";
        bool Joins(int i) => Comma(i) || W(i) is "یا" or "و";
        bool Stops(int i) => i < 0 || i >= bits.Count || Joins(i) || !char.IsLetterOrDigit(bits[i].Text[0]) || Between.Contains(W(i)) || Copulas.Contains(W(i)) || Lexicon.JoinedVerb(W(i)) || Verb(W(i));
        for (var i = 1; i < bits.Count; i++)
        {
            if (!Joins(i) || Joins(i - 1)) continue;
            // the first: up to four words before the first of what joins them
            var ends = i;
            while (ends > 0 && Copulas.Contains(W(ends - 1))) ends--;
            var first = ends;
            while (first > 0 && ends - first < 4 && !Stops(first - 1)) first--;
            if (first == ends) continue;
            var items = new List<(int From, int To)> { (first, ends) };
            var at = i;
            var or = false;
            while (Joins(at))
            {
                while (Joins(at)) { or |= W(at) is "یا" or "و"; at++; }
                var start = at;
                while (at - start < 4 && !Stops(at)) at++;
                if (at == start) break;
                items.Add((start, at));
                while (Copulas.Contains(W(at))) at++;
            }
            if (items.Count < 2 || !or) continue;
            string Raw(int a, int b) => said[bits[a].From..bits[b - 1].To];
            // («وام ضروری و وام مسکن روال جدا دارند. اگر ضروری بود …»: without what they all begin with)
            string? shares = items.All(x => x.To - x.From > 1) && items.Select(x => W(x.From)).Distinct().ToList() is [var one0] && !NoThing(one0) ? Singular(bits[items[0].From].Text) : null;
            if (shares is not null) items = [.. items.Select(x => (x.From + 1, x.To))];
            var kinds = new List<string>();
            var used = 0;
            var (began, over) = (first, items[^1].To);
            for (var n = 0; n < items.Count; n++)
            {
                var (a, b) = items[n];
                // («مشخص می‌کند خرابی | برقی»: as much of its end as is told of later; «بدحساب | قرار»: of its beginning)
                var cut = n == 0 ? Enumerable.Range(a, b - a).Select(x => (x, b)) : n == items.Count - 1 ? Enumerable.Range(0, b - a).Select(x => (a, b - x)) : [(a, b)];
                var (f, t) = cut.Select(c => ((int, int)?)c).FirstOrDefault(c => AsCase(later, Raw(c!.Value.Item1, c.Value.Item2), strict: true)) ?? (0, 0);
                if (t > 0) { used++; (a, b) = (f, t); }
                else if (n == 0) a = b - 1;
                // («… داخلی و خارجی | انجام می‌شود»: as long as the others are)
                else if (n == items.Count - 1) b = Math.Min(b, a + Math.Max(1, items.SkipLast(1).Select((x, k) => k == 0 ? bits.Skip(x.From).Take(x.To - x.From).Count() : x.To - x.From).Skip(items.Count > 2 ? 1 : 0).Append(kinds[0].Split(' ').Length).Min()));
                if (n == 0) began = a;
                if (n == items.Count - 1) over = b;
                kinds.Add(Patterns.Replace(Raw(a, b), @"[\s\u200c]اند$", ""));
            }
            // («صدور کارت نقدی، کارت خرید و بن‌کارت»: from the word the others begin with)
            if (kinds[0].Split(' ') is { Length: > 1 } head0 && kinds.Skip(1).Select(k => k.Split(' ')[0]).FirstOrDefault(w => Array.IndexOf(head0, w) > 0) is { } shared) { var over0 = Array.IndexOf(head0, shared); kinds[0] = string.Join(' ', head0.Skip(over0)); began += over0; }
            // («… خرید جزئی را رئیس شعبه تأیید می‌کند. بقیه را …»)
            if ((used >= 2 || used == 1 && Rest().IsMatch(later)) && kinds.All(k => Plain(k) && !Information(k) && !Somebody(k) && !ComposerText.Words(k).Any(NoWord.Contains)) && kinds.DistinctBy(ComposerText.Norm).Count() == kinds.Count)
            {
                while (Copulas.Contains(W(over))) over++;
                if (shares is not null) { yield return (bits[began].From, bits[over - 1].To, kinds, shares); i = at; continue; }
                // what they are of: the word they all begin with («کارت نقدی و کارت اعتباری»), the word before them there («خرابی | برقی»), else before one of them later («درخواست روزانه»)
                if (kinds.All(k => k.Contains(' ')) && kinds.Select(k => ComposerText.Norm(k.Split(' ')[0])).Distinct().ToList() is [var same] && !NoThing(same))
                {
                    yield return (bits[began].From, bits[over - 1].To, kinds, Singular(kinds[0].Split(' ')[0]));
                    i = at;
                    continue;
                }
                var thing = first < began ? W(began - 1) : null;
                yield return (bits[began].From, bits[over - 1].To, kinds, thing is not null && !NoThing(thing) ? bits[began - 1].Text : Before(later, kinds));
            }
            i = at;
        }
    }

    /// <summary>«خرابی برقی است …» lists kinds of «خرابی»; these words name no thing.</summary>
    private static bool NoThing(string w) => w.Length < 2 || Verb(w) || Lexicon.JoinedVerb(w) || Lexicon.Data.Contains(w) && w is not ("حساب" or "کارت" or "سند") || w is "دسته" or "گروه" or "نوع" or "حالت" or "صورت" or "شکل" or "سطح" or "مشخص" or "تعیین" or "مربوط" or "ممکن" or "یکی" or "مورد" or "موارد" or "عبارتند" or "شامل" or "فهرست" or "لیست" or "یعنی" or "مثل" or "مانند" or "مثلا" or "همچون" or "جمله" or "قبیل";

    internal static bool Somebody(string kind) => ComposerText.Words(kind).Select(Lexicon.Read).ToArray() is [var first, ..] w && (Lexicon.TitleHeads.Contains(first) || Lexicon.Jobs.Contains(first) && first is not ("مشتری" or "شعبه" or "گروه") || Lexicon.Applicants.Any(a => a.SequenceEqual(w)));

    /// <summary>The word most often said before these kinds later: «درخواست روزانه را …»، «قرارداد خرید را …».</summary>
    internal static string? Before(string later, List<string> kinds) => kinds
        .SelectMany(k => Patterns.Matches(later, Begin + @"(?<t>" + Word + @")\s+" + string.Join(@"[\s\u200c]+", k.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + End).Select(m => Singular(m.Groups["t"].Value)))
        .Where(t => ComposerText.Norm(t) is var n && !NoThing(n) && !Between.Contains(n) && n is not ("و" or "یا" or "اگر" or "در" or "برای" or "از") && !Verb(n))
        .GroupBy(ComposerText.Norm).OrderByDescending(g => g.Count()).FirstOrDefault()?.First();

    /// <summary>The text with the list told as the choices of a piece of information; null when the sentence says too much else to be changed.</summary>
    private static string? Instead(string before, string said, string after, int from, int to, List<string> kinds, string? thing)
    {
        var (head, tail) = (said[..from], said[to..]);
        var choices = $"({string.Join("، ", Told(kinds))})";
        // «مشتری‌ها را در یکی از سه دسته | … | قرار می‌دهد»
        if (Into().Match(head) is { Success: true } into && Puts().Match(tail) is { Success: true } puts && Label(into.Groups["o"].Value) is { } sorts)
            return $"{before}{head[..into.Index]}{sorts} {choices} را مشخص می‌کند{tail[puts.Length..]}. {after}".TrimEnd();
        // «… مشخص می‌کند [که] [خرابی] | …»
        if (SaysWhich().Match(head) is { Success: true } says && Label(says.Groups["x"].Success ? says.Groups["x"].Value : thing ?? "") is { } which)
            return $"{before}{head[..says.Index]}{which} {choices} را {says.Groups["v"].Value}{tail}. {after}".TrimEnd();
        // «نوع خسارت را از فهرست | … | انتخاب می‌کند»، «سطحش را تعیین می‌کند: | …»: beside the name it has there
        if (FromList().Match(head) is { Success: true } one && Label(one.Groups["x"].Value) is not null)
            return $"{before}{head[..one.Index]}{one.Groups["x"].Value} {choices} را {one.Groups["v"].Value.Trim()}{tail}. {after}".TrimEnd().Replace("  ", " ", StringComparison.Ordinal);
        // («برای صدور کارت نقدی، کارت خرید و بن‌کارت … . مشتری نوع کارت را …»: kinds of what the information is of)
        if (thing is null || Fields().Matches(after).Any(f => f.Groups["w"].Success && kinds.Count(k => ComposerText.Words(k).Any(w => w == ComposerText.Norm(f.Groups["w"].Value) || w.EndsWith(ComposerText.Norm(f.Groups["w"].Value), StringComparison.Ordinal))) >= 2))
            thing = Fields().Matches(before + after).Where(f => f.Groups["w"].Success && kinds.Count(k => ComposerText.Words(k).Any(w => w.EndsWith(ComposerText.Norm(f.Groups["w"].Value), StringComparison.Ordinal))) >= 2).Select(f => f.Groups["w"].Value).FirstOrDefault() ?? thing;
        var label = thing is null ? null : Label(thing);
        // «کارمند برای پارکینگ درخواست می‌دهد: | …»
        if (head.TrimEnd().EndsWith(':') && tail.Trim(' ', '،').Length == 0 && Enters().IsMatch(head))
        {
            // («کارمند برای مرخصی درخواست می‌دهد: استحقاقی، …»: the leave is what has kinds, though «درخواست استحقاقی» is said later; and that is what the process is called)
            var asks = AsksFor().Match(head) is { Success: true } of && Patterns.IsMatch(of.Groups["x"].Value, "^" + Asked + "$") ? "نوع " + of.Groups["x"].Value : label ?? "نوع درخواست";
            return $"{before}{AsksFor().Replace(head, "درخواست ${x} ${v}", 1).TrimEnd().TrimEnd(':').TrimEnd()} و {asks} {choices} را مشخص می‌کند. {after}".TrimEnd();
        }
        if (label is null) return null;
        // somebody does something there: what they do stays, and the kinds are entered where the case begins
        if (DoesSomething().IsMatch(head + " " + tail)) return Beside(before + said + ". ", after, label, thing!, Told(kinds));
        // a sentence that only lists them
        return Beside(before, after, label, thing!, Told(kinds));
    }

    /// <summary>«برای مرخصی درخواست می‌دهد».</summary>
    [GeneratedRegex(Begin + @"برای(?>\s+)(?<x>" + Word + @")(?>\s+)(?:درخواست|تقاضا)(?>\s+)(?<v>(?:می[\s\u200c]?)?(?:دهد|دهند|ده|دن|کند|کنند|کنه))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AsksFor();
    [GeneratedRegex(Begin + @"(?<o>" + Word + @")\s+(?:را|رو)\s+(?:(?:در|به|توی)\s+)?(?:یکی\s+از\s+)?(?:(?:این\s+)?" + Count + @"\s+)?(?:دسته|گروه|طبقه|رده|سطح|نوع)(?:[\u200c\s]?های)?\s*[:،]?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Into();
    [GeneratedRegex(@"^\s*(?:(?:قرار|جای)\s+می[\s\u200c]?(?:دهد|ده|دهند)|می[\s\u200c]?گذار(?:د|ند)|(?:تقسیم|دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی|تفکیک|جدا)\s+می[\s\u200c]?(?:کند|کنه|کنند))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Puts();
    [GeneratedRegex(Begin + @"(?<v>(?:مشخص|تعیین|اعلام|انتخاب|معلوم)\s+می[\s\u200c]?(?:کند|کنه|کنند))\s+(?:که\s+)?(?:(?:این|آن|ان)\s+)?(?<x>" + Word + @")?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SaysWhich();
    [GeneratedRegex(Begin + @"(?<x>" + Named + @"(?:\s+(?!(?:را|رو)" + End + ")" + Word + @"){0,2})\s+(?:را|رو)\s+(?:(?:از\s+(?:بین|میان|فهرست|لیست)|یکی\s+از|بین)\s*(?:گزینه[\s\u200c]?های|موارد)?\s*:?\s*(?<v>)|(?<v>(?:مشخص|تعیین|انتخاب|معلوم|وارد|ثبت|اعلام)\s+می[\s\u200c]?(?:کند|کنه|کنند))\s*:\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FromList();
    [GeneratedRegex(@"(?:می[\s\u200c]?(?!توان|شو|شه|شن|باش|گرد)\p{L}{2,}|" + Begin + @"(?:کند|کنند|دهد|دهند|کنه|بکند|بدهد|بدهند))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex DoesSomething();
}
