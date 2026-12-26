using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Persian;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// The search normalisation is one rule in the server (<see cref="PersianText.Normalize"/>), SQL (core.fa_normalize) and
/// the browser (web/src/lib/persian.ts normalize, whose test reads the same normalize-cases.json): the spellings of a word
/// with and without its hamza carrier («مسئول/مسؤول/مسوول», «رئیس/رییس», «مسائل/مسایل», «پائیز/پاییز»), Arabic letters,
/// vowel marks, digits and half spaces fold alike, so each finds the others. The documents' search form
/// (<see cref="DocText.IndexNormalize"/>, SQL docs.index_text) is the same one without zero-width joiners and direction
/// marks (a case's «index»).
/// </summary>
public class PersianNormalizeTests(TestDb db) : IClassFixture<TestDb>
{
    internal static readonly Lazy<JsonObject> Cases = new(() => JsonNode.Parse(File.ReadAllText(Locate()))!.AsObject());

    private static string Locate([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "normalize-cases.json");
        if (File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Core", "normalize-cases.json");
            if (File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("normalize-cases.json not found");
    }

    /// <summary>Every case: its text, its search form and the documents' search form.</summary>
    private static IEnumerable<(string Text, string Normal, string Index)> All() =>
        Cases.Value["cases"]!.AsArray().Select(c => (c!["text"]!.GetValue<string>(), c["normal"]!.GetValue<string>(),
            (c["index"] ?? c["normal"])!.GetValue<string>()));

    private static string Show(string s) => string.Concat(s.Select(ch => ch is >= ' ' and <= '~' or (>= '\u0621' and <= '\u064A') or (>= '\u067E' and <= '\u06CC') ? ch.ToString() : $"\\u{(int)ch:X4}"));

    [Fact]
    public void TheServerFoldsEveryCase()
    {
        foreach (var (text, normal, index) in All())
        {
            Assert.True(normal == PersianText.Normalize(text), $"PersianText.Normalize({Show(text)}) = {Show(PersianText.Normalize(text))}, expected {Show(normal)}");
            Assert.True(index == DocText.IndexNormalize(text), $"DocText.IndexNormalize({Show(text)}) = {Show(DocText.IndexNormalize(text))}, expected {Show(index)}");
            // the snippet map points every normalised character at the one it came from
            var (mapped, map) = DocText.IndexNormalizeWithMap(text);
            Assert.Equal(index, mapped);
            Assert.Equal(mapped.Length, map.Length);
            for (var i = 0; i < map.Length; i++) Assert.Equal(mapped[i], PersianText.NormalizeAt(text, map[i]));
        }
        foreach (var group in Cases.Value["groups"]!.AsArray())
        {
            var forms = group!.AsArray().Select(x => PersianText.Normalize(x!.GetValue<string>())).Distinct().ToList();
            Assert.True(forms.Count == 1, $"{group.ToJsonString()} fold to {string.Join(", ", forms.Select(Show))}");
        }
        // normalised text stays as it is
        foreach (var (_, normal, index) in All())
        {
            Assert.Equal(normal, PersianText.Normalize(normal));
            Assert.Equal(index, DocText.IndexNormalize(index));
        }
    }

    [DbFact]
    public async Task SqlFoldsEveryCaseAsTheServerDoes()
    {
        await using var c = await db.Db.OpenAsync();
        foreach (var (text, normal, index) in All())
        {
            var (sql, indexed) = await c.QueryFirstAsync<(string, string)>("select core.fa_normalize(@text), docs.index_text(@text)", new { text });
            Assert.True(normal == sql, $"core.fa_normalize({Show(text)}) = {Show(sql)}, expected {Show(normal)}");
            Assert.True(index == indexed, $"docs.index_text({Show(text)}) = {Show(indexed)}, expected {Show(index)}");
        }
        Assert.Equal("", await c.ExecuteScalarAsync<string>("select core.fa_normalize(null)"));
        // full-text search: each spelling finds the others
        foreach (var group in Cases.Value["groups"]!.AsArray())
        {
            var words = group!.AsArray().Select(x => x!.GetValue<string>()).ToList();
            foreach (var a in words)
                foreach (var b in words)
                    Assert.True(await c.ExecuteScalarAsync<bool>("select core.fa_tsv(@a) @@ core.fa_tsquery(@b)", new { a, b }), $"«{b}» does not find «{a}»");
        }
    }
}
