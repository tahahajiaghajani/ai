using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Search;

/// <summary>POST /api/me/work/assign: the record, and the version of it the person saw.</summary>
public sealed record AssignToMeInput(Guid FormId, Guid RecordId, int? ExpectedVersion);

/// <summary>
/// «کارهای من» (docs/spec/WORK.md §E): one paged list, latest first, of the records of every published form the person
/// may browse that are theirs — they own the record, are named in one of its «مسئول» user fields, watch it (as the
/// record's watchers list counts: their own choice, having created or owning it, being in a «مسئول» field — minus an
/// «unwatch»), or were named in one of its comments they read (an internal one only by those who read the record through
/// its permissions, as internal comments are) — with a tab and a count for each reason. Each form's row-level
/// security is in the one WHERE clause (<see cref="RecordSecurity.AcrossForms"/>), so a record the person can no longer
/// read leaves the list and its counts at once; being named in a field whose value is hidden or masked for the person
/// is not told (it would tell the value), as the watchers list does not tell it. The statements do not grow with the
/// number of forms (<see cref="FormSchemas"/>).
/// <para>«به من بسپار» (<see cref="AssignToMe"/>) puts the person into the record's first «مسئول» field they may change,
/// or makes them its owner when the record's version has no «مسئول» field, through the record patch path
/// (<see cref="RecordPatch"/>): edit rights, field access, the open step of the record's case, the form's rules and
/// validation, the version the person saw (409), history, audit and automation, as a card moved on a board. The list
/// offers it as the action decides it (<see cref="TargetOf"/>), so what it offers is what the action does.</para>
/// </summary>
public sealed class MyWork(Db db, FormStore forms, FormSchemas schemas, RecordSecurity security, AccessService access, RecordStore records,
    RecordPatch patch, FormValidator validator, IEnumerable<ICaseSteps> caseSteps)
{
    public const int DefaultPageSize = 20, MaxPageSize = 100;

    /// <summary>The tabs: everything, then one per reason (the reasons of an item use the same names).</summary>
    public static readonly string[] Tabs = ["all", "owned", "assigned", "watching", "mentioned"];

    private const string OwnerLabel = "مالک";

    private sealed class WorkRow
    {
        public Guid Id { get; set; }
        public Guid FormId { get; set; }
        public int FormVersion { get; set; }
        public string? Number { get; set; }
        public string? Title { get; set; }
        public string Status { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
        public int Version { get; set; }
        public Guid? SecurableId { get; set; }
        public Guid? ProcessInstanceId { get; set; }
        public bool Owned { get; set; }
        public bool Assigned { get; set; }
        public bool Watching { get; set; }
        public bool Mentioned { get; set; }
        public bool Editable { get; set; }
    }

    private sealed class CountsRow
    {
        public long AllCount { get; set; }
        public long Owned { get; set; }
        public long Assigned { get; set; }
        public long Watching { get; set; }
        public long Mentioned { get; set; }
    }

    /// <summary>GET /api/me/work?tab=&amp;page=&amp;pageSize= → <c>{ tab, page, pageSize, total, counts, items }</c>.</summary>
    public async Task<JsonObject> List(UserContext who, string? tab, int? page, int? pageSize, CancellationToken ct)
    {
        var user = who.Require();
        var me = user.Id;
        tab = string.IsNullOrWhiteSpace(tab) ? "all" : tab.Trim();
        if (!Tabs.Contains(tab)) throw ApiException.BadRequest("زبانهٔ «کارهای من» درست نیست.");
        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize);
        var pageNo = Math.Max(1, page ?? 1);
        var counts = new CountsRow();
        var items = new JsonArray();

        var visible = await forms.Visible(who, null, null, null, true, ct);
        var current = await schemas.Current(visible.Select(v => v.Form), ct);
        var args = new DynamicParameters(new { me });
        var readable = current.Count == 0 ? "false" : await security.AcrossForms(who, current, Perm.ViewItems, args, ct);
        if (readable != "false")
        {
            var perms = visible.ToDictionary(v => v.Form.Id, v => v.Perms);
            var named = await NamedIn(who, me, current, perms, args, ct);
            // a mention in an internal comment counts for those who read its internal comments only (as the comment does)
            var internalReadable = await security.InternalAcrossForms(who, current, args, ct);
            counts = await db.One<CountsRow>($"""
                {Work(readable, internalReadable, named, null)}
                select count(*) filter (where owned or assigned or watching or mentioned) as all_count,
                       count(*) filter (where owned) as owned, count(*) filter (where assigned) as assigned,
                       count(*) filter (where watching) as watching, count(*) filter (where mentioned) as mentioned
                from work
                """, args, ct) ?? new CountsRow();
            var offset = (long)(pageNo - 1) * size;
            if (offset < Count(counts, tab))
            {
                // whether the person may edit each record, for «به من بسپار» (the action itself decides again)
                var editable = await security.AcrossForms(who, current, Perm.EditItems, args, ct);
                args.Add("limit", size);
                args.Add("offset", offset);
                var rows = (await db.Query<WorkRow>($"""
                    {Work(readable, internalReadable, named, editable)}
                    select * from work where {TabSql(tab)}
                    order by updated_at desc, id
                    limit @limit offset @offset
                    """, args, ct)).ToList();
                // the records' own securables and ACLs at once (unique permissions), not one by one
                await access.Warm(rows.Where(r => r.SecurableId is not null).Select(r => r.SecurableId!.Value), ct);
                var byId = current.ToDictionary(c => c.Form.Id);
                var hints = await Hints(who, user, rows, byId, named, ct);
                foreach (var row in rows)
                {
                    var (form, schema) = byId[row.FormId];
                    items.Add(new JsonObject
                    {
                        ["id"] = row.Id,
                        ["formId"] = row.FormId,
                        ["formTitle"] = form.Title,
                        ["workspaceName"] = form.WorkspaceName,
                        ["number"] = row.Number,
                        ["title"] = row.Title,
                        ["status"] = row.Status,
                        ["statusLabel"] = SystemFields.StatusLabels.GetValueOrDefault(row.Status, row.Status),
                        ["updatedAt"] = row.UpdatedAt,
                        ["version"] = row.Version,
                        ["reasons"] = new JsonArray(Reasons(row).Select(r => (JsonNode?)r).ToArray()),
                        ["link"] = $"/forms/{row.FormId}/records/{row.Id}",
                        ["assign"] = hints.GetValueOrDefault(row.Id),
                    });
                }
            }
        }
        var answer = new JsonObject
        {
            ["tab"] = tab,
            ["page"] = pageNo,
            ["pageSize"] = size,
            ["total"] = Count(counts, tab),
            ["counts"] = new JsonObject
            {
                ["all"] = counts.AllCount, ["owned"] = counts.Owned, ["assigned"] = counts.Assigned,
                ["watching"] = counts.Watching, ["mentioned"] = counts.Mentioned,
            },
            ["items"] = items,
        };
        return answer;
    }

    private static long Count(CountsRow c, string tab) => tab switch
    {
        "owned" => c.Owned, "assigned" => c.Assigned, "watching" => c.Watching, "mentioned" => c.Mentioned, _ => c.AllCount,
    };

    private static string TabSql(string tab) => tab switch
    {
        "owned" => "owned", "assigned" => "assigned", "watching" => "watching", "mentioned" => "mentioned",
        _ => "(owned or assigned or watching or mentioned)",
    };

    private static IEnumerable<string> Reasons(WorkRow r)
    {
        if (r.Owned) yield return "owned";
        if (r.Assigned) yield return "assigned";
        if (r.Watching) yield return "watching";
        if (r.Mentioned) yield return "mentioned";
    }

    /// <summary>
    /// The person's records with the reasons they are theirs, as SQL (<c>work</c>): the candidates — owned, created,
    /// watched, mentioned, named in a «مسئول» field (forms.records_owner_recent_idx, records_created_by_idx,
    /// record_watchers_user_idx, comment_mentions_user_idx, records_data_idx) — then each form's own rules, then the
    /// reasons on each record's own version. A mention counts in a comment the person reads: an internal one only where
    /// <paramref name="internalReadable"/> holds (<see cref="RecordSecurity.InternalAcrossForms"/>).
    /// </summary>
    private static string Work(string readable, string internalReadable, Named named, string? editable) => $"""
        with mine as (
            select r.id from forms.records r where r.owner_id = @me and r.deleted_at is null
            union select r.id from forms.records r where r.created_by = @me and r.deleted_at is null
            union select w.record_id from forms.record_watchers w where w.user_id = @me and w.watching
            union select c.record_id from forms.comment_mentions m join forms.record_comments c on c.id = m.comment_id
                  where m.user_id = @me and c.deleted_at is null{named.Candidates}
        ), work as (
            select r.id, r.form_id, r.form_version, r.number, r.title, r.status, r.updated_at, r.version, r.securable_id, r.process_instance_id,
                   coalesce(r.owner_id = @me, false) as owned,
                   coalesce({named.Assigned}, false) as assigned,
                   coalesce(w.watching, coalesce(r.created_by = @me, false) or coalesce(r.owner_id = @me, false) or coalesce({named.Any}, false)) as watching,
                   exists(select 1 from forms.comment_mentions m join forms.record_comments c on c.id = m.comment_id
                          where c.record_id = r.id and m.user_id = @me and c.deleted_at is null
                            and (c.visibility <> 'internal' or {internalReadable})) as mentioned,
                   coalesce({editable ?? "false"}, false) as editable
            from mine join forms.records r on r.id = mine.id {RecordSecurity.Join}
            left join forms.record_watchers w on w.record_id = r.id and w.user_id = @me
            where r.deleted_at is null and {readable}
        )
        """;

    /// <summary>
    /// Being named in a «مسئول» field, as SQL over r for the record's own version (<see cref="Collaboration.ResponsibleFields"/>
    /// of that version and the current one): <see cref="Any"/> in any of them (watching follows that, as the watchers
    /// list does), <see cref="Assigned"/> only in those whose value the person sees on the record — not hidden for them
    /// (<see cref="RecordSecurity.FieldAccess(UserContext, ParsedSchema, ParsedSchema?, CancellationToken)"/>), and a
    /// sensitive one only with ViewSensitive on the record. <see cref="Candidates"/> finds such records at all (the data's
    /// GIN index); <see cref="Schemas"/> holds the versions read for it.
    /// </summary>
    private sealed record Named(string Assigned, string Any, string Candidates, Dictionary<(Guid Form, int Version), ParsedSchema> Schemas)
    {
        public static Named None => new("false", "false", "", []);
    }

    private static bool Sensitive(ParsedSchema schema, ParsedSchema current, string key) =>
        schema.Field(key)?.Sensitive == true || current.Field(key)?.Sensitive == true;

    private async Task<Named> NamedIn(UserContext who, Guid me, List<(FormRow Form, ParsedSchema Schema)> current, Dictionary<Guid, Perm> perms,
        DynamicParameters args, CancellationToken ct)
    {
        // the forms with a «مسئول» field in some version (read without parsing), then those versions parsed
        var keys = await schemas.ResponsibleKeys(current.Select(c => c.Form), ct);
        var withFields = current.Where(c => Enumerable.Range(1, c.Form.CurrentVersion!.Value)
            .Any(v => keys.TryGetValue((c.Form.Id, v), out var k) && k.Length > 0)).ToList();
        if (withFields.Count == 0) return Named.None;
        var versions = await schemas.Versions(withFields.SelectMany(c => Enumerable.Range(1, c.Form.CurrentVersion!.Value).Select(v => (c.Form.Id, v))), ct);

        var meText = me.ToString();
        var contains = new Dictionary<string, string>(StringComparer.Ordinal);
        // a user field holds {id}, a users field [{id}, …]: either shape, so a field that changed type is still found
        string Contains(string key)
        {
            if (contains.TryGetValue(key, out var sql)) return sql;
            var n = contains.Count;
            args.Add($"mw_k{n}a", new Jsonb(new JsonObject { [key] = new JsonObject { ["id"] = meText } }));
            args.Add($"mw_k{n}b", new Jsonb(new JsonObject { [key] = new JsonArray(new JsonObject { ["id"] = meText }) }));
            return contains[key] = $"r.data @> @mw_k{n}a or r.data @> @mw_k{n}b";
        }
        string AnyOf(IEnumerable<string> ks) => "(" + string.Join(" or ", ks.Select(Contains)) + ")";

        HashSet<Guid>? sensitiveAcls = null;
        var assigned = new List<string>();
        var any = new List<string>();
        var g = 0;
        foreach (var (form, cur) in withFields)
        {
            // versions with the same fields share one clause
            var groups = new Dictionary<string, (List<int> Versions, string[] All, string[] Plain, string[] Secret)>(StringComparer.Ordinal);
            for (var v = 1; v <= form.CurrentVersion!.Value; v++)
            {
                if (!versions.TryGetValue((form.Id, v), out var schema)) continue;
                var fields = Collaboration.ResponsibleFields(schema, cur);
                if (fields.Count == 0) continue;
                var fieldAccess = await security.FieldAccess(who, schema, cur, ct);
                var seen = fields.Where(f => fieldAccess.GetValueOrDefault(f.Key) != "hidden").Select(f => f.Key).ToList();
                var all = fields.Select(f => f.Key).ToArray();
                var plain = seen.Where(k => !Sensitive(schema, cur, k)).ToArray();
                var secret = seen.Where(k => Sensitive(schema, cur, k)).ToArray();
                var signature = string.Join(',', all) + "|" + string.Join(',', plain) + "|" + string.Join(',', secret);
                if (!groups.TryGetValue(signature, out var group)) groups[signature] = group = ([], all, plain, secret);
                group.Versions.Add(v);
            }
            foreach (var group in groups.Values)
            {
                args.Add($"mw_f{g}", form.Id);
                args.Add($"mw_v{g}", group.Versions.ToArray());
                var scope = $"r.form_id = @mw_f{g} and r.form_version = any(@mw_v{g})";
                g++;
                any.Add($"({scope} and {AnyOf(group.All)})");
                var parts = new List<string>();
                if (group.Plain.Length > 0) parts.Add(AnyOf(group.Plain));
                if (group.Secret.Length > 0)
                {
                    // a sensitive field's value is seen with ViewSensitive on the record: its own ACL when it has unique
                    // permissions, otherwise the form's
                    sensitiveAcls ??= await access.AclIdsWith(who, Perm.ViewSensitive, ct);
                    args.Add("mw_vs", sensitiveAcls.ToArray());
                    var formLevel = perms.GetValueOrDefault(form.Id).Has(Perm.ViewSensitive) ? "true" : "false";
                    parts.Add($"((case when r.securable_id is not null and not rs.inherits then rs.acl_id = any(@mw_vs) else {formLevel} end) and {AnyOf(group.Secret)})");
                }
                if (parts.Count > 0) assigned.Add($"({scope} and ({string.Join(" or ", parts)}))");
            }
        }
        if (any.Count == 0) return Named.None with { Schemas = versions };
        return new Named(
            assigned.Count == 0 ? "false" : "(" + string.Join(" or ", assigned) + ")",
            "(" + string.Join(" or ", any) + ")",
            $"\n        union select r.id from forms.records r where r.deleted_at is null and {AnyOf(contains.Keys.ToList())}",
            versions);
    }

    // ------------------------------------------------------------------ «به من بسپار»

    /// <summary>Where «به من بسپار» puts the person: a «مسئول» field, the owner (the record's version has no such
    /// field), or nowhere (none of its «مسئول» fields is one they may change).</summary>
    private sealed record Target(FieldDef? Field, bool Owner)
    {
        public static readonly Target ToOwner = new(null, true), Nowhere = new(null, false);
    }

    /// <summary>What «به من بسپار» is decided on, as the record patch path decides a change: the record's version and the
    /// form's current one, the record's data, the person's field access and their right to sensitive values on the record,
    /// and the field states of the open step of the record's case (null when no open case holds it), and the person and day
    /// the rules read (ExprContext: the person's when they read the person, as the patch reads them).</summary>
    private sealed record Facts(ParsedSchema Schema, ParsedSchema Current, JsonObject Data, IReadOnlyDictionary<string, string> FieldAccess,
        IReadOnlyDictionary<string, string>? Step, bool CanSensitive, ExprContext Context);

    /// <summary>The «مسئول» user fields of the record's version (<see cref="Collaboration.ResponsibleFields"/>, the record's
    /// definition first).</summary>
    private static List<FieldDef> Responsible(ParsedSchema schema, ParsedSchema current) =>
        Collaboration.ResponsibleFields(schema, current).Select(f => schema.Field(f.Key)).OfType<FieldDef>()
            .Where(f => f.Type is "user" or "users").ToList();

    /// <summary>Whether the form's rules can make the field hidden or read-only: its own visibleIf or readOnlyIf, or a
    /// container's visibleIf (otherwise only field access and the case's step can).</summary>
    private static bool RuleBound(ParsedSchema schema, FieldDef f) =>
        !string.IsNullOrWhiteSpace(f.VisibleIf) || !string.IsNullOrWhiteSpace(f.ReadOnlyIf) || schema.ByKey[f.Key].ContainerConditions.Count > 0;

    /// <summary>The value «به من بسپار» writes into the field: the person in a user field; added to a users field, the
    /// people already in it kept.</summary>
    private static JsonNode With(FieldDef f, JsonObject data, SessionUser user)
    {
        var me = new JsonObject { ["type"] = "user", ["id"] = user.Id.ToString(), ["name"] = user.DisplayName };
        if (f.Type == "user") return me;
        List<JsonNode?> people = data[f.Key] switch
        {
            JsonArray a => a.Select(x => x?.DeepClone()).ToList(),
            JsonObject o => [o.DeepClone()],
            _ => [],
        };
        if (!Collaboration.UserIds(data[f.Key]).Contains(user.Id)) people.Add(me);
        return new JsonArray(people.ToArray());
    }

    /// <summary>
    /// The first «مسئول» user field of the record's version (<see cref="Responsible"/>) that the record patch path lets the
    /// person fill (<see cref="RecordPatch.Apply"/>): not hidden or read-only for them (field access) nor in the open step of
    /// the record's case, whose value they see (a sensitive one with ViewSensitive), and that the form's rules — its own
    /// visibleIf and readOnlyIf, its containers' — keep shown and editable in the state the record takes with the person in
    /// it, as the patch decides them. The owner when the version has no «مسئول» user field; nowhere when none is theirs to
    /// change. The list's offer and the action both come from here.
    /// </summary>
    private Target TargetOf(Facts x, SessionUser user)
    {
        var fields = Responsible(x.Schema, x.Current);
        if (fields.Count == 0) return Target.ToOwner;
        var states = RecordSecurity.MergeStates(x.Step, x.FieldAccess);
        foreach (var f in fields)
        {
            if (x.FieldAccess.GetValueOrDefault(f.Key) is "hidden" or "readonly") continue;
            if (x.Step?.GetValueOrDefault(f.Key) is "hidden" or "readonly") continue;
            if (!x.CanSensitive && Sensitive(x.Schema, x.Current, f.Key)) continue;
            if (RuleBound(x.Schema, f))
            {
                var asked = FormValidator.Clone(x.Data);
                asked[f.Key] = ValueNormalizer.Normalize(f, With(f, x.Data, user));
                var scope = FormValidator.Scope(x.Schema, validator.ApplyCalcs(x.Schema, asked, x.Context), x.Context);
                if (!validator.Mode(x.Schema.ByKey[f.Key], scope, states).Editable) continue;
            }
            return new Target(f, false);
        }
        return Target.Nowhere;
    }

    /// <summary>
    /// The «به من بسپار» of each listed record (<see cref="TargetOf"/>): <c>{ field, label }</c> when the person may edit
    /// the record — one of a process case only with list design rights, as its save allows — and is not in its «مسئول»
    /// fields yet, or, for the owner, may change the owner and is not it; null otherwise. The data of the records it is
    /// decided on and the open steps of their cases are read at once, not record by record.
    /// </summary>
    private async Task<Dictionary<Guid, JsonObject?>> Hints(UserContext who, SessionUser user, List<WorkRow> rows,
        Dictionary<Guid, (FormRow Form, ParsedSchema Schema)> byId, Named named, CancellationToken ct)
    {
        var hints = new Dictionary<Guid, JsonObject?>();
        var decide = new List<(WorkRow Row, FormRow Form, ParsedSchema Schema, ParsedSchema Current, Perm Perms)>();
        // the cases an open step of which is about the person: their records change by the case's managers (RecordSecurity.AboutThem)
        var about = await security.CasesAboutThem(who, rows.Where(r => r.Editable && r.ProcessInstanceId is not null).Select(r => r.ProcessInstanceId!.Value).ToList(), ct);
        foreach (var row in rows)
        {
            if (!row.Editable) continue;
            var (form, current) = byId[row.FormId];
            var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
            // a record of a process case changes from the kartable, unless the person designs the list (RecordStore.Save)
            if (row.ProcessInstanceId is { } instance && (!perms.Has(Perm.ManageLists) || about.Contains(instance))) continue;
            // none of the form's versions has a «مسئول» field (FormSchemas.ResponsibleKeys), or not this one: the owner
            if (!named.Schemas.TryGetValue((form.Id, row.FormVersion), out var schema) || Responsible(schema, current).Count == 0)
            {
                if (perms.Has(Perm.ManageLists) && !row.Owned) hints[row.Id] = new JsonObject { ["field"] = "$owner", ["label"] = OwnerLabel };
                continue;
            }
            if (!row.Assigned) decide.Add((row, form, schema, current, perms));
        }
        if (decide.Count == 0) return hints;
        var data = (await db.Query<(Guid Id, JsonObject Data)>("select id, data from forms.records where id = any(@ids)",
            new { ids = decide.Select(d => d.Row.Id).ToArray() }, ct)).ToDictionary(x => x.Id, x => x.Data);
        var cases = decide.Where(d => d.Row.ProcessInstanceId is not null).Select(d => (d.Row.ProcessInstanceId!.Value, d.Form.Id)).ToList();
        IReadOnlyDictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>> steps = cases.Count > 0 && caseSteps.FirstOrDefault() is { } stepsOf
            ? await stepsOf.OpenFieldStates(cases, ct)
            : new Dictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>();
        // the person's context, read once: for the first form whose rules read the person
        ExprContext? person = null;
        async Task<ExprContext> ContextOf(ParsedSchema s) =>
            FormValidator.NeedsPerson(s) ? person ??= await db.Use(c => ExprContext.Load(c, null, who, ct), ct) : ExprContext.Anonymous();
        foreach (var (row, form, schema, current, perms) in decide)
        {
            if (!data.TryGetValue(row.Id, out var recordData)) continue;
            var step = row.ProcessInstanceId is { } instance ? steps.GetValueOrDefault((instance, form.Id)) : null;
            var facts = new Facts(schema, current, recordData, await security.FieldAccess(who, schema, current, ct), step, perms.Has(Perm.ViewSensitive),
                await ContextOf(schema));
            if (TargetOf(facts, user).Field is { } f) hints[row.Id] = new JsonObject { ["field"] = f.Key, ["label"] = f.Label };
        }
        return hints;
    }

    /// <summary>
    /// «به من بسپار»: the person into the record's first «مسئول» field they may change (<see cref="TargetOf"/>; a users
    /// field keeps the others in it), or its owner when the record's version has none — through
    /// <see cref="RecordPatch.Apply"/> with the version the person saw. The answer is the patch's (the record as the person
    /// may now read it) with the field changed and whether anything changed (already theirs: no new version).
    /// </summary>
    public async Task<JsonObject> AssignToMe(UserContext who, AssignToMeInput input, CancellationToken ct)
    {
        var user = who.Require();
        if (input.ExpectedVersion is not { } expected) throw ApiException.BadRequest("نسخهٔ رکوردی که دیده‌اید (expectedVersion) لازم است.");
        var form = await forms.Get(input.FormId, ct);
        if (form is null || !(await forms.Perms(who, form, ct)).Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        // 404 for a record the person may not read, as on its page
        var (row, schema, _) = await records.Readable(who, form, input.RecordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        // the open step of the record's case, as the patch reads it
        var step = row.ProcessInstanceId is { } instance && caseSteps.FirstOrDefault() is { } steps ? await steps.OpenFieldStates(instance, form.Id, ct) : null;
        var context = FormValidator.NeedsPerson(schema) ? await db.Use(c => ExprContext.Load(c, null, who, ct), ct) : ExprContext.Anonymous();
        var target = TargetOf(new Facts(schema, current, row.Data, await security.FieldAccess(who, schema, current, ct), step, perms.Has(Perm.ViewSensitive),
            context), user);
        var set = new JsonObject();
        string field, label;
        if (target.Field is { } f)
        {
            set[f.Key] = With(f, row.Data, user);
            (field, label) = (f.Key, f.Label);
        }
        else if (target.Owner)
        {
            set["$owner"] = user.Id.ToString();
            (field, label) = ("$owner", OwnerLabel);
        }
        else throw ApiException.Forbidden("هیچ‌یک از فیلدهای «مسئول» این رکورد برای شما قابل تغییر نیست.");

        var answer = await patch.Apply(who, form, row.Id, new RecordPatchInput(set, expected), ct);
        var readable = answer["readable"]?.GetValue<bool>() == true;
        answer["field"] = field;
        answer["label"] = label;
        answer["changed"] = !readable || answer["version"]?.GetValue<int>() != expected;
        return answer;
    }
}
