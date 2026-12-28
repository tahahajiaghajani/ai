using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Automation.Services;

/// <summary>A rule that passed validation, normalised (action ids assigned, secrets encrypted).</summary>
public sealed record ValidatedRule(
    Guid WorkspaceId,
    Guid? FormId,
    FormRow? Form,
    Guid ParentSecurableId,
    string Name,
    string? Description,
    bool Enabled,
    string TriggerType,
    JsonObject Trigger,
    JsonNode? Condition,
    string? ConditionText,
    JsonArray Actions,
    string RunAs,
    int RateLimit);

/// <summary>
/// Validates a rule when it is saved (and before a dry run), as its author: fields exist and values fit their types,
/// templates name known fields, expressions parse, the RQL condition text compiles, targets exist and the author may
/// use them (start the process, create records in the form, read sensitive fields used in conditions), webhook hosts
/// are on the allow-list. Every message is Persian; keys name the part of the builder ("trigger", "condition",
/// "conditionText", "actions.2" …).
/// </summary>
public sealed partial class RuleValidator(
    Db db,
    AccessService access,
    FormsBridge forms,
    ExpressionEngine expressions,
    SettingsService settings,
    Identities identities,
    WebhookSender webhooks,
    RuleConditions conditions)
{
    public const int MaxActions = 20;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex ActionId();

    private sealed class Errors
    {
        public readonly Dictionary<string, List<string>> Map = new(StringComparer.Ordinal);
        public void Add(string key, string message)
        {
            if (!Map.TryGetValue(key, out var list)) Map[key] = list = [];
            if (!list.Contains(message)) list.Add(message);
        }
        public Dictionary<string, string[]> ToDictionary() => Map.ToDictionary(x => x.Key, x => x.Value.ToArray());
    }

    /// <summary>What the checks of one rule share: its form, the author's view of the fields.</summary>
    private sealed class Scope
    {
        public required UserContext Author { get; init; }
        public required Errors E { get; init; }
        public required ParsedSchema? Schema { get; init; }
        public required FormRow? Form { get; init; }
        public required TriggerDef Trigger { get; init; }
        public required bool System { get; init; }
        public required bool CanSensitive { get; init; }
        public required IReadOnlyDictionary<string, string> FieldAccess { get; init; }
        public required RuleRow? Existing { get; init; }
        public FieldDef? Field(string key) => Schema?.Field(key);
        public bool Exists(string key) => Schema?.Field(key) is not null;
        public bool HiddenForAuthor(FieldDef f) => !System && FieldAccess.GetValueOrDefault(f.Key) == "hidden";
        /// <summary>Sensitive (or a grid with sensitive columns) and the author may not view sensitive values.</summary>
        public bool SensitiveForAuthor(FieldDef f) => (f.Sensitive || SensitiveCells(f)) && !CanSensitive;
        public static bool SensitiveCells(FieldDef f) => f.Type == "grid" && f.Components?.Any(c => c.Sensitive) == true;
        /// <summary>"The author may not read sensitive «x»" — a field or a grid's columns.</summary>
        public static string SensitiveLabel(FieldDef f) => SensitiveCells(f) && !f.Sensitive ? $"ستون‌های حساس جدول «{f.Label}»" : $"فیلد حساس «{f.Label}»";
    }

    /// <summary>Where a rule lives and who may manage it. Throws 404/403 (not validation errors): the person may not even see the place.</summary>
    public async Task<(Guid WorkspaceId, FormRow? Form, Guid Parent)> Place(UserContext who, Guid? workspaceId, Guid? formId, CancellationToken ct)
    {
        who.Require();
        FormRow? form = null;
        if (formId is { } fid)
        {
            form = await forms.Form(fid, ct) ?? throw ApiException.NotFound("فرم پیدا نشد.");
            if (workspaceId is { } w && w != form.WorkspaceId) throw ApiException.BadRequest("فرم در این فضای کاری نیست.");
            workspaceId = form.WorkspaceId;
        }
        if (workspaceId is not { } wsId) throw ApiException.Validation(new Dictionary<string, string[]> { ["workspaceId"] = ["فضای کاری قاعده را انتخاب کنید."] });
        var ws = await db.One<(Guid Id, Guid SecurableId, string Name, bool Archived)>(
            "select id, securable_id, name, archived_at is not null from core.workspaces where id = @wsId", new { wsId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
        var parent = form?.SecurableId ?? ws.SecurableId;
        var perms = await access.Effective(who, parent, ct);
        if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.ManageLists)) throw ApiException.NotFound(form is null ? "فضای کاری پیدا نشد." : "فرم پیدا نشد.");
        if (!perms.Has(Perm.ManageLists))
            throw ApiException.Forbidden(form is null ? "برای مدیریت قاعده‌های اتوماسیون این فضای کاری دسترسی طراحی لازم است." : "برای مدیریت قاعده‌های اتوماسیون این فرم دسترسی طراحی لازم است.");
        // the rules of an archived workspace stay as they are until it is restored
        if (ws.Archived) throw WorkspaceGuard.Refusal(ws.Name);
        return (wsId, form, parent);
    }

    /// <summary>Validates <paramref name="input"/> as written by <paramref name="author"/>; errors keyed by builder part.
    /// <paramref name="schemaOverride"/>: the schema the rule is checked against instead of the form's current one (the
    /// actions of a form's workflow, checked against the version being published).</summary>
    public async Task<(ValidatedRule? Rule, Dictionary<string, string[]> Errors)> Validate(UserContext author, RuleInput input, RuleRow? existing, CancellationToken ct,
        ParsedSchema? schemaOverride = null)
    {
        var e = new Errors();
        if (existing is not null)
        {
            if (input.WorkspaceId is { } w && w != existing.WorkspaceId) e.Add("workspaceId", "فضای کاری قاعده پس از ساخت تغییر نمی‌کند؛ قاعدهٔ تازه بسازید.");
            if (input.FormId != existing.FormId && (input.FormId is not null || input.WorkspaceId is not null))
                e.Add("formId", "فرم قاعده پس از ساخت تغییر نمی‌کند؛ قاعدهٔ تازه بسازید.");
            if (e.Map.Count > 0) return (null, e.ToDictionary());
        }
        var (workspaceId, form, parent) = await Place(author, existing?.WorkspaceId ?? input.WorkspaceId, existing is not null ? existing.FormId : input.FormId, ct);
        if (form is not null && form.CurrentVersion is null && schemaOverride is null) e.Add("formId", "این فرم هنوز منتشر نشده است؛ قاعده برای فرم منتشرشده ساخته می‌شود.");
        var s = await settings.Get<AutomationSettings>(ct);

        var name = input.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name)) e.Add("name", "نام قاعده لازم است.");
        else if (name.Length > 200) e.Add("name", "نام قاعده حداکثر ۲۰۰ نویسه است.");
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        if (description is { Length: > 2000 }) e.Add("description", "توضیح حداکثر ۲۰۰۰ نویسه است.");
        var conditionText = string.IsNullOrWhiteSpace(input.ConditionText) ? null : input.ConditionText.Trim();
        if (conditionText is { Length: > 4000 }) e.Add("conditionText", "متن شرط حداکثر ۴۰۰۰ نویسه است.");

        var runAs = input.RunAs ?? "owner";
        if (runAs is not ("owner" or "system")) { e.Add("runAs", "اجرا باید با هویت نویسنده یا سامانه باشد."); runAs = "owner"; }
        var system = false;
        if (runAs == "system")
        {
            if (await identities.SystemRefusal(author, ct) is { } why) e.Add("runAs", why);
            else system = true;
        }
        var rate = input.RateLimit ?? s.DefaultRateLimit;
        if (rate is < 1 or > 1000) e.Add("rateLimit", "سقف اجرا برای هر رکورد باید بین ۱ و ۱۰۰۰ بار در ساعت باشد.");

        var schema = form is not null && schemaOverride is not null ? schemaOverride : form?.CurrentVersion is null ? null : await forms.Current(form, ct);
        var canSensitive = system || author.IsSystem || form is null || (await access.Effective(author, form.SecurableId, ct)).Has(Perm.ViewSensitive);
        var fieldAccess = system || schema is null ? new Dictionary<string, string>() : await forms.FieldAccess(author, schema, ct);

        var trigger = NormalizeTrigger(input.Trigger, schema, form is null, e);
        var scope = new Scope
        {
            Author = author, E = e, Schema = schema, Form = form, Trigger = TriggerDef.Parse(trigger), System = system,
            CanSensitive = canSensitive, FieldAccess = fieldAccess, Existing = existing,
        };
        TriggerFields(scope);
        var condition = ValidateCondition(input.Condition, scope);
        if (conditionText is { Length: <= Rql.MaxLength })
        {
            // RQL: applied with the condition above (AND), compiled again at every run (relative dates stay relative)
            var parsed = await conditions.Parse(author, conditionText, schema, canSensitive, fieldAccess, ct);
            foreach (var err in parsed.Errors) e.Add("conditionText", err.Message);
            if (parsed.Ok && parsed.Sort.Count > 0) e.Add("conditionText", "«مرتب بر اساس» در شرط قاعده معنا ندارد؛ آن را از متن شرط بردارید.");
            if (parsed.Ok && parsed.Condition is { } compiled) ValidateCondition(compiled, scope, "conditionText");
        }
        var actions = await ValidateActions(input.Actions, scope, ct);

        if (e.Map.Count > 0) return (null, e.ToDictionary());
        return (new ValidatedRule(workspaceId, form?.Id, form, parent, name!, description, input.Enabled ?? true, scope.Trigger.Type, trigger,
            condition, conditionText, actions, runAs, rate), e.ToDictionary());
    }

    // ================================================================================== trigger

    private static JsonObject NormalizeTrigger(JsonObject? input, ParsedSchema? schema, bool workspaceWide, Errors e)
    {
        var t = TriggerDef.Parse(input);
        var o = new JsonObject { ["type"] = t.Type };
        if (!TriggerTypes.All.Contains(t.Type)) { e.Add("trigger", "محرک قاعده را انتخاب کنید."); return o; }
        switch (t.Type)
        {
            case TriggerTypes.Updated:
                foreach (var f in t.Fields.Where(f => schema?.Field(f) is null)) e.Add("trigger.fields", $"فیلد «{f}» در فرم نیست.");
                o["fields"] = new JsonArray(t.Fields.Distinct().Select(f => (JsonNode?)JsonValue.Create(f)).ToArray());
                break;
            case TriggerTypes.Status:
            {
                o["field"] = t.StatusField;
                string[]? allowed = null;
                if (t.StatusField == "$status") allowed = ["submitted", "archived"];
                else if (schema?.Field(t.StatusField) is not { } sf) e.Add("trigger.field", workspaceWide ? "قاعدهٔ همهٔ فرم‌ها فقط به وضعیت رکورد واکنش نشان می‌دهد." : $"فیلد «{t.StatusField}» در فرم نیست.");
                else if (sf.Type is not ("select" or "radio")) e.Add("trigger.field", $"«{sf.Label}» فهرست گزینه‌ای نیست؛ تغییر وضعیت روی فیلد کشویی یا گزینه‌ای تعریف می‌شود.");
                else if (sf.HasStaticOptions) allowed = sf.Options!.Select(x => x.Value).ToArray();
                foreach (var (key, values) in new[] { ("trigger.from", t.From), ("trigger.to", t.To) })
                    foreach (var v in values.Where(v => allowed is not null && !allowed.Contains(v)))
                        e.Add(key, t.StatusField == "$status" ? $"وضعیت «{v}» درست نیست (ثبت‌شده یا بایگانی)." : $"«{v}» از گزینه‌های فیلد نیست.");
                o["from"] = new JsonArray(t.From.Distinct().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                o["to"] = new JsonArray(t.To.Distinct().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                break;
            }
            case TriggerTypes.Schedule:
            {
                if (workspaceWide) e.Add("trigger", "زمان‌بندی فقط برای قاعده‌های یک فرم است (روی رکوردهای همان فرم اجرا می‌شود).");
                var sc = t.Schedule;
                if (sc is null) { e.Add("trigger.schedule", "ساعت اجرا را به وقت تهران وارد کنید (مثل ۰۸:۳۰)."); break; }
                if (sc.Frequency == "weekly" && sc.Weekdays.Count == 0) e.Add("trigger.schedule", "روزهای هفتهٔ اجرا را انتخاب کنید.");
                o["schedule"] = new JsonObject
                {
                    ["frequency"] = sc.Frequency,
                    ["time"] = sc.Time.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    ["weekdays"] = new JsonArray(sc.Weekdays.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray()),
                };
                break;
            }
            case TriggerTypes.Manual:
                if (t.Label is { Length: > 60 }) e.Add("trigger.label", "عنوان دکمه حداکثر ۶۰ نویسه است.");
                o["label"] = string.IsNullOrWhiteSpace(t.Label) ? null : t.Label.Trim();
                break;
        }
        return o;
    }

    /// <summary>
    /// The fields a trigger watches must be the author's to read, as in conditions: which records a status rule runs
    /// on tells the from/to values of its field, and an update rule on a hidden field tells when it changed (the
    /// record's history hides both). A sensitive field may be watched for changes (the history shows them, masked),
    /// not for its values.
    /// </summary>
    private static void TriggerFields(Scope c)
    {
        var t = c.Trigger;
        if (t.Type == TriggerTypes.Status && t.StatusField != "$status" && c.Field(t.StatusField) is { } sf)
        {
            if (c.SensitiveForAuthor(sf)) c.E.Add("trigger.field", $"محرک از {Scope.SensitiveLabel(sf)} استفاده می‌کند که نویسندهٔ قاعده اجازهٔ دیدن آن را ندارد.");
            if (c.HiddenForAuthor(sf)) c.E.Add("trigger.field", $"فیلد «{sf.Label}» برای نویسندهٔ قاعده پنهان است و در محرک به کار نمی‌رود.");
        }
        if (t.Type == TriggerTypes.Updated)
            foreach (var f in t.Fields.Select(c.Field).OfType<FieldDef>().Where(c.HiddenForAuthor))
                c.E.Add("trigger.fields", $"فیلد «{f.Label}» برای نویسندهٔ قاعده پنهان است و در محرک به کار نمی‌رود.");
    }

    // ================================================================================== condition

    private static readonly HashSet<string> SystemConditionFields =
        ["$number", "$title", "$status", "$createdAt", "$updatedAt", "$resolvedAt", "$createdBy", "$owner", "$orgUnit", "$updatedBy"];

    private static JsonNode? ValidateCondition(JsonNode? condition, Scope c, string part = "condition")
    {
        if (condition is null || condition is JsonValue jv && jv.GetValueKind() == JsonValueKind.Null || Condition.IsEmpty(condition)) return null;
        var type = c.Trigger.Type;
        var history = TriggerTypes.FromHistory(type);
        bool Known(string name)
        {
            if (name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal)) return true;
            if (SystemConditionFields.Contains(name)) return true;
            if (name == "$changed") return history;
            if (name == "$actor") return type != TriggerTypes.Schedule;
            if (name == "$comment") return type == TriggerTypes.Commented;
            if (name.StartsWith("previous.", StringComparison.Ordinal)) { var k = name["previous.".Length..]; return history && (k == "$status" || c.Exists(k)); }
            if (name.StartsWith("changed.", StringComparison.Ordinal)) { var k = name["changed.".Length..]; return history && (k == "$status" || c.Exists(k)); }
            return c.Exists(name);
        }
        List<string> errors;
        try { errors = Condition.Validate(condition, Known); }
        catch (Exception e) when (e is InvalidOperationException or FormatException) { errors = ["شرط درست نیست (نام فیلد و عملگر باید متن باشند)."]; }
        if (errors.Count == 0) errors.AddRange(RefErrors(condition).Distinct());
        foreach (var err in errors) c.E.Add(part, err);
        if (errors.Count == 0)
            foreach (var name in Fields(condition).Distinct())
            {
                var key = name.StartsWith("previous.", StringComparison.Ordinal) ? name["previous.".Length..]
                    : name.StartsWith("changed.", StringComparison.Ordinal) ? name["changed.".Length..] : name;
                if (c.Field(key) is not { } f) continue;
                if (c.SensitiveForAuthor(f)) c.E.Add(part, $"شرط از {Scope.SensitiveLabel(f)} استفاده می‌کند که نویسندهٔ قاعده اجازهٔ دیدن آن را ندارد.");
                if (c.HiddenForAuthor(f)) c.E.Add(part, $"فیلد «{f.Label}» برای نویسندهٔ قاعده پنهان است و در شرط به کار نمی‌رود.");
            }
        if (type == TriggerTypes.Schedule && Fields(condition).Any(n => n.StartsWith("user.", StringComparison.Ordinal)))
            c.E.Add(part, "در زمان‌بندی، شرط‌های «کاربر» به نویسندهٔ قاعده اشاره می‌کنند؛ آن‌ها را با شرط روی فیلدها جایگزین کنید.");
        return condition.DeepClone();
    }

    /// <summary>Values a condition may take from the person or the environment instead of a fixed value (Condition.cs).</summary>
    private static readonly HashSet<string> ConditionRefs =
    [
        "user.id", "user.username", "user.title", "user.employeeNo", "user.managerId", "user.orgUnitId", "user.orgUnitPath", "user.groups",
        "user.roles", "env.now", "env.today", "env.hour", "env.weekday", "env.ip",
    ];

    /// <summary>"ref" must be text naming a known reference (anything else makes the evaluator and the SQL compiler throw).</summary>
    private static IEnumerable<string> RefErrors(JsonNode? c)
    {
        if (c is not JsonObject o) yield break;
        if (o["all"] is JsonArray all) { foreach (var x in all) foreach (var e in RefErrors(x)) yield return e; yield break; }
        if (o["any"] is JsonArray any) { foreach (var x in any) foreach (var e in RefErrors(x)) yield return e; yield break; }
        if (o.ContainsKey("not")) { foreach (var e in RefErrors(o["not"])) yield return e; yield break; }
        if (!o.TryGetPropertyValue("ref", out var r) || r is null) yield break;
        if (r is not JsonValue v || v.GetValueKind() != JsonValueKind.String) { yield return "مرجع شرط باید متن باشد (مثل user.id)."; yield break; }
        var path = v.GetValue<string>();
        if (!ConditionRefs.Contains(path) && !(path.StartsWith("user.attributes.", StringComparison.Ordinal) && path.Length > "user.attributes.".Length))
            yield return $"مرجع «{path}» در شرط شناخته نیست.";
    }

    private static IEnumerable<string> Fields(JsonNode? c)
    {
        if (c is not JsonObject o) yield break;
        foreach (var key in new[] { "all", "any" })
            if (o[key] is JsonArray arr) foreach (var x in arr) foreach (var f in Fields(x)) yield return f;
        if (o.ContainsKey("not")) foreach (var f in Fields(o["not"])) yield return f;
        if (Js.Str(o, "field") is { } name) yield return name;
    }

    // ================================================================================== actions

    private async Task<JsonArray> ValidateActions(JsonArray? input, Scope c, CancellationToken ct)
    {
        var result = new JsonArray();
        var list = input ?? [];
        if (list.Count == 0) c.E.Add("actions", "دست‌کم یک اقدام لازم است.");
        if (list.Count > MaxActions) c.E.Add("actions", $"حداکثر {MaxActions} اقدام در یک قاعده مجاز است.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < list.Count && i < MaxActions; i++)
        {
            var key = $"actions.{i}";
            if (list[i] is not JsonObject a) { c.E.Add(key, "اقدام درست نیست."); continue; }
            var type = Js.Str(a, "type") ?? "";
            var id = Js.Str(a, "id");
            if (id is null || !ActionId().IsMatch(id) || !ids.Add(id)) { id = Guid.NewGuid().ToString("N")[..10]; ids.Add(id); }
            JsonObject? o = type switch
            {
                ActionTypes.SetField => await SetField(a, key, c, ct),
                ActionTypes.Notify => await Notify(a, key, c, ct),
                ActionTypes.Comment => await Comment(a, key, c, ct),
                ActionTypes.StartProcess => await StartProcess(a, key, c, ct),
                ActionTypes.CreateRecord => await CreateRecord(a, key, c, ct),
                ActionTypes.Webhook => await Webhook(a, key, id, c, ct),
                ActionTypes.SetOwner => await SetOwner(a, key, c, ct),
                _ => null,
            };
            if (!ActionTypes.All.Contains(type)) { c.E.Add(key, "نوع اقدام را انتخاب کنید."); continue; }
            if (o is null) continue;
            var normalized = new JsonObject { ["id"] = id, ["type"] = type };
            foreach (var (k, v) in o) normalized[k] = v?.DeepClone();
            result.Add(normalized);
        }
        return result;
    }

    // ---------------------------------------------------------------------------------- value sources

    /// <summary>"Where a value comes from": a fixed value, a {{template}}, an expression, or a field/system value.</summary>
    private async Task Source(JsonObject a, JsonObject o, string key, Scope c, FieldDef? target, CancellationToken ct)
    {
        var mode = Js.Str(a, "mode") ?? "value";
        o["mode"] = mode;
        switch (mode)
        {
            case "value":
                if (target is null) { o["value"] = a["value"]?.DeepClone(); break; }
                var (value, error) = await CheckValue(target, a["value"], ct);
                if (error is not null) c.E.Add(key, error);
                o["value"] = value;
                break;
            case "template":
                var template = Js.Str(a, "template");
                if (string.IsNullOrWhiteSpace(template)) { c.E.Add(key, "متن قالب را بنویسید."); break; }
                if (template.Length > 4000) c.E.Add(key, "قالب حداکثر ۴۰۰۰ نویسه است.");
                if (target is not null && !FormsBridge.IsTextLike(target)) c.E.Add(key, $"قالب متنی فقط برای فیلدهای متنی است؛ «{target.Label}» از نوع {FormsBridge.TypeLabel(target.Type)} است.");
                Placeholders(template, key, c);
                o["template"] = template;
                break;
            case "expression":
                var expr = Js.Str(a, "expression");
                if (string.IsNullOrWhiteSpace(expr)) { c.E.Add(key, "عبارت را بنویسید."); break; }
                if (expr.Length > 2000) c.E.Add(key, "عبارت حداکثر ۲۰۰۰ نویسه است.");
                else if (expressions.SyntaxError(expr) is { } syntax) c.E.Add(key, "خطای نگارشی در عبارت: " + syntax);
                o["expression"] = expr;
                break;
            case "field":
                var source = Js.Str(a, "source");
                if (string.IsNullOrWhiteSpace(source)) { c.E.Add(key, "فیلد مبدأ را انتخاب کنید."); break; }
                var sourceKey = source.StartsWith("previous.", StringComparison.Ordinal) ? source["previous.".Length..] : source;
                if (source.StartsWith("previous.", StringComparison.Ordinal) && !TriggerTypes.FromHistory(c.Trigger.Type))
                    c.E.Add(key, "مقدار پیشین فقط برای محرک‌های ثبت، ویرایش و تغییر وضعیت معنا دارد.");
                if (sourceKey.StartsWith('$'))
                {
                    if (!RuleContext.SystemSources.Contains(sourceKey) || (sourceKey != source && sourceKey != "$status")) c.E.Add(key, $"مبدأ «{source}» شناخته نیست.");
                    if (sourceKey == "$actor" && c.Trigger.Type == TriggerTypes.Schedule) c.E.Add(key, "در زمان‌بندی کسی رویداد را نساخته است؛ «انجام‌دهنده» در دسترس نیست.");
                }
                else if (c.Field(sourceKey) is not { } sf) c.E.Add(key, $"فیلد «{sourceKey}» در فرم نیست.");
                else if (c.SensitiveForAuthor(sf)) c.E.Add(key, $"نویسندهٔ قاعده اجازهٔ دیدن {Scope.SensitiveLabel(sf)} را ندارد.");
                else if (c.HiddenForAuthor(sf)) c.E.Add(key, $"فیلد «{sf.Label}» برای نویسندهٔ قاعده پنهان است.");
                o["source"] = source;
                break;
            default:
                c.E.Add(key, "روش مقداردهی شناخته نیست.");
                break;
        }
    }

    private static void Placeholders(string? template, string key, Scope c)
    {
        foreach (var p in RuleContext.UnknownPlaceholders(template, c.Exists))
            c.E.Add(key, $"جای‌نگهدار {{{{{p}}}}} شناخته نیست.");
        if (Regex.IsMatch(template ?? "", @"\{\{\s*previous\.") && !TriggerTypes.FromHistory(c.Trigger.Type))
            c.E.Add(key, "مقدار پیشین ({{previous.…}}) فقط برای محرک‌های ثبت، ویرایش و تغییر وضعیت معنا دارد.");
        if (Regex.IsMatch(template ?? "", @"\{\{\s*\$comment\s*\}\}") && c.Trigger.Type != TriggerTypes.Commented)
            c.E.Add(key, "{{$comment}} فقط در قاعده‌های «نظر تازه» معنا دارد.");
    }

    /// <summary>A fixed value fits the field: numbers, options, dates, people that exist.</summary>
    private async Task<(JsonNode? Value, string? Error)> CheckValue(FieldDef f, JsonNode? raw, CancellationToken ct)
    {
        var v = FormsBridge.Normalize(f, raw);
        if (v is null) return (null, null);
        var label = f.Label;
        switch (f.Type)
        {
            case "number" or "currency" or "percent" or "rating" or "slider":
                return v is JsonValue n && n.GetValueKind() == JsonValueKind.Number ? (v, null) : (null, $"مقدار «{label}» باید عدد باشد.");
            case "checkbox" or "switch":
                return v is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? (v, null) : (null, $"مقدار «{label}» باید بله یا خیر باشد.");
            case "select" or "radio":
            {
                var s = Js.Text(v);
                if (s is null) return (null, $"مقدار «{label}» باید یکی از گزینه‌ها باشد.");
                if (f.HasStaticOptions && f.Options!.All(o => o.Value != s)) return (null, $"«{s}» از گزینه‌های «{label}» نیست.");
                return (JsonValue.Create(s), null);
            }
            case "multiselect" or "checkboxes":
            {
                if (v is not JsonArray items) return (null, $"مقدار «{label}» باید فهرستی از گزینه‌ها باشد.");
                foreach (var s in items.Select(Js.Text))
                    if (s is null || f.HasStaticOptions && f.Options!.All(o => o.Value != s)) return (null, $"«{s}» از گزینه‌های «{label}» نیست.");
                return (v, null);
            }
            case "date":
                return Js.Text(v) is { } d && FormsBridge.IsIsoDate(d) ? (v, null) : (null, $"تاریخ «{label}» درست نیست (مثل ۱۴۰۵/۰۹/۱۰).");
            case "datetime":
                return Js.Text(v) is { } dt && FormsBridge.IsIsoDateTime(dt) ? (v, null) : (null, $"تاریخ و ساعت «{label}» درست نیست.");
            case "time":
                return Js.Text(v) is { } tm && Regex.IsMatch(tm, @"^\d{2}:\d{2}$") ? (v, null) : (null, $"ساعت «{label}» درست نیست (مثل ۰۸:۳۰).");
            case "user" or "group" or "orgUnit":
                return await Principals(f, v is JsonObject ? new JsonArray(v.DeepClone()) : null, single: true, ct);
            case "users":
                return await Principals(f, v as JsonArray, single: false, ct);
            default:
                return v is JsonValue or JsonObject ? (v, null) : (null, $"مقدار «{label}» درست نیست.");
        }
    }

    private async Task<(JsonNode? Value, string? Error)> Principals(FieldDef f, JsonArray? items, bool single, CancellationToken ct)
    {
        if (items is null) return (null, $"مقدار «{f.Label}» درست نیست.");
        var type = f.Type switch { "group" => "group", "orgUnit" => "org_unit", _ => "user" };
        var ids = items.Select(Js.Id).ToList();
        if (ids.Any(x => x is null)) return (null, $"مقدار «{f.Label}» درست نیست.");
        var names = await Names(type, ids.Select(x => x!.Value).ToArray(), ct);
        if (names.Count != ids.Distinct().Count()) return (null, $"مورد انتخاب‌شده برای «{f.Label}» پیدا نشد.");
        var list = ids.Select(x => (JsonNode?)new JsonObject { ["type"] = type, ["id"] = x!.Value.ToString(), ["name"] = names[x.Value] }).ToArray();
        return single ? (list[0], null) : (new JsonArray(list), null);
    }

    /// <summary>Display names of existing (active) people, groups or units.</summary>
    private async Task<Dictionary<Guid, string>> Names(string type, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var sql = type switch
        {
            "group" => "select id, name from iam.groups where id = any(@ids) and deleted_at is null",
            "org_unit" => "select id, name from iam.org_units where id = any(@ids) and deleted_at is null",
            _ => "select id, display_name from iam.users where id = any(@ids) and deleted_at is null and status = 'active'",
        };
        return (await db.Query<(Guid Id, string Name)>(sql, new { ids }, ct)).ToDictionary(x => x.Id, x => x.Name);
    }

    // ---------------------------------------------------------------------------------- setField

    private async Task<JsonObject?> SetField(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        var field = Js.Str(a, "field");
        if (string.IsNullOrWhiteSpace(field)) { c.E.Add(key, "فیلدی را که تغییر می‌کند انتخاب کنید."); return null; }
        var o = new JsonObject { ["field"] = field };
        if (field == "$status")
        {
            var v = Js.Text(a["value"]);
            if ((Js.Str(a, "mode") ?? "value") != "value" || v is not ("submitted" or "archived"))
                c.E.Add(key, "وضعیت رکورد فقط «ثبت‌شده» یا «بایگانی» می‌شود.");
            o["mode"] = "value";
            o["value"] = v;
            return o;
        }
        if (c.Field(field) is not { } f) { c.E.Add(key, c.Form is null ? "قاعدهٔ همهٔ فرم‌ها فقط وضعیت رکورد را تغییر می‌دهد." : $"فیلد «{field}» در فرم نیست."); return null; }
        if (FormsBridge.IsComputed(f)) c.E.Add(key, $"«{f.Label}» محاسباتی است و تغییر داده نمی‌شود.");
        else if (FormsBridge.IsFileOrGrid(f)) c.E.Add(key, $"فیلد «{f.Label}» ({FormsBridge.TypeLabel(f.Type)}) را اتوماسیون تغییر نمی‌دهد.");
        else if (f.Type == "hidden" && !c.System) c.E.Add(key, $"فیلد پنهان «{f.Label}» فقط در اجرا با هویت سامانه تغییر می‌کند.");
        else if (!c.System && c.FieldAccess.GetValueOrDefault(f.Key) is "readonly" or "hidden") c.E.Add(key, $"«{f.Label}» برای نویسندهٔ قاعده فقط‌خواندنی است.");
        await Source(a, o, key, c, f, ct);
        return o;
    }

    // ---------------------------------------------------------------------------------- notify

    /// <summary>watchers: the record's watchers who can read it (forms collaboration), as the rule's identity may know them.</summary>
    public static readonly string[] SpecialRecipients = ["owner", "creator", "actor", "unitManager", "ownerManager", "watchers"];

    private async Task<JsonObject?> Notify(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        var users = Js.Ids(a["users"]);
        var groups = Js.Ids(a["groups"]);
        var fields = Js.StrList(a["fields"]).Distinct().ToList();
        var special = Js.StrList(a["special"]).Distinct().ToList();
        var userNames = await Names("user", [.. users], ct);
        if (userNames.Count != users.Count) c.E.Add(key, "یکی از کاربران گیرنده پیدا نشد یا غیرفعال است.");
        var groupNames = await Names("group", [.. groups], ct);
        if (groupNames.Count != groups.Count) c.E.Add(key, "یکی از گروه‌های گیرنده پیدا نشد.");
        foreach (var f in fields)
        {
            if (c.Field(f) is not { } fd) c.E.Add(key, $"فیلد «{f}» در فرم نیست.");
            else if (!FormsBridge.IsPrincipal(fd)) c.E.Add(key, $"«{fd.Label}» از نوع کاربر، گروه یا واحد نیست.");
            else if (c.SensitiveForAuthor(fd) || c.HiddenForAuthor(fd)) c.E.Add(key, $"نویسندهٔ قاعده اجازهٔ دیدن فیلد «{fd.Label}» را ندارد.");
        }
        foreach (var sp in special.Where(x => !SpecialRecipients.Contains(x))) c.E.Add(key, $"گیرندهٔ «{sp}» شناخته نیست.");
        if (special.Contains("actor") && c.Trigger.Type == TriggerTypes.Schedule) c.E.Add(key, "در زمان‌بندی کسی رویداد را نساخته است؛ «انجام‌دهنده» گیرنده نمی‌شود.");
        if (users.Count + groups.Count + fields.Count + special.Count == 0) c.E.Add(key, "دست‌کم یک گیرنده انتخاب کنید.");
        var title = Js.Str(a, "title")?.Trim();
        var body = Js.Str(a, "body")?.Trim();
        if (string.IsNullOrWhiteSpace(title)) c.E.Add(key, "عنوان اعلان لازم است.");
        else if (title.Length > 200) c.E.Add(key, "عنوان اعلان حداکثر ۲۰۰ نویسه است.");
        if (body is { Length: > 2000 }) c.E.Add(key, "متن اعلان حداکثر ۲۰۰۰ نویسه است.");
        Placeholders(title, key, c);
        Placeholders(body, key, c);
        return new JsonObject
        {
            ["users"] = new JsonArray(users.Where(userNames.ContainsKey).Select(u => (JsonNode?)new JsonObject { ["type"] = "user", ["id"] = u.ToString(), ["name"] = userNames[u] }).ToArray()),
            ["groups"] = new JsonArray(groups.Where(groupNames.ContainsKey).Select(g => (JsonNode?)new JsonObject { ["type"] = "group", ["id"] = g.ToString(), ["name"] = groupNames[g] }).ToArray()),
            ["fields"] = new JsonArray(fields.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
            ["special"] = new JsonArray(special.Where(SpecialRecipients.Contains).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["title"] = title,
            ["body"] = body,
        };
    }

    // ---------------------------------------------------------------------------------- comment

    private async Task<JsonObject?> Comment(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        var body = Js.Str(a, "body")?.Trim();
        if (string.IsNullOrWhiteSpace(body)) c.E.Add(key, "متن نظر را بنویسید.");
        else if (body.Length > 4000) c.E.Add(key, "نظر حداکثر ۴۰۰۰ نویسه است.");
        Placeholders(body, key, c);
        if (c.Form is not null && !c.System && !(await access.Effective(c.Author, c.Form.SecurableId, ct)).Has(Perm.Comment))
            c.E.Add(key, "نویسندهٔ قاعده اجازهٔ نوشتن نظر در این فرم را ندارد.");
        return new JsonObject { ["body"] = body };
    }

    // ---------------------------------------------------------------------------------- mappings (startProcess, createRecord)

    private async Task<JsonArray> Mapping(JsonObject a, string key, Scope c, ParsedSchema? target, string targetLabel, CancellationToken ct)
    {
        var result = new JsonArray();
        var list = a["mapping"] as JsonArray ?? [];
        if (list.Count > 60) c.E.Add(key, "حداکثر ۶۰ نگاشت مجاز است.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.Take(60))
        {
            if (item is not JsonObject m) { c.E.Add(key, "نگاشت درست نیست."); continue; }
            var to = Js.Str(m, "target")?.Trim();
            if (string.IsNullOrWhiteSpace(to)) { c.E.Add(key, $"{targetLabel} مقصد نگاشت را انتخاب کنید."); continue; }
            if (!seen.Add(to)) { c.E.Add(key, $"«{to}» دو بار نگاشت شده است."); continue; }
            FieldDef? tf = null;
            if (target is not null)
            {
                tf = target.Field(to);
                if (tf is null) { c.E.Add(key, $"فیلد «{to}» در فرم مقصد نیست."); continue; }
                if (FormsBridge.IsComputed(tf) || FormsBridge.IsFileOrGrid(tf)) { c.E.Add(key, $"فیلد «{tf.Label}» در فرم مقصد مقدار نمی‌گیرد."); continue; }
            }
            else if (!JsonVars.IsIdentifier(to)) { c.E.Add(key, $"نام متغیر «{to}» باید با حرف لاتین شروع شود و فقط حرف و عدد داشته باشد."); continue; }
            var o = new JsonObject { ["target"] = to };
            await Source(m, o, key, c, tf, ct);
            result.Add(o);
        }
        return result;
    }

    // ---------------------------------------------------------------------------------- startProcess

    private async Task<JsonObject?> StartProcess(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        var processKey = Js.Str(a, "processKey")?.Trim();
        if (string.IsNullOrWhiteSpace(processKey)) { c.E.Add(key, "فرایندی را که شروع می‌شود انتخاب کنید."); return null; }
        var p = await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where key = @processKey and deleted_at is null", new { processKey }, ct);
        if (p is null) c.E.Add(key, $"فرایند «{processKey}» پیدا نشد.");
        else if (p.Status != "published" || p.CurrentVersion is null) c.E.Add(key, $"فرایند «{p.Name}» هنوز منتشر نشده است.");
        else if (!c.System && !await access.Has(c.Author, p.SecurableId, Perm.StartProcess, ct)) c.E.Add(key, $"نویسندهٔ قاعده اجازهٔ شروع فرایند «{p.Name}» را ندارد.");
        var businessKey = Js.Str(a, "businessKey")?.Trim();
        if (businessKey is { Length: > 300 }) c.E.Add(key, "کلید کسب‌وکار حداکثر ۳۰۰ نویسه است.");
        Placeholders(businessKey, key, c);
        return new JsonObject
        {
            ["processKey"] = processKey,
            ["processName"] = p?.Name,
            ["businessKey"] = string.IsNullOrWhiteSpace(businessKey) ? null : businessKey,
            ["mapping"] = await Mapping(a, key, c, null, "متغیر", ct),
        };
    }

    // ---------------------------------------------------------------------------------- createRecord

    private async Task<JsonObject?> CreateRecord(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        FormRow? target = null;
        if (Guid.TryParse(Js.Str(a, "formId"), out var fid)) target = await forms.Form(fid, ct);
        else if (Js.Str(a, "formKey") is { Length: > 0 } fk) target = await forms.FormByKey(fk.Trim(), ct);
        if (target is null) { c.E.Add(key, "فرمی که رکورد در آن ساخته می‌شود پیدا نشد."); return null; }
        var perms = c.System ? Perms.All : await access.Effective(c.Author, target.SecurableId, ct);
        if (!perms.Has(Perm.BrowseStructure) && !c.System) { c.E.Add(key, "فرمی که رکورد در آن ساخته می‌شود پیدا نشد."); return null; }
        if (target.CurrentVersion is null) c.E.Add(key, $"فرم «{target.Title}» هنوز منتشر نشده است.");
        else if (!c.System && (!perms.Has(Perm.AddItems) || target.LiveSettings.ItemEdit == "none" && !perms.Has(Perm.ManageLists)))
            c.E.Add(key, $"نویسندهٔ قاعده اجازهٔ ثبت در فرم «{target.Title}» را ندارد.");
        var schema = target.CurrentVersion is null ? null : await forms.Current(target, ct);
        var mapping = schema is null ? [] : await Mapping(a, key, c, schema, "فیلد", ct);
        if (mapping.Count == 0 && schema is not null) c.E.Add(key, "دست‌کم یک فیلد فرم مقصد را مقداردهی کنید.");
        return new JsonObject { ["formId"] = target.Id.ToString(), ["formKey"] = target.Key, ["formTitle"] = target.Title, ["mapping"] = mapping };
    }

    // ---------------------------------------------------------------------------------- webhook

    private async Task<JsonObject?> Webhook(JsonObject a, string key, string actionId, Scope c, CancellationToken ct)
    {
        var url = Js.Str(a, "url")?.Trim();
        if (WebhookSender.CheckUrl(url, await webhooks.AllowedHosts(ct)) is { } bad) c.E.Add(key, bad);
        var fields = a["fields"] is JsonArray ? Js.StrList(a["fields"]).Distinct().ToList() : null;
        foreach (var f in fields ?? [])
        {
            if (c.Field(f) is not { } fd) c.E.Add(key, $"فیلد «{f}» در فرم نیست.");
            else if (fd.Sensitive) c.E.Add(key, $"فیلد حساس «{fd.Label}» هرگز به وب‌هوک فرستاده نمی‌شود.");
            else if (fd.Access?.HiddenFor.Count > 0) c.E.Add(key, $"فیلد «{fd.Label}» برای برخی افراد پنهان است و به بیرون فرستاده نمی‌شود.");
            else if (c.HiddenForAuthor(fd)) c.E.Add(key, $"فیلد «{fd.Label}» برای نویسندهٔ قاعده پنهان است.");
        }
        var headers = new JsonObject();
        if (a["headers"] is JsonObject h)
            foreach (var (name, value) in h)
            {
                var text = Js.Text(value) ?? "";
                if (!WebhookSender.HeaderName().IsMatch(name) || WebhookSender.ReservedHeaders.Contains(name)) c.E.Add(key, $"نام سرآیند «{name}» پذیرفته نیست.");
                else if (text.Length > 500) c.E.Add(key, $"مقدار سرآیند «{name}» حداکثر ۵۰۰ نویسه است.");
                else headers[name] = text;
            }
        JsonObject? secret = null;
        if (a["secretHeader"] is JsonObject sh && Js.Str(sh, "name") is { Length: > 0 } secretName)
        {
            var value = Js.Str(sh, "value") ?? "";
            string? stored = null;
            if (!WebhookSender.HeaderName().IsMatch(secretName) || WebhookSender.ReservedHeaders.Contains(secretName)) c.E.Add(key, $"نام سرآیند «{secretName}» پذیرفته نیست.");
            else if (value == WebhookSender.Mask)
            {
                // the stored secret goes only where it was typed for: the same action, scheme, host and port, and header
                var old = c.Existing?.Actions.OfType<JsonObject>().FirstOrDefault(x => Js.Str(x, "id") == actionId);
                var oldSecret = old?["secretHeader"] as JsonObject;
                stored = oldSecret is null ? null : Js.Str(oldSecret, "value");
                if (stored is null) c.E.Add(key, "مقدار محرمانهٔ سرآیند را دوباره وارد کنید.");
                else if (!SameDestination(Js.Str(old, "url"), url) || !string.Equals(Js.Str(oldSecret, "name"), secretName, StringComparison.OrdinalIgnoreCase))
                {
                    stored = null;
                    c.E.Add(key, "نشانی مقصد یا نام سرآیند محرمانه تغییر کرده است؛ مقدار محرمانهٔ سرآیند را دوباره وارد کنید.");
                }
            }
            else if (value.Length is 0 or > 2000) c.E.Add(key, "مقدار محرمانهٔ سرآیند را وارد کنید (حداکثر ۲۰۰۰ نویسه).");
            else if (!webhooks.CanEncrypt) c.E.Add(key, "کلید رمزنگاری سامانه تنظیم نشده است؛ مقدار محرمانه ذخیره نمی‌شود.");
            else stored = webhooks.Encrypt(value);
            secret = new JsonObject { ["name"] = secretName, ["value"] = stored };
        }
        return new JsonObject
        {
            ["url"] = url,
            ["fields"] = fields is null ? null : new JsonArray(fields.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
            ["headers"] = headers,
            ["secretHeader"] = secret,
            ["includePrevious"] = Js.Bool(a, "includePrevious"),
        };
    }

    /// <summary>The same scheme, host and port (the path may change: the secret still goes to the same service).</summary>
    private static bool SameDestination(string? before, string? after) =>
        Uri.TryCreate(before?.Trim(), UriKind.Absolute, out var a) && Uri.TryCreate(after?.Trim(), UriKind.Absolute, out var b)
        && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    // ---------------------------------------------------------------------------------- setOwner

    private async Task<JsonObject?> SetOwner(JsonObject a, string key, Scope c, CancellationToken ct)
    {
        var source = Js.Str(a, "source") ?? "user";
        var o = new JsonObject { ["source"] = source };
        switch (source)
        {
            case "field":
                var field = Js.Str(a, "field");
                if (field is null || c.Field(field) is not { } f) c.E.Add(key, "فیلد کاربری که مالک می‌شود را انتخاب کنید.");
                else if (f.Type != "user") c.E.Add(key, $"«{f.Label}» فیلد کاربر نیست.");
                else if (c.SensitiveForAuthor(f) || c.HiddenForAuthor(f)) c.E.Add(key, $"نویسندهٔ قاعده اجازهٔ دیدن فیلد «{f.Label}» را ندارد.");
                o["field"] = field;
                break;
            case "user":
                var id = Js.Id(a["user"]);
                var names = id is { } u ? await Names("user", [u], ct) : [];
                if (id is null || names.Count == 0) c.E.Add(key, "کاربری که مالک می‌شود پیدا نشد یا غیرفعال است.");
                else o["user"] = new JsonObject { ["type"] = "user", ["id"] = id.Value.ToString(), ["name"] = names[id.Value] };
                break;
            case "creator":
                break;
            case "actor":
                if (c.Trigger.Type == TriggerTypes.Schedule) c.E.Add(key, "در زمان‌بندی کسی رویداد را نساخته است؛ «انجام‌دهنده» مالک نمی‌شود.");
                break;
            default:
                c.E.Add(key, "مالک تازه را مشخص کنید.");
                break;
        }
        return o;
    }
}
