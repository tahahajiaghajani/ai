using System.Text.Json.Nodes;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// Grid rows a person sends back, matched to the stored rows so the cells the person can neither see nor change keep
/// their stored values: hidden-type columns (people never write them) and sensitive cells sent back masked (people
/// without ViewSensitive). Rows carry no ids. The browser edits cells, appends rows and deletes rows, so the incoming
/// rows are aligned with the stored ones in order: rows whose visible cells are unchanged anchor the alignment (longest
/// common subsequence); between two anchors, rows pair up in order when as many remain on both sides (edited in place),
/// and after the last anchor the remaining stored rows pair with the first remaining incoming ones when rows were only
/// appended. Any other row is new: it gets no hidden cells, and a mask in it is refused — it would otherwise store the
/// mask itself or hand another row's value to this one.
/// </summary>
public static class GridCells
{
    /// <summary>Above this many row comparisons the alignment is greedy (still in order) instead of an LCS table.</summary>
    private const long MaxTable = 4_000_000;

    /// <param name="current">the grid in the current version, when <paramref name="grid"/> is that of an older record's
    /// version: cells it made sensitive since are shown masked on the record too (<see cref="RecordSecurity.ForReader"/>)</param>
    public static (JsonNode? Rows, string? Error) Merge(FieldDef grid, JsonNode? incoming, JsonNode? stored, bool protectHidden, bool protectSensitive,
        FieldDef? current = null)
    {
        var cols = grid.Components ?? [];
        var hidden = protectHidden ? cols.Where(c => c.Type == "hidden").ToList() : [];
        // each sensitive cell with the definition its mask follows
        var masks = protectSensitive ? RecordSecurity.SensitiveCells(grid, current) : new Dictionary<string, FieldDef>();
        var sensitive = cols.Where(c => masks.ContainsKey(c.Key) && c.Type != "hidden").ToList();
        if ((hidden.Count == 0 && sensitive.Count == 0) || incoming is not JsonArray rows) return (incoming, null);
        var visible = cols.Where(c => !hidden.Contains(c) && !sensitive.Contains(c) && !FieldTypes.Computed.Contains(c.Type)).ToList();
        var olds = stored is JsonArray s ? s.Select(r => r as JsonObject ?? []).ToList() : [];
        var news = rows.Select(r => r as JsonObject).ToList();

        string Signature(JsonObject? row) => string.Join("\u001f", visible.Select(c => Key(c, row?[c.Key])));
        // a masked cell only pairs with the stored cell it is the mask of
        bool Fits(JsonObject? row, JsonObject old) =>
            sensitive.All(c => !RecordSecurity.LooksMasked(row?[c.Key]) || RecordSecurity.IsMaskOf(masks[c.Key], row?[c.Key], old[c.Key]));

        var oldSig = olds.Select(Signature).ToList();
        var newSig = news.Select(Signature).ToList();
        bool Same(int i, int j) => newSig[i] == oldSig[j] && Fits(news[i], olds[j]);

        var pair = Enumerable.Repeat(-1, news.Count).ToArray();
        var anchors = Anchors(news.Count, olds.Count, Same);
        foreach (var (i, j) in anchors) pair[i] = j;
        // the gaps around the anchors: rows edited in place pair in order; rows appended after the last anchor are new
        var bounds = new List<(int I, int J)> { (-1, -1) };
        bounds.AddRange(anchors);
        bounds.Add((news.Count, olds.Count));
        for (var k = 0; k + 1 < bounds.Count; k++)
        {
            var (i0, j0) = bounds[k];
            var (i1, j1) = bounds[k + 1];
            var inGap = i1 - i0 - 1;
            var oldGap = j1 - j0 - 1;
            var last = k + 2 == bounds.Count;
            if (inGap == 0 || oldGap == 0 || (inGap != oldGap && !(last && inGap > oldGap))) continue;
            for (var n = 0; n < Math.Min(inGap, oldGap); n++)
                if (Fits(news[i0 + 1 + n], olds[j0 + 1 + n])) pair[i0 + 1 + n] = j0 + 1 + n;
        }

        var result = new JsonArray();
        for (var i = 0; i < news.Count; i++)
        {
            if (news[i] is not { } row)
            {
                result.Add(rows[i]?.DeepClone());
                continue;
            }
            var copy = (JsonObject)row.DeepClone();
            var old = pair[i] >= 0 ? olds[pair[i]] : null;
            foreach (var c in hidden)
            {
                if (old is not null && old.TryGetPropertyValue(c.Key, out var kept)) copy[c.Key] = kept?.DeepClone();
                else copy.Remove(c.Key);
            }
            foreach (var c in sensitive)
            {
                if (!RecordSecurity.LooksMasked(copy[c.Key])) continue;
                if (old is null) return (incoming, $"ردیف {FormValidator.FaNum(i + 1)}: «{c.Label}» را دوباره وارد کنید؛ مقدار پنهان این ردیف شناخته نشد.");
                copy[c.Key] = old[c.Key]?.DeepClone();
            }
            result.Add(copy);
        }
        return (result, null);
    }

    /// <summary>Pairs (incoming, stored) of equal rows, in order on both sides.</summary>
    private static List<(int I, int J)> Anchors(int n, int m, Func<int, int, bool> same)
    {
        var result = new List<(int, int)>();
        if (n == 0 || m == 0) return result;
        if ((long)n * m > MaxTable)
        {
            var j = 0;
            for (var i = 0; i < n && j < m; i++)
                for (var k = j; k < m; k++)
                    if (same(i, k)) { result.Add((i, k)); j = k + 1; break; }
            return result;
        }
        var eq = new bool[n, m];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < m; j++) eq[i, j] = same(i, j);
        var len = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                len[i, j] = eq[i, j] ? len[i + 1, j + 1] + 1 : Math.Max(len[i + 1, j], len[i, j + 1]);
        for (int i = 0, j = 0; i < n && j < m;)
        {
            if (eq[i, j] && len[i, j] == len[i + 1, j + 1] + 1) { result.Add((i, j)); i++; j++; }
            else if (len[i + 1, j] >= len[i, j + 1]) i++;
            else j++;
        }
        return result;
    }

    /// <summary>A cell as compared between the browser's copy and the stored row: people, files and lookups by their id or
    /// value (the server fills in names, sizes and labels), everything else as JSON; empty values are equal.</summary>
    private static string Key(FieldDef c, JsonNode? v)
    {
        if (FormValidator.Empty(v)) return "";
        static string? Id(JsonNode? x) => x is JsonObject o ? J.Str(o, "id") : J.Text(x);
        return c.Type switch
        {
            "user" or "group" or "orgUnit" or "file" or "image" or "signature" => Id(v) ?? v!.ToJsonString(),
            "users" or "files" => v is JsonArray a ? string.Join(",", a.Select(Id)) : v!.ToJsonString(),
            "lookup" => v is JsonObject l ? J.Text(l["value"]) ?? "" : J.Text(v) ?? v!.ToJsonString(),
            _ => v!.ToJsonString(),
        };
    }
}
