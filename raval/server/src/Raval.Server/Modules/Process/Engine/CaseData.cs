using System.Text.Json.Nodes;
using Raval.Core.Auth;
using Raval.Core.Forms;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// The rules of a case's data travel with the data. A call activity hands its case's variables to the called case (by
/// default all of them) and takes the called case's back when it ends (by default all of them), so a variable of any case
/// of a call tree may have come through the forms of any other: a national code the parent's form marks sensitive is the
/// same value in the child, and a note the parent's form hides from someone stays hidden from them there. Every case of
/// the tree (<c>root_instance_id</c>) is therefore read through the forms of the whole tree, and its sensitive variables
/// are those of every process of the tree.
/// </summary>
public sealed partial class ProcessEngine
{
    /// <summary>The forms a case's data went through and the variables its processes keep from models.</summary>
    /// <param name="Forms">the forms of every case of the call tree: those its steps showed (by id, with the step's version
    /// and record), its case record's (read by the record's own version) and those its process version names (start and
    /// task forms, forms its service tasks save records in)</param>
    /// <param name="SensitiveVariables">«sensitiveVariables» of the process settings and models of every case of the tree</param>
    public sealed record CaseRules(IReadOnlyList<FormRead> Forms, IReadOnlySet<string> SensitiveVariables);

    /// <summary>The rules of a case's data, read from its call tree afresh on every call: a newer form version, a change of
    /// the process settings or a case started since applies at once.</summary>
    public async Task<CaseRules> RulesOf(InstanceRow inst, CancellationToken ct)
    {
        var root = inst.RootInstanceId ?? inst.Id;
        var tree = (await db.Query<(Guid Id, Guid VersionId, Guid ProcessId, Guid? RecordId, string? CaseFormKey)>("""
            select id, version_id, process_id, record_id, case_form_key from bpm.instances where root_instance_id = @root or id = @id
            """, new { root, id = inst.Id }, ct)).ToList();
        var reads = new HashSet<FormRead>();
        var sensitive = new HashSet<string>(StringComparer.Ordinal);
        void Note(JsonNode? list)
        {
            foreach (var k in list as JsonArray ?? []) if (k.S() is { } s) sensitive.Add(s);
        }
        var versions = new Dictionary<Guid, ProcessModel>();
        foreach (var versionId in tree.Select(x => x.VersionId).Distinct())
        {
            var model = versions[versionId] = await models.Get(versionId, ct: ct);
            Note(model.Config["sensitiveVariables"]);
            foreach (var n in model.Nodes.Values)
            {
                if (n.Obj("form") is { } form && form["key"].S() is { } key) reads.Add(new FormRead(null, key, form["version"].I()));
                if (n.Obj("connector") is { } c && c["type"].S() == "formRecord" && c["formKey"].S() is { } target) reads.Add(new FormRead(null, target, c["version"].I()));
            }
        }
        foreach (var settings in await db.Query<JsonObject?>("select settings from bpm.processes where id = any(@ids)",
                     new { ids = tree.Select(x => x.ProcessId).Distinct().ToArray() }, ct))
            Note(settings?["sensitiveVariables"]);
        foreach (var c in tree)
            if ((c.CaseFormKey ?? versions[c.VersionId].NoneStarts(null).FirstOrDefault()?.Obj("form")?["key"].S()) is { } caseKey)
                reads.Add(new FormRead(null, caseKey, null, c.RecordId));
        // the steps' forms, read as their task pages read the case data (ProcessQueries.TaskDetail), each with the record it
        // reads (RecordOf: the case record only for a step of its form)
        foreach (var t in await db.Query<(Guid? FormId, string? FormKey, int? Version, Guid? RecordId)>("""
                     select distinct t.form_id, t.form_key, t.form_version,
                            case when coalesce(t.config->>'formMode', 'case') = 'case'
                                      and (i.record_id is null or i.case_form_key is null or i.case_form_key = t.form_key) then i.record_id
                                 when t.record_id is distinct from i.record_id then t.record_id end
                     from bpm.tasks t join bpm.instances i on i.id = t.instance_id
                     where (i.root_instance_id = @root or i.id = @id) and (t.form_id is not null or t.form_key is not null)
                     """, new { root, id = inst.Id }, ct))
            reads.Add(t.FormId is { } fid ? new FormRead(fid, null, t.Version, t.RecordId) : new FormRead(null, t.FormKey, t.Version, t.RecordId));
        return new CaseRules([.. reads], sensitive);
    }

    /// <summary>
    /// A case's variables as a person may read them through the forms its data went through (<see cref="RulesOf"/>, read
    /// with <see cref="IFormRecords.ReadThrough"/>): fields any of them hides from the person left out, values any of them
    /// marks sensitive masked without ViewSensitive; and the keys no model may get — sensitive in any version of any of
    /// these forms, or listed by a process of the tree. Without the forms module only the processes' lists apply.
    /// </summary>
    public async Task<FormReading> ReadCase(UserContext who, InstanceRow inst, JsonObject data, CancellationToken ct)
    {
        var rules = await RulesOf(inst, ct);
        if (Forms is not { } forms) return new FormReading((JsonObject)data.DeepClone(), new HashSet<string>(), rules.SensitiveVariables);
        var read = await forms.ReadThrough(who, rules.Forms, data, ct);
        var sensitive = new HashSet<string>(read.Sensitive, StringComparer.Ordinal);
        sensitive.UnionWith(rules.SensitiveVariables);
        return read with { Sensitive = sensitive };
    }
}
