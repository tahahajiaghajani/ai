using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Conditions;
using Raval.Core.Expressions;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Validation;

public sealed record LintIssue(string Severity, string? Key, string Message)
{
    public static LintIssue Error(string? key, string message) => new("error", key, message);
    public static LintIssue Warning(string? key, string message) => new("warning", key, message);
}

/// <summary>What linting reads besides the schema; what is not given is not checked.</summary>
public sealed class LintEnv
{
    /// <summary>A form's published schema by key (the sources of lookups, the forms checks count).</summary>
    public Func<string, ParsedSchema?>? SourceForm { get; init; }
    /// <summary>The fields of a form (by key; null: the form being linted) sensitive in any of its published versions.</summary>
    public Func<string?, IReadOnlySet<string>>? SensitiveEver { get; init; }
    /// <summary>Whether a connection of the process module exists (inquiries).</summary>
    public Func<string, bool>? ConnectionExists { get; init; }
    /// <summary>The key of the form being linted: a check that counts it reads the schema being linted.</summary>
    public string? SelfKey { get; init; }
}

/// <summary>
/// Design-time checks of a form schema (designer and publish): structure, keys, options, expressions (syntax and the
/// subset both evaluators understand), patterns, grids, lookups (against the source form's published fields),
/// numbering and title template. Errors block publishing; warnings are shown.
/// </summary>
public static partial class FormLinter
{
    /// <summary>Field keys: camelCase Latin letters and digits (they are expression variables and JSON keys the API passes unchanged).</summary>
    [GeneratedRegex("^[a-z][A-Za-z0-9]{0,59}$")] public static partial Regex KeyRe();
    [GeneratedRegex(@"\{\{\s*([A-Za-z][A-Za-z0-9_]*)\s*\}\}")] public static partial Regex TemplateRe();

    /// <summary>Lints; <paramref name="sourceForm"/> resolves a form key to its published schema (lookups).</summary>
    public static List<LintIssue> Lint(JsonNode? schemaNode, Func<string, ParsedSchema?>? sourceForm = null) =>
        Lint(schemaNode, new LintEnv { SourceForm = sourceForm });

    /// <summary>Lints with what <paramref name="env"/> reads besides the schema.</summary>
    public static List<LintIssue> Lint(JsonNode? schemaNode, LintEnv env)
    {
        var sourceForm = env.SourceForm;
        var issues = new List<LintIssue>();
        if (schemaNode is not JsonObject schema) { issues.Add(LintIssue.Error(null, "طرح فرم باید یک شیء JSON باشد.")); return issues; }
        if (schema["components"] is not JsonArray components) { issues.Add(LintIssue.Error(null, "فهرست اجزای فرم (components) وجود ندارد.")); return issues; }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<(FieldDef Field, JsonObject Node)>();
        WalkStructure(components, issues, keys, fields, 0);
        if (fields.Count == 0) issues.Add(LintIssue.Warning(null, "فرم هیچ فیلدی ندارد."));

        var parsed = ParsedSchema.Parse((JsonObject)schema.DeepClone());
        var known = new HashSet<string>(parsed.Fields.Select(f => f.Key), StringComparer.Ordinal);

        foreach (var (f, node) in fields) LintField(f, node, issues, known, sourceForm, inGrid: false);

        // container visibility expressions
        WalkContainers(components, c =>
        {
            if (J.Str(c, "visibleIf") is { Length: > 0 } cond) Expression(cond, J.Str(c, "key"), "شرط نمایش", issues, known, null);
        });

        CalcCycles(parsed, issues);
        LintLookups(parsed, components, issues, sourceForm);
        LintUniques(parsed, issues);
        LintSettings(schema["settings"] as JsonObject, parsed, issues);
        LintChecks(schema["settings"] as JsonObject, parsed, issues, env);
        LintInquiries(schema["settings"] as JsonObject, parsed, issues, known, env);
        WorkflowLinter.Lint(schema["workflow"], parsed, issues);
        return issues;
    }

    /// <summary>The most named checks and inquiries a form has (each runs when its records are saved).</summary>
    public const int MaxChecks = 20, MaxInquiries = 10;

    /// <summary>Uniqueness over several fields (uniqueWith) and among some records (uniqueWhere).</summary>
    private static void LintUniques(ParsedSchema parsed, List<LintIssue> issues)
    {
        foreach (var f in parsed.Fields)
        {
            var k = f.Key;
            if (!f.Unique)
            {
                if (f.UniqueWith is { Count: > 0 } || f.UniqueWhere is not null || f.UniqueMessage is not null)
                    issues.Add(LintIssue.Warning(k, $"«{f.Label}» یکتا نیست؛ ترکیب، شرط و پیام یکتایی آن به کار نمی‌رود."));
                continue;
            }
            foreach (var p in f.UniqueWith ?? [])
            {
                var pf = parsed.Field(p);
                if (pf is null) issues.Add(LintIssue.Error(k, $"فیلد «{p}» که «{f.Label}» با آن یکتا است در این فرم نیست."));
                else if (pf == f) issues.Add(LintIssue.Error(k, $"«{f.Label}» با خودش ترکیب یکتا نمی‌سازد."));
                else if (pf.IsList || !FieldTypes.Scalar.Contains(pf.Type))
                    issues.Add(LintIssue.Error(k, $"«{pf.Label}» از نوع «{Label(pf.Type)}» در ترکیب یکتای «{f.Label}» جا نمی‌گیرد."));
            }
            if (f.UniqueWhere is { } where && Condition.Validate(where, name => parsed.Field(name) is not null || SystemFields.ByKey.ContainsKey(name)) is { Count: > 0 } ce)
                issues.Add(LintIssue.Error(k, $"شرط یکتایی «{f.Label}»: {string.Join(" ", ce)}"));
        }
    }

