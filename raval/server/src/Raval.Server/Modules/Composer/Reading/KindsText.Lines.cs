using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds told one to a line, what is done with each after a colon (docs/spec/COMPOSER.md §2.1): «وام ضروری: رئیس شعبه تأیید می‌کند.»، «۱- عادی: مدیر مستقیم تأیید می‌کند.»، «برای وام مسکن: …», after the
/// information they are of («… با نوع وام ثبت می‌کند») or a heading («انواع وام:»، «سطوح دسترسی:»). They are the ways of one decision and no steps in a row, and the name of a kind is nobody
/// («مدیر سیستم: مدیر فناوری اطلاعات تأیید می‌کند»).
/// </summary>
internal static partial class KindsText
{
    private const string ForThem = @"(?:(?:برای|در(?>\s+)مورد|در(?>\s+)صورتی(?>[\s\u200c]*)که|اگر|چنانچه|در)(?>\s+))?";
    [GeneratedRegex(@"^(?>[^\S\n]*)(?:(?:[-–•*●▪]|\(?[0-9۰-۹]{1,2}(?>[^\S\n]*)[-–.)])(?>[^\S\n]*))?" + ForThem + @"(?<k>[^\s:.؛()][^:.؛()\n]{0,59}?)(?:(?>[^\S\n]+)(?:باشد|باشه|بود))?(?>[^\S\n]*):(?>[^\S\n]*)(?<r>\S[^\n]*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex KindLine();
    /// <summary>«… تأیید می‌کند. | وام مسکن: …»: the next of them in the same line.</summary>
    [GeneratedRegex(@"(?<=[.؛])(?>[^\S\n]+)(?=" + ForThem + Word + @"(?:(?>[^\S\n]+)" + Word + @"){0,4}(?>[^\S\n]*):(?>[^\S\n]*)\S)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NextKind();
    [GeneratedRegex(@"(?<=[.؛])(?>\s+)(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NextSentence();
    /// <summary>What comes after all of them: «سپس …»، «در نهایت …».</summary>
    [GeneratedRegex(@"^(?>\s*)(?:و(?>\s+))?(?:سپس|بعد|پس(?>\s+)از|در(?>\s+)(?:نهایت|پایان|آخر|هر)|نهایتا|آخر)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ForAll();
    /// <summary>«انواع وام:»، «بر اساس نوع مرخصی:»: what stands over the lines.</summary>
    [GeneratedRegex(@"(?:^|(?<=[.؛\n]))(?>\s*)(?<h>[^\s.؛:][^.؛:\n]{1,79}?)(?>[^\S\n]*):(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Over();
    [GeneratedRegex(Begin + @"(?:(?<all>انواع|اقسام)|(?<many>سطوح|درجات))(?>\s+)(?<x>" + Word + @"(?:(?>\s+)(?!(?:به|است|عبارت|شامل|و|در)" + End + ")" + Word + "){0,2})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AllKinds();
    [GeneratedRegex(Begin + "(?<l>" + Typed + @"(?:[\s\u200c]?های)?(?>\s+)(?!(?:به|است|و|در|بر)" + End + ")" + Word + @"(?:(?>\s+)(?!(?:به|است|و|در|بر|این|متفاوت|فرق|جدا)" + End + ")" + Word + ")?)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ByKind();
    [GeneratedRegex(@"^(?>\s*)(?:اگر|اگه|چنانچه|در(?>\s+)صورتی(?>[\s\u200c]*)که)(?>\s+)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex If1();
    [GeneratedRegex(@"(?<![\s،,])(?>[\s،,]+)(?:و(?>\s+))?(?=(?:اگر|اگه|چنانچه)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AndIf();
    [GeneratedRegex(Begin + @"(?:وگرنه|و(?>\s+)گرنه|در(?>\s+)غیر(?>\s+)(?:این|اینصورت|آن))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Else1();
    /// <summary>Words before several names that are no thing of kinds: stages, offices, days.</summary>
    private static readonly HashSet<string> NoSort = Lexicon.Set("مرحله گام قدم بخش قسمت فرم روز ماه هفته نوبت بار شعبه واحد اداره معاونت دایره کمیته مدیریت آقای خانم");

    /// <summary>The text with kinds told line by line as the ways of a decision; the same text where it has none.</summary>
    /// <param name="amounts">Kinds that are only amounts: what is told of each is of its amount.</param>
    /// <param name="unsure">A way that parts again in itself, which no sentence here can hold.</param>
    private static string ByLines(string text, IReadOnlyList<(string Label, string Option)> amounts, IReadOnlyList<string> held, List<string>? unsure)
    {
        if (!text.Contains(':')) return text;
        var lines = text.Split('\n').SelectMany(OneToALine).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var (block, to) = (new List<(string Kind, string Said)>(), i);
            for (; to < lines.Count; to++)
            {
                if (block.Count > 0 && lines[to].Trim().Length == 0) continue;
                if (KindLine().Match(lines[to]) is not { Success: true } m || (Verbal(m.Groups["r"].Value) ? m.Groups["r"].Value.Trim() : InWords(m.Groups["r"].Value)) is not { } does) break;
                block.Add((m.Groups["k"].Value.Trim(), does));
            }
            if (block.Count < 2) continue;
            if (Ways(string.Join('\n', lines.Take(i)), block, string.Join('\n', lines.Skip(to)), amounts, held, unsure) is { } told) return told;
            i = to - 1;
        }
        return text;
    }

    private static bool Verbal(string said) => ComposerText.Words(said).Select(Lexicon.Read).Any(w => !Copulas.Contains(w) && (Verb(w) || Lexicon.JoinedVerb(w)));

    /// <summary>What stands for the work where a line only names somebody («استحقاقی: مدیر مستقیم»).</summary>
    private const string SeesToIt = "رسیدگی می‌کند";

    /// <summary>«تأیید رئیس شعبه»، «بررسی کارشناس و تأیید مدیر مالی»، «رئیس شعبه»: what is done with that kind without a verb, as a sentence; null for other words.</summary>
    private static string? InWords(string said)
    {
        if (StartText.Somebody(said.Trim().TrimEnd('.', '؛'), out _)) return $"{said.Trim().TrimEnd('.', '؛')} {SeesToIt}";
        var made = new List<string>();
        foreach (var part in Patterns.Split(said.Trim().TrimEnd('.', '؛'), @"\s*[،,؛]\s*(?:و\s+)?(?:سپس\s+|بعد\s+)?|\s+و\s+(?:سپس\s+|بعد\s+)?"))
        {
            if (ItsWork().Match(part.Trim()) is { Success: true } m && StartText.Somebody(m.Groups["w"].Value, out _)) made.Add(StagesText.Told(m.Groups["w"].Value, m.Groups["n"].Value, ""));
            // («تأیید مدیر مستقیم و کارشناس امنیت»: of both of them)
            else if (made.Count > 0 && StartText.Somebody(part.Trim(), out _) && ItsWork().Match(said.Trim()) is { Success: true } first) made.Add(StagesText.Told(part.Trim(), first.Groups["n"].Value, ""));
            else return null;
        }
        return string.Join(" و سپس ", made);
    }

    [GeneratedRegex(@"^(?<n>تأیید|تایید|تصویب|بررسی|امضا|پرداخت|کنترل)[یٔ]?(?:(?>\s+)(?:با|توسط|به(?>\s+)عهده[ٔ\u200c]?ی?|بر(?>\s+)عهده[ٔ\u200c]?ی?))?(?>\s+)(?<w>[^\s].{1,58}[^\s.])(?:(?>\s+)(?:است|هست))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ItsWork();

    /// <summary>«وام ضروری: … . وام مسکن: … . سپس …» in one paragraph: a line for each, and one for what comes after them.</summary>
    private static IEnumerable<string> OneToALine(string line)
    {
        var parts = NextKind().Split(line);
        if (parts.Count(p => KindLine().IsMatch(p)) < 2) return [line];
        var last = NextSentence().Split(parts[^1]);
        // (as much is of the last as is told of the others)
        var its = Math.Max(1, parts.Take(parts.Length - 1).Where(p => KindLine().IsMatch(p)).Max(p => NextSentence().Split(p).Length));
        if (Array.FindIndex(last, 1, x => ForAll().IsMatch(x)) is > 0 and var after) its = Math.Min(its, after);
        return last.Length <= its ? parts : [.. parts.Take(parts.Length - 1), string.Join(' ', last.Take(its)), string.Join(' ', last.Skip(its))];
    }

    private static string? Ways(string before, List<(string Kind, string Said)> block, string after, IReadOnlyList<(string Label, string Option)> amounts, IReadOnlyList<string> held, List<string>? unsure)
    {
        var said = block.Select(b => Patterns.IsMatch(b.Kind, "^(?:بقیه|سایر|مابقی|باقی)" + End) ? ["سایر"] : Items(b.Kind)).ToList();
        var each = said.SelectMany(x => x).Where(x => x != "سایر").ToList();
        if (each.Count < 2 || each.Any(k => !Plain(k) || k.Split(' ').Length > 6)) return null;
        // («وام ضروری … وام مسکن …»: the word they all begin with is what they are kinds of)
        var shares = each.All(k => k.Contains(' ')) && each.Select(k => ComposerText.Norm(Singular(k.Split(' ')[0]))).Distinct().ToList() is [var same] && (!NoThing(same) || Patterns.IsMatch(same, "^" + Typed + "$")) && !NoSort.Contains(same) && !Lexicon.TitleHeads.Contains(same) && !Lexicon.Jobs.Contains(same) ? Singular(each[0].Split(' ')[0]) : null;
        var over = Over().Match(before);
        var headed = over.Success ? Heading(over.Groups["h"].Value) : null;
        var thing = headed?.Split(' ')[^1] ?? shares;
        string Own(string kind) => thing is not null && kind.Split(' ') is { Length: > 1 } w && ComposerText.Norm(Singular(w[0])) == ComposerText.Norm(thing) ? string.Join(' ', w.Skip(1)) : kind;
        var elsewhere = before + "\n" + after;
        // (choices the text gives already, kinds that are amounts; else the name of the information, or what is asked for)
        var choice = Choice().Matches(elsewhere).FirstOrDefault(c => Items(c.Groups["l"].Value).Select(ComposerText.Norm).ToHashSet() is var options && each.All(k => options.Contains(ComposerText.Norm(k)) || k.Contains(' ') && options.Contains(ComposerText.Norm(k[(k.IndexOf(' ') + 1)..]))));
        var amount = amounts.Count > 0 && each.All(k => amounts.Any(a => ComposerText.Norm(a.Option) == ComposerText.Norm(k) || k.Contains(' ') && ComposerText.Norm(a.Option) == ComposerText.Norm(k[(k.IndexOf(' ') + 1)..])));
        var label = amount ? amounts[0].Label : choice is not null ? choice.Value[..choice.Value.IndexOf(" (", StringComparison.Ordinal)] : headed ?? Named1(elsewhere, shares) ?? (shares is not null && AskedFor().Matches(elsewhere).Any(a => ProcessText.SameWord(ComposerText.Norm(a.Groups["t"].Value), ComposerText.Norm(shares))) ? Label(shares) : null);
        if (label is null) return null;
        if (choice is not null || amount) thing = each.All(k => k.Contains(' ')) ? each[0].Split(' ')[0] : label.Split(' ')[^1];
        else thing ??= label.Contains(' ') ? label.Split(' ')[^1] : null;
        // (with nothing over them, no word they share and no choices, lines may be stages, remarks or people: «تأیید: …»، «توجه: …»، «رئیس شعبه: …»)
        if (headed is null && shares is null && choice is null && !amount && (each.Count(Somebody) * 2 >= each.Count || !block.All(b => Doer(b.Said)) || each.Any(k => ComposerText.Words(k).Select(Lexicon.Read).ToArray() is var w && (StagesText.Work(k) is not null || Information(k) || w.Any(NoKind.Contains) || new[] { Lexicon.Heading, Lexicon.Aside }.Concat(Lexicon.Keys.Select(x => x.Words)).Any(list => list.Any(x => x.SequenceEqual(w))))))) return null;
        var kinds = said.Select(x => x.Select(Own).ToList()).ToList();
        if (kinds.Any(x => x.Any(k => k.Length < 2 || held.Contains(ComposerText.Norm(k)) || k != "سایر" && ComposerText.Words(k).Any(NoWord.Contains)))) return null;
        // («تأیید بر اساس نوع مرخصی: / استحقاقی: مدیر مستقیم»: what they do is said over them; where it is not, it is not certain)
        if (block.Where(b => b.Said.EndsWith(SeesToIt, StringComparison.Ordinal)).ToList() is { Count: > 0 } named)
        {
            if (ComposerText.Words(over.Groups["h"].Value).Any(Lexicon.Approve.Contains)) block = [.. block.Select(b => (b.Kind, named.Contains(b) ? b.Said[..^SeesToIt.Length] + "تأیید می‌کند" : b.Said))];
            else unsure?.AddRange(named.Select(b => $"{b.Kind}: {b.Said[..^SeesToIt.Length].Trim()}"));
        }
        // («شکایت از کارکنان، شکایت از خدمات»: «کارکنان»، «خدمات»)
        var all = kinds.SelectMany(x => x).Distinct().ToList();
        if (Told(all) is var bare && bare.Count == all.Count) (kinds, all) = ([.. kinds.Select(x => x.Select(k => bare[all.IndexOf(k)]).ToList())], bare);
        var ways = new StringBuilder();
        foreach (var (of, told) in kinds.Zip(block)) ways.Append(Under(label, string.Join(" یا ", of), told.Said, unsure)).Append('\n');
        // (the heading has said what it had to; a sentence that ends with a colon stays)
        var first = headed is null ? before : Enters().IsMatch(over.Value) ? before.TrimEnd().TrimEnd(':').TrimEnd() + "." : before[..over.Index];
        var rest = ways + after;
        if (choice is not null || amount) return $"{first.TrimEnd()}\n{rest}".Trim();
        // (nobody is said to begin it: the first form asks which it is)
        return Beside(first.TrimEnd() + "\n", rest, label, thing ?? label, all, named: true) ?? $"{first.TrimEnd()}\nفرم شروع این فیلد را هم داشته باشد: {label} ({string.Join("، ", all)}).\n{rest}".Trim();
    }

    /// <summary>It says who does it, at its beginning or after «به»: «رئیس شعبه تأیید می‌کند», not «کالا را تحویل می‌دهد».</summary>
    private static bool Doer(string said)
    {
        var w = said.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Named(int from) => Enumerable.Range(1, Math.Min(5, w.Length - from)).Any(n => StartText.Somebody(string.Join(' ', w.Skip(from).Take(n)).Trim('،'), out _));
        return Named(0) || Enumerable.Range(0, Math.Max(0, w.Length - 1)).Any(i => w[i] is "به" or "توسط" or "نزد" or "پیش" && Named(i + 1));
    }

    /// <summary>What the lines under a heading are kinds of: «نوع وام» of «انواع وام»، «سطح دسترسی» of «سطوح دسترسی»، «نوع مرخصی» of «بر اساس نوع مرخصی»؛ null for any other heading.</summary>
    private static string? Heading(string said)
    {
        if (AllKinds().Match(said) is { Success: true } all) return (all.Groups["all"].Success ? "نوع " : all.Groups["many"].Value == "سطوح" ? "سطح " : "درجه ") + string.Join(' ', all.Groups["x"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((w, i) => i == 0 ? Singular(w) : w));
        if (OnlyCount().Match(said) is { Success: true } many && many.Groups["x"].Success) return Label(many.Groups["x"].Captures[0].Value, Patterns.Match(said, Kind).Value);
        return ByKind().Match(said) is { Success: true } by ? by.Groups["l"].Value : null;
    }

    /// <summary>The one thing entered that says of which kind it is («نوع وام»), of these kinds where they are of something.</summary>
    private static string? Named1(string text, string? thing)
    {
        var all = Fields().Matches(text).Where(f => Entered(text, f.Index) && ComposerText.Norm(f.Groups["h"].Value) is not ("هدف" or "منظور" or "دلیل" or "علت" or "موضوع" or "میزان" or "اندازه")
            // («اولویت بالا: …»: of «اولویت» itself)
            && (thing is null || ComposerText.Norm(f.Groups["h"].Value) == ComposerText.Norm(thing) || f.Groups["w"].Captures.Any(w => ProcessText.SameWord(ComposerText.Norm(w.Value), ComposerText.Norm(thing))))).Select(f => f.Value.Trim()).Distinct().ToList();
        return all is [var one] ? one : null;
    }

    /// <summary>What is done with a kind, under its condition: one sentence for as much as goes on without another condition, and «اگر» of its own under both.</summary>
    private static string Under(string label, string kinds, string said, List<string>? unsure)
    {
        // («اگر مبلغ … باشد مدیر مالی، وگرنه …»: the other way of this kind alone, which no condition here says)
        if (Else1().IsMatch(said)) unsure?.Add(said.Trim());
        var made = new List<string>();
        foreach (var part in NextSentence().Split(said).SelectMany(s => AndIf().Split(s)).Select(x => x.Trim().TrimEnd('.', '؛', ' ')).Where(x => x.Length > 0))
            if (If1().Match(part) is { Success: true } own) made.Add($"اگر {label} {kinds} باشد و {part[own.Length..]}");
            else if (made.Count > 0 && !made[^1].Contains(" باشد و ", StringComparison.Ordinal)) made[^1] += (ForAll().IsMatch(part) ? " و " : " و سپس ") + part;
            else made.Add($"اگر {label} {kinds} باشد، {part}");
        return string.Join(' ', made.Select(x => x + "."));
    }
}
