using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm.Api;

/// <summary>
/// <see cref="ICaseSteps"/> for the forms module: the field states the open user tasks of a case give a form's fields
/// (the step's matrix and its default state, as the kartable applies them), so a board move of the case's record cannot
/// change what the open step keeps hidden or read-only.
/// </summary>
public sealed class CaseSteps(Db db, IServiceProvider services) : ICaseSteps
{
    private sealed class OpenTask
    {
        public JsonObject? FieldStates { get; set; }
        public JsonObject? Config { get; set; }
        public int? FormVersion { get; set; }
    }

    public async Task<IReadOnlyDictionary<string, string>?> OpenFieldStates(Guid instanceId, Guid formId, CancellationToken ct = default)
    {
        var status = await db.Scalar<string?>("select status from bpm.instances where id = @instanceId", new { instanceId }, ct);
        if (status is not ("active" or "suspended")) return null;
        var tasks = await db.Query<OpenTask>("""
            select field_states, config, form_version from bpm.tasks
            where instance_id = @instanceId and form_id = @formId and status in ('open', 'waiting')
            """, new { instanceId, formId }, ct);
        return await Merged(tasks, formId, ct);
    }

    private sealed class OpenTaskOf
    {
        public Guid InstanceId { get; set; }
        public Guid FormId { get; set; }
        public bool HasTask { get; set; }
        public JsonObject? FieldStates { get; set; }
        public JsonObject? Config { get; set; }
        public int? FormVersion { get; set; }
    }

    /// <summary>The open steps of several cases in one read: the open cases among them, with their open tasks on the form.</summary>
    public async Task<IReadOnlyDictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>> OpenFieldStates(
        IReadOnlyCollection<(Guid Instance, Guid Form)> cases, CancellationToken ct = default)
    {
        var result = new Dictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>();
        var wanted = cases.Distinct().ToList();
        if (wanted.Count == 0) return result;
        var rows = await db.Query<OpenTaskOf>("""
            select m.instance_id, m.form_id, t.id is not null as has_task, t.field_states, t.config, t.form_version
            from unnest(@instances::uuid[], @forms::uuid[]) as m(instance_id, form_id)
            join bpm.instances i on i.id = m.instance_id and i.status in ('active', 'suspended')
            left join bpm.tasks t on t.instance_id = m.instance_id and t.form_id = m.form_id and t.status in ('open', 'waiting')
            """, new { instances = wanted.Select(c => c.Instance).ToArray(), forms = wanted.Select(c => c.Form).ToArray() }, ct);
        foreach (var g in rows.GroupBy(r => (r.InstanceId, r.FormId)))
            result[g.Key] = await Merged(g.Where(t => t.HasTask).Select(t => new OpenTask { FieldStates = t.FieldStates, Config = t.Config, FormVersion = t.FormVersion }),
                g.Key.FormId, ct);
        return result;
    }

    /// <summary>The states the open tasks give the form's fields, the most restrictive where they disagree.</summary>
    private async Task<IReadOnlyDictionary<string, string>> Merged(IEnumerable<OpenTask> tasks, Guid formId, CancellationToken ct)
    {
        var forms = services.GetService<IFormRecords>();
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tasks)
        {
            var defaultState = t.Config?["defaultFieldState"].S();
            IReadOnlyList<FormField>? fields = null;
            if (defaultState is not null && forms is not null && await forms.GetForm(formId, t.FormVersion, ct) is { } def) fields = forms.Fields(def.Schema);
            foreach (var (key, state) in ProcessEngine.EffectiveStates(t.FieldStates, defaultState, fields) ?? [])
                if (!merged.TryGetValue(key, out var had) || Rank(state) > Rank(had)) merged[key] = state;
        }
        return merged;
    }

    /// <summary>Parallel steps that disagree: the most restrictive state wins.</summary>
    private static int Rank(string state) => state switch { "hidden" => 3, "readonly" => 2, "required" => 1, _ => 0 };

    public Task<IReadOnlySet<Guid>> AboutThem(UserContext who, IReadOnlyCollection<Guid> instances, CancellationToken ct = default) =>
        ProcessEngine.AboutThem(db, who, instances, ct);
}

/// <summary>
/// <see cref="IAclChangeRule"/> for cases: a person an open step of a case is about (<see cref="ProcessEngine.AboutThem(UserContext, Model.InstanceRow, CancellationToken)"/>)
/// changes the permissions of neither the case nor its records while the step is open — not as one who manages them, nor by
/// sharing them: they would give a colleague of their choosing the case (or its record) to manage, or take it from its
/// managers. Its managers are others until the step is done (<see cref="StepSubject"/>).
/// </summary>
public sealed class CaseAclRule(Db db) : IAclChangeRule
{
    public async Task<ApiException?> Refusal(UserContext who, SecurableRow target, CancellationToken ct)
    {
        if (who.IsSystem || who.User is not { } u || target.Type is not ("instance" or "record")) return null;
        // the case the securable is, or one whose record it is, in a call tree an open step of which is about the person
        var about = await db.Scalar<bool>(target.Type == "instance"
            ? $"""
                with roots as materialized ({ProcessEngine.RootsAboutMe})
                select exists(select 1 from roots r join bpm.instances i on i.root_instance_id = r.root or i.id = r.root where i.securable_id = @sid)
                """
            : $"""
                with roots as materialized ({ProcessEngine.RootsAboutMe})
                select exists(select 1 from roots r join bpm.instances i on i.root_instance_id = r.root or i.id = r.root
                              join forms.records rec on rec.process_instance_id = i.id where rec.securable_id = @sid)
                """, new { me = u.Id, sid = target.Id }, ct);
        return about ? StepSubject.Refusal() : null;
    }
}