    /// <summary>
    /// Named checks (settings.checks): a key, a message, the counted form (published), a condition in RQL over its fields and
    /// the pairs of its field and this form's field. A check never reads a field of the counted form that is sensitive (in any
    /// version) or hidden from anyone: whoever saves would learn from its answer what they may not read.
    /// </summary>
    private static void LintChecks(JsonObject? s, ParsedSchema parsed, List<LintIssue> issues, LintEnv env)
    {
        if (s?["checks"] is not { } node) return;
        if (node is not JsonArray list) { issues.Add(LintIssue.Error(null, "بررسی‌های فرم (checks) باید فهرست باشد.")); return; }
        if (list.Count > MaxChecks) issues.Add(LintIssue.Error(null, $"یک فرم حداکثر {MaxChecks} بررسی دارد."));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var checks = parsed.Settings.Checks;
        var raws = list.OfType<JsonObject>().ToList();
        if (raws.Count != list.Count) issues.Add(LintIssue.Error(null, "هر بررسی فرم باید یک شیء JSON باشد."));
        for (var i = 0; i < checks.Count && i < raws.Count; i++)
        {
            var c = checks[i];
            var raw = raws[i];
            var name = c.Label.Length > 0 ? c.Label : $"{i + 1}";
            void Error(string message) => issues.Add(LintIssue.Error(null, $"بررسی «{name}»: {message}"));

            if (!KeyRe().IsMatch(c.Key)) Error("کلید آن باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد.");
            else if (!keys.Add(c.Key)) Error($"کلید «{c.Key}» تکراری است.");
            if (c.Message.Length == 0) Error("پیامی که به ثبت‌کننده نشان داده می‌شود لازم است.");
            if (c.Field is { } at && parsed.Field(at) is null) Error($"فیلد «{at}» که پیام کنار آن نشان داده می‌شود در این فرم نیست.");
            foreach (var (limit, what) in new[] { ("min", "حداقل"), ("max", "حداکثر") })
                if (J.Num(raw, limit) is { } n && (double.IsNaN(n) || n < 0 || n != Math.Floor(n))) Error($"{what} تعداد باید عدد صحیح نامنفی باشد.");
            if (c.Min is { } mn && c.Max is { } mx && mn > mx) Error("حداقل تعداد از حداکثر بیشتر است.");
            if (c.Min is 0 && c.Max is null) Error("حداقل صفر همیشه برقرار است؛ حداکثر یا حداقل بزرگ‌تری بدهید.");

            foreach (var pair in c.Match)
            {
                var own = parsed.Field(pair.Value);
                if (pair.Field.Length == 0 || pair.Value.Length == 0) Error("هر جفت مقایسه یک فیلد فرم شمرده‌شده و یک فیلد این فرم لازم دارد.");
                else if (own is null) Error($"فیلد «{pair.Value}» در این فرم نیست.");
                else if (own.Type is "grid" or "file" or "files" or "image" or "signature")
                    Error($"«{own.Label}» از نوع «{Label(own.Type)}» با رکوردهای دیگر مقایسه نمی‌شود.");
            }

            // the counted form: this one (its draft), or another one's published version
            ParsedSchema? target;
            IReadOnlySet<string> ever;
            var self = c.Form is null || c.Form == env.SelfKey;
            if (self)
            {
                target = parsed;
                ever = env.SensitiveEver?.Invoke(null) ?? new HashSet<string>();
            }
            else
            {
                if (env.SourceForm is null) continue;
                target = env.SourceForm(c.Form!);
                if (target is null) { Error($"فرم «{c.Form}» پیدا نشد یا منتشر نشده است."); continue; }
                ever = env.SensitiveEver?.Invoke(c.Form) ?? new HashSet<string>();
            }
            var closed = new HashSet<string>(ever, StringComparer.Ordinal);
            closed.UnionWith(target.Fields.Where(HiddenFromSome).Select(f => f.Key));
            var fields = RecordQuery.RqlFields(target, canSensitive: false, closed);
            var formName = self ? "این فرم" : $"فرم «{c.Form}»";
            foreach (var pair in c.Match.Where(p => p.Field.Length > 0))
            {
                var tf = fields.FirstOrDefault(f => f.Key == pair.Field);
                if (tf is null) Error($"فیلد «{pair.Field}» در {formName} نیست.");
                else if (!tf.Filterable) Error($"«{tf.Label}» در {formName} حساس یا از برخی پنهان است و بررسی آن را نمی‌خواند.");
            }
            if (c.Where is { } where && Rql.Parse(where, fields) is { Ok: false } parsedWhere)
                Error($"شرط آن: {string.Join(" ", parsedWhere.Errors.Select(e => e.Message))}");
        }
    }

