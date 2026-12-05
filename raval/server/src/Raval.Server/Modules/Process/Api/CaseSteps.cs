using System.Text.Json.Nodes;
using Raval.Core.Data;
using Raval.Core.Forms;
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
}
