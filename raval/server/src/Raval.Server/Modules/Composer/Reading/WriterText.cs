using System.Text;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What a writer says of themselves, said of whoever they are, before the rules read it: «من رئیس شعبه هستم. … گزارش باید پیش خودم بیاید تا
/// تأیید کنم» is «گزارش باید پیش رئیس شعبه بیاید تا رئیس شعبه تأیید کند». Who «من» is is said by the text («من رئیس شعبه هستم»), or it is
/// whoever starts, when they do the first thing told («من تاریخ برنامه و … را ثبت می‌کنم»); else it stays «من», for the directory to know the
/// person who wrote it. Wishes and courtesies («می‌خواهم»، «پیشنهاد می‌کنم»، «متشکرم») are nobody's work.
/// </summary>
internal sealed class WriterText
{
    private static readonly HashSet<string> Me = Lexicon.Set("من بنده اینجانب خودم");
    /// <summary>First-person verbs without «می».</summary>
    private static readonly Dictionary<string, string> Verbs = new()
    {
        ["کنم"] = "کند", ["بکنم"] = "بکند", ["نکنم"] = "نکند", ["کردم"] = "کرد", ["نکردم"] = "نکرد", ["بدهم"] = "بدهد", ["دهم"] = "دهد", ["ندهم"] = "ندهد", ["دادم"] = "داد", ["ندادم"] = "نداد", ["نداشتم"] = "نداشت", ["داشتم"] = "داشت",
        ["بنویسم"] = "بنویسد", ["نویسم"] = "نویسد", ["نوشتم"] = "نوشت", ["ببینم"] = "ببیند", ["دیدم"] = "دید", ["بزنم"] = "بزند", ["زدم"] = "زد", ["بگیرم"] = "بگیرد", ["گرفتم"] = "گرفت", ["بخوانم"] = "بخواند", ["خواندم"] = "خواند",
        ["بفرستم"] = "بفرستد", ["فرستادم"] = "فرستاد", ["بگذارم"] = "بگذارد", ["بذارم"] = "بگذارد", ["گذاشتم"] = "گذاشت", ["بردارم"] = "بردارد", ["بسازم"] = "بسازد", ["بخرم"] = "بخرد", ["نمایم"] = "نماید", ["نپذیرفتم"] = "نپذیرفت", ["پذیرفتم"] = "پذیرفت", ["بپذیرم"] = "بپذیرد",
        ["بپردازم"] = "بپردازد", ["بیاورم"] = "بیاورد", ["ببرم"] = "ببرد", ["بشوم"] = "بشود", ["شوم"] = "شود", ["شدم"] = "شد", ["نشدم"] = "نشد",
    };
    /// <summary>What a writer says of the text, not of the work.</summary>
    private static readonly HashSet<string> Speech = Lexicon.Set("خواهم خواستم خوام گویم گم بگویم بگم گفتم دانم دانستم هستم نیستم دارم ندارم ممنونم متشکرم سپاسگزارم امیدوارم مایلم موافقم میخواهم میخوام میخواستم میگم میگویم نمیدانم نمیدونم میدانم نمیخواهم نمیخوام");

    /// <summary>«فکر می‌کنم»، «توضیح می‌دهم»: to whoever reads the text.</summary>
    private static readonly HashSet<string> Telling = Lexicon.Set("فکر گمان خواهش عرض تشکر تصور پیشنهاد توضیح شرح تاکید تقاضا درخواست امید اضافه یاداوری احساس فرض");

    /// <summary>The writer's own manager («مدیر مستقیمم تأیید می‌کند»): of whoever starts, unless the writer is somebody else.</summary>
    private static readonly Dictionary<string, string> Mine = new() { ["مستقیمم"] = "مستقیم", ["مدیرم"] = "مدیر مستقیم", ["رییسم"] = "مدیر مستقیم", ["سرپرستم"] = "مدیر مستقیم", ["مافوقم"] = "مدیر مستقیم" };

    private readonly ProcessText _text;
    private readonly ActorReader _who;

    private WriterText(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        _text = new ProcessText(text);
        _who = new ActorReader(_text, names) { Opening = false };
    }

    /// <summary>The writer, where the text does not say who that is: <see cref="ActorReader"/> reads a person by this word, the directory knows whose
    /// description it is (their name stands nowhere in the plan, so no model reads it).</summary>
    public const string Writer = "من";

    /// <summary>The text with the writer named; null when it says nothing of them. <paramref name="me"/>: the words they are named by, for the later
    /// instructions (given, the text is one).</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, ref string? me)
    {
        // (a quick look: nobody speaks of themselves in most texts)
        if (!ComposerText.Words(text).Any(w => Me.Contains(w) || Mine.ContainsKey(w) || w.Length > 2 && w[^1] == 'م' && (Verbs.ContainsKey(w) || Acts(w)))) return null;
        var one = new WriterText(text, names);
        return one.Written(ref me);
    }

