using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Automation.Services;

/// <summary>When a "daily or weekly at a Tehran time" schedule runs next.</summary>
public static class ScheduleCalc
{
    /// <summary>The first occurrence strictly after <paramref name="afterUtc"/> (UTC).</summary>
    public static DateTime Next(ScheduleDef s, DateTime afterUtc)
    {
        var local = Jalali.ToTehran(afterUtc);
        for (var i = 0; i <= 8; i++)
        {
            var day = local.Date.AddDays(i);
            var at = day + s.Time.ToTimeSpan();
            if (at <= local) continue;
            var weekday = ((int)day.DayOfWeek + 1) % 7; // 0 = Saturday, as env.weekday
            if (s.Frequency == "weekly" && !s.Weekdays.Contains(weekday)) continue;
            return Jalali.FromTehran(at);
        }
        return afterUtc.AddDays(1); // weekly without days: the validator does not let it through
    }

    public static string SlotKey(DateTime slotUtc) => "s:" + slotUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmm'Z'", CultureInfo.InvariantCulture);

    /// <summary>«هر روز ساعت ۰۸:۳۰» / «شنبه و دوشنبه ساعت ۰۸:۳۰» for lists.</summary>
    public static string Describe(ScheduleDef s)
    {
        string[] days = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];
        var time = PersianText.ToPersianDigits(s.Time.ToString("HH:mm", CultureInfo.InvariantCulture));
        return s.Frequency == "weekly" && s.Weekdays.Count > 0
            ? $"{string.Join("، ", s.Weekdays.Select(d => days[d]))} ساعت {time}"
            : $"هر روز ساعت {time}";
    }
}

