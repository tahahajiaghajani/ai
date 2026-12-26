using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Modules.Documents;
using RecordSecurity = Raval.Modules.Forms.Services.RecordSecurity;

namespace Raval.Modules.Reports;

/// <summary>Runtime settings of reports and analytics («گزارش‌ها»).</summary>
[SettingsSection("reports", Perm.ManageSystem)]
public sealed class ReportSettings
{
    /// <summary>statement_timeout of one report query.</summary>
    public int QueryTimeoutSeconds { get; set; } = 20;
    /// <summary>Most rows one query returns (grouped rows or listed records).</summary>
    public int MaxRows { get; set; } = 5000;
    /// <summary>How long an identical query (same SQL and parameters, i.e. same access) is answered from memory.</summary>
    public int CacheSeconds { get; set; } = 60;
    /// <summary>Natural-language questions may use the AI model (the rule-based parser always works).</summary>
    public bool AiQuestions { get; set; } = true;
    /// <summary>Narratives may be polished by the AI model (numbers are verified against the data).</summary>
    public bool AiNarrative { get; set; } = true;
    /// <summary>Daily insights job (forecast, anomalies, bottlenecks, SLA risk, workload).</summary>
    public bool InsightsEnabled { get; set; } = true;
    /// <summary>Tehran time of the daily insights job.</summary>
    public string InsightsAt { get; set; } = "05:30";
    /// <summary>The insights job may ask the AI model for recommendations (background priority).</summary>
    public bool AiRecommendations { get; set; } = true;
}

/// <summary>How a field behaves in reports (casts, aggregations, labels).</summary>
public enum FieldType { Text, Number, Date, Bool, Select, Multi, User, Unit, Group, Process, Library, Workspace }

public sealed record OptionDef(string Value, string Label);

/// <summary>A field of a dataset: a SQL expression over the dataset's FROM clause with Persian labels and synonyms.
/// Identifiers in compiled queries come only from these definitions; values only from parameters.</summary>
public sealed class FieldDef
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public string[] Synonyms { get; init; } = [];
    public required FieldType Type { get; init; }
    /// <summary>SQL expression of the value (typed: numeric, timestamptz, boolean, uuid or text).</summary>
    public required string Sql { get; init; }
    /// <summary>How ConditionSql compares it (filters and access row filters).</summary>
    public FieldKind Kind { get; init; } = FieldKind.Text;
    public bool Dimension { get; init; } = true;
    /// <summary>Numeric fields that can be summed/averaged.</summary>
    public bool Measure { get; init; }
    public bool Filterable { get; init; } = true;
    public IReadOnlyList<OptionDef>? Options { get; init; }
    public bool Sensitive { get; init; }
    /// <summary>last4 | all</summary>
    public string Mask { get; init; } = "all";
    /// <summary>integer | decimal | currency | percent (0..1 ratio) | hours | days | seconds | mb</summary>
    public string? Format { get; init; }
    public string? Unit { get; init; }
    /// <summary>Multi-valued fields: SQL of the array (jsonb or text[]) unnested when the field is a dimension.</summary>
    public string? ArraySql { get; init; }
    public bool ArrayIsJsonb { get; init; } = true;
    /// <summary>Multi-valued fields: type of one element (Text, Select, User…).</summary>
    public FieldType ElementType { get; init; } = FieldType.Text;
    /// <summary>Mostly unique values (numbers, names): listed but not suggested as a grouping.</summary>
    public bool HighCardinality { get; init; }
    public string? Description { get; init; }
    /// <summary>Stages a grouping by this field goes through (a funnel draws them in this order): SQL of a number per row whose
    /// average orders the groups — a process step by how long after its case starts it comes. A select's stages are its options.</summary>
    public string? StageSql { get; init; }
    /// <summary>A column of a row related to the dataset's own (a form's case columns): its name and options read in a question about
    /// the dataset, but never choose the dataset («درخواست‌های در جریان» stays about process cases).</summary>
    public bool Related { get; init; }

    public bool IsTime => Type == FieldType.Date;
    public bool IsNumeric => Type == FieldType.Number;

    /// <summary>The same field read with other SQL (how one person reads it, <see cref="Scope.Read"/>).</summary>
    public FieldDef ReadAs(string sql, string? arraySql) => Copy(sql, arraySql, Related);

    /// <summary>The same field as a column of a related row (<see cref="Related"/>).</summary>
    public FieldDef OfRelated() => Copy(Sql, ArraySql, related: true);

    private FieldDef Copy(string sql, string? arraySql, bool related) => new()
    {
        Key = Key, Label = Label, Synonyms = Synonyms, Type = Type, Sql = sql, Kind = Kind, Dimension = Dimension, Measure = Measure,
        Filterable = Filterable, Options = Options, Sensitive = Sensitive, Mask = Mask, Format = Format, Unit = Unit, ArraySql = arraySql,
        ArrayIsJsonb = ArrayIsJsonb, ElementType = ElementType, HighCardinality = HighCardinality, Description = Description, StageSql = StageSql,
        Related = related,
    };

    public string? OptionLabel(string? value)
    {
        if (value is null || Options is null) return null;
        foreach (var o in Options) if (o.Value == value) return o.Label;
        return null;
    }
}

