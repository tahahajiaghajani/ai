using System.Runtime.CompilerServices;
using Raval.Core.Ai;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>The description of one form read by rules (<see cref="FormText"/>): each text of <c>readings/forms.txt</c> with what is read in it.</summary>
public class FormTextTests
{
    private static string Source([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "readings", "forms.txt");

    private static IEnumerable<(string Text, string Read)> Cases()
    {
        foreach (var block in File.ReadAllText(Source()).ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var at = block.IndexOf("\n   → ", StringComparison.Ordinal);
            if (at >= 0) yield return (block[..at].Trim(), block[(at + "\n   → ".Length)..].TrimEnd());
        }
    }

    private static string Told(FormOutline o)
    {
        var fields = string.Concat(o.Sections.Select(s => "\n     " + (s.Title is null ? "" : $"[{s.Title}] ") + string.Join("، ", s.Fields.Select(f =>
            f.Label + ":" + f.Type + (f.Required ? "*" : "") + (f.Options is { Count: > 0 } ? "{" + string.Join("/", f.Options) + "}" : "") + (f.List is { } l ? "→" + l : "") + (f.Help is { } h ? $"({h})" : "")))));
        return (!o.Fields.Any() ? "TITLE ONLY " : o.Whole ? "whole " : $"PART({string.Join(" | ", o.Unread)}) ") + $"«{o.Title}»" + fields;
    }

    [Fact]
    public void Every_description_of_a_form_is_read_as_it_says()
    {
        var cases = Cases().ToList();
        Assert.True(cases.Count > 30);
        var wrong = cases.Select(c => (c.Text, c.Read, Now: Told(FormText.Read(c.Text)))).Where(c => c.Now != c.Read).ToList();
        Assert.True(wrong.Count == 0, string.Join("\n\n", wrong.Select(w => $"{w.Text}\n   → {w.Read}\nnow{w.Now}")));
    }

    /// <summary>Whatever is written, something is read of it and nothing breaks.</summary>
    [Theory]
    [InlineData("؟")]
    [InlineData("فرم")]
    [InlineData("()()،،،:::")]
    [InlineData("فرم:\n\n\n-\n-\n")]
    [InlineData("بخش\nبخش:\nقسمت")]
    [InlineData("شامل شامل شامل را را را که که")]
    [InlineData("asdf qwer 123 ۴۵۶ ,,, ;;; «»")]
    public void No_text_breaks_the_reading(string text) => Assert.NotEmpty(FormText.Read(text).Title);
}
