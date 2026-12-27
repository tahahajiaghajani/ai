using System.Text;
using Raval.Core.Persian;

namespace Raval.Modules.Composer;

/// <summary>
/// Text matching shared by the composer's catalog, directory and compiler: the search form of Persian
/// (<see cref="PersianText.Normalize"/> ↔ SQL <c>core.fa_normalize</c>) with spaces collapsed, its words, and a trigram
/// similarity (Dice over character trigrams of the padded form) for names written a little differently.
/// </summary>
public static class ComposerText
{
    /// <summary>Courtesy words and particles dropped before matching a name («آقای احمدی» → «احمدی»).</summary>
    private static readonly HashSet<string> Courtesy =
    [
        PersianText.Normalize("آقای"), PersianText.Normalize("آقا"), PersianText.Normalize("خانم"), PersianText.Normalize("جناب"),
        PersianText.Normalize("سرکار"), PersianText.Normalize("دکتر"), PersianText.Normalize("مهندس"),
    ];

    /// <summary>The search form with whitespace collapsed to single spaces and trimmed.</summary>
    public static string Norm(string? s)
    {
        var n = PersianText.Normalize(s ?? "");
        var sb = new StringBuilder(n.Length);
        var space = false;
        foreach (var ch in n)
        {
            if (char.IsWhiteSpace(ch) || ch is '_' or '-' or '/' or '،' or ',' or '.' or '«' or '»' or ':' or '(' or ')')
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string[] Words(string? s) => Norm(s).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The search form of a name without courtesy words («جناب آقای دکتر احمدی» → «احمدی»).</summary>
    public static string Name(string? s) => string.Join(' ', Words(s).Where(w => !Courtesy.Contains(w)));

    /// <summary>Dice coefficient (0–1) over character trigrams of the search forms, each padded with a space.</summary>
    public static double Similarity(string? a, string? b)
    {
        var x = Trigrams(Norm(a));
        var y = Trigrams(Norm(b));
        if (x.Count == 0 || y.Count == 0) return 0;
        var common = 0;
        var pool = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in y) pool[t] = pool.GetValueOrDefault(t) + 1;
        foreach (var t in x)
            if (pool.TryGetValue(t, out var n) && n > 0) { common++; pool[t] = n - 1; }
        return 2.0 * common / (x.Count + y.Count);
    }

    /// <summary>The words of <paramref name="needle"/> appear in <paramref name="haystack"/> in order, as whole words.</summary>
    public static bool ContainsWords(string? haystack, string? needle)
    {
        var h = " " + Norm(haystack) + " ";
        var n = Norm(needle);
        return n.Length > 0 && h.Contains(" " + n + " ", StringComparison.Ordinal);
    }

    /// <summary>One name is the plural of the other, word by word («کارپرداز» — «کارپردازان»، «کارشناس حقوقی» — «کارشناسان حقوقی»، «نماینده فروش» — «نمایندگان فروش»).</summary>
    public static bool OneOfMany(string? one, string? many)
    {
        var (a, b) = (Words(one), Words(many));
        return a.Length > 0 && a.Length == b.Length && !a.SequenceEqual(b) && a.Zip(b).All(x => x.First == x.Second || Many(x.First, x.Second) || Many(x.Second, x.First));
        static bool Many(string w, string of) => w.Length > 2 && of.Length > w.Length && of.StartsWith(w[^1] == 'ه' ? w[..^1] : w, StringComparison.Ordinal) && (of[w.Length..] is "ان" or "ها" or "های" or "یان" || w[^1] == 'ه' && of[(w.Length - 1)..] == "گان");
    }

    /// <summary>Whether a title is of one branch («معاون شعبه»: true), of the branches («معاون شعب»، «مدیر امور شعب»: false) or of neither (null).</summary>
    public static bool? OneBranch(string? name) => Words(name).Skip(1).LastOrDefault(w => w is "شعب" or "شعبه") is { } w ? w == "شعبه" : null;

    private static List<string> Trigrams(string s)
    {
        var list = new List<string>();
        if (s.Length == 0) return list;
        var p = " " + s + " ";
        for (var i = 0; i + 3 <= p.Length; i++) list.Add(p.Substring(i, 3));
        return list;
    }
}
