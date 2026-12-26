using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Persian;
using Raval.Core.Seed;
using Raval.Core.Storage;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Services;
using Raval.Modules.Workspaces;
using FormLint = Raval.Modules.Forms.Validation.LintIssue;
using ProcessLint = Raval.Modules.Bpm.Model.LintIssue;

namespace Raval.Modules.Demo;

/// <summary>A workspace the demo built (<see cref="DemoContext.CreateWorkspace"/>, <see cref="DemoContext.Workspace"/>).</summary>
public sealed record DemoWorkspaceRef(Guid Id, Guid SecurableId, string Key, string Name);

/// <summary>A published form or list (<see cref="DemoContext.CreateForm"/>).</summary>
public sealed record DemoFormRef(Guid Id, Guid SecurableId, string Key, int Version);

/// <summary>A published process (<see cref="DemoContext.CreateProcess(string, string, string, SimpleModel, DemoProcessOptions?, CancellationToken)"/>);
/// <paramref name="Warnings"/>: the lint warnings it was published with (only those the caller allowed).</summary>
public sealed record DemoProcessRef(Guid Id, Guid SecurableId, string Key, int Version, IReadOnlyList<ProcessLint> Warnings);

/// <summary>A case the demo started (<see cref="DemoContext.StartCase"/>): its id and number.</summary>
public sealed record DemoCase(Guid Id, string Number, string ProcessKey);

/// <summary>One completed task (<see cref="DemoContext.CompleteTask"/>).</summary>
public sealed record DemoTaskDone(Guid TaskId, Guid CaseId, Guid? NextTaskId);

/// <summary>An open task of a case: its name, its assignee (username, null for a queue) and its candidates' usernames.</summary>
public sealed record DemoOpenTask(Guid Id, string Name, string? Assignee, IReadOnlyList<string> Candidates);

/// <summary>Where a case stands (<see cref="DemoContext.Case"/>): status (active, completed, …), the end it reached (the end
/// event's name) and its open tasks.</summary>
public sealed record DemoCaseState(Guid Id, string Number, string Status, string? EndReason, IReadOnlyList<DemoOpenTask> OpenTasks);

/// <summary>A library the demo built (<see cref="DemoContext.CreateLibrary"/>).</summary>
public sealed record DemoLibraryRef(Guid Id, Guid SecurableId, string Key, string Name);

/// <summary>The optional parts of a process (<see cref="DemoContext.CreateProcess(string, string, string, SimpleModel, DemoProcessOptions?, CancellationToken)"/>).</summary>
/// <param name="Settings">bpm.processes.settings, e.g. <c>{"titleTemplate": "جذب {{jobTitle}}"}</c>.</param>
/// <param name="AllowWarnings">Lint warning codes the process may be published with (e.g. "long_wait"); any other warning
/// refuses it, so the demo stays lint-clean unless a warning is wanted.</param>
/// <param name="By">Who designs it (default the demo administrator; must hold «طراحی فرایند» on the workspace).</param>
public sealed record DemoProcessOptions(string? Description = null, string? Category = null, string? Icon = null, JsonObject? Settings = null,
    IReadOnlyCollection<string>? AllowWarnings = null, string? By = null);

/// <summary>
/// Who a permission is given to (<see cref="DemoContext.Grant"/>): everyone, a person, a group (by its directory key), an org
/// unit (optionally with its sub-units) or a business role (optionally only its holders in a unit, and under it).
/// </summary>
public sealed record DemoPrincipal(string Type, string? Key = null, string? UnitKey = null, bool IncludeSubUnits = false)
{
    public static DemoPrincipal Everyone { get; } = new("everyone");
    public static DemoPrincipal Person(string username) => new("user", username);
    public static DemoPrincipal Group(string key) => new("group", key);
    public static DemoPrincipal Unit(string key, bool includeSubUnits = false) => new("org_unit", key, null, includeSubUnits);
    /// <param name="unitKey">Only the role's holders in that unit (null: every holder).</param>
    public static DemoPrincipal Role(string code, string? unitKey = null, bool includeSubUnits = false) => new("role", code, unitKey, includeSubUnits);
    public override string ToString() => Type == "everyone" ? "everyone" : $"{Type}:{Key}{(UnitKey is null ? "" : "@" + UnitKey)}";
}

