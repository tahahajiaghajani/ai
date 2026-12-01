using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Core.Forms;
using static Raval.Modules.Reports.SystemDatasets;

namespace Raval.Modules.Reports;

/// <summary>A published form (its current version) as the semantic layer reads it.</summary>
public sealed class FormRow
{
    public Guid Id { get; set; }
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public int CurrentVersion { get; set; }
    public JsonObject? Schema { get; set; }
    public JsonObject? Settings { get; set; }
}

/// <summary>One field of a form schema (flattened; containers dropped).</summary>
public sealed record SchemaField(string Key, string Label, string Type, bool Sensitive, string? Mask, int? Decimals, IReadOnlyList<OptionDef> Options);

/// <summary>
/// One dataset per published form: system fields of the record (number, dates, creator, unit) plus every
/// reportable field of the schema — numbers become measures, dates time dimensions, choices dimensions with
/// option labels, people/units dimensions with names. Row security: the form's row access (all rows or the
/// row filters of the assignments granting "view"), the "own items" setting, item-level ACLs and — for people
/// who may only submit — their own records.
/// </summary>
public static class FormDatasets
{
    public const string Prefix = "form:";

    public static string KeyOf(string formKey) => Prefix + formKey;

    /// <summary>Reportable fields of a schema (same flattening as web/src/components/forms/schema.ts).</summary>
    public static List<SchemaField> Flatten(JsonObject? schema)
    {
        var list = new List<SchemaField>();
        void Walk(JsonArray? components)
        {
            if (components is null) return;
            foreach (var n in components)
            {
                if (n is not JsonObject c) continue;
                var type = c.Str("type") ?? "";
                switch (type)
                {
                    case "section": Walk(c["components"] as JsonArray); continue;
                    case "columns":
                        foreach (var col in c["columns"] as JsonArray ?? []) Walk((col as JsonObject)?["components"] as JsonArray);
                        continue;
                    case "tabs":
                        foreach (var tab in c["tabs"] as JsonArray ?? []) Walk((tab as JsonObject)?["components"] as JsonArray);
                        continue;
                }
                var key = c.Str("key");
                if (key is null) continue;
                var options = new List<OptionDef>();
                foreach (var o in c["options"] as JsonArray ?? [])
                {
                    if (o is JsonObject oo && oo["value"] is JsonValue v)
                        options.Add(new OptionDef(ConditionEvaluator.Str(v), oo.Str("label") ?? ConditionEvaluator.Str(v)));
                    else if (o is JsonValue s) options.Add(new OptionDef(ConditionEvaluator.Str(s), ConditionEvaluator.Str(s)));
                }
                var sensitive = c["sensitive"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
                int? decimals = c["decimals"] is JsonValue dv && dv.TryGetValue<int>(out var d) ? d : null;
                list.Add(new SchemaField(key, c.Str("label") ?? key, type, sensitive, c.Str("mask"), decimals, options));
            }
        }
        Walk(schema?["components"] as JsonArray);
        return list;
    }

    private static string Raw(string key) => $"(r.data->>{Lit(key)})";
    private static string Node(string key) => $"(r.data->{Lit(key)})";
    private static string JsonArr(string key) => $"(case when jsonb_typeof(r.data->{Lit(key)}) = 'array' then r.data->{Lit(key)} else '[]'::jsonb end)";

    /// <summary>Field definition of one schema field, or null when the type is not reportable (files, grids, rich text…).</summary>
    public static FieldDef? ToField(SchemaField f)
    {
        if (!SafeKey(f.Key)) return null;
        var k = f.Key;
        string[] syn = [];
        var mask = f.Mask is "last4" ? "last4" : "all";
        FieldDef? def = f.Type switch
        {
            "number" or "slider" or "rating" => Num(k, f.Label, $"rpt.num{Raw(k)}", f.Type == "rating" || f.Decimals == 0 ? "integer" : "decimal", syn: syn, dim: true),
            "currency" => Num(k, f.Label, $"rpt.num{Raw(k)}", "currency", "ریال", syn),
            "percent" => Num(k, f.Label, $"rpt.num{Raw(k)}", "decimal", "٪", syn),
            "calc" => Num(k, f.Label, $"rpt.num{Raw(k)}", "decimal", null, syn),
            "date" or "datetime" => Date(k, f.Label, $"rpt.ts{Raw(k)}", syn),
            "select" or "radio" => Select(k, f.Label, Raw(k), [.. f.Options], syn),
            "multiselect" or "checkboxes" => new FieldDef
            {
                Key = k, Label = f.Label, Type = FieldType.Multi, ElementType = FieldType.Select, Options = f.Options, Kind = FieldKind.TextArray,
                Sql = $"array(select coalesce(e->>'value', e #>> '{{}}') from jsonb_array_elements({JsonArr(k)}) e)", ArraySql = $"(select coalesce(e->>'value', e #>> '{{}}') as v from jsonb_array_elements({JsonArr(k)}) e)",
            },
            "checkbox" or "switch" => Bool(k, f.Label, $"rpt.bool{Raw(k)}", syn),
            "user" => new FieldDef { Key = k, Label = f.Label, Type = FieldType.User, Kind = FieldKind.Text, Sql = $"coalesce({Node(k)}->>'id', {Raw(k)})" },
            "users" => new FieldDef
            {
                Key = k, Label = f.Label, Type = FieldType.Multi, ElementType = FieldType.User, Kind = FieldKind.TextArray,
                Sql = $"array(select coalesce(e->>'id', e #>> '{{}}') from jsonb_array_elements({JsonArr(k)}) e)",
                ArraySql = $"(select coalesce(e->>'id', e #>> '{{}}') as v from jsonb_array_elements({JsonArr(k)}) e)",
            },
            "group" => new FieldDef { Key = k, Label = f.Label, Type = FieldType.Group, Kind = FieldKind.Text, Sql = $"coalesce({Node(k)}->>'id', {Raw(k)})" },
            "orgUnit" => new FieldDef { Key = k, Label = f.Label, Type = FieldType.Unit, Kind = FieldKind.Text, Sql = $"coalesce({Node(k)}->>'id', {Raw(k)})" },
            "lookup" => Text(k, f.Label, $"coalesce({Node(k)}->>'label', {Raw(k)})"),
            "text" or "hidden" or "autonumber" or "time" => Text(k, f.Label, Raw(k), hc: f.Type == "autonumber"),
            "email" or "phone" or "postalCode" => Text(k, f.Label, Raw(k), hc: true),
            "mobile" or "nationalCode" or "legalId" or "sheba" or "card" => Text(k, f.Label, Raw(k), hc: true),
            "textarea" => Text(k, f.Label, Raw(k), hc: true, dim: false),
            _ => null,
        };
        if (def is null) return null;
        if (!f.Sensitive) return def;
        return new FieldDef
        {
            Key = def.Key, Label = def.Label, Synonyms = def.Synonyms, Type = def.Type, Sql = def.Sql, Kind = def.Kind, Dimension = def.Dimension,
            Measure = def.Measure, Filterable = def.Filterable, Options = def.Options, Sensitive = true, Mask = mask, Format = def.Format, Unit = def.Unit,
            ArraySql = def.ArraySql, ArrayIsJsonb = def.ArrayIsJsonb, ElementType = def.ElementType, HighCardinality = def.HighCardinality,
        };
    }

    private static readonly OptionDef[] RecordStatus = [new("submitted", "ثبت‌شده"), new("archived", "بایگانی‌شده")];

    public static DatasetDef Build(FormRow form, IFormRecords? records)
    {
        var schemaFields = Flatten(form.Schema);
        // the forms module's own flattening wins for labels/options when it is installed
        if (records is not null && form.Schema is not null)
        {
            try
            {
                var official = records.Fields(form.Schema).ToDictionary(x => x.Key, StringComparer.Ordinal);
                schemaFields = schemaFields.Select(f => official.TryGetValue(f.Key, out var o)
                    ? f with
                    {
                        Label = string.IsNullOrWhiteSpace(o.Label) ? f.Label : o.Label,
                        Sensitive = f.Sensitive || o.Sensitive,
                        Options = o.Options.Count > 0 ? o.Options.Select(x => new OptionDef(x.Value, x.Label)).ToList() : f.Options,
                    }
                    : f).ToList();
            }
            catch { /* fall back to the schema as stored */ }
        }
        var fields = new List<FieldDef>();
        foreach (var sf in schemaFields)
            if (ToField(sf) is { } fd && fields.All(x => x.Key != fd.Key)) fields.Add(fd);
        var taken = fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        string Sys(string key) => taken.Contains(key) ? "_" + key : key;

        var createdAt = Sys("createdAt");
        var createdBy = Sys("createdBy");
        var orgUnit = Sys("orgUnit");
        fields.AddRange(
        [
            Date(createdAt, "تاریخ ثبت", "r.created_at", ["تاریخ ایجاد", "زمان ثبت", "ثبت"]),
            Date(Sys("updatedAt"), "آخرین تغییر", "r.updated_at", ["تاریخ تغییر"]),
            Ref(FieldType.User, createdBy, "ثبت‌کننده", "r.created_by", ["ایجاد کننده", "ثبت کننده", "درخواست دهنده"]),
            Ref(FieldType.User, Sys("owner"), "مالک", "r.owner_id", ["صاحب"]),
            Ref(FieldType.Unit, orgUnit, "واحد ثبت", "r.org_unit_id", ["واحد", "واحد سازمانی"]),
            Select(Sys("status"), "وضعیت رکورد", "r.status", RecordStatus),
            Text(Sys("number"), "شماره", "r.number", ["شماره رکورد", "شماره درخواست"], hc: true),
            Bool(Sys("inProcess"), "مرتبط با فرایند", "(r.process_instance_id is not null)"),
        ]);

        var title = PersianTitle(form);
        var synonyms = new List<string> { form.Title, form.Key };
        var bare = StripFormWord(form.Title);
        if (bare != form.Title) synonyms.Add(bare);
        // «درخواست وام» is also asked about as «وام»
        var words = bare.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2 && GenericLead.Contains(words[0])) synonyms.Add(string.Join(' ', words[1..]));
        var measure = fields.FirstOrDefault(f => f.Format == "currency") ?? fields.FirstOrDefault(f => f.Measure && !f.Key.StartsWith('_'));
        return new DatasetDef
        {
            Key = KeyOf(form.Key), Label = title, Noun = bare, Group = "form",
            Description = $"رکوردهای فرم «{form.Title}» (نسخهٔ {form.CurrentVersion}).",
            Synonyms = [.. synonyms.Distinct()],
            From = "forms.records r",
            Fields = fields, DefaultTime = createdAt, MeField = createdBy, UnitField = orgUnit, DefaultMeasureField = measure?.Key,
            SecurableId = form.SecurableId, WorkspaceId = form.WorkspaceId, FormId = form.Id, FormVersion = form.CurrentVersion,
            ScopeOf = (sc, ds, ct) => RecordScope(sc, form, schemaFields, ct),
        };
    }

