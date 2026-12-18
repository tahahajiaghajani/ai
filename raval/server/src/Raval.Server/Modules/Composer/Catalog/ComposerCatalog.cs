using Raval.Core.Auth;

namespace Raval.Modules.Composer.Catalog;

/// <summary>Stub of the knowledge workstream (docs/spec/COMPOSER.md §1): replaced by the real catalog.</summary>
public sealed class ComposerCatalog : IComposerCatalog
{
    public Task<CatalogSnapshot> Load(UserContext who, Guid workspaceId, CancellationToken ct = default) =>
        throw new NotImplementedException("ComposerCatalog: knowledge workstream");
}
