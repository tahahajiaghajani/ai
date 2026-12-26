using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;

namespace Raval.Modules.Composer.Drafts;

/// <summary>The form agent's knowledge of the organisation (docs/spec/COMPOSER.md §9): the catalog as this person may see it, the
/// description read by rules, and the composer's own way of making a form's fields.</summary>
public sealed class FormDrafts(IComposerCatalog catalog, IPlanCompiler compiler) : IFormDrafts
{
    /// <summary>Characters of hints in the form agent's prompt.</summary>
    private const int HintChars = 1500;

    public async Task<IFormDraft> Open(UserContext who, Guid workspaceId, string description, CancellationToken ct = default) =>
        new Draft(await catalog.Load(who, workspaceId, ct), compiler, who, description);

    private sealed class Draft(CatalogSnapshot catalog, IPlanCompiler compiler, UserContext who, string description) : IFormDraft
    {
        public string Hints { get; } = CatalogHints.ForForms(catalog, description, HintChars);

        public FormOutline Said { get; } = FormText.Read(description);

        /// <summary>A label of the model's is one the person said: the same, one holding the other, or nearly.</summary>
        private static bool Same(string a, string b) => PlanParser.SameLabel(a, b) || ComposerText.Similarity(a, b) >= 0.75;

        public (FormOutline Outline, IReadOnlyList<string> Added) Complete(FormOutline proposed)
        {
            var sections = proposed.Sections.Select(s => (s.Title, Fields: s.Fields.ToList())).ToList();
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var said in Said.Fields)
            {
                var (at, i) = sections.Select(s => (s, i: s.Fields.FindIndex(f => !known.Contains(f.Label) && Same(f.Label, said.Label)))).FirstOrDefault(x => x.i >= 0);
                if (at.Fields is null) { (sections.Count > 0 ? sections[0].Fields : Added()).Add(said); known.Add(said.Label); continue; }
                // what the person said of it stands; what they left open is the model's
                var field = at.Fields[i];
                at.Fields[i] = field with
                {
                    Label = said.Label, Required = said.Required, List = said.List ?? field.List, Help = said.Help ?? field.Help,
                    Type = said.Options is { Count: > 0 } || said.List is not null || said.Type != "text" ? said.Type : field.Type,
                    Options = said.Options is { Count: > 0 } ? said.Options : field.Options,
                    Min = said.Min ?? field.Min, Max = said.Max ?? field.Max, MinLength = said.MinLength ?? field.MinLength, MaxLength = said.MaxLength ?? field.MaxLength, Default = said.Default ?? field.Default,
                    Formula = said.Formula ?? field.Formula, Check = said.Check ?? field.Check,
                };
                known.Add(said.Label);
            }
            List<OutlineField> Added() { sections.Add((null, [])); return sections[0].Fields; }
            var text = new ProcessText(description);
            var added = sections.SelectMany(s => s.Fields).Where(f => !known.Contains(f.Label) && text.Covers(f.Label) < 1).Select(f => f.Label).ToList();
            var title = ComposerText.Words(Said.Title).Length > 2 ? Said.Title : proposed.Title;
            return (new FormOutline(title, [.. sections.Select(s => new OutlineSection(s.Title, s.Fields))], Said.Unread), added);
        }

        public DraftedForm Make(FormOutline outline)
        {
            var plan = new ComposerPlan
            {
                Name = outline.Title,
                Forms =
                [
                    new PlanForm
                    {
                        Ref = "form", Title = outline.Title, Role = FormRoles.Case,
                        Sections = [.. outline.Sections.Select(s => new PlanSection { Title = s.Title, Fields = [.. s.Fields.Select(Of)] })],
                    },
                ],
            };
            return compiler.Form(who, plan, catalog);
        }

        private static PlanField Of(OutlineField f) => new()
        {
            Label = f.Label, Type = f.List is not null ? "lookup" : f.Type, Key = f.Key, Required = f.Required, Options = [.. f.Options ?? []], Help = f.Help, Lookup = f.List, Step = "start",
            Min = f.Min, Max = f.Max, MinLength = f.MinLength, MaxLength = f.MaxLength, Default = f.Default, Formula = f.Formula, Check = f.Check,
        };
    }
}
