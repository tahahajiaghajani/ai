using System.Text.RegularExpressions;
using Raval.Core.Ai;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The description of one form read by rules (the form agent, docs/spec/COMPOSER.md §9): its title («فرم درخواست وام»), the information it
/// lists — after «شامل»، «با فیلدهای» or a colon, or a line each — with their choices and what is optional, under the headings the text
/// gives («بخش مشخصات ضامن: …»), and what later sentences say of them («نوع شکایت از بین … انتخاب شود»، «توضیحات اختیاری است»).
/// A sentence that is none of these, or a list with words left over, is told (<see cref="FormOutline.Unread"/>); a text that lists
/// nothing gives its title alone.
/// </summary>
internal static partial class FormText
{
    private const int MaxFields = 80;

    private static readonly string[][] Lists = Lexicon.Phrases("شامل موارد زیر", "شامل فیلدهای زیر", "شامل فیلدهای", "شامل اطلاعات زیر", "شامل اطلاعات", "شامل", "با فیلدهای زیر", "با فیلدهای", "با موارد زیر", "با موارد",
        "با این اطلاعات", "با اطلاعات زیر", "با اطلاعات", "با این فیلدها", "با این موارد", "دارای فیلدهای", "دارای", "حاوی", "متشکل از", "مشتمل بر", "به شرح زیر", "با");
    /// <summary>Words of the request itself, not of the form's name («یک فرم … می‌خواهم»، «برایم بساز»).</summary>
    private static readonly HashSet<string> Asking = Lexicon.Set("لطفا یک یه فرم فرمی فرمم برای برایم برام میخواهم میخوام می خواهم خواهم خوام لازم داریم دارم داریم بساز بسازید بسازین طراحی کن کنید ایجاد درست تهیه نیاز نیازمند است هست که جهت ساخت ما من به را رو باید ساده کوچک کوتاه کامل جدید تازه");
    private static readonly HashSet<string> Holds = Lexicon.Set("داشته بگیرد بگیره بپرسد بپرسه شود بشه بشود گرفته پرسیده وارد ثبت باشد باشه دارد داره لازم اضافه بیاید بیاد");
    /// <summary>Verbs that end what is listed («… و شماره شبا باشد و کد ملی هم بگیرد»).</summary>
    private static readonly HashSet<string> Ends = Lexicon.Set("باشد باشه است هست دارد داره بگیرد بگیره گیرد شود بشود بشه بپرسد بپرسه باشند شوند بیاید بیاد کند کنه کن کنید بساز بسازید");
    private static readonly HashSet<string> Leads = Lexicon.Set("لطفا همچنین ضمنا و در ضمن نیز فیلدها فیلدهای فیلد ان موارد اطلاعات زیر هم");
    private static readonly HashSet<string> Must = Lexicon.Set("الزامی اجباری ضروری"), May = Lexicon.Set("اختیاری دلخواه");
    /// <summary>Words beside a label that say how it is entered («برآورد هزینه به ریال»، «مغایرت دارد یا نه»).</summary>
    private static readonly HashSet<string> Beside = Lexicon.Set("یا نه خیر بله بلی به ریال تومان درصد ساعت روز ماه سال عدد نفر نیز خود هم باید بتوان بتواند بشود شود کرد");
    private static readonly HashSet<string> All = Lexicon.Set("همه تمام کلیه بقیه سایر");

    private sealed class Section(string? title) { public string? Title = title; public List<SaidLabel> Labels = []; }

