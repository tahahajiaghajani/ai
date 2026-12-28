using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The words of the person each step comes from (docs/spec/COMPOSER.md §7): the preview shows them beside the step, so that whoever checks the draft compares
/// the two without looking for the place. The rules read a text in plain words of their own, so what a step was read from is looked for in the text as it was
/// written, by the words they share; of a long sentence only the part that says it is shown, and nothing where too few words are shared.
/// </summary>
public static class SaidIn
{
    /// <summary>The key of whoever starts, as in the preview.</summary>
    public const string Start = "start";

    /// <summary>Longest quotation.</summary>
    private const int MaxLength = 200;
    /// <summary>Longest sentence shown whole.</summary>
    private const int Whole = 110;
    /// <summary>Most words a step is looked for by.</summary>
    private const int MaxWords = 40;
    /// <summary>Least share of a step's words a quotation holds.</summary>
    private const double Least = 0.5;

    /// <param name="words">What the rules read each step from; a step without them is looked for by its name, who does it and what is entered in it.</param>
    public static Dictionary<string, string> Of(ComposerPlan plan, string description, IReadOnlyList<string> instructions, IReadOnlyDictionary<string, string>? words = null)
    {
        var sentences = instructions.Prepend(description).SelectMany(Sentences).Select(s => (Text: s, Words: Telling(s))).Where(s => s.Words.Count > 0).ToList();
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (sentences.Count == 0) return found;
        void Look(string id, string said)
        {
            var telling = Telling(said).Take(MaxWords).ToHashSet(StringComparer.Ordinal);
            if (telling.Count == 0) return;
            // (the last that says it best: an instruction said later changed it)
            var best = sentences.Select(s => (s.Text, Shared: telling.Count(s.Words.Contains))).Aggregate((Text: "", Shared: 0), (a, b) => b.Shared >= a.Shared && b.Shared > 0 ? b : a);
            if (best.Shared < telling.Count * Least) return;
            if (PlanParser.Short(Part(best.Text, telling), MaxLength) is { } part) found[id] = part;
        }
        if (words?.GetValueOrDefault(Start) is { } begins) Look(Start, begins);
        foreach (var s in PlanParser.Flatten(plan.Steps).Where(s => s.Kind is not (StepKinds.Decision or StepKinds.Parallel or StepKinds.End)))
            Look(s.Id, words?.GetValueOrDefault(s.Id) ?? string.Join(' ', [s.Name, s.Actor?.Text, s.Notice?.To?.Text, .. s.Fills]));
        return found;
    }

    /// <summary>The words of a text that tell what it is about.</summary>
    private static HashSet<string> Telling(string text) => [.. ComposerText.Words(text).Select(Lexicon.Read).Where(w => w.Length > 1 && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w))];

    /// <summary>A text in sentences as they were written; a point inside a number ends none.</summary>
    private static IEnumerable<string> Sentences(string text)
    {
        var from = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && !(text[i] is '.' or '؟' or '?' or '!' or '؛' or ';' or '\n') || i > 0 && i + 1 < text.Length && text[i] == '.' && char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1])) continue;
            var said = text[from..i].Trim(' ', '\r', '\t', '-', '•', '*', '–', '—');
            if (said.Any(char.IsLetter)) yield return said;
            from = i + 1;
        }
    }

    /// <summary>The part of a long sentence that holds most of these words, in as few of its pieces as do.</summary>
    private static string Part(string sentence, HashSet<string> telling)
    {
        if (sentence.Length <= Whole) return sentence;
        var pieces = new List<(int From, int To, HashSet<string> Words)>();
        var from = 0;
        for (var i = 1; i <= sentence.Length; i++)
        {
            if (i < sentence.Length && !(sentence[i] is '،' or ',' || sentence[i] == ' ' && sentence.AsSpan(i).StartsWith(" و ", StringComparison.Ordinal))) continue;
            if (sentence[from..i].Trim().Length > 0) pieces.Add((from, i, Telling(sentence[from..i])));
            from = i;
        }
        var (best, at) = (-1.0, (From: 0, To: sentence.Length));
        for (var a = 0; a < pieces.Count; a++)
        {
            var held = new HashSet<string>(StringComparer.Ordinal);
            for (var b = a; b < pieces.Count && (b == a || pieces[b].To - pieces[a].From <= MaxLength); b++)
            {
                held.UnionWith(pieces[b].Words);
                var score = telling.Count(held.Contains) - 0.2 * (b - a);
                if (score > best) (best, at) = (score, (pieces[a].From, pieces[b].To));
            }
        }
        var part = sentence[at.From..at.To].Trim(' ', '،', ',');
        return part.StartsWith("و ", StringComparison.Ordinal) ? part[2..].TrimStart() : part;
    }
}