    private static bool Acts(string w) => !Speech.Contains(w) && !w.EndsWith("یم", StringComparison.Ordinal) && (Verbs.ContainsKey(w) || w.StartsWith("می", StringComparison.Ordinal) && w.Length > 4 && Lexicon.JoinedVerb(w) || Third(w) is not null);

    /// <summary>A verb in the first person: what «من» in its clause tells is the writer's story, unless it was said of somebody (<see cref="Rewrite"/>).</summary>
    public static bool First(string w) => w is "ام" || Speech.Contains(w) || Verbs.ContainsKey(w) || Third(w) is not null || w.StartsWith("می", StringComparison.Ordinal) && w.Length > 4 && Third(w[2..]) is not null;

    /// <summary>The third person of a stem after «می» («نویسم» → «نویسد»), when it is a verb the reading knows.</summary>
    private static string? Third(string w) => w.Length > 2 && w[^1] == 'م' && !w.EndsWith("یم", StringComparison.Ordinal) && !Speech.Contains(w) && (Lexicon.Finite.Contains(w[..^1] + "د") || Lexicon.Finite.Contains("ب" + w[..^1] + "د") || w is "کشم" or "اندازم" or "سازم" or "خرم" or "برم" or "ایم" or "روم" or "رسانم" or "گردانم" or "چینم" or "سنجم") ? w[..^1] + "د" : null;

    private string W(int i) => _text.Word(i);
    private bool Same(int i, int j) => i >= 0 && j < _text.Tokens.Count && _text.SentenceOf(i) == _text.SentenceOf(j);

    /// <summary>A first-person verb of work at this word, and what it is of somebody else.</summary>
    private string? Verb(int i)
    {
        var w = W(i);
        if (_text.Tokens[i].Quoted || Speech.Contains(w)) return null;
        // («می‌خواهم ثبت کنم»: a wish; «فکر می‌کنم»: an opinion)
        if (i > 0 && Telling.Contains(W(i - 1)) || i > 1 && Lexicon.Continuous.Contains(W(i - 1)) && Telling.Contains(W(i - 2))) return null;
        // («کوتاه می‌نویسم»، «خلاصه می‌گویم»: nothing is written there)
        if (w is "نویسم" or "مینویسم" or "بنویسم" or "نوشتم" && !Enumerable.Range(Math.Max(0, i - 14), Math.Min(14, i)).Any(j => Same(j, i) && (W(j) == "را" || Lexicon.Data.Contains(W(j))))) return null;
        if (Enumerable.Range(Math.Max(0, i - 6), Math.Min(6, i)).Any(j => Same(j, i) && W(j) is "خواهم" or "خواستم" or "خوام" or "میخواهم" or "میخوام")) return null;
        // («می‌خواهم فرایند تمدید گواهی امنیتی سرورها را طراحی کنم»: however long its name)
        if (Enumerable.Range(Math.Max(0, i - 20), Math.Min(20, i)).LastOrDefault(j => Same(j, i) && W(j) is "خواهم" or "خواستم" or "خوام" or "میخواهم" or "میخوام", -1) is >= 0 and var wish && !Enumerable.Range(wish + 1, i - wish - 1).Any(j => Me.Contains(W(j)) || W(j) is "وقتی" or "بعد" or "سپس" or "تا" || Lexicon.Finite.Contains(W(j)))) return null;
        if (i > 0 && Lexicon.Continuous.Contains(W(i - 1)) && Same(i - 1, i)) return Third(w);
        if (Verbs.TryGetValue(w, out var third)) return third;
        return w.StartsWith("می", StringComparison.Ordinal) && Third(w[2..]) is { } joined ? "می‌" + joined : null;
    }

