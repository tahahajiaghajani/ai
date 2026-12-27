using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Times that are a day the case knows (docs/spec/COMPOSER.md §2.1): «تا تاریخ بازگشت»، «سه روز قبل از تاریخ سفر»، «در تاریخ شروع دسترسی را باز می‌کند». Every pass of
/// the reading knows how long somebody has («تا ۳ روز»، «۳ روز بعد»); so each such time is written as a length nobody says («۸۷۰۱ روز»), read as any other, and in the plan
/// it is the day it stands for (<see cref="PlanMoment"/>) and in every word the person sees what they wrote. Only a day the text says is entered counts: «تا تاریخ
/// بازگشت» where «تاریخ بازگشت» stands among what somebody writes down.
/// </summary>
internal sealed partial class Moments
{
    /// <summary>The first of the lengths nobody says, in days.</summary>
    private const int First = 8701;
    private const int Most = 60;

    /// <param name="Number">Its digits, as they stand in the text that is read.</param>
    /// <param name="Then">What it is without what opens it («تاریخ بازگشت»، «سه روز قبل از تاریخ سفر»).</param>
    /// <param name="Whole">What the person wrote («در تاریخ شروع»).</param>
    /// <param name="Until">It was said as by when: a case that waits for it waits till that day is over.</param>
    private sealed record One(string Number, string Iso, PlanMoment Moment, string Then, string Whole, bool Until)
    {
        /// <summary>The moment a wait ends («اگر تا تاریخ سررسید پرداخت نشد»: the day after it).</summary>
        public PlanMoment Over => !Until || LabelTypes.Of(Moment.Label) is "datetime" or "time" ? Moment
            : Moment.Shift is null ? Moment with { Shift = "P1D", Before = false }
            : IsoDuration.TryParse(Moment.Shift, out var by) && by is { Years: 0, Months: 0, Hours: 0, Minutes: 0, Seconds: 0 } && (Moment.Before ? 1 - by.Weeks * 7 - by.Days : by.Weeks * 7 + by.Days + 1) is var days
                ? Moment with { Shift = days == 0 ? null : $"P{Math.Abs(days)}D", Before = days < 0 } : Moment;
    }

    private readonly List<One> _all = [];
    private int _next = First;

    /// <summary>What a day is called by its first word; «تاریخ و ساعت جلسه» is one name.</summary>
    private static readonly HashSet<string> Heads = Lexicon.Set("تاریخ زمان موعد سررسید مهلت روز");
    /// <summary>Words that end such a name.</summary>
    private static readonly HashSet<string> Ends = Lexicon.Set("و را رو به در که از تا با برای باید نباید بایستی یا هم نیز است هست باشد باشه دارد دارند شامل طبق بر بعد قبل پس پیش مانده توسط لازم اجباری الزامی اختیاری ثبت وارد درج");
    /// <summary>What a day may be named by, that is also said of any work or time: «تا پایان کار» is not «تاریخ پایان».</summary>
    internal static readonly HashSet<string> Vague = Lexicon.Set("پایان شروع اغاز انجام ثبت درخواست تحویل خرید تایید صدور ارسال پرداخت بررسی انتها ابتدا امروز فردا دریافت مراجعه پاسخ تکمیل تهیه");

    /// <summary>Verbs a day may be called by («تاریخ رفت»، «ساعت برگشت»).</summary>
    private static readonly HashSet<string> Goings = Lexicon.Set("رفت برگشت بازگشت آمد پرداخت خرید فروش گذشت");

