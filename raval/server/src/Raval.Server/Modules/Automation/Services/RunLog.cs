using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

public sealed record RunFilter(Guid? WorkspaceId, Guid? RuleId, Guid? FormId, Guid? RecordId, string? Status, DateTime? From, DateTime? To, int Page = 1, int PageSize = 50);

/// <summary>
/// The run log, trimmed like everything else: a person sees runs of rules they may read (ViewItems on the rule) and
/// only runs about records they may read — the forms module's own predicate, ViewItems for records in use and
/// DeleteItems for records in the recycle bin — so counts and lists never reveal a record they cannot read.
/// Records a run created elsewhere are named only when readable too.
/// </summary>
public sealed class RunLog(Db db, AccessService access, FormsBridge forms)
{
    private sealed class RuleBrief
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public Guid? FormId { get; set; }
        public Guid SecurableId { get; set; }
        public string Name { get; set; } = "";
    }

    /// <summary>Rules of a workspace (or one rule) the person may read the runs of.</summary>
    private async Task<List<RuleBrief>> ReadableRules(UserContext who, Guid? workspaceId, Guid? ruleId, Guid? formId, CancellationToken ct)
    {
        var rules = await db.Query<RuleBrief>("""
            select id, workspace_id, form_id, securable_id, name from auto.rules
            where (@workspaceId::uuid is null or workspace_id = @workspaceId) and (@ruleId::uuid is null or id = @ruleId)
              and (@formId::uuid is null or form_id = @formId)
            """, new { workspaceId, ruleId, formId }, ct);
        var result = new List<RuleBrief>();
        foreach (var r in rules)
            if (await access.Has(who, r.SecurableId, Perm.ViewItems, ct)) result.Add(r);
        return result;
    }

    /// <summary>SQL over r (forms.records, joined with its securable) true for records the person may read, for the forms involved.</summary>
    public async Task<string> Visibility(UserContext who, IEnumerable<Guid> formIds, DynamicParameters args, CancellationToken ct)
    {
        var parts = new List<string>();
        var i = 0;
        foreach (var fid in formIds.Distinct())
        {
            var form = await forms.Form(fid, ct);
            if (form is null) continue;
            var current = await forms.Current(form, ct);
            var view = await forms.Predicate(who, form, current, Perm.ViewItems, args, ct);
            var bin = await forms.Predicate(who, form, current, Perm.DeleteItems, args, ct);
            var p = $"vf{i++}";
            args.Add(p, fid);
            parts.Add($"(r.form_id = @{p} and ((r.deleted_at is null and {view}) or (r.deleted_at is not null and {bin})))");
        }
        return parts.Count == 0 ? "false" : "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>Forms whose records the runs of these rules can be about.</summary>
    private async Task<List<Guid>> FormsOf(IEnumerable<RuleBrief> rules, CancellationToken ct)
    {
        var list = rules.ToList();
        var ids = list.Where(r => r.FormId is not null).Select(r => r.FormId!.Value).ToHashSet();
        var workspaces = list.Where(r => r.FormId is null).Select(r => r.WorkspaceId).Distinct().ToArray();
        if (workspaces.Length > 0)
            ids.UnionWith(await db.Query<Guid>("select id from forms.forms where workspace_id = any(@workspaces)", new { workspaces }, ct));
        return ids.ToList();
    }

    private const string RunSelect = $"""
        select {RunRow.Columns}, rl.name as rule_name, f.title as form_title, r.number as record_number, r.title as record_title,
               (r.deleted_at is not null) as record_deleted, r.form_version as record_form_version, u.display_name as actor_name
        from auto.runs ru
        join auto.rules rl on rl.id = ru.rule_id
        join forms.records r on r.id = ru.record_id
        join forms.forms f on f.id = ru.form_id
        {FormsBridge.SecurableJoin}
        left join iam.users u on u.id = ru.actor_id
        """;

    public async Task<JsonObject> List(UserContext who, RunFilter f, CancellationToken ct)
    {
        who.Require();
        var rules = await ReadableRules(who, f.WorkspaceId, f.RuleId, f.FormId, ct);
        var page = Math.Max(1, f.Page);
        var size = Math.Clamp(f.PageSize, 1, 200);
        if (rules.Count == 0) return new JsonObject { ["items"] = new JsonArray(), ["total"] = 0, ["page"] = page, ["pageSize"] = size };
        var args = new DynamicParameters();
        var visible = await Visibility(who, await FormsOf(rules, ct), args, ct);
        args.Add("rules", rules.Select(r => r.Id).ToArray());
        args.Add("record", f.RecordId);
        args.Add("status", string.IsNullOrWhiteSpace(f.Status) ? null : f.Status);
        args.Add("from", f.From);
        args.Add("to", f.To);
        args.Add("limit", size);
        args.Add("offset", (page - 1) * size);
        const string where = """
            ru.rule_id = any(@rules) and (@record::uuid is null or ru.record_id = @record) and (@status::text is null or ru.status = @status)
              and (@from::timestamptz is null or ru.created_at >= @from) and (@to::timestamptz is null or ru.created_at < @to)
            """;
        var total = await db.Scalar<long>($"""
            select count(*) from auto.runs ru join forms.records r on r.id = ru.record_id {FormsBridge.SecurableJoin}
            where {where} and {visible}
            """, args, ct);
        var items = await db.Rows($"{RunSelect} where {where} and {visible} order by ru.created_at desc, ru.id desc limit @limit offset @offset", args, ct);
        var hidden = new Dictionary<(Guid, int), HashSet<string>>();
        foreach (var item in items) await Present(who, item, ct, hidden);
        return new JsonObject { ["items"] = new JsonArray(items.Select(x => (JsonNode?)x).ToArray()), ["total"] = total, ["page"] = page, ["pageSize"] = size };
    }

    public async Task<JsonObject> One(UserContext who, Guid runId, CancellationToken ct)
    {
        who.Require();
        var ruleId = await db.Scalar<Guid?>("select rule_id from auto.runs where id = @runId", new { runId }, ct) ?? throw ApiException.NotFound("اجرا پیدا نشد.");
        var rules = await ReadableRules(who, null, ruleId, null, ct);
        if (rules.Count == 0) throw ApiException.NotFound("اجرا پیدا نشد.");
        var args = new DynamicParameters();
        var visible = await Visibility(who, await FormsOf(rules, ct), args, ct);
        args.Add("runId", runId);
        var row = await db.Row($"{RunSelect} where ru.id = @runId and {visible}", args, ct) ?? throw ApiException.NotFound("اجرا پیدا نشد.");
        await Present(who, row, ct, []);
        return row;
    }

    /// <summary>Runs that were about a record or touched it (created it, changed it, commented on it) — for the record page.
    /// Whoever may read the record sees them (rule names included), as they see its history; the details of a run (its
    /// error, what each action reported: hosts, other forms, counts of people) only people who may read the rule's run log.</summary>
    public async Task<List<JsonObject>> ForRecord(UserContext who, Guid recordId, CancellationToken ct)
    {
        who.Require();
        var row = await forms.Record(recordId, null, lockRow: false, ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        var form = await forms.Form(row.FormId, ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        if (!await forms.CanRead(who, form, await forms.Current(form, ct), row, null, ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
        var items = await db.Rows($"""
            select ru.id, ru.rule_id, rl.name as rule_name, rl.securable_id as rule_securable_id, ru.trigger, ru.status, ru.skip_code, ru.error,
                   ru.actions, ru.depth, ru.created_at, ru.finished_at, ru.duration_ms, u.display_name as actor_name, (ru.record_id = @recordId) as about_record
            from auto.runs ru join auto.rules rl on rl.id = ru.rule_id left join iam.users u on u.id = ru.actor_id
            where ru.record_id = @recordId or ru.id in (select run_id from auto.produced where record_id = @recordId)
            order by ru.created_at desc, ru.id desc limit 100
            """, new { recordId }, ct);
        var logReaders = new Dictionary<Guid, bool>();
        foreach (var item in items)
        {
            if (item["aboutRecord"]?.GetValue<bool>() != true)
            {
                // a run about another record: only what it did to this one (nothing about the other record)
                item["error"] = null;
                item["skipCode"] = null;
                item["actions"] = new JsonArray((item["actions"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(a => Js.Str(a, "recordId") == recordId.ToString()).Select(a => (JsonNode?)a.DeepClone()).ToArray());
            }
            if (Guid.TryParse(Js.Str(item, "ruleSecurableId"), out var sid))
            {
                if (!logReaders.TryGetValue(sid, out var reads)) logReaders[sid] = reads = await access.Has(who, sid, Perm.ViewItems, ct);
                if (!reads)
                {
                    // the rule's details are for its run log's readers: the outcome only
                    if (item["error"] is not null) item["error"] = Js.Str(item, "status") == "failed" ? FailedForReaders : null;
                    foreach (var a in (item["actions"] as JsonArray ?? []).OfType<JsonObject>()) a.Remove("message");
                }
            }
            item.Remove("ruleSecurableId");
            await Present(who, item, ct, []);
        }
        return items;
    }

    /// <summary>What a record's reader who may not read the rule's run log learns of a failed run.</summary>
    public const string FailedForReaders = "اجرای این قاعده با خطا روبه‌رو شد؛ جزئیات را مدیران قاعده در گزارش اجرا می‌بینند.";

    /// <summary>Trigger label, the event's changed fields the person may know of, and records created elsewhere named
    /// only when the person may read them.</summary>
    private async Task Present(UserContext who, JsonObject item, CancellationToken ct, Dictionary<(Guid, int), HashSet<string>> hiddenCache)
    {
        if (Js.Str(item, "trigger") is { } t) item["triggerLabel"] = TriggerTypes.Labels.GetValueOrDefault(t, t);
        // the record's history leaves out changes of fields hidden from the person: so does the event of a run
        if (item["event"] is JsonObject ev && ev["fields"] is JsonArray changed && changed.Count > 0 && Guid.TryParse(Js.Str(item, "formId"), out var fid))
        {
            var hidden = await HiddenFields(who, fid, Js.Int(item, "recordFormVersion"), hiddenCache, ct);
            if (hidden.Count > 0)
                ev["fields"] = new JsonArray(changed.Where(k => !hidden.Contains(Js.Text(k) ?? "")).Select(k => k?.DeepClone()).ToArray());
        }
        item.Remove("recordFormVersion");
        if (item["actions"] is not JsonArray actions) return;
        foreach (var a in actions.OfType<JsonObject>())
        {
            if (!Guid.TryParse(Js.Str(a, "recordId"), out var rid)) continue;
            var target = await forms.Record(rid, null, lockRow: false, ct);
            var form = target is null ? null : await forms.Form(target.FormId, ct);
            if (target is not null && form is not null && await forms.CanRead(who, form, await forms.Current(form, ct), target, null, ct))
            {
                a["recordNumber"] = target.Number;
                a["recordTitle"] = target.Title;
            }
            else
            {
                a.Remove("recordId");
                a.Remove("formId");
            }
        }
    }

    /// <summary>Fields hidden from the person on a record of this form version (its rules and the current version's).</summary>
    private async Task<HashSet<string>> HiddenFields(UserContext who, Guid formId, int? version, Dictionary<(Guid, int), HashSet<string>> cache, CancellationToken ct)
    {
        if (cache.TryGetValue((formId, version ?? 0), out var hit)) return hit;
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (await forms.Form(formId, ct) is { } form && form.CurrentVersion is not null)
        {
            var current = await forms.Current(form, ct);
            var schema = version is { } v ? await forms.Version(formId, v, ct) ?? current : current;
            foreach (var (key, access) in await forms.FieldAccess(who, schema, current, ct))
                if (access == "hidden") result.Add(key);
        }
        return cache[(formId, version ?? 0)] = result;
    }

    /// <summary>Per rule over the last 30 days, counted over readable records only: last run, failures (7 days), runs (24 hours).</summary>
    public async Task<Dictionary<Guid, JsonObject>> Stats(UserContext who, IReadOnlyList<(Guid Id, Guid WorkspaceId, Guid? FormId)> rules, CancellationToken ct)
    {
        var result = new Dictionary<Guid, JsonObject>();
        if (rules.Count == 0) return result;
        var args = new DynamicParameters();
        var visible = await Visibility(who, await FormsOf(rules.Select(r => new RuleBrief { Id = r.Id, WorkspaceId = r.WorkspaceId, FormId = r.FormId }), ct), args, ct);
        args.Add("rules", rules.Select(r => r.Id).ToArray());
        var rows = await db.Rows($"""
            select ru.rule_id,
                   count(*) filter (where ru.status = 'failed' and ru.created_at > now() - interval '7 days') as failures,
                   count(*) filter (where ru.created_at > now() - interval '1 day' and ru.status <> 'skipped') as runs24h,
                   (array_agg(ru.status order by ru.created_at desc, ru.id desc))[1] as last_status,
                   max(ru.created_at) as last_at
            from auto.runs ru join forms.records r on r.id = ru.record_id {FormsBridge.SecurableJoin}
            where ru.rule_id = any(@rules) and ru.created_at > now() - interval '30 days' and {visible}
            group by ru.rule_id
            """, args, ct);
        foreach (var r in rows)
            if (Guid.TryParse(Js.Str(r, "ruleId"), out var id)) result[id] = r;
        return result;
    }
}
