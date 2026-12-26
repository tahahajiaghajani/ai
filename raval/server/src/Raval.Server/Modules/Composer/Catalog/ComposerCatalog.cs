using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Catalog;

/// <summary>
/// What the person composing may see of what exists (docs/spec/COMPOSER.md §1 part K), each part trimmed exactly like the
/// list or picker the person would use for it:
/// - forms and lists: published, of a workspace that is not archived, with BrowseStructure (<see cref="FormStore.Visible"/>,
///   as /api/forms and the designer's form picker); their fields' definitions only, never a record;
/// - processes: BrowseStructure or StartProcess (as /api/processes), with whether the person may design one and whether its
///   draft holds unpublished work;
/// - decision tables of the workspace: BrowseStructure or DesignProcess on the workspace (as /api/processes/reference);
/// - connections: those the person may put in a model (<see cref="ConnectionStore.List"/> with usableOnly);
/// - roles, unit kinds and skills: the catalogue every designer's properties panel offers;
/// - whether the person may browse the directory (ViewDirectory): without it nobody, no group and no unit is found by name.
/// Nothing is cached: every stage loads it again as the person, so a right lost mid-way is lost for the composer too.
/// </summary>
public sealed class ComposerCatalog(Db db, AccessService access, FormStore forms, ConnectionStore connections) : IComposerCatalog
{
    /// <summary>Most processes read (their step names are parsed from the BPMN).</summary>
    public const int MaxProcesses = 400;
    /// <summary>Most forms and lists read with their fields.</summary>
    public const int MaxForms = 600;

    public async Task<CatalogSnapshot> Load(UserContext who, Guid workspaceId, CancellationToken ct = default)
    {
        var workspace = await db.One<WorkspaceRow>("select id, name, securable_id from core.workspaces where id = @workspaceId",
            new { workspaceId }, ct);
        var global = who.User is null && !who.IsSystem ? Perm.None : await access.Global(who, ct);
        var formList = await Forms(who, ct);
        return new CatalogSnapshot
        {
            WorkspaceId = workspaceId,
            WorkspaceName = workspace?.Name ?? "",
            CanViewDirectory = ViewsDirectory(who, global),
            Roles = await Roles(ct),
            UnitKinds = [.. await db.Query<string>("select distinct kind from iam.org_units where deleted_at is null and kind is not null order by kind", ct: ct)],
            Forms = formList,
            Fields = KnownFields(formList),
            Processes = await Processes(who, ct),
            Decisions = workspace is null ? [] : await Decisions(who, workspace, ct),
            Connections = await Connections(who, ct),
            Skills = [.. await db.Query<CatalogSkill>("select id, code, name from iam.skills where deleted_at is null order by name, id", ct: ct)],
        };
    }

    /// <summary>Whether people, groups and units are found by name for this person: ViewDirectory, as every picker — never for an API
    /// token, which reaches what its scope names and never the directory through a draft (docs/spec/COMPOSER.md §9). The one rule of the
    /// snapshot and of the directory's names and hints (<see cref="ComposerDirectory"/>).</summary>
    internal static bool ViewsDirectory(UserContext who, Perm global) => who.IsSystem || global.Has(Perm.ViewDirectory) && who.User?.IsApiToken != true;

