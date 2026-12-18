using Raval.Core.Auth;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Catalog;

/// <summary>Stub of the knowledge workstream (docs/spec/COMPOSER.md §1, §3.3): replaced by the real directory resolver.</summary>
public sealed class ComposerDirectory : IComposerDirectory
{
    public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) =>
        throw new NotImplementedException("ComposerDirectory: knowledge workstream");

    public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) =>
        throw new NotImplementedException("ComposerDirectory: knowledge workstream");
}
