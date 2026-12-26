using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>One of Iran's provinces: its ISO 3166-2:IR code (the Statistical Centre of Iran's number), its Persian name
/// without «استان», its English name and other spellings people write.</summary>
public sealed record Province(string Code, string Name, string English, string[] Aliases);

/// <summary>
/// Iran's 31 provinces — the option set a form's choice field and an org unit's «استان» take (value: the code, label: the
/// Persian name) and what the reports' map (chart «map», the bundled web/public/maps/iran-provinces.json) draws. A name
/// matches whatever way it is written: Arabic or Persian yeh and kaf, alef with or without madda, with or without «استان»,
/// spaces and half-spaces, its English name or its code (<see cref="Match"/>). The same table and rules are in the web
/// (lib/provinces.ts); both read tests/Reports/province-cases.json.
/// </summary>
public static class Provinces
{
    public static readonly IReadOnlyList<Province> All =
    [
        new("IR-00", "مرکزی", "Markazi", []),
        new("IR-01", "گیلان", "Gilan", ["Guilan"]),
        new("IR-02", "مازندران", "Mazandaran", ["Mazanderan"]),
        new("IR-03", "آذربایجان شرقی", "East Azerbaijan", ["East Azarbaijan", "Azarbayjan-e Sharqi", "Azerbaijan Sharghi", "آذربایجان شرق"]),
        new("IR-04", "آذربایجان غربی", "West Azerbaijan", ["West Azarbaijan", "Azarbayjan-e Gharbi", "Azerbaijan Gharbi", "آذربایجان غرب"]),
        new("IR-05", "کرمانشاه", "Kermanshah", ["Kermanshahan"]),
        new("IR-06", "خوزستان", "Khuzestan", ["Khouzestan", "Khuzistan"]),
        new("IR-07", "فارس", "Fars", []),
        new("IR-08", "کرمان", "Kerman", []),
        new("IR-09", "خراسان رضوی", "Razavi Khorasan", ["Khorasan Razavi", "Khorasan-e Razavi"]),
        new("IR-10", "اصفهان", "Isfahan", ["Esfahan", "Ispahan"]),
        new("IR-11", "سیستان و بلوچستان", "Sistan and Baluchestan", ["Sistan and Baluchistan", "Sistan va Baluchestan", "Sistan-Baluchestan", "سیستان بلوچستان"]),
        new("IR-12", "کردستان", "Kurdistan", ["Kordestan", "Kurdestan"]),
        new("IR-13", "همدان", "Hamadan", ["Hamedan"]),
        new("IR-14", "چهارمحال و بختیاری", "Chaharmahal and Bakhtiari", ["Chahar Mahall and Bakhtiari", "Chaharmahal va Bakhtiari", "Chaharmahal-Bakhtiari", "چهارمحال بختیاری"]),
        new("IR-15", "لرستان", "Lorestan", ["Luristan"]),
        new("IR-16", "ایلام", "Ilam", []),
        new("IR-17", "کهگیلویه و بویراحمد", "Kohgiluyeh and Boyer-Ahmad", ["Kohgiluyeh and Buyer Ahmad", "Kohgiluyeh va Boyer-Ahmad", "Kohkiluyeh and Boyer-Ahmad", "کهگیلویه بویراحمد"]),
        new("IR-18", "بوشهر", "Bushehr", ["Bushire"]),
        new("IR-19", "زنجان", "Zanjan", []),
        new("IR-20", "سمنان", "Semnan", []),
        new("IR-21", "یزد", "Yazd", ["Yezd"]),
        new("IR-22", "هرمزگان", "Hormozgan", ["Hormozgaan"]),
        new("IR-23", "تهران", "Tehran", ["Teheran"]),
        new("IR-24", "اردبیل", "Ardabil", ["Ardebil"]),
        new("IR-25", "قم", "Qom", ["Ghom", "Qum"]),
        new("IR-26", "قزوین", "Qazvin", ["Ghazvin"]),
        new("IR-27", "گلستان", "Golestan", []),
        new("IR-28", "خراسان شمالی", "North Khorasan", ["Khorasan Shomali", "Khorasan-e Shomali"]),
        new("IR-29", "خراسان جنوبی", "South Khorasan", ["Khorasan Jonubi", "Khorasan-e Jonubi"]),
        new("IR-30", "البرز", "Alborz", ["Elburz"]),
    ];

