using Raval.Core.Persian;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The information a clause says someone enters: the list after «با» («درخواست را با مقصد، مدت و هدف مأموریت ثبت می‌کند»),
/// after a colon or «شامل», and the object of an entering verb («نظر کارشناسی و مبلغ پیشنهادی را ثبت می‌کند»). Choices in
/// parentheses are the label's («نوع کارت (هدیه، اعتباری، بن)»), «از فهرست …» names a list. Labels are the text's own words.
/// </summary>
internal static class LabelReader
{
    private const int MaxWords = 7;

    private static readonly string[][] Lists = Lexicon.Phrases("یعنی", "با ذکر", "با درج", "با وارد کردن", "با وارد نمودن", "با ارایه", "با ثبت", "با نوشتن", "با اعلام", "با این اطلاعات", "به شرح زیر", "از جمله", "شامل", "با فیلدهای", "با فیلد های", "با موارد", "با اطلاعات", "دارای", "حاوی", "با مشخصات", "شامل موارد", "شامل اطلاعات", "مشتمل بر", "متشکل از", "متضمن", "محتوی");
    private static readonly HashSet<string> Optional = Lexicon.Set("اختیاری دلخواه");
    private static readonly HashSet<string> Required = Lexicon.Set("الزامی اجباری ضروری");
    private static readonly HashSet<string> TypeWords = Lexicon.Set("چندانتخابی گزینه متن عدد تاریخ مبلغ فایل فایلی تصویر ریال تومان عددی متنی انتخابی کشویی فهرست لیست باکس تیک بله خیر کوتاه بلند چند ستاره ای یک به ماه سال روز");

    /// <summary>«روز کاری»، «ساعت کاری»: working time — «توجیه کاری»، «سابقه کاری» are of the work itself.</summary>
    private static bool OfTime(string before) => Lexicon.Units.Contains(before) || before is "روز" or "روزهای" or "روزها" or "ساعت" or "ساعات" or "ساعتهای" or "هفته" or "های" or "وقت" or "غیر";

    /// <summary>What a piece of information is counted in.</summary>
    internal static readonly HashSet<string> Measures = Lexicon.Set("ساعت روز هفته ماه سال دقیقه درصد ریال تومان نفر عدد متر کیلومتر کیلوگرم کیلو تن لیتر جلد برگ صفحه دستگاه قلم سهم");

    /// <summary>Money of other countries («مبلغ حواله (به یورو)»): what an amount is counted in where it stands alone — «(دلار، یورو، درهم)» are choices.</summary>
    internal static readonly HashSet<string> Currencies = Lexicon.Set("دلار یورو درهم یوان پوند لیر روبل ین فرانک");

    /// <summary>All that stands in the brackets a word is in.</summary>
    private static List<int> Bracket(ProcessText text, List<int> at, int k)
    {
        var (from, to) = (k, k);
        while (from > 0 && !text.Tokens[at[from]].Opens && text.Tokens[at[from - 1]].InParens) from--;
        while (to + 1 < at.Count && text.Tokens[at[to + 1]].InParens && !text.Tokens[at[to + 1]].Opens) to++;
        return at.GetRange(from, to - from + 1);
    }

    /// <summary>One line of a stage's list: a label, maybe with its choices after a colon («اندازه صندوق: کوچک / متوسط / بزرگ»).</summary>
    public static List<SaidLabel> Line(ProcessText text, List<int> at)
    {
        var colon = at.FindIndex(1, i => text.Tokens[i].Colon && !text.Tokens[i].InParens);
        if (colon < 0) return List(text, at);
        var label = List(text, at.Take(colon).ToList());
        var choices = Choices(text, at.Skip(colon).ToList());
        return label.Count == 1 ? [label[0] with { Options = choices.Count >= 2 ? choices : label[0].Options }] : label;
    }

    /// <summary>
    /// «معاون فناوری مدیر پروژه را مشخص می‌کند»، «منابع انسانی جانشین تعیین می‌کند»، «کارشناس مسئول توسط رئیس اداره انتخاب می‌شود»: the words for the
    /// somebody who is chosen there, or null. An outsider («پیمانکار را انتخاب می‌کند») is nobody who works in the system.
    /// </summary>
    public static (int From, int To, string Name)? Appointed(ProcessText text, Clause c)
    {
        if (!c.HasVerb || c.IsCondition || c.IsTime || c.At.Count < 3) return null;
        var at = c.At;
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        // («کارشناسی را مأمور رسیدگی می‌کند»)
        var sent = Enumerable.Range(Math.Max(1, at.Count - 7), Math.Min(7, at.Count - 1)).FirstOrDefault(k => W(k) == "مامور" && W(k - 1) is "را" or "رو", -1);
        var noun = sent > 0 ? sent : Enumerable.Range(Math.Max(0, at.Count - 4), Math.Min(4, at.Count)).LastOrDefault(k => W(k) is "انتخاب" or "تعیین" or "معرفی" or "مشخص" or "منصوب", -1);
        if (noun < 1 || noun == at.Count - 1 || sent < 0 && !Enumerable.Range(noun + 1, at.Count - noun - 1).All(k => Lexicon.Continuous.Contains(W(k)) || Lexicon.Finite.Contains(W(k)) || Lexicon.JoinedVerb(W(k)))) return null;
        var end = noun;
        // «کارشناس مسئول توسط رئیس اداره انتخاب می‌شود»
        if (W(at.Count - 1) is "شود" or "میشود" or "بشود" or "گردد" or "میگردد" or "بشه" or "میشه" or "شوند" or "میشوند")
        {
            end = Enumerable.Range(1, noun - 1).FirstOrDefault(k => W(k) == "توسط" || W(k) is "سوی" or "طرف" && W(k - 1) == "از", -1);
            if (end < 1) return null;
            if (W(end) != "توسط") end--;
        }
        // («دبیر جلسه را | مدیر واحد | تعیین می‌کند»)
        var object0 = Enumerable.Range(Math.Max(1, end - 6), Math.Min(6, end - 1)).LastOrDefault(k => W(k) is "را" or "رو" && !text.Tokens[at[k]].InParens, -1);
        var after = object0 > 0 && end == noun && sent < 0 && noun - object0 > 1;
        if (object0 > 0) end = object0;
        for (var s = end - 1; s >= Math.Max(0, end - 4); s--)
        {
            // («مسئول اقدام»: what they are to do is no information)
            if (s == end - 1 && s > 0 && object0 == end && W(s) is "اقدام" or "پیگیری" or "اجرا" or "رسیدگی" or "بازدید" or "ارزیابی" or "کارشناسی" or "بازرسی" or "ممیزی" or "تعمیر" or "نصب" && W(s - 1) == "مسوول") continue;
            if (text.Tokens[at[s]].Number || text.Tokens[at[s]].InParens || text.Tokens[at[s]].Quoted || W(s) is "و" or "یا" or "به" or "از" or "در" or "با" or "برای" or "که" or "تا" or "باید" or "هم" or "نیز" or "را" or "این" or "ان" or "همان" or "بر" or "طبق"
                || W(s) is "یکی" or "نفر" or "کسی" || s < end - 1 && text.Tokens[at[s + 1]].Comma || Lexicon.Data.Contains(W(s)) || Lexicon.Finite.Contains(W(s)) || Lexicon.Outside.Contains(W(s))) return null;
            // («کارشناسی را …»: one of them)
            // («دوره ارزیابی»، «زمان بازرسی»: the work, nobody)
            var some = s == end - 1 && W(s) is { Length: > 3 } w && w[^1] == 'ی' && !Lexicon.Calling(w) && Head(w[..^1]) && !(s > 0 && Lexicon.Data.Contains(W(s - 1))) && (w == "کارشناسی" || !Lexicon.Review.Contains(w) && !Lexicon.Work.Contains(w) && !Lexicon.WorkToo.Contains(w));
            // («یکی از کارشناسان را …»; «داوران را …» are several)
            var ofThem = s > 1 && W(s - 1) == "از" && W(s - 2) == "یکی";
            var head = ofThem && W(s).EndsWith("ان", StringComparison.Ordinal) && Head(W(s)[..^2]) ? W(s)[..^2] : ofThem ? Lexicon.Singular(W(s)) : W(s);
            if (!Head(head) && !some) continue;
            if (!ofThem && head is "کارشناسان" or "مدیران" or "مسوولین" or "متصدیان") return null;
            // («مدیر امور مشتریان | واحد مسئول را مشخص می‌کند»: a unit; «رئیس واحد | مسئول را …»: somebody)
            if (s > 0 && W(s) is "مسوول" or "متولی" && object0 == s + 1 && W(s - 1) is "واحد" or "اداره" or "بخش" or "شعبه" or "دایره" && !(s > 1 && (Lexicon.TitleHeads.Contains(W(s - 2)) || Lexicon.Calling(W(s - 2))))) return null;
            // («کارشناس مسئول»: one title)
            // («کارشناس | مسئول اقدام را مشخص می‌کند»: two people)
            if (s > 0 && W(s) is "مسوول" or "ناظر" or "ارشد" && (Lexicon.TitleHeads.Contains(W(s - 1)) || Lexicon.Calling(W(s - 1))) && !(W(s) == "مسوول" && object0 == s + 2 && W(s + 1) is "اقدام" or "پیگیری" or "اجرا" or "رسیدگی" or "بازدید" or "ارزیابی" or "کارشناسی" or "بازرسی" or "ممیزی" or "تعمیر" or "نصب")) s--;
            // («منشی مدیرعامل | برنده را انتخاب می‌کند»: whose secretary)
            if (s > 0 && Lexicon.Seconds.Contains(W(s - 1)) && Lexicon.Calling(W(s))) return null;
            // («مدیر تعیین می‌کند»: whoever chooses, unless they were just named)
            var one = ofThem ? s - 2 : s > 0 && W(s - 1) is "یک" ? s - 1 : s;
            // («خودرو و راننده را مشخص می‌کند»، «تاریخ و نام همکار جایگزین را مشخص می‌کند»: read together; «دو ضامن را معرفی می‌کند»: several)
            if (one > 2 && W(one - 1) is "نام" or "اسم" && (W(one - 2) == "و" || text.Tokens[at[one - 1]].Comma)) return null;
            if (one > 1 && (W(one - 1) == "و" || text.Tokens[at[one]].Comma) || one > 0 && (text.Tokens[at[one - 1]].Number || W(one - 1) is "دو" or "سه" or "چهار" or "چند")) return null;
            var opens = one == 0 || Enumerable.Range(0, one).All(k => W(k) is "و" or "سپس" or "بعد" or "یک" or "هم" or "نیز");
            // («کارمند | شعبه را انتخاب می‌کند …»: at the head of a sentence whoever asks is the one who chooses)
            if (one == 0 && object0 == s + 2 && W(s) is "کارمند" or "همکار" or "شخص" or "فرد" && W(s + 1) is "شعبه" or "واحد" or "اداره" or "بخش" && !text.Clauses.Any(x => x.Sentence == c.Sentence && x.Index < c.Index && !x.Headed)) return null;
            // («مدیر بازرگانی | طرح را انتخاب می‌کند»: the words after the head are all of one title, where nobody else chooses)
            for (var j = s + 1; j < end;)
                if (Math.Max(text.Starts(at[j], Lexicon.Offices), text.Starts(at[j], Lexicon.OfficeWords)) is > 0 and var office && j + office <= end) j += office;
                // («… را می‌نویسد و مسئول اقدام را مشخص می‌کند»)
                else if (j == s + 1 && object0 == j + 1 && W(s) == "مسوول" && W(j) is "اقدام" or "پیگیری" or "اجرا" or "رسیدگی" or "بازدید" or "ارزیابی" or "کارشناسی" or "بازرسی" or "ممیزی" or "تعمیر" or "نصب") j++;
                else if (W(j) is "مسوول" or "ارشد" or "اصلی" or "جدید" or "مربوطه" or "ناظر" || j == s + 1 && (W(j) is "پروژه" or "پرونده" or "شعبه" or "واحد" or "اداره" or "بخش" or "مناسب" or "دیگر" or "دیگری" || Lexicon.Fields.Contains(W(j)) || (!opens || after) && object0 > 0 && W(j).Length > 2 && !Lexicon.Work.Contains(W(j)))) j++;
                else return null;
            if (object0 < 0 && end == noun && (opens ? !(W(0) == "و" && one > 0) : s == one && W(s) is not ("جانشین" or "داور" or "ناظر" or "نماینده" or "مجری" or "ارزیاب" or "بازرس" or "راننده" or "کارشناس" or "مسوول"))) return null;
            var name = text.Raw(at[s], at[end - 1]);
            return (at[s], at[end - 1], some ? name.TrimEnd('ی', '\u200c') : ofThem ? $"{head} {(end - 1 > s ? text.Raw(at[s + 1], at[end - 1]) : "")}".TrimEnd() : name);
        }
        return null;

        static bool Head(string w) => Lexicon.TitleHeads.Contains(w) || Lexicon.Calling(w) || w is "راهنما" or "راننده" or "همکار" or "کارمند" or "کارپرداز" or "شخص" or "فرد";
    }

    public static IEnumerable<SaidLabel> Said(ProcessText text, Clause c, List<SaidActor> who)
    {
        var all = Read(text, c, who).ToList();
        // («کارمزد را محاسبه و مبلغ کارمزد را ثبت می‌کند»: what is reckoned is what is entered)
        all.RemoveAll(a => a.Options.Count == 0 && text.Word(a.To + 1) == "را" && text.Word(a.To + 2) is "محاسبه" or "حساب" or "براورد" && all.Any(b => b.From > a.To && ComposerText.Words(a.Label).All(ComposerText.Words(b.Label).Contains)));
        // («هزینه‌هایش را با تاریخ هزینه، شرح هزینه و مبلغ ثبت می‌کند»: what is told of them is what is entered)
        if (all.Count > 2 && all.OrderBy(a => a.From).First() is { Paper: false, YesNo: false, Options.Count: 0, Columns: null, From: >= 0 } things && ComposerText.Norm(things.Label) is var many0 && many0.Split(' ')[0] is not ("لیست" or "فهرست" or "جدول" or "ریز" or "صورت") && (many0.EndsWith(" ها", StringComparison.Ordinal) || many0.EndsWith("ها", StringComparison.Ordinal))
            && Enumerable.Range(things.To + 1, 3).FirstOrDefault(i => text.Word(i) is "را" or "رو", -1) is > 0 and var ra0 && text.Word(ra0 + 1) == "با" && all.All(a => a == things || a.From > ra0)) all.Remove(things);
        foreach (var said in all.Concat(Scanned(text, c, who, all)))
        {
            // («در کارکرد ثبت می‌کند»: where, not what)
            if (!said.Paper && said.From > 0 && said.From == said.To && text.Word(said.From - 1) == "در" && text.SentenceOf(said.From - 1) == text.SentenceOf(said.From) && Lexicon.Enter.Contains(text.Word(said.To + 1))) continue;
            var l = said.Paper || Attached(text, c, said, all) ? said with { Paper = true } : said;
            // («اداره حقوقی و اداره مالی هم‌زمان | نظرشان را می‌نویسند»: no information begins in the middle of a word)
            var from = l.From;
            while (from > 0 && from <= l.To && text.Joined(from) && l.From > 0 && ComposerText.Words(l.Label).FirstOrDefault() == ComposerText.Words(text.Raw(l.From, l.From)).FirstOrDefault()) from++;
            if (from == l.From) yield return l;
            else if (from <= l.To) yield return l with { From = from, Label = text.Raw(from, l.To) is var rest && Lexicon.Read(ComposerText.Words(rest).FirstOrDefault() ?? "") is "نظر" && from == l.To ? "نظر" : rest };
        }
    }

    /// <summary>Verbs that put a paper into the form.</summary>
    private static readonly HashSet<string> Attaching = Lexicon.Set("بارگذاری پیوست ضمیمه اسکن الصاق");

    /// <summary>First words of what is written down, never handed in as a paper.</summary>
    private static readonly HashSet<string> WrittenDown = Lexicon.Set("دلیل علت توضیح توضیحات ملاحظات یادداشت نظر نام اسم عنوان موضوع نوع شماره کد تاریخ مبلغ تعداد ساعت زمان مدت میزان مقدار نشانی ادرس تلفن موبایل ایمیل شناسه امتیاز نمره رتبه سطح اولویت درصد نرخ وضعیت نتیجه قیمت هزینه");

