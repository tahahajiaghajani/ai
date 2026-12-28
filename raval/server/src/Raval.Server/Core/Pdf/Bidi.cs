using System.Globalization;

namespace Raval.Core.Pdf;

/// <summary>The base direction of a paragraph: right-to-left (Persian), left-to-right, or that of its first strong character
/// (right-to-left when it has none).</summary>
public enum TextDirection { Auto, Rtl, Ltr }

/// <summary>
/// The Unicode bidirectional algorithm (UAX #9) for the text a PDF draws: character types, the weak and neutral rules (W1–W7,
/// N1–N2), implicit levels (I1–I2), and per line the reset of trailing white space (L1) and the reversal into visual runs (L2).
/// Explicit embeddings, overrides and isolates are ignored (removed as in X9): people type none into forms and reports. Mirrored
/// characters (brackets, guillemets) are HarfBuzz's job when it shapes a right-to-left run (L4), as the browser's.
/// </summary>
internal static class Bidi
{
    internal enum T : byte { L, R, AL, EN, ES, ET, AN, CS, NSM, BN, B, S, WS, ON }

    /// <summary>The bidirectional type of a code point (Unicode's DerivedBidiClass for the scripts and signs Raval meets).</summary>
    public static T TypeOf(int cp)
    {
        switch (cp)
        {
            case 0x0009 or 0x000B or 0x001F: return T.S;
            case 0x000A or 0x000D or 0x001C or 0x001D or 0x001E or 0x0085 or 0x2029: return T.B;
            case 0x000C or 0x0020 or 0x1680 or 0x2028 or 0x205F or 0x3000: return T.WS;
            case >= 0x2000 and <= 0x200A: return T.WS;
            case 0x00A0 or 0x202F or 0x002C or 0x002E or 0x002F or 0x003A or 0x060C or 0x2044 or 0xFE50 or 0xFE52 or 0xFE55
                or 0xFF0C or 0xFF0E or 0xFF0F or 0xFF1A: return T.CS;
            case 0x002B or 0x002D or 0x2212 or 0x207A or 0x207B or 0x208A or 0x208B or 0xFB29 or 0xFE62 or 0xFE63 or 0xFF0B or 0xFF0D: return T.ES;
            case 0x0023 or 0x0024 or 0x0025 or 0x00B0 or 0x00B1 or 0x0609 or 0x060A or 0x066A or 0x2030 or 0x2031 or 0x2032 or 0x2033 or 0x2034
                or 0x212E or 0x2213 or 0xFE5F or 0xFE69 or 0xFE6A or 0xFF03 or 0xFF04 or 0xFF05 or 0xFFE0 or 0xFFE1 or 0xFFE5 or 0xFFE6: return T.ET;
            case >= 0x00A2 and <= 0x00A5: return T.ET;
            case >= 0x20A0 and <= 0x20CF: return T.ET;
            case >= 0x0030 and <= 0x0039: return T.EN;
            case 0x00B2 or 0x00B3 or 0x00B9 or 0x2070: return T.EN;
            case >= 0x2074 and <= 0x2079: return T.EN;
            case >= 0x2080 and <= 0x2089: return T.EN;
            case >= 0xFF10 and <= 0xFF19: return T.EN;
            case >= 0x06F0 and <= 0x06F9: return T.EN; // Persian digits
            case >= 0x0660 and <= 0x0669: return T.AN; // Arabic-Indic digits
            case 0x066B or 0x066C or 0x06DD or 0x0890 or 0x0891 or 0x08E2: return T.AN; // Arabic decimal and thousands separators
            case >= 0x0600 and <= 0x0605: return T.AN;
            case 0x200E: return T.L; // left-to-right mark
            case 0x200F: return T.R; // right-to-left mark
            case 0x061C: return T.AL; // Arabic letter mark
            case 0x00AD or 0x180E or 0xFEFF: return T.BN;
            case >= 0x200B and <= 0x200D: return T.BN; // zero-width space, non-joiner, joiner
            case >= 0x202A and <= 0x202E: return T.BN; // embeddings and overrides: ignored
            case >= 0x2060 and <= 0x206F: return T.BN; // isolates and invisible operators: ignored
        }
        var cat = cp <= 0xFFFF ? CharUnicodeInfo.GetUnicodeCategory((char)cp) : CharUnicodeInfo.GetUnicodeCategory(cp);
        switch (cat)
        {
            case UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark: return T.NSM;
            case UnicodeCategory.Format or UnicodeCategory.Control: return T.BN;
            case UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator: return T.WS;
            case UnicodeCategory.ParagraphSeparator: return T.B;
        }
        // right-to-left scripts: Hebrew (R), Arabic, Syriac, Thaana and the Arabic presentation forms (AL), NKo and others (R)
        if (cp is >= 0x0590 and <= 0x05FF or >= 0x07C0 and <= 0x085F or >= 0xFB1D and <= 0xFB4F or >= 0x10800 and <= 0x10FFF or >= 0x1E800 and <= 0x1EDFF)
            return T.R;
        if (cp is >= 0x0600 and <= 0x07BF or >= 0x0860 and <= 0x08FF or >= 0xFB50 and <= 0xFDCF or >= 0xFDF0 and <= 0xFDFF or >= 0xFE70 and <= 0xFEFE
            or >= 0x1EE00 and <= 0x1EEFF)
        {
            // in the Arabic block: signs that are numbers or neutral
            if (cp is 0x0606 or 0x0607 or 0x060E or 0x060F or 0x06DE or 0x06E9 or 0xFD3E or 0xFD3F) return T.ON;
            return T.AL;
        }
        return cat switch
        {
            UnicodeCategory.CurrencySymbol => T.ET,
            UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation
                or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation
                or UnicodeCategory.MathSymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol or UnicodeCategory.OtherNumber => T.ON,
            _ => T.L,
        };
    }

