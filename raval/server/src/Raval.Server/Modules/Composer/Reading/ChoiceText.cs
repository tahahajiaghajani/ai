using System.Text;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What becomes of each choice of some information, said case by case: «برای رتبه A و B رئیس شعبه تأیید می‌کند. رتبه C باید به کمیته برود. رتبه D رد
/// می‌شود.» after «رتبه اعتباری (A، B، C، D)», «برای ملک اداره حقوقی تأیید می‌کند و برای سپرده و ضامن رئیس شعبه». Each becomes a sentence with its
/// condition, which the rules read («اگر رتبه اعتباری A یا B باشد، …»). A choice alone, without «برای» or the name of the information, is a case only
/// where another choice of it is one too: it may as well be a thing.
/// </summary>
internal sealed class ChoiceText
{
    /// <summary>Words for the cases themselves («موارد»، «درخواست‌های …»), which the name of the information may stand beside.</summary>
    private static readonly HashSet<string> Cases = Lexicon.Set("مورد موارد حالت حالتهای نوع درخواست درخواستهای درخواستها پرونده پرونده‌های پروندهها پروندههای ها های مشتری مشتریان مشتریهای متقاضیان افراد کسانی ان این وقتی");

    private readonly ProcessText _text;
    private readonly ActorReader _who;
    private readonly List<(string Label, string Option, string[] Words)> _choices;

    /// <summary>A case: where it begins, what it is about, where what is done in it begins.</summary>
    private sealed record Case(int From, string Label, List<string> Options, int Rest, bool Named, bool Object);

    private ChoiceText(string text, IReadOnlyList<(string Kind, string Name)> names, List<(string Label, string Option, string[] Words)> choices)
    {
        _text = new ProcessText(text);
        _who = new ActorReader(_text, names) { Opening = false };
        _choices = [.. choices.Where(c => c.Words.Length > 0).OrderByDescending(c => c.Words.Length)];
    }