/// <summary>
/// A dataset of the semantic layer («منبع داده»): a FROM clause, fields with Persian labels and its own row
/// security (<see cref="ScopeOf"/>), which every compiled query ANDs into its WHERE clause.
/// </summary>
public sealed class DatasetDef
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    /// <summary>Singular noun of one row («پرونده»), used in narratives and descriptions.</summary>
    public required string Noun { get; init; }
    public string? Description { get; init; }
    public string[] Synonyms { get; init; } = [];
    /// <summary>process | form | document | directory | admin</summary>
    public required string Group { get; init; }
    public required string From { get; init; }
    public required IReadOnlyList<FieldDef> Fields { get; init; }
    public string? DefaultTime { get; init; }
    /// <summary>Field meaning "mine" («کارهای من» → assignee).</summary>
    public string? MeField { get; init; }
    /// <summary>Field meaning "my unit".</summary>
    public string? UnitField { get; init; }
    /// <summary>Numeric field summed when a question asks «مجموع» without naming one.</summary>
    public string? DefaultMeasureField { get; init; }
    /// <summary>The columns a list of the dataset starts with («فهرست پرونده‌ها» without naming any): what names a row first.</summary>
    public IReadOnlyList<string> ListFields { get; init; } = [];
    /// <summary>Container securable (form, process) when the dataset belongs to one.</summary>
    public Guid? SecurableId { get; init; }
    public Guid? WorkspaceId { get; init; }
    public Guid? FormId { get; init; }
    public int FormVersion { get; init; }
    /// <summary>Fields RQL names otherwise (field key → RQL name): a form's record columns are <c>$createdAt</c>, <c>$createdBy</c> …
    /// as in the records list, so the same RQL text filters both.</summary>
    public IReadOnlyDictionary<string, string> RqlNames { get; init; } = NoRqlNames;
    public required Func<ScopeContext, DatasetDef, CancellationToken, Task<Scope>> ScopeOf { get; init; }
    /// <summary>Its scope is narrower when the rows go to a model (<see cref="ScopeContext.ForAi"/>): not everything a person
    /// reads of it may reach a model (documents of libraries whose AI is not open to them).</summary>
    public bool AiScoped { get; init; }

    public static readonly IReadOnlyDictionary<string, string> NoRqlNames = new Dictionary<string, string>();

    private Dictionary<string, FieldDef>? _byKey;
    public FieldDef? Field(string? key)
    {
        if (key is null) return null;
        _byKey ??= Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);
        return _byKey.GetValueOrDefault(key);
    }

    /// <summary>The dataset as one person sees it (their <paramref name="scope"/>): fields hidden for them (a form field's
    /// «hiddenFor» access) do not exist — no dimension, measure, filter, time range, value list or question can name them —
    /// and the others read as <see cref="Scope.Read"/> says (empty on the records of form versions that hide or mask them).</summary>
    public DatasetDef For(Scope scope)
    {
        var hidden = scope.HiddenFields;
        var read = scope.Read;
        if (read is null && (hidden.Count == 0 || !Fields.Any(f => hidden.Contains(f.Key)))) return this;
        string? Keep(string? key) => key is not null && hidden.Contains(key) ? null : key;
        return new DatasetDef
        {
            Key = Key, Label = Label, Noun = Noun, Description = Description, Synonyms = Synonyms, Group = Group, From = From,
            Fields = Fields.Where(f => !hidden.Contains(f.Key)).Select(f => read is null ? f : read(f)).ToList(),
            DefaultTime = Keep(DefaultTime), MeField = Keep(MeField), UnitField = Keep(UnitField), DefaultMeasureField = Keep(DefaultMeasureField),
            ListFields = [.. ListFields.Where(k => !hidden.Contains(k))], SecurableId = SecurableId, WorkspaceId = WorkspaceId, FormId = FormId, FormVersion = FormVersion, RqlNames = RqlNames, ScopeOf = ScopeOf,
            AiScoped = AiScoped,
        };
    }
}

