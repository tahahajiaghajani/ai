using Raval.Core.Persian;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The forms the text itself gives (docs/spec/COMPOSER.md §2.1): what whoever starts enters on the start form, what each step
/// enters in a section of its own (or in a form of its own where the text says «در فرم جداگانه‌ای»), each under the text's own
/// words, its type from the label, its choices and its list as said. Nothing is added but an optional place for the result
/// of a step that enters nothing («نظر کارشناس حقوقی»، «تاریخ پرداخت»), so that the work leaves a trace; the person is told
/// (<see cref="Added"/>).
/// </summary>
internal static class ReadingForms
{
    public const string StartSection = "اطلاعات درخواست";

    /// <summary>A field the text does not name, and the step it was made for.</summary>
    public sealed record Added(string Label, string Step);

    public static List<PlanForm> Make(ReadingPlanner read, ProcessReading reading, List<Added> added)
    {
        var plan = read.Plan;
        var main = new PlanForm { Ref = "case", Title = Title(plan.Name), Role = FormRoles.Case };
        var forms = new List<PlanForm> { main };
        bool Known(string label) => forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields).Any(f => PlanParser.SameLabel(f.Label, label));

        var start = new PlanSection { Title = StartSection };
        foreach (var l in reading.Passages.FirstOrDefault(p => p.Act == Act.Start)?.Labels ?? [])
            if (!Known(l.Label) && start.Fields.All(f => !PlanParser.SameLabel(f.Label, l.Label))) start.Fields.Add(Field(l, "start"));
        if (reading.Passages.FirstOrDefault(p => p.Act == Act.Start) is { } begun && reading.FormOf(begun) is { } first)
        {
            start.Form = first;
            // (what the process is called says it already)
            if (ComposerText.Norm(first) != ComposerText.Norm(plan.Name)) start.Title = first;
        }
        if (start.Fields.Count > 0) main.Sections.Add(start);

