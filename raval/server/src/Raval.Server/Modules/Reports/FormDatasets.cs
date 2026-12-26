using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Core.Forms;
using static Raval.Modules.Reports.SystemDatasets;
using FormsFormRow = Raval.Modules.Forms.Services.FormRow;
using FormsSchema = Raval.Modules.Forms.Model.ParsedSchema;
using Workflow = Raval.Modules.Forms.Model.WorkflowDef;
using RecordSecurity = Raval.Modules.Forms.Services.RecordSecurity;
using VersionGuard = Raval.Modules.Forms.Services.VersionGuard;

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
/// option labels, people/units dimensions with names. Row security is the forms module's (RecordSecurity): the
/// form's row access (all rows or the row filters of the assignments granting "view"), the "own items" setting,
/// the submitter's own records, and records with unique permissions by their own ACL and its row filters. Fields
/// read as the records list shows them: the current version's field access and sensitivity, the older versions'
/// on their own records (RecordSecurity.Guard), and a record's own ACL for its sensitive values. The columns of a record's case
/// (<see cref="CaseFields"/>) follow the process module's rule instead: masked where the case is not the reader's to see.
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

    /// <summary>Types whose stored value is an object or a list (a person, a group or unit, a lookup's value and label, choices):
    /// the records list masks such a value whole (RecordSecurity.Mask), never by its last characters.</summary>
    private static readonly HashSet<string> Structured = ["user", "users", "group", "orgUnit", "lookup", "multiselect", "checkboxes"];

    /// <summary>How a sensitive field's values are masked: «last4» only when its schema asks for it and its value is one scalar.</summary>
    public static string MaskStyle(string type, string? mask) => mask == "last4" && !Structured.Contains(type) ? "last4" : "all";

    /// <summary>Field definition of one schema field, or null when the type is not reportable (files, grids, rich text…).</summary>
    public static FieldDef? ToField(SchemaField f)
    {
        if (!SafeKey(f.Key)) return null;
        var k = f.Key;
        string[] syn = [];
        var mask = MaskStyle(f.Type, f.Mask);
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
        var masks = new VersionMasks(form, [.. fields]);
        var taken = fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        string Sys(string key) => taken.Contains(key) ? "_" + key : key;
        // the record's columns, named in RQL as the records list names them ($createdAt …, FormSchema.SystemFields)
        var rqlNames = new Dictionary<string, string>(StringComparer.Ordinal);
        string Column(string name)
        {
            var key = Sys(name);
            rqlNames[key] = "$" + name;
            return key;
        }

        var createdAt = Column("createdAt");
        var createdBy = Column("createdBy");
        var orgUnit = Column("orgUnit");
        // a list of the form's records starts with their number, their first few fields (none confidential), date and submitter
        List<string> listFields = [Sys("number"), .. fields.Where(f => !f.Sensitive && (f.Dimension || f.IsNumeric)).Take(5).Select(f => f.Key), createdAt, createdBy];
        fields.AddRange(
        [
            Date(createdAt, "تاریخ ثبت", "r.created_at", ["تاریخ ایجاد", "زمان ثبت", "ثبت"]),
            Date(Column("updatedAt"), "آخرین تغییر", "r.updated_at", ["تاریخ تغییر"]),
            Ref(FieldType.User, createdBy, "ثبت‌کننده", "r.created_by", ["ایجاد کننده", "ثبت کننده", "درخواست دهنده"]),
            Ref(FieldType.User, Column("owner"), "مالک", "r.owner_id", ["صاحب"]),
            Ref(FieldType.Unit, orgUnit, "واحد ثبت", "r.org_unit_id", ["واحد", "واحد سازمانی"]),
            // the unit's «استان» (an org unit attribute, Provinces' codes): records by province, on the map too
            Select(Sys("orgUnitProvince"), "استان واحد ثبت", "(select ou.attributes->>'province' from iam.org_units ou where ou.id = r.org_unit_id)",
                Provinces.Options, ["استان واحد", "استان شعبه"]),
            Select(Column("status"), "وضعیت رکورد", "r.status", RecordStatus),
            Text(Column("number"), "شماره", "r.number", ["شماره رکورد", "شماره درخواست"], hc: true),
            // the title masks sensitive values and leaves out fields hidden from anyone (ValueText.Title)
            Text(Column("title"), "عنوان", "r.title", hc: true),
            Ref(FieldType.User, Column("updatedBy"), "آخرین ویرایشگر", "r.updated_by"),
            Bool(Sys("inProcess"), "مرتبط با فرایند", "(r.process_instance_id is not null)"),
        ]);
        // row filters resolve against the forms module's own reading of the schema
        var parsed = FormsSchema.Parse(form.Schema ?? new JsonObject());
        // the form's workflow (docs/spec/WORK.md §G): when a record's status last entered the «انجام‌شده» category
        // ($resolvedAt, a record column as in the records list) and the category of its status — a stored empty or unknown
        // status reads as the initial one (WorkflowDef.Effective). The category is a value of the status field: it is hidden
        // and closed on the records of a version wherever that field is (derived → the field it reads)
        var derived = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parsed.Workflow is { } wf && fields.FirstOrDefault(f => f.Key == wf.Field) is { Sensitive: false })
        {
            fields.Add(Date(Column("resolvedAt"), "تاریخ انجام", "r.resolved_at", ["زمان انجام"]));
            var category = Sys("statusCategory");
            var cases = string.Concat(wf.Statuses.Select(s => $" when {Lit(s.Value)} then {Lit(s.Category)}"));
            fields.Add(Select(category, "دستهٔ وضعیت", $"(case {Raw(wf.Field)}{cases} else {Lit(wf.Status(wf.Initial)?.Category ?? "todo")} end)",
                [.. Workflow.Categories.Select(c => new OptionDef(c, Workflow.CategoryLabels[c]))], ["دسته وضعیت"]));
            derived[category] = wf.Field;
        }

        var title = PersianTitle(form);
        var synonyms = new List<string> { form.Title, form.Key };
        var bare = StripFormWord(form.Title);
        if (bare != form.Title) synonyms.Add(bare);
        // «درخواست وام» is also asked about as «وام», and as «درخواست‌ها» (its noun, which process cases have only as a synonym)
        var words = bare.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2 && GenericLead.Contains(words[0])) synonyms.Add(string.Join(' ', words[1..]));
        if (NlParser.Tokens(bare) is { Length: >= 2 } stems && RecordNouns.Contains(stems[0])) synonyms.Add(stems[0]);
        var measure = fields.FirstOrDefault(f => f.Format == "currency") ?? fields.FirstOrDefault(f => f.Measure && !f.Key.StartsWith('_'));
        var caseKeys = new HashSet<string>(StringComparer.Ordinal);
        fields.AddRange(CaseFields(name =>
        {
            var key = Sys(name);
            caseKeys.Add(key);
            return key;
        }));
        return new DatasetDef
        {
            Key = KeyOf(form.Key), Label = title, Noun = bare, Group = "form",
            Description = $"رکوردهای فرم «{form.Title}» (نسخهٔ {form.CurrentVersion}).",
            Synonyms = [.. synonyms.Distinct()],
            From = WithCase,
            Fields = fields, DefaultTime = createdAt, MeField = createdBy, UnitField = orgUnit, DefaultMeasureField = measure?.Key, ListFields = listFields,
            SecurableId = form.SecurableId, WorkspaceId = form.WorkspaceId, FormId = form.Id, FormVersion = form.CurrentVersion, RqlNames = rqlNames,
            ScopeOf = (sc, ds, ct) => RecordScope(sc, form, parsed, masks, caseKeys, derived, ct),
        };
    }

    /// <summary>The records with their case (<c>process_instance_id</c>: the case the record was saved in) as <c>i</c>, the alias the
    /// process module's rule reads (<see cref="ProcessScope"/>). One case at most per record: a report that reads no case column leaves
    /// the join out (PostgreSQL removes an outer join to a unique key nothing reads).</summary>
    private const string WithCase = "forms.records r left join bpm.instances i on i.id = r.process_instance_id";

    /// <summary>
    /// The columns of a record's case, as the cases dataset reads them (empty on a record without one): its number, status, current
    /// steps (its open or waiting tasks, a case in parallel steps in each), start and end, duration, whether it is overdue, its due
    /// state and whether it ended on time. <paramref name="key"/> names each (a schema field of the same key keeps it). Who may not
    /// see a case reads them masked on its record (<see cref="CaseReading"/>). They are the case's (<see cref="FieldDef.Related"/>): a
    /// question does not choose the form by them.
    /// </summary>
    private static IEnumerable<FieldDef> CaseFields(Func<string, string> key) => new List<FieldDef>
    {
        Text(key("caseNumber"), "شمارهٔ پرونده", "i.number", ["شماره پرونده"], hc: true),
        Select(key("caseStatus"), "وضعیت پرونده", "i.status", InstanceStatus, ["وضعیت فرایند"]),
        new FieldDef
        {
            Key = key("caseStep"), Label = "مرحلهٔ جاری پرونده", Type = FieldType.Multi, ElementType = FieldType.Text, Kind = FieldKind.TextArray,
            Sql = "array(select distinct t.name from bpm.tasks t where t.instance_id = i.id and t.status in ('open', 'waiting') order by 1)",
            ArraySql = "(select distinct t.name as v from bpm.tasks t where t.instance_id = i.id and t.status in ('open', 'waiting'))",
            Synonyms = ["مرحله پرونده", "مرحله جاری", "گام جاری پرونده"],
        },
        Date(key("caseStartedAt"), "شروع پرونده", "i.started_at", ["تاریخ شروع پرونده"]),
        Date(key("caseEndedAt"), "پایان پرونده", "i.ended_at", ["تاریخ پایان پرونده"]),
        Num(key("caseDurationHours"), "مدت پرونده", "case when i.ended_at is not null then extract(epoch from (i.ended_at - i.started_at)) / 3600.0 end", "hours", "ساعت",
            ["مدت رسیدگی پرونده", "زمان رسیدگی پرونده"]),
        Bool(key("caseOverdue"), "تأخیر پرونده", "(case when i.id is not null then i.due_at is not null and coalesce(i.ended_at, now()) > i.due_at end)",
            ["پرونده معوق", "پرونده دارای تاخیر"]),
        Select(key("caseSlaStatus"), "وضعیت موعد پرونده", "i.sla_status", SlaStatus),
        Num(key("caseSlaMet"), "پایان به‌موقع پرونده", "case when i.due_at is null or i.ended_at is null then null when i.ended_at <= i.due_at then 1 else 0 end", "percent",
            syn: ["رعایت موعد پرونده"]),
    }.Select(f => f.OfRelated());

    /// <summary>What the person reads of a record's case columns in place of their values where the case is not theirs to see.</summary>
    private const string CaseMask = $"(case when i.id is not null then '{RecordSecurity.MaskAll}' end)";

    /// <summary>
    /// How the person reads a record's case columns: on the records whose case they may see — the process module's rule, as the cases
    /// dataset reads it (<see cref="ProcessScope"/>: monitoring the process, the case's own permissions, taking part in it) —, masked on
    /// the others, whatever they may read of the record (<see cref="Scope.Withheld"/>). Null when they see every case.
    /// </summary>
    private static async Task<(Func<FieldDef, FieldDef> Read, IReadOnlyDictionary<string, Withholding> Withheld)?> CaseReading(ScopeContext sc,
        IReadOnlySet<string> keys, SqlParams ps, CancellationToken ct)
    {
        var cases = await sc.Memo("process-scope", () => ProcessScope(sc, ct));
        if (cases.Visible && cases.Predicate == "true") return null;
        ps.Merge(cases.Args);
        var seen = cases.Visible ? $"(i.id is not null and ({cases.Predicate}))" : "false";
        var withheld = new Withholding(seen, CaseMask);
        FieldDef Read(FieldDef f) => !keys.Contains(f.Key) ? f
            : f.ReadAs($"(case when {seen} then {f.Sql} end)", f.ArraySql is null ? null : $"(select w.v from {f.ArraySql} w where {seen})");
        return (Read, keys.ToDictionary(k => k, _ => withheld, StringComparer.Ordinal));
    }

    /// <summary>Both readings of a field, either when the other is none.</summary>
    private static Func<FieldDef, FieldDef>? Both(Func<FieldDef, FieldDef>? first, Func<FieldDef, FieldDef>? then) =>
        first is null ? then : then is null ? first : f => then(first(f));

    private static readonly HashSet<string> GenericLead = ["درخواست", "فرم", "ثبت", "فهرست", "لیست", "پرونده", "گزارش", "اطلاعات", "سامانه", "پرسشنامه"];

    /// <summary>Leading words that name the form's records themselves (not «پرونده», the noun of process cases).</summary>
    private static readonly HashSet<string> RecordNouns = ["درخواست", "پرسشنامه"];

    private static string PersianTitle(FormRow f) => f.Status == "archived" ? f.Title + " (بایگانی)" : f.Title;

    private static string StripFormWord(string title)
    {
        var t = title.Trim();
        foreach (var w in new[] { "فرم ", "فهرست " })
            if (t.StartsWith(w, StringComparison.Ordinal) && t.Length > w.Length + 1) return t[w.Length..].Trim();
        return t;
    }

    /// <summary>
    /// Fields that access row filters (on a form or record securable) may name, resolved exactly as the forms module does
    /// (RecordSecurity.Resolve): schema fields, and the record columns as <c>$createdBy</c>, <c>$owner</c>, <c>$orgUnit</c>, <c>$status</c> …
    /// (FormSchema.SystemFields). Row filters are the administrator's rules, so sensitive fields resolve too.
    /// </summary>
    public static (string Sql, FieldKind Kind)? RecordRowField(string name, FormsSchema schema) => RecordSecurity.Resolve(schema, name, allowSensitive: true);

    /// <summary>Records that follow the form's permissions: no securable of their own, or one that still inherits.</summary>
    private const string RecordInherits = "(r.securable_id is null or exists (select 1 from iam.securables rs where rs.id = r.securable_id and rs.inherits))";

    /// <summary>The forms module's limit on ACLs decided one by one (RecordSecurity.UniquePart); beyond it, by the ACL only.</summary>
    private const int MaxUniqueAcls = 300;

    /// <summary>
    /// The forms module's read rule (RecordSecurity.Predicate for "view items"), without drafts: records that inherit
    /// follow the form's row access (all rows or the row filters of the granting assignments), narrowed to the person's
    /// own records by the «own items» setting for people who do not design the form, plus their own records when they
    /// may submit; records with unique permissions follow their own ACL, with that ACL's row filters. Fields the form
    /// hides from the person (field access «hiddenFor», RecordSecurity.FieldAccess) do not exist for them in reports;
    /// what an older version hides from them or masks reads as empty on its records (<see cref="Versions"/>), a record's
    /// own permissions decide whether its sensitive values are read (<see cref="SensitiveRows"/>), and a masked value is
    /// masked as its record's version masks it (<see cref="VersionMasks"/>) — as the records list.
    /// </summary>
    private static async Task<Scope> RecordScope(ScopeContext sc, FormRow form, FormsSchema schema, VersionMasks masks, IReadOnlySet<string> caseKeys,
        IReadOnlyDictionary<string, string> derived, CancellationToken ct)
    {
        var ps = new SqlParams("sf");
        var basePredicate = $"r.form_id = {ps.Add(form.Id)} and r.deleted_at is null and r.status <> 'draft'";
        var hidden = (await sc.Records.FieldAccess(sc.Who, schema, ct))
            .Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, source) in derived)
            if (hidden.Contains(source)) hidden.Add(key);
        if (await sc.SeesEverything(ct))
        {
            var (everyRead, everySecret) = await Versions(sc, form, schema, canSensitive: true, derived, ct);
            // insights for every reader of the form count no case with permissions of its own (ProcessScope)
            var everyCase = await CaseReading(sc, caseKeys, ps, ct);
            return new Scope
            {
                Predicate = sc.ContainerOnly ? $"{basePredicate} and {RecordInherits}" : basePredicate, Args = ps.Values, ViewSensitive = true, HiddenFields = hidden,
                Read = Both(everyRead, everyCase?.Read), SensitiveKeys = everySecret, Withheld = everyCase?.Withheld ?? Scope.NoWithheld,
            };
        }
        var p = await sc.Principals(ct);
        if (p is null || !p.Active) return Scope.Hidden;
        var eff = await sc.Effective(form.SecurableId, ct);
        var rows = await sc.Rows(form.SecurableId, Perm.ViewItems, ct);
        var ctx = await sc.Condition(ct);
        var dp = new DynamicParameters();
        var compiler = new ConditionSql(n => RecordRowField(n, schema), ctx, dp, "sff_");
        var own = $"r.owner_id = {ps.Add(p.UserId)}";
        var inherit = new List<string>();
        if (rows.Allowed)
        {
            var container = rows.All ? "true" : "(" + string.Join(" or ", rows.Filters.Select(f => compiler.Compile(f))) + ")";
            var ownOnly = form.Settings?["itemLevel"]?["read"] is JsonValue rv && rv.TryGetValue<string>(out var read) && read == "own" && !eff.Has(Perm.ManageLists);
            inherit.Add(ownOnly ? $"({container} and {own})" : container);
        }
        // people who may submit always see their own records («درخواست‌های من»)
        if (eff.Has(Perm.AddItems)) inherit.Add($"({own})");
        var parts = new List<string>();
        if (inherit.Count > 0) parts.Add($"({RecordInherits} and ({string.Join(" or ", inherit)}))");
        var (unique, readAcls) = await UniqueRecords(sc, await UniqueAcls(sc, form, ct), compiler, ps, ct);
        if (unique is not null) parts.Add(unique);
        ps.Merge(dp);
        if (parts.Count == 0) return Scope.Hidden;
        var canSensitive = eff.Has(Perm.ViewSensitive);
        var (reading, secret) = await Versions(sc, form, schema, canSensitive, derived, ct);
        var sensitiveRows = await SensitiveRows(sc, readAcls, canSensitive, ps, ct);
        var cases = await CaseReading(sc, caseKeys, ps, ct);
        return new Scope
        {
            Predicate = $"{basePredicate} and ({string.Join(" or ", parts)})",
            Args = ps.Values,
            ViewSensitive = canSensitive,
            CanExport = eff.Has(Perm.ExportData),
            HiddenFields = hidden,
            Read = Both(reading, cases?.Read),
            Withheld = cases?.Withheld ?? Scope.NoWithheld,
            SensitiveRows = sensitiveRows,
            SensitiveKeys = secret,
            // values are masked for them on some rows
            MaskStyles = secret.Count > 0 && (!canSensitive || sensitiveRows is not null) ? await masks.Styles(sc.Db, ct) : Scope.NoStyles,
        };
    }

    /// <summary>
    /// How the person reads the form's fields on the records of older versions, with the forms module's own guard
    /// (RecordSecurity.Guard, as the records list filters, sorts and groups): a field hidden from them in a record's version,
    /// or sensitive there while they read without «دیدن داده‌های حساس», reads as empty on that record — in filters, measures,
    /// groups, time ranges and listed rows alike. A column masked for them anyway (sensitive in the current version) stays
    /// masked there rather than empty. Also the fields sensitive in some version (for <see cref="SensitiveRows"/>). A dataset
    /// field read from a schema field (<paramref name="derived"/>: the status category from the status field) follows it.
    /// </summary>
    private static async Task<(Func<FieldDef, FieldDef>? Read, IReadOnlySet<string> Secret)> Versions(ScopeContext sc, FormRow form, FormsSchema schema,
        bool canSensitive, IReadOnlyDictionary<string, string> derived, CancellationToken ct)
    {
        var row = new FormsFormRow
        {
            Id = form.Id, Key = form.Key, Title = form.Title, Status = form.Status, WorkspaceId = form.WorkspaceId, SecurableId = form.SecurableId,
            CurrentVersion = form.CurrentVersion, Settings = form.Settings ?? new JsonObject(),
        };
        var guard = await sc.Records.Guard(sc.Who, row, schema, canSensitive, ct);
        var hiddenOnly = canSensitive ? guard : await sc.Records.Guard(sc.Who, row, schema, canSensitive: true, ct);
        var secret = schema.Fields.Where(f => guard.Sensitive(f.Key)).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, source) in derived)
            if (secret.Contains(source)) secret.Add(key);
        if (!schema.Fields.Any(f => guard.Closed(f.Key))) return (null, secret);
        return (f => Guarded(f, f.Sensitive && !canSensitive ? hiddenOnly : guard, derived.GetValueOrDefault(f.Key) ?? f.Key), secret);
    }

    /// <summary>A field read through a version guard: empty on the records of the versions that do not show it — or do not
    /// show the schema field it is read from, <paramref name="source"/> (VersionGuard.Wrap).</summary>
    private static FieldDef Guarded(FieldDef f, VersionGuard guard, string source)
    {
        if (!guard.Closed(source)) return f;
        var array = f.ArraySql is null ? null
            : f.ArrayIsJsonb ? $"(select g.v from {f.ArraySql} g where {guard.Wrap(source, "true")})"
            : guard.Wrap(source, f.ArraySql);
        return f.ReadAs(guard.Wrap(source, f.Sql), array);
    }

    /// <summary>
    /// How the records of each version of a form mask its sensitive fields, as the records list masks a record
    /// (RecordSecurity.SensitiveDef): with the field of the record's own version when it is sensitive there, else with the
    /// current one («••••••» when neither is) — field key → SQL of the style of each record, for the fields whose style is not
    /// the same on every record. Versions never change: they are read once per dataset definition (the catalogue rebuilds
    /// those every half minute), and only those with a sensitive field.
    /// </summary>
    private sealed class VersionMasks(FormRow form, IReadOnlyList<FieldDef> fields)
    {
        private IReadOnlyDictionary<string, string>? _styles;

        public async Task<IReadOnlyDictionary<string, string>> Styles(Raval.Core.Data.Db db, CancellationToken ct)
        {
            if (_styles is { } known) return known;
            var styles = new Dictionary<string, string>(StringComparer.Ordinal);
            if (form.CurrentVersion > 1)
            {
                // field key → version → its style there, for the older versions in which it is sensitive
                var older = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
                var versions = await db.Query<(int Version, JsonObject Schema)>("""
                    select version, schema from forms.form_versions
                    where form_id = @form and version < @current and jsonb_path_exists(schema, 'lax $.**.sensitive ? (@ == true || @ == "true")')
                    """, new { form = form.Id, current = form.CurrentVersion }, ct);
                foreach (var (version, schema) in versions)
                    foreach (var f in FormsSchema.Parse(schema).Fields.Where(f => f.Sensitive))
                    {
                        if (!older.TryGetValue(f.Key, out var byVersion)) older[f.Key] = byVersion = [];
                        byVersion[version] = MaskStyle(f.Type, f.Mask);
                    }
                foreach (var f in fields)
                {
                    if (!older.TryGetValue(f.Key, out var byVersion)) continue;
                    // the records of the current version, and of the versions in which the field is not sensitive
                    var usual = f.Sensitive ? f.Mask : "all";
                    var other = byVersion.Where(x => x.Value != usual).Select(x => x.Key).Order().ToList();
                    if (other.Count == 0) continue;
                    var list = string.Join(", ", other.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    styles[f.Key] = $"(case when r.form_version in ({list}) then '{(usual == "all" ? "last4" : "all")}' else '{usual}' end)";
                }
            }
            return _styles = styles;
        }
    }

    /// <summary>
    /// The records whose sensitive values the person reads, when the records' own permissions decide it (RecordSecurity: a
    /// record with permissions of its own is masked by its own ACL, and the records list filters, sorts and groups on sensitive
    /// values only over the records it shows them on): with «دیدن داده‌های حساس» on the form, every record but those whose own
    /// ACL withholds it; without, only those whose own ACL grants it. Null when that is every record or none of those the
    /// person reads (<paramref name="acls"/>: the ACLs of the records with permissions of their own that they read; the
    /// records they cannot see are no part of their reports).
    /// </summary>
    private static async Task<string?> SensitiveRows(ScopeContext sc, List<Guid> acls, bool canSensitive, SqlParams ps, CancellationToken ct)
    {
        if (acls.Count == 0) return null;
        var granted = (await sc.SensitiveAcls(ct)).Intersect(acls).ToArray();
        if (canSensitive)
            return granted.Length == acls.Count ? null
                : $"(r.securable_id is null or exists (select 1 from iam.securables rs where rs.id = r.securable_id and (rs.inherits or rs.acl_id = any({ps.Add(granted)}))))";
        return granted.Length == 0 ? null
            : $"(r.securable_id is not null and exists (select 1 from iam.securables rs where rs.id = r.securable_id and not rs.inherits and rs.acl_id = any({ps.Add(granted)})))";
    }

    /// <summary>The ACLs of the form's records with permissions of their own (submitted, not deleted).</summary>
    private static async Task<List<Guid>> UniqueAcls(ScopeContext sc, FormRow form, CancellationToken ct) =>
        (await sc.Db.Query<Guid>("""
            select distinct s.acl_id from forms.records r join iam.securables s on s.id = r.securable_id
            where r.form_id = @form and r.securable_id is not null and r.deleted_at is null and r.status <> 'draft' and not s.inherits
            """, new { form = form.Id }, ct)).ToList();

    /// <summary>Records of the form with unique permissions the person reads: per ACL, all of its records or those its
    /// row filters allow (RecordSecurity.UniquePart) — null when none — and the ACLs they read records of.</summary>
    private static async Task<(string? Sql, List<Guid> Acls)> UniqueRecords(ScopeContext sc, List<Guid> acls, ConditionSql compiler, SqlParams ps, CancellationToken ct)
    {
        var readable = new List<Guid>();
        if (acls.Count == 0) return (null, readable);
        string decided;
        if (acls.Count > MaxUniqueAcls)
        {
            readable.AddRange((await sc.ViewAcls(ct)).Intersect(acls));
            if (readable.Count == 0) return (null, readable);
            decided = $"rs.acl_id = any({ps.Add(readable.ToArray())})";
        }
        else
        {
            var all = new List<Guid>();
            var filtered = new List<string>();
            foreach (var acl in acls)
            {
                var rows = await sc.Rows(acl, Perm.ViewItems, ct);
                if (!rows.Allowed) continue;
                readable.Add(acl);
                if (rows.All) { all.Add(acl); continue; }
                filtered.Add($"(rs.acl_id = {ps.Add(acl)} and ({string.Join(" or ", rows.Filters.Select(f => compiler.Compile(f)))}))");
            }
            if (all.Count > 0) filtered.Insert(0, $"rs.acl_id = any({ps.Add(all.ToArray())})");
            if (filtered.Count == 0) return (null, readable);
            decided = string.Join(" or ", filtered);
        }
        return ($"(r.securable_id is not null and exists (select 1 from iam.securables rs where rs.id = r.securable_id and not rs.inherits and ({decided})))", readable);
    }

    public static Task<IEnumerable<FormRow>> Load(Raval.Core.Data.Db db, CancellationToken ct) => db.Query<FormRow>("""
        select f.id, f.key, f.title, f.status, f.workspace_id, f.securable_id, f.current_version, f.settings, v.schema
        from forms.forms f join forms.form_versions v on v.form_id = f.id and v.version = f.current_version
        where f.deleted_at is null and f.status in ('published', 'archived') and f.current_version is not null
        order by f.title
        """, ct: ct);
}
