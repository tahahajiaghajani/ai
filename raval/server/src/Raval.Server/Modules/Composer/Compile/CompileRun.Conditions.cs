using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Compile;

// §3.5 conditions: a plan condition → a JavaScript expression over the case variables (field keys, tasks.<node>.outcome).
// Every failure is an error with a repairable code; a condition is never dropped.
internal sealed partial class CompileRun
{
    /// <summary>A compiled condition: its Persian text, and its expression (null when it could not be compiled — an error
    /// says why).</summary>
    private sealed record Compiled(string Text, string? Expr);

    private static readonly string[] ApproveWords = ["approve", "approved", "تأیید", "تایید", "تأیید شد", "موافقت", "قبول"];
    private static readonly string[] RejectWords = ["reject", "rejected", "رد", "رد شد", "عدم تأیید", "عدم تایید", "مخالفت"];
    private static readonly string[] DoneWords = ["done", "انجام شد", "انجام", "انجام شده"];
    private static readonly string[] NegativeWords = ["رد", "عدم", "انصراف", "لغو", "نه", "مخالفت", "بازگشت", "برگشت"];
    private static readonly string[] YesWords = ["بله", "آری", "true", "درست", "دارد", "هست", "زده شده", "انتخاب شده", "بلی"];
    private static readonly string[] NoWords = ["خیر", "نه", "false", "نادرست", "ندارد", "نیست", "زده نشده", "انتخاب نشده"];

    /// <summary>Types whose value is text the person types (or digits): compared as written.</summary>
    private static readonly HashSet<string> TextTypes =
        ["text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode"];

    /// <summary>Identifiers people type with Latin digits whatever they see: a value in the plan is compared that way.</summary>
    private static readonly HashSet<string> DigitTypes = ["mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode"];

    /// <summary>Outcomes first (conditions name them), then every step's condition and every decision branch's.</summary>
    private void CompileConditions()
    {
        foreach (var s in _all.Where(x => x.Person)) Outcomes(s);
        foreach (var s in _all)
        {
            if (s.Plan.OnlyIf is { } onlyIf)
            {
                var c = Condition(onlyIf, s, $"شرط «{s.Name}»", s.Id);
                s.OnlyIfText = c.Text;
                s.OnlyIfExpr = c.Expr;
                s.OnlyIfFailed = c.Expr is null;
            }
            if (s.Kind != StepKinds.Decision) continue;
            for (var i = 0; i < s.Branches.Count; i++)
            {
                var b = s.Plan.Branches[i];
                var name = PersianText.Clean(b?.Name);
                if (b is null || b.Otherwise)
                {
                    s.BranchConditions.Add((name.Length > 0 ? name : "در غیر این صورت", null, b is not null, false));
                    continue;
                }
                if (b.When is null)
                {
                    s.BranchConditions.Add((name.Length > 0 ? name : null, null, false, true));
                    continue;
                }
                var c = Condition(b.When, s, $"شرط مسیر «{(name.Length > 0 ? name : CompileText.Digits(i + 1))}» از «{s.Name}»", s.Id);
                s.BranchConditions.Add((c.Text, c.Expr, false, c.Expr is null));
            }
        }
    }

    // ------------------------------------------------------------------------------------------ outcomes
    /// <summary>
    /// The outcomes a person step offers besides the engine's own (approval: approve/reject, a task: done), with Latin keys
    /// made from their labels. An approval keeps approve and reject (a rejection still needs a reason); a task's outcomes
    /// replace «انجام شد».
    /// </summary>
    private void Outcomes(StepInfo s)
    {
        var approval = s.Kind == StepKinds.Approval;
        var extras = (s.Plan.Outcomes ?? []).Select(PersianText.Clean).Where(x => x.Length > 0).Distinct().ToList();
        if (approval) extras.RemoveAll(x => IsWord(x, ApproveWords) || IsWord(x, RejectWords));
        if (extras.Count == 0) return;
        var outcomes = approval ? EngineDefaults(true) : [];
        var keys = outcomes.Select(o => o?["key"]?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal);
        var n = 0;
        foreach (var label in extras)
        {
            n++;
            var key = FormAi.KeyFrom(label);
            if (key.StartsWith("field", StringComparison.Ordinal)) key = "outcome" + n;
            var candidate = key;
            for (var i = 2; !keys.Add(candidate); i++) candidate = key + i;
            var negative = NegativeWords.Any(w => ComposerText.ContainsWords(label, w));
            outcomes.Add(new JsonObject
            {
                ["key"] = candidate, ["label"] = label,
                ["type"] = negative ? "negative" : approval ? "neutral" : "positive",
            });
        }
        s.Outcomes = outcomes;
    }