    private sealed class WorkspaceRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Guid SecurableId { get; set; }
    }

    // ------------------------------------------------------------------------------------------ roles
    /// <summary>Every business role with how many active people hold it now and in how many units (a holding without a unit
    /// counts as a unit of its own: the role everywhere). Counts decide the assignment rule; they are never shown.</summary>
    private async Task<List<CatalogRole>> Roles(CancellationToken ct) =>
    [
        .. await db.Query<CatalogRole>("""
            select r.id, r.code, r.name,
                   count(distinct u.id)::int as holders,
                   count(distinct coalesce(ur.org_unit_id, '00000000-0000-0000-0000-000000000000'::uuid)) filter (where u.id is not null)::int as units
            from iam.roles r
            left join iam.user_roles ur on ur.role_id = r.id and (ur.valid_to is null or ur.valid_to > now())
                 and (ur.org_unit_id is null or exists (select 1 from iam.org_units ou where ou.id = ur.org_unit_id and ou.deleted_at is null))
            left join iam.users u on u.id = ur.user_id and u.status = 'active' and u.deleted_at is null
            group by r.id, r.code, r.name
            order by r.name, r.id
            """, ct: ct),
    ];

    // ------------------------------------------------------------------------------------------ forms and fields
    private async Task<List<CatalogForm>> Forms(UserContext who, CancellationToken ct)
    {
        var list = new List<CatalogForm>();
        foreach (var (form, _) in (await forms.Visible(who, null, null, null, true, ct)).Take(MaxForms))
        {
            if (form.CurrentVersion is not { } version) continue;
            if (await forms.Version(form.Id, version, ct) is not { } v) continue;
            list.Add(new CatalogForm
            {
                Id = form.Id, WorkspaceId = form.WorkspaceId, Key = form.Key, Title = form.Title, Kind = form.Kind, Version = version,
                Fields = FieldsOf(v.Raw, v.Parsed),
            });
        }
        return list;
    }

    /// <summary>The value fields of a published schema with the component that defines each (a copy: the schema is cached).</summary>
    internal static List<CatalogField> FieldsOf(JsonObject raw, Forms.Model.ParsedSchema parsed)
    {
        var components = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        Walk(raw["components"] as JsonArray, components, parsed);
        var result = new List<CatalogField>();
        foreach (var entry in parsed.Entries)
        {
            var f = entry.Field;
            if (string.IsNullOrEmpty(f.Key)) continue;
            var def = components.TryGetValue(f.Key, out var c) ? (JsonObject)c.DeepClone() : new JsonObject { ["key"] = f.Key, ["type"] = f.Type, ["label"] = f.Label };
            result.Add(new CatalogField
            {
                Key = f.Key, Label = f.Label, Type = f.Type, Required = f.Required, Sensitive = f.Sensitive,
                Options = f.Options?.Select(o => o.Label ?? o.Value ?? "").Where(o => o.Length > 0).ToList() ?? [],
                Definition = def,
                Conditional = entry.ContainerConditions.Count > 0 || !string.IsNullOrWhiteSpace(f.VisibleIf) || !string.IsNullOrWhiteSpace(f.RequiredIf),
            });
        }
        return result;
    }

    /// <summary>Components in order, containers walked first (a field's own definition is the first component with its key;
    /// a grid's columns come after the grid, so they never stand for a field of the form).</summary>
    private static void Walk(JsonArray? list, Dictionary<string, JsonObject> into, Forms.Model.ParsedSchema parsed)
    {
        if (list is null) return;
        foreach (var node in list)
        {
            if (node is not JsonObject o) continue;
            if (o["key"] is JsonValue k && k.TryGetValue<string>(out var key) && parsed.ByKey.ContainsKey(key) && !into.ContainsKey(key))
            {
                into[key] = o;
                // a value component's own components (a grid's columns) are not the form's fields
                if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "grid") continue;
            }
            Walk(o["components"] as JsonArray, into, parsed);
            if (o["columns"] is JsonArray cols)
                foreach (var col in cols) Walk((col as JsonObject)?["components"] as JsonArray, into, parsed);
            if (o["tabs"] is JsonArray tabs)
                foreach (var tab in tabs) Walk((tab as JsonObject)?["components"] as JsonArray, into, parsed);
        }
    }

    /// <summary>
    /// The fields of all these forms by their normalised label: for each label the definition most forms share (type and key),
    /// taken from the form published most recently among them; the forms having it, how many.
    /// </summary>
    internal static List<KnownField> KnownFields(IReadOnlyList<CatalogForm> forms)
    {
        var byLabel = new Dictionary<string, List<(CatalogForm Form, CatalogField Field, int Order)>>(StringComparer.Ordinal);
        var order = 0;
        foreach (var form in forms)
            foreach (var field in form.Fields)
            {
                var n = ComposerText.Norm(field.Label);
                if (n.Length == 0) continue;
                if (!byLabel.TryGetValue(n, out var l)) byLabel[n] = l = [];
                l.Add((form, field, order++));
            }
        var result = new List<KnownField>();
        foreach (var (norm, uses) in byLabel)
        {
            var best = uses.GroupBy(u => (u.Field.Type, u.Field.Key))
                .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(u => u.Form.Version)).ThenBy(g => g.Key.Key, StringComparer.Ordinal)
                .First();
            var pick = best.OrderByDescending(u => u.Form.Version).ThenBy(u => u.Order).First();
            // the strictest mark of the forms using this key: sensitive when any is, the whole value masked when any masks it so
            var sameKey = uses.Where(u => u.Field.Key == pick.Field.Key).ToList();
            var definition = (JsonObject)pick.Field.Definition.DeepClone();
            if (sameKey.Any(u => u.Field.Sensitive))
            {
                definition["sensitive"] = true;
                var masks = sameKey.Where(u => u.Field.Sensitive).Select(u => u.Field.Definition["mask"]?.ToString()).ToList();
                definition["mask"] = masks.Contains("all") ? "all" : masks.FirstOrDefault(m => !string.IsNullOrEmpty(m)) ?? "last4";
            }
            result.Add(new KnownField
            {
                NormalizedLabel = PersianText.Normalize(pick.Field.Label),
                Label = pick.Field.Label, Key = pick.Field.Key, Type = pick.Field.Type, Sensitive = sameKey.Any(u => u.Field.Sensitive),
                Definition = definition,
                Forms = [.. uses.Select(u => u.Form.Title).Distinct()],
                Count = uses.Select(u => u.Form.Id).Distinct().Count(),
            });
        }
        return [.. result.OrderByDescending(k => k.Count).ThenBy(k => k.Label, StringComparer.Ordinal)];
    }

    // ------------------------------------------------------------------------------------------ processes
    private sealed class ProcessRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public Guid SecurableId { get; set; }
        public string Key { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Status { get; set; } = "";
        public int? CurrentVersion { get; set; }
        public string? DraftXml { get; set; }
        public string? PublishedXml { get; set; }
    }

    private async Task<List<CatalogProcess>> Processes(UserContext who, CancellationToken ct)
    {
        var rows = await db.Query<ProcessRow>("""
            select p.id, p.workspace_id, p.securable_id, p.key, p.name, p.description, p.status, p.current_version, p.draft_xml,
                   v.bpmn_xml as published_xml
            from bpm.processes p
            join core.workspaces w on w.id = p.workspace_id and w.archived_at is null
            left join bpm.process_versions v on v.process_id = p.id and v.version = p.current_version
            where p.deleted_at is null
            order by p.updated_at desc, p.id desc
            limit @n
            """, new { n = MaxProcesses }, ct);
        await access.Warm(rows.Select(r => r.SecurableId), ct);
        var list = new List<CatalogProcess>();
        foreach (var p in rows)
        {
            var perms = await access.Effective(who, p.SecurableId, ct);
            if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.StartProcess)) continue;
            var draftChanged = p.CurrentVersion is null
                ? !Pipeline.ComposerCommit.Untouched(p.DraftXml)
                : p.PublishedXml is null || !string.Equals(p.PublishedXml, p.DraftXml, StringComparison.Ordinal);
            list.Add(new CatalogProcess
            {
                Id = p.Id, WorkspaceId = p.WorkspaceId, Key = p.Key, Name = p.Name, Description = p.Description, Status = p.Status,
                CurrentVersion = p.CurrentVersion,
                // a draft nobody published is its designers' to read: someone who may only start the process gets the published steps
                Steps = StepNames(p.PublishedXml ?? (perms.Has(Perm.BrowseStructure) ? p.DraftXml : null)),
                CanDesign = perms.Has(Perm.DesignProcess), DraftChanged = draftChanged,
            });
        }
        return list;
    }

    /// <summary>Names of the person steps of a model, in document order (at most 30).</summary>
    internal static List<string> StepNames(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return [];
        try
        {
            var model = BpmnParser.Parse(xml).Model;
            if (model is null) return [];
            return [.. model.Nodes.Values.Where(n => n.Type is NodeTypes.UserTask or NodeTypes.ManualTask && !string.IsNullOrWhiteSpace(n.Name))
                .Select(n => PersianText.Clean(n.Name!)).Distinct().Take(30)];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return [];
        }
    }

    // ------------------------------------------------------------------------------------------ decisions, connections
    private async Task<List<CatalogNamed>> Decisions(UserContext who, WorkspaceRow workspace, CancellationToken ct)
    {
        var perms = await access.Effective(who, workspace.SecurableId, ct);
        if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.DesignProcess)) return [];
        return [.. await db.Query<CatalogNamed>(
            "select key, name from bpm.decisions where deleted_at is null and workspace_id = @id order by name, id", new { id = workspace.Id }, ct)];
    }

    private async Task<List<CatalogNamed>> Connections(UserContext who, CancellationToken ct)
    {
        if (who.User is null && !who.IsSystem) return [];
        return [.. (await connections.List(who, usableOnly: true, ct)).Select(c => new CatalogNamed(
            c["name"]?.GetValue<string>() ?? "", c["title"]?.GetValue<string>() ?? "")).Where(c => c.Key.Length > 0)];
    }
}
