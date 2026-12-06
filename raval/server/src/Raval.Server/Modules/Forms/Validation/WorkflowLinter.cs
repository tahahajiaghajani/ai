using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Conditions;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Validation;

/// <summary>
/// Lint of a form's workflow section (<c>schema.workflow</c>, <see cref="WorkflowDef"/>); every issue has the key
/// "workflow". The status field is a select or radio field with fixed options, neither sensitive nor hidden for anyone;
/// a transition has an id, a title, statuses it leaves (or any status) and one it enters — one transition per pair of
/// statuses —, principals or people fields allowed to take it, a condition and required fields that read no sensitive
/// or hidden field (who takes a transition must not learn such values from whether it is offered), and at most
/// <see cref="MaxActions"/> actions whose secrets the schema never holds. The actions themselves are checked as
/// automation rules when the form is published (<c>IWorkflowActions</c>).
/// </summary>
public static partial class WorkflowLinter
{
    public const string Key = "workflow";
    public const int MaxTransitions = 100;
    public const int MaxActions = 20;
    public const int MaxScreen = 20;
    public const int MaxLabel = 60;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")] private static partial Regex IdRe();

    /// <summary>System fields a transition's condition may read.</summary>
    public static readonly HashSet<string> SystemConditionFields =
        ["$number", "$title", "$status", "$createdAt", "$updatedAt", "$resolvedAt", "$createdBy", "$owner", "$orgUnit", "$updatedBy"];

    private static readonly HashSet<string> PrincipalTypes = ["user", "group", "org_unit", "role", "everyone"];