    /// <summary>The types of text[start, end), a surrogate pair's two halves both its code point's.</summary>
    public static T[] Types(string text, int start, int end)
    {
        var types = new T[end - start];
        for (var i = start; i < end; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < end && char.IsLowSurrogate(text[i + 1]))
            {
                types[i - start] = types[i + 1 - start] = TypeOf(char.ConvertToUtf32(text[i], text[i + 1]));
                i++;
            }
            else types[i - start] = TypeOf(text[i]);
        }
        return types;
    }

    /// <summary>A paragraph's level (P2–P3): 1 right-to-left, 0 left-to-right; <see cref="TextDirection.Auto"/> takes its first
    /// strong character's, and right-to-left when it has none.</summary>
    public static int ParagraphLevel(T[] types, TextDirection direction)
    {
        if (direction == TextDirection.Rtl) return 1;
        if (direction == TextDirection.Ltr) return 0;
        foreach (var t in types)
        {
            if (t == T.L) return 0;
            if (t is T.R or T.AL) return 1;
        }
        return 1;
    }

    /// <summary>The resolved level of every character of a paragraph (its types, <see cref="Types"/>) at paragraph level
    /// <paramref name="p"/>: rules W1–W7, N1–N2 and I1–I2 over one isolating run sequence (no explicit embeddings). Ignored
    /// characters (BN) take the level of the character before them.</summary>
    public static byte[] Levels(T[] types, int p)
    {
        var n = types.Length;
        var index = new List<int>(n);
        for (var i = 0; i < n; i++) if (types[i] != T.BN) index.Add(i);
        var m = index.Count;
        var t = new T[m];
        for (var k = 0; k < m; k++) t[k] = types[index[k]];
        var e = p % 2 == 0 ? T.L : T.R; // sos and eos: no embeddings, the paragraph's direction

        // W1: a mark takes the type of the character before it
        var prev = e;
        for (var k = 0; k < m; k++)
        {
            if (t[k] == T.NSM) t[k] = prev;
            prev = t[k];
        }
        // W2: European digits after Arabic letters are Arabic numbers
        var strong = e;
        for (var k = 0; k < m; k++)
        {
            if (t[k] is T.L or T.R or T.AL) strong = t[k];
            else if (t[k] == T.EN && strong == T.AL) t[k] = T.AN;
        }
        // W3
        for (var k = 0; k < m; k++) if (t[k] == T.AL) t[k] = T.R;
        // W4: one separator between two numbers of a kind joins them
        for (var k = 1; k + 1 < m; k++)
        {
            if (t[k] == T.ES && t[k - 1] == T.EN && t[k + 1] == T.EN) t[k] = T.EN;
            else if (t[k] == T.CS && t[k - 1] == T.EN && t[k + 1] == T.EN) t[k] = T.EN;
            else if (t[k] == T.CS && t[k - 1] == T.AN && t[k + 1] == T.AN) t[k] = T.AN;
        }
        // W5: terminators (%, currency) next to European numbers belong to them
        for (var k = 0; k < m;)
        {
            if (t[k] != T.ET) { k++; continue; }
            var r = k;
            while (r < m && t[r] == T.ET) r++;
            if (k > 0 && t[k - 1] == T.EN || r < m && t[r] == T.EN)
                for (var j = k; j < r; j++) t[j] = T.EN;
            k = r;
        }
        // W6: the separators and terminators left are neutral
        for (var k = 0; k < m; k++) if (t[k] is T.ES or T.ET or T.CS) t[k] = T.ON;
        // W7: European numbers in left-to-right text are left-to-right
        strong = e;
        for (var k = 0; k < m; k++)
        {
            if (t[k] is T.L or T.R) strong = t[k];
            else if (t[k] == T.EN && strong == T.L) t[k] = T.L;
        }
        // N1–N2: neutrals between two of a direction take it (numbers count as right-to-left), else the paragraph's
        for (var k = 0; k < m;)
        {
            if (t[k] is not (T.B or T.S or T.WS or T.ON)) { k++; continue; }
            var r = k;
            while (r < m && t[r] is T.B or T.S or T.WS or T.ON) r++;
            var before = k == 0 ? e : t[k - 1] == T.L ? T.L : T.R;
            var after = r == m ? e : t[r] == T.L ? T.L : T.R;
            var dir = before == after ? before : e;
            for (var j = k; j < r; j++) t[j] = dir;
            k = r;
        }
        // I1–I2
        var levels = new byte[n];
        for (var k = 0; k < m; k++)
        {
            var level = p;
            if (p % 2 == 0) level += t[k] == T.R ? 1 : t[k] is T.AN or T.EN ? 2 : 0;
            else level += t[k] is T.L or T.EN or T.AN ? 1 : 0;
            levels[index[k]] = (byte)level;
        }
        // ignored characters: the level of the one before
        byte last = (byte)p;
        for (var i = 0; i < n; i++)
        {
            if (types[i] == T.BN) levels[i] = last;
            else last = levels[i];
        }
        return levels;
    }

    /// <summary>
    /// The runs of one line [<paramref name="start"/>, <paramref name="end"/>) of a paragraph in visual order, left to right: each a
    /// range of the paragraph at one level (odd: right-to-left). L1 first puts separators and the white space before them or at
    /// the line's end at the paragraph's level; L2 then reverses runs from the highest level down to the lowest odd one.
    /// </summary>
    public static List<(int Start, int Length, int Level)> VisualRuns(T[] types, byte[] levels, int start, int end, int p)
    {
        var line = new byte[end - start];
        Array.Copy(levels, start, line, 0, line.Length);
        var trailing = true;
        for (var i = end - 1; i >= start; i--)
        {
            var type = types[i];
            if (type is T.S or T.B) { line[i - start] = (byte)p; trailing = true; }
            else if (trailing && type is T.WS or T.BN) line[i - start] = (byte)p;
            else trailing = false;
        }
        var runs = new List<(int Start, int Length, int Level)>();
        for (var i = 0; i < line.Length;)
        {
            var j = i;
            while (j < line.Length && line[j] == line[i]) j++;
            runs.Add((start + i, j - i, line[i]));
            i = j;
        }
        if (runs.Count == 0) return runs;
        var highest = runs.Max(r => r.Level);
        var lowest = runs.Min(r => r.Level);
        var lowestOdd = lowest % 2 == 1 ? lowest : lowest + 1;
        for (var level = highest; level >= lowestOdd; level--)
        {
            for (var i = 0; i < runs.Count;)
            {
                if (runs[i].Level < level) { i++; continue; }
                var j = i;
                while (j < runs.Count && runs[j].Level >= level) j++;
                runs.Reverse(i, j - i);
                i = j;
            }
        }
        return runs;
    }
}