    private static JsonArray EngineDefaults(bool approval) => approval
        ?
        [
            new JsonObject { ["key"] = "approve", ["label"] = "تأیید", ["type"] = "positive" },
            new JsonObject { ["key"] = "reject", ["label"] = "رد", ["type"] = "negative", ["requireComment"] = true },
        ]
        : [new JsonObject { ["key"] = "done", ["label"] = "انجام شد", ["type"] = "positive" }];

    private static bool IsWord(string text, string[] words) =>
        words.Any(w => ComposerText.Norm(w) == ComposerText.Norm(text) || string.Equals(w, text.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The key of one of a step's outcomes, by key or label.</summary>
    private static (string Key, string Label)? OutcomeOf(StepInfo s, string? wanted)
    {
        var text = PersianText.Clean(wanted);
        if (text.Length == 0) return null;
        var list = (s.Outcomes ?? EngineDefaults(s.Kind == StepKinds.Approval)).OfType<JsonObject>()
            .Select(o => (Key: J.Str(o, "key") ?? "", Label: J.Str(o, "label") ?? ""))
            .ToList();
        foreach (var o in list)
            if (string.Equals(o.Key, text, StringComparison.OrdinalIgnoreCase) || ComposerText.Norm(o.Label) == ComposerText.Norm(text)) return o;
        if (s.Kind == StepKinds.Approval)
        {
            if (IsWord(text, ApproveWords)) return list.FirstOrDefault(o => o.Key == "approve");
            if (IsWord(text, RejectWords)) return list.FirstOrDefault(o => o.Key == "reject");
        }
        else if (IsWord(text, DoneWords) && list.FirstOrDefault(o => o.Key == "done") is { Key.Length: > 0 } done) return done;
        return null;
    }

    // ------------------------------------------------------------------------------------------ conditions
    /// <summary>
    /// One condition at a place in the process (<paramref name="at"/>: the step it decides, or the decision whose branch
    /// it chooses): its own comparison, every one of <see cref="PlanCondition.All"/> (and) and at least one of
    /// <see cref="PlanCondition.Any"/> (or).
    /// </summary>
    private Compiled Condition(PlanCondition c, StepInfo at, string what, string reference)
    {
        var parts = new List<string>();
        var texts = new List<string>();
        var failed = false;
        if (!string.IsNullOrWhiteSpace(c.Step) || !string.IsNullOrWhiteSpace(c.Field))
        {
            var own = !string.IsNullOrWhiteSpace(c.Step) ? OutcomeCondition(c, at, what, reference) : FieldCondition(c, at, what, reference);
            texts.Add(own.Text);
            if (own.Expr is null) failed = true;
            else parts.Add(own.Expr);
        }
        foreach (var sub in (c.All ?? []).Where(x => x is not null))
        {
            var r = Condition(sub, at, what, reference);
            texts.Add(r.Text);
            if (r.Expr is null) failed = true;
            else parts.Add(r.Expr);
        }
        var any = (c.Any ?? []).Where(x => x is not null).Select(x => Condition(x, at, what, reference)).ToList();
        if (any.Count > 0)
        {
            texts.Add(string.Join(" یا ", any.Select(r => r.Text)));
            if (any.Any(r => r.Expr is null)) failed = true;
            else parts.Add(any.Count == 1 ? any[0].Expr! : string.Join(" || ", any.Select(r => Paren(r.Expr!))));
        }
        var text = PersianText.Clean(c.Text) is { Length: > 0 } t ? t : string.Join(" و ", texts.Where(x => x.Length > 0));
        if (parts.Count == 0 && !failed)
        {
            Error("bad_condition", $"{what} خالی است: نه اطلاعاتی را می‌سنجد نه نتیجهٔ مرحله‌ای را.", reference);
            return new(text, null);
        }
        if (failed) return new(text, null);
        var expr = parts.Count == 1 ? parts[0] : string.Join(" && ", parts.Select(Paren));
        if (expressions.SyntaxError(expr) is { } error)
        {
            Error("bad_condition", $"{what}: {error}", reference);
            return new(text, null);
        }
        return new(text, expr);
    }

    private static string Paren(string e) => "(" + e + ")";

    /// <summary>Operators by any name the agents use for them.</summary>
    private static string? Op(string? op) => (op ?? "").Trim() switch
    {
        "" => null,
        ">" or "gt" or "بیشتر" or "بیشتر از" or "بزرگتر از" or "بزرگ‌تر از" => ConditionOps.Gt,
        ">=" or "=>" or "≥" or "gte" or "دست‌کم" or "دستکم" or "حداقل" => ConditionOps.Gte,
        "<" or "lt" or "کمتر" or "کمتر از" or "کوچکتر از" or "کوچک‌تر از" => ConditionOps.Lt,
        "<=" or "=<" or "≤" or "lte" or "حداکثر" or "حداکثر تا" => ConditionOps.Lte,
        "=" or "==" or "===" or "eq" or "equals" or "is" or "برابر" or "مساوی" => ConditionOps.Eq,
        "!=" or "!==" or "<>" or "neq" or "ne" or "not" or "نابرابر" or "نباشد" => ConditionOps.Neq,
        "in" or "oneOf" or "anyOf" or "یکی از" => ConditionOps.In,
        "empty" or "isEmpty" or "blank" or "خالی" => ConditionOps.Empty,
        "notEmpty" or "isNotEmpty" or "filled" or "پر" or "پر شده" => ConditionOps.NotEmpty,
        "isTrue" or "true" or "checked" => ConditionOps.IsTrue,
        "isFalse" or "false" or "unchecked" => ConditionOps.IsFalse,
        "contains" or "includes" or "شامل" => ConditionOps.Contains,
        var other => ConditionOps.All.FirstOrDefault(o => string.Equals(o, other, StringComparison.OrdinalIgnoreCase)) ?? "?" + other,
    };

    /// <summary>A step's outcome: the step must be done by a person and come before the place the condition decides.</summary>
    private Compiled OutcomeCondition(PlanCondition c, StepInfo at, string what, string reference)
    {
        var target = StepById(c.Step);
        var wanted = PersianText.Clean(c.Outcome) is { Length: > 0 } o ? o : PersianText.Clean(c.Value);
        if (target is null)
        {
            Error("unknown_step", $"{what}: مرحله‌ای با شناسهٔ «{c.Step}» در روال نیست.", reference);
            return new($"نتیجهٔ «{c.Step}»: {wanted}", null);
        }
        var text = $"نتیجهٔ «{target.Name}»: {wanted}";
        if (!target.Person)
        {
            Error("bad_condition", $"{what}: «{target.Name}» را کسی انجام نمی‌دهد و نتیجه‌ای ندارد.", reference);
            return new(text, null);
        }
        if (target == at || !Precedes(target, at))
        {
            Error("bad_condition", $"{what}: نتیجهٔ «{target.Name}» پیش از «{at.Name}» روشن نیست؛ شرط فقط نتیجهٔ مرحله‌های پیشین را می‌سنجد.", reference);
            return new(text, null);
        }
        var op = Op(c.Op);
        var values = op == ConditionOps.In ? (c.Values ?? []).Select(PersianText.Clean).Where(v => v.Length > 0).ToList() : [wanted];
        if (op is not (null or ConditionOps.Eq or ConditionOps.Neq or ConditionOps.In) || values.Count == 0)
        {
            Error("bad_condition", $"{what}: نتیجهٔ «{target.Name}» فقط برابر بودن (یا نبودن) با یکی از نتیجه‌هایش سنجیده می‌شود.", reference);
            return new(text, null);
        }
        var keys = new List<(string Key, string Label)>();
        foreach (var v in values)
        {
            if (OutcomeOf(target, v) is { } hit) keys.Add(hit);
            else
            {
                var all = (target.Outcomes ?? EngineDefaults(target.Kind == StepKinds.Approval)).OfType<JsonObject>().Select(x => J.Str(x, "label") ?? "");
                Error("unknown_option", $"{what}: «{v}» از نتیجه‌های «{target.Name}» نیست (نتیجه‌ها: {CompileText.Quoted(all)}).", reference);
                return new(text, null);
            }
        }
        var node = target.NodeId;
        var sure = at.Before.Contains(target) && Unconditional(target);
        var label = string.Join(" یا ", keys.Select(k => k.Label));
        if (op == ConditionOps.Neq)
        {
            var cmp = $"tasks.{node}.outcome != {Js(keys[0].Key)}";
            return new(PersianText.Clean(c.Text) is { Length: > 0 } t1 ? t1 : $"نتیجهٔ «{target.Name}» {label} نباشد",
                sure ? cmp : $"typeof tasks === \"undefined\" || !tasks.{node} || {cmp}");
        }
        var eq = string.Join(" || ", keys.Select(k => $"tasks.{node}.outcome == {Js(k.Key)}"));
        if (keys.Count > 1) eq = Paren(eq);
        return new(PersianText.Clean(c.Text) is { Length: > 0 } t2 ? t2 : $"نتیجهٔ «{target.Name}»: {label}",
            sure ? eq : $"typeof tasks !== \"undefined\" && !!tasks.{node} && {eq}");
    }

    /// <summary>A field compared with a value, by the field's kind of value (§3.5); without a place in the process (<paramref name="at"/>): on its own form, where every field
    /// is there, empty or not.</summary>
    private Compiled FieldCondition(PlanCondition c, StepInfo? at, string what, string reference)
    {
        var label = PersianText.Clean(c.Field);
        var value = PersianText.Clean(c.Value);
        var values = (c.Values ?? []).Select(PersianText.Clean).Where(v => v.Length > 0).ToList();
        var f = ConditionField(label, what, reference);
        if (f is null) return new($"«{label}» {value}".Trim(), null);
        var op = Op(c.Op);
        if (op is null)
        {
            if (values.Count > 0) op = ConditionOps.In;
            else if (value.Length > 0) op = ConditionOps.Eq;
            else if (FieldTypes.Boolean.Contains(f.Type)) op = ConditionOps.IsTrue;
        }
        if (op is null || op.StartsWith('?'))
        {
            Error("bad_condition", op is null
                ? $"{what}: گفته نشده «{f.Label}» چگونه سنجیده شود."
                : $"{what}: سنجش «{op[1..]}» شناخته نیست.", reference);
            return new($"«{f.Label}» {value}".Trim(), null);
        }
        if (op == ConditionOps.In && values.Count == 0 && value.Length > 0) values = [value];
        var shown = op == ConditionOps.In ? string.Join("، ", values) : value;
        var text = PersianText.Clean(c.Text) is { Length: > 0 } t ? t : Describe(f.Label, op, shown);
        var k = f.Key;
        if (at is not null) Known(f, at);
        var sure = at is null || Guaranteed(f, at);
        // (an empty number or day of a form is no less than another)
        string Present(string cmp) => at is null ? FieldTypes.Numeric.Contains(f.Type) ? $"!isEmpty({k}) && {cmp}" : cmp : sure ? cmp : $"typeof {k} !== \"undefined\" && {k} != null && {cmp}";
        string Absent(string cmp) => sure ? cmp : $"typeof {k} === \"undefined\" || {k} == null || {cmp}";
        if (at is null && op is ConditionOps.Empty or ConditionOps.NotEmpty) return new(text, op == ConditionOps.Empty ? $"isEmpty({k})" : $"!isEmpty({k})");
        if (op is ConditionOps.Empty or ConditionOps.NotEmpty)
            return new(text, op == ConditionOps.Empty ? $"typeof {k} === \"undefined\" || isEmpty({k})" : $"typeof {k} !== \"undefined\" && !isEmpty({k})");

        Compiled Bad(string message, string code = "bad_condition")
        {
            Error(code, $"{what}: {message}", reference);
            return new(text, null);
        }

        // «مبلغ درخواستی بیشتر از سقف مجاز»: with other information of the case (a model names it without the brackets)
        if ((c.Against ?? (FieldTypes.Numeric.Contains(f.Type) && value.Length > 0 && !value.Any(char.IsDigit) && !PersianAmount.TryParse(value, out _) ? _forms.SelectMany(x => x.Fields).FirstOrDefault(x => x != f && x.Aliases.Any(a => ComposerText.Norm(a) == ComposerText.Norm(value)))?.Label : null)) is { Length: > 0 } other)
        {
            if (ConditionField(other, what, reference) is not { } g) return new(text, null);
            if (at is not null) Known(g, at);
            if (op is not (ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte or ConditionOps.Eq or ConditionOps.Neq) || g == f) return Bad($"«{f.Label}» با «{g.Label}» به این شکل سنجیده نمی‌شود؛ با «بیشتر، کمتر، برابر یا نابرابر» بسنجید.");
            // (rials with rials, days with days, a number with a number)
            if (!(f.Type == "date" && g.Type == "date" || FieldTypes.Numeric.Contains(f.Type) && FieldTypes.Numeric.Contains(g.Type) && (f.Type == "currency") == (g.Type == "currency")))
                return Bad($"«{f.Label}» و «{g.Label}» از یک جنس نیستند (مثلاً یکی مبلغ و دیگری متن) و با هم سنجیده نمی‌شوند.");
            string There(FieldInfo x) => at is null ? $"!isEmpty({x.Key})" : Guaranteed(x, at) ? "" : $"typeof {x.Key} !== \"undefined\" && !isEmpty({x.Key})";
            var there = string.Join(" && ", new[] { There(f), There(g) }.Where(x => x.Length > 0));
            var cmp = $"{k} {JsOp(op)} {g.Key}";
            return new(text, there.Length == 0 ? cmp : op == ConditionOps.Neq ? $"!{Paren(there)} || {cmp}" : $"{there} && {cmp}");
        }

        // «none of these» is a neq over several values
        var many = op == ConditionOps.In || (op == ConditionOps.Neq && values.Count > 0 && string.IsNullOrWhiteSpace(value));
        if (FieldTypes.Numeric.Contains(f.Type))
        {
            if (op is ConditionOps.Contains or ConditionOps.IsTrue or ConditionOps.IsFalse)
                return Bad($"«{f.Label}» عدد است؛ با «بیشتر، کمتر، برابر یا نابرابر» سنجیده می‌شود.");
            var numbers = new List<string>();
            foreach (var v in many ? values : [value])
            {
                if (Amount(v, f, what, reference) is not { } n) return new(text, null);
                numbers.Add(n);
            }
            if (numbers.Count == 0) return Bad($"مقداری برای مقایسهٔ «{f.Label}» گفته نشده است.", "bad_value");
            return op switch
            {
                ConditionOps.In => new(text, Present(Paren(string.Join(" || ", numbers.Select(n => $"{k} == {n}"))))),
                ConditionOps.Neq when numbers.Count > 1 => new(text, Absent("!" + Paren(string.Join(" || ", numbers.Select(n => $"{k} == {n}"))))),
                ConditionOps.Neq => new(text, Absent($"{k} != {numbers[0]}")),
                _ => new(text, Present($"{k} {JsOp(op)} {numbers[0]}")),
            };
        }
        if (f.Type is "select" or "radio")
        {
            if (op is ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte or ConditionOps.IsTrue or ConditionOps.IsFalse)
                return Bad($"«{f.Label}» یکی از گزینه‌هایش است؛ با «برابر، نابرابر یا یکی از» سنجیده می‌شود.");
            var chosen = new List<string>();
            foreach (var v in many ? values : [value])
            {
                if (OptionValue(f, v, what, reference) is not { } ov) return new(text, null);
                chosen.Add(ov);
            }
            if (chosen.Count == 0) return Bad($"گزینه‌ای برای «{f.Label}» گفته نشده است.", "bad_value");
            return op switch
            {
                ConditionOps.In => new(text, Present($"contains([{string.Join(", ", chosen.Select(Js))}], {k})")),
                ConditionOps.Neq when chosen.Count > 1 => new(text, Absent($"!contains([{string.Join(", ", chosen.Select(Js))}], {k})")),
                ConditionOps.Neq => new(text, Absent($"{k} != {Js(chosen[0])}")),
                _ => new(text, Present($"{k} == {Js(chosen[0])}")),
            };
        }
        if (f.Type is "multiselect" or "checkboxes")
        {
            if (op is ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte or ConditionOps.IsTrue or ConditionOps.IsFalse)
                return Bad($"«{f.Label}» چند گزینه دارد؛ سنجیده می‌شود که گزینه‌ای در آن باشد یا نباشد.");
            var chosen = new List<string>();
            foreach (var v in many ? values : [value])
            {
                if (OptionValue(f, v, what, reference) is not { } ov) return new(text, null);
                chosen.Add(ov);
            }
            if (chosen.Count == 0) return Bad($"گزینه‌ای برای «{f.Label}» گفته نشده است.", "bad_value");
            var has = string.Join(" || ", chosen.Select(ov => $"contains({k}, {Js(ov)})"));
            if (chosen.Count > 1) has = Paren(has);
            return op == ConditionOps.Neq ? new(text, Absent($"!{has}")) : new(text, Present(has));
        }
        if (FieldTypes.Boolean.Contains(f.Type))
        {
            bool? yes = op switch
            {
                ConditionOps.IsTrue => true,
                ConditionOps.IsFalse => false,
                ConditionOps.Eq or ConditionOps.Neq when IsWord(value, YesWords) => op == ConditionOps.Eq,
                ConditionOps.Eq or ConditionOps.Neq when IsWord(value, NoWords) => op != ConditionOps.Eq,
                _ => null,
            };
            if (yes is null)
                return op is ConditionOps.Eq or ConditionOps.Neq
                    ? Bad($"«{value}» برای «{f.Label}» بله یا خیر نیست.", "bad_value")
                    : Bad($"«{f.Label}» تیک است؛ زده شدن یا نشدنش سنجیده می‌شود.");
            return yes.Value ? new(text, Present($"{k} == true")) : new(text, Absent($"{k} != true"));
        }
        if (f.Type == "date")
        {
            if (op is ConditionOps.Contains or ConditionOps.In or ConditionOps.IsTrue or ConditionOps.IsFalse)
                return Bad($"«{f.Label}» تاریخ است؛ با «پیش از، پس از یا برابر» سنجیده می‌شود.");
            if (Day(value) is not { } day) return Bad($"«{value}» برای «{f.Label}» تاریخ درستی نیست (مثل ۱۴۰۳/۰۱/۱۵).", "bad_value");
            var literal = Js(day);
            return op == ConditionOps.Neq
                ? new(text, sure ? $"{k} != {literal}" : $"typeof {k} === \"undefined\" || isEmpty({k}) || {k} != {literal}")
                : new(text, at is null ? $"!isEmpty({k}) && {k} {JsOp(op)} {literal}" : sure ? $"{k} {JsOp(op)} {literal}" : $"typeof {k} !== \"undefined\" && !isEmpty({k}) && {k} {JsOp(op)} {literal}");
        }
        if (TextTypes.Contains(f.Type))
        {
            if (op is ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte or ConditionOps.IsTrue or ConditionOps.IsFalse)
                return Bad($"«{f.Label}» متن است؛ با «برابر، نابرابر، شامل یا یکی از» سنجیده می‌شود.");
            string Text(string v) => DigitTypes.Contains(f.Type) ? PersianText.ToLatinDigits(v).Replace(" ", "", StringComparison.Ordinal) : v;
            if (op == ConditionOps.In)
            {
                if (values.Count == 0) return Bad($"مقداری برای «{f.Label}» گفته نشده است.", "bad_value");
                return new(text, Present($"contains([{string.Join(", ", values.Select(v => Js(Text(v))))}], {k})"));
            }
            if (value.Length == 0) return Bad($"مقداری برای مقایسهٔ «{f.Label}» گفته نشده است.", "bad_value");
            return op switch
            {
                ConditionOps.Contains => new(text, Present($"contains({k}, {Js(Text(value))})")),
                ConditionOps.Neq => new(text, Absent($"{k} != {Js(Text(value))}")),
                _ => new(text, Present($"{k} == {Js(Text(value))}")),
            };
        }
        return Bad($"«{f.Label}» ({TypeLabel(f.Type)}) فقط پر بودن یا خالی بودنش سنجیده می‌شود.");
    }

    private static string JsOp(string op) => op switch
    {
        ConditionOps.Gt => ">", ConditionOps.Gte => ">=", ConditionOps.Lt => "<", ConditionOps.Lte => "<=", ConditionOps.Neq => "!=", _ => "==",
    };

    private static string Describe(string label, string op, string value) => op switch
    {
        ConditionOps.Gt => $"{label} بیشتر از {value}",
        ConditionOps.Gte => $"{label} دست‌کم {value}",
        ConditionOps.Lt => $"{label} کمتر از {value}",
        ConditionOps.Lte => $"{label} حداکثر {value}",
        ConditionOps.Neq => $"{label} {value} نباشد",
        ConditionOps.In => $"{label} یکی از {value}",
        ConditionOps.Empty => $"{label} خالی باشد",
        ConditionOps.NotEmpty => $"{label} پر شده باشد",
        ConditionOps.IsTrue => $"{label} زده شده باشد",
        ConditionOps.IsFalse => $"{label} زده نشده باشد",
        ConditionOps.Contains => $"{label} شامل «{value}» باشد",
        _ => $"{label} برابر {value}",
    };

    /// <summary>
    /// The field a condition names: by its labels, its key, then — when only one field fits — by the words of the label
    /// or a label written a little differently. Several fields that fit, or none, is an error (unknown_field).
    /// </summary>
    private FieldInfo? ConditionField(string label, string what, string reference)
    {
        if (label.Length == 0)
        {
            Error("unknown_field", $"{what}: نام اطلاعاتی که سنجیده می‌شود نیامده است.", reference);
            return null;
        }
        if (FieldNamed(label, out var several) is { } hit) return hit;
        if (several.Count > 1)
            Error("unknown_field", $"{what}: چند اطلاعات به «{label}» می‌خورد ({CompileText.Quoted(several.Select(f => f.Label))})؛ نام دقیق یکی را بگویید.", reference);
        else if (DroppedFrom(label) is { } form)
            Error("unknown_field", $"{what}: «{label}» در فرم «{form.Title}» نیست (آن را بدون این اطلاعات برگزیدید) و سنجیده نمی‌شود.", reference);
        else Error("unknown_field", $"{what}: اطلاعاتی به نام «{label}» در فرم‌ها نیست.", reference);
        return null;
    }

    /// <summary>The field some words name; null for none, or several that fit (<paramref name="several"/>).</summary>
    private FieldInfo? FieldNamed(string label, out List<FieldInfo> several)
    {
        several = [];
        var all = _forms.SelectMany(f => f.Fields).ToList();
        var n = ComposerText.Norm(label);
        var hit = all.FirstOrDefault(f => f.Aliases.Any(a => ComposerText.Norm(a) == n)) ?? all.FirstOrDefault(f => f.Key == label);
        if (hit is not null) return hit;
        var words = all.Where(f => f.Aliases.Any(a => ComposerText.ContainsWords(a, label) || ComposerText.ContainsWords(label, a))).ToList();
        if (words.Count == 1) return words[0];
        var near = all.Where(f => f.Aliases.Any(a => ComposerText.Similarity(a, label) >= 0.75)).ToList();
        if (words.Count == 0 && near.Count == 1) return near[0];
        several = words.Count > 1 ? words : near;
        return null;
    }

    /// <summary>What a condition asks about too soon, and who may enter it before.</summary>
    private const string EnteredQuestion = "entered:", AtTheStart = "start", AtStep = "step:";

    /// <summary>
    /// «تا ۱۰ میلیون با رئیس شعبه، بیش از آن با مدیر مالی. کارمند شرح و مبلغ را ثبت می‌کند»: a condition over what is only entered after it finds nothing there, and every case would go one and
    /// the same way without a word. Who enters it before is asked (<see cref="EnteredSooner"/>); where that is no field of the case's form that somebody fills, it is told.
    /// </summary>
    private void Known(FieldInfo f, StepInfo at)
    {
        if (f.AtStart || f.FilledBy.Count == 0 || f.FilledBy.Any(x => Precedes(x, at))) return;
        var said = $"{(at.Kind == StepKinds.Decision ? "تصمیم " : "")}«{at.Name}» به «{f.Label}» بسته است، ولی «{f.Label}» تا آن‌جا معلوم نیست: پس از آن در {CompileText.Quoted(f.FilledBy.OrderBy(x => x.Order).Select(x => x.Name).Distinct())} {(f.Worked ? "حساب" : "وارد")} می‌شود.";
        if (f.Form != _case || f.Worked)
        {
            Warning($"{said} اگر چنین بماند همهٔ پرونده‌ها یک راه می‌روند؛ جای آن مرحله یا این شرط را عوض کنید.", at.Id);
            return;
        }
        var before = at.Before.Where(b => b is { Person: true, StepForm: null } && Unconditional(b)).TakeLast(MaxEarlier).Reverse();
        Ask(new ComposerQuestion
        {
            Id = EnteredQuestion + f.Label, Kind = "field", About = at.Id, Text = $"{said} پیش از آن چه کسی آن را وارد کند؟",
            Options = [new QuestionOption(AtTheStart, InitiatorText, "در فرم آغاز پرسیده می‌شود."), .. before.Select(b => new QuestionOption(AtStep + b.Id, $"انجام‌دهندهٔ «{b.Name}»", b.ActorDisplay))],
        });
    }

    /// <summary>Whoever the person chose to enter what a condition asks about too soon enters it (<see cref="Known"/>); who enters it later may still change it.</summary>
    private void EnteredSooner()
    {
        foreach (var f in _case.Fields)
            if (Answer(EnteredQuestion + f.Label, _all.Where(s => s is { Person: true, StepForm: null }).Select(s => AtStep + s.Id).Append(AtTheStart)) is { } by)
                if (by == AtTheStart) f.AtStart = true;
                else Filler(f, StepById(by[AtStep.Length..])!);
    }

    /// <summary>The field has a value wherever the condition is decided: the start form or a step done before on every
    /// path demands it. Otherwise the expression first checks it exists (an absent variable is an error in the engine).</summary>
    private bool Guaranteed(FieldInfo f, StepInfo at)
    {
        if (!f.Required || f.Conditional) return false;
        if (f.EnteredBy is null) return f.Form == _case;
        return f.FilledBy.Any(x => at.Before.Contains(x) && Unconditional(x));
    }

    /// <summary>
    /// An amount from Persian («۵۰۰ میلیون ریال», «۱.۵ میلیارد», «۲۰٪»). On a currency field (Rials) an amount in Tomans is
    /// multiplied by ten, with a note; elsewhere «تومان» is ignored with a warning.
    /// </summary>
    private string? Amount(string text, FieldInfo f, string what, string reference)
    {
        if (!PersianAmount.TryParse(text, out var amount))
        {
            Error("bad_value", $"{what}: «{text}» عدد خوانایی برای «{f.Label}» نیست (مثل ۵۰۰ میلیون یا ۱٫۵ میلیارد).", reference);
            return null;
        }
        var v = amount.Value;
        // «بیشتر از یک سال» of a number counted in months
        if (f.Type is not ("currency" or "percent") && TimeMeasure.Of(text) is { } said && TimeUnit(f.Label, f.Plan?.Help, f.Aliases) is { } unit && unit != said)
        {
            v = Math.Round(v * TimeMeasure.Factor(said, unit), 4);
            Info($"«{text}» برای «{f.Label}» به {unit} سنجیده می‌شود: {CompileText.Number(v)} {unit}.", reference);
        }
        if (amount.Toman)
        {
            if (f.Type == "currency")
            {
                v *= 10;
                Info($"«{text}» برای «{f.Label}» به ریال سنجیده می‌شود: {CompileText.Number(v)} ریال.", reference);
            }
            else Warning($"«{f.Label}» مبلغ ریالی نیست؛ «تومان» در «{text}» نادیده گرفته شد.", reference);
        }
        return PersianAmount.Literal(v);
    }

    /// <summary>
    /// What a number of the case counts time in: what its label or its help says («تعداد روز», «به ماه»), else the smallest unit its conditions
    /// name («یک سال» and «شش ماه»: months); null when nothing names one. A number has no unit of its own: the form tells it to whoever enters it.
    /// </summary>
    private string? TimeUnit(string label, string? help, IEnumerable<string> aliases)
    {
        if (ComposerText.Words(help) is [.., "به", var by] && TimeMeasure.Of(by) is { } told) return told;
        if (ComposerText.Words(label) is ["تعداد" or "میزان" or "مدت", var of, ..] && TimeMeasure.Of(of) is { } counted) return counted;
        var names = aliases.Append(label).Select(ComposerText.Norm).ToHashSet(StringComparer.Ordinal);
        return TimeMeasure.Smallest(Reading.TextEvidence.Conditions(PlanParser.Flatten(plan.Steps)).Where(c => names.Contains(ComposerText.Norm(c.Field)))
            .SelectMany(c => c.Values.Append(c.Value ?? "")).Select(TimeMeasure.Of).OfType<string>().Distinct());
    }

    /// <summary>An option's value by its label (or value); a label no option has is an error (unknown_option).</summary>
    private string? OptionValue(FieldInfo f, string text, string what, string reference)
    {
        if (Chosen(f, text) is { } value) return value;
        Error("unknown_option", f.Options.Count == 0
            ? $"{what}: «{f.Label}» گزینه‌ای ندارد که «{text}» یکی از آن‌ها باشد."
            : $"{what}: «{text}» از گزینه‌های «{f.Label}» نیست (گزینه‌ها: {CompileText.Quoted(f.Options.Select(o => o.Label))}).", reference);
        return null;
    }

    /// <summary>The value of the option a text means: its label or value, else the only one whose words it shares.</summary>
    private static string? Chosen(FieldInfo f, string text)
    {
        var n = ComposerText.Norm(text);
        foreach (var (value, label) in f.Options)
            if (ComposerText.Norm(label) == n || value == text) return value;
        var words = f.Options.Where(o => ComposerText.ContainsWords(o.Label, text) || ComposerText.ContainsWords(text, o.Label)).ToList();
        return words.Count == 1 ? words[0].Value : null;
    }

    /// <summary>A day as date fields hold it (yyyy-MM-dd, Tehran's): from a Jalali date or an ISO date or time.</summary>
    private static string? Day(string text)
    {
        var s = PersianText.ToLatinDigits(text ?? "").Trim();
        if (s.Length == 0) return null;
        if (Jalali.TryParse(s, out var j)) return Jalali.ToTehran(j).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 1800 and <= 2299)
            return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (s.Length > 10 && TehranClock.TryParseInstant(s, out var at)) return Jalali.ToTehran(at).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return null;
    }
}
