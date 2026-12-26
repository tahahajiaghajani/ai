using System.Text;

namespace Raval.Modules.Composer.Reading;

// Offices the directory has no name for, said by one word in a list of those who do something or are told.
internal sealed partial class WaysText
{
    /// <summary>
    /// «امور مالی، انبار و فناوری اطلاعات تسویه را تأیید می‌کنند»: an office said by its one word among others who do something or are told is written
    /// out as one («واحد انبار»): alone it reads as what is worked on, and nobody would do its part.
    /// </summary>
    private string? Listed()
    {
        var at = new List<int>();
        for (var i = 0; i < Count;)
        {
            if (Item(i) is not { } first || !(Begins(i) || Word(i - 1) is "توسط" or "به" or "سوی" or "طرف" or "نزد" or "پیش" or "از" or "را" or "رو" or "همزمان" or "زمان" || !first.Office && Pause(i))) { i++; continue; }
            // («پیش از پرداخت، سارا کریمی …»: when, not whose)
            if (Word(i - 1) == "از" && Word(i - 2) is "پیش" or "پس" or "بعد" or "قبل" or "غیر" or "بیش" or "بیشتر" or "کمتر") { i++; continue; }
            var given = i > 0 && !Opens(i) && Word(i - 1) is "توسط" or "به" or "سوی" or "طرف" or "نزد" or "پیش" or "از";
            var (offices, others, count, to) = (new List<int>(), 0, 0, i);
            for (var next = i; next < SentenceEnd(i) && Item(next) is { } item;)
            {
                if (item.Office) offices.Add(next); else others++;
                (count, to) = (count + 1, item.To);
                if (to >= SentenceEnd(i)) break;
                if (Word(to) == "و") next = to + 1; else if (Pause(to)) next = to; else break;
            }
            // (what «را» follows is worked on; a list of those who do it has a verb of several; «… به مدیر مالی و اداری به مدیر منابع انسانی»: those are sent there)
            if (offices.Count > 0 && count > 1 && (others > 0 || offices.Count > 1) && (to >= SentenceEnd(i) || Word(to) is not ("را" or "رو") && !(given && Word(to) == "به")) && (given || Enumerable.Range(to, SentenceEnd(i) - to).Any(x => Several(Word(x))))) at.AddRange(offices);
            i = Math.Max(i + 1, to);
        }
        if (at.Count == 0) return null;
        var sb = new StringBuilder();
        var done = 0;
        foreach (var i in at)
        {
            sb.Append(_text.Source.AsSpan(done, _text.Tokens[i].Start - done)).Append("واحد ");
            done = _text.Tokens[i].Start;
        }
        return sb.Append(_text.Source.AsSpan(done)).ToString();

        static bool Several(string w) => w.Length > 3 && w.EndsWith("ند", StringComparison.Ordinal) && w is not ("چند" or "هرچند" or "مانند" or "روند" or "سند") || w is "کنن" or "میکنن" or "بکنن" or "بدن" or "میدن" or "ببینن" or "میبینن";
    }

    /// <summary>
    /// «هم‌زمان انبار (اموال تحویلی)، فناوری اطلاعات (دسترسی‌ها) و حراست (کارت پرسنلی) تأیید می‌کنند»: each of them, and what it looks at, said whole («انبار اموال
    /// تحویلی را تأیید می‌کند و …»).
    /// </summary>
    private string? Each()
    {
        for (var i = 0; i < Count; i++)
        {
            if (!(Begins(i) || Opens(i) || Pause(i) || Word(i - 1) is "همزمان" or "زمان") || Item(i) is null) continue;
            var each = new List<(string Who, string What)>();
            var end = SentenceEnd(i);
            var next = i;
            while (next < end && Item(next) is { } item && item.To < end && _text.Tokens[item.To].Opens)
            {
                var to = item.To;
                while (to < end && _text.Tokens[to].InParens && (to == item.To || !_text.Tokens[to].Opens)) to++;
                // (a name, how long it may take, an amount: no thing that is looked at)
                if (Someone(item.To) is not null || Enumerable.Range(item.To, to - item.To).Any(x => _text.Tokens[x].Number || Word(x) is "ظرف" or "حداکثر" or "تا" or "روز" or "ساعت" or "اگر" or "یا" or "توسط")) break;
                each.Add((_text.Raw(next, item.To - 1), _text.Raw(item.To, to - 1)));
                next = to < end && Word(to) == "و" ? to + 1 : to;
            }
            if (each.Count < 2 || next >= end) { i = Math.Max(i, next - 1); continue; }
            // («… هم‌زمان تأیید می‌کنند»)
            var verb = next;
            var together = Enumerable.Range(Math.Max(0, i - 3), Math.Min(3, i)).Any(x => _text.SentenceOf(x) == _text.SentenceOf(i) && _text.Starts(x, Lexicon.Together) > 0);
            while (verb < end && (_text.Starts(verb, Lexicon.Together) is > 0 and var n || Word(verb) is "به" or "بصورت" or "صورت" or "طور" or "باید" or "هم" && (n = 1) > 0)) { together |= _text.Starts(verb, Lexicon.Together) > 0; verb += n; }
            if (verb >= end || !(Lexicon.Approve.Contains(Word(verb)) || Lexicon.Review.Contains(Word(verb)) || Word(verb) is "تحویل" or "تسویه" or "امضا") || !Enumerable.Range(verb + 1, Math.Min(3, end - verb - 1)).Any(x => Word(x) is "کنند" or "میکنند" or "بکنند" or "نمایند" or "کنن" or "میکنن" or "دهند" or "میدهند" or "گیرند" or "میگیرند")) { i = next - 1; continue; }
            var work = _text.Raw(verb, verb);
            var lead = together && !Enumerable.Range(Math.Max(0, i - 3), Math.Min(3, i)).Any(x => _text.SentenceOf(x) == _text.SentenceOf(i) && _text.Starts(x, Lexicon.Together) > 0) ? "هم‌زمان " : "";
            var does = Word(verb) == "تحویل" ? "می‌گیرد" : "می‌کند";
            var last = Enumerable.Range(verb, Math.Min(4, end - verb)).Last(x => x < end && (x == verb || Word(x) is "می" or "کنند" or "میکنند" or "بکنند" or "نمایند" or "کنن" or "میکنن" or "دهند" or "میدهند" or "گیرند" or "میگیرند"));
            return _text.Source[.._text.Tokens[i].Start] + lead + string.Join(" و ", each.Select(x => $"{x.Who} {x.What} را {work} {does}")) + _text.Source[_text.Tokens[last].End..];
        }
        return null;
    }