    /// <summary>«فرم اعلام مفقودی کارت (شماره پرسنلی، تاریخ مفقودی، محل مفقودی)»: the list in parentheses. An item holds no «،», so the commas
    /// split the list one way only: a long list that is not closed, or is followed by more, is not tried in every split of them.</summary>
    [GeneratedRegex(@"^\s*([^\s()،:.][^()،:\n.]{3,79}?)\s*\(([^()،]*(?:،[^()،]*){2,})\)\s*\.?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InParentheses();

    public static FormOutline Read(string description)
    {
        (description, var worked) = WorkedOut.Take(PlainText.Fold(description));
        var text = new ProcessText(FieldRule.Beside(TableText.Rewrite(InParentheses().Replace(description, "$1: $2"))));
        var sections = new List<Section> { new(null) };
        string? title = null;
        var unread = new List<string>();
        var headed = false;
        var sentences = Enumerable.Range(0, text.Tokens.Count).GroupBy(text.SentenceOf).Select(g => g.ToList()).ToList();
        List<SaidLabel> Found() => [.. sections.SelectMany(s => s.Labels)];
        int Add(IEnumerable<SaidLabel> labels)
        {
            var n = 0;
            foreach (var l in labels)
            {
                n++;
                if (Found().Any(x => PlanParser.SameLabel(x.Label, l.Label)) || Found().Count >= MaxFields) continue;
                sections[^1].Labels.Add(l);
            }
            return n;
        }
        for (var n = 0; n < sentences.Count; n++)
        {
            var at = sentences[n];
            string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
            // «۱- شعبه فعلی»
            var numbered = at.Count > 1 && text.Tokens[at[0]].Number && text.Tokens[at[1]].Before.AsSpan().IndexOfAny("-–.)ـ") >= 0;
            if (numbered) at = at[1..];
            // «بخش دوره:» above its lines
            if (n > 0 && W(0) is "بخش" or "قسمت" && at.Count is > 1 and <= 7 && n + 1 < sentences.Count && text.Tokens[sentences[n + 1][0]] is { Line: true, Colon: true }) { sections.Add(new Section(text.Raw(at[1..]))); headed = true; continue; }
            var bullet = numbered || text.Tokens[at[0]].Bullet || n > 0 && headed && text.Tokens[at[0]].Line && at.Count <= 12 && !at.Any(i => text.Tokens[i].Colon && !text.Tokens[i].InParens);
            // «- امتیاز (۱ تا ۵)»: a line each
            if (bullet && n > 0 && Add(LabelReader.Line(text, at)) > 0) continue;
            headed = false;
            var colon = at.FindIndex(1, i => text.Tokens[i].Colon && !text.Tokens[i].InParens);
            var opens = n == 0 || title is null ? Marker(text, at) : -1;
            var from = colon > 0 && (opens < 0 || colon < opens) ? colon : opens;
            if (title is null)
            {
                title = Named(text, from < 0 ? at : at.Take(from).ToList());
                if (from < 0) { headed = true; continue; }
            }
            else if (colon > 0)
            {
                // «بخش مشخصات ضامن: نام، …»، «نوع شکایت: خدمات شعبه، کارمزد»
                var head = at.Take(colon).ToList();
                var rest = at.Skip(colon).ToList();
                if (W(0) is "بخش" or "قسمت" || rest.Count == 0) { sections.Add(new Section(text.Raw(head.SkipWhile(i => text.Word(i) is "بخش" or "قسمت").ToList()))); from = colon; }
                else if (Known(text, head, Found()) is { } of && LabelReader.Options(text, rest) is { Count: >= 2 } given) { Replace(sections, of, of with { Options = given }); continue; }
                else if (!head.All(i => Leads.Contains(text.Word(i)) || Asking.Contains(text.Word(i))) && LabelReader.Line(text, at) is [{ Options.Count: >= 2 } one]) { Add([one]); continue; }
                from = colon;
            }
            else
            {
                if (Rule(text, at, sections)) continue;
                if (Choices(text, at, Found()) is { } chosen)
                {
                    if (Found().FirstOrDefault(l => PlanParser.SameLabel(l.Label, chosen.Label)) is { } known) Replace(sections, known, known with { Options = chosen.Options, List = chosen.List });
                    else Add([chosen]);
                    continue;
                }
                from = 0;
            }
            var (list, after) = Listed(text, at.Skip(from).ToList());
            // (a heading of the lines after it)
            if (list.Count == 0) { headed = true; continue; }
            for (; list.Count > 0; (list, after) = Listed(text, after))
                foreach (var part in Parts(text, list))
                {
                    var labels = LabelReader.List(text, part);
                    Add(labels);
                    // a word of the list that is in no label: something was said that is not in the form
                    // («میزان رضایت از ۱ تا ۵»: from where to where)
                    var held = labels.Any(l => l.Min is not null || l.Max is not null);
                    var left = part.Where(i => !(text.Tokens[i].InParens || held && (text.Tokens[i].Number || text.Word(i) is "از" or "تا" or "بین" or "و" or "حداقل" or "حداکثر") || labels.Any(l => i >= l.From && i <= l.To) || Beside.Contains(text.Word(i)) || Leads.Contains(text.Word(i)) || Asking.Contains(text.Word(i)) || Must.Contains(text.Word(i)) || May.Contains(text.Word(i)))).ToList();
                    if (left.Count > 0) unread.Add(labels.Count == 0 ? text.Raw(part) : text.Raw(left));
                }
        }
        WorkedOut.Apply(worked, [.. sections.Select(s => s.Labels)], [], (s, _, _, _) => unread.Add(s.Text));
        return new FormOutline(title is { Length: > 0 } ? title : "فرم جدید",
            [.. sections.Where(s => s.Labels.Count > 0).Select(s => new OutlineSection(s.Title, [.. s.Labels.Select(Field)]))], [.. unread.Distinct()]);
    }

    /// <summary>A list cut where a verb ends it and another goes on.</summary>
    private static IEnumerable<List<int>> Parts(ProcessText text, List<int> list)
    {
        var part = new List<int>();
        for (var k = 0; k < list.Count; k++)
        {
            var i = list[k];
            // («مغایرت دارد یا نه»، «قابل اجراست (بله/خیر)»: a question goes on)
            var asks = k + 2 < list.Count && text.Word(list[k + 1]) == "یا" && text.Word(list[k + 2]) is "نه" or "خیر" || k + 1 < list.Count && text.Word(list[k + 1]) is "بله" or "بلی" && text.Tokens[list[k + 1]].InParens;
            if (!Ends.Contains(text.Word(i)) || text.Tokens[i].InParens || asks) { part.Add(i); continue; }
            if (part.Count > 0) yield return part;
            part = [];
        }
        if (part.Count > 0) yield return part;
    }

    private static OutlineField Field(SaidLabel l)
    {
        return Of(ReadingForms.Field(l, "start"));
        static OutlineField Of(PlanField f) => new(f.Label, f.Type, f.Required, f.Options, f.Help, f.Lookup, null, f.Min, f.Max, f.MinLength, f.MaxLength, f.Default, f.Formula, f.Check, f.Columns.Count > 0 ? [.. f.Columns.Select(Of)] : null);
    }

    private static void Replace(List<Section> sections, SaidLabel old, SaidLabel now)
    {
        foreach (var s in sections) if (s.Labels.IndexOf(old) is >= 0 and var i) s.Labels[i] = now;
    }

    /// <summary>Where the list begins: after «شامل …», or «که» before what the form holds («فرمی که نام و … را داشته باشد»); -1 for none.</summary>
    private static int Marker(ProcessText text, List<int> at)
    {
        for (var k = 1; k < at.Count; k++)
        {
            if (text.Tokens[at[k]].InParens) continue;
            if (text.Starts(at[k], Lists) > 0 && k + 1 < at.Count) return k;
            if (text.Word(at[k]) == "که" && at.Skip(k + 1).Any(i => Holds.Contains(text.Word(i)))) return k;
        }
        return -1;
    }

    /// <summary>The words of a list, without what opens it and the verb that closes it, and what is said after it («… را می‌گیرد و عکس کارت را
    /// هم پیوست کند»).</summary>
    private static (List<int> List, List<int> After) Listed(ProcessText text, List<int> at)
    {
        var list = at.ToList();
        while (list.Count > 0 && (text.Starts(list[0], Lists) is var n && n > 0 || Leads.Contains(text.Word(list[0])) || Ends.Contains(text.Word(list[0])) || text.Word(list[0]) is "که" or "این" or "باید" or "می" or "بتوان" or "بتواند"))
            list.RemoveRange(0, Math.Min(list.Count, Math.Max(1, n)));
        // «متقاضی نام و کد ملی خود را وارد می‌کند»
        if (list.Count > 2 && Math.Max(text.Starts(list[0], Lexicon.Applicants), text.Word(list[0]) is "کاربر" or "مشتری" ? 1 : 0) is > 0 and var who && list.Any(i => text.Word(i) is "وارد" or "ثبت" or "پر" or "تکمیل" or "نویسد" or "بنویسد")) list.RemoveRange(0, who);
        // «… را داشته باشد»، «… هم لازم است»، «… از کاربر گرفته شود»، «… طراحی کن»
        var closes = list.FindIndex(i => text.Word(i) is "را" or "رو" && !text.Tokens[i].InParens);
        if (closes >= 0)
        {
            // the verb of it, then maybe another list
            var next = closes + 1;
            while (next < list.Count && (Holds.Contains(text.Word(list[next])) || Asking.Contains(text.Word(list[next])) || Ends.Contains(text.Word(list[next])) || Beside.Contains(text.Word(list[next])) || text.Word(list[next]) is "پر" or "تکمیل" or "پیوست" or "بارگذاری" or "نویسد" or "بنویسد" or "گرفت" or "از" or "کاربر")) next++;
            return (list.Take(closes).ToList(), list.Skip(next).ToList());
        }
        var end = list.FindLastIndex(i => !Holds.Contains(text.Word(i)) && !Asking.Contains(text.Word(i)) && text.Word(i) is not ("هم" or "نیز" or "از" or "کاربر" or "متقاضی")) + 1;
        return (end <= 0 ? [] : [.. list.Take(end)], []);
    }

    /// <summary>The form's name in the person's words, without the request around it.</summary>
    private static string Named(ProcessText text, List<int> at)
    {
        var kept = at.SkipWhile(i => Asking.Contains(text.Word(i))).ToList();
        while (kept.Count > 0 && Asking.Contains(text.Word(kept[^1]))) kept.RemoveAt(kept.Count - 1);
        if (kept.Count is 0 or > 12) return "";
        var name = text.Raw(kept).Trim(' ', ':', '،', '.', '-', '«', '»');
        return ComposerText.Words(name) is ["فرم", ..] ? name : "فرم " + name;
    }

    /// <summary>The label these words name among those listed.</summary>
    private static SaidLabel? Known(ProcessText text, List<int> at, IReadOnlyList<SaidLabel> labels) =>
        at.Count == 0 ? null : labels.FirstOrDefault(l => PlanParser.SameLabel(l.Label, text.Raw(at)));

    /// <summary>«توضیحات اختیاری است»، «همهٔ فیلدها الزامی‌اند»، «مدت نباید بیشتر از ۶۰ ماه باشد»، «شماره همراه اجباری است و شعبه تحویل اختیاری»: what is said of
    /// what was listed (<see cref="FieldRule.Said"/>).</summary>
    private static bool Rule(ProcessText text, List<int> at, List<Section> sections)
    {
        var labels = sections.SelectMany(s => s.Labels).ToList();
        SaidLabel? Listed(IReadOnlyList<int> words)
        {
            var said = words.Select(text.Word).Where(w => !Lexicon.Filler.Contains(w) || words.Count == 1).ToList();
            if (said.Count == 0) return null;
            string[] Of(SaidLabel l) => ComposerText.Words(l.Label).Select(Lexicon.Read).Where((w, _) => !Lexicon.Filler.Contains(w)).ToArray();
            return labels.FirstOrDefault(l => Of(l) is var its && its.Length == said.Count && its.Zip(said).All(x => ProcessText.SameWord(x.First, x.Second)))
                ?? (labels.Where(l => said.All(w => Of(l).Any(x => ProcessText.SameWord(x, w)))).ToList() is [var only] ? only : null);
        }
        if (FieldRule.Said(text, at, w => Listed(w) is not null) is { } rule)
        {
            // («همه … به جز شرح»: that one may be left empty)
            var but = rule.All ? at.FindIndex(i => text.Word(i) is "جز" or "غیر" or "بجز" or "مگر") : -1;
            var except = but > 0 && Listed(at.Skip(but + 1).TakeWhile(i => !Must.Contains(text.Word(i)) && !May.Contains(text.Word(i))).Where(i => text.Word(i) != "از").ToList()) is { } one ? one : null;
            var of = rule.All ? labels.Where(l => l != except && (rule.Rule.Must != true || !l.Optional) && (!rule.Rest || !l.Must && !l.Optional)).ToList()
                : rule.Names.Count > 0 ? [.. rule.Names.Select(Listed).OfType<SaidLabel>()] : labels.LastOrDefault(l => rule.Rule.Kind != "multiselect" || l.Options.Count > 0) is { } last ? [last] : [];
            var than = rule.Rule.Against is { } held && Listed(held.Than) is { } other ? $"{held.Op} [{other.Label}]" : null;
            foreach (var l in of) Replace(sections, l, rule.Rule.On(l) is var now && than is not null && !than.EndsWith($"[{l.Label}]", StringComparison.Ordinal) ? now with { Check = than } : now);
            if (except is not null) Replace(sections, except, except with { Optional = rule.Rule.Must == true });
            return of.Count > 0;
        }
        // each word that says it, and whether it says «may»: «لازم نیست» and «اجباری نیست» do
        var says = at.Where(i => May.Contains(text.Word(i)) || Must.Contains(text.Word(i))).Select(i => (At: i, May: May.Contains(text.Word(i)) || text.Word(i + 1) is "نیست" or "نیستند" or "نباشد")).ToList();
        if (says.Count == 0) return false;
        var named = labels.Select(l => (Label: l, At: text.Find(l.Label).Where(p => at.Contains(p.From) && at.Contains(p.To)).Select(p => p.To).DefaultIfEmpty(-1).First())).Where(x => x.At >= 0).ToList();
        if (named.Count == 0 && !at.Any(i => All.Contains(text.Word(i)))) return false;
        bool Of(int place) => says.Where(x => x.At > place).Select(x => (bool?)x.May).FirstOrDefault() ?? says[^1].May;
        // («فقط عکس اختیاری است و بقیه اجباری»: the others stay as they are)
        foreach (var (l, place) in named.Count > 0 ? named : [.. labels.Select(l => (l, -1))]) Replace(sections, l, l with { Optional = Of(place) });
        return true;
    }

    /// <summary>«نوع شکایت از بین خدمات شعبه، کارمزد و سایر انتخاب شود»، «وضعیت یکی از … باشد»، «گزینه‌های نوع کارت … و … است».</summary>
    private static SaidLabel? Choices(ProcessText text, List<int> at, IReadOnlyList<SaidLabel> labels)
    {
        string W(int k) => k >= 0 && k < at.Count ? text.Word(at[k]) : "";
        // «نوع وام از فهرست انواع وام انتخاب می‌شود»
        if (at.FindIndex(1, i => text.Word(i) is "فهرست" or "لیست" && text.Word(i - 1) == "از") is > 1 and <= 8 and var of)
        {
            var name = at.Take(of - 1).Where(i => text.Word(i) is not ("هم" or "نیز" or "را" or "باید")).ToList();
            var list = at.Skip(of + 1).TakeWhile(i => text.Word(i) is not ("انتخاب" or "باشد" or "می" or "برداشته" or "خوانده" or "می‌شود")).ToList();
            if (name.Count > 0 && list.Count is > 0 and <= 6)
                return Known(text, name, labels) is { } chosen ? chosen with { List = text.Raw(list) } : new SaidLabel(text.Raw(name), [], text.Raw(list), false, name[0], name[^1]);
        }
        for (var k = 1; k < at.Count - 1; k++)
        {
            var length = W(k) == "از" && W(k + 1) is "بین" or "میان" ? 2 : W(k) == "یکی" && W(k + 1) == "از" ? 2 : W(k) is "میتواند" or "میتونه" ? 1 : W(k) == "می" && W(k + 1) is "تواند" or "تونه" ? 2 : 0;
            if (length == 0) continue;
            var head = at.Take(k).Where((i, n) => !(n == 0 && Leads.Contains(text.Word(i))) && text.Word(i) is not ("هم" or "نیز" or "را" or "باید")).ToList();
            var end = at.FindLastIndex(i => text.Word(i) is not ("انتخاب" or "شود" or "بشه" or "بشود" or "باشد" or "باشه" or "است" or "گزینه" or "ها" or "را" or "کند" or "کنه"));
            var options = LabelReader.Options(text, at.Skip(k + length).Take(end - k - length + 1).ToList());
            if (head.Count is 0 or > 7 || options.Count < 2) return null;
            return Known(text, head, labels) is { } known ? known with { Options = options } : new SaidLabel(text.Raw(head), options, null, false, head[0], head[^1]);
        }
        return null;
    }
}