        Distinguish(read);
        Apart(read, start.Fields);
        var made = read.Steps.GroupBy(s => s.Step.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Passage, StringComparer.Ordinal);
        foreach (var step in PlanParser.Flatten(plan.Steps).Where(s => s.Kind is StepKinds.Task or StepKinds.Approval))
        {
            var passage = made.GetValueOrDefault(step.Id);
            var section = new PlanSection { Title = step.Name };
            foreach (var fill in step.Fills)
            {
                // entered at the start too: the step completes it there
                if (Known(fill) || section.Fields.Any(f => PlanParser.SameLabel(f.Label, fill))) continue;
                var said = passage?.Labels.FirstOrDefault(l => PlanParser.SameLabel(l.Label, fill)) ?? passage?.Labels.FirstOrDefault(l => ComposerText.ContainsWords(fill, l.Label));
                section.Fields.Add(Field(said is null ? new SaidLabel(fill, [], null, false, 0, 0) : said with { Label = fill }, step.Id));
            }
            if (section.Fields.Count == 0 && step.Kind == StepKinds.Task && passage is not null && (Opinion(step, passage, reading) ?? Trace(step, passage, reading)) is { } result && !Known(result.Label))
            {
                section.Fields.Add(new PlanField { Label = result.Label, Type = result.Type, Step = step.Id });
                added.Add(new Added(result.Label, step.Name));
            }
            if (section.Fields.Count == 0) continue;
            if (passage is not null && step.Fills.Count > 0 && reading.FormOf(passage) is { } named) section.Title = section.Form = named;
            if (passage is null || !(passage.OwnForm || reading.EachForm) || step.Fills.Count == 0) { main.Sections.Add(section); continue; }
            var title = OwnTitle(passage, reading) ?? "فرم " + step.Name;
            section.Form = null;
            section.Title = title;
            forms.Add(new PlanForm { Ref = "form_" + step.Id, Title = title, Role = FormRoles.Step, Step = step.Id, Sections = [section] });
        }
        return forms;
    }

    private static string Title(string name) =>
        name.Length == 0 ? "فرم درخواست" : ComposerText.Words(name) is [var first, ..] && first == ComposerText.Norm("فرم") ? name : "فرم " + name;

    /// <summary>
    /// «از دومی شماره صندوق می‌گیریم»، «برای اولی معاون شعبه شماره صندوق را ثبت می‌کند»: asked at the start in one case and entered by somebody in another. A field that is hidden in that case is
    /// no place for it, so what is entered there is a field of its own, told apart by its case.
    /// </summary>
    private static void Apart(ReadingPlanner read, List<PlanField> start)
    {
        var only = start.Where(f => f.When is not null).ToList();
        if (only.Count > 0) Walk(read.Plan.Steps, []);

        void Walk(List<PlanStep> steps, List<PlanCondition> under)
        {
            foreach (var step in steps)
            {
                foreach (var f in only)
                    if (step.Fills.FindIndex(x => PlanParser.SameLabel(x, f.Label)) is >= 0 and var k
                        && under.FirstOrDefault(c => c is { Op: null or ConditionOps.Eq, Field: { } field, Value: { } } && f.When!.StartsWith($"[{field}] = ", StringComparison.Ordinal) && !f.When[(field.Length + 5)..].Split(" یا ").Any(v => ComposerText.Norm(v) == ComposerText.Norm(c.Value))) is { } other)
                        step.Fills[k] = $"{f.Label} ({other.Value})";
                foreach (var b in step.Branches) Walk(b.Steps, b.When is { } when ? [.. under, when, .. when.All] : under);
            }
        }
    }

    /// <summary>
    /// «اداره حقوقی … نظر، و اداره مالی … نظر خود را می‌نویسد»: a word that two steps enter is two pieces of information, each named with
    /// who gives it — unless a condition reads it, which means one.
    /// </summary>
    private static void Distinguish(ReadingPlanner read)
    {
        var steps = PlanParser.Flatten(read.Plan.Steps).Where(s => s.Kind is StepKinds.Task or StepKinds.Approval).ToList();
        var compared = TextEvidence.Compared(PlanParser.Flatten(read.Plan.Steps)).Select(ComposerText.Norm).ToHashSet(StringComparer.Ordinal);
        // (at the same time, or of one sentence: «اداره فناوری و اداره پشتیبانی هم‌زمان کار را انجام می‌دهند و هر کدام تاریخ پایان کار خود را ثبت می‌کند»)
        var beside = PlanParser.Flatten(read.Plan.Steps).Where(s => s.Kind == StepKinds.Parallel).Select(p => p.Branches.Select(b => PlanParser.Flatten(b.Steps).Select(s => s.Id).ToHashSet(StringComparer.Ordinal)).ToList()).ToList();
        var said = read.Steps.GroupBy(s => s.Step.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Passage, StringComparer.Ordinal);
        bool Together(PlanStep a, PlanStep b) => beside.Any(p => p.FindIndex(x => x.Contains(a.Id)) is >= 0 and var one && p.FindIndex(x => x.Contains(b.Id)) is >= 0 and var other && one != other) || said.TryGetValue(a.Id, out var pa) && said.TryGetValue(b.Id, out var pb) && (pa == pb
            // («هر دو شماره مصوبه را ثبت می‌کنند»: told of both at once)
            || pa.Labels.Any(l => l.From >= 0 && pb.Labels.Any(m => m.From == l.From && PlanParser.SameLabel(m.Label, l.Label))));
        foreach (var same in steps.SelectMany(s => s.Fills.Select(f => (Step: s, Label: f))).GroupBy(x => ComposerText.Norm(x.Label), StringComparer.Ordinal).Where(g => g.Count() > 1).ToList())
        {
            if (compared.Contains(same.Key)) continue;
            if (same.Key.Contains(' '))
            {
                var by = same.Select(x => x.Step).ToList();
                if (by.Select(s => s.Actor is { } a ? ReadingPlanner.Called(a) : "").Distinct(StringComparer.Ordinal).Count() < 2) continue;
                if (!by.Any(a => by.Any(b => a != b && Together(a, b))) && ComposerText.Words(same.Key)[0] is not ("نظر" or "نتیجه" or "امتیاز" or "نمره" or "توضیح" or "توضیحات" or "پاسخ" or "ملاحظات")) continue;
                if (by.Any(s => s.Actor is not { } a || ReadingPlanner.Called(a).Length == 0)) continue;
            }
            foreach (var (step, label) in same)
                if (step.Actor is { } who && ReadingPlanner.Called(who) is { Length: > 0 } called) step.Fills[step.Fills.IndexOf(label)] = label + " " + called;
        }
    }

    /// <summary>More than one paper («مدارک ثبتی»، «پیش‌فاکتورها»).</summary>
    private static bool Several(string[] words) => words.Any(w => w is "ها" or "های" or "مدارک" or "مستندات" or "تصاویر" or "اسناد" or "ضمایم" or "پیوست‌ها" || w.EndsWith("های", StringComparison.Ordinal) || w.Length > 4 && w.EndsWith("ها", StringComparison.Ordinal));

    internal static PlanField Field(SaidLabel l, string step)
    {
        // («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»: rows of these)
        if (l.Columns is { Count: > 0 } columns)
            return new PlanField { Label = l.Label, Type = "grid", Step = step, Required = !l.Optional, Columns = [.. columns.Select(c => Column(Field(c, step)))] };
        var words = ComposerText.Words(l.Label);
        // «رسانه‌های هدف (سایت، خبرگزاری، …)»: more than one of them
        var many = l.Options.Count >= 2 && (words.Length > 1 && words[1] is "ها" or "های" || words.Length > 0 && (words[0].EndsWith("های", StringComparison.Ordinal) || words[0].EndsWith("ها", StringComparison.Ordinal)));
        var type = l.Person ? "user" : l.YesNo ? l.Kind is "switch" ? "switch" : "checkbox" : l.List is not null ? "lookup" : l.Kind is { } said && Told(said, l) is { } entered ? entered
            : l.Paper ? (Several(words) || l.Min > 1 ? "files" : "file") : LabelTypes.Settle(l.Label, many ? "multiselect" : null, l.Options.Count);
        // «میزان اضافه‌کار (به ساعت)»، «سهم از درآمد به درصد»، «مدت قرارداد به ماه»: what it is counted in
        var unit = type is "checkbox" or "switch" or "lookup" or "select" or "radio" or "multiselect" ? null : l.Unit;
        if (unit is not null) type = ComposerText.Norm(unit) switch { "درصد" => "percent", "ریال" or "تومان" => "currency", _ => "number" };
        // («کیفیت (۱ تا ۵)»: a number, whatever it is called)
        // («سه پیش‌فاکتور»: so many files)
        if ((l.Min is not null || l.Max is not null) && !(l.Paper && type == "files")) type = type is "currency" or "percent" or "number" or "decimal" or "rating" ? type : "number";
        // («کد پرسنلی (۶ رقمی)»: its digits are counted, not its amount)
        var letters = l.Least is not null || l.Most is not null;
        if (letters && LabelTypes.Counted(type)) type = "text";
        return new PlanField
        {
            Label = l.Label, Type = type, Min = l.Min, Max = l.Max, Options = [.. l.Options], Lookup = l.List, Step = step, Help = unit is null or "عدد" || type is "percent" or "currency" ? null : "به " + unit,
            MinLength = LabelTypes.Sure(type) ? null : l.Least, MaxLength = LabelTypes.Sure(type) ? null : l.Most, Default = l.Given, Formula = l.Formula, Check = l.Check, When = l.When,
            // a yes/no left empty says «no»; papers are asked for when the text names them, not when it only leaves room for them; and nobody
            // must have a remark — unless the text says so
            Required = l.Formula is null && type is not ("checkbox" or "switch") && (l.Must || !l.Optional && !(type is "file" or "files" && words.Any(w => w is "پیوست" or "ضمیمه" or "مستندات"))
                && words is not (["توضیحات"] or ["توضیح"] or ["ملاحظات"] or ["یادداشت"] or [_, "تکمیلی"] or ["سایر", "توضیحات"])),
        };
    }

    /// <summary>A column of a table: a row holds no table and takes nothing from another list; whoever leaves a remark or a paper out may.</summary>
    private static PlanField Column(PlanField f)
    {
        if (f.Type == "lookup") (f.Type, f.Lookup) = (f.Options.Count > 0 ? "select" : "text", null);
        f.Check = f.When = null;
        if (f.Type is "file" or "files" or "image") f.Required = false;
        return f;
    }

    /// <summary>The type the text gives a field, held to what its name leaves no doubt of: «برآورد قیمت (عدد)» is money, «کد ملی (عدد)» a national code,
    /// «توضیحات (متن)» a long text; null when it says none that can be («کشویی» without its choices).</summary>
    private static string? Told(string kind, SaidLabel l)
    {
        var own = LabelTypes.Settle(l.Label, null, l.Options.Count >= 2 ? l.Options.Count : 0);
        return kind switch
        {
            // (a number on another card than a bank's: digits nobody can check)
            ProcessReading.OtherCard => "text",
            "select" or "radio" or "multiselect" => l.Options.Count >= 2 ? kind : null,
            "number" => LabelTypes.Counted(own) || LabelTypes.Sure(own) && own is not ("date" or "datetime") ? own : "number",
            "text" => own is "textarea" || LabelTypes.Sure(own) && own is not ("date" or "datetime") ? own : "text",
            "date" => own == "datetime" ? own : "date",
            "file" => own is "files" or "image" ? own : "file",
            _ => kind,
        };
    }

    /// <summary>Work and the day it was done on («پرداخت» → «تاریخ پرداخت»).</summary>
    private static readonly Dictionary<string, string> Dated = new[]
    {
        ("پرداخت", "تاریخ پرداخت"), ("واریز", "تاریخ واریز"), ("تحویل", "تاریخ تحویل"), ("انتقال", "تاریخ انتقال"), ("منتقل", "تاریخ انتقال"), ("نصب", "تاریخ نصب"), ("ارسال", "تاریخ ارسال"), ("فرستاده", "تاریخ ارسال"),
        ("اجرا", "تاریخ اجرا"), ("خرید", "تاریخ خرید"), ("برگزار", "تاریخ برگزاری"), ("بازدید", "تاریخ بازدید"), ("منتشر", "تاریخ انتشار"), ("انتشار", "تاریخ انتشار"),
    }.ToDictionary(x => ComposerText.Norm(x.Item1), x => x.Item2, StringComparer.Ordinal);

    /// <summary>Papers: what is issued or prepared is the paper itself.</summary>
    private static readonly HashSet<string> Papers = Lexicon.Set("حکم نامه گواهی قرارداد ابلاغ مجوز فاکتور گزارش پیش‌نویس تعهدنامه رسید صورتجلسه حواله معرفینامه رضایتنامه وکالتنامه ضمانتنامه صورتحساب قبض فیش مدرک مدارک مستندات بخشنامه آگهی");

    /// <summary>What a step that enters nothing leaves behind, by its work: the answer it gives, the paper it issues, what an inquiry
    /// found, the day it was done; null when the work says nothing of the kind.</summary>
    private static (string Label, string Type)? Trace(PlanStep step, Passage passage, ProcessReading reading)
    {
        var clauses = passage.Clauses.Where(c => c.HasVerb).ToList();
        var words = clauses.SelectMany(c => c.At).Where(i => !reading.Text.Tokens[i].InParens).Select(reading.Text.Word).ToList();
        var name = ComposerText.Words(step.Name);
        if (words.Contains("پاسخ") || name.Contains("پاسخ"))
            return ("پاسخ" + (words.FirstOrDefault(w => w is "شکایت" or "نامه" or "درخواست" or "استعلام" or "سوال") is { } of ? " " + of : " داده‌شده"), "textarea");
        if (words.Contains("استعلام") || name.Contains("استعلام"))
            return words.Contains("قیمت") ? ("قیمت استعلام‌شده", "currency") : ("نتیجهٔ استعلام", "textarea");
        // «صدور حکم مأموریت»، «تهیهٔ گزارش بازدید»: the paper
        if (name.Length is > 1 and <= 6 && name[0] is "صدور" or "تهیه" or "تنظیم" or "تدوین" or "نوشتن" or "اوردن" or "ارایه" or "اخذ" or "گرفتن" && Papers.Contains(name[1]) && step.Name.IndexOf(' ') is > 0 and var space)
            return (step.Name[(space + 1)..].Trim(), "file");
        // («رئیس اداره شرکت را انتخاب می‌کند»: which one it was)
        if (name.Length is > 1 and <= 5 && name[0] == "انتخاب" && name[1] is not ("توسط" or "یکی" or "یک" or "و") && step.Name.IndexOf(' ') is > 0 and var chosen && (step.Actor is null || !ComposerText.ContainsWords(step.Name, ReadingPlanner.Called(step.Actor) is { Length: > 0 } whose ? whose : "\0")))
            return (step.Name[(chosen + 1)..].Trim() + " انتخاب‌شده", "text");
        if (words.Any(w => w is "ثبتنام") || words.Zip(words.Skip(1)).Any(w => w is ("ثبت", "نام"))) return ("وضعیت ثبت‌نام", "text");
        foreach (var c in clauses)
            if (reading.VerbNoun(c) is { } noun && Dated.TryGetValue(noun, out var date)) return (date, "date");
        // («پرداخت را انجام می‌دهد»)
        return words.Contains("انجام") && words.FirstOrDefault(Dated.ContainsKey) is { } done ? (Dated[done], "date") : null;
    }

    /// <summary>What a step that only reviews may write: what it found about the thing it reviews («نتیجهٔ بررسی تأمین اعتبار»), else its
    /// opinion («نظر کارشناس اعتبارات»); null when it does something else.</summary>
    private static (string Label, string Type)? Opinion(PlanStep step, Passage passage, ProcessReading reading)
    {
        if (!passage.Clauses.Any(c => c.HasVerb && c.At.Any(i => Lexicon.Review.Contains(reading.Text.Word(i)) && !reading.Text.Tokens[i].InParens && reading.Text.Word(i - 1) is not ("فرم" or "برگه" or "کاربرگ")))
            && !(passage.Title is { } title && ComposerText.Words(title).Any(Lexicon.Review.Contains))) return null;
        var called = step.Actor is { } who ? ReadingPlanner.Called(who) : "";
        // «نظر حقوقی» is what a legal expert gives, whoever they are
        if (ComposerText.Words(called).Contains("حقوقی")) return ("نظر حقوقی", "textarea");
        var about = ComposerText.Words(step.Name).Length > 1 && !(called.Length > 0 && ComposerText.ContainsWords(step.Name, called));
        return (about || called.Length == 0 ? "نتیجهٔ " + step.Name : "نظر " + called, "textarea");
    }

    /// <summary>The name the text gives a form of its own: quoted, or «صورت‌جلسهٔ کمیته».</summary>
    private static string? OwnTitle(Passage passage, ProcessReading reading)
    {
        var text = reading.Text;
        foreach (var c in passage.Clauses)
        {
            // (the words of a labelled line — «فرم جداگانه «صورت‌جلسه مصاحبه» با این فیلدها: …» — stand before its value)
            var at = c.At.Count == 0 ? [] : c.At.Concat(Enumerable.Range(Math.Max(0, c.At[0] - 9), Math.Min(9, c.At[0])).Where(i => text.Tokens[i].Quoted)).Distinct().Order().ToList();
            var quoted = at.Where(i => text.Tokens[i].Quoted).ToList();
            if (quoted.Count is > 0 and <= 8) return PlanParser.Short(text.Raw(quoted).Trim('«', '»', ' '), 80);
            var minutes = at.FindIndex(i => text.Word(i) is "صورتجلسه" || (text.Word(i) == "صورت" && text.Word(i + 1) == "جلسه"));
            if (minutes < 0) continue;
            var name = at.Skip(minutes).TakeWhile((i, k) => k == 0 || (k < 4 && text.Tokens[i].Before.Length == 0 && text.Word(i) is not ("را" or "با" or "در" or "شامل" or "ثبت" or "می" or "جداگانه") && !Lexicon.Finite.Contains(text.Word(i)))).ToList();
            return PlanParser.Short(text.Raw(name), 80);
        }
        return null;
    }
}