    [GeneratedRegex(@"(?<![\p{L}\u200c])(?:(?:تا|در|سر|همان|همون|مهلت|از)[\s\u200c:]+(?:(?:پایان|آخر|انتهای|روز|خود|همان|همون|همین|آن|اون|این)\s+){0,2}(?:تاریخ|سررسید|موعد|زمان|روز|موقع)|(?:قبل|پیش|بعد|پس|زودتر)\s+از\s|مانده\s+(?:به|تا)\s|تا\s+(?:پایان|آخر|انتهای)\s+(?:همان|همون|همین|ساعت|وقت|روز|امروز)|تا\s+(?:پایان|شروع|آغاز|اتمام|انقضای|برگزاری)\s+\p{L}|(?:همان|همون|همین)\s+روز|(?<![\p{L}\u200c])امروز(?![\p{L}\u200c]))", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Any();

    /// <summary>The text with its days written as lengths of time; the same text where it speaks of none.</summary>
    /// <param name="of">Where the days are entered, when that is another text (the description of a later instruction).</param>
    public string Take(string text, string? of = null)
    {
        if (!Any().IsMatch(text)) return text;
        var t = new ProcessText(text);
        var days = Days(of is null ? t : new ProcessText(of));
        var edits = new List<(int From, int To, string Text)>();
        for (var i = 0; i < t.Tokens.Count && _all.Count < Most; i++)
        {
            // «مرخصی باید حداقل سه روز قبل از تاریخ شروع درخواست شود»: nothing anybody does, but how near that day may be
            if ((i == 0 || t.SentenceOf(i - 1) != t.SentenceOf(i)) && Early(t, i, days) is { } rule)
            {
                edits.Add((i, rule.To, rule.Text));
                i = rule.To;
                continue;
            }
            // «کارمند درخواست را حداقل سه روز قبل از تاریخ شروع ثبت می‌کند: تاریخ شروع، …»: said where the day itself is written down first
            if (of is null && Asked(t, i, days) is { } so)
            {
                var last = so.To;
                while (last + 1 < t.Tokens.Count && t.SentenceOf(last + 1) == t.SentenceOf(i)) last++;
                edits.Add((i, so.To, ""));
                edits.Add((last, last, $"{t.Raw(last, last)}. {so.Text}"));
                i = last;
                continue;
            }
            // (a day that is written down later, or in the same breath, is not known yet: «یک ماه قبل از انقضا نام ساختمان و تاریخ انقضا را ثبت می‌کند»)
            // («با تاریخ سررسید ثبت می‌کند و خزانه‌دار تا تاریخ سررسید پرداخت می‌کند»: somebody wrote it down before, in the same sentence)
            if (At(t, i, of is null ? [.. days.Where(d => d.At < i && (t.SentenceOf(d.At) < t.SentenceOf(i) || Written(t, d.At, i)))] : days) is { } found)
            {
                var number = Number(text);
                var one = new One(PersianText.ToPersianDigits(number), $"P{number}D", found.Moment, t.Raw(found.Then, found.To), t.Raw(found.From, found.To), found.Until);
                _all.Add(one);
                edits.Add((found.From, found.To, $"{(found.Until ? "تا " : "")}{one.Number} روز{(found.Until || found.Bare ? "" : " بعد")}"));
                i = found.To;
            }
        }
        if (edits.Count == 0) return text;
        var sb = new StringBuilder();
        var done = 0;
        foreach (var (from, to, said) in edits)
        {
            sb.Append(t.Source.AsSpan(done, t.Tokens[from].Start - done)).Append(said);
            done = t.Tokens[to].End;
        }
        return sb.Append(t.Source.AsSpan(done)).ToString();
    }

    /// <summary>Somebody enters something between two words of one sentence: the verb of it stands there.</summary>
    private static bool Written(ProcessText t, int from, int to)
    {
        for (var k = from + 1; k < to; k++)
            if (Lexicon.Enter.Contains(t.Word(k)) && Enumerable.Range(k + 1, 2).Any(j => j < to && (Lexicon.Finite.Contains(t.Word(j)) || Lexicon.JoinedVerb(t.Word(j))) && (t.Tokens[Math.Min(j + 1, t.Tokens.Count - 1)].Comma || t.Word(j + 1) is "و" or "سپس" or "بعد")) ) return true;
        return false;
    }

    private string Number(string text)
    {
        while (text.Contains(PersianText.ToPersianDigits(_next.ToString(CultureInfo.InvariantCulture)), StringComparison.Ordinal) || text.Contains(_next.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) _next++;
        return _next++.ToString(CultureInfo.InvariantCulture);
    }

    // ================================================================== the days that are entered

    /// <summary>A day the text says is written down: its name as it stands there, and its words with and without the first.</summary>
    private sealed record Day(string Label, string[] Words, string[] Rest, int At);

    private static int HeadLength(ProcessText t, int i, int limit) =>
        !Heads.Contains(t.Word(i)) ? 0 : t.Word(i) == "تاریخ" && i + 2 < limit && t.Word(i + 1) == "و" && t.Word(i + 2) is "ساعت" or "زمان" ? 3 : 1;

    private static List<Day> Days(ProcessText t)
    {
        var found = new List<Day>();
        for (var i = 0; i < t.Tokens.Count; i++)
        {
            var head = HeadLength(t, i, t.Tokens.Count);
            // («ظرف ۲ روز انجام شود»: how long, and no «روز انجام»)
            if (head == 0 || t.Durations.Any(d => i >= d.From && i <= d.To) || i > 0 && t.SentenceOf(i - 1) == t.SentenceOf(i) && !t.Tokens[i].Comma && !t.Tokens[i].Colon && !t.Tokens[i].Opens
                && t.Word(i - 1) is "تا" or "در" or "سر" or "از" or "همان" or "به" or "پایان" or "اخر" or "روز" or "خود" or "رسیدن" or "گذشتن" or "گذشت") continue;
            var to = i + head;
            while (to < t.Tokens.Count && to - i < head + 4 && t.SentenceOf(to) == t.SentenceOf(i) && !t.Tokens[to].Comma && !t.Tokens[to].Colon && !t.Tokens[to].Opens && t.Tokens[to].InParens == t.Tokens[i].InParens && !t.Tokens[to].Number && !t.Tokens[to].Line
                   // («تاریخ رفت»، «تاریخ برگشت»: a day called by a verb that is also a noun)
                   && !Ends.Contains(t.Word(to)) && (!Lexicon.Finite.Contains(t.Word(to)) || to == i + head && t.Word(i) is "تاریخ" or "ساعت" or "زمان" && Goings.Contains(t.Word(to))) && !Lexicon.Continuous.Contains(t.Word(to)) && !Lexicon.JoinedVerb(t.Word(to))) to++;
            // («تاریخ شروع به کار»)
            if (to > i + head && t.Word(to - 1) is "شروع" or "اغاز" && to + 1 < t.Tokens.Count && t.Word(to) == "به" && t.Word(to + 1) == "کار" && t.SentenceOf(to + 1) == t.SentenceOf(i)) to += 2;
            if (to == i + head && t.Word(i) is not ("سررسید" or "تاریخ")) continue;
            // (what is said of it is no part of a name: «مهلت تأیید دو روز است»)
            if (t.Word(i) == "مهلت" && (to >= t.Tokens.Count || t.Durations.Any(d => d.From >= to && d.From - to < 6 && t.SentenceOf(d.From) == t.SentenceOf(i)))) continue;
            var words = Enumerable.Range(i, to - i).Select(t.Word).ToArray();
            // («سررسید» alone is its own name; in «تاریخ سررسید» it is no other)
            if (!found.Any(d => d.Words.SequenceEqual(words))) found.Add(new Day(t.Raw(i, to - 1), words, words.Length == 1 ? words : words[head..], i));
            i = to - 1;
        }
        return [.. found.OrderByDescending(d => d.Rest.Length)];
    }

    /// <summary>The day the words from here on name, and its last word.</summary>
    /// <param name="plain">It must be called by its name («تاریخ تحویل»); else what it is the day of will do («سفر» for «تاریخ سفر»).</param>
    /// <param name="until">By then: what it is the day of will do where it is said whole. («بعد از رفع مسدودی» is after that work, whatever day was written down.)</param>
    private static (Day Day, int To)? Match(ProcessText t, int i, List<Day> days, bool plain, bool until = false)
    {
        if (i >= t.Tokens.Count) return null;
        var end = i;
        while (end < t.Tokens.Count && t.SentenceOf(end) == t.SentenceOf(i) && end - i < 9) end++;
        var head = HeadLength(t, i, end);
        bool Same(string[] words, int at) => at + words.Length <= end && Enumerable.Range(0, words.Length).All(k => ProcessText.SameWord(t.Word(at + k), words[k]) && (k == 0 || !t.Tokens[at + k].Comma));
        foreach (var d in days) if (Same(d.Words, i)) return (d, i + d.Words.Length - 1);
        // («موعد تحویل» of «تاریخ تحویل»، «زمان جلسه» of «تاریخ و ساعت جلسه»)
        if (head > 0 && t.Word(i) != "روز" && t.Word(i) != "سررسید") foreach (var d in days.Where(d => d.Rest.Length > 0 && d.Words.Length > 1 || d.Words is ["سررسید"])) if (Same(d.Rest, i + head)) return (d, i + head + d.Rest.Length - 1);
        // («تا شروع مرخصی» of «تاریخ شروع مرخصی»، «تا پایان مأموریت»)
        if (until) foreach (var d in days.Where(d => d.Rest.Length > 1 && d.Words.Length > d.Rest.Length)) if (Same(d.Rest, i)) return (d, i + d.Rest.Length - 1);
        if (plain && t.Word(i) != "سررسید") return null;
        foreach (var d in days.Where(d => d.Words.Length > 1)) if (Same(d.Rest, i) && !(plain && d.Rest.Length == 1 && Vague.Contains(d.Rest[0]))) return (d, i + d.Rest.Length - 1);
        return null;
    }

    /// <summary>Words that go on naming the day («سه روز قبل از شروع | دوره | به کارمند ایمیل برود» of «تاریخ شروع»): to the next word that opens something else.</summary>
    private static int Rest(ProcessText t, int to)
    {
        var next = to + 1;
        bool Opens(int k) => k >= t.Tokens.Count || t.SentenceOf(k) != t.SentenceOf(to) || t.Tokens[k].Comma || t.Word(k) is "به" or "باید" or "از" or "در" or "با" or "برای" or "که" or "هم" || Lexicon.Jobs.Contains(t.Word(k)) || Lexicon.Heads.Contains(t.Word(k)) || Lexicon.Outside.Contains(t.Word(k)) || t.Word(k) is "کارمند" or "متقاضی" or "اداره" or "واحد";
        // (what is done is no part of its name: «قبل از تاریخ پایان | تصمیم بگیرد»)
        bool Does(int k) => k < t.Tokens.Count && (Lexicon.Finite.Contains(t.Word(k)) || Lexicon.Continuous.Contains(t.Word(k)) || Lexicon.JoinedVerb(t.Word(k)));
        for (var k = next; k <= next + 2 && !Does(k); k++) if (Opens(k)) return k - 1;
        return to;
    }

    // ================================================================== how early something is asked for

    /// <summary>What is said of asking itself («درخواست»، «ثبت شود»، «داده شده باشد»): with a day, how early that is to be.</summary>
    private static readonly HashSet<string> Asking = Lexicon.Set("درخواست درخواستش درخواستشان درخواستها تقاضا تقاضایش ثبت ارسال ارایه ارائه اعلام فرم داده دهد دهند بدهد بدهند بده بدن کند کنند بکند کنه بکنه کنن شود شوند بشود بشه شده باشد باشند باشه است گردد باید بایستی حتما لازم که را رو خود خودش خودشان این ان هر می انجام برساند فرستاده بفرستد کارمند همکار همکاران کارکنان متقاضی متقاضیان نفر کس قوانین طبق قاعده مرخصی ماموریت سفر رزرو نوبت و هم از");

    /// <summary>
    /// «مرخصی باید حداقل سه روز قبل از تاریخ شروع درخواست شود»، «بین تاریخ درخواست و تاریخ شروع باید حداقل سه روز فاصله باشد»: a sentence that only says how early the day may be, as what is
    /// said of the day itself («تاریخ شروع باید حداقل سه روز بعد از امروز باشد»); its last word with it. Null for a sentence that says anything else.
    /// </summary>
    private static (int To, string Text)? Early(ProcessText t, int from, List<Day> days)
    {
        var to = from;
        while (to + 1 < t.Tokens.Count && t.SentenceOf(to + 1) == t.SentenceOf(from)) to++;
        if (t.Durations.Where(d => d.From >= from && d.To <= to).ToList() is not [var length] || to - from > 24 || InDays(t, length) is not { } time) return null;
        var at = Enumerable.Range(from, to - from + 1).ToList();
        if (!at.Any(i => t.Word(i) is "باید" or "بایستی" or "نباید" or "لازم" or "حتما") || at.Any(i => t.Starts(i, Lexicon.If) > 0)) return null;
        var q = length.From - 1;
        while (q >= from && t.Word(q) is "از" or "کم" or "تا") q--;
        var least = q >= from && t.Word(q) is "حداقل" or "دستکم" or "لااقل" or "دست" or "زودتر" or "کمترین";
        var most = q >= from && t.Word(q) is "حداکثر" or "نهایتا";
        var used = at.Where(i => i >= length.From && i <= length.To || i > q - 1 && i < length.From).ToHashSet();
        Day? day;
        var after = false;
        var k = length.To + 1;
        if (at.Any(i => t.Word(i) == "فاصله"))
        {
            // «فاصلهٔ درخواست تا تاریخ شروع باید حداقل سه روز باشد»
            if (at.Select(i => (At: i, Found: Match(t, i, [.. days.Where(d => d.At < from)], plain: true))).FirstOrDefault(x => x.Found is not null) is not { Found: { } named } where) return null;
            day = named.Day;
            foreach (var i in at.Where(i => i >= where.At && i <= named.To || t.Word(i) is "فاصله" or "بین" or "تا" or "تاریخ" or "زمان" or "روز")) used.Add(i);
            least = !most;
        }
        else
        {
            if (k + 2 > to || t.Word(k + 1) != "از" || t.Word(k) is not ("قبل" or "پیش" or "زودتر" or "بعد" or "پس")) return null;
            after = t.Word(k) is "بعد" or "پس";
            // «تاریخ شروع باید حداقل ۳ روز بعد از تاریخ درخواست باشد»
            if (after && Match(t, from, [.. days.Where(d => d.At < from)], plain: true) is { } its && at.Where(i => i > its.To && !used.Contains(i) && i != k && i != k + 1).ToList() is { Count: >= 3 and <= 6 } left && left.All(i => t.Word(i) is "باید" or "بایستی" or "تاریخ" or "زمان" or "روز" or "درخواست" or "ثبت" or "باشد" or "باشه" or "است" or "ان")
                && left.Any(i => t.Word(i) is "درخواست" or "ثبت")) return (to, $"{its.Day.Label} باید {(most ? "حداکثر" : "حداقل")} {time} بعد از امروز باشد");
            if (Match(t, k + 2, [.. days.Where(d => d.At < from)], plain: false) is not { } named) return null;
            day = named.Day;
            for (var i = k; i <= named.To; i++) used.Add(i);
            // («قبل از شروع سفر»، «قبل از تاریخ شروع مرخصی»)
            foreach (var i in at.Where(i => i > named.To && i <= named.To + 2 && day.Rest.Any(r => ProcessText.SameWord(r, t.Word(i))))) used.Add(i);
        }
        // (what was written down with that day: «گزارش»، «سالن»)
        var written = Enumerable.Range(0, from).Where(i => t.SentenceOf(i) == t.SentenceOf(day.At)).Select(t.Word).ToHashSet(StringComparer.Ordinal);
        if (!at.Where(i => !used.Contains(i)).All(i => Asking.Contains(t.Word(i)) || written.Contains(t.Word(i))) || !(at.Any(i => !used.Contains(i) && t.Word(i) is "درخواست" or "ثبت" or "ارسال" or "ارایه" or "اعلام" or "تقاضا" or "فرم" or "فرستاده") || at.Any(i => t.Word(i) == "فاصله"))) return null;
        // («گزارش باید حداکثر ۵ روز بعد از تاریخ پایان ثبت شود»: no older than that)
        return after ? (to, $"{day.Label} باید حداکثر {time} قبل از امروز باشد") : most ? (to, $"{day.Label} باید حداکثر {time} بعد از امروز باشد") : (to, $"{day.Label} باید حداقل {time} بعد از امروز باشد");
    }

    /// <summary>A length of time as so many days, in words («۴۸ ساعت»: «۲ روز»); null for hours that are no whole days.</summary>
    private static string? InDays(ProcessText t, SaidDuration length) => !length.Iso.Contains('T') ? t.Raw(length.From, length.To)
        : IsoDuration.TryParse(length.Iso, out var by) && by is { Hours: > 0, Minutes: 0, Seconds: 0 } && by.Hours % 24 == 0 ? $"{PersianText.ToPersianDigits((by.Hours / 24).ToString(CultureInfo.InvariantCulture))} روز" : null;

    /// <summary>The same inside the sentence that begins the case: the words of the time («حداقل سه روز قبل از تاریخ شروع»), and what they say of the day.</summary>
    private static (int To, string Text)? Asked(ProcessText t, int i, List<Day> days)
    {
        var from = i;
        while (t.Word(from) is "حداقل" or "دستکم" or "لااقل" or "دست" or "کم" or "حداکثر" or "تا" or "نهایتا") from++;
        // («یک ماه قبل از انقضا … را ثبت می‌کند»: when that is done, and no rule of it)
        if (from == i || t.Durations.FirstOrDefault(d => d.From == from) is not { } length || InDays(t, length) is not { } time || i > 0 && t.Word(i - 1) is "حداقل" or "دستکم" or "لااقل" or "کم" or "حداکثر" or "تا") return null;
        var k = length.To + 1;
        if (k + 1 >= t.Tokens.Count || t.Word(k + 1) != "از" || t.Word(k) is not ("قبل" or "پیش" or "زودتر" or "بعد" or "پس")) return null;
        // (nobody did anything before it: what is written down here begins the case)
        if (Enumerable.Range(0, i).Any(j => t.SentenceOf(j) != t.SentenceOf(i) && (Lexicon.Finite.Contains(t.Word(j)) || Lexicon.Continuous.Contains(t.Word(j)) || Lexicon.JoinedVerb(t.Word(j))))) return null;
        if (Match(t, k + 2, [.. days.Where(d => t.SentenceOf(d.At) == t.SentenceOf(i) && d.At > k + 2)], plain: false) is not { } named) return null;
        var to = named.To;
        // («بعد از پایان مأموریت | ثبت می‌کند»)
        for (var j = to + 1; j <= to + 2 && j < t.Tokens.Count && t.SentenceOf(j) == t.SentenceOf(i); j++)
            if (Lexicon.Enter.Contains(t.Word(j)) || t.Word(j) is "درخواست" or "ثبت" or "ارسال") { to = j - 1; break; }
        var (after, most) = (t.Word(k) is "بعد" or "پس", Enumerable.Range(i, from - i).Any(j => t.Word(j) is "حداکثر" or "تا" or "نهایتا"));
        return (to, $"{named.Day.Label} باید {(after || most ? "حداکثر" : "حداقل")} {time} {(after ? "قبل" : "بعد")} از امروز باشد");
    }

    // ================================================================== the times that name them

    /// <param name="Then">Where it is named without what opens it.</param>
    /// <param name="Until">By when; else what is done waits for it.</param>
    /// <param name="Bare">Only the day itself is written over: the words before it stay («مهلت خرید | تاریخ تحویل | است»).</param>
    private sealed record Found(int From, int Then, int To, PlanMoment Moment, bool Until, bool Bare = false);

    private static Found? At(ProcessText t, int i, List<Day> days)
    {
        var w = t.Word(i);
        bool In(int k) => k >= 0 && k < t.Tokens.Count && t.SentenceOf(k) == t.SentenceOf(i);
        // «اگر تا/در/بعد از تاریخ سررسید پرداخت نشد»: whatever it is that was not done by then
        // «تاریخ تحویل بعد از تاریخ قرارداد بود»، «تاریخ پایان نباید قبل از …»: one day held against another
        bool Held() { for (var k = i - 1; In(k) && i - k < 9 && !Lexicon.Finite.Contains(t.Word(k)) && !t.Tokens[k + 1].Comma; k--) if (HeadLength(t, k, i) > 0 && t.Word(k) is not ("روز" or "زمان" or "مهلت")) return true; return false; }
        bool Asked() { for (var k = i - 1; In(k) && i - k < 9 && !Lexicon.Finite.Contains(t.Word(k)); k--) if (t.Starts(k, Lexicon.If) > 0) return true; return false; }
        // «سه روز قبل از تاریخ سفر»، «یک ماه مانده به سررسید»، «تا ۵ روز بعد از تاریخ تحویل»
        if (t.Durations.FirstOrDefault(d => d.From == i) is { } length)
        {
            var k = length.To + 1;
            var before = In(k + 1) && (t.Word(k) is "قبل" or "پیش" or "زودتر" && t.Word(k + 1) == "از" || t.Word(k) == "مانده" && t.Word(k + 1) is "به" or "تا");
            if (!before && !(In(k + 1) && t.Word(k) is "بعد" or "پس" && t.Word(k + 1) == "از")) return null;
            if (Match(t, k + 2, days, plain: !before) is not { } day || Held()) return null;
            var from = i;
            var limit = false;
            while (In(from - 1) && t.Word(from - 1) is "تا" or "حداکثر" or "حداقل" or "نهایتا" or "لااقل" or "ظرف" or "دستکم" or "طی") { from--; limit = true; }
            var to = Rest(t, day.To);
            return new Found(from, i, to, new PlanMoment(day.Day.Label, length.Iso, before), limit || Asked());
        }
        if (w == "تا" && !Ranges(t, i))
        {
            var k = i + 1;
            // «اگر تا آن تاریخ پس نداد»، «تا آن روز بازدید را انجام می‌دهد»: the day that was spoken of last
            if (In(k + 1) && t.Word(k) is "ان" or "این" or "همان" or "همین" && t.Word(k + 1) is "تاریخ" or "روز" or "موعد" or "زمان" or "موقع" && Match(t, k + 1, days, plain: true) is null && !(t.Word(k) is "همان" or "همین" && t.Word(k + 1) == "روز") && Spoken(t, i, days) is { } last0)
                return new Found(i, k, k + 1, new PlanMoment(last0.Label), true);
            // «تا پایان وقت اداری همان روز»، «تا آخر امروز»: the day it begins
            if (Today(t, k) is { } last) return new Found(i, k, last, new PlanMoment(PlanMoment.Today), true);
            while (In(k) && k - i <= 3 && (t.Word(k) is "پایان" or "اخر" or "انتهای" or "خود" or "همان" or "قبل" || t.Word(k) == "روز" && Heads.Contains(t.Word(k + 1))) && Match(t, k, days, plain: true, until: true) is null) k++;
            return Match(t, k, days, plain: true, until: true) is { } day && !(In(day.To + 1) && t.Word(day.To + 1) is "را" or "رو") ? new Found(i, k, day.To, new PlanMoment(day.Day.Label), true) : null;
        }
        // «باید همان روز بررسی کند. اگر همان روز بررسی نشد …»: the day it is given, unless another day was named there
        if (w is "همان" or "همین" && In(i + 1) && t.Word(i + 1) == "روز" && !Heads.Contains(t.Word(i + 2)) && t.Word(i + 2) is not ("به" or "قبل" or "بعد") && !(In(i - 1) && t.Word(i - 1) is "در" or "تا" or "از" or "به" or "پایان" or "اخر" or "وقت" or "برای")
            && !Enumerable.Range(0, i).Any(k => In(k) && (HeadLength(t, k, i) > 0 && t.Word(k) != "روز" || t.Durations.Any(d => d.From == k)))
            && Enumerable.Range(i + 2, Math.Max(0, Math.Min(t.Tokens.Count, i + 9) - i - 2)).Any(k => In(k) && (Lexicon.Finite.Contains(t.Word(k)) || Lexicon.Continuous.Contains(t.Word(k)) || Lexicon.JoinedVerb(t.Word(k)) || Lexicon.Negative.Contains(t.Word(k)))))
            return new Found(i, i, i + 1, new PlanMoment(PlanMoment.Today), true);
        // «باید همین امروز تأیید کند. اگر امروز تأیید نکرد …»
        if ((w is "همین" && In(i + 1) && t.Word(i + 1) == "امروز" || w == "امروز" && !(In(i - 1) && t.Word(i - 1) is "از" or "تا" or "به" or "همین" or "تاریخ" or "در" or "کار" or "و" or "یا")) && (Asked() || Enumerable.Range(Math.Max(0, i - 7), Math.Min(7, i)).Any(k => In(k) && t.Word(k) is "باید" or "بایستی")))
            return new Found(i, i, w == "همین" ? i + 1 : i, new PlanMoment(PlanMoment.Today), true);
        // «در همان روز تأیید می‌کند»
        if (w is "در" && In(i + 2) && t.Word(i + 1) is "همان" or "همین" && t.Word(i + 2) == "روز" && !Heads.Contains(t.Word(i + 3))) return new Found(i, i + 1, i + 2, new PlanMoment(PlanMoment.Today), true);
        // «در تاریخ شروع دسترسی را باز می‌کند»، «بعد از تاریخ پایان دسترسی را می‌بندد»
        if (w is "در" or "سر" || w is "بعد" or "پس" && t.Word(i + 1) == "از" || w is "با" && t.Word(i + 1) is "رسیدن" or "فرارسیدن")
        {
            if (t.Tokens[i].InParens) return null;
            var past = w is "بعد" or "پس";
            var k = i + (w is "در" or "سر" ? 1 : 2);
            while (In(k) && t.Word(k) is "رسیدن" or "گذشتن" or "گذشت" or "اتمام" or "سپری" or "همان" or "روز" or "خود" && Match(t, k, days, plain: true) is null) k++;
            if (Match(t, k, days, plain: true) is not { } day || Held()) return null;
            var next = day.To + 1;
            // (more of what is written down, or where: «در تاریخ و ساعت …»، «در تاریخ تحویل را …»)
            if (In(next) && t.Word(next) is "را" or "رو" or "و" or "یا" || !Enumerable.Range(next, Math.Max(0, Math.Min(t.Tokens.Count, next + 24) - next)).Any(j => In(j) && (Lexicon.Finite.Contains(t.Word(j)) || Lexicon.Continuous.Contains(t.Word(j)) || Lexicon.JoinedVerb(t.Word(j))))) return null;
            // («باید در تاریخ نیاز پول را برساند»: by then)
            var must = !past && Enumerable.Range(Math.Max(0, i - 6), Math.Min(6, i)).Any(j => In(j) && t.Word(j) is "باید" or "بایستی");
            return new Found(i, past ? i : k, day.To, past ? new PlanMoment(day.Day.Label, "P1D") : new PlanMoment(day.Day.Label), must || Asked());
        }
        // «مهلت خرید همان تاریخ تحویل است»، «مهلت: تاریخ سررسید»
        if (w == "مهلت")
            for (var k = i + 1; In(k) && k - i < 9; k++)
                // («مهلتش تا دو روز قبل از تاریخ شروع است»: so long before it)
                if (t.Durations.FirstOrDefault(d => d.From == k) is { } so && t.Word(so.To + 1) is "قبل" or "پیش" or "بعد" or "پس" or "زودتر" or "مانده") return null;
                else if (Heads.Contains(t.Word(k)) && t.Word(k) is not "روز" and not "مهلت" && Match(t, k, days, plain: true) is { } day && (!In(day.To + 1) || t.Word(day.To + 1) is "است" or "هست" or "باشد" or "باشه" or "میباشد" or "می"))
                    return new Found(In(k - 1) && t.Word(k - 1) is "همان" or "تا" ? k - 1 : k, k, day.To, new PlanMoment(day.Day.Label), false, Bare: true);
        return null;
    }

    /// <summary>The day named last before a word, wherever it stands (among what is entered, or in a time); null where a plain «روز» or a length of time came between.</summary>
    private static Day? Spoken(ProcessText t, int i, List<Day> days)
    {
        for (var k = i - 1; k >= 0 && t.SentenceOf(i) - t.SentenceOf(k) <= 3; k--)
        {
            if (HeadLength(t, k, i) > 0 && Match(t, k, days, plain: true) is { } day && day.To < i) return day.Day;
            // («ده روز صبر می‌کنیم. اگر تا آن روز …»)
            if (t.Durations.Any(d => d.To == k) && !(t.Word(k + 1) is "قبل" or "پیش" or "بعد" or "پس" or "مانده" && t.Word(k + 2) is "از" or "به" or "تا")) return null;
        }
        return null;
    }

    /// <summary>«از تاریخ شروع تا تاریخ پایان»، «فاصله … تا …»: how long, not by when.</summary>
    private static bool Ranges(ProcessText t, int i)
    {
        for (var k = i - 1; k >= 0 && i - k < 9 && t.SentenceOf(k) == t.SentenceOf(i) && !Lexicon.Finite.Contains(t.Word(k)); k--)
            if (t.Word(k) is "فاصله" or "بین" or "مدت" or "بازه" or "دوره" || t.Word(k) == "از" && (Heads.Contains(t.Word(k + 1)) || t.Word(k + 1) is "امروز" or "ابتدا" or "اول" or "شروع" or "ابتدای")) return true;
        return false;
    }

    /// <summary>The end of the day something begins on («پایان ساعت کاری»، «آخر وقت همان روز»، «پایان همان روز»): its last word.</summary>
    private static int? Today(ProcessText t, int k)
    {
        bool In(int j) => j < t.Tokens.Count && t.SentenceOf(j) == t.SentenceOf(k);
        var from = k;
        while (In(k) && t.Word(k) is "پایان" or "اخر" or "انتهای" or "اتمام") k++;
        var ends = k > from;
        if (!In(k)) return null;
        var clock = t.Word(k) is "ساعت" or "ساعات" or "وقت" && In(k + 1) && t.Word(k + 1) is "کاری" or "اداری" or "کار" ? 2 : t.Word(k) is "وقت" && ends ? 1 : 0;
        if (clock > 0 && ends) { k += clock; if (In(k + 1) && t.Word(k) is "همان" or "همین" && t.Word(k + 1) == "روز") k += 2; else if (In(k) && t.Word(k) is "امروز" or "روز") k++; return k - 1; }
        if (In(k + 1) && t.Word(k) is "همان" or "همین" && t.Word(k + 1) == "روز") return In(k + 2) && Heads.Contains(t.Word(k + 2)) ? null : k + 1;
        if (t.Word(k) == "امروز") return k;
        return ends && t.Word(k) == "روز" && !(In(k + 1) && (Heads.Contains(t.Word(k + 1)) || t.Word(k + 1) is "بعد" or "کاری" && In(k + 2) && t.Word(k + 2) is "بعد")) ? In(k + 1) && t.Word(k + 1) is "کاری" or "اداری" ? k + 1 : k : null;
    }

    // ================================================================== back again

    /// <summary>A time of a plan as it is to stand there: the day, where it was written as a length nobody says.</summary>
    public string? Of(string? time, bool wait = false) => time is null ? null : _all.Find(x => x.Iso == time) is { } one ? (wait ? one.Over : one.Moment).ToString() : time;

    /// <summary>It is a day the case knows, not a length of time.</summary>
    public bool Is(string? time) => time is not null && _all.Any(x => x.Iso == time);

    /// <summary>What the person wrote, in words made of the text that was read.</summary>
    public string Words(string text)
    {
        if (_all.Count == 0) return text;
        foreach (var x in _all.Where(x => text.Contains(x.Number, StringComparison.Ordinal)))
            text = text.Replace($"انتظار {x.Number} روز", "انتظار تا " + x.Then, StringComparison.Ordinal).Replace(x.Number + " روز بعد", x.Whole, StringComparison.Ordinal).Replace(x.Number + " روز", x.Then, StringComparison.Ordinal);
        return text;
    }

    /// <summary>A plan made of the text that was read: its times as the days they are, its words as the person's.</summary>
    public void Restore(ComposerPlan plan)
    {
        if (_all.Count == 0) return;
        plan.CaseDue = Of(plan.CaseDue);
        plan.Name = Words(plan.Name);
        foreach (var s in PlanParser.Flatten(plan.Steps))
        {
            (s.Name, s.Due, s.Wait) = (Words(s.Name), Of(s.Due), Of(s.Wait, wait: true));
            if (s.Escalation is { } late) late.After = Of(late.After) ?? "";
            foreach (var r in s.Reminders) r.At = Of(r.At) ?? "";
            if (s.Notice is { Message: { } message }) s.Notice.Message = Words(message);
            foreach (var c in TextEvidence.Conditions([s])) (c.Text, c.Value, c.Field) = (c.Text is null ? null : Words(c.Text), c.Value is null ? null : Words(c.Value), c.Field is null ? null : Words(c.Field));
            for (var i = 0; i < s.Fills.Count; i++) s.Fills[i] = Words(s.Fills[i]);
        }
    }
}