    /// <summary>
    /// External inquiries (settings.inquiries): a key, an existing connection, a path under its base URL, a body only with
    /// POST, placeholders that are fields of this form or secrets of the connection, the condition the answer must satisfy,
    /// a message, the time limit and what a failed call does.
    /// </summary>
    private static void LintInquiries(JsonObject? s, ParsedSchema parsed, List<LintIssue> issues, HashSet<string> known, LintEnv env)
    {
        if (s?["inquiries"] is not { } node) return;
        if (node is not JsonArray list) { issues.Add(LintIssue.Error(null, "استعلام‌های فرم (inquiries) باید فهرست باشد.")); return; }
        if (list.Count > MaxInquiries) issues.Add(LintIssue.Error(null, $"یک فرم حداکثر {MaxInquiries} استعلام دارد."));
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var inquiries = parsed.Settings.Inquiries;
        var raws = list.OfType<JsonObject>().ToList();
        if (raws.Count != list.Count) issues.Add(LintIssue.Error(null, "هر استعلام فرم باید یک شیء JSON باشد."));
        for (var i = 0; i < inquiries.Count && i < raws.Count; i++)
        {
            var q = inquiries[i];
            var raw = raws[i];
            var name = q.Label.Length > 0 ? q.Label : $"{i + 1}";
            void Error(string message) => issues.Add(LintIssue.Error(null, $"استعلام «{name}»: {message}"));

            if (!KeyRe().IsMatch(q.Key)) Error("کلید آن باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد.");
            else if (!keys.Add(q.Key)) Error($"کلید «{q.Key}» تکراری است.");
            if (q.Connection.Length == 0) Error("اتصال آن مشخص نیست.");
            else if (env.ConnectionExists is { } exists && !exists(q.Connection)) Error($"اتصال «{q.Connection}» پیدا نشد؛ مدیر یکپارچه‌سازی باید آن را بسازد.");
            if (J.Str(raw, "method") is { } method && method.Trim().ToUpperInvariant() is not ("GET" or "POST")) Error("روش آن باید GET یا POST باشد.");
            if (q.Path.Contains("://", StringComparison.Ordinal) || q.Path.StartsWith("//", StringComparison.Ordinal) || q.Path.StartsWith('\\'))
                Error("مسیر آن باید نسبت به نشانی پایهٔ اتصال باشد (مثل shahkar/match?code={{nationalCode}})، نه یک نشانی کامل.");
            if (q.Method == "GET" && !string.IsNullOrWhiteSpace(J.Str(raw, "body")))
                issues.Add(LintIssue.Warning(null, $"استعلام «{name}»: بدنه فقط با روش POST فرستاده می‌شود."));
            var (sends, other) = InquiryDef.Placeholders(q.Path, q.Body);
            foreach (var x in other) Error($"«{{{{{x}}}}}» در مسیر یا بدنه فقط کلید یک فیلد (یا secret.نام) می‌پذیرد.");
            foreach (var key in sends)
            {
                var f = parsed.Field(key);
                if (f is null) Error($"«{{{{{key}}}}}» فیلد این فرم نیست.");
                else if (f.Type is "grid" or "file" or "files" or "image" or "signature") Error($"«{f.Label}» از نوع «{Label(f.Type)}» به سرویس فرستاده نمی‌شود.");
            }
            if (q.OkIf.Length == 0) Error("شرط پذیرش پاسخ لازم است (مثل response.body.matched == true).");
            else Expression(q.OkIf, null, $"شرط پذیرش استعلام «{name}»", issues, known, ["response"]);
            if (q.Message.Length == 0) Error("پیامی که با پاسخ ناپذیرفته نشان داده می‌شود لازم است.");
            if (q.Field is { } at && parsed.Field(at) is null) Error($"فیلد «{at}» که پیام کنار آن نشان داده می‌شود در این فرم نیست.");
            if (J.Num(raw, "timeoutSeconds") is { } t && (double.IsNaN(t) || t < 1 || t > InquiryDef.MaxTimeoutSeconds || t != Math.Floor(t)))
                Error($"مهلت پاسخ باید عدد صحیحی از ۱ تا {InquiryDef.MaxTimeoutSeconds} ثانیه باشد.");
            if (J.Str(raw, "onError") is { } onError && onError is not ("block" or "allow")) Error("رفتار هنگام خطای سرویس باید block یا allow باشد.");
        }
    }

    /// <summary>A field of another form hidden from some people (field access): its values are not copied into this form,
    /// whose readers its rules do not reach.</summary>
    private static bool HiddenFromSome(FieldDef f) => f.Access is { HiddenFor.Count: > 0 };

