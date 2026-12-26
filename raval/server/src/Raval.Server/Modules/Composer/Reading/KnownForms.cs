using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The organisation's own forms in a plan the rules read: a published form the text names for the request («درخواست مرخصی»), when the text
/// says nothing else about what is entered at the start, and one it names for a step («فرم ارزیابی دوره را پر می‌کند»). Each is
/// proposed as the agents propose theirs (<see cref="PlanForm.Existing"/>): the compiler decides. Only names said whole
/// count, and only forms the person may see (<see cref="CatalogSnapshot"/>).
/// </summary>
internal static class KnownForms
{
    /// <summary>The words of a title without «فرم».</summary>
    private static string Bare(string? title) => string.Join(' ', ComposerText.Words(title).Where(w => w != ComposerText.Norm("فرم")));

    /// <summary>The form (not a list) whose title some words hold, the longest; null for none, or for two as long.</summary>
    private static CatalogForm? Named(CatalogSnapshot catalog, params string?[] words)
    {
        var said = words.Select(ComposerText.Norm).Where(w => w.Length > 0).ToList();
        var hits = catalog.Forms.Where(f => f.Kind == "form" && f.Fields.Count > 0).Select(f => (Form: f, Title: Bare(f.Title)))
            // («درخواست» alone is every request)
            .Where(x => x.Title.Contains(' ') && said.Any(w => ComposerText.ContainsWords(w, x.Title))).OrderByDescending(x => x.Title.Length).ToList();
        return hits.Count == 0 || hits.Count > 1 && hits[1].Title.Length == hits[0].Title.Length ? null : hits[0].Form;
    }

    /// <summary>The start form as the published one the text names, with that form's fields; false when there is none.</summary>
    /// <param name="start">What the text says about the start.</param>
    public static bool AtStart(ComposerPlan plan, CatalogSnapshot catalog, string start)
    {
        if (plan.Forms.FirstOrDefault(f => f.Role == FormRoles.Case) is not { } main || Named(catalog, start, plan.Name) is not { } known) return false;
        main.Existing = known.Key;
        main.Title = known.Title;
        // what a condition compares and that form has is entered there («تعداد روزها» ← «تعداد روز»)
        var labels = known.Fields.Select(f => f.Label).ToList();
        foreach (var s in main.Sections) s.Fields.RemoveAll(f => f.Step is null or "start" && labels.Any(l => PlanParser.SameLabel(l, f.Label) || ComposerText.Similarity(l, f.Label) >= 0.75));
        foreach (var c in TextEvidence.Conditions(PlanParser.Flatten(plan.Steps)).Where(c => c.Field is not null && !labels.Any(l => PlanParser.SameLabel(l, c.Field))))
            if (labels.OrderByDescending(l => ComposerText.Similarity(l, c.Field)).First() is { } near && ComposerText.Similarity(near, c.Field) >= 0.75) c.Field = near;
        main.Sections.RemoveAll(s => s.Fields.Count == 0);
        main.Sections.Insert(0, new PlanSection { Title = known.Title, Fields = [.. known.Fields.Select(f => Of(f, "start"))] });
        return true;
    }

    /// <summary>«فرم ارزیابی دوره را پر می‌کند»: a step that fills a published form and enters nothing else, or whose own form has the title of
    /// one.</summary>
    /// <param name="said">What the text says about each step.</param>
    public static void InSteps(ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyDictionary<string, string> said)
    {
        foreach (var form in plan.Forms.Where(f => f.Role == FormRoles.Step && f.Existing is null))
            if (Named(catalog, form.Title) is { } same && Bare(same.Title) == Bare(form.Title)) form.Existing = same.Key;
        var main = plan.Forms.FirstOrDefault(f => f.Role == FormRoles.Case);
        foreach (var step in PlanParser.Flatten(plan.Steps).Where(s => s.Kind == StepKinds.Task && s.Fills.Count == 0 && plan.Forms.All(f => f.Step != s.Id)))
        {
            if (!said.TryGetValue(step.Id, out var words) || Named(catalog, words) is not { } known || known.Key == main?.Existing
                || !ComposerText.ContainsWords(ComposerText.Norm(words), "فرم " + Bare(known.Title))) continue;
            // (what the case form was to hold for it is that form's)
            if (main is not null) foreach (var s in main.Sections) s.Fields.RemoveAll(f => f.Step == step.Id);
            main?.Sections.RemoveAll(s => s.Fields.Count == 0);
            plan.Forms.Add(new PlanForm
            {
                Ref = "form_" + step.Id, Title = known.Title, Role = FormRoles.Step, Step = step.Id, Existing = known.Key,
                Sections = [new PlanSection { Title = known.Title, Fields = [.. known.Fields.Select(f => Of(f, step.Id))] }],
            });
        }
    }

    private static PlanField Of(CatalogField f, string step) =>
        new() { Label = f.Label, Type = f.Type, Required = f.Required, Options = f.Sensitive ? [] : [.. f.Options], Existing = f.Label, Sensitive = f.Sensitive, Step = step };
}