    public static void Lint(JsonNode? node, ParsedSchema parsed, List<LintIssue> issues)
    {
        if (node is null || node is JsonValue v && v.GetValueKind() == JsonValueKind.Null) return;
        void Error(string message) => issues.Add(LintIssue.Error(Key, message));
        void Warning(string message) => issues.Add(LintIssue.Warning(Key, message));
        if (node is not JsonObject wf) { Error("گردش کار باید یک شیء JSON باشد."); return; }
        var fieldKey = J.Str(wf, "field");
        if (string.IsNullOrEmpty(fieldKey)) { Error("فیلد وضعیت گردش کار را انتخاب کنید."); return; }
        if (parsed.Field(fieldKey) is not { } f) { Error($"فیلد وضعیت گردش کار («{fieldKey}») در فرم نیست."); return; }
        if (f.Type is not ("select" or "radio")) { Error($"«{f.Label}» فهرست کشویی یا گزینه‌ای نیست؛ وضعیت گردش کار یکی از این دو است."); return; }
        if (!f.HasStaticOptions) { Error($"گزینه‌های «{f.Label}» باید ثابت باشند (نه از فرم دیگر) تا وضعیت‌های گردش کار باشند."); return; }
        if (RecordWorkflow.Evaluator.Restricted(f)) Error($"«{f.Label}» حساس است یا برای کسانی پنهان است و فیلد وضعیت گردش کار نمی‌شود.");
        var values = f.Options!.Select(o => o.Value).Where(x => x.Length > 0).ToList();
        if (values.Contains(WorkflowDef.Any)) Error($"«*» مقدار گزینه‌ای از «{f.Label}» نمی‌شود؛ در گردش کار به معنای «هر وضعیت» است.");
        bool IsStatus(string? s) => s is not null && s != WorkflowDef.Any && values.Contains(s);
        string L(string? s) => s is null ? "" : f.OptionLabel(s) ?? s;

        // ---- statuses (category and colour of the options)
        if (wf["statuses"] is { } statusesNode)
        {
            if (statusesNode is not JsonArray statuses) Error("وضعیت‌های گردش کار باید فهرست باشند.");
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var e in statuses)
                {
                    if (e is not JsonObject so || J.Text(so["value"]) is not { Length: > 0 } sv) { Error("یکی از وضعیت‌های گردش کار مقدار ندارد."); continue; }
                    if (!IsStatus(sv)) Error($"وضعیت «{sv}» از گزینه‌های «{f.Label}» نیست.");
                    if (!seen.Add(sv)) Error($"وضعیت «{L(sv)}» دو بار در گردش کار آمده است.");
                    if (J.Str(so, "category") is { } cat && !WorkflowDef.Categories.Contains(cat))
                        Error($"دستهٔ وضعیت «{L(sv)}» باید «انجام‌نشده»، «در جریان» یا «انجام‌شده» باشد.");
                    if (J.Str(so, "color") is { } color && !WorkflowDef.Colors.Contains(color)) Error($"رنگ وضعیت «{L(sv)}» شناخته نیست.");
                }
            }
        }

        // ---- the initial status (also the field's default, when it has one)
        var initial = J.Str(wf, "initial");
        if (initial is not null && !IsStatus(initial)) Error($"وضعیت آغازین («{initial}») از گزینه‌های «{f.Label}» نیست.");
        var start = IsStatus(initial) ? initial : J.Text(f.Default) is { } d0 && IsStatus(d0) ? d0 : values.FirstOrDefault();
        if (J.Text(f.Default) is { Length: > 0 } def && def != start)
            Error($"مقدار پیش‌فرض «{f.Label}» باید وضعیت آغازین گردش کار («{L(start)}») باشد.");

        // ---- transitions
        if (wf["transitions"] is { } tn && tn is not JsonArray) { Error("گذارهای گردش کار باید فهرست باشند."); return; }
        var list = wf["transitions"] as JsonArray ?? [];
        if (list.Count == 0) { Warning("گردش کار هیچ گذاری ندارد؛ وضعیت رکوردها پس از ثبت تغییر نمی‌کند."); return; }
        if (list.Count > MaxTransitions) Error($"گردش کار حداکثر {PersianText.ToPersianDigits(MaxTransitions.ToString())} گذار دارد.");
        var restricted = parsed.Fields.Where(RecordWorkflow.Evaluator.Restricted).Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        List<RqlField>? rqlFields = null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pairs = new HashSet<(string, string)>();
        var anyTo = new HashSet<string>(StringComparer.Ordinal);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count; i++)
        {
            var number = PersianText.ToPersianDigits((i + 1).ToString());
            if (list[i] is not JsonObject t) { Error($"گذار {number} شیء JSON نیست."); continue; }
            var label = J.Str(t, "label")?.Trim();
            var name = string.IsNullOrEmpty(label) ? $"گذار {number}" : $"«{label}»";
            if (string.IsNullOrEmpty(label)) Error($"گذار {number} عنوان ندارد.");
            else if (label.Length > MaxLabel) Error($"عنوان گذار {name} حداکثر ۶۰ نویسه است.");
            var id = J.Str(t, "id");
            if (id is null || !IdRe().IsMatch(id)) Error($"شناسهٔ گذار {name} باید حرف و عدد لاتین، خط تیره یا زیرخط باشد (حداکثر ۴۰ نویسه).");
            else if (!ids.Add(id)) Error($"شناسهٔ گذار «{id}» تکراری است.");

            var to = J.Str(t, "to");
            if (!IsStatus(to)) Error($"وضعیت مقصد گذار {name} را از گزینه‌های «{f.Label}» انتخاب کنید.");
            else reached.Add(to!);
            var from = t["from"] is JsonArray fa ? fa.Select(J.Text).OfType<string>().Where(x => x.Length > 0).Distinct().ToList() : [];
            if (from.Count == 0) Error($"گذار {name} وضعیت مبدأ ندارد؛ وضعیت‌هایی را که از آن‌ها انجام می‌شود انتخاب کنید.");
            foreach (var x in from.Where(x => x != WorkflowDef.Any && !IsStatus(x))) Error($"وضعیت مبدأ «{x}» در گذار {name} از گزینه‌های «{f.Label}» نیست.");
            var any = from.Contains(WorkflowDef.Any);
            if (any && from.Count > 1) Error($"گذار {name} از «هر وضعیت» است؛ وضعیت دیگری کنار آن نمی‌آید.");
            if (IsStatus(to))
            {
                if (from.Contains(to!)) Error($"گذار {name} از «{L(to)}» به خودش است.");
                foreach (var x in from.Where(IsStatus))
                    if (x != to && !pairs.Add((x, to!))) Error($"دو گذار از «{L(x)}» به «{L(to)}» هست؛ هر جفت وضعیت یک گذار دارد.");
                if (any && !anyTo.Add(to!)) Error($"دو گذار از «هر وضعیت» به «{L(to)}» هست.");
            }

            // who may take it
            if (t["who"] is { } whoNode && whoNode is not JsonArray) Error($"کسانی که گذار {name} را انجام می‌دهند باید فهرست باشند.");
            foreach (var p in (t["who"] as JsonArray ?? []))
            {
                var type = p is JsonObject po ? J.Str(po, "type") : null;
                var pid = p is JsonObject pi ? J.Str(pi, "id") : null;
                if (type is null || !PrincipalTypes.Contains(type) || type != "everyone" && !Guid.TryParse(pid, out _))
                    Error($"یکی از کسانی که گذار {name} را انجام می‌دهند درست نیست (کاربر، گروه، واحد، نقش یا همه).");
            }
            foreach (var k in Strings(t["whoFields"]))
            {
                if (k is "$owner" or "$createdBy") continue;
                if (parsed.Field(k) is not { Type: "user" or "users" or "group" or "orgUnit" } pf)
                    Error($"«{parsed.Field(k)?.Label ?? k}» در گذار {name} فیلد کاربر، گروه یا واحد سازمانی نیست.");
                else if (restricted.Contains(pf.Key)) Error($"گذار {name} از «{pf.Label}» استفاده می‌کند که حساس است یا برای کسانی پنهان است.");
            }

            // its condition (on the record as it stands)
            if (t["condition"] is { } cond && !(cond is JsonValue cv && cv.GetValueKind() == JsonValueKind.Null))
            {
                if (cond is not JsonObject) Error($"شرط گذار {name} باید یک شیء JSON باشد.");
                else
                {
                    bool Known(string n) => n.StartsWith("user.", StringComparison.Ordinal) || n.StartsWith("env.", StringComparison.Ordinal)
                                            || SystemConditionFields.Contains(n) || parsed.Field(n) is not null;
                    List<string> errors;
                    try { errors = Condition.Validate(cond, Known); }
                    catch (Exception e) when (e is InvalidOperationException or FormatException) { errors = ["شرط درست نیست (نام فیلد و عملگر باید متن باشند)."]; }
                    foreach (var e in errors) Error($"شرط گذار {name}: {e}");
                    foreach (var n in ConditionFields(cond).Distinct().Where(restricted.Contains))
                        Error($"شرط گذار {name} از «{parsed.Field(n)!.Label}» استفاده می‌کند که حساس است یا برای کسانی پنهان است.");
                }
            }
            if (J.Str(t, "conditionText") is { } text && !string.IsNullOrWhiteSpace(text))
            {
                if (text.Length > Rql.MaxLength) Error($"متن شرط گذار {name} حداکثر ۴۰۰۰ نویسه است.");
                else
                {
                    rqlFields ??= RecordQuery.RqlFields(parsed, canSensitive: false, restricted);
                    var r = Rql.Parse(text, rqlFields);
                    foreach (var e in r.Errors.Take(3)) Error($"شرط گذار {name}: {e.Message}");
                    if (r.Ok && r.Sort.Count > 0) Error($"«مرتب بر اساس» در شرط گذار {name} معنا ندارد.");
                }
            }

            // the fields it requires (its validators)
            foreach (var k in Strings(t["require"]))
            {
                if (parsed.Field(k) is not { } rf) Error($"فیلد «{k}» که گذار {name} لازم می‌داند در فرم نیست.");
                else if (FieldTypes.Computed.Contains(rf.Type) || rf.Type == "hidden") Error($"«{rf.Label}» خودکار پر می‌شود و گذار {name} آن را لازم نمی‌داند.");
                else if (restricted.Contains(rf.Key)) Error($"گذار {name} «{rf.Label}» را لازم می‌داند که حساس است یا برای کسانی پنهان است.");
            }

            // the fields its screen shows when it is taken (filled or changed with it)
            var screen = Strings(t["screen"]).ToList();
            if (screen.Count > MaxScreen) Error($"صفحهٔ گذار {name} حداکثر ۲۰ فیلد دارد.");
            foreach (var k in screen)
            {
                if (parsed.Field(k) is not { } sf) Error($"فیلد «{k}» در صفحهٔ گذار {name} در فرم نیست.");
                else if (k == fieldKey) Error($"وضعیت را خود گذار {name} تعیین می‌کند؛ «{sf.Label}» در صفحهٔ آن نمی‌آید.");
                else if (FieldTypes.Computed.Contains(sf.Type) || sf.Type == "hidden") Error($"«{sf.Label}» خودکار پر می‌شود و در صفحهٔ گذار {name} نمی‌آید.");
                else if (restricted.Contains(sf.Key)) Error($"صفحهٔ گذار {name} «{sf.Label}» را نشان می‌دهد که حساس است یا برای کسانی پنهان است.");
            }

            // what follows it (automation actions; their secrets are never kept in the schema)
            if (t["actions"] is { } actionsNode && !(actionsNode is JsonValue av && av.GetValueKind() == JsonValueKind.Null))
            {
                if (actionsNode is not JsonArray actions) { Error($"اقدام‌های پس از گذار {name} باید فهرست باشند."); continue; }
                if (actions.Count > MaxActions) Error($"گذار {name} حداکثر ۲۰ اقدام دارد.");
                foreach (var a in actions)
                {
                    if (a is not JsonObject ao || J.Str(ao, "type") is not { Length: > 0 }) { Error($"یکی از اقدام‌های پس از گذار {name} نوع ندارد."); continue; }
                    if (ao["secretHeader"] is JsonObject sh && !string.IsNullOrEmpty(J.Str(sh, "value")))
                        Error($"وب‌هوک پس از گذار {name} سرآیند محرمانه دارد؛ طرح فرم رمز نگه نمی‌دارد. برای وب‌هوک با کلید، قاعدهٔ اتوماسیون بسازید.");
                }
            }
        }
        foreach (var s in values.Where(s => s != start && !reached.Contains(s) && s != WorkflowDef.Any))
            Warning($"هیچ گذاری به وضعیت «{L(s)}» نمی‌رسد.");
    }

    private static IEnumerable<string> Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(J.Text).OfType<string>().Where(s => s.Length > 0).Distinct() : [];

    private static IEnumerable<string> ConditionFields(JsonNode? c)
    {
        if (c is not JsonObject o) yield break;
        foreach (var key in new[] { "all", "any" })
            if (o[key] is JsonArray arr) foreach (var x in arr) foreach (var f in ConditionFields(x)) yield return f;
        if (o.ContainsKey("not")) foreach (var f in ConditionFields(o["not"])) yield return f;
        if (J.Str(o, "field") is { } name) yield return name;
    }
}