    /// <summary>«واحد کیفیت به کیفیت کالا، واحد انبار به تحویل به‌موقع و واحد مالی به شرایط پرداخت از ۱ تا ۵ امتیاز می‌دهند»: each of them marks their own, at once.</summary>
    private string? EachMarks()
    {
        for (var i = 0; i < Count; i++)
        {
            if (!(Begins(i) || Opens(i) || Pause(i) || Word(i - 1) is "سپس" or "بعد" or "همزمان" or "زمان") || Item(i) is not { } first || Word(first.To) != "به") continue;
            var each = new List<(string Who, string What)>();
            var (next, end) = (i, SentenceEnd(i));
            while (next < end && Item(next) is { } item && item.To + 1 < end && Word(item.To) == "به")
            {
                var (from, to) = (item.To + 1, item.To + 1);
                while (to < end && !(to > from && Pause(to)) && !(Word(to) == "و" && Item(to + 1) is { } more && Word(more.To) == "به") && !(Word(to) is "از" or "بین" && to + 1 < end && _text.Tokens[to + 1].Number) && Word(to) is not ("امتیاز" or "نمره")) to++;
                if (to == from || to - from > 6 || to >= end) break;
                each.Add((_text.Raw(next, item.To - 1), _text.Raw(from, to - 1)));
                next = Word(to) == "و" ? to + 1 : to;
                if (Word(to) is "از" or "بین" or "امتیاز" or "نمره") break;
            }
            if (each.Count < 2) continue;
            // «از ۱ تا ۵ امتیاز می‌دهند»، «امتیاز ۱ تا ۵ می‌دهند»، «نمره می‌دهند»
            var mark = Enumerable.Range(next, Math.Max(0, Math.Min(end - next, 7))).FirstOrDefault(x => Word(x) is "امتیاز" or "نمره", -1);
            var verb = mark < 0 ? -1 : Enumerable.Range(mark + 1, Math.Max(0, Math.Min(end - mark - 1, 7))).FirstOrDefault(x => Word(x) is "دهند" or "میدهند" or "بدهند" or "دهد" or "میدهد" or "بدهد" or "میدن" or "بدن", -1);
            if (verb < 0) continue;
            var numbers = Enumerable.Range(next, verb - next).Where(x => _text.Tokens[x].Number).ToList();
            var limits = numbers is [var low, var high] ? $" ({_text.Raw(low, low)} تا {_text.Raw(high, high)})" : "";
            if (numbers.Count is not (0 or 2)) continue;
            return _text.Source[.._text.Tokens[i].Start] + "هم‌زمان " + string.Join(" و ", each.Select(x => $"{x.Who} {_text.Raw(mark, mark)} {x.What}{limits} را ثبت می‌کند")) + _text.Source[_text.Tokens[verb].End..];
        }
        return null;
    }

    /// <summary>One of a list: somebody named, or an office by its one word that no title before it owns.</summary>
    private (int To, bool Office)? Item(int i)
    {
        if (i >= Count || _text.Tokens[i].InParens || _text.Tokens[i].Quoted) return null;
        var n = _text.Starts(i, Lexicon.Offices, SentenceEnd(i));
        // («آموزش»، «خرید» are work too: only where the list goes on after them)
        if (n == 0 && _text.Starts(i, Lexicon.OfficeWords, SentenceEnd(i)) is > 0 and var work && i + work < SentenceEnd(i) && (Pause(i + work) || Word(i + work) == "و")) n = work;
        // («تدارکات» where the organisation has «اداره پشتیبانی و تدارکات»: it is known by that word)
        if (n > 0 && !Lexicon.Jobs.Contains(Word(i)) && !(Someone(i) is { } whole && whole > i + n) && Named(i, i + n) is not { Guess: false }) return (i + n, true);
        return Someone(i) is { } to ? (to, false) : null;
    }
}