    /// <summary>«اساسنامه و آگهی تأسیس را بارگذاری می‌کند»: what is handed in is a paper, whatever it is called.</summary>
    private static bool Attached(ProcessText text, Clause c, SaidLabel l, List<SaidLabel> all)
    {
        if (l.Options.Count > 0 || l.YesNo || l.Person || l.List is not null || l.Unit is not null || text.Tokens[l.To].InParens || !Paper(l)) return false;
        for (var k = c.At.IndexOf(l.To) + 1; k > 0 && k < c.At.Count; k++)
        {
            var i = c.At[k];
            if (text.Tokens[i].InParens || all.Any(x => i >= x.From && i <= x.To)) continue;
            if (Attaching.Contains(text.Word(i))) return true;
            // («قرارداد را تنظیم و پیوست می‌کند»: made there, and handed in)
            if (Lexicon.Work.Contains(text.Word(i)) && k + 2 < c.At.Count && text.Word(c.At[k + 1]) == "و" && Attaching.Contains(text.Word(c.At[k + 2]))) return true;
            if (Lexicon.Enter.Contains(text.Word(i)) || Lexicon.Work.Contains(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i))) return false;
        }
        return false;
    }

    private static bool Paper(SaidLabel l) => ComposerText.Words(l.Label).Select(Lexicon.Read).FirstOrDefault() is { } first && !WrittenDown.Contains(first);

    /// <summary>«نامه وارده را اسکن و با شماره نامه، تاریخ و موضوع ثبت می‌کند»: the paper itself, beside what is written of it.</summary>
    private static IEnumerable<SaidLabel> Scanned(ProcessText text, Clause c, List<SaidActor> who, List<SaidLabel> all)
    {
        var at = c.At;
        // «… فرم رسید را امضا می‌کند و کارمند آن را اسکن و بارگذاری می‌کند»: what was just spoken of
        for (var r = 1; r + 1 < at.Count && all.Count == 0; r++)
            if (text.Word(at[r]) is "را" or "رو" && text.Word(at[r - 1]) is "ان" or "انها" && Attaching.Contains(text.Word(at[r + 1])) && Enumerable.Range(0, at[r - 1]).LastOrDefault(i => text.SentenceOf(i) == text.SentenceOf(at[r]) && text.PartOf(i) == text.PartOf(at[r]) && text.Word(i) is "را" or "رو" && !text.Tokens[i].InParens, -1) is > 0 and var told)
            {
                var from = told;
                while (from > 0 && told - from < 4 && text.SentenceOf(from - 1) == text.SentenceOf(told) && (!Lexicon.Finite.Contains(text.Word(from - 1)) || Lexicon.NounVerbs.Contains(text.Word(from - 1))) && !Lexicon.Continuous.Contains(text.Word(from - 1)) && !text.Tokens[from].Comma && text.Word(from - 1) is not ("و" or "به" or "از" or "در" or "با" or "باید" or "را" or "ان" or "این" or "هم") && !Lexicon.Jobs.Contains(text.Word(from - 1)) && !Lexicon.Outside.Contains(text.Word(from - 1)) && text.Starts(from - 1, Lexicon.Applicants) == 0) from--;
                if (from < told && List(text, [.. Enumerable.Range(from, told - from)]) is [{ Options.Count: 0, YesNo: false } it] && Lexicon.Read(ComposerText.Words(it.Label)[0]) is not ("درخواست" or "پرونده" or "تقاضا" or "موضوع") && Paper(it)) { yield return it with { Paper = true, From = at[r - 1], To = at[r - 1] }; yield break; }
            }
        for (var r = 1; r + 2 < at.Count; r++)
        {
            if (text.Word(at[r]) != "را" || !Attaching.Contains(text.Word(at[r + 1])) || text.Word(at[r + 2]) != "و" || all.Any(x => at[r - 1] >= x.From && at[r - 1] <= x.To)) continue;
            var from = r;
            while (from > 0 && r - from < 5 && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To) && text.Starts(at[from - 1], Lexicon.Leads) == 0 && !Lexicon.Finite.Contains(text.Word(at[from - 1])) && text.Word(at[from - 1]) is not ("را" or "به" or "از" or "در" or "با" or "ان" or "این" or "باید")) from--;
            foreach (var l in List(text, at.Skip(from).Take(r - from).ToList())) if (Paper(l)) yield return l with { Paper = true };
        }
    }

    private static IEnumerable<SaidLabel> Read(ProcessText text, Clause c, List<SaidActor> who)
    {
        // «رئیس اداره کارشناس مسئول را تعیین می‌کند»: a person is chosen there
        // «رئیس شعبه هر ماه فهرست کسری‌ها را ثبت می‌کند»: how often is no part of what
        for (var k = 0; k < c.At.Count; k++)
            // («سرپرست تا آخر هر ماه لیست … را وارد می‌کند»: until when)
            if ((k == 0 || who.Any(w => w.To == c.At[k] - 1)) && (text.Starts(c.At[k], Lexicon.Often) is > 0 and var each ? each : text.Word(c.At[k]) == "تا" && k + 1 < c.At.Count && text.Starts(c.At[k + 1], Lexicon.Days) is > 0 and var day ? day + 1 : text.Starts(c.At[k], Lexicon.Days)) is > 0 and var often && k + often < c.At.Count && text.Word(c.At[k + often]) is not ("را" or "رو" or "و")) { c = c.With([.. c.At.Take(k), .. c.At.Skip(k + often)]); break; }
        // («… و فرم «افتتاح» را پر می‌کند»: its name is no information)
        if (c.HasVerb && c.At.FindIndex(i => text.Word(i) is "فرم" && !text.Tokens[i].Quoted) is >= 0 and var itsName && itsName + 2 < c.At.Count && text.Tokens[c.At[itsName + 1]].Quoted && c.At.FindIndex(itsName + 1, i => !text.Tokens[i].Quoted) is > 0 and var itsRa && text.Word(c.At[itsRa]) is "را" or "رو"
            && c.At.Skip(itsRa + 1).All(i => text.Word(i) is "پر" or "تکمیل" or "می" or "کند" or "کنند" or "میکند" or "میکنند" or "کنه" or "میکنه" or "هم" or "باید" || Lexicon.Manner.Contains(text.Word(i)))
            && c.At.Take(itsName).All(i => text.Starts(i, Lexicon.Leads) > 0 || text.Word(i) is "یک" || who.Any(w => i >= w.From && i <= w.To))) return [];
        // («… فرم «پرداخت» را پر می‌کند: مبلغ، بابت، گیرنده»: whatever the form is said to hold is written in it)
        // (not a title's colon before it)
        if (c.HasVerb && c.At.Count > 5 && Enumerable.Range(4, c.At.Count - 4).FirstOrDefault(k => text.Tokens[c.At[k]].Colon && !text.Tokens[c.At[k]].InParens && text.Word(c.At[k - 1]) is "کند" or "کنند" or "میکند" or "میکنند" or "نماید" or "کنه" or "میکنه", -1) is > 3 and var lists && Enumerable.Range(Math.Max(0, lists - 4), Math.Min(4, lists)).FirstOrDefault(k => text.Word(c.At[k]) is "پر" or "تکمیل", -1) is > 1 and var fills
            && text.Word(c.At[fills - 1]) is "را" or "رو" && Enumerable.Range(Math.Max(0, fills - 14), Math.Min(14, fills)).Any(k => text.Word(c.At[k]) is "فرم" or "برگه" or "کاربرگ" or "پرسشنامه")
            && List(text, [.. c.At.Skip(lists)]) is { Count: > 0 } itsOwn) return Distinct(itsOwn);
        if (For(text, c, who) is { } without) c = without;
        if (By(text, c, who) is { } basis) c = basis;
        if (Appointed(text, c) is { } post) return [new SaidLabel(post.Name, [], null, false, post.From, post.To, Person: true)];
        // («… توسط کارشناس حقوقی ثبت می‌شود (مهلت: سه روز کاری)»: how long, no information)
        if (c.At.FindLastIndex(i => !text.Tokens[i].InParens) is > 0 and var plain && plain < c.At.Count - 1 && text.Durations.Any(d => d.From >= c.At[plain + 1] && d.To <= c.At[^1]) && !c.At.Skip(plain + 1).Any(i => text.Tokens[i].Comma || text.Word(i) is "و" or "یا")) c = c.With([.. c.At.Take(plain + 1)]);
        // («فایل پیدا شد یا نه (مهلت: ۴ ساعت کاری)»: the brackets are no part of the question)
        if (c.At.FindLastIndex(i => !text.Tokens[i].InParens) is > 1 and var last0 && last0 < c.At.Count - 1 && text.Word(c.At[last0]) is "نه" or "خیر" && text.Word(c.At[last0 - 1]) == "یا") c = c.With([.. c.At.Take(last0 + 1)]);
        var at = c.At;
        string W(int k) => k >= 0 && k < at.Count ? text.Tokens[at[k]].Word : "";
        // «کارمند شرح را ثبت می‌کند»: the one word that is also said of work itself («شرح کار»; not «متن را می‌نویسد», which is the draft)
        if (c.HasVerb && at.FindIndex(i => text.Word(i) is "را" or "رو" && !text.Tokens[i].InParens) is >= 1 and var lone0 && W(lone0 - 1) is "شرح" or "متن" && (lone0 == 1 || W(lone0 - 2) is "باید" or "هم" or "نیز" || who.Any(w => w.To == at[lone0 - 2]))
            && (Lexicon.Enter.Contains(W(lone0 + 1)) || W(lone0 - 1) == "شرح" && (W(lone0 + 1) is "نویسد" or "مینویسد" or "بنویسد" or "مینویسند" or "بنویسند" || W(lone0 + 1) == "می" && W(lone0 + 2) is "نویسد" or "نویسند")) && !at.Skip(lone0).Any(i => text.Word(i) is "با" or "شامل" || text.Tokens[i].Colon || text.Tokens[i].InParens))
            return [new SaidLabel(text.Raw(at[lone0 - 1], at[lone0 - 1]), [], null, false, at[lone0 - 1], at[lone0 - 1])];
        var found = new List<SaidLabel>();
        // «ثبت درخواست توسط کارمند (شرح تجهیزات، تعداد، علت نیاز)»، «خرید توسط مسئول تدارکات (شماره فاکتور)»
        if (!c.HasVerb && at.FindIndex(i => text.Tokens[i].InParens) is > 1 and var bracket && at.Skip(bracket).All(i => text.Tokens[i].InParens) && (who.Any(w => w.To == at[bracket] - 1) || W(bracket - 1) is "درخواست" or "فرم" or "تقاضا" || Lexicon.Enter.Contains(W(bracket - 1)) || Lexicon.Work.Contains(W(bracket - 1)) || Lexicon.WorkToo.Contains(W(bracket - 1)))
            && !at.Skip(bracket).SkipLast(text.Word(at[^1]) is "نه" or "خیر" && W(at.Count - 2) == "یا" ? 2 : 0).Any(i => text.Word(i) is "یا" or "مهلت" or "ظرف" or "حداکثر" or "نه" or "اختیاری" or "پیامک" or "ایمیل") && !text.Durations.Any(d => at.Skip(bracket).Contains(d.From))
            && List(text, at.Skip(bracket).ToList(), within: true) is { Count: > 0 } bracketed && bracketed.Any(l => l.YesNo || Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]))) return Distinct(bracketed);
        // «هر کارمند فرم خودارزیابی را پر می‌کند (اهداف، دستاوردها، نقاط قوت)»
        if (c.HasVerb && at.FindIndex(i => text.Tokens[i].InParens) is > 2 and var holds && at.Skip(holds).All(i => text.Tokens[i].InParens) && (Lexicon.Finite.Contains(W(holds - 1)) || Lexicon.JoinedVerb(W(holds - 1)) || Lexicon.Continuous.Contains(W(holds - 2))) && at.FindLastIndex(holds, i => text.Word(i) == "را" && !text.Tokens[i].InParens) is > 0 and var filled && filled < holds
            && Enumerable.Range(Math.Max(0, filled - 5), Math.Min(5, filled)).Any(k => W(k) is "فرم" or "فرمی" or "برگه" or "پرسشنامه" or "کاربرگ" || W(k) is "درخواست" or "درخواستش" or "تقاضا" or "شکایت" && !Lexicon.Data.Contains(W(k - 1))) && !at.Take(filled).Any(i => text.Word(i) is "با" or "شامل") && at.Skip(filled).Take(holds - filled).Any(i => text.Word(i) is "پر" or "تکمیل" or "ثبت" or "وارد")
            && List(text, at.Skip(holds).ToList(), within: true) is { Count: >= 1 } inForm && (inForm.Count > 1 || Lexicon.IsData([.. ComposerText.Words(inForm[0].Label).Select(Lexicon.Read)]) && !text.Durations.Any(d => at.Skip(holds).Contains(d.From)))) return Distinct(inForm);
        // «… خرابی را گزارش می‌دهد (شماره دستگاه، نوع خرابی: سخت‌افزاری یا نرم‌افزاری، شرح)»، «… حکم را صادر می‌کند (شماره حکم، تاریخ اجرا)»
        if (c.HasVerb && at.FindLastIndex(i => !text.Tokens[i].InParens) + 1 is > 1 and var written && written < at.Count - 2 && !text.Durations.Any(d => at.Skip(written).Contains(d.From)) && !at.Any(i => text.Word(i) is "پیامک" or "ایمیل" or "اطلاع" or "خبر")
            && List(text, at.Skip(written).ToList(), within: true) is { Count: >= 2 } ofIt && ofIt.Count(l => l.Options.Count >= 2 || l.YesNo || Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) * 2 >= ofIt.Count) return Distinct([.. Said(text, c.With([.. at.Take(written)]), who), .. ofIt]);
        // «… اعتبارسنجی می‌کند (نتیجه اعتبارسنجی)»، «… پرداخت می‌کند (شماره سند)»: one thing alone, which its first word says is information
        if (c.HasVerb && at.FindLastIndex(i => !text.Tokens[i].InParens) + 1 is > 1 and var after1 && after1 < at.Count - 1 && !at.Skip(after1).Any(i => text.Tokens[i].Number || text.Word(i) is "یا" or "فقط" or "اختیاری") && !text.Durations.Any(d => at.Skip(after1).Contains(d.From)) && !at.Any(i => text.Word(i) is "پیامک" or "ایمیل" or "اطلاع" or "خبر")
            && List(text, at.Skip(after1).ToList(), within: true) is [{ Options.Count: 0, YesNo: false } alone1] && ComposerText.Words(alone1.Label).Select(Lexicon.Read).ToArray() is { Length: >= 2 and <= 5 } named1 && Lexicon.Data.Contains(named1[0]) && !named1.Any(w => Lexicon.Finite.Contains(w) || Lexicon.Jobs.Contains(w)))
            return Distinct([.. Said(text, c.With([.. at.Take(after1)]), who), alone1]);
        // «رتبه اعتباری مشتری را وارد می‌کند (A، B، C یا D)»: the choices of the one thing entered
        if (c.HasVerb && at.FindLastIndex(i => !text.Tokens[i].InParens) + 1 is > 2 and var chosen1 && chosen1 < at.Count - 1 && !text.Durations.Any(d => at.Skip(chosen1).Contains(d.From)) && Inside(text, at.Skip(chosen1).ToList()) is { Options.Count: >= 2 } few && few.Options.All(o => ComposerText.Words(o) is { Length: <= 3 } w && !Lexicon.IsData(w))
            && Said(text, c.With([.. at.Take(chosen1)]), who).ToList() is { Count: > 0 } ofThem && ofThem.Count(l => l.Options.Count == 0 && !l.YesNo && !l.Person) is 1 && ofThem.FindIndex(l => l.Options.Count == 0 && !l.YesNo && !l.Person) is var lacks1) { ofThem[lacks1] = ofThem[lacks1] with { Options = few.Options }; return Distinct(ofThem); }
        // «کمیته رأی صادر می‌کند (تبرئه، تذکر، توبیخ)»: what is decided is one of them
        if (c.HasVerb && at.FindIndex(i => text.Tokens[i].InParens) is > 2 and var ways1 && at.Skip(ways1).All(i => text.Tokens[i].InParens) && Enumerable.Range(0, ways1).LastOrDefault(k => W(k) is "رای" or "نظر" or "اظهارنظر" or "نتیجه" or "تصمیم" or "وضعیت" or "رتبه" or "سطح" or "درجه" or "حکم" or "امتیاز", -1) is > 0 and var ruled && ways1 - ruled <= 5 && !at.Take(ways1).Any(i => text.Word(i) == "را")
            && Inside(text, at.Skip(ways1).ToList()) is { Options.Count: >= 2 } rulings && rulings.Options.All(o => !o.Any(char.IsDigit))) return [new SaidLabel(W(ruled) == "اظهارنظر" ? "نظر" : text.Raw(at[ruled], at[ruled]), rulings.Options, null, false, at[ruled], at[ruled])];
        // «واحد مربوطه را مشخص می‌کند»: which one
        if (c.HasVerb && at.FindIndex(i => text.Word(i) is "مربوط" or "مربوطه" or "مناسب" or "متناظر" or "موردنظر") is > 0 and var which && W(which - 1) is "واحد" or "شعبه" or "اداره" or "بخش" && W(which + 1) == "را" && at.Skip(which + 2).Any(i => text.Word(i) is "مشخص" or "تعیین" or "انتخاب" or "معرفی")) return [new SaidLabel(text.Raw(at[which - 1], at[which]), [], null, false, at[which - 1], at[which])];
        // what is after «…: » is what the verb before it gives
        var stop0 = Enumerable.Range(1, Math.Max(0, at.Count - 1)).FirstOrDefault(k => text.Tokens[at[k]].Colon && !text.Tokens[at[k]].InParens && (Lexicon.Finite.Contains(W(k - 1)) || Lexicon.JoinedVerb(W(k - 1)) || (k > 1 && Lexicon.Continuous.Contains(W(k - 2)))), at.Count);
        var noun = VerbNounAt(text, stop0 == at.Count ? c : c.With([.. at.Take(stop0)]));
        // «برنامهٔ اصلاحی را بنویسد»: the verb itself enters it
        // «تاریخ اجرا را می‌زند»، «فایل حکم را می‌گذارد»
        var close = at.FindLastIndex(i => !text.Tokens[i].InParens);
        // «کد کارت را می‌زند تو سیستم»: where, said after the verb
        if (close > 3 && W(close - 1) == "در" && text.Tokens[at[close - 1]].Before.Length == 0 && (Lexicon.JoinedVerb(W(close - 2)) || Lexicon.Finite.Contains(W(close - 2)) || Lexicon.Continuous.Contains(W(close - 3)))) close -= 2;
        var puts = close > 1 && (W(close) is "میزنه" or "بزنه" or "میذاره" or "بذاره" or "میزند" or "میزنن" or "بزنن" or "بذارن" or "میذارن" or "بگذارد" or "بگذارند" or "میگذارند" or "میگذارد" or "بزند" || (W(close) is "زند" or "گذارند" or "گذارد" or "زنه" or "زنن" or "ذاره" or "ذارن" && W(close - 1) == "می"))
                   && ((close - (W(close - 1) == "می" ? 2 : 1)) is var ra0 && (W(ra0) == "را" || W(ra0) is "هم" or "نیز" && W(ra0 - 1) == "را") || (W(close) is "گذارد" or "بگذارد" or "گذارند" or "بگذارند" && at.Any(i => text.Word(i) == "را")));
        var writes = puts || at.Any(i => text.Word(i) is "نویسد" or "بنویسد" or "مینویسد" or "بنویسن" or "بنویسه" or "مینویسه" or "نویسند" or "مینویسن" or "مینویسند" or "بنویسند" or "نویسیم" or "نویسه" or "نویسن");
        var sends = at.Any(i => text.Word(i) is "بفرستد" or "فرستد" or "میفرستد" or "بفرسته" or "میفرسته" or "بفرستند") && Enumerable.Range(1, at.Count - 1).FirstOrDefault(k => W(k) == "را", -1) is > 0 and var given
            && Enumerable.Range(0, given).Count(k => Lexicon.Data.Contains(W(k)) && (k == 0 || text.Tokens[at[k]].Comma || W(k - 1) is "و" || who.Any(w => at[k - 1] == w.To))) >= 2;
        // «اداره حقوقی … را می‌خواند و نظر حقوقی می‌دهد»
        if (c.HasVerb && !at.Any(i => text.Word(i) == "را") && close > 1 && W(close) is "دهد" or "دهند" or "بدهد" or "بدهند" or "میده" or "بده" or "بدن" or "میدن" or "میدهد" or "میدهند" && at.FindLastIndex(i => text.Word(i) is "نظر" or "گزارش" or "پاسخ" or "امتیاز" or "نمره" or "رتبه") is >= 0 and var gives && Enumerable.Range(gives, close - gives).Count(k => !text.Tokens[at[k]].InParens) is >= 1 and <= 4)
        {
            // («امتیاز (۱ تا ۱۰۰) می‌دهد»: from where to where is no part of its name)
            var said1 = at.Skip(gives).Where(i => !text.Tokens[i].InParens).TakeWhile(i => !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.JoinedVerb(text.Word(i))).ToList();
            // («واحدهای ذی‌نفع نظر بدهند»: what they think, no information of its own)
            var several = W(close) is "بدهند" or "بدن" or "میدن" or "میدهند" && said1 is [var only1] && text.Word(only1) is not ("امتیاز" or "نمره" or "رتبه");
            if (!several && said1.Count is >= 2 and <= 4 || !several && said1 is [var opinion] && (text.Word(opinion) is "نظر" or "امتیاز" or "نمره" or "رتبه" || text.Word(opinion) == "گزارش" && who.Count > 0 && who.All(w => w.Actor.Kind != ActorKinds.Initiator) && !at.Any(i => text.Word(i) is "به" or "تلفنی" or "شفاهی" or "که") || text.Word(opinion) == "پاسخ" && !at.Any(i => text.Word(i) is "به" or "تلفن" or "زنگ")))
            {
                var within1 = Limits(text, [.. at.Where(i => i > said1[^1] && text.Tokens[i].InParens).TakeWhile(i => text.Tokens[i].InParens)]);
                // «امتیاز فنی (۰ تا ۵۰) و امتیاز اقتصادی (۰ تا ۵۰) می‌دهد»: a mark for each; «نظر کارشناسی و امتیاز (۱ تا ۱۰) می‌دهد»: an opinion and a mark
                var begins = who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < gives).DefaultIfEmpty(-1).Max() + 1;
                if (at.FindIndex(begins, i => text.Word(i) is "امتیاز" or "نمره" or "رتبه" or "نظر" && !text.Tokens[i].InParens) is >= 0 and var mark && mark < gives && List(text, at.Skip(mark).Take(at.IndexOf(at.Last(i => i <= said1[^1] || text.Tokens[i].InParens && i < at[close])) - mark + 1).ToList()) is { Count: > 1 } marks && marks.All(l => ComposerText.Words(l.Label)[0] is "امتیاز" or "نمره" or "رتبه" or "نظر")) return marks;
                return [new SaidLabel(text.Raw(said1), [], null, false, said1[0], said1[^1], Min: within1?.Min, Max: within1?.Max)];
            }
        }
        // «متقاضی آدرس ملک، متراژ و سند را می‌دهد»: several things, the first of them information
        if (c.HasVerb && W(close) is "دهد" or "دهند" or "بدهد" or "بدهند" or "میده" or "بده" or "بدن" or "میدهد" && at.FindLastIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens) is > 2 and var ra2 && close - ra2 <= 2 && (close == ra2 + 1 || W(ra2 + 1) == "می")
            && Past(text, at, Math.Max(0, who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < ra2).DefaultIfEmpty(-1).Max() + 1)) is var from2 && from2 < ra2 && Lexicon.Data.Contains(W(from2)) && at.Skip(from2 + 1).Take(ra2 - from2 - 1).Any(i => text.Tokens[i].Comma && !text.Tokens[i].InParens || text.Word(i) == "و") && !at.Take(ra2).Any(i => text.Word(i) is "به" or "برای" or "از"))
            // («سند»، «کارت ملی»: the papers themselves)
            return [.. List(text, at.Skip(from2).Take(ra2 - from2).ToList()).Select(l => l is { Options.Count: 0, YesNo: false } && ComposerText.Words(l.Label).Select(Lexicon.Read).ToList() is { Count: > 0 } w && (w[0] == "سند" || Lexicon.Paper(w[0], w.Count > 1 ? w[1] : "")) ? l with { Paper = true } : l)];
        // «منابع انسانی اسم نیروهای آن روز را بدهد»، «لیست حاضران را می‌دهد»: so is what somebody gives, to nobody in particular
        if (c.HasVerb && W(close) is "دهد" or "دهند" or "بدهد" or "بدهند" or "میده" or "بده" or "بدن" or "میدهد" && at.FindLastIndex(i => text.Word(i) == "را") is > 0 and var ra1 && close - ra1 <= 2 && (close == ra1 + 1 || W(ra1 + 1) == "می")
            && Past(text, at, Math.Max(0, who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < ra1).DefaultIfEmpty(-1).Max() + 1)) is var from1 && at.FindIndex(from1, i => text.Word(i) is "نام" or "اسم" or "اسامی" or "لیست" or "فهرست" or "شماره" or "کد" or "امار" or "رای" or "نظر" or "تاریخ" or "مبلغ" or "قیمت" or "گزارش" or "امتیاز" or "نمره" or "رتبه") is >= 0 and var given0
            && given0 < ra1 && given0 - from1 <= 1 && ra1 - given0 <= 6 && !at.Take(ra1).Any(i => text.Word(i) is "به" or "برای" or "از"))
            return List(text, at.Skip(given0).Take(ra1 - given0).ToList());
        // «به هر درخواست یک کد پرونده می‌دهد»: what it is given is written down
        if (c.HasVerb && !at.Any(i => text.Word(i) == "را") && W(close) is "دهد" or "دهند" or "بدهد" or "میده" or "بده" or "میدهد" or "دهیم" && at.FindIndex(i => text.Word(i) == "یک" && text.Word(i + 1) is "کد" or "شماره" or "شناسه" or "امتیاز" or "نمره" or "رتبه") is >= 0 and var one1)
        {
            var given1 = at.Skip(one1 + 1).TakeWhile(i => !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.JoinedVerb(text.Word(i))).ToList();
            if (given1.Count is >= 1 and <= 4) return [new SaidLabel(text.Raw(given1), [], null, false, given1[0], given1[^1])];
        }
        // «خود کارمند مدارک تکمیلی را می‌فرستد»: papers given, to nobody in particular
        sends |= !at.Any(i => text.Word(i) is "به" or "نزد" || text.Word(i) == "برای" && text.Word(i + 1) is not ("دریافت" or "گرفتن" or "اخذ" or "انجام" or "ثبت" or "درخواست")) && Enumerable.Range(1, Math.Max(0, at.Count - 1)).FirstOrDefault(k => W(k) == "را", -1) is > 0 and var papers
            && Enumerable.Range(papers + 1, at.Count - papers - 1).Any(k => W(k) is "فرستد" or "میفرستد" or "بفرستد" or "میفرسته" or "بفرسته" or "ارسال" or "اورد" or "بیاورد" or "بیاره" or "تحویل" or "ارایه")
            && Enumerable.Range(0, papers).LastOrDefault(k => W(k) is "مدارک" or "مدرک" or "مستندات" or "تصویر" or "عکس" or "فایل" or "اسکن" || k < papers - 1 && W(k) is "گزارش" or "برنامه" or "فهرست" or "لیست" or "نقشه" && !who.Any(w => at[k] >= w.From && at[k] <= w.To), -1) is >= 0 and var paper && papers - paper <= 4;
        // («ارباب رجوع برای دریافت وام مدارکش را تحویل می‌دهد»: the papers, not what for)
        if (sends && at.FindIndex(i => text.Word(i) == "برای") is >= 0 and var what && at.FindIndex(what, i => text.Word(i) is "مدارک" or "مدرک" or "مستندات") is > 0 and var given2 && at.FindIndex(given2, i => text.Word(i) == "را") is > 0 and var until2) return List(text, at.Skip(given2).Take(until2 - given2).ToList());
        // «نوع درخواست (عادی، فوری) را انتخاب می‌کند»: its choices are said
        var selects = noun > 0 && W(noun) == "انتخاب" && (at.Any(i => text.Tokens[i].InParens)
            // «هر کارمند نام دوره و تاریخ مورد نظرش را انتخاب می‌کند»
            || at.FindIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens) is > 1 and var chosen0 && (Enumerable.Range(1, chosen0 - 1).Any(k => text.Tokens[at[k]].Comma) && Enumerable.Range(0, chosen0).Any(k => W(k) is "مبلغ" or "کالا" or "طرح" or "خدمت" or "محصول") || Enumerable.Range(0, chosen0).Any(k => W(k) is "نام" or "تاریخ" or "ساعت" or "نوع" or "شماره" or "عنوان" or "تعداد" or "روش" or "مدت" && !who.Any(w => at[k] >= w.From && at[k] <= w.To))));
        var enters = writes || sends || (noun >= 0 && (Lexicon.Enter.Contains(W(noun)) || selects || W(noun) is "اسکن" or "اماده" or "ارسال" or "ایجاد" or "تنظیم" or "تهیه" or "درخواست" or "تدوین" or "گزارش" or "حساب" or "محاسبه"
            || W(noun) is "تعریف" or "مطرح" or "پیشنهاد" or "تشکیل" or "باز" or "شروع" or "اغاز" && at.FindIndex(i => text.Word(i) == "با") is > 0 and var with1 && (at.Skip(with1).Any(i => text.Tokens[i].Comma) || W(noun) is "تشکیل" or "باز" && Lexicon.Data.Contains(W(with1 + 1))))) || !c.HasVerb;

        // «عنوان، سؤالات و تاریخ پایان نظرسنجی را تعریف می‌کند»: several things, one of them information
        var defines = noun > 1 && W(noun) is "امتیاز" or "نمره" or "امتیازدهی" && W(noun - 1) == "را" || noun > 1 && W(noun) is "تعریف" or "تدوین" or "طراحی" or "پیشنهاد" or "معرفی" && W(noun - 1) == "را" && Enumerable.Range(1, noun - 1).Any(k => text.Tokens[at[k]].Comma || W(k) == "و") && Enumerable.Range(0, noun - 1).Any(k => Lexicon.Data.Contains(W(k)) && !who.Any(w => at[k] >= w.From && at[k] <= w.To));
        enters |= defines;
        // «هر شعبه درخواست خود را با تاریخ مراسم، … می‌فرستد»
        enters |= at.Any(i => text.Word(i) is "بفرستد" or "فرستد" or "میفرستد" or "بفرسته" or "میفرسته" or "بفرستند" or "فرستند") && Enumerable.Range(1, at.Count - 1).FirstOrDefault(k => W(k) == "را", -1) is > 0 and var asked1
            && Enumerable.Range(Math.Max(0, asked1 - 3), Math.Min(3, asked1)).Any(k => W(k) is "درخواست" or "فرم" or "تقاضا") && at.Skip(asked1 + 1).Any(i => text.Word(i) == "با");

        // «سطح خطر را تعیین می‌کند: کم، متوسط یا زیاد»: the choices of what is entered
        if (at.FindIndex(1, i => text.Tokens[i].Colon && !text.Tokens[i].InParens) is > 2 and var colon && enters && Enumerable.Range(0, colon).LastOrDefault(k => W(k) == "را", -1) is > 0 and var before && Choices(text, at.Skip(colon).ToList()) is { Count: >= 2 } said0
            && said0.All(o => ComposerText.Words(o) is { Length: <= 2 } w && !Lexicon.Data.Contains(w[0])))
        {
            var from = before;
            while (from > 0 && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To) && W(from - 1) is not ("به" or "از" or "در" or "و" or "باید") && !(W(from - 1) == "کاری" && OfTime(W(from - 2))) && !text.Tokens[at[from - 1]].Number) from--;
            var one = List(text, at.Skip(from).Take(before - from).ToList());
            if (one.Count == 1) return [one[0] with { Options = said0 }];
        }

        // «… : شماره چک، مبلغ، …» and «شامل …»
        var lead = who.Count > 0 && at.Count > 0 && who[0].From == at[0] ? at.IndexOf(who[0].To) + 1 : -1;
        for (var k = 1; k < at.Count; k++)
            // («… را ثبت می‌کند (مهلت: ۲ روز)»)
            // («نوع مرخصی (کشویی: استحقاقی، استعلاجی)، از تاریخ و … را ثبت می‌کند»: the choices of one of them)
            // («نظام پیشنهادات: هر همکاری پیشنهاد خود را با عنوان، … ثبت می‌کند»: a title, then whoever does it)
            if (text.Tokens[at[k]].Colon && k != lead && !who.Any(w => w.From == at[k] && w.Part == SaidActor.Subject) && !(text.Tokens[at[k]].InParens && (FieldRule.Of(text, Bracket(text, at, k)) is not null || text.Durations.Any(d => d.From == at[k]) || Enumerable.Range(Math.Max(0, k - 2), Math.Min(2, k)).Any(j => W(j) is "گزینه" or "گزینهها" or "انتخاب" or "مقادیر" or "حالت" or "حالات"))))
            {
                var rest = at.Skip(k).ToList();
                found.AddRange(List(text, rest.Any(i => text.Word(i) == "را" && !text.Tokens[i].InParens) ? Until(text, rest) : rest));
                return Distinct(found);
            }
        for (var k = 0; k < at.Count; k++)
            // («با مشخصات فنی و قیمت»: «مشخصات فنی» is one of them)
            if (text.Starts(at[k], Lists) is > 0 and var n && !(W(k) == "با" && W(k + 1) is "مشخصات" or "اطلاعات" && n == 2 && k + 2 < at.Count && !text.Tokens[at[k + 2]].Colon && !Lexicon.Data.Contains(W(k + 2)) && W(k + 2) is not ("زیر" or "ذیل" or "لازم" or "کامل" or "مربوط")))
            {
                var listed0 = Until(text, at.Skip(k + n).ToList());
                // «با وارد کردن نام و شماره حساب | درخواست را ثبت می‌کند»، «شامل نام و تاریخ شروع | توسط مشتری تکمیل می‌شود»
                if (listed0.FindIndex(i => text.Word(i) == "توسط") is > 0 and var by) listed0 = listed0.Take(by).ToList();
                // («فرمی شامل نشانی و مبلغ درخواست را پر می‌کند»: the form is what is filled)
                else if (listed0.Count > 2 && at.IndexOf(listed0[^1]) + 1 is var next && W(next) == "را" && text.Word(listed0[^1]) is "درخواست" or "فرم" or "خود" or "پرونده" or "تقاضا" && !(k > 0 && W(k - 1) is "فرم" or "فرمی" && Lexicon.Data.Contains(text.Word(listed0[^2])))) { if (text.Word(listed0[^1]) == "خود") listed0.RemoveAt(listed0.Count - 1); listed0.RemoveAt(listed0.Count - 1); }
                // («پیش‌نویس تغییرات را با ذکر دلیل بارگذاری می‌کند»: the paper is uploaded, too)
                // (not when all that is told of it follows: «پیش‌نویس قرارداد را با موضوع، متن و …»)
                if (noun > 0 && W(noun) is "بارگذاری" or "پیوست" or "ضمیمه" && k > 1 && W(k - 1) == "را" && List(text, listed0).Count == 1)
                {
                    var paper1 = Math.Max(0, who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < k).DefaultIfEmpty(-1).Max() + 1);
                    found.AddRange(List(text, at.Skip(paper1).Take(k - 1 - paper1).ToList()).Where(l => ComposerText.Words(l.Label).Length <= 5));
                }
                found.AddRange(List(text, listed0));
                if (found.Count > 0) return Distinct(found);
            }

        // «نگاه می‌کند چک برگشتی دارد یا نه»، «بررسی می‌کند که حساب باز است یا نه»: a yes/no
        // «… نگاه می‌کند | چک برگشتی دارد یا نه»: the question alone
        if (at.Count is >= 4 and <= 10 && W(at.Count - 2) == "یا" && W(at.Count - 1) is "نه" or "خیر" && who.Count == 0 && !at.SkipLast(3).Any(i => Lexicon.Finite.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i)) || Lexicon.Continuous.Contains(text.Word(i))))
        {
            var q = at.SkipLast(2).SkipWhile(i => text.Word(i) is "که" or "ایا" or "ببیند" or "ببینه" or "ببینند" or "ببینن" or "بنویسد" or "بگوید" or "و" or "این" or "اینکه").ToList();
            if (q.Count > 1) return [new SaidLabel(Written(text, q), [], null, false, q[0], q[^1], YesNo: true)];
        }
        if (at.Count > 5 && W(at.Count - 2) == "یا" && W(at.Count - 1) is "نه" or "خیر" && Enumerable.Range(1, at.Count - 4).LastOrDefault(k => W(k) is "کند" or "کنه" or "میکنه" or "میکند" or "دهد" or "که" or "ببینه" or "ببیند", -1) is > 0 and var asks && at.Count - asks - 3 is >= 2 and <= 8)
        {
            var q = at.Skip(asks + 1).Take(at.Count - asks - 3).SkipWhile(i => text.Word(i) is "ببیند" or "ببینه" or "ببینند" or "ببینن" or "ایا").ToList();
            return [new SaidLabel(Written(text, q), [], null, false, q[0], q[^1], YesNo: true)];
        }
        // «مشخص می‌کند که مشتری مراجعه کرده یا نه»
        if (Enumerable.Range(0, at.Count).FirstOrDefault(k => W(k) == "که", -1) is >= 0 and var that && at.Count > that + 2 && W(at.Count - 2) == "یا" && W(at.Count - 1) is "نه" or "خیر")
            return [new SaidLabel(Written(text, at.Skip(that + 1).Take(at.Count - that - 3).ToList()), [], null, false, at[that + 1], at[^3], YesNo: true)];

        // «رئیس شعبه از کار رضایت داشت یا نه را اعلام می‌کند»
        if (c.HasVerb && Enumerable.Range(2, Math.Max(0, at.Count - 4)).FirstOrDefault(k => W(k) == "یا" && W(k + 1) is "نه" or "خیر" && W(k + 2) is "را" or "رو", -1) is > 0 and var either)
        {
            var q = at.Skip(who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < either).DefaultIfEmpty(-1).Max() + 1).ToList();
            q = [.. q.Take(q.IndexOf(at[either])).SkipWhile(i => text.Word(i) is "که" or "این" or "اینکه" or "ایا" or "باید" or "و")];
            if (q.Count is > 1 and <= 9 && !q.Any(i => text.Tokens[i].Comma)) return [new SaidLabel(Written(text, q), [], null, false, q[0], q[^1], YesNo: true)];
        }

        // «اعضا حضور خود را اعلام می‌کنند»: whether they come
        if (c.HasVerb && noun > 2 && W(noun) is "اعلام" or "مشخص" or "تایید" && W(noun - 1) is "را" or "رو" && at.FindIndex(i => text.Word(i) is "حضور" or "امادگی" or "تمایل" || text.Word(i) == "شرکت" && text.Word(i + 1) is "خود" or "خودش" or "خودشان" or "در" or "یا") is >= 0 and var comes && comes < noun - 1
            && Past(text, at, Math.Max(0, who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < comes).DefaultIfEmpty(-1).Max() + 1)) == comes && at.Skip(comes + 1).Take(noun - 2 - comes).All(i => text.Word(i) is "یا" or "عدم" or "خود" or "خودش" or "خودشان" or "حضور" or "در" or "جلسه" or "شرکت" or "تمایل" or "امادگی" or "دوره" or "مراسم") && !who.Any(w => at[comes] >= w.From && at[comes] <= w.To))
            return [new SaidLabel(text.Raw(at[comes], at[comes]), [], null, false, at[comes], at[comes], YesNo: true)];

        // «نام رسانه، موضوع مصاحبه … و این را که موضوع مربوط به مشتریان است یا نه ثبت می‌کند»
        if (Enumerable.Range(1, Math.Max(0, at.Count - 5)).FirstOrDefault(k => W(k) == "این" && W(k + 1) == "را" && W(k + 2) == "که", -1) is > 0 and var whether && Enumerable.Range(whether + 3, at.Count - whether - 3).FirstOrDefault(k => W(k) == "یا" && W(k + 1) is "نه" or "خیر", -1) is > 0 and var or0)
        {
            var from = who.Select(w => at.IndexOf(w.To)).Where(x => x >= 0 && x < whether).DefaultIfEmpty(-1).Max() + 1;
            var listed = List(text, at.Skip(from).Take(whether - from).ToList());
            var asked = at.Skip(whether + 3).Take(or0 - whether - 3).ToList();
            if (asked.Count > 0) listed.Add(new SaidLabel(Written(text, asked), [], null, false, asked[0], asked[^1], YesNo: true));
            return Distinct(listed);
        }

        // «فرمی پر می‌کند که شماره کلید، نام تحویل‌گیرنده و … در آن است»
        if (at.Count > 5 && Enumerable.Range(1, at.Count - 2).FirstOrDefault(k => W(k) == "که" && Enumerable.Range(0, k).Any(j => W(j) is "فرمی" || W(j) == "فرم" && !who.Any(w => w.From > at[j] && w.From < at[k])), -1) is > 0 and var form)
        {
            var end = Enumerable.Range(form + 1, at.Count - form - 1).FirstOrDefault(k => W(k) is "در" or "داخل" or "توی" or "را" or "دارد" or "داره" && !text.Tokens[at[k]].InParens, at.Count);
            // («یک فرم می‌خواهیم که کارمند علت درخواست را بنویسد»: read as any other object)
            var object1 = end < at.Count && W(end) == "را" && (writes || puts || at.Skip(end + 1).Take(4).Any(i => Lexicon.Enter.Contains(text.Word(i))));
            var held = object1 ? [] : List(text, at.Skip(form + 1).Take(end - form - 1).ToList());
            if (held.Count > 0) return Distinct(held);
        }

        // «شماره صندوق و مبلغ ودیعه توسط ایشان درج می‌گردد»: the subject of a passive entering verb
        if (c.HasVerb && !at.Any(i => text.Word(i) == "را" && !text.Tokens[i].InParens && !who.Any(w => i >= w.From && i <= w.To)) && noun > 0 && (Lexicon.Enter.Contains(W(noun)) || W(noun) is "نوشته" or "پرسیده" or "گرفته") && W(at.Count - 1) is "شود" or "گردد" or "میشود" or "میگردد" or "گردند" or "شوند" or "بشه" or "بشود" or "میشه" or "بشن")
        {
            // «توسط … تنظیم و فایل قرارداد بارگذاری می‌گردد»: after the first of two joined verbs
            var begin = Enumerable.Range(1, noun - 1).LastOrDefault(k => W(k) == "و" && Lexicon.Work.Contains(W(k - 1)) && !(k > 1 && (Lexicon.Data.Contains(W(k - 2)) && !who.Any(w => at[k - 2] == w.To) || Lexicon.Paired(W(k - 2), W(k - 1)))), -1) + 1;
            // («در گام بعد شماره پیگیری توسط … ثبت می‌شود»)
            if (begin == 0) while (begin < noun && text.Starts(at[begin], Lexicon.Leads) is > 0 and var opens && begin + opens < noun && !(W(begin) == "خلاصه" && !text.Tokens[at[begin + 1]].Comma)) begin += opens;
            var stop = Enumerable.Range(begin, noun - begin).LastOrDefault(k => W(k) == "توسط", noun);
            if (stop == noun && noun - begin > 3 && W(noun - 2) == "در" && W(noun - 1) is "ان" or "این" or "سامانه" or "سیستم" or "فرم" or "پرونده" or "دفتر") stop = noun - 2;
            var from = stop;
            // «در درخواست می‌بایست ماه، تعداد ساعات و … درج گردد»
            var must = Enumerable.Range(0, noun).LastOrDefault(k => W(k) is "باید" or "بایست" or "میبایست" or "بایستی", -1);
            if (must >= 0 && stop - must > 1 && !who.Any(w => at[must] < w.From)) from = must + 1;
            else while (from > begin && (!(W(from - 1) is "توسط" or "به" or "از" or "تا" or "در") || (W(from - 1) == "به" && from > 1 && W(from - 2) is "رسیدگی" or "پاسخ" or "نیاز" or "دسترسی" or "اعتراض" or "تمایل" or "علاقه")) && !(W(from - 1) == "و" && from > 1 && Lexicon.Work.Contains(W(from - 2)) && !(from > 2 && (Lexicon.Data.Contains(W(from - 3)) || Lexicon.Paired(W(from - 3), W(from - 2))))) && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To)) from--;
            // «باید پرسش‌های خبرنگار گرفته و در پرونده نوشته شود»: the first of the two verbs is no part of it
            var till = Enumerable.Range(from, Math.Max(0, stop - from)).FirstOrDefault(k => k > from && W(k) is "گرفته" or "تهیه" or "جمع" or "دریافت" && W(k + 1) == "و" && W(k + 2) is "در" or "به", stop);
            var said = List(text, at.Skip(from).Take(till - from).ToList());
            if (said.Any(l => l.Options.Count >= 2 || Lexicon.Data.Contains(ComposerText.Words(l.Label).FirstOrDefault() ?? ""))) return Distinct(said);
        }

        // «قرارداد توسط اداره حقوقی تنظیم و پس از امضا بارگذاری می‌شود»: what the clause is about is what is uploaded
        if (c.HasVerb && noun > 2 && Attaching.Contains(W(noun)) && W(at.Count - 1) is "شود" or "گردد" or "میشود" or "میگردد" or "بشود" or "میشه" or "بشه" && !at.Any(i => text.Word(i) is "را" or "رو") && at.FindIndex(i => text.Word(i) == "توسط") is > 0 and <= 5 and var byWhom)
        {
            var from = 0;
            while (from < byWhom && text.Starts(at[from], Lexicon.Leads) is > 0 and var opens2) from += opens2;
            var paper3 = List(text, at.Skip(from).Take(byWhom - from).ToList());
            if (paper3 is [{ Options.Count: 0, YesNo: false } it] && ComposerText.Words(it.Label) is { Length: <= 4 } w3 && Lexicon.Read(w3[0]) is not ("درخواست" or "فرم" or "پرونده" or "تقاضا" or "موضوع") && Paper(it)) return [it with { Paper = true }];
        }

        // «متن ویرایش‌شده در پرونده بیاید»
        if (c.HasVerb && !at.Any(i => text.Word(i) == "را") && W(at.Count - 1) is "بیاید" or "بیاد" or "اید" or "میاد" or "باشد" or "باشه" or "گیرد" or "بگیرد" && at.FindIndex(1, i => text.Word(i) == "در") is > 0 and var inside && W(inside + 1) is "پرونده" or "سامانه" or "سیستم" or "فرم" && at.Count - inside <= 5
            && List(text, at.Take(inside).ToList()).Where(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])).ToList() is { Count: > 0 } kept0) return Distinct(kept0);

        // «ثبت شماره سند با اداره مالی است»، «ورود تاریخ پرداخت بر عهدهٔ … است»
        if (c.HasVerb && W(at.Count - 1) is "است" or "هست" or "باشد" or "باشه" or "میباشد" && who.FirstOrDefault(w => w.Part is SaidActor.With or SaidActor.By) is { } charged && Enumerable.Range(0, Math.Max(0, at.IndexOf(charged.From))).FirstOrDefault(k => Lexicon.Enter.Contains(W(k)) || W(k) == "ورود", -1) is >= 0 and var entering
            && text.OnlyLeads(at.Take(entering).Where(i => text.Word(i) is not ("کار" or "مسوولیت" or "وظیفه")).ToList()))
        {
            var upto = at.IndexOf(charged.From);
            while (upto > entering + 1 && W(upto - 1) is "با" or "عهده" or "بر" or "به" or "کار" or "وظیفه" or "دست") upto--;
            var kept = List(text, at.Skip(entering + 1).Take(upto - entering - 1).ToList());
            if (kept.Any(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]))) return Distinct(kept);
        }

        // «مسئولیت شمارش و درج موجودی خزانه بر عهدهٔ … است»
        if (at.FindIndex(i => text.Word(i) == "عهده") is > 2 and var duty && Enumerable.Range(0, duty).LastOrDefault(k => Lexicon.Enter.Contains(W(k)), -1) is >= 0 and var enter && duty - enter > 2)
        {
            var held = List(text, at.Skip(enter + 1).Take(duty - enter - 2).ToList());
            if (held.Any(l => Lexicon.Data.Contains(ComposerText.Words(l.Label).FirstOrDefault() ?? ""))) return Distinct(held);
        }

        // «تاریخ شروع، شرح کارهایی که انجام می‌دهد و شماره تماسش را بنویسد»: words about one of a list
        if (c.HasVerb && Enumerable.Range(2, Math.Max(0, at.Count - 5)).FirstOrDefault(k => W(k) == "که" && W(k - 1) is { Length: > 3 } of1 && of1.EndsWith('ی') && !who.Any(w => at[k - 1] >= w.From && at[k - 1] <= w.To), -1) is > 0 and var aside1
            && Enumerable.Range(aside1 + 1, at.Count - aside1 - 1).FirstOrDefault(k => Lexicon.Finite.Contains(W(k)) || Lexicon.JoinedVerb(W(k)) || Lexicon.Continuous.Contains(W(k - 1)), -1) is > 0 and var past1 && past1 < at.Count - 3
            && (W(past1 + 1) == "و" || text.Tokens[at[past1 + 1]].Comma) && at.Skip(past1 + 1).Any(i => text.Word(i) == "را") && at.Take(aside1).Any(i => text.Tokens[i].Comma || text.Word(i) == "و"))
            return Distinct([.. Said(text, c.With([.. at.Take(aside1), .. at.Skip(past1 + 1)]), who).Select(l => l.To == at[aside1 - 1] || l.Label.EndsWith("هایی", StringComparison.Ordinal) ? l with { Label = l.Label.TrimEnd('ی', '\u200c', ' ') } : l)]);

        // «شماره کمدی که وسیله را در آن گذاشته بنویسد»: the information before «که», without its «ی»
        if (c.HasVerb && (writes || noun > 0 && Lexicon.Enter.Contains(W(noun))) && Enumerable.Range(1, at.Count - 1).FirstOrDefault(k => W(k) == "که", -1) is > 0 and var rel && rel < at.Count - 2 && W(rel - 1) is { Length: > 2 } named && named.EndsWith('ی') && named is not ("کسی" or "شخصی" or "فردی" or "نفری" or "صورتی" or "حالتی"))
        {
            var from = rel;
            while (from > 0 && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To) && W(from - 1) is not ("و" or "به" or "از" or "در" or "با" or "را" or "باید" or "هم" or "نیز" or "سپس" or "بعد") && (from == rel || !text.Tokens[at[from]].Comma)) from--;
            var held = at.Skip(from).Take(rel - from).ToList();
            if (held.Count is > 0 and <= 5 && Lexicon.IsData([.. held.Select((i, k) => k == held.Count - 1 && !Lexicon.Data.Contains(text.Word(i)) ? text.Word(i)[..^1] : text.Word(i))]))
            {
                var name = text.Raw(held);
                return [new SaidLabel(Lexicon.Data.Contains(named) ? name : name.TrimEnd('ی', '\u200c', ' '), [], null, false, held[0], held[^1])];
            }
        }

        // «آن را در شرح مغایرت می‌نویسد»: the place it is written in is the information
        if (c.HasVerb && (writes || noun > 0 && Lexicon.Enter.Contains(W(noun))) && Enumerable.Range(1, Math.Max(0, at.Count - 3)).FirstOrDefault(k => W(k) == "را" && W(k - 1) is "ان" or "این" or "انها" or "دلیلش" && W(k + 1) is "در" or "زیر", -1) is > 0 and var into)
        {
            var place = at.Skip(into + 2).TakeWhile(i => !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.JoinedVerb(text.Word(i)) && !(Lexicon.Enter.Contains(text.Word(i)) && i >= at[^3])).ToList();
            if (place.Count is >= 1 and <= 5 && Lexicon.IsData([.. place.Select(text.Word)]) && text.Word(place[0]) is not ("فرم" or "پرونده" or "دفتر" or "سامانه" or "سیستم" or "کارکرد" or "سوابق" or "سابقه" or "لیست" or "فهرست" or "حقوق" or "بایگانی" or "پوشه" or "کارنامه")) return [new SaidLabel(text.Raw(place).Trim('«', '»', ' '), [], null, false, place[0], place[^1])];
        }

        // «ملک را ارزیابی نموده، اجاره پایه را ثبت و آگهی را منتشر نماید»
        enters |= Enumerable.Range(1, Math.Max(0, at.Count - 2)).Any(r => W(r) == "را" && Enumerable.Range(r + 1, Math.Min(3, at.Count - r - 1)).Any(k => Lexicon.Enter.Contains(W(k)) && Enumerable.Range(r + 1, k - r - 1).All(j => W(j) is not ("و" or "را"))));
        // («دو ضامن را معرفی می‌کند»: they are nobody who does anything here)
        var severals = noun > 2 && W(noun) is "معرفی" or "انتخاب" or "مشخص" or "تعیین" && W(noun - 1) is "را" or "رو" && Lexicon.Calling(W(noun - 2)) && (text.Tokens[at[noun - 3]].Number || W(noun - 3) is "دو" or "سه" or "چهار" or "چند");
        var picks = severals || at.Any(i => text.Word(i) is "انتخاب" or "برمیگزیند");
        // «پایین همین فرم «واحد محل کارآموزی» را انتخاب می‌کند»: a field by its own name
        if ((enters || picks) && Enumerable.Range(1, Math.Max(0, at.Count - 1)).FirstOrDefault(k => W(k) == "را" && text.Tokens[at[k - 1]].Quoted && !text.Tokens[at[k]].Quoted, -1) is > 0 and var close1)
        {
            var name = at.Take(close1).Reverse().TakeWhile(i => text.Tokens[i].Quoted).Reverse().ToList();
            if (name.Count is >= 1 and <= 7 && name.Count < close1 && W(close1 - name.Count - 1) is "فرم" or "بخش" or "قسمت" or "فیلد" or "پایین" or "در" or "ان") return Distinct([new SaidLabel(text.Raw(name).Trim('«', '»', ' '), [], null, false, name[0], name[^1])]);
        }
        // («هزینه را برآورد می‌کند»، «هزینه و تاریخ برگزاری را اضافه می‌کند»)
        var reckons = noun > 0 && W(noun) is "براورد" or "تخمین" or "پیشبینی" or "بینی" or "اضافه";
        if (!enters && !picks && !reckons) return !at.Any(i => text.Word(i) == "را") && c.HasVerb && Bare(text, at, who) is { } put ? [put] : found;

        // «را با … ثبت می‌کند»: after «با», past who does it
        var ra = Enumerable.Range(0, at.Count).LastOrDefault(k => W(k) is "را"  && !text.Tokens[at[k]].InParens, -1);
        for (var k = Math.Max(ra, 0); k < at.Count; k++)
        {
            if (W(k) != "با" || text.Tokens[at[k]].InParens) continue;
            if (who.Any(w => at[k] + 1 == w.From) || W(k + 1) is "مهارت" or "توجه" or "استفاده" or "کمک" or "هماهنگی" or "همکاری" or "حضور" or "جدول") continue;
            var list = List(text, Until(text, at.Skip(k + 1).ToList()));
            // («درخواست را با شعبهٔ مقصد ثبت می‌کند»: whatever the request itself is registered with)
            var request = ra > 0 && (W(ra - 1) is "درخواست" or "فرم" or "تقاضا" || Enumerable.Range(Math.Max(0, ra - 4), Math.Min(4, ra)).Any(j => W(j) is "درخواست" or "فرم" or "تقاضا" && !who.Any(w => at[j] >= w.From && at[j] <= w.To))) && noun > 0 && Lexicon.Enter.Contains(W(noun));
            // «هزینه‌ها را با فاکتور ثبت می‌کند»، «مبلغ و تاریخ را با شرح می‌نویسد»: both
            if (list.Count > 0 && !request && ra > 0 && (writes && (!puts || W(ra - 1) is "نظر" or "نتیجه" or "گزارش") || noun > 0 && Lexicon.Enter.Contains(W(noun))) && Lexicon.Data.Contains(ComposerText.Words(list[0].Label).FirstOrDefault() ?? "") && Enumerable.Range(0, ra).Where(j => !who.Any(w => at[j] >= w.From && at[j] <= w.To)).ToList() is { Count: > 0 and <= 9 } own && !own.Any(j => W(j) is "که" or "به" or "از" or "در")
                && own.SkipWhile(j => text.Starts(at[j], Lexicon.Leads) > 0 || W(j) is "باید").ToList() is { Count: > 0 } thing && at[thing[^1]] == at[ra] - 1 && List(text, [.. thing.Select(j => at[j])]) is { Count: > 0 } things && things.All(l => ComposerText.Words(l.Label) is { Length: <= 4 } w && (Lexicon.IsData([.. w.Select(x => Lexicon.Singular(Lexicon.Read(x)))]) || w.Length > 1 && w[0] is "فهرست" or "لیست") && !(w.Length == 1 && Lexicon.Things.Contains(w[0])))) found.AddRange(things);
            if (list.Count >= 2 || (list.Count == 1 && (Lexicon.Data.Contains(ComposerText.Words(list[0].Label).FirstOrDefault() ?? "") || W(k + 1) == "ذکر"
                || request && ComposerText.Words(list[0].Label) is { Length: <= 4 } one0 && !one0.Any(w => Lexicon.Approve.Contains(w) || w is "دقت" or "سرعت" or "عجله" or "امضا" or "امضای" or "مهر" or "قید" or "خط" or "دست" or "خودکار" or "رعایت" or "احترام" or "مدیر" or "مشورت")))) { found.AddRange(list); break; }
        }

        // the object: «شماره کارت را ثبت می‌کند»، «نظر کارشناسی و مبلغ پیشنهادی را ثبت می‌کند»؛ one before each entering verb
        // («اجاره پایه را ثبت و آگهی مزایده را منتشر نماید»)
        if (found.Count == 0)
            for (var r = 1; r < at.Count; r++)
            {
                if (W(r) != "را" || text.Tokens[at[r]].InParens || who.Any(w => at[r] >= w.From && at[r] <= w.To)) continue;
                var lastObject = !Enumerable.Range(r + 1, at.Count - r - 1).Any(k => W(k) == "را" && !text.Tokens[at[k]].InParens);
                var entered = Enumerable.Range(r + 1, Math.Min(4, at.Count - r - 1)).Any(k => (Lexicon.Enter.Contains(W(k)) || W(k) == "گزارش" || (W(k) == "محاسبه" || W(k) == "حساب" && k == noun) && Enumerable.Range(Math.Max(0, r - 6), Math.Min(6, r)).Any(j => Lexicon.Data.Contains(W(j)) && !who.Any(w => at[j] >= w.From && at[j] <= w.To))) && Enumerable.Range(r + 1, k - r - 1).All(j => W(j) is not ("و" or "را")));
                // «متن تعهدنامه را تنظیم می‌نماید»: the paper it makes
                var makes = Enumerable.Range(r + 1, Math.Min(4, at.Count - r - 1)).Any(k => W(k) is "تنظیم" or "تدوین" or "تهیه" or "اماده");
                // «… را ثبت و مدارک را اسکن می‌کند»
                entered |= W(r + 1) == "اسکن";
                if (!entered && !makes && !(lastObject && (writes || sends || selects || defines || (noun > 0 && (Lexicon.Enter.Contains(W(noun)) || W(noun) == "گزارش"))))) continue;
                var from = r;
                for (var k = r - 1; k >= 0; k--)
                {
                    if (k == r - 1 && k > 2 && text.Tokens[at[k]].Number && W(k - 1) == "تا" && text.Tokens[at[k - 2]].Number) { k -= 2; from = k; continue; }
                    if (who.Any(w => at[k] >= w.From && at[k] <= w.To)) break;
                    // «ظرف یک هفته مبلغ مصوب و … را»: how long is no part of it
                    if (text.Durations.Any(d => at[k] >= d.From && at[k] <= d.To && d.Kind == SaidDuration.Deadline)) break;
                    if (text.Tokens[at[k]].InParens) { from = k; continue; }
                    // «تمایل به ساعت کاری کمتر (بله/خیر)»، «استفاده از سرویس (بله/خیر)»: all of it is asked
                    if (k + 1 < at.Count && text.Tokens[at[k + 1]].Opens && W(k + 1) is "بله" or "دارد" && Enumerable.Range(0, 8).Select(n => k - n).FirstOrDefault(j => j <= 0 || text.Tokens[at[j]].Comma || W(j - 1) == "و" || who.Any(x => x.To == at[j - 1]), -1) is >= 0 and var question)
                    {
                        from = k = question;
                        if (text.Tokens[at[question]].Comma || question > 0 && W(question - 1) == "و") continue;
                        break;
                    }
                    var w = W(k);
                    // («یک تیک با عنوان «موجودی کافی است»»: what is quoted is a name, whatever it says)
                    if (text.Tokens[at[k]].Quoted && at.Take(k).Any(i => text.Word(i) is "تیک" or "چکباکس") || w is "با" or "به" && k > 0 && W(k - 1) is "تیک" or "چکباکس") { from = k; continue; }
                    // «سهم هر یک از وراث»، «نسبت با کارمند»
                    if (w is "از" && k > 1 && W(k - 1) is "یک" or "کدام" && W(k - 2) == "هر" || (w == "با" && k > 0 && W(k - 1) is "نسبت" or "رابطه" or "قرابت")) { from = k; continue; }
                    // «در سامانه شرح وسیله …»، «خودش نام تحویلدار …»، «کنار نام مترجم، شماره همراه …»
                    // («در سایت | شماره حساب، …»، «در اپلیکیشن بانک | شماره حساب»)
                    if (k > 0 && (Place(w) && W(k - 1) is "در" or "توی" or "داخل" or "روی" || w is "بانک" or "شرکت" or "سازمان" or "داخلی" && k > 1 && Place(W(k - 1)) && W(k - 2) is "در" or "توی" or "داخل" or "روی")) break;
                    if (w is "سامانه" or "سیستم" && k > 0 && W(k - 1) == "در" || w is "خود" or "خودشان" or "او" or "ایشان" && (k == 0 || who.Any(x => at[k - 1] == x.To) || W(k - 1) is not ("نظر" or "نام") && !Lexicon.Data.Contains(W(k - 1)) && !Lexicon.Things.Contains(W(k - 1))) && k < r - 1) break;
                    if (w is "به" && k + 1 < at.Count && text.Tokens[at[k]].End is var ends && ends < text.Source.Length && text.Source[ends] == '\u200c') { from = k; continue; }
                    if (w is "به" && k > 0 && W(k - 1) is "شروع" or "رسیدگی" or "بازگشت" or "ورود" or "پاسخ" or "دسترسی" or "نیاز" or "اعتراض" or "مربوط" or "تمایل" or "علاقه" || (w == "به" && (Measures.Contains(W(k + 1)) || Currencies.Contains(W(k + 1))))) { from = k; continue; }
                    // «…، سهم پیشنهادی از درآمد و …»: «از» inside a label
                    if (w is "از" && k > 1 && Enumerable.Range(1, 4).Select(n => k - n).FirstOrDefault(j => j <= 0 || text.Tokens[at[j]].Comma || W(j - 1) == "و" || who.Any(x => x.To == at[j - 1]), -1) is >= 0 and var head && head < k && Lexicon.IsData([.. Enumerable.Range(head, k - head).Select(W)]) && !who.Any(x => at[head] >= x.From && at[head] <= x.To)) { from = head; k = head; if (text.Tokens[at[head]].Comma || head > 0 && W(head - 1) == "و") continue; break; }
                    // «…، از تاریخ، تا تاریخ و شرح کار را»
                    if (w is "از" or "تا" && W(k + 1) is "تاریخ" or "ساعت" && (text.Tokens[at[k]].Comma || k > 0 && W(k - 1) == "و") && (text.Tokens[at[Math.Min(k + 2, at.Count - 1)]].Comma || W(k + 2) is "و" or "را")) { from = k; continue; }
                    // «در آن مقصد، تاریخ …»
                    if (w == "ان" && k > 0 && W(k - 1) is "در" or "به" or "از") break;
                    if (w is "را" or "به" or "از" or "در" or "با" or "باید" or "هم" or "نیز" or "سپس" or "نوبت" or "اوست" or "است" or "که" || w == "کاری" && OfTime(W(k - 1)) && !(k > 1 && W(k - 1) is "روز" or "ساعت" or "تاریخ" && !text.Tokens[at[k - 2]].Number && W(k - 2) is "اخرین" or "اولین" or "تعداد" or "تاریخ") || (Lexicon.Units.Contains(w) && k > 0 && text.Tokens[at[k - 1]].Number) || text.Tokens[at[k]].Number
                        || (Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) && W(k + 1) != "یا") || (Lexicon.JoinedVerb(w) && W(k + 1) != "یا") || Lexicon.Continuous.Contains(w) && W(k + 2) != "یا" || (k > 0 && Lexicon.Continuous.Contains(W(k - 1)) && W(k + 1) != "یا") || (Lexicon.Done.Contains(w) && W(k + 1) is "بود" or "است" or "باشد")) break;
                    // «حسابداری ظرف ۴۸ ساعت پرداخت و | فیش واریزی را ضمیمه می‌کند»: another verb, after how long it may take
                    if (w == "و" && k > 1 && Lexicon.Work.Contains(W(k - 1)) && (who.Any(x => at[k - 2] == x.To) || text.Durations.Any(d => d.To == at[k - 2] || d.To == at[k - 2] + 1))) break;
                    // «کارت را صادر و شماره کارت را …»: what is before «و» was said of another object
                    if (w == "و" && k > 1 && (W(k - 2) == "را" || k > 2 && W(k - 1) is "بندی" or "اوری" or "گیری" or "سازی" or "رسانی" && W(k - 3) == "را") || w == "ترتیب" && k > 0 && W(k - 1) == "به") break;
                    if (w == "و" && (k == 0 || (!text.Tokens[at[k - 1]].InParens && (Lexicon.Work.Contains(W(k - 1)) || Lexicon.Finite.Contains(W(k - 1))) && !(k > 1 && (Lexicon.Data.Contains(W(k - 2)) || Lexicon.Units.Contains(W(k - 2)) || Lexicon.Paired(W(k - 2), W(k - 1))) && !(k > 2 && W(k - 3) == "به"))))) break;
                    if (text.Tokens[at[k]].Comma && k > 0 && (Lexicon.Work.Contains(W(k - 1)) || Lexicon.Done.Contains(W(k - 1)) || W(k - 1) is "نموده" or "کرده") && Enumerable.Range(0, k).Any(j => W(j) == "را" && !text.Tokens[at[j]].InParens)) { from = k; break; }
                    from = k;
                }
                // «بعد | شماره سند را رئیس شعبه ثبت می‌کند»، «به … می‌رود تا | تاریخ تحویل را ثبت کند»
                // («در ادامه | شرح اقدام را …»، «در فرم درخواست | تاریخ شروع را …»: where the words began was inside them)
                if (from > 0 && W(from - 1) == "در" && text.Starts(at[from - 1], Lexicon.Leads) is > 1 and var opens1 && from + opens1 - 1 < r) from += opens1 - 1;
                else if (from > 0 && W(from - 1) is "در" or "توی" or "داخل" && Enumerable.Range(from, Math.Min(3, r - from)).LastOrDefault(k => W(k) is "فرم" or "درخواست" or "سامانه" or "سیستم" or "تقاضا" && Enumerable.Range(from, k - from).All(j => W(j) is "این" or "ان" or "همین" or "همان" or "فرم"), -1) is >= 0 and var form1
                    && form1 + 1 < r && !(W(form1) == "درخواست" && form1 == from)) from = form1 + 1;
                while (from + 1 < r && (text.Starts(at[from], Lexicon.Leads) is > 0 and var opens0 && from + opens0 < r && !(W(from) == "خلاصه" && !text.Tokens[at[from + 1]].Comma) ? opens0
                    : W(from) == "تا" && !text.Tokens[at[from]].Comma && !(from > 0 && W(from - 1) == "و") ? 1 : 0) is > 0 and var skip) from += skip;
                // «برای هر کارمند | نمره انضباط، نمره همکاری و … را»: of whom it is entered
                if (W(from) == "برای" && W(from + 1) == "هر" && from + 3 < r && !text.Tokens[at[from + 2]].Comma) from += 3;
                // «که طرف | علت درخواست را بزند»: somebody no list knows, before the information itself
                if (who.Count == 0 && from + 2 < r && (!Lexicon.IsData([W(from)]) || W(from) == "طرف") && !Lexicon.Things.Contains(W(from)) && !text.Tokens[at[from + 1]].Comma && W(from + 1) is "نام" or "شماره" or "تاریخ" or "علت" or "مبلغ" or "مشخصات" or "موضوع" or "شرح" or "دلیل" or "کد" or "موجودی"
                    && W(from) is not ("اصل" or "کپی" or "اخرین" or "اولین" or "کل" or "جمع" or "مجموع" or "بقیه" or "همه" or "سایر" or "این" or "ان" or "هر" or "حداقل" or "حداکثر" or "دو" or "سه" or "چند" or "یک" or "و" or "یا" or "تمام" or "تمامی" or "میزان") && !text.Tokens[at[from]].Number && !Lexicon.Finite.Contains(W(from)) && W(from).Length > 2) from++;
                // one of them names a piece of information («شرکت برگزیده و مبلغ پیشنهاد»): the list does; what is written always is
                var said = List(text, at.Skip(from).Take(r - from).ToList());
                if (makes && !entered && !(lastObject && (writes || sends || noun > 0 && (Lexicon.Enter.Contains(W(noun)) || W(noun) == "گزارش"))))
                {
                    // («متن، تصویر و تاریخ انتشار را آماده می‌کند»: several things of it are)
                    if (said.Count >= 2 && said.Count(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]) || ComposerText.Norm(l.Label) == "متن") >= 2) { found.AddRange(said); continue; }
                    said = [.. said.Where(l => ComposerText.Words(l.Label) is { Length: > 1 } w && w[0] is "متن" or "پیش" or "پیشنویس" or "فایل" or "صورتجلسه" or "فهرست" or "نقشه")];
                    if (said.Count == 0) continue;
                }
                // «وکالت‌نامه را در سامانه ثبت می‌کند»: it is filed there
                if (said is [{ } paper0] && W(r + 1) == "در" && W(r + 2) is "سامانه" or "سیستم" or "دفتر" or "پرونده" or "بایگانی" && ComposerText.Words(paper0.Label) is { Length: > 0 } pw && !Lexicon.IsData([.. pw.Select(Lexicon.Read)]) && (Lexicon.Things.Contains(pw[^1]) || Lexicon.Things.Contains(pw[0]) || pw[^1] == "نامه")) continue;
                // «کارکرد واقعی خود را وارد کند»، «اعتبار باقی‌ماندهٔ بودجه را حساب و ثبت می‌کند»: whatever is written down, but a deed or the case itself
                var put = Enumerable.Range(r + 1, Math.Min(5, at.Count - r - 1)).FirstOrDefault(k => W(k) is "وارد" or "ثبت" or "درج" or "یادداشت", -1);
                if (put > 0 && said is [{ } value] && ComposerText.Words(value.Label) is { Length: > 1 } named0 && !Lexicon.Things.Contains(named0[0]) && !Deed(named0[0]) && !named0.Any(w => w is "اطلاعات" or "مشخصات" or "موارد")
                    && (W(put) == "وارد" || c.At.Count > 0 && who.Count + 1 > 0 && !Lexicon.Jobs.Contains(named0[0]))) { found.AddRange(said); continue; }
                // («ولتاژ را وارد می‌کند»، «دفاعیه خود را ثبت می‌کند»، «راهکار را ثبت می‌کند»: one word no list knows — it is written there, unless it is a deed, the case itself or what is kept elsewhere)
                if (put == r + 1 && said is [{ Options.Count: 0, YesNo: false } single] && ComposerText.Words(single.Label).Select(Lexicon.Read).ToArray() is [{ Length: > 2 } word0] && (Lexicon.Continuous.Contains(W(put + 1)) || Lexicon.Finite.Contains(W(put + 1)) || Lexicon.JoinedVerb(W(put + 1)))
                    && !Lexicon.Things.Contains(word0) && !Deed(word0) && !Lexicon.Goods.Contains(word0) && !Lexicon.WorkToo.Contains(word0) && !Lexicon.Jobs.Contains(word0) && !Lexicon.Calling(word0) && !Elsewhere.Contains(word0) && !(word0.EndsWith("یش", StringComparison.Ordinal) && Elsewhere.Contains(word0[..^2])) && !Lexicon.IsData([word0])) { found.AddRange(said); continue; }
                // («گواهی انحصار وراثت و تعهدنامه را ثبت می‌کند»: several papers, each handed in)
                // («گواهی پزشک را هم می‌گذارد»)
                if ((put > 0 && said.Count >= 2 || puts && said.Count > 0) && said.All(l => l is { Options.Count: 0, YesNo: false } && ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is { Length: > 0 and <= 5 } w && Lexicon.Handed(w[0], w.Length > 1 ? w[1] : "")))
                {
                    found.AddRange(said.Select(l => l with { Paper = true }));
                    continue;
                }
                // («متن را می‌نویسد» names the work, not a piece of information)
                // («نتیجه را در پروندهٔ پرسنلی درج …»: it is filed, not entered)
                if (said is [{ Options.Count: >= 2 }]) { found.AddRange(said); continue; }
                if (said is [{ } filed] && W(r + 1) == "در" && ComposerText.Norm(filed.Label) is "نتیجه" or "گزارش" or "نظر" or "پاسخ" or "مراتب" or "تصمیم") continue;
                // («پرسش‌نامه را در سایت بارگذاری می‌کند»: it is put there)
                if (W(r + 1) is "در" or "روی" && W(r + 2) is "سایت" or "وبسایت" or "وب" or "پورتال" or "درگاه" or "تارنما" && !(said.Count > 1 && said.Count(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) * 2 >= said.Count)) continue;
                // («چک‌لیست ایمنی را تکمیل می‌کند»: the paper itself)
                if (said is [{ Options.Count: 0 } sheet] && ComposerText.Words(sheet.Label) is ["چک", "لیست", ..] or ["چکلیست", ..] && Enumerable.Range(r + 1, Math.Min(3, at.Count - r - 1)).Any(k => W(k) is "تکمیل" or "پر" or "ثبت")) { found.Add(sheet with { Paper = true }); continue; }
                var attaches = Enumerable.Range(r + 1, Math.Min(4, at.Count - r - 1)).Any(k => W(k) is "بارگذاری" or "پیوست" or "ضمیمه" or "اسکن");
                // («بازرس … پاسخ را ثبت می‌کند»، «گزارش خود را ثبت می‌کند»: what somebody else than whoever asked writes down)
                var writesDown = put == r + 1 && who.Count > 0 && who.All(w => w.Actor.Kind != ActorKinds.Initiator);
                // («وجود رایانه یا هارد (بله/خیر) را مشخص می‌کند»: what has its answers beside it)
                // («رضایت مشتری (۱ تا ۵) را ثبت می‌کند»: what is measured there)
                if (said.Any(l => ComposerText.Words(l.Label) is ["وجود", _, ..] || l.Min is not null && l.Max is not null || l.Options.Count >= 2) || said.Any(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]) && (ComposerText.Norm(l.Label) is not ("متن" or "گزارش" or "پاسخ" or "شرح") || writesDown && ComposerText.Norm(l.Label) is "گزارش" or "پاسخ" || W(r - 1) is "خود" or "خودش" or "خویش" && ComposerText.Norm(l.Label) == "پاسخ"))
                    || attaches || said.Any(l => l.Columns is not null) || (writes && !puts && said.All(l => ComposerText.Words(l.Label) is { Length: > 0 } w && (!Lexicon.Things.Contains(w[0]) || w is ["گزارش"]) && !(w.Length == 1 && w[0] == "متن")))) found.AddRange(said);
            }
        // «خودرو و راننده را مشخص می‌کند»: whatever is settled there is written down («… و دوره ارزیابی را مشخص می‌کند»: whoever is at it goes on)
        if (found.Count == 0 && noun > 0 && (reckons || W(noun) is "مشخص" or "تعیین" or "انتخاب" or "معرفی" or "اعلام") && at.FindIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens) is > 0 and var settled && (noun - settled is 1 or 2 || reckons && noun == settled + 3 && W(settled + 1) == "به" && W(settled + 2) is "درخواست" or "فرم" or "پرونده" or "تقاضا") && (who.Count > 0 || reckons || W(0) == "و" || Enumerable.Range(0, settled).Any(k => W(k) is "برنده" or "منتخب" or "برگزیده")) && (reckons || who.All(w => w.Actor.Kind != ActorKinds.Initiator) || W(noun) is "انتخاب" or "مشخص" or "تعیین" or "معرفی"))
        {
            var from = severals ? settled - 2 : settled;
            while (from > 0 && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To) && W(from - 1) is not ("به" or "از" or "در" or "با" or "باید" or "را" or "که" or "تا" or "سپس" or "بعد" or "هم" or "نیز") && !(W(from - 1) == "کاری" && OfTime(W(from - 2))) && !text.Tokens[at[from - 1]].Number && !Lexicon.Finite.Contains(W(from - 1)) && !Lexicon.JoinedVerb(W(from - 1)) && !Lexicon.Continuous.Contains(W(from - 1))) from--;
            var decided = List(text, at.Skip(from).Take(settled - from).ToList());
            // («پیمانکار را انتخاب می‌کند» is work, «نفر نهایی را انتخاب می‌کند» leaves a name)
            if (decided.Count > 0 && (severals || W(noun) is "مشخص" or "تعیین" || reckons && decided.All(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) || decided.All(l => ComposerText.Words(l.Label) is var w && (w.Any(x => x is "نهایی" or "برگزیده" or "منتخب" or "برنده")
                    // («شعبه مقصد را انتخاب می‌کند»: which one is said for the steps after it)
                    || w.Length == 2 && Lexicon.Read(w[0]) is "شعبه" or "واحد" or "اداره" or "بخش" && Lexicon.WhichUnit.Contains(Lexicon.Read(w[1])))) || who.Any(w => w.Actor.Kind == ActorKinds.Initiator) && decided.All(Chosen)) && decided.All(l => ComposerText.Words(l.Label) is { Length: > 0 } w && (w.Length <= 4 || w[0] == "وجود" && w.Length <= 8) && w[0] is not ("یکی" or "یک" or "بهترین" or "هر" or "تکلیف" or "درخواست" or "پرونده" or "موضوع" or "مسیر" or "کار" or "فرم" or "این" or "ان" or "همه" or "سرنوشت" or "تصمیم" or "وظیفه" or "وظایف" or "مرحله") && !w.Any(Lexicon.Units.Contains))) found.AddRange(decided);
        }
        // «یک عکس هم بگذارد»، «شماره پیگیری وارد می‌کند»: information said right before its verb, without «را»
        if (found.Count == 0 && c.HasVerb && !at.Any(i => text.Word(i) == "را") && Bare(text, at, who) is { } bare) found.Add(bare);
        // «شعبه را از فهرست شعب انتخاب می‌کند»
        for (var r = 1; r + 2 < at.Count; r++)
            if (W(r) == "را" && W(r + 1) == "از" && W(r + 2) is "فهرست" or "لیست" && at.Skip(r + 3).Take(6).Any(i => text.Word(i) is "انتخاب" or "برمیگزیند"))
            {
                var name = at.Take(r).Where(i => !who.Any(w => i >= w.From && i <= w.To)).Reverse().TakeWhile(i => text.Word(i) is not ("و" or "که" or "به") && !text.Tokens[i].Comma || i == at[r - 1]).Reverse().ToList();
                if (name.Count is > 0 and <= 5) found.Add(new SaidLabel(text.Raw(name), [], text.Raw(at.Skip(r + 3).TakeWhile(i => text.Word(i) is not ("انتخاب" or "برمیگزیند")).ToList()), false, name[0], name[^1]));
            }
        if (found.Count == 0 && !c.HasVerb && c.Key is null) found.AddRange(at.Count is >= 2 and <= 8 && W(0) is "تیک" or "چکباکس" ? List(text, at) : Titled(text, at));
        // «علت درخواست رو بزنه (گم شدن، خراب شدن، تغییر سمت)»: the choices after the verb
        if (found.Count > 0 && found[^1] is { Options.Count: 0, Columns: null } && at.Skip(at.IndexOf(found[^1].To) + 1).Where(i => text.Tokens[i].InParens).ToList() is { Count: > 2 } trailing
            // («… و تعداد (حداقل ۱، حداکثر ۱۰) را ثبت می‌کند»: from where to where it may be)
            && FieldRule.Of(text, trailing) is null or { Options.Count: > 0 } && Inside(text, trailing) is { Options.Count: >= 2 } choices)
            found[^1] = Table(text, [.. Enumerable.Range(found[^1].From, Math.Max(1, found[^1].To - found[^1].From + 1)).Where(i => i >= 0)], trailing) is { } rows ? found[^1] with { Columns = rows } : found[^1] with { Options = choices.Options };
        return Distinct(found);

        // («کارمند محصول را انتخاب می‌کند»: the form holds the choice — unless it is written down beside it: «… و نام محصول را ثبت می‌کند»)
        bool Chosen(SaidLabel l) => ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is { Length: > 0 and <= 3 } w && !w.Any(x => Lexicon.Work.Contains(x) || Lexicon.Approve.Contains(x) || Lexicon.Things.Contains(x) || Lexicon.Finite.Contains(x))
            && !text.Clauses.Any(x => x.Index != c.Index && Math.Abs(x.Sentence - c.Sentence) <= 1 && Enumerable.Range(1, Math.Max(0, x.At.Count - 1)).Any(k => Lexicon.Data.Contains(text.Word(x.At[k - 1])) && ProcessText.SameWord(text.Word(x.At[k]), w[0])));
    }

    /// <summary>«کارمند برای دریافت گواهی اشتغال به کار نوع گواهی، زبان و سازمان مقصد را انتخاب می‌کند»: without what it is for, up to the first thing that is
    /// written down; null when it says none.</summary>
    private static Clause? For(ProcessText text, Clause c, List<SaidActor> who)
    {
        var at = c.At;
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        var on = Enumerable.Range(0, Math.Min(at.Count, 8)).FirstOrDefault(k => W(k) is "برای" or "جهت" && (k == 0 || who.Any(w => w.To == at[k - 1])), -1);
        if (on < 0 || !c.HasVerb || at.FindIndex(on, i => text.Word(i) == "را" && !text.Tokens[i].InParens) is not (> 0 and var ra)) return null;
        // («برای هر تأمین‌کننده | کیفیت (۱ تا ۵)، … را امتیاز می‌دهد»: once for each)
        if (W(on + 1) == "هر" && on + 3 < ra)
        {
            var past = on + 3;
            while (past < ra && text.Tokens[at[past - 1]].End is var ends && ends < text.Source.Length && text.Source[ends] == '\u200c') past++;
            return past < ra ? c.With([.. at.Take(on), .. at.Skip(past)]) : null;
        }
        // (work it is for, then the list: a comma or a bracket after its first thing, or «و» before another)
        if (!(Lexicon.Work.Contains(W(on + 1)) || Lexicon.WorkToo.Contains(W(on + 1)) || W(on + 1) is "گرفتن" or "اخذ" or "خرید" or "استفاده" or "رزرو" or "شرکت" or "حضور" or "ورود" or "بازدید" or "ثبتنام" or "ثبت")) return null;
        var head = Enumerable.Range(on + 2, Math.Max(0, ra - on - 2)).FirstOrDefault(k => !text.Tokens[at[k]].InParens && W(k) is "نوع" or "نام" or "تاریخ" or "شماره" or "مبلغ" or "علت" or "دلیل" or "عنوان" or "شرح" or "کد" or "مشخصات" or "تعداد" or "موضوع" or "مقصد" or "ساعت" or "مدت" or "محل" && W(k - 1) is not ("به" or "از" or "با" or "در" or "و" or "نام"), -1);
        // («برای ثبت درخواست، | نشانی، شماره حساب و مبلغ را وارد می‌کند»: whatever comes after the first comma, when what comes before it says no more than what it is for)
        if (Enumerable.Range(on + 2, Math.Max(0, ra - on - 2)).FirstOrDefault(k => text.Tokens[at[k]].Comma && !text.Tokens[at[k]].InParens, -1) is > 0 and var pause && (head < 0 || pause < head) && Lexicon.IsData([.. Enumerable.Range(pause, Math.Min(3, ra - pause)).TakeWhile(k => k == pause || !text.Tokens[at[k]].Comma && W(k) != "و").Select(k => Lexicon.Singular(Lexicon.Read(W(k))))])) head = pause;
        return head < 0 ? null : c.With([.. at.Take(on), .. at.Skip(head)]);
    }

    /// <summary>«کمیته رفاه با توجه به امتیاز و سابقه، مبلغ وام را مشخص می‌کند»، «طبق ضوابط مبلغ و مدت را تعیین می‌کند»: without what it is decided by; null when it
    /// says none. Up to the comma after it, or up to the first information that no «و» joins to it.</summary>
    private static Clause? By(ProcessText text, Clause c, List<SaidActor> who)
    {
        var at = c.At;
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        if (!c.HasVerb || at.FindLastIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens) is not (> 2 and var ra)) return null;
        for (var on = 0; on < ra - 1; on++)
        {
            if (on > 0 && !who.Any(w => w.To == at[on - 1]) && !(text.Tokens[at[on]].Comma && on <= 3) && !(W(on - 1) is "باید" or "سپس" or "هم" or "نیز" or "ابتدا" or "بعد")) continue;
            var past = W(on) switch
            {
                "با" => W(on + 1) switch { "توجه" => W(on + 2) == "به" ? 3 : 0, "در" => W(on + 2) == "نظر" && W(on + 3) is "گرفتن" or "داشتن" ? 4 : 0, "نظر" => W(on + 2) == "به" ? 3 : 0, "لحاظ" => W(on + 2) is "کردن" or "نمودن" ? 3 : 2, "استناد" or "عنایت" => W(on + 2) == "به" ? 3 : 0, "ملاحظه" or "بررسی" or "ارزیابی" or "مطالعه" or "کنترل" or "مشاهده" or "رعایت" or "استفاده" or "کمک" or "مرور" => 2, _ => 0 },
                "بر" => W(on + 1) is "اساس" or "مبنای" or "پایه" or "حسب" or "طبق" ? 2 : 0,
                "براساس" or "برمبنای" or "برحسب" or "طبق" or "مطابق" or "برطبق" => W(on + 1) is "با" ? 2 : 1,
                "به" => W(on + 1) is "استناد" or "تناسب" or "نسبت" ? 2 : 0,
                "بنا" or "بسته" or "نظر" => W(on + 1) == "به" ? 2 : 0,
                "متناسب" or "مطابقا" => W(on + 1) == "با" ? 2 : 0,
                _ => 0,
            };
            if (past == 0 || on + past >= ra) continue;
            // (to the comma after it: a list of what it is decided by goes on with commas, so the last one that information follows and «و» does not)
            var head = Enumerable.Range(on + past + 1, Math.Max(0, ra - on - past - 1)).FirstOrDefault(k => text.Tokens[at[k]].Comma && !text.Tokens[at[k]].InParens, -1);
            if (head < 0) head = Enumerable.Range(on + past + 1, Math.Max(0, ra - on - past - 1)).FirstOrDefault(k => !text.Tokens[at[k]].InParens && W(k - 1) is not ("و" or "به" or "از" or "با" or "در") && Lexicon.Data.Contains(W(k)) && (!Lexicon.Data.Contains(W(k - 1)) || W(k) is "رای" or "تصمیم" or "نظر" && W(k - 1) is "گزارش" or "نتیجه" or "نظر" or "امتیاز" or "پاسخ" or "صورتجلسه"), -1);
            return head < 0 ? null : c.With([.. at.Take(on), .. at.Skip(head)]);
        }
        return null;
    }

    /// <summary>Past the words that say how somebody does it («هم‌زمان | نظرشان را می‌دهند»، «فوراً | نظرش را …»).</summary>
    private static int Past(ProcessText text, List<int> at, int k)
    {
        while (k < at.Count && (Lexicon.Manner.Contains(text.Word(at[k])) || text.Word(at[k]) is "باید" or "هم" or "نیز" or "همزمان") ) k++;
        if (k < at.Count && text.Starts(at[k], Lexicon.Together) is > 0 and var n) k += n;
        return k;
    }

    /// <summary>Where something is entered («در سایت شماره حساب را وارد می‌کند»).</summary>
    private static bool Place(string w) => w is "سایت" or "وبسایت" or "پورتال" or "درگاه" or "اپلیکیشن" or "اپ" or "اتوماسیون" or "کارتابل" or "نرمافزار" or "همراهبانک" or "اینترنتبانک" or "برنامک";

    /// <summary>What is registered as a whole, or names nothing («جلسه را ثبت می‌کند»، «موارد را ثبت می‌کند»).</summary>
    private static readonly HashSet<string> Elsewhere = Lexicon.Set("موارد مورد همه جلسه قرار اتفاق اتفاقات تراکنش عملیات معامله مقدمات کارها داده داده‌ها مدارک خود خودش آنها اینها چیزی طرح پروژه برنامه تقاضا آزمون دوره کلاس مشتری کارمند همکار شخص فرد نفر ملک خانه ضمانت بیمه عقد شرکت استعفا اعتراض ادعا مشکل تقاضا خواسته ماجرا قضیه");

    /// <summary>Work or something that happens, not information about it («انتقال»، «خرید»، «ورود»).</summary>
    internal static bool Deed(string w) => w.Length > 4 && w[^1] == 'ی' && Lexicon.Work.Contains(w[..^1]) || Lexicon.Work.Contains(w) || Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w)
        || w is "انتقال" or "خرید" or "فروش" or "بازگشت" or "ورود" or "خروج" or "حضور" or "غیبت" or "مرخصی" or "ماموریت" or "سفارش" or "رزرو" or "نوبت" or "عضویت" or "خرابی" or "حادثه" or "رویداد" or "تمدید" or "لغو" or "پایان" or "شروع" or "اغاز" or "کار" or "کارت" or "کالا" or "مراتب"
            or "مطلب" or "نام" or "وام" or "حساب" or "وسیله" or "دستگاه" or "خودرو" or "شکایت" or "نیاز" or "دسترسی" or "تغییر" or "تغییرات" or "سند" or "اسناد" or "فاکتور" or "صورتجلسه" or "ثبتنام" or "انصراف" or "امحا" or "نصب" or "تعمیر" or "جریمه" or "پول" or "وجه" or "اگهی";

    /// <summary>The information a verbless title names («گردآوری و بارگذاری مدارک تأمین‌کننده و اعلام کامل بودن یا نبودن آن‌ها»).</summary>
    private static List<SaidLabel> Titled(ProcessText text, List<int> at)
    {
        var found = new List<SaidLabel>();
        for (var k = 0; k < at.Count; k++)
        {
            if (text.Tokens[at[k]].InParens || text.Word(at[k]) is not ("بارگذاری" or "اپلود" or "ضمیمه" or "ثبت" or "درج" or "اعلام" or "پیوست" or "تعیین" or "یادداشت")) continue;
            var part = at.Skip(k + 1).TakeWhile((i, n) => !text.Tokens[i].Comma && !text.Tokens[i].Colon && !(text.Word(i) == "و" && Lexicon.Work.Contains(text.Word(i + 1)))).ToList();
            var file = text.Word(at[k]) is "بارگذاری" or "اپلود" or "ضمیمه" or "پیوست";
            foreach (var l in List(text, part).Where(l => l.YesNo || Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]) && (file || !Deed(ComposerText.Words(l.Label)[0])) && (ComposerText.Words(l.Label).Length > 1 || part.Count > 1)))
                // «کامل بودن یا نبودن آن‌ها»: of what was just named
                found.Add(l.YesNo && ComposerText.Words(l.Label) is { Length: >= 3 } state && state[1] is "بودن" && (state[^1] is "انها" or "ان" || state[^1] == "ها" && state[^2] == "ان") && found.Count > 0
                    ? l with { Label = $"{found[^1].Label} {l.Label.Split(' ')[0]} است" } : l);
        }
        return found;
    }

    /// <summary>A list whose items may say where they are chosen from («نام برنامه، شعبه مورد نظر که از فهرست شعب انتخاب می‌کند»).</summary>
    public static List<SaidLabel> Items(ProcessText text, List<int> at)
    {
        var parts = new List<List<int>> { new() };
        foreach (var i in at) { if (text.Tokens[i].Comma && !text.Tokens[i].InParens && parts[^1].Count > 0) parts.Add([]); parts[^1].Add(i); }
        var found = new List<SaidLabel>();
        foreach (var part in parts)
        {
            var that = part.FindIndex(i => text.Word(i) == "که");
            if (that < 0) { found.AddRange(List(text, part)); continue; }
            var from = part.FindIndex(that, i => text.Word(i) is "فهرست" or "لیست");
            var name = text.Raw(part.Take(that).ToList());
            var list = from < 0 ? null : text.Raw(part.Skip(from + 1).TakeWhile(i => text.Word(i) is not ("انتخاب" or "برمیگزیند" or "را") && !Lexicon.Continuous.Contains(text.Word(i))).ToList());
            if (that is > 0 and <= 6) found.Add(new SaidLabel(name, [], list is { Length: > 1 } ? list : null, false, part[0], part[that - 1]));
        }
        return found.Count > 0 && (found.Count > 1 || Lexicon.IsData([.. ComposerText.Words(found[0].Label).Select(Lexicon.Read)])) ? Distinct(found) : [];
    }

    /// <summary>The information right before a verb that enters it, said without «را» («یک عکس هم بگذارد»).</summary>
    private static SaidLabel? Bare(ProcessText text, List<int> at, List<SaidActor> who)
    {
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        var k = at.Count - 1;
        if (W(k) is "شود" or "گردد" or "شوند" or "گردند" or "میشود" or "میگردد" or "بشود" or "میشه" or "بشه" or "بشن" or "است" || Lexicon.Negative.Contains(W(k))) return null;
        var puts = W(k) is "گذارد" or "بگذارد" or "بذاره" or "میذاره" or "ذاره" or "زند" or "بزند" or "بزنه" or "میزنه" or "نویسد" or "بنویسد" or "بنویسه" or "مینویسه" or "نویسند" or "بنویسند";
        // «رئیس شعبه باید ظرف یک هفته برنامه اصلاحی بفرستد»: a paper sent, to nobody in particular
        if (W(k) is "فرستد" or "میفرستد" or "بفرستد" or "بفرسته" or "میفرسته" or "فرسته" or "بفرستند" or "میفرستند" or "دهد" or "بدهد" or "میدهد" or "بده" or "میده" or "کند" or "بکند" or "میکند" or "کنه" or "بکنه" or "میکنه" && !at.Any(i => text.Word(i) is "به" or "برای" or "نزد" or "پیش" or "که"))
        {
            var last1 = k - 1;
            if (W(last1) == "می") last1--;
            var sent1 = W(k) is "فرستد" or "میفرستد" or "بفرستد" or "بفرسته" or "میفرسته" or "فرسته" or "بفرستند" or "میفرستند" || W(last1) is "ارایه" or "ارسال";
            if (W(last1) is "ارایه" or "ارسال") last1--;
            var first1 = Enumerable.Range(Math.Max(0, last1 - 3), Math.Min(4, last1 + 1)).FirstOrDefault(j => W(j) is "برنامه" or "گزارش" or "طرح" or "مدارک" or "مستندات" or "توضیح" or "توضیحات" or "پیشنهاد" or "فهرست" or "لیست" or "صورت" && !who.Any(w => at[j] >= w.From && at[j] <= w.To), -1);
            if (sent1 && first1 >= 0 && last1 - first1 is >= 0 and <= 3 && !Enumerable.Range(first1, last1 - first1 + 1).Any(j => text.Tokens[at[j]].Comma || text.Tokens[at[j]].InParens || W(j) is "و" or "از" or "در" or "با" or "را")
                && !(last1 == first1 && W(first1) is "گزارش" or "توضیح" or "پیشنهاد" or "برنامه" or "طرح" or "صورت")) return new SaidLabel(text.Raw(at[first1], at[last1]), [], null, false, at[first1], at[last1], Paper: W(first1) is "برنامه" or "طرح" or "مدارک" or "مستندات" or "فهرست" or "لیست" or "صورت");
        }
        // («عکس رسید می‌گذارد»: the paper)
        while (k > 0 && !(W(k) == "رسید" && W(k - 1) is "عکس" or "تصویر" or "فایل" or "شماره" or "اسکن" or "کپی") && (Lexicon.Finite.Contains(W(k)) || Lexicon.JoinedVerb(W(k)) || Lexicon.Continuous.Contains(W(k)) || W(k) == "باید" || k == at.Count - 1)) k--;
        if (!puts && Lexicon.Enter.Contains(W(k)) && W(k) is not ("تعیین" or "مشخص" or "تکمیل" or "پر")) { puts = true; k--; }
        if (!puts) return null;
        while (k > 0 && W(k) is "هم" or "نیز" or "باید") k--;
        // «امتیاز (از ۱ تا ۱۰) ثبت کند»: what its brackets say
        var close = k;
        while (k > 0 && text.Tokens[at[k]].InParens) k--;
        var held = k > 0 && close > k ? at.GetRange(k + 1, close - k) : [];
        var from = k + 1;
        // («می‌تواند | اعتراض بنویسد»: they may)
        while (from > 0 && k - from < 5 && !Lexicon.Modal.Contains(W(from - 1)) && W(from - 1) is not ("میتواند" or "میتوانند" or "میتونه" or "میتونن") && !who.Any(w => at[from - 1] >= w.From && at[from - 1] <= w.To) && !text.Tokens[at[from - 1]].InParens && !text.Tokens[at[Math.Min(from, at.Count - 1)]].Comma
            && W(from - 1) is not ("و" or "به" or "از" or "در" or "با" or "که" or "یک" or "باید" or "هم" or "نیز" or "سپس" or "بعد" or "تا" or "ان" or "این" or "ابتدا" or "خود")) from--;
        var words = at.Skip(from).Take(k - from + 1).ToList();
        var may = W(from - 1) is "تواند" or "توانند" or "تونه" or "تونن" or "میتواند" or "میتوانند" or "میتونه" or "میتونن";
        if (may && words.Count is > 0 and <= 4 && text.Word(words[0]) is "اعتراض" or "توضیح" or "توضیحات" or "یادداشت" or "نظر" or "پیشنهاد" or "دلیل" or "شرح" or "مدرک" or "مدارک" or "عکس" or "فایل") return new SaidLabel(text.Raw(words), [], null, true, words[0], words[^1]);
        if (Papers(text, words) is { } several && words.Count - several.Skip is > 0 and <= 5) return new SaidLabel(text.Raw([.. words.Skip(several.Skip)]), [], null, may, words[several.Skip], words[^1], Min: several.Count, Paper: true);
        if (words.Count is 0 or > 5 || !Lexicon.IsData([.. words.Select(text.Word)])) return null;
        // «سند اصلاحی می‌زند»: a paper it makes, not information it enters
        if (text.Word(words[0]) is "سند" or "دستور" or "حواله" or "پیوند") return null;
        var label = text.Raw(words);
        if (held.Count > 0 && List(text, [.. words, .. held]) is [var whole]) return whole with { Optional = whole.Optional || may };
        // («کارشناس با طرفین صحبت می‌کند و گزارش می‌نویسد»)
        if (words.Count == 1 && ComposerText.Norm(label) is "گزارش" or "نظر" && at.Any(i => text.Word(i) is "نویسد" or "بنویسد" or "مینویسد" or "نویسه" or "بنویسه" or "مینویسه")) return new SaidLabel(label, [], null, may, words[0], words[^1]);
        return words.Count == 1 && ComposerText.Norm(label) is "متن" or "گزارش" or "پاسخ" or "شرح" or "نظر" or "رای" or "نتیجه" or "اقدام" or "پیشنهاد" ? null : new SaidLabel(label, [], null, may, words[0], words[^1]);
    }

    /// <summary>The information a clause works on («شماره همراه و نام شعبه را از سامانه درمی‌آورد»), for a clause after it that writes it down.</summary>
    /// <param name="any">Also what no list of words says is information («مشکل کولر»).</param>
    /// <param name="any">Whatever it is called, when several words tell it («مشکل کولر»).</param>
    /// <param name="one">One word is enough («طرح»).</param>
    /// <param name="things">Also a paper itself («قرارداد»), which is given as a file.</param>
    public static List<SaidLabel> Object(ProcessText text, Clause c, List<SaidActor> who, bool any = false, bool one = false, bool things = false)
    {
        var ra = c.At.FindIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens);
        if (ra < 1) return [];
        var from = Math.Max(0, who.Select(w => c.At.IndexOf(w.To)).Where(x => x >= 0 && x < ra).DefaultIfEmpty(-1).Max() + 1);
        while (from < ra && (text.Starts(c.At[from], Lexicon.Leads) > 0 || text.Word(c.At[from]) is "باید" or "هم" or "نیز")) from++;
        if (any) return [.. List(text, c.At.Skip(from).Take(ra - from).ToList()).Where(l => ComposerText.Words(l.Label) is { Length: > 0 } w && (w.Length > 1 || one && w[0].Length > 2 && !Lexicon.Filler.Contains(w[0])) && (things || !Lexicon.Things.Contains(w[0]))).Select(l => things && ComposerText.Words(l.Label) is var p && Lexicon.Paper(p[0], p.Length > 1 ? p[1] : "") ? l with { Paper = true } : l)];
        return [.. List(text, c.At.Skip(from).Take(ra - from).ToList()).Where(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]) && ComposerText.Words(l.Label).Length > 1)];
    }

    /// <summary>What somebody brings («وراث گواهی فوت، انحصار وراثت و شماره حساب‌ها را به شعبه تحویل می‌دهند»), for whoever writes it down.</summary>
    public static List<SaidLabel> Brought(ProcessText text, Clause c, List<SaidActor> who)
    {
        var ra = c.At.FindIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens);
        if (ra < 1) return [];
        var from = Math.Max(0, who.Select(w => c.At.IndexOf(w.To)).Where(x => x >= 0 && x < ra).DefaultIfEmpty(-1).Max() + 1);
        return [.. List(text, c.At.Skip(from).Take(ra - from).ToList()).Where(l => ComposerText.Words(l.Label) is { Length: >= 1 and <= 5 } w && w[0] is not ("درخواست" or "خود" or "فرم" or "تقاضا"))];
    }

    /// <summary>A question of the text as the label of a yes/no («مشتری همراه‌بانک دارد»).</summary>
    public static string Question(ProcessText text, List<int> at) => Written(text, at);

    /// <summary>A clause as a yes/no, spoken verbs in their written form («چک برگشتی داره» → «چک برگشتی دارد»).</summary>
    private static string Written(ProcessText text, List<int> at)
    {
        var last = text.Word(at[^1]);
        var written = last switch { "داره" or "دارن" => "دارد", "داریم" => "داریم", "هست" or "باشه" or "باشد" or "بود" => "است", "داشت" or "داشته" => "دارد", "نداشت" => "ندارد", "میشه" or "بشه" or "شه" => "می‌شود", "شده" => "شده است", "کرده" => "کرده است", "دید" or "دیدند" or "ببیند" or "ببینند" or "ببینه" => "دیده شد", _ => null };
        var words = at.Count > 1 ? text.Raw(at.SkipLast(1).ToList()) : "";
        // («تراکنش مشکوکی بود»: whether it is so)
        if (at.Count > 2 && text.Word(at[^2]) is { Length: > 3 } some && some[^1] == 'ی' && Lexicon.Flaws.Contains(some[..^1]) && words.EndsWith('ی')) words = words[..^1];
        return written is null ? text.Raw(at) : (words.Length > 0 ? words + " " : "") + written;
    }

    /// <summary>«نامه را ثبت و تصویر آن را بارگذاری می‌نماید» → «تصویر نامه»: what it is of was just said.</summary>
    private static string Its(ProcessText text, List<int> clean, string label)
    {
        if (clean is not [var one] || text.Word(one) is not ("تصویر" or "فایل" or "شماره" or "تاریخ" or "مبلغ" or "متن" or "عنوان" or "اسکن" or "لینک" or "نسخه" or "نشانی" or "کد" or "عکس")
            // («آگهی را تنظیم و فایلش را بارگذاری می‌کند»)
            || text.Word(one + 1) is not "ان" && !(text.Word(one) == "فایل" && text.Tokens[one].Ending is "ش" or "اش" or "شان" && Enumerable.Range(Math.Max(0, one - 5), Math.Min(5, one)).Any(i => text.Word(i) is "تنظیم" or "تهیه" or "تدوین" or "صادر" && text.SentenceOf(i) == text.SentenceOf(one)))) return label;
        // («معرفی‌نامه صادر می‌کند و شماره آن را ثبت می‌کند»: what it makes, without «را»)
        var of = Enumerable.Range(Math.Max(0, one - 12), Math.Min(12, one)).LastOrDefault(i => text.SentenceOf(i) == text.SentenceOf(one) && (text.Word(i) == "را" || i > 1 && Lexicon.Work.Contains(text.Word(i)) && text.Word(i - 1) != "را" && (Lexicon.Continuous.Contains(text.Word(i + 1)) || Lexicon.JoinedVerb(text.Word(i + 1)) || text.Word(i + 1) == "و")), -1);
        if (of < 1 || Lexicon.Data.Contains(text.Word(of - 1)) || Lexicon.Finite.Contains(text.Word(of - 1)) || text.Word(of) != "را" && (Lexicon.Jobs.Contains(text.Word(of - 1)) || Lexicon.Doer(text.Word(of - 1)) || text.Starts(of - 1, Lexicon.Offices) > 0 || text.Word(of - 1) is "ان" or "این" or "شعبه" or "بانک" or "باید" or "و" or "به" or "هم" or "سپس" or "بعد" or "عامل")) return label;
        // (a word written in two: «معرفی‌نامه»)
        var from = of - 1;
        while (from > 0 && text.Tokens[from - 1].End is var ends && ends < text.Source.Length && text.Source[ends] == '\u200c') from--;
        // («نامه قضایی را اسکن و … تاریخ آن را ثبت می‌کند»: the letter's, not only what kind of letter it is)
        if (text.Word(of) == "را" && from > 0 && !text.Tokens[from].Comma && !Lexicon.Things.Contains(text.Word(from)) && !Lexicon.Paper(text.Word(from), "") && (Lexicon.Things.Contains(text.Word(from - 1)) || Lexicon.Paper(text.Word(from - 1), text.Word(from)))) from--;
        return label + " " + text.Raw(from, of - 1);
    }

    /// <summary>Each once, and the request itself («درخواستش را می‌نویسد») never.</summary>
    private static List<SaidLabel> Distinct(List<SaidLabel> labels) => [.. labels.DistinctBy(l => ComposerText.Norm(l.Label)).Where(l => ComposerText.Norm(l.Label) is not ("درخواست" or "درخواستش" or "درخواست خود" or "درخواست خودش" or "درخواستشان" or "تقاضا" or "تقاضایش" or "تقاضای خود"))];

    private static int VerbNounAt(ProcessText text, Clause c)
    {
        for (var k = c.At.Count - 1; k >= 0; k--)
        {
            var t = text.Tokens[c.At[k]];
            if (t.InParens || Lexicon.Finite.Contains(t.Word) || Lexicon.Continuous.Contains(t.Word) || t.Word is "کرده" or "شده" or "باید" or "را") continue;
            if (Lexicon.JoinedVerb(t.Word)) continue;
            return k;
        }
        return -1;
    }

    /// <summary>The words of a list up to where the sentence goes on («… و علت | ثبت می‌کند»).</summary>
    private static List<int> Until(ProcessText text, List<int> at)
    {
        var kept = new List<int>();
        for (var k = 0; k < at.Count; k++)
        {
            var t = text.Tokens[at[k]];
            if (!t.InParens)
            {
                if (t.Word is "را"  || (Lexicon.Finite.Contains(t.Word) && !Lexicon.NounVerbs.Contains(t.Word)) || Lexicon.Continuous.Contains(t.Word) || Lexicon.JoinedVerb(t.Word)) break;
                // the verb's noun right before the verb: «ثبت | می‌کند»
                var next = k + 1 < at.Count ? text.Tokens[at[k + 1]].Word : "";
                // («شامل تاریخ پرداخت است»: it ends the label)
                if ((Lexicon.Work.Contains(t.Word) || t.Word is "گزارش" or "اعلام" && next.Length > 0 && kept.Count > 0) && !(kept.Count > 0 && text.Joined(at[k])) && !(kept.Count > 0 && next is "است" or "هست" or "باشد" or "باشه" or "میباشد") && (next.Length == 0 || Lexicon.Finite.Contains(next) || Lexicon.Continuous.Contains(next) || Lexicon.JoinedVerb(next))) break;
                if (t.Word is "درخواست" or "تقاضا" or "پیشنهاد" or "گزارش" && kept.Count > 0 && next is "می" or "دهد" or "بدهد" or "میدهد" or "کند" or "میکند" or "بده" or "میده" or "دهند" or "بدهند") break;
                if (t.Word is "تعریف" or "مطرح" or "تشکیل" or "ایجاد" or "شروع" or "اغاز" && next.Length > 0 && (Lexicon.Finite.Contains(next) || Lexicon.Continuous.Contains(next) || Lexicon.JoinedVerb(next))) break;
                if (t.Word is "جداگانه" or "جداگانه‌ای" or "انلاین" or "حضوری") break;
                // («نامه‌ای با ذکر دلایل | برای مشتری ارسال می‌شود»: to whom)
                if (t.Word is "برای" or "به" && kept.Count > 0 && k + 1 < at.Count && text.Starts(at[k + 1], Lexicon.Applicants) > 0) break;
            }
            kept.Add(at[k]);
        }
        return kept;
    }

    /// <summary>What is written of somebody or something in several words («کد ملی»، «تاریخ تولد»), before whose it is.</summary>
    private static bool Compound(string first, string second, string beside) => first switch
    {
        "کد" => second is "ملی" or "پستی" or "پرسنلی" or "اقتصادی" or "رهگیری" or "پیگیری" or "کاربری" or "فنی",
        "شناسه" => second is "ملی" or "قبض" or "پرداخت" or "کاربری" or "اقتصادی",
        "شماره" => second is "تماس" or "تلفن" or "موبایل" or "همراه" or "ملی" or "پرسنلی" or "شناسنامه" or "سریال" or "رهگیری" or "پیگیری" or "ثبت" or "شبا" or "داخلی" || second is "حساب" or "کارت" && beside is "نام" or "نشانی" or "ادرس" or "تلفن",
        "تلفن" => second is "همراه" or "ثابت" or "تماس" or "محل",
        "نام" => second is "خانوادگی" or "پدر" or "کاربری",
        "تاریخ" => second is "تولد" or "شروع" or "پایان" or "صدور" or "انقضا" or "اعتبار" or "سررسید" or "تحویل" or "دریافت" or "ارسال",
        "محل" => second is "تولد" or "صدور" or "خدمت" or "کار" or "سکونت",
        "مبلغ" or "تعداد" or "قیمت" => second is "کل" or "واحد" or "نهایی",
        "معادل" => second.EndsWith('ی'),
        _ => false,
    };

    /// <summary>Words of free writing: «نظر و پیشنهاد» is one place for it.</summary>
    private static bool Free(string w) => w is "نظر" or "نظرات" or "پیشنهاد" or "پیشنهادها" or "توضیح" or "توضیحات" or "شرح" or "علت" or "دلیل" or "دلایل" or "ملاحظات" or "گزارش" or "نتیجه" or "پاسخ" or "مشخصات";

    /// <summary>«نام و کد ملی مشتری» as «نام مشتری» and «کد ملی مشتری»; null for what is one («نام و نام خانوادگی»، «تاریخ و ساعت جلسه») or no two pieces of information.</summary>
    private static (SaidLabel? One, SaidLabel? Other) Two(ProcessText text, SaidLabel l)
    {
        if (l.From < 0 || l.To - l.From is < 2 or > 9) return default;
        var at = Enumerable.Range(l.From, l.To - l.From + 1).ToList();
        if (at.Any(i => text.Tokens[i].InParens || i > l.From && text.Tokens[i].Comma) || at.Where(i => text.Word(i) == "و").ToList() is not [var and] || and - l.From is < 1 or > 3 || and == l.To || text.Joined(and)) return default;
        string R(int i) => Lexicon.Read(text.Word(i));
        var (a, b) = (R(l.From), R(and + 1));
        // («تصویر پیش‌فاکتور و بیمه‌نامه»: a picture of each)
        if (a is "تصویر" or "عکس" or "فایل" or "اسکن" or "کپی" && and - l.From > 1 && !Lexicon.Data.Contains(b) && (Lexicon.Handed(b, and + 1 < l.To ? R(and + 2) : "") || text.Raw(and + 1, l.To).Split(' ')[0] is var paper && (paper.EndsWith("نامه", StringComparison.Ordinal) || paper.EndsWith("فاکتور", StringComparison.Ordinal))))
            return (l with { Label = text.Raw(l.From, and - 1), To = and - 1 }, l with { Label = $"{text.Raw(l.From, l.From)} {text.Raw(and + 1, l.To)}", From = and + 1 });
        if (!Lexicon.Data.Contains(a) || !(Lexicon.Data.Contains(b) || b == "معادل") || a == b || a == "نام" && b == "نام" || a is "تاریخ" or "ساعت" or "زمان" && b is "تاریخ" or "ساعت" or "زمان" || a == "حقوق" && b == "مزایا") return default;
        // («نام و کد ملی هر همراه»: of many of them, written in one place)
        if (at.Any(i => text.Word(i) is "هر" or "هرکدام" or "هریک" or "همه" or "یکایک")) return default;
        var alone = and - l.From == 1;
        if (alone && l.To == and + 1 && Free(a) && Free(b)) return default;
        var own = and + 1 < l.To && Compound(b, R(and + 2), a) ? 2 : 1;
        // (the label as it is written ends where its tokens do: «… معادل یورویی آن»)
        var rest = and + own < l.To ? text.Raw(and + 1 + own, l.To) : "";
        var first = text.Raw(l.From, and - 1) + (alone && rest.Length > 0 && rest is not ("آن" or "ان" or "خود" or "او" or "وی") ? " " + rest : "");
        return (l with { Label = first, To = and - 1 }, l with { Label = text.Raw(and + 1, l.To), From = and + 1 });
    }

    /// <summary>The labels of a list: separated by commas (or lines), its last two by «و»; parentheses are a label's own.</summary>
    /// <param name="within">The whole list stands in parentheses («(شرح تجهیزات، تعداد، علت نیاز)»).</param>
    public static List<SaidLabel> List(ProcessText text, IReadOnlyList<int> at, bool within = false)
    {
        var parts = new List<(List<int> Words, List<int> Inside)>();
        var closed = new HashSet<int>();
        var words = new List<int>();
        var inside = new List<int>();
        void Close()
        {
            if (words.Count > 0) parts.Add((words, inside));
            words = [];
            inside = [];
        }
        var depth = 1;
        // «(نوع مرخصی: استحقاقی، استعلاجی؛ از تاریخ؛ تا تاریخ)»: the semicolons part them, the commas the choices of one
        var semicolons = at.Skip(1).Any(i => text.Tokens[i].Before.Contains('؛') || text.Tokens[i].Before.Contains(';')) && Enumerable.Range(1, Math.Max(0, at.Count - 1)).Any(k => text.Tokens[at[k]].Colon);
        for (var k = 0; k < at.Count; k++)
        {
            var t = text.Tokens[at[k]];
            if (within && k > 0) depth = Math.Max(1, depth + t.Before.Count(ch => ch is '(' or '[') - t.Before.Count(ch => ch is ')' or ']'));
            if (t.InParens && (!within || depth > 1)) { inside.Add(at[k]); continue; }
            if (semicolons && k > 0 && t.Comma && !(t.Before.Contains('؛') || t.Before.Contains(';'))) { words.Add(at[k]); continue; }
            // («تاریخ، شرح و مبلغ هر هزینه به همراه تصویر فاکتورها»: a list of its own ends there)
            if (k > 0 && t.Word == "و" && text.Raw(at[k], at[k]) is var with && (with.Contains("همراه", StringComparison.Ordinal) || with.Contains("انضمام", StringComparison.Ordinal))) { Close(); closed.Add(parts.Count - 1); continue; }
            if (k > 0 && (t.Comma || t.Before.Contains('\n') || t.Before.Contains('؛') || t.Before.Contains('/') && words.Count > 0)) Close();
            words.Add(at[k]);
        }
        Close();
        // «… و …» joins the last two; one list without commas is all «و»
        var items = new List<(List<int> Words, List<int> Inside)>();
        for (var p = 0; p < parts.Count; p++)
        {
            var (w, i) = parts[p];
            var last = p == parts.Count - 1 || closed.Contains(p);
            var cuts = Enumerable.Range(1, Math.Max(0, w.Count - 1)).Where(k => text.Tokens[w[k]].Word == "و").ToList();
            // «نام و نام خانوادگی» is one piece of information
            cuts.RemoveAll(k => k > 0 && text.Tokens[w[k - 1]].Word == "نام" && k + 1 < w.Count && text.Tokens[w[k + 1]].Word == "نام");
            // («حقوق و مزایا»: what somebody is paid)
            cuts.RemoveAll(k => k > 0 && text.Tokens[w[k - 1]].Word == "حقوق" && k + 1 < w.Count && text.Tokens[w[k + 1]].Word == "مزایا");
            // («نوع مرخصی، علت و تاریخ شروع و تاریخ پایان»: three, each information of its own — but «…، تاریخ و ساعت شروع و علت» are two)
            if (last && cuts.Count > 0 && parts.Count > 1) cuts = [.. cuts.Where((cut, n) => n == cuts.Count - 1 || w.GetRange(n == 0 ? 0 : cuts[n - 1] + 1, cut - (n == 0 ? 0 : cuts[n - 1] + 1)).Select(x => text.Tokens[x].Word).ToList() is { Count: > 0 } left && Lexicon.IsData(left)
                && (left.Count > 1 || left[0] is "علت" or "دلیل" or "شرح" or "توضیحات" or "نظر" or "ملاحظات" or "موضوع" or "عنوان" or "نشانی" or "ادرس") && Lexicon.IsData([text.Tokens[w[cut + 1]].Word]))];
            if (!last) cuts = [];
            var from = 0;
            foreach (var cut in cuts)
            {
                items.Add((w.GetRange(from, cut - from), [.. i.Where(x => x < w[cut] && x > w[from])]));
                from = cut + 1;
            }
            // («… و» with nothing after it)
            if (from < w.Count) items.Add((w.GetRange(from, w.Count - from), [.. i.Where(x => x > w[from])]));
        }
        var found = new List<SaidLabel>();
        foreach (var (w, i) in items)
        {
            // «تعداد (عدد، حداقل ۱)»: how it is entered; other brackets hold its choices or its details
            // («امتیاز نوآوری و امتیاز اجرا (هر دو از ۱ تا ۲۰)»: of both)
            var shared = i.Count > 2 && text.Word(i[0]) == "هر" && text.Word(i[1]) is "دو" or "سه" or "چهار" or "کدام" or "یک" ? 2 : i.Count > 1 && text.Word(i[0]) is "هردو" or "هرکدام" or "هریک" or "همه" or "همگی" ? 1 : 0;
            var rule = FieldRule.Of(text, i.Skip(shared).ToList());
            if (rule is null) shared = 0;
            var n = found.Count;
            One(w, rule is null ? i : []);
            if (shared > 0) n = Math.Max(0, found.Count - (text.Word(i[shared - 1]) switch { "دو" or "هردو" => 2, "سه" => 3, "چهار" => 4, _ => found.Count }));
            if (rule is not null) for (; n < found.Count; n++) found[n] = rule.On(found[n]);
        }
        // («تاریخ شروع و پایان مرخصی، ساعت خروج و بازگشت، …»: two each, in a list with commas)
        for (var k = 0; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, Person: false, List: null } both && both.Label.Split(' ') is { Length: >= 4 and <= 7 } said && said[2] == "و" && Lexicon.Data.Contains(Lexicon.Read(ComposerText.Norm(said[0]))) && Lexicon.Pair(Lexicon.Read(ComposerText.Norm(said[1])), Lexicon.Read(ComposerText.Norm(said[3]))))
            {
                var of = said.Length > 4 ? " " + string.Join(' ', said[4..]) : "";
                found[k] = both with { Label = $"{said[0]} {said[1]}{of}", To = both.From + 1 };
                found.Insert(k + 1, both with { Label = $"{said[0]} {said[3]}{of}", From = both.From + 3 });
            }
        // «تاریخ شروع و پایان مرخصی»، «ساعت ورود و خروج»: the second of a pair is of the same kind, and both are of the same thing
        for (var k = 1; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, Person: false } second && ComposerText.Words(second.Label) is [var end, ..] ends && text.Word(second.From - 1) == "و" && found[k - 1] is { Options.Count: 0, YesNo: false, Person: false } first && first.To == second.From - 2
                && ComposerText.Words(first.Label) is { Length: >= 2 and <= 4 } kinds && Lexicon.Data.Contains(Lexicon.Read(kinds[0])) && Lexicon.Pair(Lexicon.Read(kinds[^1]), Lexicon.Read(end)))
            {
                var head = first.Label[..first.Label.LastIndexOf(' ')];
                found[k] = second with { Label = head + " " + second.Label };
                if (ends.Length > 1 && second.Label.IndexOf(' ') is > 0 and var of1) found[k - 1] = first with { Label = first.Label + second.Label[of1..] };
            }
        // («تاریخ و محل صدور گذرنامه، …»: two of a list with commas)
        for (var k = 0; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, List: null } two && ComposerText.Words(two.Label) is ["تاریخ" or "زمان", "و", "محل" or "مکان", _, ..] && text.Word(two.From + 1) == "و")
            {
                found[k] = two with { Label = text.Raw(two.From, two.From), To = two.From };
                found.Insert(k + 1, two with { Label = text.Raw(two.From + 2, two.To), From = two.From + 2 });
            }
        // «تاریخ و ساعت جلسه»، «تاریخ و محل حادثه»: both are of the same
        for (var k = 0; k + 1 < found.Count; k++)
            if (found[k] is { Options.Count: 0 } one && ComposerText.Words(one.Label) is ["تاریخ" or "ساعت" or "زمان"] && found[k + 1].From == one.To + 2 && text.Word(one.To + 1) == "و" && text.Joined(one.To + 1) is false
                && ComposerText.Words(found[k + 1].Label) is ["ساعت" or "تاریخ" or "محل" or "مکان", _, ..] && found[k + 1].Label.IndexOf(' ') is > 0 and var of0) found[k] = one with { Label = one.Label + found[k + 1].Label[of0..] };
        // («شماره و تاریخ قرارداد را ثبت می‌کند»: its number, too; «شماره و تاریخ صدور گواهی»: the number of the paper)
        for (var k = 0; k + 1 < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false } number && ComposerText.Words(number.Label) is ["شماره"] && found[k + 1].From == number.To + 2 && text.Word(number.To + 1) == "و" && ComposerText.Words(found[k + 1].Label) is ["تاریخ" or "مبلغ" or "تصویر" or "فایل", _, ..] of2
                && (of2[1] is "صورتجلسه" or "پاسخ" or "سند" or "رای" or "نامه" or "ابلاغ" or "دستور" or "حواله" or "ان" || of2[1] is not ("تولد" or "شروع" or "پایان" or "انقضا" or "سررسید" or "مراجعه" or "درخواستی" or "کل") && !Lexicon.Data.Contains(of2[1]) && !Lexicon.Work.Contains(of2[1]) && (Compound(of2[0], of2[1], "شماره") || !Deed(of2[1]) || of2[1] is "سفارش" or "فاکتور" or "حساب")) && found[k + 1].Label.IndexOf(' ') is > 0 and var its0
                && (Compound(of2[0], of2[1], "شماره") ? found[k + 1].Label.IndexOf(' ', its0 + 1) : its0) is > 0 and var its1) found[k] = number with { Label = number.Label + found[k + 1].Label[its1..] };
        // «نام و کد ملی مشتری، مبلغ، …»، «مبلغ اعتبار و معادل یورویی آن، …»: two of a list with commas
        for (var k = 0; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, Person: false, List: null, Columns: null, Min: null, Max: null, Paper: false } joined && Two(text, joined) is var (one0, other0) && one0 is not null && other0 is not null) { found[k] = one0; found.Insert(++k, other0); }
        // («…، تصویر پیش‌فاکتور و بیمه‌نامه»: a picture of each)
        for (var k = 1; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, Paper: false } sheet && found[k - 1] is { Options.Count: 0, YesNo: false } pictured && sheet.From == pictured.To + 2 && text.Word(sheet.From - 1) == "و" && ComposerText.Words(pictured.Label) is ["تصویر" or "عکس" or "فایل" or "اسکن" or "کپی", _, ..] && Lexicon.Read(ComposerText.Words(sheet.Label)[0]) is var handed0
                && !Lexicon.Data.Contains(handed0) && (Lexicon.Handed(handed0, ComposerText.Words(sheet.Label) is [_, var next0, ..] ? next0 : "") || sheet.Label.Split(' ')[0] is var sheet0 && (sheet0.EndsWith("نامه", StringComparison.Ordinal) || sheet0.EndsWith("فاکتور", StringComparison.Ordinal))))
                found[k] = sheet with { Label = $"{pictured.Label.Split(' ')[0]} {sheet.Label}" };
        // «مدارک هویتی و شغلی»، «گزارش مالی و محتوایی»: two of a kind, the second without its noun
        for (var k = 1; k < found.Count; k++)
            if (found[k] is { Options.Count: 0, YesNo: false, List: null } kind && ComposerText.Words(kind.Label) is [var quality] && Lexicon.Kinds.Contains(quality) && found[k - 1] is { Options.Count: 0, YesNo: false } first && ComposerText.Words(first.Label) is { Length: 2 or 3 } its && Lexicon.Kinds.Contains(its[^1])
                && kind.From == first.To + 2 && text.Word(first.To + 1) == "و" && first.Label.LastIndexOf(' ') is > 0 and var noun) found[k] = kind with { Label = first.Label[..noun] + " " + kind.Label };
        return found;

        void One(List<int> w, List<int> i)
        {
            // («هر دو نظر خود را می‌نویسند»، «هر دو مرجع شماره مصوبه را قید می‌کنند»: who, not what)
            var those = w.Count > 1 && text.Tokens[w[0]].Word == "هردو" ? 1 : w.Count > 2 && text.Tokens[w[0]].Word == "هر" && text.Tokens[w[1]].Word is "دو" or "سه" or "چهار" ? 2 : 0;
            if (those > 0 && those + 1 < w.Count && ProcessReading.Counted.Contains(text.Tokens[w[those]].Word)) those++;
            if (those > 0 && those < w.Count && Lexicon.IsData([Lexicon.Read(text.Tokens[w[those]].Word)])) w = [.. w.Skip(those)];
            var clean = w.SkipWhile((x, n) => text.Tokens[x].Word is "و" or "یا" or "همچنین" or "نیز" or "هرکدام" or "هریک" or "فقط" or "صرفا" || text.Tokens[x].Word == "تا" && n + 1 < w.Count && text.Tokens[w[n + 1]].Word is not ("تاریخ" or "ساعت") && !text.Tokens[w[n + 1]].Number || (text.Tokens[x].Word is "هر" && n + 1 < w.Count && text.Tokens[w[n + 1]].Word is "کدام" or "یک") || (n > 0 && text.Tokens[x].Word is "کدام" or "یک" && text.Tokens[w[n - 1]].Word == "هر")).ToList();
            // («رئیس شعبه مبدأ | کارمند موردنظر، شعبه مقصد و … را مشخص می‌کند»: whoever it is about, not whoever does it)
            if (clean.Count is 1 or 2 && text.Raw(clean) is var meant && ComposerText.Norm(meant).Replace(" ", "") == "موردنظر" && clean[0] > 0 && Lexicon.Employee(text.Word(clean[0] - 1)) && !text.Tokens[clean[0]].Comma)
            {
                found.Add(new SaidLabel(text.Raw(clean[0] - 1, clean[^1]), [], null, false, clean[0] - 1, clean[^1], Person: true));
                return;
            }
            while (clean.Count > 1 && !(clean.Count == 2 && text.Tokens[clean[0]].Word is "واحد" or "اداره" or "شعبه" or "بخش" && text.Tokens[clean[1]].Word is "مربوط" or "مربوطه") && text.Tokens[clean[^1]].Word is "خود" or "مربوطه" or "مربوط" or "ان" or "وی" or "او" or "را" or "هم" or "نیز" or "است" or "باید" or "بایست" or "بایستی" || (clean.Count is > 1 and < 3 && text.Tokens[clean[^1]].Word == "لازم")) clean.RemoveAt(clean.Count - 1);
            // «… و تاریخ حمل در سامانه ثبت نماید»: where it is entered
            if (clean.Count > 1 && clean.FindIndex(1, x => text.Tokens[x].Word == "در") is > 0 and var where && where + 1 < clean.Count && text.Tokens[clean[where + 1]].Word is "سامانه" or "سیستم" or "پرونده" or "فرم" or "لیست" or "فهرست" or "دفتر" or "ان" or "کارتابل") clean.RemoveRange(where, clean.Count - where);
            // «نوع وام از فهرست انواع وام»
            if (clean.Count > 3 && clean.FindIndex(1, x => text.Tokens[x].Word == "از" && text.Word(x + 1) is "فهرست" or "لیست") is > 0 and <= MaxWords and var chosen && chosen + 2 < clean.Count && clean.Count - chosen - 2 <= MaxWords)
            {
                found.Add(new SaidLabel(text.Raw(clean.Take(chosen).ToList()), [], text.Raw(clean.Skip(chosen + 2).ToList()), clean.Any(x => Optional.Contains(text.Tokens[x].Word)) || i.Any(x => Optional.Contains(text.Tokens[x].Word)), clean[0], clean[^1]));
                return;
            }
            // «محرز بودن یا نبودن تقلب»
            if (clean.Count is >= 4 and <= 9 && clean.FindIndex(x => text.Tokens[x].Word == "یا") is > 0 and var or && or + 1 < clean.Count && text.Tokens[clean[or + 1]].Word is "نبودن" or "نشدن" or "نداشتن" && text.Tokens[clean[or - 1]].Word is "بودن" or "شدن" or "داشتن")
            {
                var kept = text.Raw(clean.Take(or).ToList()) + (or + 2 < clean.Count ? " " + text.Raw(clean.Skip(or + 2).ToList()) : "");
                found.Add(new SaidLabel(kept, [], null, false, clean[0], clean[^1], YesNo: true));
                return;
            }
            // «مدت تمدید به ماه»، «میزان اضافه‌کار (به ساعت)»: the unit is not part of the name
            string? unit = null;
            if (clean.Count > 2 && text.Tokens[clean[^2]].Word == "به" && (Measures.Contains(text.Tokens[clean[^1]].Word) || Currencies.Contains(text.Tokens[clean[^1]].Word))) { unit = text.Tokens[clean[^1]].Word; clean.RemoveRange(clean.Count - 2, 2); }
            else if (i.Count is 1 or 2 && (Measures.Contains(text.Tokens[i[^1]].Word) || Currencies.Contains(text.Tokens[i[^1]].Word)) && (i.Count == 1 || text.Tokens[i[0]].Word is "به" or "بر" or "حسب" or "چند")) unit = text.Tokens[i[^1]].Word;
            // «امتیاز ۱ تا ۱۰»، «نمره از ۰ تا ۲۰»
            (decimal? Min, decimal? Max)? within0 = null;
            if (clean.Count is >= 4 and <= 8 && text.Tokens[clean[^1]].Number && text.Tokens[clean[^2]].Word == "تا" && text.Tokens[clean[^3]].Number && Limits(text, clean[^3..]) is { } range) { within0 = range; clean.RemoveRange(clean.Count - 3, 3); if (clean.Count > 1 && text.Tokens[clean[^1]].Word is "از" or "بین") clean.RemoveAt(clean.Count - 1); }
            // («امتیاز کیفیت، امتیاز نظم و امتیاز همکاری هر کدام از ۱ تا ۱۰»: of each of them)
            var ofEach = within0 is null ? 0 : clean.Count > 2 && text.Tokens[clean[^2]].Word == "هر" && text.Tokens[clean[^1]].Word is "کدام" or "یک" ? 2 : clean.Count > 1 && text.Tokens[clean[^1]].Word is "هرکدام" or "هریک" or "همگی" ? 1 : 0;
            if (ofEach > 0 && within0 is { } both0)
            {
                clean.RemoveRange(clean.Count - ofEach, ofEach);
                for (var x = 0; x < found.Count; x++) if (found[x] is { Options.Count: 0, YesNo: false, Person: false, Min: null, Max: null } other && LabelTypes.Of(other.Label) is null or "number") found[x] = other with { Min = both0.Min, Max = both0.Max };
            }
            // («نام فروشنده و قیمت هر کدام»: whose it is is no part of it)
            else if (within0 is null && clean.Count > 1 && !clean.Any(x => text.Tokens[x].Word == "و")) { var theirs = clean.Count > 2 && text.Tokens[clean[^2]].Word == "هر" && text.Tokens[clean[^1]].Word is "کدام" or "یک" ? 2 : text.Tokens[clean[^1]].Word is "هرکدام" or "هریک" ? 1 : 0; clean.RemoveRange(clean.Count - theirs, theirs); }
            // «نوع خرابی: سخت‌افزاری یا نرم‌افزاری» among others
            if (clean.Count > 1 && clean.FindIndex(1, x => text.Tokens[x].Colon) is > 0 and <= MaxWords and var parted && Choices(text, clean.Skip(parted).ToList()) is { Count: >= 2 } its && its.All(o => ComposerText.Words(o).Length <= 4))
            {
                found.Add(new SaidLabel(text.Raw(clean.Take(parted).ToList()).Trim(' ', ':', '«', '»'), its, null, false, clean[0], clean[^1]));
                return;
            }
            // («مهلت ۴ ساعت کاری» among them is how long it may take)
            if (clean.Count > 1 && text.Tokens[clean[0]].Word is "مهلت" or "ظرف" or "حداکثر" && text.Durations.Any(d => clean.Contains(d.From))) return;
            // «تیک «تداخل با سرویس‌ها»»، «یک تیک با عنوان «موجودی کافی است»»: a yes/no
            if (clean.Count > 2 && text.Tokens[clean[0]].Word is "یک" && text.Tokens[clean[1]].Word is "تیک" or "چکباکس") clean.RemoveAt(0);
            if (clean.Count > 3 && text.Tokens[clean[0]].Word is "تیک" or "چکباکس" && text.Tokens[clean[1]].Word is "با" or "به" or "برای" && text.Tokens[clean[2]].Word is "عنوان" or "نام" or "اسم" or "متن") clean.RemoveRange(1, 2);
            if (clean.Count > 1 && text.Tokens[clean[0]].Word is "تیک" or "چکباکس")
            {
                var ticked = text.Raw(clean.Skip(1).ToList()).Trim('«', '»', ' ');
                if (ComposerText.Words(ticked) is { Length: > 1 } says && Lexicon.State(says[^1])) ticked += " است";
                if (ticked.Length > 1) found.Add(new SaidLabel(ticked, [], null, clean.Any(x => Optional.Contains(text.Tokens[x].Word)), clean[1], clean[^1], YesNo: true));
                return;
            }
            // («هنگام تحویل، جدول اقلام … را پر می‌کند»: when)
            if (clean.Count > 0 && text.Tokens[clean[0]].Word is "هنگام" or "موقع" or "حین") return;
            // («نظر خود درباره تمدید»)
            var theirOwn = clean.Count > 2 && text.Tokens[clean[1]].Word is "خود" or "خودش" && text.Tokens[clean[2]].Word is "درباره" or "در" or "راجع" or "نسبت" or "پیرامون" or "برای" ? " " + text.Raw(clean[1], clean[1]) + " " : null;
            // («یه عکس»)
            if (clean.Count > 1 && text.Tokens[clean[0]].Word == "یک" && Lexicon.Data.Contains(text.Tokens[clean[1]].Word)) clean.RemoveAt(0);
            // («مشتری تلفنی خرابی دستگاه را اعلام می‌کند»: how it was told)
            if (clean.Count > 1 && text.Tokens[clean[0]].Word is "تلفنی" or "حضوری" or "کتبی" or "شفاهی" && !text.Tokens[clean[1]].Comma) clean.RemoveAt(0);
            var many = Papers(text, clean);
            if (many is { } so) clean.RemoveRange(0, so.Skip);
            var optional = clean.Any(x => Optional.Contains(text.Tokens[x].Word)) || i.Any(x => Optional.Contains(text.Tokens[x].Word));
            clean.RemoveAll(x => Optional.Contains(text.Tokens[x].Word) || Required.Contains(text.Tokens[x].Word));
            var question = clean.Count > 3 && text.Tokens[clean[^1]].Word is "نه" or "خیر" && text.Tokens[clean[^2]].Word == "یا";
            // («امتیاز کیفیت کار از نظر مدیر منابع انسانی»: whose view it is comes on top of what it is called)
            var view = clean.FindLastIndex(x => text.Tokens[x].Word == "از" && text.Word(x + 1) == "نظر");
            // («شرح کامل دلایل درخواست تمدید قرارداد نیروی پیمانی»: long, and still a name by its first word)
            var named = clean.Count > MaxWords && Lexicon.Data.Contains(text.Word(clean[0])) && !clean.Any(x => text.Word(x) is "که" or "را" or "رو" or "از" || Lexicon.Finite.Contains(text.Word(x)) || Lexicon.Continuous.Contains(text.Word(x)) || Lexicon.JoinedVerb(text.Word(x)));
            if (clean.Count == 0 || clean.Count > (question ? 14 : view is > 0 and <= MaxWords ? view + 2 + MaxWords : named ? 2 * MaxWords : MaxWords)) return;
            // «این که خبر جنبهٔ حقوقی دارد یا نه»: a yes/no
            if (question)
            {
                var inner = clean.SkipLast(2).SkipWhile(x => text.Tokens[x].Word is "این" or "اینکه" or "که" or "ان").ToList();
                if (inner.Count > 0) found.Add(new SaidLabel(Written(text, inner), [], null, false, inner[0], inner[^1], YesNo: true));
                return;
            }
            if (clean.Count > 0 && i.Count is >= 2 and <= 3 && i.All(x => text.Tokens[x].Word is "بله" or "خیر" or "بلی" or "نه" or "یا" or "اری" or "دارد" or "ندارد"))
            {
                found.Add(new SaidLabel(Written(text, clean), [], null, optional, clean[0], clean[^1], YesNo: true));
                return;
            }
            // «مانده فعلی و کافی بودن موجودی را ثبت می‌کند»
            if (clean.Count is >= 3 and <= 6 && text.Tokens[clean[1]].Word is "بودن" && i.Count == 0 && Lexicon.State(text.Tokens[clean[0]].Word))
            {
                found.Add(new SaidLabel(text.Raw(clean), [], null, optional, clean[0], clean[^1], YesNo: true));
                return;
            }
            if (clean.Any(x => (Lexicon.Finite.Contains(text.Tokens[x].Word) && !Lexicon.NounVerbs.Contains(text.Tokens[x].Word)) || Lexicon.Continuous.Contains(text.Tokens[x].Word) || Lexicon.JoinedVerb(text.Tokens[x].Word))) return;
            var label = text.Raw(clean).Trim(' ', '،', ',', '.', ':', '-', '«', '»');
            if (theirOwn is not null) label = label.Replace(theirOwn, " ", StringComparison.Ordinal);
            // («غذای خود»، «نیروی خود»: the «ی» only joined the two)
            if (text.Word(clean[^1] + 1) is "خود" or "خودش" or "خودشان" or "خویش" && label.Length > 3 && (label.EndsWith("ای", StringComparison.Ordinal) || label.EndsWith("وی", StringComparison.Ordinal)) && text.Word(clean[^1]) is not ("رای" or "جای" or "چای" or "پای")) label = label[..^1];
            // «عکسش»، «دلیلش»: the pronoun is not part of the name
            if (text.Tokens[clean[^1]] is { Ending: { } ending } && label.EndsWith(ending, StringComparison.Ordinal)) label = label[..^ending.Length].Trim();
            // «لیست اضافه‌کار نیروهایش»: whose they are is no part of it
            if (label.EndsWith("هایش", StringComparison.Ordinal) || label.EndsWith("هایشان", StringComparison.Ordinal)) label = label[..(label.LastIndexOf("هایش", StringComparison.Ordinal) + 2)];
            // «این‌ها را بنویسد»، «نظر حقوقی‌اش»
            while (clean.Count > 1 && text.Tokens[clean[^1]].Word is "اش" or "ش" or "شان" or "شون" or "خودش") { clean.RemoveAt(clean.Count - 1); label = text.Raw(clean); }
            if (text.Tokens[clean[0]].Word is "برای" or "در" or "به" or "از" or "با" or "جهت" or "طبق" or "درباره" or "راجع" or "پیرامون" or "بابت" && !(text.Tokens[clean[0]].Word == "بابت" && clean.Count == 1) && !(text.Tokens[clean[0]].Word == "از" && clean.Count == 2 && text.Tokens[clean[1]].Word is "تاریخ" or "ساعت") && !(text.Tokens[clean[0]].Word == "بابت" && clean.Count == 2 && text.Tokens[clean[1]].Word is "پرداخت" or "واریز" or "برداشت" or "انتقال" or "دریافت" or "هزینه") || (clean.Count == 1 && text.Tokens[clean[0]].Word is "درخواست" or "فرم" or "پرونده" or "کار")) return;
            // («اطلاعات (نام، مبلغ) را وارد می‌کند», «مشخصات (نام مشتری، تاریخ)»: what is in the brackets is what is written)
            List<SaidLabel>? Particulars() => i.Count > 0 && !i.Any(x => text.Word(x) == "یا") && List(text, i, within: true) is { Count: >= 2 } these && these.Count(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) * 2 >= these.Count ? these : null;
            if (clean.All(x => text.Tokens[x].Word is "اینها" or "انها" or "این" or "ان" or "ها" or "موارد" or "مورد" or "زیر" or "ذیل" or "اطلاعات" or "مراتب"))
            {
                if (!within && Particulars() is { } bare) found.AddRange(bare);
                return;
            }
            // «دو ضامن»، «۲ شاهد»: a place for each
            if (clean.Count is 2 or 3 && (text.Tokens[clean[0]].Word is "دو" or "سه" or "2" or "3") && text.Tokens[clean[1]].Word is "ضامن" or "شاهد" or "معرف" or "داور" or "وکیل" or "نماینده")
            {
                foreach (var nth in (text.Tokens[clean[0]].Word is "دو" or "2" ? new[] { "اول", "دوم" } : ["اول", "دوم", "سوم"])) found.Add(new SaidLabel(text.Raw([.. clean.Skip(1)]) + " " + nth, [], null, optional, clean[0], clean[^1]));
                return;
            }
            if (label.Length < 2 || text.Tokens[clean[0]].Number) return;
            // («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»، «اقلام درخواستی (نام کالا، تعداد، قیمت واحد)»: rows of these)
            if (!within && Table(text, clean, i) is { } columns)
            {
                found.Add(new SaidLabel(label, [], null, optional, clean[0], clean[^1], Columns: columns));
                return;
            }
            var limits = within0 ?? Limits(text, i);
            var (options, list) = limits is null ? Inside(text, i) : ([], null);
            // («اطلاعات شرکت (نام، شناسه ملی، شماره حساب، تلفن)»: each is written, none is chosen)
            if ((options.Count >= 2 || !within) && text.Tokens[clean[0]].Word is "اطلاعات" or "مشخصات" or "جزییات" or "ریز" && Particulars() is { } parts0)
            {
                var ofWhom = clean.Count > 1 ? " " + text.Raw([.. clean.Skip(1)]) : "";
                found.AddRange(parts0.Select(l => ComposerText.Norm(l.Label) is "نام" or "عنوان" or "نام کامل" ? l with { Label = l.Label + ofWhom } : l));
                return;
            }
            label = Its(text, clean, label);
            // («لیست اضافه‌کار نیروهایش را با ساعت و علت …»: how long, no time of the day)
            if (clean is [var hour] && text.Word(hour) is "ساعت" or "ساعات" && Enumerable.Range(Math.Max(0, hour - 14), Math.Min(14, hour)).Any(x => text.SentenceOf(x) == text.SentenceOf(hour) && (text.Word(x) == "اضافه" && text.Word(x + 1) is "کار" or "کاری" || text.Word(x) is "اضافهکار" or "اضافهکاری"))) label += " اضافه‌کار";
            found.Add(many is { } counted ? new SaidLabel(label, [], null, optional, clean[0], clean[^1], Min: counted.Count, Paper: true)
                : new SaidLabel(label, options, list, optional, clean[0], clean[^1], Unit: unit, Min: limits?.Min, Max: limits?.Max));
        }
    }

    /// <summary>
    /// «سه پیش‌فاکتور»، «حداقل دو عکس»، «۳ نسخه از قرارداد»: so many papers of one kind — how many, and how many words say so; null when it says
    /// nothing of the kind.
    /// </summary>
    internal static (int Count, int Skip)? Papers(ProcessText text, List<int> words)
    {
        string W(int k) => k >= 0 && k < words.Count ? text.Word(words[k]) : "";
        var k = W(0) == "حداقل" ? 1 : W(0) == "دست" && W(1) == "کم" ? 2 : 0;
        if (k + 1 >= words.Count || !PersianAmount.TryParse(W(k), out var n) || n.Value is < 2 or > 20 || n.Value % 1 != 0) return null;
        k++;
        if (k + 1 < words.Count && W(k) is "تا" or "عدد" or "نسخه" or "قطعه" or "برگ" or "فقره") k++;
        if (W(k) == "از" && k + 1 < words.Count) k++;
        return Lexicon.Paper(W(k), W(k + 1)) || W(k) is "فاکتور" or "رسید" or "قرارداد" or "فایل" or "پیشفاکتور" or "استعلام" || W(k) == "پیش" && W(k + 1) is "فاکتور" or "نویس" ? ((int)n.Value, k) : null;
    }

    /// <summary>These words of a clause name a table that is filled in («اعضای خانواده (نام، نسبت، تاریخ تولد) را ثبت می‌کند»), so nobody who does anything.</summary>
    internal static bool Tabled(ProcessText text, List<int> at, int from, int opens)
    {
        var closes = opens;
        while (closes < at.Count && text.Tokens[at[closes]].InParens && !(closes > opens && text.Tokens[at[closes]].Opens)) closes++;
        return closes < at.Count && at.Skip(closes).Any(i => text.Word(i) is "را" or "رو") && Table(text, at.GetRange(from, opens - from), at.GetRange(opens, closes - opens)) is not null;
    }

    /// <summary>The most columns of a table.</summary>
    private const int MaxColumns = 15;

    /// <summary>
    /// What each row of a table holds, when the brackets beside a name say so: any brackets of a «جدول», and those of several things («اقلام درخواستی»، «ضامن‌ها»،
    /// «فهرست کالاها») that hold information («نام، تعداد، قیمت») and not kinds of them («کالاها (خوراکی، پوشاک)»); null otherwise.
    /// </summary>
    private static List<SaidLabel>? Table(ProcessText text, List<int> name, List<int> inside)
    {
        if (inside.Count < 2 || inside.Any(i => text.Word(i) == "یا")) return null;
        var first = text.Word(name[0]);
        var next = name.Count > 1 ? text.Word(name[1]) : "";
        var table = first is "جدول" or "جدولی";
        var many = first is "اقلام" or "ردیفها" or "ردیفهای" or "اعضای" or "اعضا" || next is "ها" or "های" || Lexicon.Plural(first)
            // («لیست اموال (شماره اموال، شرح، تعداد)»: of whatever it is a list)
            || first is "اموال" || first is "فهرست" or "لیست" or "ریز" && name.Count > 1;
        if (!table && !many || first is "مشخصات" or "اطلاعات" or "جزییات") return null;
        var columns = List(text, inside, within: true);
        if (columns.Count is < 2 or > MaxColumns || columns.DistinctBy(c => ComposerText.Norm(c.Label)).Count() < columns.Count) return null;
        var data = columns.Count(c => Lexicon.IsData([.. ComposerText.Words(c.Label).Select(Lexicon.Read)]) || c.Options.Count > 0 || c.Min is not null || c.Max is not null);
        return table || data >= 2 && data * 2 >= columns.Count ? columns : null;
    }

    /// <summary>«(حداکثر ۵۰۰ میلیون ریال)»، «(۱ تا ۵)»، «(بین ۱۰ تا ۵۰ میلیون تومان)»، «(از ۱۰۰)»: from where to where it may be, when the brackets say nothing else;
    /// money in rials.</summary>
    internal static (decimal? Min, decimal? Max)? Limits(ProcessText text, List<int> at)
    {
        // («گروه سنی (۴ تا ۶ سال، ۷ تا ۹ سال)»: choices)
        if (at.Count is 0 or > 14 || at.Skip(1).Any(i => text.Tokens[i].Comma || text.Word(i) == "یا") || !at.Any(i => text.Tokens[i].Number || PersianAmount.TryParse(text.Word(i), out _))) return null;
        var words = at.Select(text.Word).ToList();
        // («بزرگ‌تر از صفر»: one word)
        for (var k = 0; k + 1 < words.Count; k++)
            if (words[k + 1] == "تر" && words[k] is "بزرگ" or "کوچک" or "پایین" or "بالا" or "کم" or "بیش") { words[k] += "تر"; words.RemoveAt(k + 1); at = [.. at.Where((_, i) => i != k + 1)]; }
        (PersianAmount.Result Value, int Next)? Number(int from)
        {
            (PersianAmount.Result, int)? best = null;
            for (var to = from + 1; to <= words.Count && to <= from + 8; to++)
            {
                if (words[to - 1] == "و") continue;
                if (!(text.Tokens[at[to - 1]].Number || PersianAmount.TryParse(words[to - 1], out _) || words[to - 1] is "تومان" or "ریال" or "هزار" or "میلیون" or "میلیارد" or "درصد" || Measures.Contains(words[to - 1]))) break;
                if (PersianAmount.TryParse(string.Join(' ', words.Skip(from).Take(to - from)), out var r)) best = (r, to);
            }
            return best;
        }
        static decimal Rials(PersianAmount.Result r) => r.Toman ? r.Value * 10 : r.Value;
        decimal? min = null, max = null;
        for (var k = 0; k < words.Count;)
        {
            var w = words[k];
            if (w is "و" or "عدد" or "عددی" or "از" && k + 1 < words.Count && words[k + 1] is "حداقل" or "حداکثر") { k++; continue; }
            if (w is "حداکثر" or "حداقل" || w is "بیشتر" or "بیش" or "بزرگتر" or "بالاتر" or "کمتر" or "کوچکتر" or "پایینتر" or "نهایت" or "دست" || w == "تا" && k + 1 < words.Count && words[k + 1] is "سقف" || w == "سقف")
            {
                var least = w is "حداقل" or "بیشتر" or "بیش" or "بزرگتر" or "بالاتر" or "دست";
                k++;
                while (k < words.Count && words[k] is "از" or "تا" or "سقف" or "کم" or "مبلغ") k++;
                if (Number(k) is not { } one) return null;
                if (least) min = Rials(one.Value); else max = Rials(one.Value);
                k = one.Next;
                continue;
            }
            if (w is "بین" or "از" or "تا") k++;
            if (Number(k) is not { } first) return null;
            if (first.Next < words.Count && words[first.Next] is "تا" or "الی" or "و" && Number(first.Next + 1) is { } second)
            {
                // («۱۰ تا ۵۰ میلیون تومان»: the scale and the currency are of both)
                var (a, b) = (first.Value, second.Value);
                var low = Rials(a with { Toman = a.Toman || b.Toman });
                foreach (var scale in new[] { 1_000_000_000m, 1_000_000m, 1_000m }) if (a.Value < 1000 && b.Value >= scale && b.Value % scale == 0 && a.Value * scale < b.Value) { low = Rials(new PersianAmount.Result(a.Value * scale, a.Toman || b.Toman)); break; }
                (min, max) = (low, Rials(b));
                k = second.Next;
                continue;
            }
            // «(از ۱۰۰)»، «(تا ۲۰ روز)»
            if (w is not ("از" or "تا")) return null;
            max = Rials(first.Value);
            k = first.Next;
        }
        return min is null && max is null || min > max ? null : (min, max);
    }

    /// <summary>What a label's parentheses say: its choices, or the list it is chosen from; words about its type say neither.</summary>
    private static (List<string> Options, string? List) Inside(ProcessText text, List<int> at)
    {
        if (at.Count == 0) return ([], null);
        var words = at.Select(i => text.Tokens[i].Word).ToList();
        var of = words.FindIndex(w => w is "فهرست" or "لیست");
        if (of > 0 && words[of - 1] == "از" && of + 1 < words.Count) return ([], text.Raw(at.Skip(of + 1).ToList()));
        // «انتخابی: عادی، اضطراری، زیرساختی»
        var skip = at.FindIndex(i => text.Tokens[i].Colon);
        if (skip > 0 && at.Take(skip).All(i => TypeWords.Contains(text.Tokens[i].Word))) at = at.Skip(skip).ToList();
        var options = Choices(text, at);
        return options.Count >= 2 ? (options, null) : ([], null);
    }

    /// <summary>The choices a list of words holds («پرداخت نشدن وجه، سوءاستفاده از کارت، ادعای نادرست»).</summary>
    public static List<string> Options(ProcessText text, List<int> at) => Choices(text, at);

    private static List<string> Choices(ProcessText text, List<int> at)
    {
        var parts = new List<List<int>> { new() };
        // «(یکی از عادی، فوری)»، «(گزینه‌ها: عادی، فوری)»
        if (at.FindIndex(i => text.Tokens[i].Colon) is > 0 and <= 3 and var said && at.Take(said).Any(i => text.Word(i) is "گزینه" or "گزینهها" or "انتخاب" or "مقادیر" or "حالت" or "حالات")) at = [.. at.Skip(said)];
        else if (text.Word(at.FirstOrDefault(-1)) is "یکی" or "یک" or "انتخاب" or "بین" or "از" && at.FindIndex(i => text.Word(i) is "از" or "بین") is >= 0 and <= 2) at = [.. at.SkipWhile(i => text.Word(i) is "یکی" or "یک" or "انتخاب" or "از" or "بین" or "میان" or "موارد" or "این" or "گزینه" or "ها" or "های")];
        foreach (var i in at)
        {
            var t = text.Tokens[i];
            if (parts[^1].Count > 0 && (t.Comma || t.Before.Contains('/') || t.Before.Contains('؛') || t.Word is "یا" || (t.Word is "و" && i == at.LastOrDefault(x => text.Tokens[x].Word == "و")))) parts.Add([]);
            if (t.Word is "یا" or "و" && parts[^1].Count == 0) continue;
            parts[^1].Add(i);
        }
        var all = parts.Where(p => p.Count is > 0 and <= 5).Select(p => text.Raw(p).Trim(' ', '،', ',', '«', '»')).Where(o => o.Length > 0).ToList();
        static bool Setting(string o) => ComposerText.Words(o).All(w => TypeWords.Contains(w) || Optional.Contains(w) || Required.Contains(w));
        // («نوع درخواست (عادی، ضروری)»: a kind like the other, not that it must be filled in)
        var plain = all.Where(o => !Setting(o)).Select(o => ComposerText.Words(o)).ToList();
        var kind = plain.Any(w => w is [var one] && Ordinary.Contains(one)) || plain.Count >= 2 && plain.All(w => w.Length <= 2 && !w.Any(x => char.IsDigit(x[0]) || Lexicon.Limits.Any(l => l[0] == x)));
        // («یک روز»: a length of time among them)
        return all.Where(o => ComposerText.Words(o) is [var many, var of] && (PersianAmount.TryParse(many, out _) || char.IsDigit(many[0])) && Measures.Contains(of) || !Setting(o) || kind && ComposerText.Norm(o) is "ضروری").Distinct().ToList();
    }

    /// <summary>What stands beside «ضروری» where it is a kind of request.</summary>
    internal static readonly HashSet<string> Ordinary = Lexicon.Set("عادی معمولی غیرضروری فوری اضطراری خیلی‌فوری مسکن ازدواج درمان درمانی رفاهی خودرو تعمیرات جاری غیرفوری اورژانسی بحرانی");
}
