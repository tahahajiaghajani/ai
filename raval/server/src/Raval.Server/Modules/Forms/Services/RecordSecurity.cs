using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// Who may read or change which records (docs/spec/ACCESS.md, applied to forms.records):
/// <list type="bullet">
/// <item>records without unique permissions follow the form's ACL — <see cref="AccessService.Rows"/> gives "all" or the row
/// filters of the assignments that grant the permission (compiled to SQL with <see cref="ConditionSql"/>), narrowed by
/// the form setting itemLevel (read own / edit own / none) for people who do not design the list;</item>
/// <item>people who may submit (AddItems) always read their own records and edit or delete their own drafts;</item>
/// <item>records with unique permissions follow their own ACL (row filters of that ACL included).</item>
/// </list>
/// The same SQL predicate serves lists, counts, search, exports, suggestions and single-record checks, so a record is
/// never visible in one place and hidden in another. Queries join <c>iam.securables rs on rs.id = r.securable_id</c>.
/// </summary>
public sealed class RecordSecurity(Db db, AccessService access, IEnumerable<Raval.Core.Forms.ICaseSteps> caseSteps)
{
    public const string Join = "left join iam.securables rs on rs.id = r.securable_id";

    /// <summary>Above this many unique ACLs in one form its records are decided by ACL alone (<see cref="AccessService.AclIdsWith"/>).</summary>
    private const int ManyUniqueAcls = 300;

    /// <summary>
    /// The beginning of the names of the parameters one predicate adds to <paramref name="args"/>: the letter, the number of
    /// parameters args holds so far and "_" — the first such that no name in args starts with it. A predicate adds its names
    /// under it before the next one asks, so the predicates of one statement (the readable and the editable clauses of
    /// «کارهای من», the view and recycle-bin clauses of a run log) never share a name, and the names depend on that
    /// statement alone. No counter the process shares: one taken modulo 100000 gave a later predicate of a statement an
    /// earlier one's names (its values then replaced), and an int one turned the names negative after 2^31 of them.
    /// </summary>
    private static string Prefix(DynamicParameters args, char letter)
    {
        var names = args.ParameterNames.ToList();
        for (var n = names.Count; ; n++)
        {
            var p = string.Create(CultureInfo.InvariantCulture, $"{letter}{n}_");
            if (!names.Exists(x => x.StartsWith(p, StringComparison.Ordinal))) return p;
        }
    }

    /// <summary>SQL boolean over r (forms.records) and rs (its securable) for <paramref name="perm"/> (ViewItems, EditItems,
    /// DeleteItems; Comment for <see cref="CanComment"/>, which adds the record's owner).</summary>
    public Task<string> Predicate(UserContext who, FormRow form, ParsedSchema schema, Perm perm, DynamicParameters args, CancellationToken ct = default) =>
        Build(who, form, schema, perm, args, throughPermissions: false, ct);

    /// <summary>
    /// SQL boolean over r and rs: the person reads the record through its permissions — ViewItems from the form's ACL
    /// (its row filters applied; for people who do not design the list, nothing when the list reads «own records only»)
    /// or from the record's own ACL — and not merely as the person who submitted it (AddItems holders read their own
    /// records). Internal comments and the files they carry are for these people only (docs/spec/WORK.md §D): every read
    /// path of comments and of their files filters with it (<see cref="CanReadInternal"/> for one record).
    /// </summary>
    public Task<string> InternalPredicate(UserContext who, FormRow form, ParsedSchema schema, DynamicParameters args, CancellationToken ct = default) =>
        Build(who, form, schema, Perm.ViewItems, args, throughPermissions: true, ct);

    private async Task<string> Build(UserContext who, FormRow form, ParsedSchema schema, Perm perm, DynamicParameters args, bool throughPermissions, CancellationToken ct)
    {
        if (who.IsSystem) return "true";
        if (who.User is null) return "false";
        return (await Parts(who, form, schema, perm, args, Prefix(args, 's'), null, null, throughPermissions, ct)).Sql;
    }

    /// <summary>
    /// <see cref="Predicate"/> over the records of several forms at once (the header search, «کارهای من»): each form's own
    /// rules — row filters compiled against its schema, itemLevel, own records and drafts, unique permissions — as
    /// <c>(r.form_id = … and …)</c> joined with or; the forms whose records without unique permissions the person reads
    /// all, and none with unique ones, share one <c>r.form_id = any(…)</c>, and forms of which they read nothing are left
    /// out. The unique ACLs of all the forms are read in one query, so the statements do not grow with the forms.
    /// </summary>
    public Task<string> AcrossForms(UserContext who, IReadOnlyList<(FormRow Form, ParsedSchema Schema)> forms, Perm perm, DynamicParameters args,
        CancellationToken ct = default) =>
        Across(who, forms, perm, args, throughPermissions: false, ct);

    /// <summary><see cref="InternalPredicate"/> over the records of several forms at once, as <see cref="AcrossForms"/>: the
    /// records whose internal comments the person reads («کارهای من» counts a mention in one only for them).</summary>
    public Task<string> InternalAcrossForms(UserContext who, IReadOnlyList<(FormRow Form, ParsedSchema Schema)> forms, DynamicParameters args,
        CancellationToken ct = default) =>
        Across(who, forms, Perm.ViewItems, args, throughPermissions: true, ct);

