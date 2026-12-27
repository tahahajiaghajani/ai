using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// A wish told in speech by whoever would start the process («می‌خوام خودم بنویسم واسه چه روزی می‌خوام و جلسه چند ساعته، بچه‌های پشتیبانی
/// نگاه کنن …»), written out as a description the reading knows: «متقاضی تاریخ و مدت جلسه را ثبت می‌کند. …». The questions they
/// would answer become the information of the start form, «من» is the applicant, and what they tell before their wish (why, how it is
/// now) is left out. A text that nobody tells about themselves stays as it is. What comes out is never taken for a sure
/// reading (<see cref="ProcessReading.Told"/>).
/// </summary>
internal static partial class SpokenText
{
    /// <summary>«بنویسم»، «می‌نوشتم»: whoever tells it writes something down.</summary>
    private static readonly HashSet<string> Writes = Lexicon.Set("بنویسم نویسم مینویسم مینوشتم نوشتم");
    /// <summary>The same with a verb that says other things too: only beside a question or a piece of information.</summary>
    private static readonly HashSet<string> Puts = Lexicon.Set("بزنم میزنم بذارم بگذارم میذارم میذاشتم بفرستم میفرستم بگم بگویم");
    private static readonly HashSet<string> Asked = Lexicon.Set("چند چه چی چیا چیه چیست کدام کجا کجاست کجاس کی کیه کیست چقدر چقدره چقد چرا چندتا چندتاست چندتاس چنده");
    private static readonly HashSet<string> Verbs = Lexicon.Set("میخوام میخواهم خواهم خوام میخواد میرم برم بروم میره میاد میان بیان بیاد میشه میشن شده شد بود هست است هستن هستند دارم داره دارن میدم بدم میگیرم بگیرم میخورم رفته اومده بره برن باشه نیاز لازم دارند");
    private static readonly HashSet<string> Leads = Lexicon.Set("و هم رو را از با به در برای تو سر این ان یک که اصلا مثلا یعنی دقیقا الان");
    /// <summary>Places called by a name («کدوم شرکت» → نام شرکت).</summary>
    private static readonly HashSet<string> Called = Lexicon.Set("شرکت رستوران مدرسه فروشگاه هتل موسسه بانک دوره کتاب سازمان مشتری همکار");

