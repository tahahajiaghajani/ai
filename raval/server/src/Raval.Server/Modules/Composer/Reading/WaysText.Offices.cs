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