    private static readonly HashSet<string> GenericLead = ["درخواست", "فرم", "ثبت", "فهرست", "لیست", "پرونده", "گزارش", "اطلاعات", "سامانه", "پرسشنامه"];

    private static string PersianTitle(FormRow f) => f.Status == "archived" ? f.Title + " (بایگانی)" : f.Title;

    private static string StripFormWord(string title)
    {
        var t = title.Trim();
        foreach (var w in new[] { "فرم ", "فهرست " })
            if (t.StartsWith(w, StringComparison.Ordinal) && t.Length > w.Length + 1) return t[w.Length..].Trim();
        return t;
    }

    /// <summary>Record fields that access row filters (on a form securable) may name: schema fields first, then record columns.</summary>
    public static (string Sql, FieldKind Kind)? RecordRowField(string name, IReadOnlyList<SchemaField> schema)
    {
        var sf = schema.FirstOrDefault(x => x.Key == name);
        if (sf is not null && ToField(sf) is { } fd) return (fd.Sql, fd.Kind);
        switch (name)
        {
            case "createdBy" or "created_by": return ("r.created_by", FieldKind.Uuid);
            case "ownerId" or "owner_id" or "owner": return ("r.owner_id", FieldKind.Uuid);
            case "orgUnitId" or "org_unit_id" or "orgUnit": return ("r.org_unit_id", FieldKind.Uuid);
            case "status": return ("r.status", FieldKind.Text);
            case "number": return ("r.number", FieldKind.Text);
            case "createdAt" or "created_at": return ("r.created_at", FieldKind.Date);
            case "updatedAt" or "updated_at": return ("r.updated_at", FieldKind.Date);
        }
        return SafeKey(name) ? ($"(r.data->>{Lit(name)})", FieldKind.Text) : null;
    }