    [GeneratedRegex(@"^\s*من\s[^.\n]{2,60}?\sهستم\s*\.", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IAm();
    [GeneratedRegex(@"(?<!\p{L})(?:مدیرمون|مدیرم|مدیرمان|رئیسم|رییسم|رئیسمون|رییسمون|رئیسمان|سرپرستم|سرپرستمون)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MyManager();
    [GeneratedRegex(@"(?<!\p{L})(?:به|برای|واسه)\s+(?:خود\s+)?من(?!\p{L})|(?<!\p{L})(?:به|برای|واسه)\s+خودم(?!\p{L})|(?<!\p{L})بهم(?=\s+(?:خبر|پیام|بگن|بگه|اطلاع|زنگ|پیامک|ایمیل))|(?<!\p{L})برام(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ToMe();
    [GeneratedRegex(@"(?<!\p{L})(?:خودم|من)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Me();
    [GeneratedRegex(@"(?<!\p{L})(?:همون|همان)[\s\u200c]*(?:بچه[\s\u200c]*)?ها(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ThoseSame();
    [GeneratedRegex(@"(?<!\p{L})(?:گفت|بگه|بگوید|گفتن)\s+نه(?!\p{L})(?:\s+که\s+هیچی)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SaidNo();
    [GeneratedRegex(@"(?<!\p{L})تحویلم(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex HandedToMe();
    [GeneratedRegex(@"(?<!\p{L})(?<w>\p{L}{2,})ه\s+یا\s+نه(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OrNot();
    /// <summary>One sentence run into the next: a verb, then «اگه …» or «بعد …» without a mark.</summary>
    [GeneratedRegex(@"(?<=(?:\p{L}*(?:کنه|کنن|کنم|بدن|بده|بشه|شد|بود|بدونه|بنویسه|بنویسن|بیاد|بشن|میشه|نبود|بکنم|تمومه|بزنه))\s)(?=(?:اگه|اگر|بعد|بعدش|بعدم|سپس)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex RunOn();

    /// <summary>The wish as a description, or null when nobody tells it about themselves.</summary>
    /// <param name="names">Names of the directory: where somebody else's part begins.</param>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        // («من رئیس حراست هستم. رئیس واحد … بفرستد تا من قبول یا رد کنم؛ …»: whoever writes is somebody of the process, and wishes nothing for themselves)
        if (IAm().IsMatch(text)) return null;
        var read = new ProcessText(text);
        text = read.Source;
        var at = Wish(read);
        if (at is not { } verb) return null;
        var sentences = Sentences(read);
        var s = sentences.FindIndex(x => verb >= x.From && verb <= x.To);
        var (from, to) = sentences[s];
        // where somebody else's part begins
        var people = new ActorReader(read, names);
        // («من تاریخ برنامه و … را ثبت می‌کنم. اول خانم رضایی … . آخرش هم خودم گزارش را می‌نویسم»: a course of work, not a wish at its end)
        if (read.Clauses.Any(c => c.HasVerb && c.At[^1] < from && !Lexicon.UsedTo.Contains(read.Word(c.At[^1])) && people.Performers(c).Any(a => a.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs)))) return null;
        var stop = to + 1;
        for (var i = verb + 1; i <= to && stop > to; i++) if (Somebody(read, people, i) && (read.Tokens[i].Comma || !Asked.Contains(read.Word(i - 1)) && read.Word(i - 1) != "از")) stop = i;
        var labels = Objects(read, from, verb).Concat(Questions(read, verb + 1, stop - 1)).Distinct().ToList();
        if (labels.Count == 0) return null;
        var rest = stop <= to ? text[read.Tokens[stop].Start..] : s + 1 < sentences.Count ? text[read.Tokens[sentences[s + 1].From].Start..] : "";
        // («کاش می‌نوشتم …، مسئول تدارکات میومد نگاه می‌کرد»: a wish, not what used to be)
        if (stop <= to && read.Word(verb).StartsWith("می", StringComparison.Ordinal) && read.Word(verb).EndsWith("تم", StringComparison.Ordinal))
        {
            var end = to + 1 < read.Tokens.Count ? read.Tokens[to + 1].Start : text.Length;
            rest = Wished().Replace(text[read.Tokens[stop].Start..end], m => Now[m.Value.Replace("\u200c", "")]) + text[end..];
        }
        // a question that is answered with yes or no is said as one
        var either = labels.Where(l => l.EndsWith(YesOrNo, StringComparison.Ordinal)).Select(l => l[..^YesOrNo.Length]).ToList();
        labels.RemoveAll(l => l.EndsWith(YesOrNo, StringComparison.Ordinal) && l != either[0] + YesOrNo);
        var what = string.Join("، ", labels.Where(l => !l.EndsWith(YesOrNo, StringComparison.Ordinal)));
        what += either.Count == 0 ? " را" : (what.Length > 0 ? " و " : "") + "این را که " + either[0] + " یا نه";
        return $"متقاضی {what} ثبت می‌کند.\n{Plain(rest)}".Trim();
    }

    private const string YesOrNo = " (بله، خیر)";

    private static readonly Dictionary<string, string> Now = new()
    {
        ["میومد"] = "میاد", ["میکرد"] = "میکنه", ["میگفت"] = "میگه", ["میکردن"] = "میکنن", ["میداد"] = "میده", ["میدادن"] = "میدن", ["میشد"] = "میشه", ["میرفت"] = "میره", ["مینوشت"] = "مینویسه", ["میذاشت"] = "میذاره", ["میزد"] = "میزنه", ["میفرستاد"] = "میفرسته",
    };

    [GeneratedRegex(@"(?<!\p{L})می\u200c?(?:ومد|کردن|کرد|گفت|دادن|داد|شد|رفت|نوشت|ذاشت|زد|فرستاد)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wished();
    /// <summary>«که اگه گم شد دستمون به یه جایی بند باشه»: what for.</summary>
    [GeneratedRegex(@"\s(?:که|تا)\s+(?:اگه|اگر)\s[^.،!؟?\n]{3,70}?(?:باشه|باشد|نشه|نشود|باشیم|بشه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhatFor();
    /// <summary>«بعد جلسه هم که پسش دادم خودم ثبت کنم»: when.</summary>
    [GeneratedRegex(@"\s(?:هم\s+)?که\s+[^.،!؟?\n]{2,24}?(?:دادم|گرفتم|کردم|رفتم|اومدم|آوردم)\s+(?=متقاضی(?!\p{L}))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhenIDid();
    /// <summary>«اگه از ده نفر بیشتر بودن …»: they were.</summary>
    [GeneratedRegex(@"(?<=(?:اگه|اگر)\s[^.،!؟?\n]{2,40}\s)بودن(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheyWere();

    /// <summary>The verb of the first thing whoever tells it would write down.</summary>
    private static int? Wish(ProcessText read)
    {
        for (var i = 0; i < read.Tokens.Count; i++)
        {
            var w = read.Word(i);
            var near = Enumerable.Range(Math.Max(0, i - 12), Math.Min(i, 12) + Math.Min(12, read.Tokens.Count - Math.Max(0, i - 12))).Where(j => j < read.Tokens.Count && j != i && Same(read, i, j)).ToList();
            var asks = near.Any(j => j > i && Asked.Contains(read.Word(j)));
            // «نوشتم» alone is what happened
            if (Writes.Contains(w) && !(w == "نوشتم" && read.Word(i - 1) != "می") && (asks || near.Any(j => j < i && Lexicon.Data.Contains(read.Word(j))))) return i;
            if (Puts.Contains(w) && asks && near.Any(j => read.Word(j) is "گوشی" or "سیستم" or "سامانه" or "جایی" or "میخوام" or "میخواد" or "کاش")) return i;
            if (w is "کنم" or "بکنم" && read.Word(i - 1) is "ثبت" or "وارد" or "پر" or "اعلام" && (asks || near.Any(j => j < i && Lexicon.Data.Contains(read.Word(j))))) return i;
        }
        return null;
    }

    private static bool Same(ProcessText read, int a, int b)
    {
        for (var i = Math.Min(a, b) + 1; i <= Math.Max(a, b); i++) if (read.Tokens[i].Before.AsSpan().IndexOfAny(".!؟?\n") >= 0) return false;
        return true;
    }

    private static List<(int From, int To)> Sentences(ProcessText read)
    {
        var found = new List<(int, int)>();
        var from = 0;
        for (var i = 1; i <= read.Tokens.Count; i++)
            if (i == read.Tokens.Count || read.Tokens[i].Before.AsSpan().IndexOfAny(".!؟?\n") >= 0) { found.Add((from, i - 1)); from = i; }
        return found;
    }

    /// <summary>Somebody else is named at this word: «بچه‌های پشتیبانی»، «مدیرمون»، «یکی شناسنامه رو نگاه کنه».</summary>
    private static bool Somebody(ProcessText read, ActorReader people, int i)
    {
        var w = read.Word(i);
        if (w is "مدیرمون" or "مدیرم" or "مدیرمان" or "رییسم" or "رییسمون" or "سرپرستم" or "یکی") return true;
        if (w == "بچه" && read.Word(i + 1) is "های" or "ها") return true;
        var clause = new Clause { At = [.. Enumerable.Range(i, Math.Min(6, read.Tokens.Count - i))], HasVerb = true };
        return people.All(clause).FirstOrDefault() is { Actor.Kind: not (Model.ActorKinds.Initiator or Model.ActorKinds.SameAs) } who && who.From == i && !Lexicon.Data.Contains(w);
    }

    /// <summary>What is said before the verb with «را» («شماره اتاق رو بنویسم»).</summary>
    private static IEnumerable<string> Objects(ProcessText read, int from, int verb)
    {
        var ra = Enumerable.Range(from, verb - from).LastOrDefault(i => read.Word(i) == "را", -1);
        if (ra < 0 || verb - ra > 3) yield break;
        var start = ra;
        while (start > from && read.Word(start - 1) is not ("خودم" or "من" or "باید" or "میخوام" or "میخواد" or "بعد" or "که" or "کاش" or "اول" or "در" or "با")) start--;
        foreach (var l in LabelReader.List(read, [.. Enumerable.Range(start, ra - start)])) yield return l.Label;
    }

    /// <summary>The information some questions ask for («چند نفرن، چه روزی میان و از کدوم شرکت» → تعداد نفرات، تاریخ، نام شرکت), and what is put beside
    /// them («عکس شناسنامه رو هم بذارم»).</summary>
    public static List<string> Questions(ProcessText read, int from, int to)
    {
        var found = new List<string>();
        var before = new List<int>();
        for (var i = from; i <= to; i++)
        {
            var w = read.Word(i);
            string Next(int n = 1) => i + n <= to ? read.Word(i + n) : "";
            if (read.Tokens[i].Comma || w == "و") before.Clear();
            if (w == "و") continue;
            // «توش مدارک مشتری هست یا نه»، «همراه‌بانک دارد یا نه»
            if (Next(1) == "یا" && Next(2) is "نه" or "خیر" && before.Count > 0)
            {
                var about = before.Where(j => read.Word(j) is not ("توش" or "در" or "این" or "ان" or "ایا")).ToList();
                if (about.Count > 0) found.Add($"{read.Raw(about)} {(w is "هست" or "است" or "دارد" or "داره" ? "دارد" : read.Raw(i, i))}{YesOrNo}");
                i += 2;
                before.Clear();
                continue;
            }
            // «عکسشم می‌ذاشتم»، «عکس شناسنامه رو هم بذارم»
            if (Puts.Contains(w) || Writes.Contains(w))
            {
                var thing = before.Where(j => read.Word(j) is not ("را" or "هم" or "با")).ToList();
                if (thing.Count is > 0 and <= 5) found.Add(Bare(read, thing));
                before.Clear();
                continue;
            }
            if (!Asked.Contains(w)) { if (!(before.Count == 0 && Leads.Contains(w))) before.Add(i); else if (w is "برای" or "به" or "از") before.Add(i); continue; }
            var prior = before.Count > 0 ? read.Word(before[^1]) : "";
            var noun = before.Where(j => !Leads.Contains(read.Word(j)) && !Verbs.Contains(read.Word(j))).ToList();
            string? label = null;
            var skip = 0;
            switch (w)
            {
                case "چند" when Next().StartsWith("نفر", StringComparison.Ordinal): label = "تعداد نفرات"; skip = 1; break;
                case "چند" when prior == "ساعت": label = Next() is "میخوام" or "برم" || Next(2) is "برم" or "میرم" or "بروم" ? "ساعت رفتن" : "ساعت"; break;
                case "چند" when Next() is "ساعت" or "ساعته" or "روز" or "روزه" or "دقیقه" or "دقیقهای" or "ماه" or "ماهه":
                    label = "مدت" + (noun.Count > 0 ? " " + read.Raw(noun) : "") + " (به " + (Next().StartsWith("ساعت", StringComparison.Ordinal) ? "ساعت" : Next().StartsWith("روز", StringComparison.Ordinal) ? "روز" : Next().StartsWith("ماه", StringComparison.Ordinal) ? "ماه" : "دقیقه") + ")"; skip = 1; break;
                case "چند" when Next() is "تا" or "عدد" or "دونه" or "دانه": label = "تعداد" + (i + 2 <= to && !Verbs.Contains(Next(2)) && !read.Tokens[i + 2].Comma ? " " + read.Raw(i + 2, i + 2) : noun.Count > 0 ? " " + read.Raw(noun) : ""); skip = 2; break;
                case "چندتا" or "چندتاست" or "چندتاس": label = noun.Count > 0 ? read.Word(noun[0]) == "تعداد" ? Bare(read, noun) : "تعداد " + read.Raw(noun) : "تعداد"; break;
                case "کی" when noun.Count > 0 && Lexicon.Data.Contains(read.Word(noun[0])): label = Bare(read, [.. before.Where(j => !Leads.Contains(read.Word(j)))]); break;
                case "چند" or "چقدر" or "چقدره" or "چقد" or "چنده": label = noun.Count > 0 ? Worth(Bare(read, noun)) : "مبلغ"; break;
                case "چه" when Next() is "روزی" or "تاریخی" or "زمانی" or "وقتی" or "موقعی": label = Next(2) is "لازم" or "نیاز" or "میخواهد" or "میخواد" or "لازمش" ? "تاریخ مورد نیاز" : "تاریخ"; skip = 1; break;
                case "چه" when Next() is "ساعتی": label = "ساعت"; skip = 1; break;
                case "چه" when Next() is "کاری" or "منظوری" or "دلیلی" or "علتی": label = "علت"; skip = 1; break;
                case "چه" when Next() is "کسی" or "شخصی": label = prior is "برای" or "به" ? "گیرنده" : "نام شخص"; skip = 1; break;
                case "چه" when Next() is "چیزی" or "چیزایی" or "چیزهایی": label = "شرح"; skip = 1; break;
                case "چه" when Next().Length > 2: label = Next().TrimEnd('ی'); skip = 1; break;
                case "کدام" when Next().Length > 1:
                {
                    var of = Next() is { Length: > 3 } said && said[^1] == 'ه' && !Lexicon.Jobs.Contains(said) && said is not ("مدرسه" or "موسسه" or "دوره" or "پرونده" or "نسخه") ? said[..^1] : Next();
                    label = Called.Contains(of) ? "نام " + of : of;
                    skip = 1;
                    break;
                }
                case "کجا" or "کجاست" or "کجاس" when prior == "برای" && noun.Count > 0: label = "مقصد " + Bare(read, noun); break;
                case "کجا" or "کجاست" or "کجاس" when noun.Count > 0 && !Lexicon.IsData([read.Word(noun[0])]) && w != "کجا": label = "محل " + Bare(read, noun); break;
                case "کجا" or "کجاست" or "کجاس": label = noun.Count > 0 ? Bare(read, noun) : Next() is "میره" or "میرم" or "برم" or "بره" ? "مقصد" : "محل"; break;
                case "چیه" or "چیست": label = noun.Count > 0 ? Bare(read, noun) : null; break;
                case "چی" or "چیا" when prior is "برای": label = "علت"; break;
                case "چی" or "چیا":
                {
                    var until = i;
                    while (until < to && until < i + 4 && !read.Tokens[until + 1].Comma && read.Word(until + 1) is not ("و" or "در" or "از") && !Asked.Contains(read.Word(until + 1))) { until++; if (Verbs.Contains(read.Word(until))) break; }
                    label = until > i ? "چه چیزی " + read.Raw(i + 1, until) : "شرح";
                    skip = until - i;
                    break;
                }
                case "چرا": label = "علت"; break;
                case "کی" or "کیه" or "کیست": label = prior is "برای" or "به" ? "گیرنده" : Next() is "میاد" or "میان" or "بیاد" or "میرم" or "برم" ? "تاریخ" : "نام شخص"; break;
            }
            if (label is { Length: > 1 }) found.Add(label);
            i += skip;
            // the verb of the question says nothing more
            while (i + 1 <= to && Verbs.Contains(read.Word(i + 1)) && !read.Tokens[i + 1].Comma && !(read.Word(i + 2) == "یا" && read.Word(i + 3) is "نه" or "خیر")) i++;
            before.Clear();
        }
        return [.. found.Distinct()];
    }

    /// <summary>A name without whose it is («فامیلی جدیدم» → فامیلی جدید، «ایمیل الانم» → ایمیل فعلی).</summary>
    private static string Bare(ProcessText read, List<int> at)
    {
        var words = at.Select(i => read.Tokens[i] is { Ending: { } ending } t ? read.Source[t.Start..Math.Max(t.Start + 1, t.End - ending.Length)] : read.Raw(i, i)).ToList();
        var last = words[^1];
        // («عکسشم»: «عکسش هم»)
        foreach (var ending in new[] { "شونم", "شم", "ش", "م", "مون" })
            if (last.Length > ending.Length + 2 && last.EndsWith(ending, StringComparison.Ordinal) && !(ending == "ش" && OfItself().IsMatch(last)) && !(ending == "م" && last is "نام" or "فرم" or "اسم" or "قلم" or "رقم" or "تیم" or "سهم" or "حجم")) { last = last[..^ending.Length].TrimEnd('\u200c'); break; }
        words[^1] = ComposerText.Norm(last) is "الان" or "فعلی" ? "فعلی" : last;
        return string.Join(' ', words.Where((w, k) => !(k == 0 && ComposerText.Norm(w) is "و" or "هم")));
    }

    /// <summary>Words that end so themselves («سفارش»، «آموزش»، «فروش»، «بخش»).</summary>
    [GeneratedRegex(@"(?:ارش|یرش|رزش|وزش|روش|ایش|اهش|وهش|ردش|انش|نجش|وشش|کشش|ترش|خش|قش|فش)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfItself();

    private static string Worth(string noun) => ComposerText.Norm(noun) switch { "خرج" or "خرجش" => "هزینه", "پول" or "پولش" => "مبلغ", _ => noun };

    /// <summary>The rest of the wish, «من» as the applicant and run-on sentences apart.</summary>
    private static string Plain(string text)
    {
        text = MyManager().Replace(text, "مدیر مستقیم");
        text = ToMe().Replace(text, m => m.Value.StartsWith("به", StringComparison.Ordinal) ? "به متقاضی" : "برای متقاضی");
        text = HandedToMe().Replace(text, "تحویل متقاضی");
        text = Me().Replace(text, "متقاضی");
        text = ThoseSame().Replace(text, "همان نفر");
        text = SaidNo().Replace(text, "رد کرد");
        text = WhatFor().Replace(text, ". ");
        text = TheyWere().Replace(text, "بودند");
        text = WhenIDid().Replace(text, " ");
        text = OrNot().Replace(text, m => Lexicon.JoinedVerb(ComposerText.Norm(m.Value.Split(' ')[0])) || ComposerText.Norm(m.Groups["w"].Value) is "دار" or "باش" or "بود" or "شد" or "نبود" ? m.Value : m.Groups["w"].Value + " است یا نه");
        return PersianText.Clean(RunOn().Replace(text, ". ")).Trim();
    }
}
