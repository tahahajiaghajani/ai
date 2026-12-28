using System.Text;
using System.Text.RegularExpressions;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What becomes of each choice of some information, said case by case: «برای رتبه A و B رئیس شعبه تأیید می‌کند. رتبه C باید به کمیته برود. رتبه D رد
/// می‌شود.» after «رتبه اعتباری (A، B، C، D)», «برای ملک اداره حقوقی تأیید می‌کند و برای سپرده و ضامن رئیس شعبه». Each becomes a sentence with its
/// condition, which the rules read («اگر رتبه اعتباری A یا B باشد، …»). A choice alone, without «برای» or the name of the information, is a case only
/// where another choice of it is one too: it may as well be a thing.
/// </summary>
internal sealed partial class ChoiceText
{
    /// <summary>Words for the cases themselves («موارد»، «درخواست‌های …»), which the name of the information may stand beside.</summary>
    private static readonly HashSet<string> Cases = Lexicon.Set("مورد موارد حالت حالتهای نوع درخواست درخواستهای درخواستها پرونده پرونده‌های پروندهها پروندههای ها های مشتری مشتریان مشتریهای متقاضیان افراد کسانی ان این وقتی");

    private readonly ProcessText _text;
    private readonly ActorReader _who;
    private readonly IReadOnlyList<(string Kind, string Name)> _names;
    private readonly List<(string Label, string Option, string[] Words)> _choices;

    /// <summary>A case: where it begins, what it is about, where what is done in it begins. Without a choice it is of all that are left («بقیه را …»).</summary>
    private sealed record Case(int From, string Label, List<string> Options, int Rest, bool Named, bool Object)
    {
        /// <summary>It is written out already («اگر … بود»): read as a case only beside another.</summary>
        public bool Asked { get; init; }
        /// <summary>What is done to it or known of it, said before the kind («صدور | کارت نقدی با متصدی است»، «ارزش ملک | مسکونی را … اعلام می‌کند»).</summary>
        public string? Work { get; init; }
        /// <summary>Who does it, said before the case («مدیر مستقیم | مرخصی استحقاقی را تأیید می‌کند»).</summary>
        public string? By { get; init; }
    }

    private ChoiceText(string text, IReadOnlyList<(string Kind, string Name)> names, List<(string Label, string Option, string[] Words)> choices)
    {
        _text = new ProcessText(text);
        _who = new ActorReader(_text, names) { Opening = false };
        _names = names;
        _choices = [.. choices.Where(c => c.Words.Length > 0).OrderByDescending(c => c.Words.Length)];
    }

    /// <summary>The text with its cases written out; null when it has none.</summary>
    /// <param name="more">Kinds that are choices of nothing on a form (<see cref="Bands"/>).</param>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, IReadOnlyList<(string Label, string Option)>? more = null)
    {
        var choices = WaysText.ChoicesOf(text, names);
        if (more is { Count: > 0 }) choices = [.. more.Select(m => (m.Label, m.Option, ComposerText.Words(m.Option).Select(Lexicon.Read).ToArray())), .. choices];
        if (choices.Count < 2) return null;
        var shared = new ChoiceText(text, names, choices).Shared();
        if (new ChoiceText(shared ?? text, names, choices).SameCentre() is { } centred) shared = centred;
        return new ChoiceText(shared ?? text, names, choices).Written() ?? shared;
    }

    /// <summary>
    /// «بسته به نوع پیشنهاد، کارشناس فنی یا کارشناس اداری یا کارشناس مالی آن را ارزیابی می‌کند»، «بر اساس نوع پیشنهاد به کارشناس فنی، اداری یا مالی ارجاع می‌شود»: whoever is named by a choice does it in that case.
    /// </summary>
    private string? Shared()
    {
        var made = new StringBuilder();
        var done = 0;
        for (var i = 0; i < _text.Tokens.Count;)
        {
            var to = i + 1;
            while (to < _text.Tokens.Count && _text.SentenceOf(to) == _text.SentenceOf(i)) to++;
            if (_text.PartOf(i) == 0 && Each(i, to) is { } said)
            {
                made.Append(_text.Source.AsSpan(done, _text.Tokens[i].Start - done)).Append(said);
                done = _text.Tokens[to - 1].End;
                while (done < _text.Source.Length && _text.Source[done] is '.' or '؛' or '،') done++;
            }
            i = to;
        }
        return made.Length == 0 ? null : made.Append(_text.Source.AsSpan(done)).ToString().Trim();
    }

    private string? Each(int from, int to)
    {
        var p = Past(from, to);
        var lead = p > from ? _text.Raw(from, p - 1) + " " : "";
        if (W(p) == "بسته" && W(p + 1) == "به" || W(p) is "بر" && W(p + 1) is "اساس" or "حسب" or "مبنای" || W(p) == "متناسب" && W(p + 1) == "با") p += 2;
        else if (W(p) == "با" && W(p + 1) == "توجه" && W(p + 2) == "به" || W(p) == "به" && W(p + 1) == "تناسب") p += W(p + 1) == "توجه" ? 3 : 2;
        else if (W(p) is "براساس" or "برحسب" or "حسب") p++;
        else return null;
        var (label, words) = _choices.Select(c => (c.Label, Words: ComposerText.Words(c.Label).Select(Lexicon.Read).ToArray())).DistinctBy(c => c.Label).FirstOrDefault(c => p + c.Words.Length < to && Enumerable.Range(0, c.Words.Length).All(k => ProcessText.SameWord(W(p + k), c.Words[k])));
        if (label is null) return null;
        p += words.Length;
        var toward = W(p) == "به" ? "به " : "";
        if (toward.Length > 0) p++;
        var those = new List<(string Option, string Name)>();
        string? head = null;
        while (p < to)
        {
            if (those.Count > 0) { if (W(p) is "یا" or "و") p++; else if (!_text.Tokens[p].Comma) break; }
            var said = _who.NameAt(new Clause { At = [.. Enumerable.Range(p, to - p)] }, 0);
            var of = _choices.Where(c => c.Label == label).Select(c => (c.Option, c.Words, At: Enumerable.Range(p, said is null ? c.Words.Length : said.To - p + 1).FirstOrDefault(k => k + c.Words.Length <= to && Enumerable.Range(0, c.Words.Length).All(x => ProcessText.SameWord(W(k + x), c.Words[x])), -1))).FirstOrDefault(c => c.At >= p);
            if (of.Option is null || those.Any(t => t.Option == of.Option)) break;
            // («کارشناس فنی، اداری یا مالی»: the first word is of all)
            if (said is not null && of.At > p) { head = _text.Raw(p, of.At - 1); those.Add((of.Option, _text.Raw(said.From, said.To))); p = said.To + 1; }
            else if (head is not null && of.At == p) { those.Add((of.Option, head + " " + _text.Raw(p, p + of.Words.Length - 1))); p += of.Words.Length; }
            else break;
        }
        var rest = p < to ? _text.Raw(p, to - 1).Trim(' ', '،', '.') : "";
        return those.Count < 2 || !Acts(p, to) ? null : lead + string.Join(" ", those.Select(t => $"اگر {label} {t.Option} باشد، {toward}{t.Name} {rest}."));
    }

