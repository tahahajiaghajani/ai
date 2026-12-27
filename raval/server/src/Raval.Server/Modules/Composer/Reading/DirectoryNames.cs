using System.Collections;

namespace Raval.Modules.Composer.Reading;

/// <summary>A name of the directory, or another way a unit or a group is called, as it is looked for in a text.</summary>
/// <param name="Order">Its place among the names: the longest first.</param>
internal sealed record KnownName(string Kind, string Name, string[] Words, int Order)
{
    /// <summary>Of two as long, a role before a group before the rest.</summary>
    public static int Rank(string kind) => kind == "role" ? 0 : kind == "group" ? 1 : 2;
}

/// <summary>
/// The names of the directory a text is read with, made ready once for the whole reading (<see cref="Of"/>): the ways each is said, the longest first, and which begin with a word. Every reader of the
/// text and every item of a list looks its words up among the names that begin so; none goes over the whole directory, so what a text costs is bounded by what it says.
/// </summary>
internal sealed class DirectoryNames : IReadOnlyList<(string Kind, string Name)>
{
    /// <summary>What an organisation calls its units, said one for another.</summary>
    public static readonly HashSet<string> UnitWords = Lexicon.Set("اداره واحد بخش دایره مدیریت امور معاونت دفتر");

    /// <summary>A unit without the word for what it is («منابع انسانی»), or one side of its «و» («پشتیبانی» of «اداره پشتیبانی و تدارکات»).</summary>
    /// <param name="Side">It is one side.</param>
    /// <param name="Sided">The unit has two sides.</param>
    internal sealed record UnitPart(string Name, string[] Words, bool Side, bool Sided);

    private readonly List<(string Kind, string Name)> _given;
    private readonly HashSet<string> _names = new(StringComparer.Ordinal), _norms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<KnownName>> _opening = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<UnitPart>> _parts = new(StringComparer.Ordinal);
    /// <summary>First words by their first letter, and by that of their singular («اعضای» is of «عضو»).</summary>
    private readonly Dictionary<char, List<string>> _letters = [];
    /// <summary>The names a word may begin, once it was asked for.</summary>
    private readonly Dictionary<string, IReadOnlyList<KnownName>> _like = new(StringComparer.Ordinal);

    /// <summary>People, by first and last name.</summary>
    public IReadOnlyList<KnownName> People { get; }

    /// <summary>The names as they are when they were made ready before.</summary>
    public static DirectoryNames Of(IEnumerable<(string Kind, string Name)> names) => names as DirectoryNames ?? new DirectoryNames(names);

    public DirectoryNames(IEnumerable<(string Kind, string Name)> names)
    {
        _given = [.. names];
        var said = new List<(string Kind, string Name, string[] Words)>();
        foreach (var (kind, name) in _given)
        {
            if (kind is not ("role" or "group" or "unit" or "skill" or "person")) continue;
            var words = ComposerText.Words(name);
            if (words.Length == 0) continue;
            _names.Add(name);
            _norms.Add(ComposerText.Norm(name));
            said.Add((kind, name, words));
            // «گروه کارشناسان حقوقی» is also called «کارشناسان حقوقی»
            if (kind == "group" && words.Length > 1 && words[0] is "گروه" or "تیم") said.Add((kind, name, words[1..]));
            // «منابع انسانی»، «واحد مالی»، «امور مالی» for «اداره منابع انسانی»، «اداره مالی»
            if (kind == "unit" && words.Length > 1 && UnitWords.Contains(words[0]))
            {
                if (words.Length > 2) said.Add((kind, name, words[1..]));
                foreach (var other in UnitWords) if (other != words[0]) said.Add((kind, name, [other, .. words[1..]]));
            }
        }
        var all = said.OrderByDescending(n => n.Words.Length).ThenBy(n => KnownName.Rank(n.Kind)).Select((n, i) => new KnownName(n.Kind, n.Name, n.Words, i)).ToList();
        People = [.. all.Where(n => n.Kind == "person")];
        foreach (var n in all)
        {
            if (!_opening.TryGetValue(n.Words[0], out var those))
            {
                _opening[n.Words[0]] = those = [];
                foreach (var letter in new[] { n.Words[0][0], Lexicon.Singular(n.Words[0])[0] }.Distinct())
                    if (_letters.TryGetValue(letter, out var with)) with.Add(n.Words[0]); else _letters[letter] = [n.Words[0]];
            }
            those.Add(n);
            if (n.Kind != "unit" || n.Words.Length < 2 || !UnitWords.Contains(n.Words[0])) continue;
            var rest = n.Words[1..];
            var sided = rest.Contains("و");
            void Part(string[] words, bool side)
            {
                if (words.Length == 0) return;
                if (_parts.TryGetValue(words[0], out var with)) with.Add(new UnitPart(n.Name, words, side, sided)); else _parts[words[0]] = [new UnitPart(n.Name, words, side, sided)];
            }
            Part(rest, side: false);
            if (!sided) continue;
            Part([.. rest.TakeWhile(w => w != "و")], side: true);
            Part([.. rest.SkipWhile(w => w != "و").Skip(1)], side: true);
        }
    }

    /// <summary>The names that begin with this very word, the longest first.</summary>
    public IReadOnlyList<KnownName> Opening(string word) => _opening.GetValueOrDefault(word) ?? [];

    /// <summary>The names this word may begin: with another ending, or a letter off.</summary>
    public IReadOnlyList<KnownName> Like(string word)
    {
        if (word.Length == 0) return [];
        if (_like.TryGetValue(word, out var found)) return found;
        var firsts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var letter in new[] { word[0], Lexicon.Singular(word)[0] }.Distinct())
            foreach (var first in _letters.GetValueOrDefault(letter) ?? [])
                if (ProcessText.SameWord(word, first) || ActorReader.Misspelt(word, first)) firsts.Add(first);
        return _like[word] = firsts.Count == 0 ? [] : [.. firsts.SelectMany(f => _opening[f]).OrderBy(n => n.Order)];
    }

    /// <summary>The parts of units' names that begin with this very word, in the order of the names.</summary>
    public IReadOnlyList<UnitPart> Parts(string word) => _parts.GetValueOrDefault(word) ?? [];

    /// <summary>The organisation calls something exactly so.</summary>
    public bool Has(string? name) => name is not null && _names.Contains(name);

    /// <summary>The organisation has this name, however it is written.</summary>
    public bool Holds(string? name) => name is not null && _norms.Contains(ComposerText.Norm(name));

    public int Count => _given.Count;
    public (string Kind, string Name) this[int index] => _given[index];
    public IEnumerator<(string Kind, string Name)> GetEnumerator() => _given.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
