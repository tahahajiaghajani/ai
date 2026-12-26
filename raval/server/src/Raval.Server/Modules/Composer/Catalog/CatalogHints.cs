using Raval.Core.Persian;

namespace Raval.Modules.Composer.Catalog;

/// <summary>
/// Compact, relevant hints of the catalog for the agents' prompts (docs/spec/COMPOSER.md §2): names only (never a value, a
/// person or a key the person cannot see — the snapshot is already trimmed for them), one per line, the most relevant to
/// the description first, cut at a character budget. The prompt builder drops lines from the end when the brownout context
/// is short, so what is cut is what matters least.
/// </summary>
public static class CatalogHints
{
    /// <summary>Words too common to tell relevance.</summary>
    private static readonly HashSet<string> Stop =
    [
        .. new[]
        {
            "و", "از", "به", "با", "در", "را", "که", "این", "آن", "برای", "یا", "تا", "هر", "پس", "سپس", "اگر", "باشد", "بود", "شود", "می", "ها",
            "فرم", "درخواست", "ثبت", "مرحله", "کند", "کنند", "شده", "خود", "نیز", "هم", "بر", "اطلاعات",
        }.Select(ComposerText.Norm),
    ];

    /// <summary>For the process agent: roles (and whether they sit in many units), unit kinds, skills, the directory names the
    /// description mentions, decision tables, connections and existing processes like the description.</summary>
    public static string ForStructure(CatalogSnapshot catalog, IReadOnlyList<DirectoryHint> directory, string text, int maxChars)
    {
        var lines = new List<(string Line, double Score)>();
        // what the text names comes first, in the directory's order (most relevant first)
        var order = 0;
        foreach (var h in directory)
        {
            var label = h.Kind switch
            {
                "role" => "سمت", "group" => "گروه", "unit" => "واحد", "skill" => "مهارت", "unitKind" => "نوع واحد", _ => null,
            };
            if (label is null || string.IsNullOrWhiteSpace(h.Name)) continue;
            lines.Add(($"{label}: {h.Name}{(h.Kind is "unitKind" || string.IsNullOrWhiteSpace(h.Detail) ? "" : $" ({h.Detail})")}", 10 - order++ * 0.01));
        }
        if (catalog.UnitKinds.Count > 0)
            lines.Add(("انواع واحد: " + string.Join("، ", catalog.UnitKinds.Select(ComposerDirectory.KindLabel).Distinct()), 5));
        foreach (var r in catalog.Roles)
            lines.Add((catalog.CanViewDirectory ? $"سمت: {r.Name} ({(r.Holders == 0 ? "کسی ندارد" : r.Units > 1 ? "در چند واحد" : "در یک واحد")})" : $"سمت: {r.Name}",
                Relevance(text, r.Name)));
        foreach (var s in catalog.Skills) lines.Add(($"مهارت: {s.Name}", Relevance(text, s.Name) - 0.05));
        foreach (var d in catalog.Decisions) lines.Add(($"جدول تصمیم: {d.Name}", Relevance(text, d.Name) + 0.1));
        foreach (var c in catalog.Connections) lines.Add(($"سرویس: {(string.IsNullOrWhiteSpace(c.Name) ? c.Key : c.Name)}", Relevance(text, c.Name) - 0.05));
        foreach (var p in catalog.Processes)
        {
            var score = Math.Max(Relevance(text, p.Name), Relevance(text, p.Description ?? "") * 0.6);
            if (score > 0.2) lines.Add(($"فرایند موجود: {p.Name}", score - 0.1));
        }
        return Join(lines, maxChars);
    }

    /// <summary>For the form agent: known fields (label → type, options) and existing forms and lists (key, title, field
    /// labels) relevant to the text.</summary>
    public static string ForForms(CatalogSnapshot catalog, string text, int maxChars)
    {
        var lines = new List<(string Line, double Score)>();
        foreach (var f in catalog.Fields)
        {
            var score = Relevance(text, f.Label);
            if (score <= 0) continue;
            // (what a sensitive field may hold is not told: «وضعیت پرونده کیفری [محکوم، …]»)
            var options = !f.Sensitive && f.Definition["options"] is System.Text.Json.Nodes.JsonArray o && o.Count > 0
                ? " [" + string.Join("، ", o.Take(8).Select(x => x?["label"]?.ToString() ?? x?.ToString() ?? "").Where(x => x.Length > 0)) + "]" : "";
            lines.Add(($"فیلد: {f.Label} ({f.Type}{(f.Sensitive ? "، حساس" : "")}){options}", score + Math.Min(f.Count, 5) * 0.02));
        }
        foreach (var form in catalog.Forms)
        {
            var labels = form.Fields.Select(x => x.Label).ToList();
            var score = Math.Max(Relevance(text, form.Title), labels.Count == 0 ? 0 : labels.Average(l => Relevance(text, l)) * 0.8);
            if (score <= 0.15) continue;
            var kind = form.Kind == "list" ? "فهرست" : "فرم موجود";
            lines.Add(($"{kind}: {form.Title} [{form.Key}]: {string.Join("، ", labels.Take(12))}", score + 0.05));
        }
        return Join(lines, maxChars);
    }

    /// <summary>How much a name is about the text, 0–1: all its words in the text in order → 1, else the share of its
    /// telling words the text has (a word matching when one starts with the other and both have 3 letters or more).</summary>
    public static double Relevance(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        if (ComposerText.ContainsWords(text, name)) return 1;
        var words = ComposerText.Words(name).Where(w => !Stop.Contains(w)).ToList();
        if (words.Count == 0) return 0;
        var have = ComposerText.Words(text).Where(w => !Stop.Contains(w)).ToHashSet(StringComparer.Ordinal);
        var hit = words.Count(w => have.Contains(w) || have.Any(t => t.Length >= 3 && w.Length >= 3 && (t.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(t, StringComparison.Ordinal))));
        return 0.9 * hit / words.Count;
    }

    private static string Join(List<(string Line, double Score)> lines, int maxChars)
    {
        var sb = new System.Text.StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (line, _) in lines.OrderByDescending(l => l.Score).ThenBy(l => l.Line, StringComparer.Ordinal))
        {
            var clean = PersianText.Clean(line).Replace('\n', ' ');
            if (!seen.Add(clean)) continue;
            if (sb.Length + clean.Length + 1 > maxChars) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(clean);
        }
        return sb.ToString();
    }
}