/// <summary>
/// Schedule triggers («automation.schedule», every minute): a rule whose next occurrence has come runs over the
/// records of its form that match its condition AND that its identity may read — the condition and the forms
/// module's row security are both compiled into the SQL. Large sets are handled a batch a minute (records already
/// queued for the occurrence are not selected again); the next occurrence is set when a batch comes back short.
/// </summary>
public sealed class Scheduler(Db db, RunQueue runs, SettingsService settings, FormsBridge forms, AccessService access, Identities identities,
    RuleConditions conditions, ILogger<Scheduler> log)
{
    public async Task<int> RunDue(CancellationToken ct)
    {
        var s = await settings.Get<AutomationSettings>(ct);
        if (!s.Enabled) return 0;
        var due = await db.Query<Guid>("""
            select id from auto.rules where deleted_at is null and enabled and trigger_type = 'schedule' and next_run_at <= now()
            order by next_run_at limit 50
            """, ct: ct);
        var created = 0;
        foreach (var id in due)
        {
            try { created += await RunRule(id, s, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "automation: schedule of rule {Rule} failed", id);
                await db.Exec("update auto.rules set last_error = @error, last_error_at = now() where id = @id",
                    new { id, error = "اجرای زمان‌بندی‌شده با خطا روبه‌رو شد؛ دوباره تلاش می‌شود." }, ct);
            }
        }
        return created;
    }

    private async Task<int> RunRule(Guid id, AutomationSettings s, CancellationToken ct) => await db.Tx(async (c, tx) =>
    {
        var rule = await c.QueryFirstOrDefaultAsync<RuleRow>(tx.Cmd($"""
            select {RuleRow.Columns} from auto.rules r
            where r.id = @id and r.deleted_at is null and r.enabled and r.trigger_type = 'schedule' and r.next_run_at <= now()
            for update skip locked
            """, new { id }, ct));
        if (rule?.NextRunAt is not { } slot) return 0;
        var def = rule.Def;
        var next = def.Schedule is { } sc ? ScheduleCalc.Next(sc, DateTime.UtcNow > slot ? DateTime.UtcNow : slot) : DateTime.UtcNow.AddDays(1);

        async Task<int> Stop(string error)
        {
            await c.ExecuteAsync(tx.Cmd("update auto.rules set next_run_at = @next, last_error = @error, last_error_at = now() where id = @id",
                new { id, next, error }, ct));
            return 0;
        }

        // a rule of an archived workspace: the occurrence passes (no run, nobody told), the next one is set and the rule says why
        if (await WorkspaceGuard.Archived(tx, [rule.WorkspaceId], ct) is not null) return await Stop(RunQueue.WorkspaceArchived);
        var identity = await identities.Resolve(rule, ct);
        if (!identity.Ok) return await Stop(identity.Error!);
        var who = identity.Who!;
        var form = rule.FormId is { } fid ? await forms.Form(fid, ct, tx) : null;
        if (form?.CurrentVersion is null) return await Stop("فرم قاعده پیدا نشد یا منتشر نشده است.");
        var current = await forms.Current(form, ct);
        // the condition JSON and the RQL text, compiled for this occurrence (today(), -7d … are of today)
        var (effective, conditionError) = await conditions.Effective(rule, who, current, ct);
        if (conditionError is not null) return await Stop(conditionError);

        // the condition as the identity sees the fields (sensitive/hidden → unknown → false), and its row security
        var args = new DynamicParameters();
        var principal = who.User is { } u ? (await access.Principals(u.Id, ct)).Context() : new ConditionContext();
        var canSensitive = who.IsSystem || (await access.Effective(who, form.SecurableId, ct)).Has(Perm.ViewSensitive);
        IReadOnlyDictionary<string, string> hidden = who.IsSystem ? new Dictionary<string, string>() : await forms.FieldAccess(who, current, ct);
        // records keep their form version: what the identity may not read on the records of some older versions only
        // (hidden for it there, or sensitive without ViewSensitive) is unknown on those records, as a run reads it
        var guard = await forms.Guard(who, form, current, canSensitive, ct);
        // nor does ViewSensitive on the form reach records whose own permissions withhold it: a run decides by the record's
        // rights, and reads the fields sensitive on such a record as unknown and its grids without their sensitive columns
        string? maySeeSensitive = null;
        var sensitiveIn = guard;
        if (canSensitive && !who.IsSystem)
        {
            args.Add("sensitiveAcls", (await access.AclIdsWith(who, Perm.ViewSensitive, ct)).ToArray());
            maySeeSensitive = "((r.securable_id is null or rs.inherits) or rs.acl_id = any(@sensitiveAcls))";
            // the older versions that make a field sensitive (or hide it from the identity: unknown there anyway)
            sensitiveIn = await forms.Guard(who, form, current, canSensitive: false, ct);
        }
        (string Sql, FieldKind Kind)? Resolve(string name)
        {
            if (name.StartsWith('$')) return FormsBridge.IsSystemField(name) ? FormsBridge.Resolve(current, name, allowSensitive: true) : null;
            if (current.Field(name) is not { } f || (f.Sensitive && !canSensitive) || hidden.GetValueOrDefault(name) == "hidden") return null;
            // without ViewSensitive a grid's rows are read without their sensitive cells (as a run reads them), those of
            // older versions too
            var cells = guard.SecretCells(name);
            var rows = FormsBridge.Resolve(current, name, allowSensitive: canSensitive, cells);
            if (maySeeSensitive is not null && f.Type == "grid" && cells.Count > 0 && rows is { } whole
                && FormsBridge.Resolve(current, name, allowSensitive: false, cells) is { } trimmed)
                return ($"(case when {maySeeSensitive} then {whole.Sql} else {trimmed.Sql} end)", whole.Kind);
            return rows;
        }
        // where a leaf over the field reads the record (null: on every record the identity reads the field on at all)
        string? Reads(string field)
        {
            var parts = new List<string>();
            if (guard.Shown(field) is { } shown) parts.Add(shown);
            if (maySeeSensitive is not null && current.Field(field) is { } f)
            {
                if (f.Sensitive) parts.Add(maySeeSensitive);
                else if (sensitiveIn.Shown(field) is { } notSensitive) parts.Add($"({notSensitive} or {maySeeSensitive})");
            }
            return parts.Count == 0 ? null : "(" + string.Join(" and ", parts) + ")";
        }
        var compiler = new ConditionSql(Resolve, principal, args, "asc");
        // a leaf over such a field is false on those records — not the leaf over an empty value ("is empty" and "≠" would
        // hold there) — so the records a schedule selects are the ones its runs act on, and neither those it selects nor
        // those it leaves out tell the values the record page hides from the identity. all/any/not as ConditionSql reads them
        string Compile(JsonNode? c)
        {
            if (c is JsonObject o)
            {
                if (o["all"] is JsonArray all) return all.Count == 0 ? "true" : "(" + string.Join(" and ", all.Select(Compile)) + ")";
                if (o["any"] is JsonArray any) return any.Count == 0 ? "true" : "(" + string.Join(" or ", any.Select(Compile)) + ")";
                if (o.ContainsKey("not")) return "((" + Compile(o["not"]) + ") is not true)";
                if (Js.Str(o, "field") is { } field && Reads(field) is { } reads) return $"({reads} and {compiler.Compile(o)})";
            }
            return compiler.Compile(c);
        }
        string condition;
        try
        {
            condition = Condition.IsEmpty(effective) ? "true" : Compile(FormsBridge.NormalizeCondition(effective, current.Field));
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            // a condition saved before rules were checked for it: say so and wait for the next occurrence (not every minute)
            log.LogWarning(e, "automation: the condition of rule {Rule} cannot be compiled", rule.Id);
            return await Stop(RuleRunner.BadCondition);
        }
        var read = await forms.Predicate(who, form, current, Perm.ViewItems, args, ct);
        var key = ScheduleCalc.SlotKey(slot);
        args.Add("formId", form.Id);
        args.Add("ruleId", rule.Id);
        args.Add("slotKey", key);
        args.Add("batch", Math.Clamp(s.ScheduleBatch, 1, 5000));
        var records = (await c.QueryAsync<Guid>(tx.Cmd($"""
            select r.id from forms.records r {FormsBridge.SecurableJoin}
            where r.form_id = @formId and r.deleted_at is null and r.status <> 'draft' and ({condition}) and ({read})
              and not exists (select 1 from auto.runs ru where ru.rule_id = @ruleId and ru.event_key = @slotKey and ru.record_id = r.id)
            order by r.created_at, r.id
            limit @batch
            """, args, ct))).ToList();
        var counter = new RunQueue.Counter();
        var refr = new RuleRef(rule.Id, rule.WorkspaceId, rule.FormId, rule.OwnerId, rule.RateLimit, rule.EnabledAt, def);
        var created = 0;
        foreach (var recordId in records)
            if (await runs.Create(tx, new RunRequest(refr, form.Id, recordId, key, TriggerTypes.Schedule,
                    new JsonObject { ["slot"] = slot.ToString("O", CultureInfo.InvariantCulture) }, null, 1), s, counter, ct) is { Queued: true })
                created++;
        if (records.Count < Math.Clamp(s.ScheduleBatch, 1, 5000))
        {
            // fields the form no longer has are false in the SQL above (as in a run): the rules list says so
            var warning = RuleContext.MissingFieldsWarning(effective, current, _ => null);
            await c.ExecuteAsync(tx.Cmd("""
                update auto.rules set next_run_at = @next, last_error = @warning, last_error_at = case when @warning::text is null then null else now() end
                where id = @id
                """, new { id, next, warning }, ct));
        }
        return created;
    }, ct);
}