    private string? Written(ref string? me)
    {
        var n = _text.Tokens.Count;
        var edits = new List<(int From, int To, string Text)>();
        // «من رئیس شعبه هستم و …»
        for (var i = 0; me is null && i + 1 < n; i++)
        {
            if (!(W(i) is "من" or "بنده" or "اینجانب")) continue;
            var at = Enumerable.Range(i + 1, Math.Min(8, n - i - 1)).TakeWhile(j => Same(i, j)).ToList();
            if (at.FindIndex(j => W(j) is "هستم") is not (> 0 and var am) || _who.NameAt(new Clause { At = [.. at.Take(am)] }, 0) is not { Actor.Kind: not (ActorKinds.Initiator or ActorKinds.SameAs) } named) continue;
            me = _text.Raw(named.From, named.To);
            var end = at[am];
            // (what only says who writes is no part of the work)
            edits.Add((i, end + (end + 1 < n && Same(i, end + 1) && W(end + 1) == "و" ? 1 : 0), ""));
        }
        var acts = Enumerable.Range(0, n).Where(i => Verb(i) is not null).ToList();
        // whoever does the first thing told starts
        if (me is null && acts.Count > 0) me = !Before(acts[0]) && Subject(acts[0]) ? "متقاضی" : Writer;
        if (me is null or "متقاضی")
            for (var i = 0; i < n; i++) if (Mine.TryGetValue(W(i), out var manager) && !_text.Tokens[i].Quoted && (W(i) != "مستقیمم" || i > 0 && W(i - 1) is "مدیر" or "سرپرست" or "رییس")) edits.Add((i, i, manager));
        if (me is null) return edits.Count == 0 ? null : Edited(edits);
        var last = -1;
        foreach (var i in acts)
        {
            if (edits.Any(e => i >= e.From && i <= e.To)) continue;
            var from = Start(i);
            // the subject said: «من …»، «خودم …»; else it is put where the clause begins
            var said = Enumerable.Range(from, i - from).Where(j => Me.Contains(W(j)) && !(j > from && W(j - 1) is "به" or "برای" or "پیش" or "با" or "از" or "نزد" or "دست" or "نام" or "خود")).ToList();
            // («من مدارک را بررسی می‌کنم و نظر حقوقی را می‌نویسم»: said once)
            var goes = last >= 0 && Same(last, i) && Enumerable.Range(last + 1, Math.Max(0, from - last - 1)).All(j => W(j) is "و" or "سپس" or "بعد" or "هم");
            if (said.Count == 0 && !goes) edits.Add((from, from - 1, me + " "));
            edits.Add((i, i, Verb(i)!));
            last = i;
        }
        for (var i = 0; i < n; i++)
            if (Me.Contains(W(i)) && !_text.Tokens[i].Quoted && !edits.Any(e => i >= e.From && i <= e.To)
                // («خود من», «من خودم»: once)
                && !(W(i) == "خودم" && i > 0 && Me.Contains(W(i - 1)) && Same(i - 1, i))) edits.Add((i > 0 && W(i - 1) == "خود" && Same(i - 1, i) ? i - 1 : i, W(i + 1) == "خودم" && Same(i, Math.Min(i + 1, n - 1)) ? i + 1 : i, me));
        return edits.Count == 0 ? null : Edited(edits);

        // somebody else does something before it
        bool Before(int i) => _text.Clauses.Any(c => c.At.Count > 0 && c.At[^1] < Start(i) && c.HasVerb && _who.Performers(c).Count > 0 && c.At.Any(x => Lexicon.Work.Contains(W(x)) || Lexicon.Approve.Contains(W(x))));
        // it is said of «من», or of nobody else
        bool Subject(int i) => Enumerable.Range(Start(i), i - Start(i)).Any(j => Me.Contains(W(j))) || Lexicon.Enter.Contains(W(i - 1)) || Lexicon.Enter.Contains(W(i - 2));
    }

    private string Edited(List<(int From, int To, string Text)> edits)
    {
        var source = _text.Source;
        var sb = new StringBuilder();
        var done = 0;
        foreach (var (from, to, words) in edits.OrderBy(e => e.From).ThenBy(e => e.To))
        {
            var start = _text.Tokens[Math.Min(from, _text.Tokens.Count - 1)].Start;
            if (start < done) continue;
            sb.Append(source.AsSpan(done, start - done)).Append(words);
            done = to < from ? start : _text.Tokens[to].End;
        }
        return sb.Append(source.AsSpan(done)).ToString().Trim(' ', '.', '،', '\n');
    }

    /// <summary>Where the clause of a verb begins, past what only opens it («وقتی»، «اگر»، «تا»، «و»).</summary>
    private int Start(int verb)
    {
        var from = verb;
        while (from > 0 && Same(from - 1, verb) && !(from < verb && (Ends(from - 1) || _text.Tokens[from].Comma && !Listed(from, verb)))) from--;
        for (var moved = true; moved && from < verb;)
        {
            moved = false;
            if (_text.Starts(from, Lexicon.If) is > 0 and var opens) { from += opens; moved = true; }
            else if (_text.Starts(from, Lexicon.Leads) is > 0 and var leads) { from += leads; moved = true; }
            else if (W(from) is "وقتی" or "که" or "تا" or "باید" or "اخرش" or "هم") { from++; moved = true; }
        }
        return Math.Min(from, verb);

        bool Ends(int i) => Verb(i) is not null || Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i)) || i > 0 && Lexicon.Continuous.Contains(W(i - 1));
        // («من تاریخ، محل و تعداد را ثبت می‌کنم»: the commas of a list)
        bool Listed(int comma, int to) => Enumerable.Range(comma, to - comma).Any(j => W(j) == "را") && !Enumerable.Range(comma, to - comma).Any(j => j > comma && Ends(j) && j < to);
    }
}
