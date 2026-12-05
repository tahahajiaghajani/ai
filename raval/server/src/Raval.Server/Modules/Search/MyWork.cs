using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Search;

/// <summary>POST /api/me/work/assign: the record, and the version of it the person saw.</summary>
public sealed record AssignToMeInput(Guid FormId, Guid RecordId, int? ExpectedVersion);

/// <summary>
/// «کارهای من» (docs/spec/WORK.md §E): one paged list, latest first, of the records of every published form the person
/// may browse that are theirs — they own the record, are named in one of its «مسئول» user fields, watch it (as the
/// record's watchers list counts: their own choice, having created or owning it, being in a «مسئول» field — minus an
/// «unwatch»), or were named in one of its comments — with a tab and a count for each reason. Each form's row-level
/// security is in the one WHERE clause (<see cref="RecordSecurity.AcrossForms"/>), so a record the person can no longer
/// read leaves the list and its counts at once; being named in a field whose value is hidden or masked for the person
/// is not told (it would tell the value), as the watchers list does not tell it. The statements do not grow with the
/// number of forms (<see cref="FormSchemas"/>).
/// <para>«به من بسپار» (<see cref="AssignToMe"/>) puts the person into the record's first «مسئول» field they may change,
/// or makes them its owner when the record's version has no «مسئول» field, through the record patch path
/// (<see cref="RecordPatch"/>): edit rights, field access, the open step of the record's case, the form's rules and
/// validation, the version the person saw (409), history, audit and automation, as a card moved on a board.</para>
/// </summary>
public sealed class MyWork(Db db, FormStore forms, FormSchemas schemas, RecordSecurity security, AccessService access, RecordStore records,
    RecordPatch patch)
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
        var me = who.Require().Id;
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
            counts = await db.One<CountsRow>($"""
                {Work(readable, named, null)}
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
                    {Work(readable, named, editable)}
                    select * from work where {TabSql(tab)}
                    order by updated_at desc, id
                    limit @limit offset @offset
                    """, args, ct)).ToList();
                // the records' own securables and ACLs at once (unique permissions), not one by one
                await access.Warm(rows.Where(r => r.SecurableId is not null).Select(r => r.SecurableId!.Value), ct);
                var byId = current.ToDictionary(c => c.Form.Id);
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
                        ["assign"] = await Hint(who, row, form, schema, named, ct),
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
    /// reasons on each record's own version.
    /// </summary>
    private static string Work(string readable, Named named, string? editable) => $"""
        with mine as (
            select r.id from forms.records r where r.owner_id = @me and r.deleted_at is null
            union select r.id from forms.records r where r.created_by = @me and r.deleted_at is null
            union select w.record_id from forms.record_watchers w where w.user_id = @me and w.watching
            union select c.record_id from forms.comment_mentions m join forms.record_comments c on c.id = m.comment_id
                  where m.user_id = @me and c.deleted_at is null{named.Candidates}
        ), work as (
            select r.id, r.form_id, r.form_version, r.number, r.title, r.status, r.updated_at, r.version, r.securable_id,
                   coalesce(r.owner_id = @me, false) as owned,
                   coalesce({named.Assigned}, false) as assigned,
                   coalesce(w.watching, coalesce(r.created_by = @me, false) or coalesce(r.owner_id = @me, false) or coalesce({named.Any}, false)) as watching,
                   exists(select 1 from forms.comment_mentions m join forms.record_comments c on c.id = m.comment_id
                          where c.record_id = r.id and m.user_id = @me and c.deleted_at is null) as mentioned,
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

    /// <summary>The first «مسئول» user field of the record's version (<see cref="Collaboration.ResponsibleFields"/>, the
    /// record's definition first) that is not hidden or read-only for the person and whose value they see (a sensitive
    /// one with ViewSensitive: a users field keeps the people already in it).</summary>
    private static Target TargetOf(ParsedSchema schema, ParsedSchema current, IReadOnlyDictionary<string, string> fieldAccess, bool canSensitive)
    {
        var fields = Collaboration.ResponsibleFields(schema, current).Select(f => schema.Field(f.Key)).OfType<FieldDef>()
            .Where(f => f.Type is "user" or "users").ToList();
        if (fields.Count == 0) return Target.ToOwner;
        foreach (var f in fields)
            if (fieldAccess.GetValueOrDefault(f.Key) is not ("hidden" or "readonly") && (canSensitive || !Sensitive(schema, current, f.Key)))
                return new Target(f, false);
        return Target.Nowhere;
    }

    /// <summary>The «به من بسپار» of a listed record: <c>{ field, label }</c> when the person may edit it and is not in its
    /// «مسئول» fields yet (or, for the owner, may change the owner and is not it); null otherwise.</summary>
    private async Task<JsonObject?> Hint(UserContext who, WorkRow row, FormRow form, ParsedSchema current, Named named, CancellationToken ct)
    {
        if (!row.Editable) return null;
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        var target = named.Schemas.TryGetValue((form.Id, row.FormVersion), out var schema)
            ? TargetOf(schema, current, await security.FieldAccess(who, schema, current, ct), perms.Has(Perm.ViewSensitive))
            : Target.ToOwner;
        if (target.Field is { } f)
            return row.Assigned ? null : new JsonObject { ["field"] = f.Key, ["label"] = f.Label };
        if (target.Owner && perms.Has(Perm.ManageLists) && !row.Owned)
            return new JsonObject { ["field"] = "$owner", ["label"] = OwnerLabel };
        return null;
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
        var target = TargetOf(schema, current, await security.FieldAccess(who, schema, current, ct), perms.Has(Perm.ViewSensitive));
        var set = new JsonObject();
        string field, label;
        if (target.Field is { } f)
        {
            var me = new JsonObject { ["type"] = "user", ["id"] = user.Id.ToString(), ["name"] = user.DisplayName };
            if (f.Type == "user") set[f.Key] = me;
            else
            {
                List<JsonNode?> people = row.Data[f.Key] switch
                {
                    JsonArray a => a.Select(x => x?.DeepClone()).ToList(),
                    JsonObject o => [o.DeepClone()],
                    _ => [],
                };
                if (!Collaboration.UserIds(row.Data[f.Key]).Contains(user.Id)) people.Add(me);
                set[f.Key] = new JsonArray(people.ToArray());
            }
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