/// <summary>Row security of one dataset for one person: a SQL predicate (with its parameters) ANDed into every query.</summary>
public sealed class Scope
{
    public static readonly Scope Hidden = new() { Visible = false, Predicate = "false" };
    public bool Visible { get; init; } = true;
    /// <summary>Joins after the dataset's FROM that depend on the person (e.g. the version of a document they read);
    /// their parameters are in <see cref="Args"/>.</summary>
    public string? Joins { get; init; }
    public string Predicate { get; init; } = "true";
    public IReadOnlyDictionary<string, object?> Args { get; init; } = new Dictionary<string, object?>();
    /// <summary>Sensitive fields unmasked.</summary>
    public bool ViewSensitive { get; init; }
    /// <summary>Excel export allowed.</summary>
    public bool CanExport { get; init; } = true;
    /// <summary>Fields that do not exist for this person (form field access «hiddenFor»), see <see cref="DatasetDef.For"/>.</summary>
    public IReadOnlySet<string> HiddenFields { get; init; } = NoFields;
    /// <summary>How this person reads a field, when not as defined (form datasets: empty on the records of the older versions
    /// that hide it from them or mask it, RecordSecurity.Guard), see <see cref="DatasetDef.For"/>.</summary>
    public Func<FieldDef, FieldDef>? Read { get; init; }
    /// <summary>
    /// The rows whose sensitive values the person reads, when that is decided row by row (form datasets: a record with
    /// permissions of its own follows its own ACL for «دیدن داده‌های حساس», as the records list masks it): SQL over the
    /// dataset's rows, or null when <see cref="ViewSensitive"/> holds for every row the person reads. With
    /// <see cref="ViewSensitive"/> only these rows take part where sensitive values decide a report (filters, groups, sorts,
    /// time ranges, aggregates) and the others are listed masked; without it, masked columns show these rows' values. Values
    /// shown keep their type (QueryCompiler selects the masks apart).
    /// </summary>
    public string? SensitiveRows { get; init; }
    /// <summary>Fields sensitive in some version of the form (the current one or an older one): their values are sensitive on
    /// the records of those versions (<see cref="SensitiveRows"/>, and no model reads them).</summary>
    public IReadOnlySet<string> SensitiveKeys { get; init; } = NoFields;
    /// <summary>Fields whose masked values do not read with their own <see cref="FieldDef.Mask"/> on every row (form datasets: the
    /// records of an older version are masked as that version masks them, as in the records list): field key → SQL of the
    /// style ('all' or 'last4') of each row.</summary>
    public IReadOnlyDictionary<string, string> MaskStyles { get; init; } = NoStyles;
    /// <summary>
    /// Fields the person reads on some rows only, for a rule of their own rather than sensitivity (a form's case columns: on the
    /// records whose case they may see, the process module's rule): field key → those rows and the mask the others show. The fields
    /// read as empty on the other rows (<see cref="Read"/>), so no filter, measure, time range or sort reads them there; a grouping
    /// or a list shows those rows the mask. Withheld on every row (<see cref="Withholding.Rows"/> "false"), a field is masked
    /// (<see cref="QueryCompiler.Masked"/>: counted only).
    /// </summary>
    public IReadOnlyDictionary<string, Withholding> Withheld { get; init; } = NoWithheld;