    /// <summary>The text with its cases written out; null when it has none.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var choices = WaysText.ChoicesOf(text, names);
        return choices.Count < 2 ? null : new ChoiceText(text, names, choices).Written();
    }

    private string W(int i) => _text.Word(i);

    private string? Written()
    {
        // every place a case may begin: a sentence, or after «و» and a comma in it
        var found = new List<(int Sentence, int To, List<Case> Cases)>();
        for (var i = 0; i < _text.Tokens.Count;)
        {
            var to = i + 1;
            while (to < _text.Tokens.Count && _text.SentenceOf(to) == _text.SentenceOf(i)) to++;
            var cases = new List<Case>();
            // «بسته به نوع خرابی کار به آدم متفاوتی می‌رسد: سخت‌افزاری به تکنسین، …»: the cases begin after it
            var first = Past(Told(i, to), to);
            if (_text.PartOf(i) == 0)
                for (var k = first; k < to; k++)
                {
                    if (k > i && k != first && !(W(k - 1) is "و" or "ولی" or "اما" || _text.Tokens[k].Comma) || _text.Tokens[k].InParens) continue;
                    if (At(k, to) is not { } one || one.Rest >= to) continue;
                    // (the first of a sentence begins it; «اگر … باشد» over it says when already)
                    if (cases.Count == 0 && k != first) break;
                    cases.Add(one);
                    k = one.Rest - 1;
                }
            if (cases.Count > 0) found.Add((i, to, cases));
            i = to;
        }
        var all = found.SelectMany(f => f.Cases).ToList();
        var made = new StringBuilder();
        var done = 0;
        string? verb = null, doer = null;
        foreach (var (from, to, cases) in found)
        {
            // («بالا را مسئول تدارکات ظرف یک روز، متوسط را ظرف سه روز و پایین را ظرف یک هفته انجام می‌دهد»: the verb is said once, at the end)
            if (cases.Count > 1 && !Acts(cases[0].Rest, cases[1].From) && Enumerable.Range(cases[^1].Rest, to - cases[^1].Rest).LastOrDefault(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens, -1) is > 0 and var ends)
            {
                var noun = ends - 1;
                while (noun > cases[^1].Rest && Lexicon.Continuous.Contains(W(noun))) noun--;
                verb = noun > cases[^1].Rest && (Lexicon.Approve.Contains(W(noun)) || Lexicon.Work.Contains(W(noun)) || W(noun) is "انجام" or "رسیدگی") ? _text.Raw(noun, ends) : null;
            }
            var sent = Sent(cases, to);
            var said = new StringBuilder();
            var fits = !Enumerable.Range(from + 1, to - from - 1).Any(i => _text.Tokens[i].Before.AsSpan().IndexOfAny("→←=>") >= 0);
            foreach (var (c, n) in cases.Select((c, n) => (c, n)))
            {
                var end = n + 1 < cases.Count ? cases[n + 1].From : to;
                while (end > c.Rest && W(end - 1) is "و" or "ولی" or "اما") end--;
                var others = all.Any(x => x != c && x.Label == c.Label && !x.Options.Any(c.Options.Contains));
                var rest = sent is { } all0 ? $"{_text.Raw(c.Rest + (all0.Does ? 1 : 0), Receiver(c.Rest, end)!.Value - 1)} {all0.What}" : Rest(c, end, ref verb, ref doer);
                if (rest is null || !c.Named && !others || c.Options.Count == Of(c.Label)) { fits = false; break; }
                if (said.Length > 0) said.Append(' ');
                said.Append($"اگر {c.Label} {string.Join(" یا ", c.Options)} باشد، {rest}.");
            }
            if (!fits) continue;
            var start = _text.Tokens[from].Start;
            // («سپس برای …»: what it comes after)
            var opens = Told(from, to);
            var lead = cases[0].From > opens ? _text.Raw(opens, cases[0].From - 1) + " " : "";
            made.Append(_text.Source.AsSpan(done, start - done)).Append(lead).Append(said);
            done = _text.Tokens[to - 1].End;
            while (done < _text.Source.Length && _text.Source[done] is '.' or '؛' or '،') done++;
        }
        return made.Length == 0 ? null : made.Append(_text.Source.AsSpan(done)).ToString().Trim();
    }

    /// <summary>Past «بسته به نوع خرابی کار به آدم متفاوتی می‌رسد:», which only says that it depends on the information the cases are of.</summary>
    private int Told(int i, int to) => Enumerable.Range(i + 1, Math.Max(0, to - i - 1)).LastOrDefault(j => _text.Tokens[j].Colon && !_text.Tokens[j].InParens, -1) is > 0 and var colon && colon - i <= 16
        && Enumerable.Range(i, colon - i).Any(j => W(j) is "بسته" or "اساس" or "براساس" or "حسب" or "برحسب" or "توجه" or "مبنای" or "طبق" or "مطابق") ? colon : i;

    /// <summary>
    /// «درخواست‌های فنی به مدیر فناوری اطلاعات، مالی به مدیر مالی و اداری به مدیر منابع انسانی ارجاع می‌شود تا نظر بدهند»: each case is sent to somebody, and what
    /// is said once after the last is of every one of them — that they are sent, or what they do then —; null when the cases are told otherwise.
    /// </summary>
    private (string What, bool Does)? Sent(List<Case> cases, int to)
    {
        if (cases.Count < 2) return null;
        foreach (var (c, n) in cases.Take(cases.Count - 1).Select((c, n) => (c, n)))
        {
            var end = cases[n + 1].From;
            while (end > c.Rest && W(end - 1) is "و" or "ولی" or "اما") end--;
            if (Receiver(c.Rest, end) != end) return null;
        }
        if (Receiver(cases[^1].Rest, to) is not { } last) return null;
        if (last >= to) return ("ارجاع می‌شود", false);
        var verb = Enumerable.Range(last, to - last).FirstOrDefault(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens && !(i + 1 < to && Lexicon.Finite.Contains(W(i + 1)) && _text.Tokens[i + 1].Before.Length == 0), -1);
        return verb > 0 && verb - last <= 4 && Enumerable.Range(last, verb - last + 1).Any(i => Lexicon.Route.Contains(W(i)) || Lexicon.Goes.Contains(W(i)) || W(i) is "رود" or "برود" or "میرود" or "رسد" or "میرسد" or "برسد")
            // («… ارجاع می‌شود تا نظر بدهند»)
            ? verb + 2 < to && W(verb + 1) is "تا" or "که" && !_text.Tokens[verb + 2].Number ? (_text.Raw(verb + 2, to - 1).Trim(' ', '،', '.'), true) : (_text.Raw(last, to - 1).Trim(' ', '،', '.'), false) : null;
    }

    /// <summary>Where «به مدیر مالی» ends that begins at this word; null when it names nobody.</summary>
    private int? Receiver(int from, int to) => from + 1 < to && W(from) is "به" or "برای" or "نزد" or "پیش" && _who.NameAt(new Clause { At = [.. Enumerable.Range(from + 1, to - from - 1)] }, 0) is { } who && who.From == from + 1 ? who.To + 1 : null;

    private int Of(string label) => _choices.Count(c => c.Label == label);

    private bool Acts(int from, int to) => Enumerable.Range(from, Math.Max(0, to - from)).Any(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens);

    /// <summary>These words say within how long.</summary>
    private bool Within(int from, int to) => _text.Durations.Any(d => d.From >= from && d.To < to);

    /// <summary>Past what only opens a sentence.</summary>
    private int Past(int i, int to)
    {
        while (i < to && _text.Starts(i, Lexicon.Leads, to) is > 0 and var n && W(i) is not ("برای" or "در")) i += n;
        return i;
    }

    /// <summary>A case that begins at this word.</summary>
    private Case? At(int i, int to)
    {
        var p = i;
        var named = false;
        if (W(p) == "برای") { p++; named = true; }
        else if (W(p) == "در" && W(p + 1) is "مورد" or "خصوص" or "حالت" or "صورت") { p += 2; named = true; }
        for (var q = p; q < Math.Min(to, p + 5); q++)
        {
            foreach (var (label, option, words) in _choices)
            {
                if (!Is(q, to, words)) continue;
                var of = ComposerText.Words(label).Select(Lexicon.Read).ToList();
                // («پیشنهادهای فنی …»: the cases by their own name)
                if (Enumerable.Range(p, q - p).Any(k => !Cases.Contains(W(k)) && !of.Any(w => ProcessText.SameWord(w, W(k))) && !Things(k, q))) continue;
                var options = new List<string> { option };
                var next = Many(q + words.Length);
                // «A و B»، «A، B یا C»، «رتبه A و رتبه B»
                while (next < to && (W(next) is "و" or "یا" || _text.Tokens[next].Comma))
                {
                    var k = W(next) is "و" or "یا" ? next + 1 : next;
                    while (k < to && of.Any(w => ProcessText.SameWord(w, W(k)))) k++;
                    if (_choices.Where(c => c.Label == label && Is(k, to, c.Words)).Select(c => ((string Option, string[] Words)?)(c.Option, c.Words)).FirstOrDefault() is not { } more || options.Contains(more.Option)) break;
                    options.Add(more.Option);
                    next = Many(k + more.Words.Length);
                }
                var about = Enumerable.Range(p, q - p).Any(k => of.Any(w => ProcessText.SameWord(w, W(k))));
                var ra = next < to && W(next) is "را" or "رو";
                // («کارت اعتباری برای مشتری صادر می‌شود»: said of the thing, nobody is told what to do with that case)
                if (!named && !about && !ra && !(next < to && W(next) is "باید" or "به" or "رد" || next < to && _who.NameAt(new Clause { At = [.. Enumerable.Range(next, Math.Min(to, next + 12) - next)] }, 0) is not null)) continue;
                return new Case(i, label, options, ra ? next + 1 : next, named || about, ra);
            }
            if (!Cases.Contains(W(q)) && !Things(q, q + 1) && !Things(q, q + 2) && !_choices.Any(c => ComposerText.Words(c.Label).Select(Lexicon.Read).Any(w => ProcessText.SameWord(w, W(q))))) break;
        }
        return null;

        // («پیشنهادهای |», «خرابی‌های |»: things in the plural right before the choice, nobody)
        bool Things(int k, int before) => (k + 1 == before && Lexicon.Plural(W(k)) && W(k).EndsWith("های", StringComparison.Ordinal) || k + 2 == before && W(k + 1) == "های" && _text.Joined(k + 1) || k + 1 == before && W(k) == "های" && _text.Joined(k)) && !Lexicon.People(W(k == before - 1 && W(k) == "های" ? k - 1 : k)) && !_text.Tokens[k].InParens;
        // («خوش‌حساب‌ها را …»)
        int Many(int k) => k < to && W(k) is "ها" or "های" or "هایی" && _text.Joined(k) ? k + 1 : k;
        bool Is(int at, int end, string[] words) => at + words.Length <= end && Enumerable.Range(0, words.Length).All(k => !_text.Tokens[at + k].InParens && ProcessText.SameWord(W(at + k), words[k]));
    }

    /// <summary>What is done in a case, as a clause of its own: with its verb, or the one said for the case before; null when it says nothing to do.</summary>
    private string? Rest(Case c, int end, ref string? verb, ref string? doer)
    {
        var from = c.Rest;
        while (from < end && W(from) is "،" or "هم" or "نیز") from++;
        // («خریدهای خدمت و خریدهای فوری را …»: two cases of one work, each by other information)
        if (from >= end || W(from) is "و" or "یا") return null;
        var words = Enumerable.Range(from, end - from).Select(W).ToList();
        // «رتبه D رد می‌شود»، «… پذیرفته نمی‌شود»
        if (words[0] is "رد" && words.Count <= 3 || words.Count <= 4 && words.Any(w => w is "پذیرفته" or "قبول" or "مجاز") && words.Any(w => w is "نمی" or "نمیشود" or "نیست" or "نشود" or "نمیشه")) return "پرونده بسته می‌شود";
        if (words[0] is "بودن" or "باشد" or "است" or "بود" or "باشه" or "نباشد" or "نبود" or "شود" or "شد") return null;
        var acts = Enumerable.Range(from, end - from).LastOrDefault(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens, -1);
        if (acts >= 0)
        {
            // (what a gapped case after it leaves out: «تأیید می‌کند»)
            var noun = acts - 1;
            while (noun > from && Lexicon.Continuous.Contains(W(noun))) noun--;
            verb = noun > from && (Lexicon.Approve.Contains(W(noun)) || Lexicon.Work.Contains(W(noun)) || Lexicon.Route.Contains(W(noun)) && Receiver(from, end) == noun) ? _text.Raw(noun, acts) : null;
            var own = _who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0);
            var by = own is null && doer is not null && Within(from, end) ? doer + " " : "";
            if (own is not null) doer = _text.Raw(own.From, own.To);
            return by + _text.Raw(from, end - 1).Trim(' ', '،', '.');
        }
        // («… | مسئول تدارکات ظرف یک روز، … | ظرف سه روز»: by whom, then only within how long)
        if (verb is not null && Within(from, end))
        {
            if (_who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0) is { } does) doer = _text.Raw(does.From, does.To);
            else if (doer is not null) return $"{doer} {_text.Raw(from, end - 1).Trim(' ', '،', '.')} {verb}";
            else return null;
            return $"{_text.Raw(from, end - 1).Trim(' ', '،', '.')} {verb}";
        }
        // «درخواست فنی به … ارجاع می‌شود، | درخواست مالی به مدیر مالی»
        if (verb is not null && Receiver(from, end) == end) return $"{_text.Raw(from, end - 1).Trim(' ', '،', '.')} {verb}";
        // «… و برای سپرده و ضامن رئیس شعبه»
        return verb is not null && _who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0) is { } who && who.To == end - 1 ? _text.Raw(from, end - 1).Trim(' ', '،', '.') + " " + verb : null;
    }
}