/// <summary>
/// What a demo workspace (<see cref="IDemoWorkspace"/>, docs/spec/DEMO.md §4.1) builds with. Everything goes through the
/// server's own services as the person who would do it — the demo administrator designs, the people start and complete
/// their cases — so the audit trail, numbering, notifications and permissions are what real use leaves. Each call opens its
/// own service scope (the person is that scope's <see cref="UserContext"/>) and throws <see cref="InvalidOperationException"/>
/// saying what failed the moment anything is off; nothing is half-built quietly.
/// <para>Names: people by username, units by key (<see cref="DemoDirectory.RootKey"/> for «بانک نمونه»), roles by code, groups
/// by their directory key (<see cref="DemoDirectory.Groups"/>), workspaces, forms and processes by key. See DemoHr.cs for a
/// worked example of every call.</para>
/// </summary>
public sealed partial class DemoContext
{
    private readonly IServiceProvider _root;
    private readonly Dictionary<string, Person> _people = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (Guid Id, string Name)> _units = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _roles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Guid> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DemoWorkspaceRef> _workspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _hints = new(StringComparer.Ordinal);
    private readonly List<string> _notes = [];

    /// <summary>The session id the demo's people act under (audit trail: «demo-seed»).</summary>
    public const string SessionId = "demo-seed";

    internal DemoContext(IServiceProvider root, DemoSeedOptions options)
    {
        _root = root;
        Options = options;
        BuiltAt = root.GetRequiredService<ProcessClock>().UtcNow; // the engine's clock: a test may pin it
        Today = DateOnly.FromDateTime(Jalali.ToTehran(BuiltAt));
    }

    private sealed record Person(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin, string Status);

    public DemoSeedOptions Options { get; }

    /// <summary>When the package is built (UTC): the engine's clock as the seeding began — the machine's, or the instant a test
    /// pinned it to. The sample cases happen before it (<see cref="At"/>, <see cref="Ago"/>).</summary>
    public DateTime BuiltAt { get; }

    /// <summary>Today in Tehran (of <see cref="BuiltAt"/>): sample cases date themselves from it, so the package looks recent
    /// wherever it is imported.</summary>
    public DateOnly Today { get; }

    /// <summary>A date <paramref name="days"/> from <see cref="Today"/> as a form's date value (yyyy-MM-dd).</summary>
    public string Day(int days) => Today.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------------------------------ counts and notes
    public int Users { get; internal set; }
    public int Workspaces { get; private set; }
    public int Forms { get; private set; }
    public int Processes { get; private set; }
    public int Cases { get; private set; }
    public int Records { get; private set; }
    public int Documents { get; private set; }
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>A note for the operator (shown by <c>raval demo-package</c> and kept in the package manifest).</summary>
    public void Note(string text) => _notes.Add(text);

