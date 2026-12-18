using Raval.Core.Auth;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>Stub of the compiler workstream (docs/spec/COMPOSER.md §1, §3): replaced by the real compiler.</summary>
public sealed class PlanCompiler : IPlanCompiler
{
    public Task<Composition> Compile(UserContext who, ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyList<ComposerAnswer> answers,
        CompileOptions options, CancellationToken ct = default) =>
        throw new NotImplementedException("PlanCompiler: compiler workstream");
}