    private string W(int i) => _text.Word(i);

    /// <summary>«رفع مسدودی هم کار همان مرکز است»: the centre by the name it had before.</summary>
    private string? SameCentre()
    {
        for (var i = 1; i + 1 < _text.Tokens.Count; i++)
            if (W(i) is "همان" or "همین" or "ان" or "این" && W(i + 1) == "مرکز" && Enumerable.Range(0, i).Reverse().Where(k => W(k) == "مرکز").Select(k => _who.NameAt(new Clause { At = [.. Enumerable.Range(k, Math.Min(6, i - k))], HasVerb = true }, 0)).FirstOrDefault(w => w is not null && w.To > w.From) is { } name)
                return _text.Source[.._text.Tokens[i].Start] + _text.Raw(name.From, name.To) + _text.Source[_text.Tokens[i + 1].End..];
        return null;
    }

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
            Case? Next(int k) => At(k, to) ?? Left(k, to, cases.LastOrDefault() ?? (k == first && found.LastOrDefault() is { Cases: [.., var before] } was && was.To == i ? before : null), [.. found.SelectMany(f => f.Cases), .. cases]);
            if (_text.PartOf(i) == 0)
                for (var k = first; k < to; k++)
                {
                    if (k > i && k != first && !(W(k - 1) is "و" or "ولی" or "اما" || _text.Tokens[k].Comma) || _text.Tokens[k].InParens) continue;
                    // («مدیر مستقیم مرخصی استحقاقی را تأیید می‌کند و منابع انسانی دو نوع دیگر را»)
                    var one = Next(k);
                    if (one is null && _who.NameAt(new Clause { At = [.. Enumerable.Range(k, to - k)] }, 0) is { } does && does.To + 2 < to)
                    {
                        // («هیئت‌مدیره | وام مسکن را تأیید می‌کند»: the thing is no part of the name, unless the organisation has somebody of that name)
                        if (does.To > does.From && !_names.Any(x => ComposerText.ContainsWords(x.Name, _text.Raw(does.From, does.To))) && At(does.To, to) is { Object: true, Named: true, Asked: false } its) one = its with { From = k, By = _text.Raw(does.From, does.To - 1) };
                        else if (Next(W(does.To + 1) is "فقط" or "تنها" ? does.To + 2 : does.To + 1) is { Object: true, Asked: false } his) one = his with { From = k, By = _text.Raw(does.From, does.To) };
                    }
                    if (one is null || one.Rest >= to) continue;
                    // (the first of a sentence begins it; «اگر … باشد» over it says when already)
                    // («کارشناس رفاه مدارک را بررسی می‌کند و برای بیمه درمان معرفی‌نامه صادر می‌کند»: what comes before is done in every case)
                    if (cases.Count == 0 && k != first && !(W(k) == "برای" && one is { Named: true, Asked: false, Options.Count: > 0 } && Acts(first, k - 1) && !_text.Clauses.Any(c => c.IsCondition && c.At.Count > 0 && c.At[0] >= i && c.At[^1] < k))) break;
                    cases.Add(one);
                    k = one.Rest - 1;
                }
            if (cases.Count > 0) found.Add((i, to, cases));
            i = to;
        }
        // («اگر تحصیلی باشد کارشناس ارزی … . بازرگانی را اداره بین‌الملل …»: told already, unless another of it is told as these are)
        found.RemoveAll(f => f.Cases is [{ Asked: true } one] && !found.Any(x => x.Cases.Any(c => !c.Asked && c.Label == one.Label)));
        var all = found.SelectMany(f => f.Cases).ToList();
        var made = new StringBuilder();
        var done = 0;
        string? verb = null, doer = null;
        (string Label, string Said)? common = null, previous = null;
        foreach (var (from, to, cases) in found)
        {
            var opens = Told(from, to);
            // (what is done in every case, before the first of them)
            var whole = cases[0].From > opens && Acts(opens, cases[0].From - 1) ? _text.Raw(opens, cases[0].From - 1) : null;
            if (whole is not null && _who.NameAt(new Clause { At = [.. Enumerable.Range(Past(opens, cases[0].From), cases[0].From - Past(opens, cases[0].From))] }, 0) is { } hand) doer = _text.Raw(hand.From, hand.To);
            // («بالا را مسئول تدارکات ظرف یک روز، متوسط را ظرف سه روز و پایین را ظرف یک هفته انجام می‌دهد»: the verb is said once, at the end)
            if (cases.Count > 1 && !Acts(cases[0].Rest, cases[1].From) && Enumerable.Range(cases[^1].Rest, to - cases[^1].Rest).LastOrDefault(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens, -1) is > 0 and var ends)
            {
                // («مدیر مالی وام ضروری را و هیئت‌مدیره وام مسکن را تأیید می‌کند»)
                verb = cases[^1].By is not null ? _text.Raw(cases[^1].Rest, ends) : Done(cases[^1].Rest, ends);
            }
            var sent = Sent(cases, to);
            // («…، بالا ظرف یک روز و عادی ظرف سه روز توسط تکنسین»: by whom is said once, after the last of them)
            var by = By(cases[^1].Rest, to, verb);
            var said = new StringBuilder();
            var fits = !Enumerable.Range(from + 1, to - from - 1).Any(i => _text.Tokens[i].Before.AsSpan().IndexOfAny("→←=>") >= 0);
            string? its = null;
            foreach (var (told, n) in cases.Select((c, n) => (c, n)))
            {
                // («ارزش ملک مسکونی را کارشناس داخلی و تجاری را کارشناس رسمی اعلام می‌کند»: the worth of either)
                its = told.Work ?? its;
                var c = told is { Work: null, Asked: false, By: null } && its is not null && told.Object == its.EndsWith(" را", StringComparison.Ordinal) && (told.Object || W(told.Rest) is "با" or "بر" or "به" or "توسط") ? told with { Work = its } : told;
                var end = n + 1 < cases.Count ? cases[n + 1].From : to;
                while (end > c.Rest && W(end - 1) is "و" or "ولی" or "اما") end--;
                var others = c.Options.Count == 0 || all.Any(x => x != told && x.Label == c.Label && !x.Options.Any(c.Options.Contains));
                var rest = sent is { } all0 ? $"{_text.Raw(c.Rest + (all0.Does ? 1 : 0), Receiver(c.Rest, end)!.Value - 1)} {all0.What}"
                    : by is { } theirs && n < cases.Count - 1 && !Acts(c.Rest, end) && Within(c.Rest, end) && !Enumerable.Range(c.Rest, end - c.Rest).Any(i => W(i) == "توسط") && _who.NameAt(new Clause { At = [.. Enumerable.Range(c.Rest, end - c.Rest)] }, 0) is null ? $"{theirs.Name} {_text.Raw(c.Rest, end - 1)} {Active(verb) ?? Handles}"
                    : Rest(c, end, ref verb, ref doer);
                // («نظر مشورتی را کارشناس حقوقی می‌دهد»، «جابجایی را انباردار انجام می‌دهد»: what is given or done is the kind itself)
                if (rest is not null && c is { Object: true, Work: null, Options.Count: 1 } && ComposerText.Words(c.Options[0]).Select(Lexicon.Read).FirstOrDefault() is { } itself
                    && (Lexicon.Work.Contains(itself) || Lexicon.WorkToo.Contains(itself) || Lexicon.Review.Contains(itself) || Lexicon.Data.Contains(itself) || Lexicon.Things.Contains(itself) || itself is "نظر" or "پاسخ" or "مشاوره" or "جابجایی" or "خرید") && Gives(c.Rest, end) is { } gives) rest = $"{_text.Raw(gives.From, gives.To)} {c.Options[0]} را {_text.Raw(gives.To + 1, end - 1).Trim(' ', '،', '.')}";
                // («تأیید خرید جزئی با رئیس شعبه است»، «صدور کارت نقدی با متصدی است»)
                if (rest is not null && c.Work is { } theirs0 && WithThem().Match(_text.Raw(c.Rest, end - 1).Trim(' ', '،', '.') + (Acts(c.Rest, end) ? "" : " است")) is { Success: true } whose)
                    rest = Lexicon.Approve.Contains(ComposerText.Norm(theirs0)) ? $"{whose.Groups["w"].Value} تأیید می‌کند" : $"{theirs0}{(c.Label.StartsWith("نوع ", StringComparison.Ordinal) ? c.Label[3..] + (c.Options is [var only] ? " " + only : "") : "")} را {whose.Groups["w"].Value} انجام می‌دهد";
                else if (rest is not null && c.Work is { } work) rest = work.EndsWith(" را", StringComparison.Ordinal) && _who.NameAt(new Clause { At = [.. Enumerable.Range(c.Rest, end - c.Rest)] }, 0) is { } does2 && _text.Raw(does2.From, does2.To) is var name && rest.StartsWith(name, StringComparison.Ordinal) ? $"{name} {work} {rest[name.Length..].Trim(' ', '،', '.')}" : $"{work} {rest}";
                if (rest is not null && c.By is { } him) { rest = $"{him} {rest}"; doer = him; }
                // («… بررسی می‌کند و برای بیمه درمان | معرفی‌نامه صادر می‌کند. برای بیمه عمر نامه می‌زند»: by the same one)
                else if (rest is not null && whole is not null && doer is not null && !rest.StartsWith(doer, StringComparison.Ordinal) && _who.NameAt(new Clause { At = [.. Enumerable.Range(c.Rest, end - c.Rest)] }, 0) is null && !W(end - 1).EndsWith("شود", StringComparison.Ordinal)) rest = $"{doer} {rest}";
                if (rest is null || !c.Named && !others || c.Options.Count == Of(c.Label)) { fits = false; break; }
                rest = Plainly(rest.Trim(' ', '،', '.'));
                // («برای بقیه نیازی به استعلام نیست»: nothing is done)
                if (c.Options.Count == 0 && NotNeeded().IsMatch(rest)) continue;
                // «برای سطح مدیریت علاوه بر این دو، مدیر امنیت اطلاعات هم باید تأیید کند»: beside those of the case before
                if (BesideThem().Match(rest) is { Success: true } more && previous is { } those && those.Label == c.Label) rest = $"{those.Said} و سپس {Plainly((Too(more.Groups["r"].Value) ?? more.Groups["r"].Value).Trim())}";
                // «مرخصی استحقاقی را مدیر مستقیم تأیید می‌کند. برای استعلاجی پزشک معتمد هم باید نظر بدهد»: he too, beside the one before
                // (but «… و زیاد را کمیته خسارت. اگر زیاد باشد بازرسی هم باید گزارش بدهد»: beside its own)
                else if (common is { } first && first.Label == c.Label && Too(rest) is { } alone && !all.TakeWhile(x => x != told).Any(x => x.Label == c.Label && x.Options.Any(c.Options.Contains))) rest = $"{first.Said} و سپس {alone}";
                // (not «برای اسناد مالی، مدیر مالی و برای اسناد حقوقی، مدیر حقوقی نیز باید تأیید کند»: both beside whoever approved before)
                else if (common is null && Approved().IsMatch(rest) && Acts(c.Rest, end)) common = (c.Label, rest);
                previous = (c.Label, rest);
                if (said.Length > 0) said.Append(' ');
                if (c.Options.Count > 0 && MustHave().Match(rest) is { Success: true } must)
                {
                    said.Append($"اگر {c.Label} {string.Join(" یا ", c.Options)} باشد، {must.Groups["x"].Value} لازم است.");
                    if (!must.Groups["r"].Success) continue;
                    said.Append(' ');
                    rest = must.Groups["r"].Value;
                }
                said.Append(c.Options.Count == 0 ? $"در غیر این صورت، {rest}." : $"اگر {c.Label} {string.Join(" یا ", c.Options)} باشد، {rest}.");
            }
            if (!fits) continue;
            var start = _text.Tokens[from].Start;
            // («سپس برای …»: what it comes after)
            var lead = whole is not null ? Trailing().Replace(whole, "") + ". " : cases[0].From > opens ? _text.Raw(opens, cases[0].From - 1) + " " : "";
            made.Append(_text.Source.AsSpan(done, start - done)).Append(lead).Append(said);
            done = _text.Tokens[to - 1].End;
            while (done < _text.Source.Length && _text.Source[done] is '.' or '؛' or '،') done++;
        }
        return made.Length == 0 ? null : made.Append(_text.Source.AsSpan(done)).ToString().Trim();
    }

    [GeneratedRegex(@"^(?:نیاز(?:ی)?\s+به\s+.{2,60}\s+(?:نیست|ندارد|ندارند|نداره)|.{0,60}(?:لازم|ضروری)\s+(?:نیست|نمی[\s\u200c]?باشد)|معاف(?:ند|\s+است|\s+هستند)?|.{2,60}\s+نمی[\s\u200c]?خواهد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NotNeeded();
    /// <summary>One person's approval, and nothing else.</summary>
    [GeneratedRegex(@"^[^،,؛]{3,60}\s(?:تأیید|تایید|تصویب)\s+(?:می[\s\u200c]?کن(?:د|ند|ه)|کن(?:د|ند|ه))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Approved();
    private const string Title = @"(?:مدیر|رئیس|رییس|معاون|مرکز|کارشناس|مسئول|سرپرست|متصدی|واحد|اداره|بخش|شعبه|کمیته|هیئت|هیات|کمیسیون|صندوق|گروه|تیم|حسابدار|حسابداری|حراست|بازرس|بازرسی|پزشک|امور|دبیر|خزانه|انباردار|مدیرعامل|تدارکات|منابع|تکنسین|تعمیرکار|پیمانکار|برقکار|راننده|اپراتور|ناظر|مشاور|وکیل|ارزیاب|انبار|دفتر|دبیرخانه|تحویلدار|کارپرداز|نماینده|میز\s+خدمت|پشتیبانی|پشتیبان|خانم|آقای|اقای|مهندس|دکتر)[^،,؛]{0,50}?";
    [GeneratedRegex(@"^(?:فقط\s+)?با\s+(?:تأیید|تایید|موافقت|اجازه[\u200cٔ]?ی?|مجوز)\s+(?<w>" + Title + @")\s+(?:(?:انجام|اجرا|ثبت|پذیرفته|پرداخت|صادر)\s+(?:می[\s\u200c]?)?(?:شود|شه|گیرد|پذیرد)|(?:امکان[\s\u200c]?پذیر|مجاز|ممکن|قابل\s+انجام|شدنی)\s+(?:است|می[\s\u200c]?باشد)|امکان\s+دارد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnlyWith();
    [GeneratedRegex(@"^(?:فقط\s+)?(?:باید\s+)?(?:نیاز\s+)?به\s+(?:تأیید|تایید|موافقت|امضای)\s+(?<w>" + Title + @")\s+(?:(?<h>هم|نیز)\s+)?(?:نیاز\s+(?:دارد|دارند|داره)|احتیاج\s+دارد|(?:می[\s\u200c]?|ب)?رس(?:د|ند|ه)|دارد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Needs();
    [GeneratedRegex(@"^علاوه\s+بر\s+(?:تأیید\s+|تایید\s+)?(?<a>" + Title + @")\s*[،,]?\s+(?:(?:باید\s+)?(?:به\s+)?(?:تأیید|تایید)\s+(?<b>" + Title + @")\s+(?:هم|نیز)\s+(?:نیاز\s+دارد|لازم\s+است|لازم\s+دارد|احتیاج\s+دارد|برسد)|(?:باید\s+)?(?<b>" + Title + @")\s+(?:هم|نیز)\s+(?:باید\s+)?(?:آن\s+را\s+)?(?:تأیید|تایید)\s+(?:می[\s\u200c]?)?کن(?:د|ند|ه))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Besides();
    [GeneratedRegex(@"^(?:بعد|پس)\s+از\s+(?:(?<v>تأیید|تایید|بررسی)\s+)?(?<a>" + Title + @")\s*[،,]\s*(?<r>.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AfterSomebody();
    [GeneratedRegex(@"(?<=^" + Title + @")\s+(?:هم|نیز)(?=\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AlsoHim();
    /// <summary>«فقط تأیید مدیر مستقیم می‌خواهد»، «تأیید مدیر مستقیم کافی است».</summary>
    [GeneratedRegex(@"^(?:(?:فقط|تنها)\s+)?(?:تأیید|تایید|موافقت|امضای)\s+(?<w>" + Title + @")\s+(?:(?<h>هم|نیز)\s+)?(?:می[\s\u200c]?خوا(?:هد|هند|د|ن)|لازم\s+(?:دارد|دارند|داره|است)|لازمه|کافی(?:[\s\u200c]?(?:است|ه|ست))|بس\s+است|کفایت\s+می[\s\u200c]?کند)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wants();
    /// <summary>«باید به هیئت‌مدیره هم برود»: they too have a say in it.</summary>
    [GeneratedRegex(@"^(?:باید\s+)?به\s+(?<w>" + Title + @")\s+(?:هم|نیز)\s+(?:برود|بره|می[\s\u200c]?رود|می[\s\u200c]?ره|برسد|برسه|ارجاع\s+(?:می[\s\u200c]?)?(?:شود|شه))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ToThemToo();
    [GeneratedRegex(@"^علاوه\s+بر\s+(?:این[\s\u200c]?ها|آن[\s\u200c]?ها|ان[\s\u200c]?ها|(?:این|آن|ان)\s+(?:دو|سه|افراد)(?:\s+نفر)?|هر\s+دو|موارد\s+(?:بالا|قبل|فوق))\s*[،,]?\s+(?<r>.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex BesideThem();
    [GeneratedRegex(@"\s*(?:[،,]\s*)?(?:(?:و|ولی|اما)\s*)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Trailing();

    /// <summary>What is done in a case, in the words the rules read: «فقط با تأیید مدیر مستقیم انجام می‌شود»، «علاوه بر مدیر مستقیم به تأیید معاون هم نیاز دارد»، «بعد از مدیر مستقیم، معاون هم تأیید می‌کند».</summary>
    private static string Plainly(string rest)
    {
        if (Theirs().Match(rest) is { Success: true } theirs)
        {
            // («… ولی پیش از آن رئیس اداره حقوقی باید امضا کند و اگر امضا نکرد …»: he first)
            var first = theirs.Groups["b"].Value.Trim();
            var refused = Patterns.Match(first, @"\s*(?:[،,]\s*)?(?:و\s+)?(?=(?:اگر|اگه|در\s+صورت)\s)");
            var (does, then) = refused.Success && refused.Index > 0 ? (first[..refused.Index], first[(refused.Index + refused.Length)..]) : (first, "");
            // («اگر امضا نکرد»: he, who is not the last named any more)
            if (NotSigned().Match(then) is { Success: true } not && does.IndexOf(" باید ", StringComparison.Ordinal) is > 0 and var must) (does, then) = (does[..must] + " تأیید می‌کند", $"اگر {does[..must]} رد کرد {then[not.Length..].TrimStart()}");
            return $"{(does.Length > 0 ? does + " و سپس " : "")}{theirs.Groups["w"].Value} رسیدگی می‌کند{(then.Length > 0 ? ". " + then : "")}";
        }
        if (OutOf().Match(rest) is { Success: true } store) return $"{store.Groups["w"].Value} {(store.Groups["v"].Value == "پرداخت" ? "پرداخت می‌کند" : "تحویل می‌دهد")}";
        if (InTurn().Match(rest) is { Success: true } turn) return $"{turn.Groups["w"].Value} رسیدگی می‌کند{(turn.Groups["r"].Success ? " و " + turn.Groups["r"].Value : "")}";
        if (MustBeApproved().Match(rest) is { Success: true } approved) return $"{approved.Groups["w"].Value} تأیید می‌کند{(approved.Groups["r"].Success ? " و سپس " + approved.Groups["r"].Value : "")}";
        if (WithThem().Match(rest) is { Success: true } with) return $"{with.Groups["w"].Value} رسیدگی می‌کند";
        if (Wants().Match(rest) is { Success: true } wants) return $"{wants.Groups["w"].Value}{(wants.Groups["h"].Success ? " هم" : "")} تأیید می‌کند";
        if (OnlyWith().Match(rest) is { Success: true } only) return $"{only.Groups["w"].Value} تأیید می‌کند";
        if (Besides().Match(rest) is { Success: true } both) return $"{both.Groups["a"].Value} تأیید می‌کند و سپس {both.Groups["b"].Value} تأیید می‌کند";
        if (Needs().Match(rest) is { Success: true } needs) return $"{needs.Groups["w"].Value}{(needs.Groups["h"].Success ? " هم" : "")} تأیید می‌کند";
        if (AfterSomebody().Match(rest) is { Success: true } after)
            return $"{after.Groups["a"].Value} {(after.Groups["v"].Value == "بررسی" ? "بررسی" : "تأیید")} می‌کند و سپس {AlsoHim().Replace(after.Groups["r"].Value, "", 1)}";
        return rest;
    }

    /// <summary>«از انبار تحویل داده می‌شود»: the store hands it over.</summary>
    [GeneratedRegex(@"^(?:مستقیم(?:ا)?\s+)?از\s+(?<w>(?:انبار|صندوق|خزانه|بایگانی|تدارکات|دبیرخانه)(?:\s+(?:مرکزی|شعبه|ستاد))?)\s+(?<v>تحویل|پرداخت|داده)\s+(?:داده\s+)?(?:می[\s\u200c]?)?(?:شود|شه|گردد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OutOf();
    /// <summary>«در نوبت تکنسین قرار می‌گیرد و باید تا یک هفته رفع شود»: they get to it.</summary>
    [GeneratedRegex(@"^(?:به\s+)?(?:در\s+)?(?:نوبت|صف|دستور\s+کار|کارتابل|برنامه)(?:ٔ|ی)?(?:\s+کار(?:ی)?)?\s+(?<w>" + Title + @")\s+(?:قرار\s+(?:می[\s\u200c]?)?(?:گیرد|گیره)|می[\s\u200c]?رود|می[\s\u200c]?ره|گذاشته\s+می[\s\u200c]?شود)(?:\s*[،,]?\s*و\s+(?<r>.+))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InTurn();
    /// <summary>«باید تأیید معاون مالی را داشته باشد و تدارکات بخرد».</summary>
    [GeneratedRegex(@"^(?:باید|بایستی)\s+(?:تأیید|تایید|موافقت|امضای|مجوز)\s+(?<w>" + Title + @")\s+(?:را|رو)\s+(?:داشته\s+باش(?:د|ه|ند)|بگیرد|بگیره|بگیرند)(?:\s*[،,]?\s*و\s+(?<r>.+))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MustBeApproved();
    [GeneratedRegex(@"^(?:اگر|اگه|در\s+صورتی[\s\u200c]?که)\s+(?:(?:امضا|موافقت|قبول|تأیید|تایید)\s+(?:نکرد|نکند|نکنه)|نپذیرفت|نپذیرد|رد\s+کرد|مخالفت\s+کرد|مخالف\s+بود)\s*[،,]?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NotSigned();
    /// <summary>«هم کار مرکز عملیات است، ولی پیش از آن رئیس اداره حقوقی باید امضا کند».</summary>
    [GeneratedRegex(@"^(?:هم\s+|نیز\s+)?(?:کار|وظیفه(?:ٔ|ی|\u200cی)?|(?:بر|به)\s+عهده(?:ٔ|ی|\u200cی)?|مال|دست)\s+(?:خود\s+)?(?<w>" + Title + @")\s+(?:است|هست|می[\s\u200c]?باشد)(?:\s*[،,]?\s*(?:ولی|اما|و|فقط)\s+(?:پیش|قبل)\s+از\s+(?:آن|ان|این)\s*[،,]?\s+(?<b>.+))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Theirs();
    /// <summary>«با کمیسیون معاملات است»: they see to it.</summary>
    [GeneratedRegex(@"^(?:هم\s+)?با\s+(?:خود\s+)?(?<w>" + Title + @")(?:\s+(?:است|هست|می[\s\u200c]?باشد)|[\u200c]?ه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WithThem();
    /// <summary>«باید سه استعلام قیمت داشته باشد و مدیر تدارکات تأیید کند»: what must come with it, then what is done.</summary>
    [GeneratedRegex(@"^(?:باید|بایستی)\s+(?<x>[^،,؛]{3,40}?)\s+(?:داشته\s+باش(?:د|ه|ند)|همراه\s+(?:داشته\s+)?باشد|ضمیمه\s+(?:داشته\s+)?باشد)(?:\s*[،,]?\s*و\s+(?<r>.+))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MustHave();

    /// <summary>«پزشک معتمد هم باید نظر بدهد» without its «هم»; null where nobody is said to do it too.</summary>
    private static string? Too(string rest) => ToThemToo().Match(rest) is { Success: true } to ? $"{to.Groups["w"].Value} تأیید می‌کند" : AlsoHim().IsMatch(rest) ? AlsoHim().Replace(rest, "", 1) : null;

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
    private int? Receiver(int from, int to) => from + 1 >= to || W(from) is not ("به" or "برای" or "نزد" or "پیش") ? null : _who.NameAt(new Clause { At = [.. Enumerable.Range(from + 1, to - from - 1)] }, 0) is { } who && who.From == from + 1 && !(W(from + 1) is "شرکت" or "سازمان" or "موسسه") ? who.To + 1
        // («به شرکت پشتیبان پایانه‌ها»: one outside, up to the verb or the next of them)
        : W(from + 1) is "شرکت" or "سازمان" or "موسسه" or "مرکز" or "نمایندگی" or "پیمانکار" && Enumerable.Range(from + 1, to - from - 1).TakeWhile(k => !Lexicon.Continuous.Contains(W(k)) && !Lexicon.Finite.Contains(W(k)) && !Lexicon.JoinedVerb(W(k)) && !Lexicon.Route.Contains(W(k)) && !_text.Tokens[k].Comma && W(k) is not ("و" or "تا" or "که")).ToList() is { Count: >= 2 and <= 5 } its ? its[^1] + 1 : null;

    /// <summary>Who does it, said after how long it may take («ظرف سه روز توسط تکنسین»), and nothing else.</summary>
    private readonly record struct ByWhom(string Name, string When);

    private const string Handles = "رسیدگی می‌کند";

    private ByWhom? By(int from, int to, string? verb)
    {
        var by = Enumerable.Range(from, Math.Max(0, to - from)).FirstOrDefault(i => W(i) == "توسط", -1);
        return by >= from && by + 1 < to && (by == from || Within(from, by)) && _who.NameAt(new Clause { At = [.. Enumerable.Range(by + 1, to - by - 1)] }, 0) is { } who && (who.To == to - 1 || verb is not null && _text.Raw(who.To + 1, to - 1).Trim(' ', '،', '.') == verb)
            ? new ByWhom(_text.Raw(who.From, who.To), by == from ? "" : _text.Raw(from, by - 1).Trim(' ', '،')) : null;
    }

    /// <summary>«رسیدگی می‌شود» as somebody does it: «رسیدگی می‌کند».</summary>
    private static string? Active(string? verb) => verb is null ? null : Passive().Replace(verb, verb.StartsWith("انجام", StringComparison.Ordinal) ? "می‌دهد" : "می‌کند");
    [GeneratedRegex(@"(?:می[\s\u200c]?)?(?:شود|شوند|شه|شن|گردد|گردند)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Passive();

    /// <summary>Who gives, writes or does it, where the verb says nothing else («… | کارشناس حقوقی می‌دهد»).</summary>
    private SaidActor? Gives(int from, int to)
    {
        var who = _who.NameAt(new Clause { At = [.. Enumerable.Range(from, to - from)] }, 0);
        if (who is null || who.From != from) return null;
        var k = who.To + 1;
        if (k < to && W(k) is "انجام") return who;
        while (k < to && Lexicon.Continuous.Contains(W(k))) k++;
        return k < to && k <= who.To + 2 && W(k) is "دهد" or "میدهد" or "بدهد" or "میده" or "ده" or "نویسد" or "مینویسد" or "بنویسد" or "مینویسه" or "دهند" or "میدهند" or "نویسند" or "مینویسند" ? who : null;
    }

    /// <summary>The word before a verb and its «می»: «تأیید» of «تأیید می‌کند».</summary>
    private int Noun(int from, int verb)
    {
        var noun = verb - 1;
        while (noun > from && Lexicon.Continuous.Contains(W(noun))) noun--;
        return noun;
    }

    /// <summary>What is done, as a case that leaves it out has it: «تأیید می‌کند»; by a word no list has, where only how long it may take stands between it and whoever does it («مدیر روابط عمومی | پاسخ می‌دهد»,
    /// «مدیر روابط مشتریان | می‌بیند»). Null where more is said there than that.</summary>
    private string? Done(int from, int verb)
    {
        var noun = Noun(from, verb);
        if (noun > from && (Lexicon.Approve.Contains(W(noun)) || Lexicon.Work.Contains(W(noun)) || Lexicon.WorkToo.Contains(W(noun)) || W(noun) is "انجام" or "رسیدگی")) return _text.Raw(noun, verb);
        if (_who.NameAt(new Clause { At = [.. Enumerable.Range(from, verb + 1 - from)] }, 0) is not { } who) return null;
        if (who.To == noun && noun < verb) return _text.Raw(noun + 1, verb);
        return who.To < noun && char.IsLetter(W(noun)[0]) && W(noun) is not ("را" or "رو" or "هم" or "باید" or "نیز" or "به" or "از" or "با") && Enumerable.Range(who.To + 1, noun - who.To - 1).All(i => _text.Durations.Any(d => i >= d.From - 1 && i <= d.To)) ? _text.Raw(noun, verb) : null;
    }

    private int Of(string label) => _choices.Count(c => c.Label == label);

    private bool Acts(int from, int to) => Enumerable.Range(from, Math.Max(0, to - from)).Any(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens);

    /// <summary>These words say within how long.</summary>
    private bool Within(int from, int to) => _text.Durations.Any(d => d.From >= from && d.To < to);

    /// <summary>Past what only opens a sentence.</summary>
    private int Past(int i, int to)
    {
        // («ماهانه و سالانه را مدیر اداری …»: two of the kinds, not how often)
        while (i < to && _text.Starts(i, Lexicon.Leads, to) is > 0 and var n && W(i) is not ("برای" or "در") && _text.Starts(i, Lexicon.If, to) == 0 && !Chosen(i, to)) i += n;
        return i;
    }

    /// <summary>One of the choices begins at this word.</summary>
    private bool Chosen(int i, int to) => _choices.Any(c => i + c.Words.Length <= to && Enumerable.Range(0, c.Words.Length).All(k => ProcessText.SameWord(W(i + k), c.Words[k])));

    /// <summary>«… و بقیه را مدیر مالی تأیید می‌کند»، «سایر موارد به دبیرخانه می‌رود»، «دو نوع دیگر را …»: all that no case before it was of.</summary>
    private Case? Left(int i, int to, Case? before, List<Case> cases)
    {
        if (before is null || before.Options.Count == 0) return null;
        var p = i;
        var its = ComposerText.Words(before.Label).Select(Lexicon.Read).ToList();
        bool Of(int k) => Cases.Contains(W(k)) || W(k) is "ها" or "های" or "انواع" or "نوعها" or "حالات" or "تا" or "تای" || its.Any(w => ProcessText.SameWord(w, W(k)));
        if (W(p) == "برای" || W(p) == "در" && W(p + 1) is "بقیه" or "سایر" or "باقی" or "دو" or "سه" or "ان") p++;
        if (W(p) is "ان" or "هر" && Many.ContainsKey(W(p + 1))) p++;
        if (W(p) is "بقیه" or "سایر" or "سایرین" or "مابقی" or "باقی" or "بقیهاش")
            for (p++; p < to && (Of(p) || W(p) is "دیگر"); p++) { }
        else
        {
            // («دو نوع دیگر را …»: as many as no case was of)
            int? many = Many.TryGetValue(W(p), out var said) ? said : null;
            if (many is not null) p++;
            var from = p;
            while (p < to && Of(p)) p++;
            if (p == from || p >= to || W(p) != "دیگر" || many is null && !Enumerable.Range(from, p - from).Any(k => W(k) is "ها" or "های" or "موارد" or "انواع" || Lexicon.Plural(W(k)))) return null;
            if (many is { } count)
            {
                var others = cases.Where(c => c.Label == before.Label).ToList();
                int Without(IEnumerable<Case> told) => _choices.Count(c => c.Label == before.Label && !told.Any(x => x.Options.Contains(c.Option)));
                // (a paper one of them needs says nothing of who does what: «برای استعلاجی گواهی پزشک لازم است»)
                if (count != Without(others) && count != Without(others.TakeLast(1)) && count != Without(others.Where(c => c.Object || c.By is not null))) return null;
            }
            p++;
        }
        var ra = p < to && W(p) is "را" or "رو";
        return p < to && !_text.Tokens[p].InParens ? new Case(i, before.Label, [], ra ? p + 1 : p, true, ra) : null;
    }

    private static readonly Dictionary<string, int> Many = new(StringComparer.Ordinal) { ["دو"] = 2, ["سه"] = 3, ["چهار"] = 4, ["پنج"] = 5, ["2"] = 2, ["3"] = 3, ["4"] = 4 };

    /// <summary>A case that begins at this word.</summary>
    private Case? At(int i, int to, bool asks = false)
    {
        var p = i;
        var named = false;
        if (W(p) == "برای") { p++; named = true; }
        else if (W(p) == "در" && W(p + 1) is "مورد" or "خصوص" or "حالت" or "صورت") { p += 2; named = true; }
        // («در مأموریت خارجی …»)
        else if (W(p) == "در" && _choices.Any(c => ComposerText.Words(c.Label).Select(Lexicon.Read).Skip(1).Any(w => ProcessText.SameWord(w, W(p + 1))))) { p++; named = true; }
        // («در استعفا مدیر مستقیم … می‌کند و در بازنشستگی کارشناس رفاه …»)
        else if (W(p) == "در" && Chosen(p + 1, to)) { p++; named = true; }
        // («صدور کارت نقدی با متصدی باجه است»: what is done to it first)
        else if (!asks && (Lexicon.Work.Contains(W(p)) || Lexicon.WorkToo.Contains(W(p)) || Lexicon.Approve.Contains(W(p)) || Lexicon.Review.Contains(W(p)) || W(p) is "صدور" or "انجام" or "تهیه" or "انتشار" or "تکمیل") && !Chosen(p, to) && p + 2 < to && At(p + 1, to, asks: true) is { Asked: false } whose && W(whose.Rest) is "با" or "بر" or "به" or "توسط"
            // (said once for all of them: «صدور کارت نقدی با متصدی است و صدور کارت اعتباری با مدیر کارت»)
            && Enumerable.Range(0, to).Reverse().TakeWhile(k => _text.SentenceOf(k) == _text.SentenceOf(i)).Any(k => W(k) is "است" or "هست" or "میباشد" or "باشد"))
            return whose with { From = i, Named = true, Work = _text.Raw(p, p) };
        // («ارزش ملک مسکونی را خود ارزیاب اعلام می‌کند»: some information of it)
        else if (!asks && Lexicon.Data.Contains(W(p)) && !Chosen(p, to) && Enumerable.Range(p + 1, Math.Min(3, Math.Max(0, to - p - 1))).FirstOrDefault(k => Chosen(k, to), -1) is > 0 and var chosen && At(chosen, to, asks: true) is { Object: true } data && !Enumerable.Range(p, chosen - p).Any(k => W(k) is "را" or "رو" or "و" or "به" or "از" || _text.Tokens[k].Comma) && !Cases.Contains(W(p)) && !_choices.Any(c => ComposerText.Words(c.Label).Select(Lexicon.Read).Any(w => ProcessText.SameWord(w, W(p)))))
            return data with { From = i, Named = true, Work = _text.Raw(p, chosen - 1) + " را" };
        // («اگر داخل شهر بود …», said as the other kind beside it is not)
        var asked = _text.Starts(p, Lexicon.If) is var opens && opens > 0;
        if (asked) { p += opens; named = true; }
        for (var q = p; q < Math.Min(to, p + 5); q++)
        {
            foreach (var (label, option, words) in _choices)
            {
                if (!Is(q, to, words)) continue;
                var of = ComposerText.Words(label).Select(Lexicon.Read).ToList();
                // («پیشنهادهای فنی …»: the cases by their own name)
                // («شکایت از کارکنان»، «درخواست‌های مربوط به کارت»)
                bool Joins(int k) => k > p && k < q && W(k) is "از" or "مربوط" or "به" or "مربوطبه" or "درباره" or "بابت";
                // («نامه عادی را …»: what it is a kind of, right before it)
                bool Thing(int k) => k == p && k == q - 1 && (Lexicon.Things.Contains(W(k)) || Lexicon.Goods.Contains(W(k))) && !_text.Tokens[k].InParens;
                if (Enumerable.Range(p, q - p).Any(k => !Cases.Contains(W(k)) && !of.Any(w => ProcessText.SameWord(w, W(k))) && !Things(k, q) && !Joins(k) && !Thing(k))) continue;
                var options = new List<string> { option };
                var next = Ends(q + words.Length);
                // «A و B»، «A، B یا C»، «رتبه A و رتبه B»
                while (next < to && (W(next) is "و" or "یا" || _text.Tokens[next].Comma))
                {
                    var k = W(next) is "و" or "یا" ? next + 1 : next;
                    while (k < to && of.Any(w => ProcessText.SameWord(w, W(k)))) k++;
                    // («سطح ۲ و ۳»: without what each begins with)
                    var same = words.Length > 1 ? words[0] : null;
                    if (_choices.Where(c => c.Label == label && Is(k, to, c.Words)).Concat(_choices.Where(c => c.Label == label && same is not null && c.Words.Length > 1 && c.Words[0] == same && Is(k, to, c.Words[1..])).Select(c => (c.Label, c.Option, Words: c.Words[1..])))
                        .Select(c => ((string Option, string[] Words)?)(c.Option, c.Words)).FirstOrDefault() is not { } more || options.Contains(more.Option)) break;
                    options.Add(more.Option);
                    next = Ends(k + more.Words.Length);
                }
                if (asked)
                {
                    if (next >= to || W(next) is not ("بود" or "باشد" or "باشه" or "است" or "هست")) continue;
                    next++;
                    return next < to && options.Count < Of(label) ? new Case(i, label, options, next, true, false) { Asked = true } : null;
                }
                var about = Enumerable.Range(p, q - p).Any(k => of.Any(w => ProcessText.SameWord(w, W(k))));
                var ra = next < to && W(next) is "را" or "رو";
                // («بحرانی‌ها مستقیم به رئیس تأسیسات می‌رود»)
                if (next + 1 < to && W(next) is "مستقیم" or "مستقیما") next++;
                // («کارت اعتباری برای مشتری صادر می‌شود»: said of the thing, nobody is told what to do with that case)
                if (!named && !about && !ra && !(next < to && W(next) is "باید" or "به" or "رد" or "توسط" or "علاوه" || next < to && Plainly(_text.Raw(next, Enumerable.Range(next, to - next).TakeWhile(k => k == next || !_text.Tokens[k].Comma).Last()).Trim(' ', '،', '.')) is var plain && !_text.Raw(next, to - 1).StartsWith(plain, StringComparison.Ordinal) || next + 1 < to && W(next) is "اول" or "ابتدا" or "نخست" && _who.NameAt(new Clause { At = [.. Enumerable.Range(next + 1, to - next - 1)] }, 0) is not null || next + 1 < to && W(next) is "ظرف" or "طی" or "حداکثر" or "تا" && _text.Durations.Any(d => d.From > next && d.From <= next + 2) || next < to && _who.NameAt(new Clause { At = [.. Enumerable.Range(next, Math.Min(to, next + 12) - next)] }, 0) is not null)) continue;
                return new Case(i, label, options, ra ? next + 1 : next, named || about, ra);
            }
            if (!Cases.Contains(W(q)) && !(q == p && (Lexicon.Things.Contains(W(q)) || Lexicon.Goods.Contains(W(q)))) && !(q > p && W(q) is "از" or "مربوط" or "به" or "مربوطبه" or "درباره" or "بابت") && !Things(q, q + 1) && !Things(q, q + 2) && !_choices.Any(c => ComposerText.Words(c.Label).Select(Lexicon.Read).Any(w => ProcessText.SameWord(w, W(q))))) break;
        }
        return null;

        // («پیشنهادهای |», «خرابی‌های |»: things in the plural right before the choice, nobody)
        bool Things(int k, int before) => (k + 1 == before && (Lexicon.Plural(W(k)) && W(k).EndsWith("های", StringComparison.Ordinal) || Lexicon.Singular(W(k)) != W(k)) || k + 2 == before && W(k + 1) == "های" && _text.Joined(k + 1) || k + 1 == before && W(k) == "های" && _text.Joined(k)) && !Lexicon.People(W(k == before - 1 && W(k) == "های" ? k - 1 : k)) && !_text.Tokens[k].InParens;
        // («خوش‌حساب‌ها را …»)
        int Ends(int k) => k < to && W(k) is "ها" or "های" or "هایی" && _text.Joined(k) ? k + 1 : k;
        bool Is(int at, int end, string[] words) => at + words.Length <= end && Enumerable.Range(0, words.Length).All(k => !_text.Tokens[at + k].InParens && ProcessText.SameWord(W(at + k), words[k]));
    }

    /// <summary>«اول کمیته راهبری بعد هیئت‌مدیره»، «مدیر مالی و سپس مدیرعامل»: the names, and nothing between them but what comes after what; empty for anything else.</summary>
    private List<string> OneByOne(int from, int to)
    {
        var names = new List<string>();
        for (var k = from; k < to;)
        {
            var began = k;
            while (k < to && W(k) is "اول" or "ابتدا" or "نخست" or "بعد" or "سپس" or "بعدش" or "و" or "هم") k++;
            if (k >= to) break;
            if (names.Count > 0 && k == began && !_text.Tokens[k].Comma) return [];
            if (_who.NameAt(new Clause { At = [.. Enumerable.Range(k, to - k)] }, 0) is not { } who) return [];
            names.Add(_text.Raw(who.From, who.To));
            k = who.To + 1;
        }
        return names;
    }

    /// <summary>What is done in a case, as a clause of its own: with its verb, or the one said for the case before; null when it says nothing to do.</summary>
    private string? Rest(Case c, int end, ref string? verb, ref string? doer)
    {
        var from = c.Rest;
        while (from < end && W(from) is "،" or "هم" or "نیز") from++;
        // («مدیر مالی وام ضروری را | و هیئت‌مدیره وام مسکن را تأیید می‌کند»)
        if (c.By is not null && verb is not null && (from >= end || W(from) is "و" or "یا")) return verb;
        // («خریدهای خدمت و خریدهای فوری را …»: two cases of one work, each by other information)
        if (from >= end || W(from) is "و" or "یا") return null;
        // («مشاهده | فقط تأیید مدیر مستقیم می‌خواهد»)
        var whole = _text.Raw(from, end - 1).Trim(' ', '،', '.');
        // («صدور کارت نقدی با متصدی است و صدور کارت اعتباری | با مدیر کارت»: said once for all of them)
        if (W(from) == "با" && !Acts(from, end) && Enumerable.Range(0, _text.Tokens.Count).Any(k => _text.SentenceOf(k) == _text.SentenceOf(from) && W(k) is "است" or "هست" or "میباشد")) whole += " است";
        if (Plainly(whole) is var plain && plain != whole) { verb = "تأیید می‌کند"; return plain; }
        var words = Enumerable.Range(from, end - from).Select(W).ToList();
        // «رتبه D رد می‌شود»، «… پذیرفته نمی‌شود»
        if (words[0] is "رد" && words.Count <= 3 || words.Count <= 4 && words.Any(w => w is "پذیرفته" or "قبول" or "مجاز") && words.Any(w => w is "نمی" or "نمیشود" or "نیست" or "نشود" or "نمیشه")) return "پرونده بسته می‌شود";
        if (words[0] is "بودن" or "باشد" or "است" or "بود" or "باشه" or "نباشد" or "نبود" or "شود" or "شد") return null;
        var acts = Enumerable.Range(from, end - from).LastOrDefault(i => (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && !_text.Tokens[i].InParens, -1);
        if (acts >= 0)
        {
            // (what a gapped case after it leaves out: «تأیید می‌کند»)
            var noun = Noun(from, acts);
            verb = noun > from && Lexicon.Route.Contains(W(noun)) && Receiver(from, end) == noun ? _text.Raw(noun, acts)
                // («به اداره بانکداری الکترونیک | می‌رود، … به اداره اعتبارات»)
                : Receiver(from, end) is { } upto && upto == noun + 1 && upto <= acts ? _text.Raw(upto, acts) : Done(from, acts);
            var own = _who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0);
            var by = own is null && doer is not null && Within(from, end) ? doer + " " : "";
            if (own is not null) doer = _text.Raw(own.From, own.To);
            return by + _text.Raw(from, end - 1).Trim(' ', '،', '.');
        }
        // («بحرانی‌ها | ظرف ۲ ساعت توسط رئیس تأسیسات، …»)
        if (By(from, end, verb) is { } hands) { doer = hands.Name; return $"{hands.Name} {hands.When} {Active(verb) ?? Handles}".Replace("  ", " ", StringComparison.Ordinal); }
        // («… | مسئول تدارکات ظرف یک روز، … | ظرف سه روز»: by whom, then only within how long)
        if (verb is not null && Within(from, end))
        {
            if (_who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0) is { } does) doer = _text.Raw(does.From, does.To);
            else if (doer is not null) return $"{doer} {_text.Raw(from, end - 1).Trim(' ', '،', '.')} {Active(verb)}";
            else return null;
            return $"{_text.Raw(from, end - 1).Trim(' ', '،', '.')} {verb}";
        }
        // «درخواست فنی به … ارجاع می‌شود، | درخواست مالی به مدیر مالی»
        if (verb is not null && Receiver(from, end) == end) return $"{_text.Raw(from, end - 1).Trim(' ', '،', '.')} {verb}";
        // «پروژه بزرگ | اول کمیته راهبری بعد هیئت‌مدیره»: one after the other, and the verb of the case before
        if (Active(verb) is { } does1 && OneByOne(from, end) is { Count: > 1 } row) return string.Join(" و سپس ", row.Select(name => $"{name} {does1}"));
        // «… و برای سپرده و ضامن رئیس شعبه»
        return verb is not null && _who.NameAt(new Clause { At = [.. Enumerable.Range(from, end - from)] }, 0) is { } who && (who.To == end - 1 || who.To == end - 2 && W(end - 1) is "شعبه" or "ستاد" or "بانک" or "منطقه" or "استان" or "مرکز" or "شرکت") ? _text.Raw(from, end - 1).Trim(' ', '،', '.') + " " + verb : null;
    }
}
