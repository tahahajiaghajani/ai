using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>
/// What the process linter may ask about a composition before anything of it exists: the forms the composition will
/// create answer from their own schemas (they are not in the database yet, so the workspace's checker would call them
/// unknown), everything else — existing forms, decision tables, processes, connections — from the workspace's
/// references (<c>ProcessDefinitions.ReferencesIn</c>).
/// </summary>
internal sealed class CompositionReferences(IReferenceChecker workspace, IReadOnlyDictionary<string, IReadOnlyCollection<string>> newForms)
    : IReferenceChecker
{
    public bool FormsAvailable => workspace.FormsAvailable;

    public Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct) =>
        newForms.TryGetValue(key, out var fields) ? Task.FromResult<IReadOnlyCollection<string>?>(fields) : workspace.FormFields(key, version, ct);

    public Task<bool> DecisionExists(string key, CancellationToken ct) => workspace.DecisionExists(key, ct);

    public Task<int[]?> ProcessVersions(string key, CancellationToken ct) => workspace.ProcessVersions(key, ct);

    public Task<ConnectionRef?> Connection(string name, CancellationToken ct) => workspace.Connection(name, ct);
}