    private async Task<string> Across(UserContext who, IReadOnlyList<(FormRow Form, ParsedSchema Schema)> forms, Perm perm, DynamicParameters args,
        bool throughPermissions, CancellationToken ct)
    {
        if (forms.Count == 0 || (who.User is null && !who.IsSystem)) return "false";
        var p = Prefix(args, 'm');
        if (who.IsSystem)
        {
            args.Add(p + "all", forms.Select(f => f.Form.Id).ToArray());
            return $"(r.form_id = any(@{p}all))";
        }
        var unique = await UniqueAcls([.. forms.Select(f => f.Form.Id)], ct);
        await access.Warm(unique.Values.Where(a => a.Count <= ManyUniqueAcls).SelectMany(a => a), ct);
        HashSet<Guid>? granting = null;
        async Task<HashSet<Guid>> Granting() => granting ??= await access.AclIdsWith(who, perm, ct);
        var every = new List<Guid>();
        var parts = new List<string>();
        var i = 0;
        var k = 0;
        foreach (var (form, schema) in forms)
        {
            // each form's names under this predicate's own: "m3_0_me", "m3_1_c0", …
            var x = await Parts(who, form, schema, perm, args, string.Create(CultureInfo.InvariantCulture, $"{p}{k++}_"),
                unique.GetValueOrDefault(form.Id) ?? [], Granting, throughPermissions, ct);
            if (x.None) continue;
            if (x.Every) { every.Add(form.Id); continue; }
            var name = $"{p}f{i++}";
            args.Add(name, form.Id);
            parts.Add($"(r.form_id = @{name} and {x.Sql})");
        }
        if (every.Count > 0)
        {
            args.Add(p + "every", every.ToArray());
            parts.Insert(0, $"(r.form_id = any(@{p}every) and (r.securable_id is null or rs.inherits))");
        }
        return parts.Count == 0 ? "false" : "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>The ACL roots of each form's records with unique permissions (one query for all the forms).</summary>
    private async Task<Dictionary<Guid, List<Guid>>> UniqueAcls(Guid[] formIds, CancellationToken ct) =>
        (await db.Query<(Guid FormId, Guid AclId)>("""
            select distinct r.form_id, s.acl_id from forms.records r join iam.securables s on s.id = r.securable_id
            where r.form_id = any(@formIds) and r.securable_id is not null and not s.inherits
            """, new { formIds }, ct)).GroupBy(x => x.FormId).ToDictionary(g => g.Key, g => g.Select(x => x.AclId).ToList());

    /// <summary>A form's predicate (<see cref="Sql"/>); <see cref="Every"/>: it admits every record without unique permissions
    /// and none with them, <see cref="None"/>: it admits no record.</summary>
    private sealed record PredicateParts(string Sql, bool Every, bool None);

    /// <summary>The predicate of one form for a person, its parameters named <paramref name="p"/>… (<see cref="Prefix"/>).
    /// <paramref name="knownAcls"/>: the unique ACLs of the form's records when already read (<see cref="AcrossForms"/>),
    /// <paramref name="granting"/>: the ACLs granting the permission, shared by the forms of one query;
    /// <paramref name="throughPermissions"/>: reading the record through its permissions only, not as its submitter
    /// (<see cref="InternalPredicate"/>).</summary>
    private async Task<PredicateParts> Parts(UserContext who, FormRow form, ParsedSchema schema, Perm perm, DynamicParameters args, string p,
        IReadOnlyList<Guid>? knownAcls, Func<Task<HashSet<Guid>>>? granting, bool throughPermissions, CancellationToken ct)
    {
        var me = who.User!.Id;
        args.Add(p + "me", me);
        var settings = form.LiveSettings;
        var formPerms = await access.Effective(who, form.SecurableId, ct);
        var manage = formPerms.Has(Perm.ManageLists);
        var rows = await access.Rows(who, form.SecurableId, perm, ct);
        var ctx = rows.Principals?.Context(who.Ip) ?? new ConditionContext { UserId = me };
        var compiler = new ConditionSql(f => Resolve(schema, f, allowSensitive: true), ctx, args, p + "c");

        string container = !rows.Allowed ? "false"
            : rows.All ? "true"
            : "(" + string.Join(" or ", rows.Filters.Select(f => compiler.Compile(f))) + ")";
        var own = $"(r.owner_id = @{p}me)";
        if (!manage && container != "false")
        {
            // reading only one's own records is reading them as their submitter
            if (perm == Perm.ViewItems && settings.ItemRead == "own") container = throughPermissions ? "false" : $"({container} and {own})";
            if (perm is Perm.EditItems or Perm.DeleteItems)
                container = settings.ItemEdit switch { "own" => $"({container} and {own})", "none" => "false", _ => container };
        }
        string? ownerPart = null;
        if (!throughPermissions && formPerms.Has(Perm.AddItems))
        {
            if (perm == Perm.ViewItems) ownerPart = own;
            else if ((perm is Perm.EditItems or Perm.DeleteItems) && (manage || settings.ItemEdit != "none")) ownerPart = $"({own} and r.status = 'draft')";
        }
        var unique = await UniquePart(who, form, schema, perm, args, ctx, p, knownAcls, granting, ct);
        var inherit = $"(({container}){(ownerPart is null ? "" : " or " + ownerPart)})";
        return new PredicateParts($"(((r.securable_id is null or rs.inherits) and {inherit}) or (rs.inherits = false and {unique}))",
            Every: container == "true" && unique == "false", None: container == "false" && ownerPart is null && unique == "false");
    }

    private async Task<string> UniquePart(UserContext who, FormRow form, ParsedSchema schema, Perm perm, DynamicParameters args, ConditionContext ctx, string p,
        IReadOnlyList<Guid>? knownAcls, Func<Task<HashSet<Guid>>>? granting, CancellationToken ct)
    {
        var acls = knownAcls ?? (await db.Query<Guid>("""
            select distinct s.acl_id from forms.records r join iam.securables s on s.id = r.securable_id
            where r.form_id = @formId and r.securable_id is not null and not s.inherits
            """, new { formId = form.Id }, ct)).ToList();
        if (acls.Count == 0) return "false";
        if (acls.Count > ManyUniqueAcls)
        {
            // very many unique ACLs: decide by ACL only (row filters of item ACLs are not applied)
            args.Add(p + "uacl", (granting is null ? await access.AclIdsWith(who, perm, ct) : await granting()).ToArray());
            return $"(rs.acl_id = any(@{p}uacl))";
        }
        var compiler = new ConditionSql(f => Resolve(schema, f, allowSensitive: true), ctx, args, p + "u");
        var all = new List<Guid>();
        var parts = new List<string>();
        var i = 0;
        foreach (var acl in acls)
        {
            var ra = await access.Rows(who, acl, perm, ct);
            if (!ra.Allowed) continue;
            if (ra.All) { all.Add(acl); continue; }
            var name = $"{p}ua{i++}";
            args.Add(name, acl);
            parts.Add($"(rs.acl_id = @{name} and ({string.Join(" or ", ra.Filters.Select(f => compiler.Compile(f)))}))");
        }
        if (all.Count > 0)
        {
            args.Add(p + "uall", all.ToArray());
            parts.Insert(0, $"rs.acl_id = any(@{p}uall)");
        }
        return parts.Count == 0 ? "false" : "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>
    /// Whether the person reads every live record of the form that is not a draft — what a rule that counts all of them (a
    /// named check) answers about: ViewItems on the form without a row filter, not «own records only» (unless they design
    /// the list), and ViewItems without a row filter on every record with unique permissions. <see cref="AccessService.Demand"/>
    /// and <see cref="RecordPerms"/> cannot decide this: they hold whatever bits any matching assignment gives, row filter or not.
    /// </summary>
    public async Task<bool> ReadsEvery(UserContext who, FormRow form, CancellationToken ct = default)
    {
        if (who.IsSystem) return true;
        if (who.User is null) return false;
        if (!(await access.Rows(who, form.SecurableId, Perm.ViewItems, ct)).All) return false;
        if (form.LiveSettings.ItemRead == "own" && !(await access.Effective(who, form.SecurableId, ct)).Has(Perm.ManageLists)) return false;
        var acls = (await db.Query<Guid>("""
            select distinct s.acl_id from forms.records r join iam.securables s on s.id = r.securable_id
            where r.form_id = @formId and r.securable_id is not null and not s.inherits and r.deleted_at is null and r.status <> 'draft'
            """, new { formId = form.Id }, ct)).ToList();
        await access.Warm(acls, ct);
        foreach (var acl in acls)
            if (!(await access.Rows(who, acl, Perm.ViewItems, ct)).All) return false;
        return true;
    }

    /// <summary>Whether the person holds <paramref name="perm"/> on one record (same predicate as lists).</summary>
    public async Task<bool> Can(UserContext who, FormRow form, ParsedSchema schema, Guid recordId, Perm perm, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        if (who.IsSystem) return true;
        var args = new DynamicParameters();
        return await Holds(await Predicate(who, form, schema, perm, args, ct), args, form, recordId, tx, ct);
    }

    /// <summary>
    /// Whether the person may comment on one record — and so attach files to it, name people in its comments and be
    /// suggested them: its owner, or Comment on it through the same predicate as every list. The row filters of the
    /// assignments that grant Comment apply (those of the record's own ACL when it has unique permissions), so Comment
    /// granted on some records — a branch's, say — is none on the others the person merely views (AccessService.Effective
    /// ORs the bits of every matching assignment whatever its row filter, so RecordPerms cannot decide this). Checked
    /// inside <paramref name="tx"/> on the record as that transaction left it. Callers check the record is readable and
    /// not in the recycle bin.
    /// </summary>
    public async Task<bool> CanComment(UserContext who, FormRow form, ParsedSchema schema, Guid recordId, Guid? ownerId, NpgsqlTransaction? tx = null,
        CancellationToken ct = default) =>
        who.IsSystem || (who.User is { } u && ownerId == u.Id) || await Can(who, form, schema, recordId, Perm.Comment, tx, ct);

    /// <inheritdoc cref="CanComment(UserContext, FormRow, ParsedSchema, Guid, Guid?, NpgsqlTransaction?, CancellationToken)"/>
    public Task<bool> CanComment(UserContext who, FormRow form, ParsedSchema schema, RecordRow row, NpgsqlTransaction? tx = null, CancellationToken ct = default) =>
        CanComment(who, form, schema, row.Id, row.OwnerId, tx, ct);

    /// <summary>
    /// Whether the person may edit one record as the record page decides it (permissions.edit): not in the recycle bin,
    /// EditItems on it through the same predicate as every list and, for a record of a process case, ManageLists as well —
    /// such a record is edited from the kartable — and no open step of its case about them (<see cref="AboutThem"/>). What
    /// the record page grants its editors (attaching as one, removing files others attached) follows it, never EditItems alone.
    /// <paramref name="about"/>: <see cref="AboutThem"/> when the caller has asked it already (the record page).
    /// </summary>
    public async Task<bool> CanEdit(UserContext who, FormRow form, ParsedSchema schema, RecordRow row, NpgsqlTransaction? tx = null, CancellationToken ct = default,
        bool? about = null)
    {
        if (row.DeletedAt is not null || !await Can(who, form, schema, row.Id, Perm.EditItems, tx, ct)) return false;
        if (row.ProcessInstanceId is null || who.IsSystem) return true;
        return (await RecordPerms(who, form, row.SecurableId, ct)).Has(Perm.ManageLists) && !(about ?? await AboutThem(who, row, ct));
    }

    /// <summary>
    /// Whether an open step of the record's case — or of a case of its call tree — is about the person (<see cref="Raval.Core.Forms.StepSubject"/>):
    /// while it is open they change the case's record outside its steps no more than they manage the case — not by an edit,
    /// a board's move, a bulk change, a new owner, a delete or a restore. Its managers do. Never for the system or a record of no case.
    /// </summary>
    public async Task<bool> AboutThem(UserContext who, RecordRow row, CancellationToken ct = default) =>
        row.ProcessInstanceId is { } instance && (await CasesAboutThem(who, [instance], ct)).Count > 0;

    /// <summary>The cases among <paramref name="instances"/> an open step of which is about the person (<see cref="AboutThem"/>, for a page of records).</summary>
    public async Task<IReadOnlySet<Guid>> CasesAboutThem(UserContext who, IReadOnlyCollection<Guid> instances, CancellationToken ct = default) =>
        who.IsSystem || instances.Count == 0 || caseSteps.FirstOrDefault() is not { } steps ? new HashSet<Guid>() : await steps.AboutThem(who, instances, ct);

    /// <summary>Whether the person reads one record through its permissions (<see cref="InternalPredicate"/>): reads and
    /// writes its internal comments.</summary>
    public async Task<bool> CanReadInternal(UserContext who, FormRow form, ParsedSchema schema, Guid recordId, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        if (who.IsSystem) return true;
        var args = new DynamicParameters();
        return await Holds(await InternalPredicate(who, form, schema, args, ct), args, form, recordId, tx, ct);
    }

    private async Task<bool> Holds(string pred, DynamicParameters args, FormRow form, Guid recordId, NpgsqlTransaction? tx, CancellationToken ct)
    {
        args.Add("rid", recordId);
        args.Add("fid", form.Id);
        var sql = $"select exists(select 1 from forms.records r {Join} where r.id = @rid and r.form_id = @fid and {pred})";
        if (tx is not null) return await tx.Connection!.ExecuteScalarAsync<bool>(tx.Cmd(sql, args, ct));
        return await db.Scalar<bool>(sql, args, ct);
    }

    /// <summary>Creating records: AddItems on the form, unless the list is closed for edits (itemLevel edit = none) for non-designers.</summary>
    public async Task DemandCreate(UserContext who, FormRow form, CancellationToken ct = default)
    {
        who.Require();
        var p = await access.Effective(who, form.SecurableId, ct);
        if (!p.Has(Perm.AddItems)) throw AccessService.Refusal(form.SecurableId, "اجازهٔ ثبت در این فرم را ندارید.");
        if (form.LiveSettings.ItemEdit == "none" && !p.Has(Perm.ManageLists)) throw ApiException.Forbidden("ثبت مورد جدید در این فهرست بسته است.");
    }

    /// <summary>Effective permissions on a record: its own ACL when it has unique permissions, otherwise the form's.</summary>
    public async Task<Perm> RecordPerms(UserContext who, FormRow form, Guid? recordSecurableId, CancellationToken ct = default)
    {
        if (recordSecurableId is { } sid && await access.Securable(sid, ct) is { Inherits: false }) return await access.Effective(who, sid, ct);
        return await access.Effective(who, form.SecurableId, ct);
    }

    // ------------------------------------------------------------------ field resolution (conditions, sorting)

    /// <summary>SQL of a field or system column for conditions; null when unknown or (for people without ViewSensitive) sensitive.
    /// A grid's rows are read without their sensitive cells then — the schema's and <paramref name="secretCells"/>, cells
    /// other versions made sensitive (text operators would otherwise probe them).</summary>
    public static (string Sql, FieldKind Kind)? Resolve(ParsedSchema schema, string name, bool allowSensitive, IEnumerable<string>? secretCells = null)
    {
        if (SystemFields.ByKey.TryGetValue(name, out var s)) return (s.Sql, s.Kind);
        var f = schema.Field(name);
        if (f is null || (f.Sensitive && !allowSensitive)) return null;
        if (!allowSensitive && f.Type == "grid"
            && (f.Components ?? []).Where(c => c.Sensitive).Select(c => c.Key).Concat(secretCells ?? []).Distinct().ToList() is { Count: > 0 } secret)
            return (GridRows(f, "r.data", secret), FieldKind.TextArray);
        return FieldSql(f, "r.data");
    }

    /// <summary>A grid's rows as JSON text (as <see cref="FieldSql"/> reads them) with the given cells removed.</summary>
    private static string GridRows(FieldDef grid, string col, IEnumerable<string> without)
    {
        var k = Lit(grid.Key);
        var keys = "array[" + string.Join(", ", without.Select(Lit)) + "]::text[]";
        return $"array(select case when jsonb_typeof(x) = 'object' then (x - {keys})::text else x::text end " +
               $"from jsonb_array_elements(case when jsonb_typeof({col}->{k}) = 'array' then {col}->{k} else '[]'::jsonb end) x)";
    }

    /// <summary>A field key as an SQL string literal (keys are identifiers once linted; drafts are not, so always quote).</summary>
    public static string Lit(string key) => "'" + key.Replace("'", "''") + "'";

    public static (string Sql, FieldKind Kind) FieldSql(FieldDef f, string col)
    {
        var k = Lit(f.Key);
        string Arr(string elem) => $"array(select {elem} from jsonb_array_elements(case when jsonb_typeof({col}->{k}) = 'array' then {col}->{k} else '[]'::jsonb end) x)";
        return f.Type switch
        {
            "user" or "group" or "orgUnit" => ($"({col}->{k}->>'id')", FieldKind.Text),
            "users" => (Arr("x->>'id'"), FieldKind.TextArray),
            "files" => (Arr("x->>'name'"), FieldKind.TextArray),
            "grid" => (Arr("x::text"), FieldKind.TextArray),
            "file" or "image" or "signature" => ($"({col}->{k}->>'name')", FieldKind.Text),
            // several records: the list of their values (FieldTypes.Kind)
            "lookup" when f.Multiple => (Arr("(case when jsonb_typeof(x) = 'object' then x->>'value' else x #>> '{}' end)"), FieldKind.TextArray),
            "lookup" => ($"(case when jsonb_typeof({col}->{k}) = 'object' then {col}->{k}->>'value' else {col}->>{k} end)", FieldKind.Text),
            // date-only values are Tehran midnight (core.try_timestamptz), as ConditionEvaluator.StoredDate reads "yyyy-mm-dd"
            "date" => ($"core.try_timestamptz({col}->>{k})", FieldKind.Date),
            _ => (ConditionSql.JsonField(col, f.Key, FieldTypes.Kind(f)), FieldTypes.Kind(f)),
        };
    }

    /// <summary>A record's value as a condition compares it — the projection <see cref="FieldSql"/> makes in SQL (people and
    /// units by id, lookups by value, a lookup of several records and a list of people as the list of them, files by name,
    /// a grid's rows as JSON text); dates stay "yyyy-mm-dd", which the evaluator and the SQL read as Tehran midnight.
    /// (Automation's FormsBridge.ConditionValue makes the same projection.)</summary>
    public static JsonNode? ConditionValue(FieldDef f, JsonNode? v)
    {
        switch (f.Type)
        {
            case "user" or "group" or "orgUnit":
                return v is JsonObject o && J.Str(o, "id") is { } id ? JsonValue.Create(id) : null;
            case "users":
                return v is JsonArray ua ? new JsonArray(ua.OfType<JsonObject>().Select(x => J.Str(x, "id")).OfType<string>().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
            case "files":
                return v is JsonArray fa ? new JsonArray(fa.OfType<JsonObject>().Select(x => J.Str(x, "name")).OfType<string>().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
            case "file" or "image" or "signature":
                return v is JsonObject fo && J.Str(fo, "name") is { } name ? JsonValue.Create(name) : null;
            case "lookup":
                if (v is JsonArray refs) return new JsonArray(refs.Select(x => (JsonNode?)(x is JsonObject xo ? xo["value"]?.DeepClone() : x?.DeepClone())).ToArray());
                return v is JsonObject lo ? lo["value"]?.DeepClone() : v?.DeepClone();
            case "grid":
                return v is JsonArray rows ? new JsonArray(rows.Select(r => (JsonNode?)JsonValue.Create(r?.ToJsonString())).ToArray()) : null;
            default:
                return v?.DeepClone();
        }
    }

    /// <summary>Expression an ORDER BY uses for a field (and the expression index of "indexed" fields).</summary>
    public static string SortSql(FieldDef f, string col = "r.data")
    {
        var k = Lit(f.Key);
        return f.Type switch
        {
            "number" or "currency" or "percent" or "rating" or "slider" => $"core.try_numeric({col}->>{k})",
            "user" or "group" or "orgUnit" => $"({col}->{k}->>'name')",
            "lookup" => $"({col}->{k}->>'label')",
            "date" or "datetime" or "time" or "checkbox" or "switch" or "select" or "radio" => $"({col}->>{k})",
            _ => $"core.fa_normalize({col}->>{k})",
        };
    }

    /// <summary>Conditions typed by people: Jalali dates of date fields become ISO dates (the stored form).</summary>
    public static JsonNode? NormalizeCondition(JsonNode? cond, ParsedSchema schema)
    {
        if (cond is not JsonObject o) return cond?.DeepClone();
        var copy = new JsonObject();
        foreach (var (k, v) in o)
        {
            if (k is "all" or "any" && v is JsonArray arr) copy[k] = new JsonArray(arr.Select(x => NormalizeCondition(x, schema)).ToArray());
            else if (k == "not") copy[k] = NormalizeCondition(v, schema);
            else copy[k] = v?.DeepClone();
        }
        if (J.Str(copy, "field") is { } field && schema.Field(field) is { Type: "date" } && copy["value"] is { } value)
            copy["value"] = value is JsonArray va ? new JsonArray(va.Select(JalaliToIso).ToArray()) : JalaliToIso(value);
        return copy;
    }

    private static JsonNode? JalaliToIso(JsonNode? x)
    {
        // a Jalali day (ConditionEvaluator.JalaliDate) is the date fields store for it; a Jalali time stays the instant it is,
        // as row filters, reports and gateways read the same condition unnormalised
        if (x is not JsonValue || J.Text(x) is not { } s) return x?.DeepClone();
        if (Raval.Core.Conditions.ConditionEvaluator.JalaliDate(s) is { End: not null } day)
            return JsonValue.Create(Jalali.ToTehran(day.Start).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        return x.DeepClone();
    }

    // ------------------------------------------------------------------ field access by principal

    /// <summary>Fields hidden or read-only for this person (schema "access" of each field).</summary>
    public Task<Dictionary<string, string>> FieldAccess(UserContext who, ParsedSchema schema, CancellationToken ct = default) =>
        FieldAccess(who, schema.Fields, ct);

    /// <summary>The same for some fields of a schema.</summary>
    public async Task<Dictionary<string, string>> FieldAccess(UserContext who, IEnumerable<FieldDef> of, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (who.IsSystem || who.User is null) return result;
        var fields = of.Where(f => f.Access is { } a && (a.HiddenFor.Count > 0 || a.ReadOnlyFor.Count > 0)).ToList();
        if (fields.Count == 0) return result;
        var p = await access.Principals(who.User.Id, ct);
        foreach (var f in fields)
        {
            if (f.Access!.HiddenFor.Any(x => Matches(x, p))) result[f.Key] = "hidden";
            else if (f.Access.ReadOnlyFor.Any(x => Matches(x, p))) result[f.Key] = "readonly";
        }
        return result;
    }

    /// <summary>Field access of a record saved under <paramref name="schema"/> (its version): that version's rules and the
    /// current version's together — a field hidden or made read-only later is so for old records too (hidden wins).</summary>
    public async Task<Dictionary<string, string>> FieldAccess(UserContext who, ParsedSchema schema, ParsedSchema? current, CancellationToken ct = default)
    {
        var result = await FieldAccess(who, schema, ct);
        if (current is null || ReferenceEquals(current, schema)) return result;
        foreach (var (k, v) in await FieldAccess(who, current, ct))
            if (v == "hidden" || !result.ContainsKey(k)) result[k] = v;
        return result;
    }

    /// <summary>Whether a principal reference (field access, a workflow transition's «who») names this person.</summary>
    internal static bool Matches(PrincipalRefDef r, PrincipalSet p) => r.Type switch
    {
        "everyone" => true,
        "user" => r.Id == p.UserId,
        "group" => r.Id is { } g && p.Groups.Contains(g),
        "org_unit" => r.Id is { } u && (p.OrgUnitId == u || p.OrgUnitPath.Contains(u)),
        "role" => r.Id is { } ro && p.Roles.Any(h => h.RoleId == ro),
        _ => false,
    };

    /// <summary>Process states and field access combined: hidden beats readonly beats the step's own state.</summary>
    public static Dictionary<string, string> MergeStates(IReadOnlyDictionary<string, string>? step, IReadOnlyDictionary<string, string> access)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        if (step is not null) foreach (var (k, v) in step) merged[k] = v;
        foreach (var (k, v) in access)
        {
            if (v == "hidden" || merged.GetValueOrDefault(k) != "hidden") merged[k] = v;
        }
        return merged;
    }

    // ------------------------------------------------------------------ older versions

    /// <summary>What of the form's fields this person may not read on the records of older versions (see
    /// <see cref="VersionGuard"/>): fields hidden for them there, or sensitive there when <paramref name="canSensitive"/> is
    /// false. The current version's rules hold for every record and are applied apart.</summary>
    public async Task<VersionGuard> Guard(UserContext who, FormRow form, ParsedSchema current, bool canSensitive, CancellationToken ct = default)
    {
        var closedIn = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var sensitive = new HashSet<string>(StringComparer.Ordinal);
        var cells = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Note(FieldDef f)
        {
            if (f.Sensitive) sensitive.Add(f.Key);
            if (f.Type != "grid") return;
            foreach (var c in (f.Components ?? []).Where(c => c.Sensitive))
            {
                sensitive.Add(f.Key);
                if (!cells.TryGetValue(f.Key, out var set)) cells[f.Key] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(c.Key);
            }
        }
        foreach (var f in current.Fields) Note(f);
        foreach (var (version, fields) in await Restrictions(form, ct))
        {
            var fieldAccess = await FieldAccess(who, fields, ct);
            foreach (var f in fields)
            {
                Note(f);
                if (fieldAccess.GetValueOrDefault(f.Key) != "hidden" && !(f.Sensitive && !canSensitive)) continue;
                if (!closedIn.TryGetValue(f.Key, out var versions)) closedIn[f.Key] = versions = [];
                versions.Add(version);
            }
        }
        return new VersionGuard(closedIn.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal), sensitive,
            cells.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal));
    }

    /// <summary>The keys of the form's fields marked sensitive — or grids with a sensitive cell — in the current version or in
    /// an older one (also fields an older version had and the current one dropped): what never goes to a model, whichever
    /// version the data was captured under.</summary>
    public async Task<IReadOnlySet<string>> SensitiveInAnyVersion(FormRow form, ParsedSchema current, CancellationToken ct = default)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Note(FieldDef f)
        {
            if (f.Sensitive || (f.Type == "grid" && f.Components?.Any(c => c.Sensitive) == true)) keys.Add(f.Key);
        }
        foreach (var f in current.Fields) Note(f);
        foreach (var (_, fields) in await Restrictions(form, ct))
            foreach (var f in fields) Note(f);
        return keys;
    }

    // what each older version restricts, kept small per version (versions never change; their schemas are not kept for it)
    private readonly ConcurrentDictionary<(Guid Form, int Version), FieldDef[]> _restrictions = new();

    /// <summary>The fields of each version before the current one that restrict reading — hidden from someone, sensitive,
    /// or a grid with sensitive cells — oldest first (versions without any are left out).</summary>
    private async Task<List<(int Version, FieldDef[] Fields)>> Restrictions(FormRow form, CancellationToken ct)
    {
        var result = new List<(int, FieldDef[])>();
        if (form.CurrentVersion is not { } current || current <= 1) return result;
        var missing = Enumerable.Range(1, current - 1).Where(v => !_restrictions.ContainsKey((form.Id, v))).ToArray();
        if (missing.Length > 0)
        {
            var found = (await db.Query<(int Version, JsonObject Schema)>(
                "select version, schema from forms.form_versions where form_id = @formId and version = any(@missing)", new { formId = form.Id, missing }, ct))
                .ToDictionary(x => x.Version, x => x.Schema);
            foreach (var v in missing)
                _restrictions[(form.Id, v)] = found.TryGetValue(v, out var raw)
                    ? ParsedSchema.Parse(raw).Fields.Where(f => f.Sensitive || f.Access?.HiddenFor.Count > 0 || f.Components?.Any(c => c.Sensitive) == true).ToArray()
                    : [];
        }
        for (var v = 1; v < current; v++)
            if (_restrictions.TryGetValue((form.Id, v), out var fields) && fields.Length > 0) result.Add((v, fields));
        return result;
    }

    // ------------------------------------------------------------------ masking

    public const string MaskAll = "••••••";

    public static JsonNode Mask(FieldDef f, JsonNode? v)
    {
        if (f.Mask == "all" || v is not JsonValue) return JsonValue.Create(MaskAll);
        var s = J.Text(v) ?? "";
        return JsonValue.Create(s.Length <= 4 ? "••••" : "••••" + s[^4..]);
    }

    /// <summary>The masked form of a stored value, as the person saw it (a masked value sent back means "unchanged").</summary>
    public static bool IsMaskOf(FieldDef f, JsonNode? sent, JsonNode? stored) =>
        sent is JsonValue && !FormValidator.Empty(stored) && J.Text(sent) == J.Text(Mask(f, stored));

    /// <summary>A value in the shape <see cref="Mask"/> gives (no real value starts with the mask's dots).</summary>
    public static bool LooksMasked(JsonNode? v) => v is JsonValue && J.Text(v) is { } s && s.StartsWith("••••", StringComparison.Ordinal);

    /// <summary>The definition a field of a record is masked by: the field of the record's version when that is sensitive,
    /// else the current version's when it made the field sensitive since (null when neither is).</summary>
    public static FieldDef? SensitiveDef(FieldDef? own, FieldDef? current) =>
        own?.Sensitive == true ? own : current?.Sensitive == true ? current : null;

    /// <summary>The sensitive cells of a grid of a record: those of the grid in the record's version and those the current
    /// version made sensitive since (cell key → the definition its mask follows).</summary>
    public static Dictionary<string, FieldDef> SensitiveCells(FieldDef? own, FieldDef? current)
    {
        var cells = new Dictionary<string, FieldDef>(StringComparer.Ordinal);
        foreach (var grid in new[] { own, current })
            if (grid?.Type == "grid")
                foreach (var c in grid.Components ?? [])
                    if (c.Sensitive) cells.TryAdd(c.Key, c);
        return cells;
    }

    /// <summary>How much of value <paramref name="v"/> field <paramref name="f"/> shows a person without ViewSensitive: all of
    /// it (2: not sensitive), its last four characters (1: the default mask, «last4», on plain text) or nothing (0: the mask
    /// «all», or a value that is not plain text, which <see cref="Mask"/> hides whole).</summary>
    public static int Shows(FieldDef? f, JsonNode? v) => f?.Sensitive != true ? 2 : f.Mask == "all" || v is not JsonValue ? 0 : 1;

    /// <summary>Of the definitions a value was written or is read under, the sensitive one whose mask shows least of it (the
    /// mask «all» before the default one); null when none is sensitive. Data read across versions keeps the strongest mask
    /// of the versions it spans.</summary>
    public static FieldDef? StrongestMask(IEnumerable<FieldDef?> defs)
    {
        FieldDef? found = null;
        foreach (var f in defs)
            if (f?.Sensitive == true && (found is null || (f.Mask == "all" && found.Mask != "all"))) found = f;
        return found;
    }

    /// <summary>
    /// Data as this reader may see it: fields hidden for the person removed, sensitive fields and grid cells (of the
    /// record's version or of the current one) masked without ViewSensitive. Returns the masked keys.
    /// </summary>
    public static JsonObject ForReader(JsonObject data, ParsedSchema schema, ParsedSchema? current, bool canViewSensitive,
        IReadOnlyDictionary<string, string> fieldAccess, List<string> masked)
    {
        var o = (JsonObject)data.DeepClone();
        foreach (var (k, v) in fieldAccess) if (v == "hidden") o.Remove(k);
        if (canViewSensitive) return o;
        foreach (var key in o.Select(x => x.Key).ToList())
        {
            var f = schema.Field(key);
            var cf = current?.Field(key);
            var sensitive = SensitiveDef(f, cf);
            if (sensitive is not null && !FormValidator.Empty(o[key]))
            {
                o[key] = Mask(sensitive, o[key]);
                masked.Add(key);
                continue;
            }
            if (o[key] is JsonArray rows && SensitiveCells(f, cf) is { Count: > 0 } cells)
            {
                var any = false;
                foreach (var row in rows.OfType<JsonObject>())
                    foreach (var (cell, c) in cells)
                        if (!FormValidator.Empty(row[cell])) { row[cell] = Mask(c, row[cell]); any = true; }
                if (any) masked.Add(key);
            }
        }
        return o;
    }

    public static HashSet<string> SensitiveKeys(ParsedSchema schema) =>
        schema.Fields.Where(f => f.Sensitive).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// The fields one person may not read on the records of some older versions of a form only: hidden for them, or
/// sensitive without ViewSensitive, in the version a record was saved under — lists leave such a field out or mask it on
/// those records although a newer version lifted that (<see cref="RecordSecurity.ForReader"/>). Filters, sorts, groups,
/// board columns and lanes, calendar days, suggestions and lookup options read it there as empty (<see cref="Wrap"/>), and
/// automation's schedules a condition over it as false (<see cref="Shown"/>), so none of them reveals a value the list
/// does not show. The current version's rules hold for every record and are applied apart.
/// </summary>
public sealed class VersionGuard(IReadOnlyDictionary<string, int[]> closedIn, IReadOnlySet<string> sensitive, IReadOnlyDictionary<string, string[]> secretCells)
{
    /// <summary>No restriction (the system reads everything).</summary>
    public static readonly VersionGuard None = new(new Dictionary<string, int[]>(), new HashSet<string>(), new Dictionary<string, string[]>());

    /// <summary>Whether the records of some version do not show the field to the person.</summary>
    public bool Closed(string field) => closedIn.ContainsKey(field);

    /// <summary>The SQL of a field's value as the person reads it: null on the records of the versions that do not show it.</summary>
    public string Wrap(string field, string sql) => Versions(field) is { } list ? $"(case when r.form_version in ({list}) then null else {sql} end)" : sql;

    /// <summary>SQL: the record's version shows the field to the person (null when every version does). Automation reads a
    /// condition leaf over the field as false where it does not, as its runs do — a value read as empty (<see cref="Wrap"/>)
    /// would still make "is empty" or "≠" hold there.</summary>
    public string? Shown(string field) => Versions(field) is { } list ? $"(r.form_version not in ({list}))" : null;

    private string? Versions(string field) =>
        closedIn.TryGetValue(field, out var versions) ? string.Join(", ", versions.Select(v => v.ToString(CultureInfo.InvariantCulture))) : null;

    /// <summary>Whether the field, or a cell of the grid, is sensitive in the current version or in an older one.</summary>
    public bool Sensitive(string field) => sensitive.Contains(field);

    /// <summary>The cells of a grid sensitive in some version: its rows are read without them by people without ViewSensitive.</summary>
    public IReadOnlyCollection<string> SecretCells(string grid) => secretCells.TryGetValue(grid, out var cells) ? cells : [];
}