    /// <summary>The notes name the cases by the numbers <see cref="DemoTimes"/> gave them after their times (all at once: a
    /// case may take the number another gave up).</summary>
    internal void Renumbered(IReadOnlyCollection<DemoRenumbered> cases)
    {
        // a number two processes gave (no prefix) names neither for sure
        var map = cases.GroupBy(x => x.From, StringComparer.Ordinal).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().To, StringComparer.Ordinal);
        if (map.Count == 0) return;
        var numbers = new Regex(string.Join("|", map.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape)), RegexOptions.CultureInvariant);
        for (var i = 0; i < _notes.Count; i++) _notes[i] = numbers.Replace(_notes[i], m => map[m.Value]);
    }

    /// <summary>Adds a workspace name to <paramref name="username"/>'s <c>attributes.demoHint</c> (the quick sign-in shows where each
    /// person appears: «منابع انسانی»، «مدیریت پروژه»، «اسناد»). Written once at the end of seeding.</summary>
    public void Hint(string username, string workspaceName)
    {
        _ = User(username);
        if (!_hints.TryGetValue(username, out var list)) _hints[username] = list = [];
        if (!list.Contains(workspaceName)) list.Add(workspaceName);
    }

    internal IReadOnlyDictionary<string, List<string>> HintsByUser => _hints;

    // ------------------------------------------------------------------------------------------ services
    /// <summary>Runs <paramref name="work"/> in a fresh service scope as <paramref name="username"/> (that scope's
    /// <see cref="UserContext"/> is the person): for services this class does not wrap (decision tables, views, reports …).</summary>
    public async Task<T> With<T>(string username, Func<IServiceProvider, UserContext, Task<T>> work)
    {
        var who = As(username);
        await using var scope = _root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UserContext>().User = who.User;
        return await work(scope.ServiceProvider, who);
    }

    /// <inheritdoc cref="With{T}(string, Func{IServiceProvider, UserContext, Task{T}})"/>
    public Task With(string username, Func<IServiceProvider, UserContext, Task> work) =>
        With<bool>(username, async (sp, who) => { await work(sp, who); return true; });

    /// <summary>Runs <paramref name="work"/> in a fresh service scope with no person (the seeder makes the first administrator so).</summary>
    internal async Task<T> AsSystem<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _root.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>A singleton service (Db, AccessService, SettingsService …).</summary>
    public T Service<T>() where T : notnull => _root.GetRequiredService<T>();

    private Db Db => Service<Db>();

    // ------------------------------------------------------------------------------------------ lookups
    /// <summary>The demo administrator (system administrator; designs everything and takes part in no process).</summary>
    public UserContext Admin => As(DemoSeeder.AdminUsername);

    /// <summary>A person as a <see cref="UserContext"/> (built from iam.users as automation builds its people): active accounts
    /// only.</summary>
    public UserContext As(string username)
    {
        var p = PersonOf(username);
        if (p.Status != "active") throw new InvalidOperationException($"demo: «{username}» is not active ({p.Status}); nobody acts as them");
        return UserContext.For(new SessionUser(p.Id, p.Username, p.DisplayName, p.OrgUnitId, p.IsSystemAdmin, true, false, SessionId));
    }

    private Person PersonOf(string username) =>
        _people.TryGetValue(username, out var p) ? p : throw new InvalidOperationException($"demo: no person «{username}»");

    /// <summary>A person's id by username.</summary>
    public Guid User(string username) => PersonOf(username).Id;

    /// <summary>A person's display name.</summary>
    public string NameOf(string username) => PersonOf(username).DisplayName;

    /// <summary>The username of a person id (null when the id is no demo person).</summary>
    public string? UsernameOf(Guid id) => _people.Values.FirstOrDefault(p => p.Id == id)?.Username;

    /// <summary>An org unit's id by key (its code; <see cref="DemoDirectory.RootKey"/> for the root).</summary>
    public Guid Unit(string key) =>
        _units.TryGetValue(key, out var u) ? u.Id : throw new InvalidOperationException($"demo: no org unit «{key}»");

    /// <summary>A business role's id by code.</summary>
    public Guid Role(string code) =>
        _roles.TryGetValue(code, out var r) ? r : throw new InvalidOperationException($"demo: no business role «{code}»");

    /// <summary>A group's id by its directory key (<see cref="DemoDirectory.Groups"/>) or its name.</summary>
    public Guid Group(string key) =>
        _groups.TryGetValue(key, out var g) ? g : throw new InvalidOperationException($"demo: no group «{key}»");

    /// <summary>A workspace by key (one this run created or one already in the database).</summary>
    public DemoWorkspaceRef Workspace(string key) =>
        _workspaces.TryGetValue(key, out var w) ? w : throw new InvalidOperationException($"demo: no workspace «{key}»");

    /// <summary>Assignment rules for process steps by the directory's names (<see cref="DemoAssignments"/>).</summary>
    public DemoAssignments Assign => new(this);

    /// <summary>A person as a form's user value: <c>{type: "user", id, name}</c>.</summary>
    public JsonObject UserValue(string username) =>
        new() { ["type"] = "user", ["id"] = User(username).ToString(), ["name"] = NameOf(username) };

    /// <summary>An org unit as a form's orgUnit value: <c>{type: "org_unit", id, name}</c>.</summary>
    public JsonObject UnitValue(string key) =>
        new() { ["type"] = "org_unit", ["id"] = Unit(key).ToString(), ["name"] = _units[key].Name };

    /// <summary>Reads the directory and the workspaces into the lookups (the seeder calls it after building the directory;
    /// <see cref="CreateWorkspace"/> adds its own).</summary>
    public async Task Refresh(CancellationToken ct)
    {
        _people.Clear();
        foreach (var p in await Db.Query<Person>("""
            select id, username::text as username, display_name as displayname, org_unit_id as orgunitid, is_system_admin as issystemadmin, status
            from iam.users where deleted_at is null order by created_at, id
            """, ct: ct))
            _people[p.Username] = p;
        _units.Clear();
        foreach (var (id, code, name) in await Db.Query<(Guid, string?, string)>(
                     "select id, code, name from iam.org_units where deleted_at is null order by created_at, id", ct: ct))
        {
            if (id == Seeder.RootOrgUnit) _units[DemoDirectory.RootKey] = (id, name);
            if (code is not null) _units[code] = (id, name);
        }
        _roles.Clear();
        foreach (var (id, code) in await Db.Query<(Guid, string)>("select id, code from iam.roles order by code", ct: ct)) _roles[code] = id;
        _groups.Clear();
        var byName = (await Db.Query<(Guid Id, string Name)>("select id, name from iam.groups where deleted_at is null order by created_at, id", ct: ct))
            .GroupBy(g => g.Name).ToDictionary(g => g.Key, g => g.First().Id);
        foreach (var (name, id) in byName) _groups[name] = id;
        foreach (var g in DemoDirectory.Groups)
            if (byName.TryGetValue(g.Name, out var id)) _groups[g.Key] = id;
        _workspaces.Clear();
        foreach (var w in await Db.Query<DemoWorkspaceRef>("select id, securable_id as securableid, key, name from core.workspaces order by created_at, id", ct: ct))
            _workspaces[w.Key] = w;
    }

    // ------------------------------------------------------------------------------------------ building
    /// <summary>Creates a workspace (as POST /api/workspaces does) as <paramref name="by"/> (default the administrator, who then
    /// holds full control of it).</summary>
    public async Task<DemoWorkspaceRef> CreateWorkspace(string key, string name, string? description = null, string? icon = null, string? color = null,
        string? by = null, CancellationToken ct = default)
    {
        var id = await With(by ?? DemoSeeder.AdminUsername, (sp, who) => WorkspacesModule.Create(who, new WorkspaceInput(key, name, description, icon, color),
            sp.GetRequiredService<Db>(), sp.GetRequiredService<AccessService>(), sp.GetRequiredService<Securables>(), sp.GetRequiredService<AuditService>(), ct));
        var sid = await Db.Scalar<Guid>("select securable_id from core.workspaces where id = @id", new { id }, ct);
        var w = new DemoWorkspaceRef(id, sid, key, name);
        _workspaces[key] = w;
        Workspaces++;
        return w;
    }

    /// <summary>
    /// Creates a form or list in a workspace and publishes it (as the form designer does: create, lint, publish). A lint
    /// error always refuses it, with the issues in the message; so does a warning unless <paramref name="allowWarnings"/>.
    /// </summary>
    /// <param name="kind">"form" (a form people submit, a process's case form) or "list".</param>
    /// <param name="schema">{components: [...], settings: {...}} as the designer saves it (field keys lowerCamel and Latin,
    /// labels Persian, options with Latin values and Persian labels).</param>
    public async Task<DemoFormRef> CreateForm(string workspaceKey, string key, string title, JsonObject schema, string kind = "form",
        string? description = null, string? icon = null, bool allowWarnings = false, string? by = null, CancellationToken ct = default)
    {
        var ws = Workspace(workspaceKey);
        var r = await With(by ?? DemoSeeder.AdminUsername, async (sp, who) =>
        {
            var forms = sp.GetRequiredService<FormStore>();
            var id = await forms.Create(who, new FormInput(ws.Id, key, title, description, icon, kind, schema), ct);
            var row = await forms.Get(id, ct) ?? throw new InvalidOperationException($"demo: form «{key}» was not created");
            var issues = await forms.Lint(row.DraftSchema, ct, row);
            var refused = issues.Where(i => i.Severity == "error" || (!allowWarnings && i.Severity == "warning")).ToList();
            if (refused.Count > 0) throw new InvalidOperationException($"demo: form «{key}» does not lint clean: {Describe(refused)}");
            var version = await forms.Publish(who, id, "نسخهٔ نمایشی", ct);
            return new DemoFormRef(id, row.SecurableId, key, version);
        });
        Forms++;
        return r;
    }

    private static string Describe(IEnumerable<FormLint> issues) =>
        string.Join(" | ", issues.Select(i => $"{i.Severity} {i.Key ?? "-"}: {i.Message}"));

    private static string Describe(IEnumerable<ProcessLint> issues) =>
        string.Join(" | ", issues.Select(i => $"{i.Severity} {i.Code}{(i.ElementId is null ? "" : " @" + i.ElementId)}: {i.Message}"));

    /// <summary>
    /// Creates a process from a <see cref="SimpleModel"/> (written to BPMN with auto-layout by <see cref="BpmnWriter"/>),
    /// saves the draft, lints it — no error, and no warning but those <see cref="DemoProcessOptions.AllowWarnings"/> names —
    /// and publishes it. The model's key and name default to the process's.
    /// </summary>
    public Task<DemoProcessRef> CreateProcess(string workspaceKey, string key, string name, SimpleModel model, DemoProcessOptions? options = null,
        CancellationToken ct = default)
    {
        model.Key ??= key;
        model.Name ??= name;
        return CreateProcess(workspaceKey, key, name, BpmnWriter.Write(model), options, ct);
    }

    /// <summary>Creates a process from BPMN XML: create, save the draft, lint (see the other overload), publish.</summary>
    public async Task<DemoProcessRef> CreateProcess(string workspaceKey, string key, string name, string xml, DemoProcessOptions? options = null,
        CancellationToken ct = default)
    {
        var o = options ?? new DemoProcessOptions();
        var ws = Workspace(workspaceKey);
        var allowed = o.AllowWarnings ?? [];
        var r = await With(o.By ?? DemoSeeder.AdminUsername, async (sp, who) =>
        {
            var defs = sp.GetRequiredService<ProcessDefinitions>();
            var id = await defs.Create(who, new ProcessInput(ws.Id, key, name, o.Description, o.Category, o.Icon, o.Settings), ct);
            var lint = await defs.SaveDraft(who, id, xml, ct);
            var refused = lint.Issues.Where(i => i.IsError || (i.Severity == "warning" && !allowed.Contains(i.Code))).ToList();
            if (lint.Model is null || refused.Count > 0)
                throw new InvalidOperationException($"demo: process «{key}» does not lint clean: {Describe(refused.Count > 0 ? refused : lint.Issues)}");
            var published = await defs.Publish(who, id, new Raval.Modules.Bpm.Api.PublishInput(null, "نسخهٔ نمایشی"), ct);
            var p = await defs.Get(id, ct);
            return new DemoProcessRef(id, p.SecurableId, key, published.Version, [.. published.Warnings.Where(w => w.Severity == "warning")]);
        });
        Processes++;
        return r;
    }

    /// <summary>A process by key (published or not).</summary>
    public async Task<DemoProcessRef> Process(string key, CancellationToken ct = default)
    {
        var p = await Db.One<(Guid Id, Guid SecurableId, int? Version)>(
            "select id, securable_id, current_version from bpm.processes where key = @key and deleted_at is null", new { key }, ct);
        if (p.Id == Guid.Empty) throw new InvalidOperationException($"demo: no process «{key}»");
        return new DemoProcessRef(p.Id, p.SecurableId, key, p.Version ?? 0, []);
    }

    /// <summary>A form or list by key.</summary>
    public async Task<DemoFormRef> Form(string key, CancellationToken ct = default)
    {
        var f = await Db.One<(Guid Id, Guid SecurableId, int? Version)>(
            "select id, securable_id, current_version from forms.forms where key = @key and deleted_at is null", new { key }, ct);
        if (f.Id == Guid.Empty) throw new InvalidOperationException($"demo: no form «{key}»");
        return new DemoFormRef(f.Id, f.SecurableId, key, f.Version ?? 0);
    }

    // ------------------------------------------------------------------------------------------ permissions
    /// <summary>
    /// Gives <paramref name="principal"/> a permission level (by code: full_control, design, edit, approve, contribute, read,
    /// submit, view_only, monitor, or a custom level's code) on a securable, through the path the «دسترسی‌ها» panel uses —
    /// on a form's records that <paramref name="rowFilter"/> holds for only, when given (a condition on the record:
    /// <c>{"field": "$orgUnit", "op": "inMyUnitTree"}</c>). A securable that still inherits gets its own ACL first, copied
    /// from its parent (see <see cref="BreakInheritance"/> to start from nothing instead).
    /// </summary>
    public async Task<Guid> Grant(Guid securableId, DemoPrincipal principal, string levelCode, string? reason = null, string? by = null,
        JsonNode? rowFilter = null, CancellationToken ct = default)
    {
        var level = BuiltinLevels.All.FirstOrDefault(l => l.Code == levelCode)?.Id
            ?? await Db.Scalar<Guid?>("select id from iam.permission_levels where code = @levelCode", new { levelCode }, ct)
            ?? throw new InvalidOperationException($"demo: no permission level «{levelCode}»");
        Guid? id = principal.Type switch
        {
            "everyone" => null,
            "user" => User(principal.Key!),
            "group" => Group(principal.Key!),
            "org_unit" => Unit(principal.Key!),
            "role" => Role(principal.Key!),
            _ => throw new InvalidOperationException($"demo: unknown principal type «{principal.Type}»"),
        };
        var scope = principal.Type == "role" && principal.UnitKey is { } uk ? Unit(uk) : (Guid?)null;
        var input = new AssignmentInput(principal.Type, id, level, ScopeUnitId: scope, IncludeDescendants: principal.IncludeSubUnits, RowFilter: rowFilter,
            Reason: reason ?? "نسخهٔ نمایشی");
        return await With(by ?? DemoSeeder.AdminUsername, (sp, who) => sp.GetRequiredService<Securables>().AddAssignment(who, securableId, input, ct));
    }

    /// <summary>Gives a securable its own ACL: <paramref name="copy"/> false starts it empty (only what <see cref="Grant"/> adds
    /// next, and system administrators, reach it), true starts from the parent's.</summary>
    public Task BreakInheritance(Guid securableId, bool copy = false, string? by = null, CancellationToken ct = default) =>
        With(by ?? DemoSeeder.AdminUsername, (sp, who) => sp.GetRequiredService<Securables>().BreakInheritance(who, securableId, copy, ct));

    // ------------------------------------------------------------------------------------------ data
    /// <summary>Adds a record to a form or list as <paramref name="username"/> (POST /api/forms/{id}/records: their permissions,
    /// validation, numbering and automation apply). Returns the saved record with its calculated fields.</summary>
    public async Task<RecordSaveResult> AddRecord(string username, string formKey, JsonObject data, string? status = null, CancellationToken ct = default)
    {
        Recording(formKey);
        var r = await With(username, async (sp, who) =>
        {
            var forms = sp.GetRequiredService<FormStore>();
            var form = await forms.GetByKey(formKey, ct) ?? throw new InvalidOperationException($"demo: no form «{formKey}»");
            return await sp.GetRequiredService<RecordStore>().SaveFromApi(who, form, null, new RecordInput(data, status, null), ct);
        });
        Records++;
        return r;
    }

    /// <summary>Stores a file as <paramref name="username"/> (who then may attach it) and returns it as a form's file value
    /// <c>{id, name}</c>.</summary>
    public async Task<JsonObject> UploadFile(string username, string fileName, byte[] bytes, string contentType, CancellationToken ct = default)
    {
        var blob = await SaveBlob(username, fileName, bytes, contentType, ct);
        return new JsonObject { ["id"] = blob.Id.ToString(), ["name"] = blob.FileName };
    }

    private async Task<BlobInfo> SaveBlob(string username, string fileName, byte[] bytes, string contentType, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return await Service<BlobStore>().Save(stream, fileName, contentType, User(username), ct);
    }

    /// <summary>Creates a document library in a workspace as <paramref name="by"/> (default the administrator).</summary>
    public async Task<DemoLibraryRef> CreateLibrary(string workspaceKey, string key, string name, string? description = null, JsonObject? settings = null,
        string? by = null, CancellationToken ct = default)
    {
        var ws = Workspace(workspaceKey);
        return await With(by ?? DemoSeeder.AdminUsername, async (sp, who) =>
        {
            var libraries = sp.GetRequiredService<LibraryService>();
            var id = await libraries.CreateLibrary(who, new LibraryInput(ws.Id, key, name, description, settings), ct);
            var lib = await libraries.Library(id, ct);
            return new DemoLibraryRef(id, lib.SecurableId, key, name);
        });
    }

    /// <summary>Creates a folder in a library (under <paramref name="parentId"/>, or at its top).</summary>
    public Task<Guid> CreateFolder(Guid libraryId, string name, Guid? parentId = null, string? by = null, CancellationToken ct = default) =>
        With(by ?? DemoSeeder.AdminUsername, (sp, who) => sp.GetRequiredService<LibraryService>().CreateFolder(who, libraryId, new FolderInput(parentId, name), ct));

    /// <summary>Uploads a document into a library (and folder) as <paramref name="username"/>, as the library page does;
    /// <paramref name="publish"/> null follows the library's setting. Returns the document's id.</summary>
    public async Task<Guid> UploadDocument(string username, Guid libraryId, Guid? folderId, string fileName, byte[] bytes, string contentType,
        string? title = null, bool? publish = true, JsonObject? metadata = null, List<string>? tags = null, CancellationToken ct = default)
    {
        var blob = await SaveBlob(username, fileName, bytes, contentType, ct);
        var items = await With(username, (sp, who) => sp.GetRequiredService<DocumentService>().Upload(who, libraryId, folderId, [(blob, null)],
            new UploadOptions(Publish: publish, Metadata: metadata, Tags: tags, Title: title), ct));
        var item = items.Single();
        if (item.Outcome is not ("created" or "versioned") || item.DocumentId is not { } id)
            throw new InvalidOperationException($"demo: «{fileName}» was not uploaded: {item.Outcome} {item.Error}");
        Documents++;
        return id;
    }

    // ------------------------------------------------------------------------------------------ cases
    /// <summary>Starts a case of a published process as <paramref name="username"/> with the start form's data (POST
    /// /api/processes/{id}/start: the person needs «شروع فرایند» on it).</summary>
    public async Task<DemoCase> StartCase(string username, string processKey, JsonObject data, CancellationToken ct = default)
    {
        var p = await Process(processKey, ct);
        await Stepping($"a case of «{processKey}» by {username}", null, processKey, ct);
        var r = await With(username, async (sp, who) =>
        {
            var row = await sp.GetRequiredService<ProcessDefinitions>().Visible(who, p.Id, Perm.StartProcess, ct);
            return await sp.GetRequiredService<ProcessEngine>().Start(who, row, new StartInput(data), ct);
        });
        Stepped(r.InstanceId, processKey);
        Cases++;
        return new DemoCase(r.InstanceId, r.Number ?? "", processKey);
    }

    /// <summary>
    /// Completes the open task named <paramref name="taskName"/> of a case as <paramref name="username"/>, with an outcome
    /// (approve / reject … ; null for a step with one outcome), the step's form data and a comment (a reject needs one).
    /// Fails loudly when the case has no such open task, or when it is not that person's: neither assigned to them nor
    /// theirs to take from a queue.
    /// </summary>
    public async Task<DemoTaskDone> CompleteTask(string username, Guid caseId, string taskName, string? outcome = null, JsonObject? data = null,
        string? comment = null, CancellationToken ct = default)
    {
        var open = (await Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @caseId and status = 'open' order by created_at, id",
            new { caseId }, ct)).ToList();
        var named = open.Where(t => t.Name == taskName).ToList();
        if (named.Count == 0)
            throw new InvalidOperationException($"demo: case {await NumberOf(caseId, ct)} has no open task «{taskName}»; open: "
                + (open.Count == 0 ? "none" : string.Join("، ", open.Select(t => $"«{t.Name}» ({Who(t)})"))));
        await Stepping($"«{taskName}» by {username}", caseId, null, ct);
        var r = await With(username, async (sp, who) =>
        {
            var engine = sp.GetRequiredService<ProcessEngine>();
            var defs = sp.GetRequiredService<ProcessDefinitions>();
            TaskRow? mine = null;
            foreach (var t in named)
                if (await engine.ActingFor(who, t, await defs.Get(t.ProcessId, ct), ct) is { OnBehalfOf: null }) { mine = t; break; }
            if (mine is null)
                throw new InvalidOperationException($"demo: «{taskName}» of case {await NumberOf(caseId, ct)} is not {username}'s: {string.Join("، ", named.Select(Who))}");
            var done = await engine.Complete(who, mine.Id, new CompleteInput(outcome, data, comment), ct);
            return new DemoTaskDone(mine.Id, done.InstanceId, done.NextTaskId);
        });
        Stepped(caseId, null);
        return r;
    }

    private string Who(TaskRow t) =>
        t.AssigneeId is { } a ? "assignee " + (UsernameOf(a) ?? a.ToString())
        : "queue " + string.Join(",", t.CandidateUsers.Select(u => UsernameOf(u) ?? u.ToString()).Concat(t.CandidateGroups.Select(g => "group:" + g))
            .Concat(t.CandidateUnits.Select(u => "unit:" + u)).Concat(t.CandidateRoleKeys.Select(k => "role:" + k)));

    private async Task<string> NumberOf(Guid caseId, CancellationToken ct) =>
        await Db.Scalar<string?>("select number from bpm.instances where id = @caseId", new { caseId }, ct) ?? caseId.ToString();

    /// <summary>Where a case stands: status, the end it reached and its open tasks (with who holds them).</summary>
    public async Task<DemoCaseState> Case(Guid caseId, CancellationToken ct = default)
    {
        var i = await Db.One<(Guid Id, string? Number, string Status, string? EndReason)>(
            "select id, number, status, end_reason from bpm.instances where id = @caseId", new { caseId }, ct);
        if (i.Id == Guid.Empty) throw new InvalidOperationException($"demo: no case {caseId}");
        var open = (await Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @caseId and status = 'open' order by created_at, id",
            new { caseId }, ct)).ToList();
        return new DemoCaseState(i.Id, i.Number ?? "", i.Status, i.EndReason, [.. open.Select(t => new DemoOpenTask(t.Id, t.Name,
            t.AssigneeId is { } a ? UsernameOf(a) ?? a.ToString() : null, [.. t.CandidateUsers.Select(u => UsernameOf(u) ?? u.ToString())]))]);
    }

    /// <summary>Throws unless the case has ended at the end event named <paramref name="endName"/>.</summary>
    public async Task ExpectEnded(Guid caseId, string endName, CancellationToken ct = default)
    {
        var s = await Case(caseId, ct);
        if (s.Status != "completed" || s.EndReason != endName)
            throw new InvalidOperationException($"demo: case {s.Number} should have ended at «{endName}» but is {s.Status} ({s.EndReason ?? "-"}); open: "
                + string.Join("، ", s.OpenTasks.Select(t => $"«{t.Name}» ({t.Assignee ?? "queue"})")));
    }

    /// <summary>Throws unless the case waits at exactly one open task named <paramref name="taskName"/> assigned to
    /// <paramref name="username"/>.</summary>
    public async Task ExpectWaiting(Guid caseId, string taskName, string username, CancellationToken ct = default)
    {
        var s = await Case(caseId, ct);
        if (s.Status != "active" || s.OpenTasks.Count != 1 || s.OpenTasks[0].Name != taskName || s.OpenTasks[0].Assignee != username)
            throw new InvalidOperationException($"demo: case {s.Number} should wait at «{taskName}» for {username} but is {s.Status}; open: "
                + string.Join("، ", s.OpenTasks.Select(t => $"«{t.Name}» ({t.Assignee ?? "queue"})")));
    }

    /// <summary>Throws unless the case waits at exactly one open task named <paramref name="taskName"/> that is a queue (a
    /// group's members, a role's holders …: nobody has taken it yet) which each of <paramref name="members"/> may take.</summary>
    public async Task ExpectQueued(Guid caseId, string taskName, IReadOnlyCollection<string> members, CancellationToken ct = default)
    {
        var open = (await Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @caseId and status = 'open' order by created_at, id",
            new { caseId }, ct)).ToList();
        var number = await NumberOf(caseId, ct);
        if (open.Count != 1 || open[0].Name != taskName || open[0].AssigneeId is not null)
            throw new InvalidOperationException($"demo: case {number} should wait at the queue «{taskName}» but its open tasks are: "
                + (open.Count == 0 ? "none" : string.Join("، ", open.Select(t => $"«{t.Name}» ({Who(t)})"))));
        var task = open[0];
        foreach (var member in members)
        {
            var acting = await With(member, async (sp, who) =>
                await sp.GetRequiredService<ProcessEngine>().ActingFor(who, task, await sp.GetRequiredService<ProcessDefinitions>().Get(task.ProcessId, ct), ct));
            if (acting is not { OnBehalfOf: null })
                throw new InvalidOperationException($"demo: «{taskName}» of case {number} is not in {member}'s queue: {Who(task)}");
        }
    }

    internal void CountUsers(int n) => Users += n;
}