    /// <summary>Lookups of several records, the fields lookups fill and the columns lookupValue reads.</summary>
    private static void LintLookups(ParsedSchema parsed, JsonArray components, List<LintIssue> issues, Func<string, ParsedSchema?>? sourceForm)
    {
        ParsedSchema? Source(FieldDef f) => f.OptionsSource is { } src && sourceForm is not null ? sourceForm(src.FormKey) : null;
        var fillers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in parsed.Fields.Where(f => f.Type == "lookup"))
        {
            var k = f.Key;
            if (f.Multiple && (f.Unique || f.Indexed)) issues.Add(LintIssue.Error(k, $"ارجاع چندرکوردی «{f.Label}» نمی‌تواند یکتا یا نمایه‌دار باشد."));
            if (f.Fill is not { Count: > 0 } fill) continue;
            if (f.Multiple) { issues.Add(LintIssue.Error(k, $"«{f.Label}» چند رکورد می‌گیرد؛ پر کردن فیلدها فقط از ارجاع تک‌رکوردی ممکن است.")); continue; }
            var source = Source(f);
            foreach (var (target, column) in fill)
            {
                var t = parsed.Field(target);
                if (t is null) { issues.Add(LintIssue.Error(k, $"فیلد «{target}» که «{f.Label}» پر می‌کند در این فرم نیست.")); continue; }
                if (t == f || !FieldTypes.Fillable(t.Type)) { issues.Add(LintIssue.Error(k, $"«{t.Label}» از نوع «{Label(t.Type)}» از ارجاع پر نمی‌شود.")); continue; }
                if (!fillers.TryAdd(t.Key, k)) { issues.Add(LintIssue.Error(k, $"«{t.Label}» را ارجاع دیگری («{fillers[t.Key]}») پر می‌کند.")); continue; }
                if (!string.IsNullOrWhiteSpace(t.Calc)) issues.Add(LintIssue.Error(k, $"«{t.Label}» فرمول دارد و از ارجاع پر نمی‌شود."));
                if (source is null) continue; // a missing source form is reported with the lookup's source
                var s = source.Field(column);
                if (s is null) issues.Add(LintIssue.Error(k, $"فیلد «{column}» در فرم مرجع «{f.OptionsSource!.FormKey}» نیست."));
                else if (!FieldTypes.FillsInto(s, t)) issues.Add(LintIssue.Error(k, $"«{s.Label}» از فرم مرجع در «{t.Label}» از نوع «{Label(t.Type)}» جا نمی‌گیرد."));
                else if (s.Sensitive && !t.Sensitive) issues.Add(LintIssue.Error(k, $"«{s.Label}» در فرم مرجع حساس است؛ «{t.Label}» هم باید حساس باشد تا مقدارش ماسک بماند."));
                else if (HiddenFromSome(s)) issues.Add(LintIssue.Error(k, $"«{s.Label}» در فرم مرجع از برخی پنهان است و به فرم دیگری کپی نمی‌شود."));
            }
        }
        foreach (var (key, columns) in ParsedSchema.LookupValueCalls(components))
        {
            var f = parsed.Field(key);
            if (f?.Type != "lookup") { issues.Add(LintIssue.Error(key, $"lookupValue فقط فیلد ارجاع را می‌خواند؛ «{key}» ارجاع به فرم دیگر نیست.")); continue; }
            if (Source(f) is not { } source) continue;
            foreach (var column in columns)
            {
                var s = source.Field(column);
                if (s is null) issues.Add(LintIssue.Error(key, $"lookupValue: فیلد «{column}» در فرم مرجع «{f.OptionsSource!.FormKey}» نیست."));
                else if (s.Sensitive) issues.Add(LintIssue.Error(key, $"lookupValue: «{s.Label}» در فرم مرجع حساس است و در عبارت‌ها خوانده نمی‌شود."));
                else if (HiddenFromSome(s)) issues.Add(LintIssue.Error(key, $"lookupValue: «{s.Label}» در فرم مرجع از برخی پنهان است و در عبارت‌ها خوانده نمی‌شود."));
            }
        }
    }

    [GeneratedRegex(@"\blookupValue\s*\(")] private static partial Regex LookupValueCallRe();

    private static void WalkStructure(JsonArray list, List<LintIssue> issues, HashSet<string> keys, List<(FieldDef, JsonObject)> fields, int depth)
    {
        if (depth > 10) { issues.Add(LintIssue.Error(null, "اجزای فرم بیش از حد تودرتو هستند.")); return; }
        foreach (var node in list)
        {
            if (node is not JsonObject c) { issues.Add(LintIssue.Error(null, "یکی از اجزای فرم شیء JSON نیست.")); continue; }
            var type = J.Str(c, "type");
            var key = J.Str(c, "key");
            if (string.IsNullOrWhiteSpace(type)) { issues.Add(LintIssue.Error(key, "نوع یکی از اجزا مشخص نیست.")); continue; }
            if (!FieldTypes.IsContainer(type) && !FieldTypes.Known(type)) { issues.Add(LintIssue.Error(key, $"نوع «{type}» شناخته نیست.")); continue; }
            if (string.IsNullOrWhiteSpace(key)) { issues.Add(LintIssue.Error(null, $"یک جزء از نوع «{Label(type)}» کلید ندارد.")); continue; }
            if (!KeyRe().IsMatch(key)) issues.Add(LintIssue.Error(key, $"کلید «{key}» باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد (مثل loanAmount)."));
            else if (ExprRunner.Reserved.Contains(key)) issues.Add(LintIssue.Error(key, $"کلید «{key}» رزرو شده است؛ نام دیگری انتخاب کنید."));
            else if (ExprRunner.ContextHelpers.Contains(key))
                issues.Add(LintIssue.Warning(key, $"کلید «{key}» هم‌نام تابع {key}() است؛ در عبارت‌ها «{key}» مقدار این فیلد است و {key}(…) همان تابع."));
            if (!keys.Add(key)) issues.Add(LintIssue.Error(key, $"کلید «{key}» تکراری است."));

            switch (type)
            {
                case "section":
                    if (c["components"] is JsonArray sc) WalkStructure(sc, issues, keys, fields, depth + 1);
                    else issues.Add(LintIssue.Error(key, "بخش باید فهرست اجزا داشته باشد."));
                    break;
                case "columns":
                    if (c["columns"] is not JsonArray cols || cols.Count == 0) { issues.Add(LintIssue.Error(key, "ستون‌بندی باید دست‌کم یک ستون داشته باشد.")); break; }
                    var total = 0;
                    foreach (var col in cols)
                    {
                        if (col is not JsonObject co || co["components"] is not JsonArray cc) { issues.Add(LintIssue.Error(key, "ستون‌ها باید فهرست اجزا داشته باشند.")); continue; }
                        total += J.Int(co, "width") ?? 0;
                        WalkStructure(cc, issues, keys, fields, depth + 1);
                    }
                    if (total > 24) issues.Add(LintIssue.Warning(key, "مجموع پهنای ستون‌ها بیش از ۲۴ است."));
                    break;
                case "tabs":
                    if (c["tabs"] is not JsonArray tabs || tabs.Count == 0) { issues.Add(LintIssue.Error(key, "زبانه‌ها باید دست‌کم یک زبانه داشته باشند.")); break; }
                    var tabKeys = new HashSet<string>();
                    foreach (var tab in tabs)
                    {
                        if (tab is not JsonObject to || to["components"] is not JsonArray tc) { issues.Add(LintIssue.Error(key, "هر زبانه باید فهرست اجزا داشته باشد.")); continue; }
                        if (J.Str(to, "key") is not { Length: > 0 } tk || !tabKeys.Add(tk)) issues.Add(LintIssue.Error(key, "کلید زبانه‌ها باید یکتا باشد."));
                        if (string.IsNullOrWhiteSpace(J.Str(to, "label"))) issues.Add(LintIssue.Warning(key, "یک زبانه عنوان ندارد."));
                        WalkStructure(tc, issues, keys, fields, depth + 1);
                    }
                    break;
                default:
                    if (FieldTypes.NonValue.Contains(type)) break;
                    var f = ParsedSchema.ParseField(c, allowGrid: true);
                    if (f is not null) fields.Add((f, c));
                    break;
            }
        }
    }

    private static void WalkContainers(JsonArray list, Action<JsonObject> visit)
    {
        foreach (var c in list.OfType<JsonObject>())
        {
            var type = J.Str(c, "type");
            if (!FieldTypes.IsContainer(type)) continue;
            visit(c);
            if (c["components"] is JsonArray a) WalkContainers(a, visit);
            if (c["columns"] is JsonArray cols) foreach (var col in cols.OfType<JsonObject>()) if (col["components"] is JsonArray ca) WalkContainers(ca, visit);
            if (c["tabs"] is JsonArray tabs) foreach (var t in tabs.OfType<JsonObject>()) if (t["components"] is JsonArray ta) WalkContainers(ta, visit);
        }
    }

    private static string Label(string? type) => type is null ? "" : FieldTypes.Labels.TryGetValue(type, out var l) ? l : type switch
    {
        "section" => "بخش", "columns" => "ستون‌بندی", "tabs" => "زبانه‌ها", _ => type,
    };

    private static void LintField(FieldDef f, JsonObject node, List<LintIssue> issues, HashSet<string> known, Func<string, ParsedSchema?>? sourceForm, bool inGrid)
    {
        var k = f.Key;
        if (string.IsNullOrWhiteSpace(J.Str(node, "label"))) issues.Add(LintIssue.Warning(k, $"فیلد «{k}» عنوان ندارد."));

        if (FieldTypes.Choice.Contains(f.Type))
        {
            if (f.OptionsSource is null && (f.Options is null || f.Options.Count == 0))
                issues.Add(LintIssue.Error(k, $"«{f.Label}» گزینه ندارد."));
            if (f.Options is { Count: > 0 } opts)
            {
                if (opts.Any(o => string.IsNullOrWhiteSpace(o.Value))) issues.Add(LintIssue.Error(k, $"یکی از گزینه‌های «{f.Label}» مقدار ندارد."));
                var dup = opts.GroupBy(o => o.Value).FirstOrDefault(g => g.Count() > 1);
                if (dup is not null) issues.Add(LintIssue.Error(k, $"مقدار «{dup.Key}» در گزینه‌های «{f.Label}» تکراری است."));
            }
        }
        if (f.Type == "lookup" && f.OptionsSource is null) issues.Add(LintIssue.Error(k, $"منبع «{f.Label}» (فرم مرجع) مشخص نیست."));
        if (f.OptionsSource is { } src && (f.Type == "lookup" || FieldTypes.Choice.Contains(f.Type))) LintSource(f, src, issues, known, sourceForm);

        if (f.Type == "calc" && string.IsNullOrWhiteSpace(f.Calc)) issues.Add(LintIssue.Error(k, $"فیلد محاسباتی «{f.Label}» فرمول ندارد."));
        Expression(f.VisibleIf, k, "شرط نمایش", issues, known, null);
        Expression(f.RequiredIf, k, "شرط الزامی بودن", issues, known, null);
        Expression(f.ReadOnlyIf, k, "شرط فقط‌خواندنی", issues, known, null);
        Expression(f.Calc, k, "فرمول", issues, known, inGrid ? ["row"] : null);
        if (f.Validation is { } v)
        {
            Expression(v.Expr, k, "قاعدهٔ اعتبارسنجی", issues, known, inGrid ? ["value", "row"] : ["value"]);
            if (!string.IsNullOrEmpty(v.Pattern) && FormValidator.Pattern(v.Pattern) is null)
                issues.Add(LintIssue.Error(k, $"الگوی «{f.Label}» عبارت منظم درستی نیست."));
            if (v.Min is { } mn && v.Max is { } mx && mn > mx) issues.Add(LintIssue.Error(k, $"در «{f.Label}» حداقل از حداکثر بزرگ‌تر است."));
            if (v.MinLength is { } a && v.MaxLength is { } b && a > b) issues.Add(LintIssue.Error(k, $"در «{f.Label}» حداقل طول از حداکثر بیشتر است."));
        }
        if ((f.Unique || f.Indexed) && !FieldTypes.Scalar.Contains(f.Type))
            issues.Add(LintIssue.Error(k, $"«{f.Label}» از نوع «{Label(f.Type)}» نمی‌تواند یکتا یا نمایه‌دار باشد."));
        if (f.Unique && inGrid) issues.Add(LintIssue.Error(k, "ستون‌های جدول نمی‌توانند یکتا باشند."));
        if (f.Sensitive && f.Mask is not (null or "last4" or "all")) issues.Add(LintIssue.Error(k, $"نوع ماسک «{f.Label}» باید last4 یا all باشد."));
        if (f.Width is { } w && (w < 1 || w > 24)) issues.Add(LintIssue.Error(k, $"پهنای «{f.Label}» باید بین ۱ تا ۲۴ باشد."));
        if (f.Decimals is { } d && (d < 0 || d > 10)) issues.Add(LintIssue.Error(k, $"تعداد اعشار «{f.Label}» باید بین ۰ تا ۱۰ باشد."));
        if (f.MaxSizeMb is { } ms && ms <= 0) issues.Add(LintIssue.Error(k, $"حداکثر حجم فایل «{f.Label}» درست نیست."));
        if (f.Access is { } acc)
            foreach (var p in acc.HiddenFor.Concat(acc.ReadOnlyFor))
                if (p.Type is not ("user" or "group" or "org_unit" or "role" or "everyone") || (p.Type != "everyone" && p.Id is null))
                    issues.Add(LintIssue.Error(k, $"دسترسی فیلد «{f.Label}» گیرندهٔ نامعتبر دارد."));
        if (!string.IsNullOrWhiteSpace(f.DefaultExpr))
        {
            if (inGrid || !FormValidator.TakesDefaultExpr(f.Type))
                issues.Add(LintIssue.Warning(k, $"عبارت پیش‌فرض «{f.Label}» نادیده گرفته می‌شود ({(inGrid ? "ستون جدول" : Label(f.Type))} با عبارت پر نمی‌شود)."));
            else Expression(f.DefaultExpr, k, "مقدار پیش‌فرض", issues, known, null);
        }
        if (f.Default is not null && FieldTypes.Computed.Contains(f.Type)) issues.Add(LintIssue.Warning(k, $"مقدار پیش‌فرض «{f.Label}» نادیده گرفته می‌شود."));
        else if (f.Default is JsonValue def && !FormValidator.Empty(def))
        {
            var normalized = ValueNormalizer.Normalize(f, def);
            if (normalized is not null && FormValidator.CheckType(f, normalized) is { } err)
                issues.Add(LintIssue.Warning(k, $"مقدار پیش‌فرض «{f.Label}» معتبر نیست: {err}"));
        }

        if (f.Type == "grid")
        {
            if (inGrid) { issues.Add(LintIssue.Error(k, "جدول درون جدول مجاز نیست.")); return; }
            var cols = node["components"] as JsonArray;
            if (cols is null || cols.Count == 0) { issues.Add(LintIssue.Error(k, $"جدول «{f.Label}» ستون ندارد.")); return; }
            var colKeys = new HashSet<string>(StringComparer.Ordinal);
            var colKnown = new HashSet<string>(known, StringComparer.Ordinal);
            foreach (var cn in cols.OfType<JsonObject>()) if (J.Str(cn, "key") is { } ck) colKnown.Add(ck);
            foreach (var cn in cols)
            {
                if (cn is not JsonObject co) { issues.Add(LintIssue.Error(k, "ستون‌های جدول باید شیء باشند.")); continue; }
                var ct = J.Str(co, "type");
                var ck = J.Str(co, "key");
                if (FieldTypes.IsContainer(ct) || ct is "grid" or "html" or "divider" or "autonumber" or "lookup" || !FieldTypes.Known(ct))
                { issues.Add(LintIssue.Error(k, $"نوع «{Label(ct)}» در ستون جدول مجاز نیست.")); continue; }
                if (string.IsNullOrWhiteSpace(ck) || !KeyRe().IsMatch(ck)) { issues.Add(LintIssue.Error(k, $"کلید ستون «{ck}» در جدول «{f.Label}» درست نیست.")); continue; }
                if (ExprRunner.Reserved.Contains(ck)) issues.Add(LintIssue.Error(k, $"کلید ستون «{ck}» رزرو شده است."));
                if (!colKeys.Add(ck)) issues.Add(LintIssue.Error(k, $"کلید ستون «{ck}» در جدول «{f.Label}» تکراری است."));
                if (ParsedSchema.ParseField(co, allowGrid: false) is { } cf) LintField(cf, co, issues, colKnown, sourceForm, inGrid: true);
            }
            foreach (var (limit, label) in new[] { ("minRows", "حداقل"), ("maxRows", "حداکثر") })
                if (J.Num(node, limit) is { } n && !double.IsNaN(n) && n != Math.Floor(n))
                    issues.Add(LintIssue.Error(k, $"{label} ردیف‌های «{f.Label}» باید عدد صحیح باشد."));
            if (f.MinRows is { } mr && f.MaxRows is { } xr && mr > xr) issues.Add(LintIssue.Error(k, $"در «{f.Label}» حداقل ردیف از حداکثر بیشتر است."));
            foreach (var t in f.Totals ?? [])
            {
                var col = f.Components?.FirstOrDefault(c => c.Key == t);
                if (col is null || !(FieldTypes.Numeric.Contains(col.Type) || col.Type == "calc"))
                    issues.Add(LintIssue.Error(k, $"جمع ستون «{t}» در «{f.Label}» فقط برای ستون‌های عددی ممکن است."));
            }
        }
    }

    private static void LintSource(FieldDef f, OptionsSourceDef src, List<LintIssue> issues, HashSet<string> known, Func<string, ParsedSchema?>? sourceForm)
    {
        var k = f.Key;
        if (string.IsNullOrWhiteSpace(src.ValueField)) issues.Add(LintIssue.Error(k, $"فیلد مقدار منبع «{f.Label}» مشخص نیست."));
        if (src.Filter is not null && Condition.Validate(src.Filter) is { Count: > 0 } ce) issues.Add(LintIssue.Error(k, $"فیلتر منبع «{f.Label}»: {string.Join(" ", ce)}"));
        if (src.DependsOnField is { Length: > 0 } dep)
        {
            if (!known.Contains(dep)) issues.Add(LintIssue.Error(k, $"فیلد وابستهٔ «{f.Label}» («{dep}») در این فرم نیست."));
            if (string.IsNullOrWhiteSpace(src.DependsOnTarget)) issues.Add(LintIssue.Error(k, $"فیلد مقصد وابستگی «{f.Label}» مشخص نیست."));
        }
        if (sourceForm is null) return;
        var source = sourceForm(src.FormKey);
        if (source is null) { issues.Add(LintIssue.Error(k, $"فرم مرجع «{src.FormKey}» پیدا نشد یا منتشر نشده است.")); return; }
        bool Usable(string key, string what)
        {
            if (SystemFields.ByKey.ContainsKey(key)) return true;
            var sf = source.Field(key);
            if (sf is null) { issues.Add(LintIssue.Error(k, $"{what} «{key}» در فرم «{src.FormKey}» نیست.")); return false; }
            if (sf.Sensitive) { issues.Add(LintIssue.Error(k, $"{what} «{key}» حساس است و نمی‌تواند منبع گزینه‌ها باشد.")); return false; }
            return true;
        }
        if (!string.IsNullOrWhiteSpace(src.ValueField)) Usable(src.ValueField, "فیلد مقدار");
        if (!string.IsNullOrWhiteSpace(src.LabelField)) Usable(src.LabelField, "فیلد عنوان");
        if (src.DependsOnTarget is { Length: > 0 } target) Usable(target, "فیلد مقصد وابستگی");
        // the filter reads the source's fields too: a sensitive one would let this form's options probe its values
        if (src.Filter is not null)
        {
            var names = new List<string>();
            Condition.Validate(src.Filter, name => { names.Add(name); return true; });
            foreach (var name in names.Distinct().Where(n => !n.StartsWith("user.", StringComparison.Ordinal) && !n.StartsWith("env.", StringComparison.Ordinal)))
                Usable(name, "فیلد فیلتر");
        }
    }

    private static void Expression(string? source, string? key, string what, List<LintIssue> issues, HashSet<string> known, IEnumerable<string>? extra)
    {
        if (string.IsNullOrWhiteSpace(source)) return;
        var c = ExprRunner.Compile(source);
        if (c.SyntaxError is not null || c.SubsetError is not null)
        {
            issues.Add(LintIssue.Error(key, $"{what}{(key is null ? "" : $" «{key}»")}: {c.SyntaxError ?? c.SubsetError}"));
            return;
        }
        // the server takes the columns lookupValue reads with the lookup's value: it has to know them from the text
        if (LookupValueCallRe().Matches(source).Count > ParsedSchema.LookupValueRe.Matches(source).Count)
            issues.Add(LintIssue.Error(key, $"{what}{(key is null ? "" : $" «{key}»")}: lookupValue یک فیلد ارجاع و نام ستون به‌صورت متن ثابت می‌گیرد، مثل lookupValue(customer, 'creditLimit')."));
        var allowed = new HashSet<string>(known, StringComparer.Ordinal);
        if (extra is not null) foreach (var e in extra) allowed.Add(e);
        foreach (var v in ExprContext.Variables) allowed.Add(v);
        foreach (var id in c.Identifiers)
            if (!allowed.Contains(id) && !ExprRunner.Helpers.Contains(id) && id is not ("undefined" or "NaN" or "Infinity"))
                issues.Add(LintIssue.Warning(key, $"{what}{(key is null ? "" : $" «{key}»")} به «{id}» اشاره می‌کند که {UnknownName(id)}"));
    }

    /// <summary>What an unknown name is not (web: unknownName in designer/lint.ts).</summary>
    public static string UnknownName(string id) =>
        id.StartsWith('$') ? $"متغیر شناخته‌شده‌ای نیست؛ متغیرها: {string.Join("، ", ExprContext.Variables)}."
        : ExprRunner.HelperName(id) is { } helper ? $"فیلدی با این کلید نیست؛ تابع {helper}() با پرانتز صدا زده می‌شود."
        : "فیلدی با این کلید نیست.";

    private static void CalcCycles(ParsedSchema schema, List<LintIssue> issues)
    {
        var deps = schema.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Calc))
            .ToDictionary(f => f.Key, f => ExprRunner.Compile(f.Calc!).Identifiers.Where(i => schema.ByKey.ContainsKey(i)).ToList());
        var state = new Dictionary<string, int>();
        bool Visit(string k)
        {
            if (state.TryGetValue(k, out var s)) return s == 1;
            state[k] = 1;
            foreach (var d in deps.GetValueOrDefault(k) ?? [])
                if (deps.ContainsKey(d) && Visit(d)) return true;
            state[k] = 2;
            return false;
        }
        foreach (var k in deps.Keys)
            if (!state.ContainsKey(k) && Visit(k)) { issues.Add(LintIssue.Warning(k, $"فرمول «{k}» به خودش وابسته است (حلقه)؛ مقدار آن پایدار نمی‌شود.")); break; }
    }

    private static void LintSettings(JsonObject? s, ParsedSchema parsed, List<LintIssue> issues)
    {
        if (s is null) return;
        if (s["numbering"] is JsonObject n)
        {
            if (J.Int(n, "digits") is { } d && (d < 1 || d > 12)) issues.Add(LintIssue.Error(null, "تعداد رقم شماره باید بین ۱ تا ۱۲ باشد."));
            if (J.Str(n, "prefix") is { Length: > 20 }) issues.Add(LintIssue.Error(null, "پیشوند شماره حداکثر ۲۰ نویسه است."));
        }
        if (J.Str(s, "titleTemplate") is { Length: > 0 } tpl)
            foreach (Match m in TemplateRe().Matches(tpl))
            {
                var key = m.Groups[1].Value;
                var f = parsed.Field(key);
                if (f is null) issues.Add(LintIssue.Warning(null, $"الگوی عنوان به «{key}» اشاره می‌کند که در فرم نیست."));
                else if (f.Sensitive) issues.Add(LintIssue.Warning(key, $"«{f.Label}» حساس است و در عنوان ماسک‌شده نشان داده می‌شود."));
            }
        if (s["itemLevel"] is JsonObject il)
        {
            if (J.Str(il, "read") is { } r && r is not ("all" or "own")) issues.Add(LintIssue.Error(null, "دسترسی خواندن موارد باید all یا own باشد."));
            if (J.Str(il, "edit") is { } e && e is not ("all" or "own" or "none")) issues.Add(LintIssue.Error(null, "دسترسی ویرایش موارد باید all، own یا none باشد."));
        }
    }

    public static bool HasErrors(IEnumerable<LintIssue> issues) => issues.Any(i => i.Severity == "error");
}