    /// <summary>Whether the field's values are sensitive on some rows (its own flag, or an older form version's).</summary>
    public bool Secret(FieldDef f) => f.Sensitive || SensitiveKeys.Contains(f.Key);

    /// <summary>SQL of the style a field's values are masked with (the mode of rpt.mask), row by row where it varies.</summary>
    public string MaskStyle(FieldDef f) => MaskStyles.TryGetValue(f.Key, out var sql) ? sql : f.Mask == "last4" ? "'last4'" : "'all'";

    public static readonly IReadOnlySet<string> NoFields = new HashSet<string>();
    public static readonly IReadOnlyDictionary<string, string> NoStyles = new Dictionary<string, string>();
    public static readonly IReadOnlyDictionary<string, Withholding> NoWithheld = new Dictionary<string, Withholding>();
}

/// <summary>A field read on some rows only (<see cref="Scope.Withheld"/>): SQL of the rows that show its value ("false" for none) and of
/// what the others show in its place (the mask, null where there is nothing to hide).</summary>
public sealed record Withholding(string Rows, string Mask);

/// <summary>
/// Per-request access facts (principals, effective permissions, ACL sets) shared by the scopes of every dataset
/// a request touches. "Now" is rounded to the minute so identical queries hit the result cache.
/// </summary>
public sealed class ScopeContext(UserContext who, AccessService access, Db db)
{
    private readonly Dictionary<Guid, Perm> _effective = [];
    private readonly Dictionary<string, Scope> _scopes = [];
    private readonly Dictionary<string, object> _memo = [];
    private readonly Dictionary<(Guid, Perm), RowAccess> _rows = [];
    private HashSet<Guid>? _aclsView;
    private HashSet<Guid>? _aclsMonitor;
    private HashSet<Guid>? _aclsSensitive;
    private PrincipalSet? _principals;
    private Perm? _global;

    public UserContext Who { get; } = who;
    public AccessService Access { get; } = access;
    public Db Db { get; } = db;
    /// <summary>The documents module's read scope (documents a person sees, and which of their versions).</summary>
    public DocAccess Documents { get; init; } = null!;
    /// <summary>The forms module's record rules (field access, and what older form versions hide or mask).</summary>
    public RecordSecurity Records { get; init; } = null!;
    public DateTime NowUtc { get; init; } = RoundToMinute(DateTime.UtcNow);
    /// <summary>
    /// For numbers shown to everyone who reads all of a container (daily insights, computed in the system context): only
    /// items that follow the container's permissions count — records and cases with unique permissions of their own are
    /// left out, since such readers may not see them.
    /// </summary>
    public bool ContainerOnly { get; init; }
    /// <summary>
    /// The rows go to a model (a narrative's facts): datasets marked <see cref="DatasetDef.AiScoped"/> read only what a model
    /// may be given for the person — documents of libraries whose AI is open to them, with «استفاده از هوش مصنوعی»
    /// (DocAccess.Scope(forAi)).
    /// </summary>
    public bool ForAi { get; init; }
    public bool IsSystem => Who.IsSystem;
    public Guid UserId => Who.User?.Id ?? Guid.Empty;