    private static async Task<Scope> RecordScope(ScopeContext sc, FormRow form, IReadOnlyList<SchemaField> schema, CancellationToken ct)
    {
        var ps = new SqlParams("sf");
        var basePredicate = $"r.form_id = {ps.Add(form.Id)} and r.deleted_at is null and r.status <> 'draft'";
        if (await sc.SeesEverything(ct)) return new Scope { Predicate = basePredicate, Args = ps.Values, ViewSensitive = true };
        var p = await sc.Principals(ct);
        if (p is null || !p.Active) return Scope.Hidden;
        var eff = await sc.Effective(form.SecurableId, ct);
        var rows = await sc.Rows(form.SecurableId, Perm.ViewItems, ct);
        var me = ps.Add(p.UserId);
        var parts = new List<string>();
        if (rows.Allowed)
        {
            string container;
            if (rows.All) container = "true";
            else
            {
                var dp = new DynamicParameters();
                var compiler = new ConditionSql(n => RecordRowField(n, schema), await sc.Condition(ct), dp, "sff_");
                container = "(" + string.Join(" or ", rows.Filters.Select(f => compiler.Compile(f))) + ")";
                ps.Merge(dp);
            }
            var ownOnly = form.Settings?["itemLevel"]?["read"] is JsonValue rv && rv.TryGetValue<string>(out var read) && read == "own" && !eff.Has(Perm.ManageLists);
            if (ownOnly) container = $"{container} and (r.created_by = {me} or r.owner_id = {me})";
            parts.Add($"(r.securable_id is null and {container})");
        }
        else if (eff.Has(Perm.AddItems))
        {
            // people who may only submit report on their own submissions («درخواست‌های من»)
            parts.Add($"(r.securable_id is null and (r.created_by = {me} or r.owner_id = {me}))");
        }
        var acls = await sc.ViewAcls(ct);
        if (acls.Count > 0)
        {
            var aclParam = ps.Add(acls.ToArray());
            parts.Add($"(r.securable_id is not null and exists (select 1 from iam.securables s where s.id = r.securable_id and s.acl_id = any({aclParam})))");
            if (parts.Count == 1)
            {
                // nothing at the form level: the dataset exists for this person only when some record is shared with them
                var any = await sc.Db.Scalar<bool>("""
                    select exists (select 1 from forms.records r join iam.securables s on s.id = r.securable_id
                                   where r.form_id = @form and r.deleted_at is null and s.acl_id = any(@acls))
                    """, new { form = form.Id, acls = acls.ToArray() }, ct);
                if (!any) return Scope.Hidden;
            }
        }
        if (parts.Count == 0) return Scope.Hidden;
        return new Scope
        {
            Predicate = $"{basePredicate} and ({string.Join(" or ", parts)})",
            Args = ps.Values,
            ViewSensitive = eff.Has(Perm.ViewSensitive),
            CanExport = eff.Has(Perm.ExportData),
        };
    }

    public static Task<IEnumerable<FormRow>> Load(Raval.Core.Data.Db db, CancellationToken ct) => db.Query<FormRow>("""
        select f.id, f.key, f.title, f.status, f.workspace_id, f.securable_id, f.current_version, f.settings, v.schema
        from forms.forms f join forms.form_versions v on v.form_id = f.id and v.version = f.current_version
        where f.deleted_at is null and f.status in ('published', 'archived') and f.current_version is not null
        order by f.title
        """, ct: ct);
}