    /// <summary>The option set: the code as the value, the Persian name as the label.</summary>
    public static readonly OptionDef[] Options = [.. All.Select(p => new OptionDef(p.Code, p.Name))];

    /// <summary>Words a province's name may come with that say nothing of which one it is.</summary>
    private static readonly HashSet<string> Noise = ["استان", "province"];

    private static readonly Dictionary<string, Province> Index = Build();

    private static Dictionary<string, Province> Build()
    {
        var index = new Dictionary<string, Province>(StringComparer.Ordinal);
        foreach (var p in All)
            foreach (var name in new[] { p.Code, p.Name, p.English }.Concat(p.Aliases))
                if (!index.TryAdd(Key(name), p) && index[Key(name)] != p) throw new InvalidOperationException($"«{name}» names two provinces");
        return index;
    }

    /// <summary>A name as it is compared: normalised (<see cref="PersianText.Normalize"/>: yeh, kaf, alef, half-space,
    /// diacritics, case), without «استان», its words run together (spaces, hyphens and the like dropped).</summary>
    public static string Key(string? text)
    {
        var sb = new StringBuilder();
        foreach (var word in Words(PersianText.Normalize(text)))
            if (!Noise.Contains(word)) sb.Append(word);
        return sb.ToString();
    }

    private static IEnumerable<string> Words(string s)
    {
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            var letter = i < s.Length && char.IsLetterOrDigit(s[i]);
            if (letter && start < 0) start = i;
            else if (!letter && start >= 0) { yield return s[start..i]; start = -1; }
        }
    }

    /// <summary>The province a text names, or null (a city, the old «خراسان», a bare number, anything else).</summary>
    public static Province? Match(string? text) => string.IsNullOrWhiteSpace(text) ? null : Index.GetValueOrDefault(Key(text));

    /// <summary>The provinces of a result's groups: its single grouping (no time bucket) by provinces — at least three different
    /// ones, and at least 80% of its groups (but «سایر» and empty ones) named a province by their label or value. Null when it
    /// is not; else the province of each such row and the labels that named none (shown as a warning under the map).</summary>
    public static ProvinceGrouping? Grouping(QueryResult r)
    {
        var dims = r.Dimensions.ToList();
        if (dims.Count != 1 || dims[0].Bucket is not null) return null;
        var d = dims[0];
        var rows = new List<(JsonObject Row, Province Province)>();
        var unmatched = new List<string>();
        var considered = 0;
        foreach (var row in r.Rows)
        {
            if (row["isOther"] is not null || row[d.Key] is null || row[d.Key]!.ToString().Length == 0) continue;
            considered++;
            var label = row[d.Key + "Label"]?.ToString();
            if ((Match(label) ?? Match(row[d.Key]!.ToString())) is { } p) rows.Add((row, p));
            else unmatched.Add(label ?? row[d.Key]!.ToString());
        }
        var distinct = rows.Select(x => x.Province.Code).Distinct().Count();
        return distinct >= 3 && rows.Count >= 0.8 * considered ? new ProvinceGrouping(rows, unmatched) : null;
    }

    /// <summary>«۲ گروه با استانی جور نشد: «نامشخص»، «خارج از کشور»» (the first three, then «و …»).</summary>
    public static string NotMatched(IReadOnlyList<string> unmatched) =>
        $"{PersianText.FormatNumber(unmatched.Count)} گروه با استانی جور نشد: {string.Join("، ", unmatched.Take(3).Select(u => $"«{u}»"))}{(unmatched.Count > 3 ? " و …" : "")}";
}

/// <summary>A result by provinces: each row that names one, and the labels that name none.</summary>
public sealed record ProvinceGrouping(IReadOnlyList<(JsonObject Row, Province Province)> Rows, IReadOnlyList<string> Unmatched);
