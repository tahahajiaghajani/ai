using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Expressions;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>
/// Compiles a composer plan into the forms, the BPMN and the preview (docs/spec/COMPOSER.md §3), deterministically and
/// without AI: the same plan, snapshot and answers always give the same composition, so answering a question
/// recompiles to the same thing plus that answer. Nothing is written: commit creates what the composition holds.
/// </summary>
public sealed class PlanCompiler : IPlanCompiler
{
    private readonly IComposerDirectory _directory;
    private readonly ExpressionEngine _expressions;
    private readonly Func<Guid, IReferenceChecker> _references;

    /// <summary>The server's compiler: references of the workspace from the database.</summary>
    public PlanCompiler(IComposerDirectory directory, ExpressionEngine expressions, ProcessDefinitions definitions)
        : this(directory, expressions, definitions.ReferencesIn)
    {
    }

    /// <summary>A compiler whose linter asks <paramref name="references"/> about the workspace's forms, decision tables,
    /// processes and connections (tests answer from the snapshot).</summary>
    internal PlanCompiler(IComposerDirectory directory, ExpressionEngine expressions, Func<Guid, IReferenceChecker> references)
    {
        _directory = directory;
        _expressions = expressions;
        _references = references;
    }

    public Task<Composition> Compile(UserContext who, ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyList<ComposerAnswer> answers,
        CompileOptions options, CancellationToken ct = default) =>
        new CompileRun(who, plan, catalog, answers, options, _directory, _expressions, _references(catalog.WorkspaceId), ct).Run();

    /// <summary>The one form of a plan without steps, for the form agent (§9): its fields made as a composition's are.</summary>
    public DraftedForm Form(UserContext who, ComposerPlan plan, CatalogSnapshot catalog) =>
        new CompileRun(who, plan, catalog, [], new CompileOptions(), _directory, _expressions, _references(catalog.WorkspaceId), default).FormAlone();
}
