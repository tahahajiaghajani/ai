using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Composer.Compile;

// §3.1 what nobody enters: a number worked out from other information of its form (PlanField.Formula), as a formula of the form builder.
internal sealed partial class CompileRun
{
    /// <summary>One piece of a formula: a label in brackets, a number, or what is done with them.</summary>
    [GeneratedRegex(@"\G\s*(?:\[(?<l>[^\[\]]{1,200})\]|(?<n>[0-9]{1,15}(?:\.[0-9]{1,6})?)|(?<o>[-+*/()]))")] private static partial Regex FormulaPart();

    private void Formulas()
    {
        var done = new HashSet<FieldInfo>();
        foreach (var form in _forms.Where(f => f.IsNew))
            foreach (var f in form.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Plan?.Formula)))
                WorkOut(form, f, done, []);
    }

    /// <summary>
    /// Makes a field a formula: read-only wherever it is shown, known where the last of what it is worked out from is entered. A formula that names
    /// something the form does not have, or that is no number, is told, and the field is entered as any other.
    /// </summary>
    private void WorkOut(FormInfo form, FieldInfo f, HashSet<FieldInfo> done, List<FieldInfo> above)
    {
        if (!done.Add(f)) return;
        var said = f.Plan!.Formula!;
        var expr = new StringBuilder();
        var of = new List<FieldInfo>();
        string? wrong = null;
        var at = 0;
        var parts = new List<Match>();
        while (at < said.TrimEnd().Length)
        {
            var m = FormulaPart().Match(said, at);
            if (!m.Success || m.Length == 0) { wrong = "فرمولش خوانا نیست"; break; }
            parts.Add(m);
            at = m.Index + m.Length;
        }
        foreach (var m in parts.TakeWhile(_ => wrong is null))
        {
            if (!m.Groups["l"].Success) { expr.Append(m.Groups["o"].Success ? $" {m.Groups["o"].Value} " : m.Groups["n"].Value); continue; }
            var label = PersianText.Clean(m.Groups["l"].Value);
            var n = ComposerText.Norm(label);
            var source = form.Fields.FirstOrDefault(x => x.Aliases.Any(a => ComposerText.Norm(a) == n)) ?? Added(form, label);
            if (source is null) { wrong = $"«{label}» در فرم «{form.Title}» نیست"; break; }
            if (source == f || above.Contains(source)) { wrong = "فرمولش به خودش برمی‌گردد"; break; }
            if (!string.IsNullOrWhiteSpace(source.Plan?.Formula)) WorkOut(form, source, done, [.. above, f]);
            if (!FieldTypes.Numeric.Contains(source.Type) && source.Type is not ("date" or "datetime" or "time")) { wrong = $"«{source.Label}» عدد نیست"; break; }
            if (!of.Contains(source)) of.Add(source);
            // (a percentage is entered as «۹», not «۰٫۰۹»)
            expr.Append(source.Type == "percent" ? $"(coalesce({source.Key}, 0) / 100)" : $"coalesce({source.Key}, 0)");
        }
        var js = expr.ToString();
        if (wrong is null && of.Any(x => x.Type is "date" or "datetime"))
        {
            // «[تاریخ پایان] - [تاریخ شروع] + 1»: the days between them, the first counted or not
            if (parts is [var last, { Groups: var minus }, var first, ..] && minus["o"].Value == "-" && of.Count == 2 && of.All(x => x.Type is "date" or "datetime") && last.Groups["l"].Success && first.Groups["l"].Success
                && (parts.Count == 3 || parts.Count == 5 && parts[3].Groups["o"].Value == "+" && parts[4].Groups["n"].Success))
                js = $"iif(isEmpty({of[0].Key}) || isEmpty({of[1].Key}), 0, diffDays({of[0].Key}, {of[1].Key}){(parts.Count == 5 ? " + " + parts[4].Groups["n"].Value : "")})";
            else wrong = "از تاریخ‌ها فقط فاصلهٔ دو تاریخ حساب می‌شود";
        }
        else if (wrong is null && of.Any(x => x.Type == "time"))
        {
            // «[ساعت پایان] - [ساعت شروع]»: the hours between them, over midnight too («۲۲:۳۰» to «۰۶:۰۰»); a time is kept as «HH:mm»
            static string Minutes(string key) => $"(toNumber({key}[0] + {key}[1]) * 60 + toNumber({key}[3] + {key}[4]))";
            if (parts is [{ Groups: var last }, { Groups: var minus }, { Groups: var first }] && last["l"].Success && minus["o"].Value == "-" && first["l"].Success && of.Count == 2 && of.All(x => x.Type == "time"))
                js = $"iif(isEmpty({of[0].Key}) || isEmpty({of[1].Key}), 0, round((({Minutes(of[0].Key)} - {Minutes(of[1].Key)} + 1440) % 1440) / 60, 2))";
            else wrong = "از ساعت‌ها فقط فاصلهٔ دو ساعت حساب می‌شود";
        }
        else if (wrong is null && of.Count > 0)
        {
            // (nothing is divided by nothing)
            var by = parts.Zip(parts.Skip(1)).Where(x => x.First.Groups["o"].Value == "/" && x.Second.Groups["l"].Success).Select(x => ComposerText.Norm(x.Second.Groups["l"].Value)).ToList();
            foreach (var x in of.Where(x => x.Aliases.Any(a => by.Contains(ComposerText.Norm(a))))) js = $"iif(coalesce({x.Key}, 0) == 0, 0, {js})";
            if (js.Contains('/')) js = $"round({js}, {(f.Type == "currency" ? 0 : 2)})";
        }
        if (wrong is null && of.Count == 0) wrong = "از هیچ اطلاعاتی حساب نمی‌شود";
        if (wrong is null && expressions.SyntaxError(js) is { } error) wrong = error.TrimEnd('.');
        if (wrong is not null)
        {
            Warning($"«{f.Label}» محاسباتی نشد و باید وارد شود: {wrong}.", form.Ref);
            return;
        }
        var def = f.Definition!;
        foreach (var rule in new[] { "validation", "default", "defaultExpr", "placeholder", "required" }) def.Remove(rule);
        if (!FieldTypes.Numeric.Contains(f.Type) || f.Type is "rating" or "slider") f.Type = of.Any(x => x.Type == "currency") ? "currency" : "number";
        def["type"] = f.Type;
        def["calc"] = js;
        def["readOnlyIf"] = "true";
        if (def["help"] is null) def["help"] = "خودکار حساب می‌شود: " + Shown(said);
        // (what is worked out from a sensitive number tells of it)
        if (of.Any(x => x.Sensitive) && !f.Sensitive)
        {
            f.Sensitive = true;
            def["sensitive"] = true;
            def["mask"] ??= "last4";
        }
        f.Worked = true;
        f.Required = false;
        // known where the last of them is entered
        f.FilledBy.Clear();
        var latest = of.Where(x => x.EnteredBy is not null).MaxBy(x => x.EnteredBy!.Order);
        f.AtStart = latest is null;
        if (latest is not null) f.FilledBy.AddRange(latest.FilledBy);
        Info($"«{f.Label}» را کسی وارد نمی‌کند؛ خودکار حساب می‌شود: {Shown(said)}.", form.Ref);
    }

    /// <summary>All of a table's column together («[جدول هزینه‌ها › مبلغ]»): a number entered where the table is; null when the form has no such column.</summary>
    private static FieldInfo? Added(FormInfo form, string label)
    {
        var parts = label.Split(PlanField.OfTable);
        if (parts.Length != 2) return null;
        var (table, column) = (ComposerText.Norm(parts[0]), ComposerText.Norm(parts[1]));
        if (form.Fields.FirstOrDefault(x => x.Columns.Count > 0 && x.Aliases.Any(a => ComposerText.Norm(a) == table)) is not { } t || t.Columns.FirstOrDefault(c => ComposerText.Norm(c.Label) == column) is not { } of) return null;
        var sum = new FieldInfo { Form = form, Key = $"sumOf({t.Key}, \"{of.Key}\")", Label = $"{of.Label} {t.Label}", Type = of.Type, Sensitive = of.Sensitive, AtStart = t.AtStart };
        sum.FilledBy.AddRange(t.FilledBy);
        return sum;
    }

    [GeneratedRegex(@"^\s*(?<o>[<>]=?)\s*\[(?<l>[^\[\]]{1,200})\]\s*(?:(?<s>[+\-−–])\s*(?<d>[Pp][0-9A-Za-z۰-۹]{1,20})\s*)?$")] private static partial Regex CheckParts();

    /// <summary>
    /// What a value is held to of the other information of its form (<see cref="PlanField.Check"/>): «تعداد تحویل‌شده» no more than «تعداد درخواستی». And of two
    /// dates that are the beginning and the end of one thing, the end is not before the beginning, said or not.
    /// </summary>
    private void Checks()
    {
        foreach (var form in _forms.Where(f => f.IsNew))
        {
            foreach (var f in form.Fields.Where(f => !f.Worked && f.Definition is not null && !string.IsNullOrWhiteSpace(f.Plan?.Check)))
            {
                var m = CheckParts().Match(f.Plan!.Check!);
                var n = ComposerText.Norm(PersianText.Clean(m.Groups["l"].Value));
                var other = m.Success ? form.Fields.FirstOrDefault(x => x != f && x.Aliases.Any(a => ComposerText.Norm(a) == n)) : null;
                // («از امروز به بعد»: the day it is entered)
                if (other is null && n == ComposerText.Norm(Reading.FieldRule.Today) && f.Type is "date" or "datetime" && (!m.Groups["d"].Success || Days(m) is not null)) { HoldToday(f, m.Groups["o"].Value, Days(m) ?? 0); continue; }
                if (other is null || m.Groups["d"].Success || !Hold(f, m.Groups["o"].Value, other)) Warning($"«{f.Label}» با «{PersianText.Clean(m.Success ? m.Groups["l"].Value : f.Plan.Check)}» سنجیده نمی‌شود: {(other is null ? $"چنین اطلاعاتی در فرم «{form.Title}» نیست" : "از یک جنس نیستند")}.", form.Ref);
            }
            foreach (var f in form.Fields.Where(f => !f.Worked && f.Type is "date" or "datetime" && (f.Definition?["validation"] as JsonObject)?["expr"] is null && f.Definition is not null))
                if (Reading.WorkedOut.Begins(f.Label) is { } name && form.Fields.Where(x => x != f && x.Type == f.Type && name(x.Label)).ToList() is [var start] && Hold(f, ">=", start))
                    Info($"«{f.Label}» پیش از «{start.Label}» پذیرفته نمی‌شود.", form.Ref);
        }
    }

    /// <summary>One value held to another of its kind, with the words the person who enters it reads.</summary>
    private static bool Hold(FieldInfo f, string op, FieldInfo other)
    {
        static string? Kind(string type) => FieldTypes.Numeric.Contains(type) ? "number" : type is "date" or "datetime" ? "date" : type == "time" ? "time" : null;
        if (Kind(f.Type) is not { } kind || kind != Kind(other.Type)) return false;
        var validation = f.Definition!["validation"] as JsonObject ?? new JsonObject();
        validation["expr"] = $"isEmpty({other.Key}) || {(kind == "date" ? $"diffDays(value, {other.Key}) {op} 0" : $"value {op} {other.Key}")}";
        var (more, less) = kind == "number" ? ("بیشتر از", "کمتر از") : ("پس از", "پیش از");
        validation["exprMessage"] = op switch
        {
            ">=" => $"«{f.Label}» نباید {less} «{other.Label}» باشد.", "<=" => $"«{f.Label}» نباید {more} «{other.Label}» باشد.",
            ">" => $"«{f.Label}» باید {more} «{other.Label}» باشد.", _ => $"«{f.Label}» باید {less} «{other.Label}» باشد.",
        };
        f.Definition["validation"] = validation;
        return true;
    }

    /// <summary>A date held to the day it is entered. (Whoever enters it is asked: a later step shows it read-only, and what is read-only is not checked again.)</summary>
    /// <param name="days">So many after it (less than none: before it): «حداقل سه روز قبل از تاریخ شروع درخواست شود».</param>
    private static void HoldToday(FieldInfo f, string op, int days = 0)
    {
        var validation = f.Definition!["validation"] as JsonObject ?? new JsonObject();
        validation["expr"] = $"diffDays(value, today()) {op} {days.ToString(CultureInfo.InvariantCulture)}";
        var so = $"{CompileText.Digits(Math.Abs(days))} روز {(days < 0 ? "پیش" : "پس")} از امروز";
        validation["exprMessage"] = days != 0 ? $"«{f.Label}» باید {(op[0] == '>' == days > 0 ? "دست‌کم" : "حداکثر")} {so} باشد." : op switch
        {
            ">=" => $"«{f.Label}» نباید پیش از امروز باشد.", "<=" => $"«{f.Label}» نباید پس از امروز باشد.",
            ">" => $"«{f.Label}» باید پس از امروز باشد.", _ => $"«{f.Label}» باید پیش از امروز باشد.",
        };
        f.Definition["validation"] = validation;
    }

    /// <summary>How many days a check is after the day it is entered; null where that is no number of days.</summary>
    private static int? Days(Match m) => m.Groups["d"].Success && Bpm.Calendar.IsoDuration.TryParse(PersianText.ToLatinDigits(m.Groups["d"].Value).ToUpperInvariant(), out var by) && by is { Hours: 0, Minutes: 0, Seconds: 0 } && !by.IsZero
        ? (int)by.Approximate.TotalDays * (m.Groups["s"].Value == "+" ? 1 : -1) : null;

    /// <summary>One comparison of what a field is asked under («[نوع مرخصی] = استعلاجی یا زایمان»).</summary>
    [GeneratedRegex(@"\G\s*(?:و\s+)?\[(?<l>[^\[\]]{1,200})\]\s*(?<o><=|>=|!=|=|<|>)\s*(?<v>\[[^\[\]]{1,200}\]|[^\[\]]{1,200}?)\s*(?=\s+و\s+\[|$)")] internal static partial Regex WhenPart();

    /// <summary>
    /// What is asked only in one case (<see cref="PlanField.When"/>: «گواهی پزشک» only for «[نوع مرخصی] = استعلاجی»), as the form's own condition: shown then, and required then if it
    /// is. A condition over what the form does not have, or what is entered later, is told, and the field may be left empty; so too of a form of the organisation that is reused, which
    /// is not changed: it asks as it does.
    /// </summary>
    private void Dependents()
    {
        foreach (var form in _forms.Where(f => !f.IsNew))
            foreach (var f in form.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Plan?.When)))
                if (f.Conditional) Info($"«{f.Label}» در فرم موجود «{form.Title}» شرط خودش را دارد و همان به کار می‌رود؛ شرح آن را فقط وقتی می‌خواهد که {Asking(f.Plan!.When!)}.", form.Ref);
                else Warning($"«{f.Label}» همیشه پرسیده می‌شود و اختیاری است: شرح آن را فقط وقتی می‌خواهد که {Asking(f.Plan!.When!)}، ولی فرم موجود «{form.Title}» چنین شرطی ندارد و تغییر نمی‌کند.", form.Ref);
        foreach (var form in _forms.Where(f => f.IsNew))
            foreach (var f in form.Fields.Where(f => !f.Worked && f.Definition is not null && !string.IsNullOrWhiteSpace(f.Plan?.When)).ToList())
            {
                var (expr, text, wrong) = Asked(form, f, f.Plan!.When!);
                if (wrong is not null)
                {
                    f.Required = false;
                    Warning($"«{f.Label}» همیشه پرسیده می‌شود و اختیاری است: {wrong}. شرط نمایش آن را در طراح فرم بگذارید.", form.Ref);
                    continue;
                }
                f.Definition!["visibleIf"] = expr;
                f.Conditional = true;
                f.When = text;
            }
    }

    /// <summary>«[نوع مرخصی] = استعلاجی» in words: ««نوع مرخصی» استعلاجی باشد».</summary>
    private static string Asking(string when) => string.Join(" و ", WhenPart().Matches(PersianText.Clean(when)).Select(m => $"«{PersianText.Clean(m.Groups["l"].Value)}» {m.Groups["o"].Value switch { ">" => "بیشتر از ", "<" => "کمتر از ", ">=" => "دست‌کم ", "<=" => "حداکثر ", _ => "" }}{m.Groups["v"].Value} {(m.Groups["o"].Value == "!=" ? "نباشد" : "باشد")}")) is { Length: > 0 } said
        ? said : $"«{PersianText.Clean(when)}»";

    private (string? Expr, string Text, string? Wrong) Asked(FormInfo form, FieldInfo f, string when)
    {
        var said = PersianText.Clean(when);
        var parts = new List<Compiled>();
        for (var at = 0; at < said.Length;)
        {
            var m = WhenPart().Match(said, at);
            if (!m.Success || m.Length == 0) return (null, "", $"شرط «{said}» خوانا نیست");
            at = m.Index + m.Length;
            var label = PersianText.Clean(m.Groups["l"].Value);
            var n = ComposerText.Norm(label);
            if (form.Fields.FirstOrDefault(x => x != f && x.Aliases.Any(a => ComposerText.Norm(a) == n)) is not { } source) return (null, "", $"«{label}» در فرم «{form.Title}» نیست");
            // (known by the time it is asked)
            if (source.EnteredBy is not null && (f.AtStart || f.EnteredBy is null || !f.FilledBy.All(s => source.FilledBy.Any(x => x == s || Precedes(x, s))))) return (null, "", $"«{source.Label}» هنوز وارد نشده است");
            var values = m.Groups["v"].Value.Split(" یا ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var op = m.Groups["o"].Value switch { "=" => values.Length > 1 ? ConditionOps.In : ConditionOps.Eq, "!=" => ConditionOps.Neq, ">" => ConditionOps.Gt, ">=" => ConditionOps.Gte, "<" => ConditionOps.Lt, _ => ConditionOps.Lte };
            var yes = FieldTypes.Boolean.Contains(source.Type) && values is [var one] && op == ConditionOps.Eq ? IsWord(one, YesWords) ? ConditionOps.IsTrue : IsWord(one, NoWords) ? ConditionOps.IsFalse : op : op;
            var over = new PlanCondition { Field = source.Label, Op = yes, Value = yes is ConditionOps.IsTrue or ConditionOps.IsFalse || values.Length > 1 ? null : values.FirstOrDefault(), Values = values.Length > 1 ? [.. values] : [] };
            if (over.Against is { } against && !form.Fields.Any(x => x != f && x.Aliases.Any(a => ComposerText.Norm(a) == ComposerText.Norm(against)) && !(x.EnteredBy is not null && (f.AtStart || f.EnteredBy is null || !f.FilledBy.All(s => x.FilledBy.Any(y => y == s || Precedes(y, s)))))))
                return (null, "", $"«{against}» در فرم «{form.Title}» نیست یا هنوز وارد نشده است");
            // (what is wrong with it is no error of the plan: the field is asked all the same)
            var before = _issues.Count;
            var made = FieldCondition(over, null, $"شرط «{f.Label}»", form.Ref);
            var errors = _issues.Skip(before).Where(i => i.Severity == ComposerIssue.Error).ToList();
            foreach (var e in errors) { _issues.Remove(e); _issueKeys.Remove((e.Severity, e.Message, e.Ref, e.Code)); }
            if (made.Expr is null || expressions.SyntaxError(made.Expr) is not null) return (null, "", errors.Count > 0 ? errors[0].Message.TrimEnd('.') : $"شرط «{said}» سنجیده نمی‌شود");
            parts.Add(made);
        }
        return parts.Count == 0 ? (null, "", "شرطش خالی است") : (parts.Count == 1 ? parts[0].Expr : string.Join(" && ", parts.Select(p => Paren(p.Expr!))), string.Join(" و ", parts.Select(p => p.Text)), null);
    }

    /// <summary>What is set on a field of a new form, for whoever checks the draft.</summary>
    private static List<string> InWords(FieldInfo f)
    {
        var said = new List<string>();
        if (f.Definition is not { } def) return said;
        if (f.Worked) said.Add("خودکار: " + Shown(f.Plan!.Formula!));
        if (f.Columns.Count > 0)
        {
            var worked = (f.Plan?.Columns ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Formula)).ToDictionary(c => ComposerText.Norm(c.Label), c => c.Formula!, StringComparer.Ordinal);
            said.Add("ستون‌ها: " + string.Join("، ", f.Columns.Select(c => worked.TryGetValue(ComposerText.Norm(c.Label), out var made) ? $"{c.Label} (خودکار: {Shown(made)})" : $"{c.Label} ({TypeLabel(c.Type).Split(" (")[0]})")));
        }
        var rules = def["validation"] as JsonObject;
        decimal? Of(string key) => rules?[key] is JsonValue v && decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
        void Between(decimal? least, decimal? most, string unit)
        {
            if (least is { } a && most is { } b) said.Add(a == b ? $"{CompileText.Number(a)}{unit}" : $"از {CompileText.Number(a)} تا {CompileText.Number(b)}{unit}");
            else if (least is { } from) said.Add($"دست‌کم {CompileText.Number(from)}{unit}");
            else if (most is { } to) said.Add($"حداکثر {CompileText.Number(to)}{unit}");
        }
        Between(Of("min"), Of("max"), f.Type switch { "currency" => " ریال", "percent" => " درصد", "files" => " فایل", "users" => " نفر", "multiselect" or "checkboxes" => " گزینه", _ => "" });
        Between(Of("minLength"), Of("maxLength"), " نویسه");
        if ((def["default"] ?? def["defaultExpr"]) is not null && PersianText.Clean(f.Plan?.Default) is { Length: > 0 } first) said.Add("در آغاز: " + first);
        if (f.Plan is not null && J.Str(rules ?? [], "exprMessage") is { } held) said.Add(held.TrimEnd('.'));
        if (f.When is { } when) said.Add("فقط وقتی " + when);
        return said;
    }

    /// <summary>A formula for people: «تعداد» × «قیمت واحد», «جمع «مبلغ» در «جدول هزینه‌ها»».</summary>
    internal static string Shown(string formula) => string.Concat(FormulaPart().Matches(formula).Select(m =>
        m.Groups["l"].Success ? m.Groups["l"].Value.Split(PlanField.OfTable) is [var table, var column] ? $"جمع «{PersianText.Clean(column)}» در «{PersianText.Clean(table)}»" : $"«{PersianText.Clean(m.Groups["l"].Value)}»" : m.Groups["n"].Success ? PersianText.ToPersianDigits(decimal.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture).ToString("0.######", CultureInfo.InvariantCulture)).Replace('.', '٫')
        : m.Groups["o"].Value switch { "*" => " × ", "/" => " ÷ ", "-" => " − ", "+" => " + ", var bracket => bracket }));
}