    public static DateTime RoundToMinute(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

    public async Task<PrincipalSet?> Principals(CancellationToken ct = default)
    {
        if (Who.User is null) return null;
        return _principals ??= await Access.Principals(Who.User.Id, ct);
    }

    public async Task<ConditionContext> Condition(CancellationToken ct = default)
    {
        var p = await Principals(ct);
        return p?.Context(Who.Ip, NowUtc) ?? new ConditionContext { NowUtc = NowUtc };
    }

    public async Task<Perm> Effective(Guid securableId, CancellationToken ct = default)
    {
        if (_effective.TryGetValue(securableId, out var p)) return p;
        p = await Access.Effective(Who, securableId, ct);
        _effective[securableId] = p;
        return p;
    }

    public async Task<Perm> Global(CancellationToken ct = default) => _global ??= await Access.Global(Who, ct);

    public async Task<RowAccess> Rows(Guid container, Perm required, CancellationToken ct = default)
    {
        if (_rows.TryGetValue((container, required), out var r)) return r;
        r = await Access.Rows(Who, container, required, ct);
        _rows[(container, required)] = r;
        return r;
    }

    /// <summary>The dataset's row scope for this person (computed once per request).</summary>
    public async Task<Scope> ScopeFor(DatasetDef ds, CancellationToken ct = default)
    {
        if (_scopes.TryGetValue(ds.Key, out var s)) return s;
        s = await ds.ScopeOf(this, ds, ct);
        _scopes[ds.Key] = s;
        return s;
    }

    /// <summary>A value computed once per request (e.g. the process scope shared by instances, tasks and activity).</summary>
    public async Task<T> Memo<T>(string key, Func<Task<T>> factory) where T : class
    {
        if (_memo.TryGetValue(key, out var v)) return (T)v;
        var r = await factory();
        _memo[key] = r;
        return r;
    }

    /// <summary>System context, or a system administrator without separation of duties (AccessService gives them every
    /// permission on every securable, items with unique permissions included).</summary>
    public async Task<bool> SeesEverything(CancellationToken ct = default)
    {
        if (IsSystem) return true;
        var p = await Principals(ct);
        return p is { Active: true, IsSystemAdmin: true } && (await Effective(WellKnown.SystemSecurable, ct)).Has(Perm.ViewItems);
    }

    /// <summary>ACL roots (items with unique permissions) the person may read.</summary>
    public async Task<HashSet<Guid>> ViewAcls(CancellationToken ct = default) => _aclsView ??= await Access.AclIdsWith(Who, Perm.ViewItems, ct);

    /// <summary>ACL roots (items with unique permissions) on which the person sees sensitive values unmasked.</summary>
    public async Task<HashSet<Guid>> SensitiveAcls(CancellationToken ct = default) => _aclsSensitive ??= await Access.AclIdsWith(Who, Perm.ViewSensitive, ct);

    /// <summary>ACL roots on which the person may monitor process cases (cases with unique permissions, as the process module decides).</summary>
    public async Task<HashSet<Guid>> MonitorAcls(CancellationToken ct = default) => _aclsMonitor ??= await Access.AclIdsWith(Who, Perm.MonitorInstances, ct);
}

/// <summary>Collects SQL parameters with unique names (scope predicates, filters, time ranges).</summary>
public sealed class SqlParams
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
    private readonly string _prefix;
    private int _n;

    public SqlParams(string prefix = "p") => _prefix = prefix;

    public IReadOnlyDictionary<string, object?> Values => _values;

    /// <summary>Adds a value and returns its placeholder ("@p3").</summary>
    public string Add(object? value)
    {
        var name = $"{_prefix}{_n++}";
        _values[name] = value;
        return "@" + name;
    }

    public void Merge(IReadOnlyDictionary<string, object?> other)
    {
        foreach (var (k, v) in other) _values[k] = v;
    }

    /// <summary>Copies the parameters a ConditionSql compiler added.</summary>
    public void Merge(DynamicParameters dp)
    {
        foreach (var name in dp.ParameterNames) _values[name] = dp.Get<object?>(name);
    }

    public DynamicParameters ToDapper()
    {
        var dp = new DynamicParameters();
        foreach (var (k, v) in _values) dp.Add(k, v);
        return dp;
    }
}

public static class JsonExt
{
    public static string? Str(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
