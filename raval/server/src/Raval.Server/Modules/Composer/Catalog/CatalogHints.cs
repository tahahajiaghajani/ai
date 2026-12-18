namespace Raval.Modules.Composer.Catalog;

/// <summary>
/// Compact, relevant hints of the catalog for the agents' prompts (docs/spec/COMPOSER.md §2): names only, the most
/// relevant to the description first, cut at a character budget so a prompt fits the brownout context. Stub of the
/// knowledge workstream (the real one ranks by <see cref="ComposerText.Similarity"/> and word overlap); the orchestration
/// works with empty hints.
/// </summary>
public static class CatalogHints
{
    /// <summary>For the process agent: roles (and whether they sit in many units), unit kinds, skills, the directory names the
    /// description mentions, decision tables, connections and existing processes like the description.</summary>
    public static string ForStructure(CatalogSnapshot catalog, IReadOnlyList<DirectoryHint> directory, string text, int maxChars) => "";

    /// <summary>For the form agent: known fields (label → type, options) and existing forms and lists (key, title, field
    /// labels) relevant to the text.</summary>
    public static string ForForms(CatalogSnapshot catalog, string text, int maxChars) => "";
}
