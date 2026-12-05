using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Raval.Core.Http;

namespace Raval.Core.Security;

/// <summary>
/// The first worksheet of an uploaded .xlsx (or .xlsm) as cell values, read within bounds and without loading the
/// workbook. Only the parts that hold values are read, as XML streams: the package and workbook relationships, the
/// workbook (which sheet comes first, and its date system), the number formats (which numbers are dates or times), the
/// sheet's cells and the shared strings they use. Nothing else a file may declare — hyperlinks, array or shared
/// formulas, merged cells, validation, conditional formats, tables, drawings — is looked at, let alone expanded over
/// the ranges it names, so a few kilobytes cannot cost minutes of CPU or gigabytes of memory, as loading the workbook
/// with an object model (ClosedXML) did. Formulas are never calculated: a formula cell gives the value Excel saved with it.
/// Bounds: the unpacked size the package declares and each part's characters, 32,767 characters per cell (Excel's own
/// limit), the header's width, the data rows (reading stops at the row past the limit) and the characters of text the
/// kept cells hold together.
/// </summary>
public static class XlsxSheetReader
{
    /// <summary>What a cell holds. Dates and times are numbers that their format shows as such (Excel's serial value).</summary>
    public enum Kind { Text, Number, Boolean, DateTime, TimeSpan, Error }

    /// <summary>
    /// A non-blank cell: text (and an error's text, such as «#N/A») in <see cref="Text"/>; numbers, dates, times (in days)
    /// and yes/no (1/0) in <see cref="Number"/>. Dates and times are within .NET's range (checked when read).
    /// </summary>
    public readonly record struct Cell(Kind Kind, string? Text, double Number)
    {
        public bool Boolean => Number != 0;
        /// <summary>A date's value, to the millisecond (as Excel keeps it).</summary>
        public DateTime DateTime => System.DateTime.FromOADate(Number);
        /// <summary>A time's (or duration's) value, to the millisecond.</summary>
        public TimeSpan TimeSpan => System.TimeSpan.FromMilliseconds(Math.Round(Number * 86_400_000));
    }

    public sealed record Options
    {
        /// <summary>Data rows to keep: reading stops at the row past it, which is kept so that the caller can refuse the file.</summary>
        public required int MaxRows { get; init; }
        /// <summary>Header columns: the header's last non-blank cell may be at most this far (checked before the rows are read).</summary>
        public required int MaxColumns { get; init; }
        /// <summary>The parts' unpacked size together as the package declares it, and the characters of any one part.</summary>
        public required long MaxUnpackedBytes { get; init; }
        /// <summary>Characters of text the kept cells hold together (a shared string counts each time a kept cell shows it).</summary>
        public required long MaxTextChars { get; init; }
        /// <summary>The caller's own "too many columns" error.</summary>
        public required Func<Exception> TooManyColumns { get; init; }
    }

    /// <summary>
    /// The header row (the first with a non-blank cell: its cells by column up to its last non-blank one, null for blank
    /// ones; null when the sheet holds no values) and the non-blank rows after it: the sheet's row number and the non-blank
    /// cells up to the header's width, by column (1-based).
    /// </summary>
    public sealed record Sheet(Cell?[]? Headers, List<(int Row, (int Column, Cell Cell)[] Cells)> Rows);

    /// <summary>Excel's own limit on a cell's characters: anything longer was not written by Excel.</summary>
    public const int MaxCellChars = 32_767;
    /// <summary>Characters of the small parts (relationships, workbook, styles).</summary>
    private const long MaxSmallPartChars = 16L * 1024 * 1024;
    private const int MaxSheetColumns = 16_384;

    public static ApiException Unreadable() => ApiException.BadRequest("فایل اکسل خوانده نشد.");
    public static ApiException TooLarge() => ApiException.BadRequest("فایل اکسل برای ورود بیش از حد بزرگ است.");

    /// <summary>Reads the first worksheet of <paramref name="file"/> (seekable; read from its current position).</summary>
    public static Sheet Read(Stream file, Options o, CancellationToken ct = default)
    {
        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            long unpacked = 0;
            var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in zip.Entries)
            {
                if ((unpacked += e.Length) > o.MaxUnpackedBytes) throw TooLarge();
                parts.TryAdd(e.FullName.Replace('\\', '/').TrimStart('/'), e);
            }
            var reader = new Reader(parts, o, ct);
            return reader.Read();
        }
        catch (Exception e) when (e is InvalidDataException or XmlException or IOException or InvalidOperationException or NotSupportedException
                                       or FormatException or OverflowException or ArgumentException)
        {
            throw Unreadable();
        }
    }

    private sealed class Reader(Dictionary<string, ZipArchiveEntry> parts, Options o, CancellationToken ct)
    {
        private readonly char[] _buf = new char[4096];
        private long _text;
        private bool _date1904;

        private ZipArchiveEntry Part(string path) => parts.GetValueOrDefault(path) ?? throw Unreadable();

        private XmlReader Xml(ZipArchiveEntry part, long maxChars) => XmlReader.Create(part.Open(), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxChars,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CloseInput = true,
        });

        private void CountText(long chars)
        {
            if ((_text += chars) > o.MaxTextChars) throw TooLarge();
        }

        public Sheet Read()
        {
            var workbook = Relationships("_rels/.rels", "").FirstOrDefault(r => r.Type.EndsWith("/officeDocument", StringComparison.Ordinal)).Target
                           ?? "xl/workbook.xml";
            var firstSheet = FirstSheet(workbook);
            var rels = Relationships(RelsOf(workbook), Folder(workbook));
            var sheetPath = rels.FirstOrDefault(r => r.Id == firstSheet).Target ?? throw Unreadable();
            var sharedPath = rels.FirstOrDefault(r => r.Type.EndsWith("/sharedStrings", StringComparison.Ordinal)).Target;
            var stylesPath = rels.FirstOrDefault(r => r.Type.EndsWith("/styles", StringComparison.Ordinal)).Target;
            var shared = sharedPath is not null && parts.TryGetValue(sharedPath, out var sst) ? sst : null;
            var kinds = stylesPath is not null && parts.TryGetValue(stylesPath, out var styles) ? StyleKinds(styles) : [];
            var blank = shared is null ? [] : SharedBlanks(shared);
            return Cells(Part(sheetPath), kinds, blank, shared);
        }

        // -------------------------------------------------------------------------------------------- package
        private readonly record struct Rel(string Id, string Type, string? Target);

        private static string Folder(string part) => part.Contains('/') ? part[..(part.LastIndexOf('/') + 1)] : "";

        private static string RelsOf(string part) => Folder(part) + "_rels/" + part[(part.LastIndexOf('/') + 1)..] + ".rels";

        /// <summary>A relationship's target as a part name: absolute ("/xl/…") or relative to <paramref name="folder"/>, with "../" resolved.</summary>
        private static string? Resolve(string folder, string? target)
        {
            if (string.IsNullOrWhiteSpace(target) || target.Contains("://", StringComparison.Ordinal)) return null;
            var path = target.StartsWith('/') ? target[1..] : folder + target;
            var stack = new List<string>();
            foreach (var seg in path.Split('/'))
            {
                if (seg is "" or ".") continue;
                if (seg == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
                else stack.Add(Uri.UnescapeDataString(seg));
            }
            return string.Join('/', stack);
        }

        private List<Rel> Relationships(string rels, string folder)
        {
            var list = new List<Rel>();
            if (!parts.TryGetValue(rels, out var part)) return list;
            using var xr = Xml(part, MaxSmallPartChars);
            while (xr.Read())
                if (xr.NodeType == XmlNodeType.Element && xr.LocalName == "Relationship" && xr.GetAttribute("Id") is { } id)
                    list.Add(new Rel(id, xr.GetAttribute("Type") ?? "",
                        string.Equals(xr.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase) ? null : Resolve(folder, xr.GetAttribute("Target"))));
            return list;
        }

        /// <summary>The relationship id of the workbook's first sheet (and whether its dates count from 1904).</summary>
        private string FirstSheet(string workbook)
        {
            using var xr = Xml(Part(workbook), MaxSmallPartChars);
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element) continue;
                if (xr.LocalName == "workbookPr")
                    _date1904 = xr.GetAttribute("date1904") is "1" or "true";
                else if (xr.LocalName == "sheet")
                {
                    for (var i = 0; i < xr.AttributeCount; i++)
                    {
                        xr.MoveToAttribute(i);
                        if (xr.LocalName == "id" && xr.NamespaceURI.Length > 0) return xr.Value;
                    }
                    throw Unreadable();
                }
            }
            throw Unreadable();
        }

        // -------------------------------------------------------------------------------------------- number formats
        /// <summary>What a number is shown as, for each cell format (cellXfs) of the styles part.</summary>
        private List<Kind> StyleKinds(ZipArchiveEntry part)
        {
            var codes = new Dictionary<int, string>();
            var xfs = new List<int>();
            using var xr = Xml(part, MaxSmallPartChars);
            int inNumFmts = -1, inCellXfs = -1; // the stylesheet's own lists (conditional formats keep number formats of their own)
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.EndElement)
                {
                    if (xr.Depth == inNumFmts) inNumFmts = -1;
                    else if (xr.Depth == inCellXfs) inCellXfs = -1;
                    continue;
                }
                if (xr.NodeType != XmlNodeType.Element) continue;
                if (xr.LocalName == "numFmts" && !xr.IsEmptyElement && inNumFmts < 0 && inCellXfs < 0) inNumFmts = xr.Depth;
                else if (xr.LocalName == "cellXfs" && !xr.IsEmptyElement && inNumFmts < 0 && inCellXfs < 0) inCellXfs = xr.Depth;
                else if (xr.LocalName == "numFmt" && inNumFmts >= 0 && xr.Depth == inNumFmts + 1
                         && int.TryParse(xr.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    codes[id] = xr.GetAttribute("formatCode") ?? "";
                else if (xr.LocalName == "xf" && inCellXfs >= 0 && xr.Depth == inCellXfs + 1)
                    xfs.Add(int.TryParse(xr.GetAttribute("numFmtId"), NumberStyles.None, CultureInfo.InvariantCulture, out var f) ? f : 0);
            }
            return [.. xfs.Select(f => NumberKind(f, codes.GetValueOrDefault(f)))];
        }

        /// <summary>
        /// Dates and times by their number format: the built-in date formats (14–17, 22 and the East Asian 27–36, 50–58),
        /// the built-in time formats (18–21, 45–47), and a format of the file's own whose first section (without quoted
        /// text, escaped characters, colours and locales) shows a year, day or month — a date — or only hours, minutes or
        /// seconds, elapsed ones too — a time.
        /// </summary>
        internal static Kind NumberKind(int id, string? code)
        {
            if (string.IsNullOrEmpty(code))
                return id switch
                {
                    >= 14 and <= 17 or 22 or >= 27 and <= 36 or >= 50 and <= 58 => Kind.DateTime,
                    >= 18 and <= 21 or >= 45 and <= 47 => Kind.TimeSpan,
                    _ => Kind.Number,
                };
            var s = new StringBuilder();
            var elapsed = false;
            for (var i = 0; i < code.Length && s.Length < 256; i++)
            {
                var c = code[i];
                if (c == ';') break;
                if (c == '"') { var end = code.IndexOf('"', i + 1); if (end < 0) break; i = end; continue; }
                if (c is '\\' or '_' or '*') { i++; continue; }
                if (c == '[')
                {
                    var end = code.IndexOf(']', i + 1);
                    if (end < 0) break;
                    var inner = code[(i + 1)..end].ToLowerInvariant();
                    if (inner.Length > 0 && inner.All(x => x is 'h' or 'm' or 's')) elapsed = true;
                    i = end;
                    continue;
                }
                s.Append(char.ToLowerInvariant(c));
            }
            var t = s.Replace("general", "").ToString();
            if (t.Contains('y') || t.Contains('d')) return Kind.DateTime;
            if (elapsed || t.Contains('h') || t.Contains('s') || t.Contains("am/pm", StringComparison.Ordinal) || t.Contains("a/p", StringComparison.Ordinal))
                return Kind.TimeSpan;
            return t.Contains('m') ? Kind.DateTime : Kind.Number; // a month on its own ("mmm yyyy" has a year anyway)
        }

        // -------------------------------------------------------------------------------------------- shared strings
        /// <summary>Which shared strings hold nothing but spaces (they are not kept here: the sheet says which it needs).</summary>
        private List<bool> SharedBlanks(ZipArchiveEntry part)
        {
            var blank = new List<bool>();
            using var xr = Xml(part, o.MaxUnpackedBytes);
            var n = 0;
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element || xr.LocalName != "si") continue;
                if (++n % 4096 == 0) ct.ThrowIfCancellationRequested();
                var empty = true;
                StringItem(xr, null, ref empty);
                blank.Add(empty);
            }
            return blank;
        }

        /// <summary>The shared strings the kept cells use (and count each use against the text limit).</summary>
        private Dictionary<int, string> SharedStrings(ZipArchiveEntry part, Dictionary<int, int> uses)
        {
            var strings = new Dictionary<int, string>();
            using var xr = Xml(part, o.MaxUnpackedBytes);
            var index = -1;
            while (xr.Read())
            {
                if (xr.NodeType != XmlNodeType.Element || xr.LocalName != "si") continue;
                index++;
                if (index % 4096 == 0) ct.ThrowIfCancellationRequested();
                var used = uses.TryGetValue(index, out var count);
                var sb = used ? new StringBuilder() : null;
                var empty = true;
                StringItem(xr, sb, ref empty); // read to the item's end either way
                if (sb is null) continue;
                CountText((long)sb.Length * count);
                strings[index] = sb.ToString();
            }
            return strings;
        }

        /// <summary>
        /// The text of a string item (<c>&lt;si&gt;</c> or an inline <c>&lt;is&gt;</c>): its <c>&lt;t&gt;</c> runs, phonetic
        /// runs left out, at most <see cref="MaxCellChars"/> characters, appended to <paramref name="sb"/> (when given);
        /// <paramref name="empty"/> stays true while only spaces were seen. The reader ends on the item's end.
        /// </summary>
        private void StringItem(XmlReader xr, StringBuilder? sb, ref bool empty)
        {
            if (xr.IsEmptyElement) return;
            int depth = xr.Depth, skip = -1, t = -1;
            long length = 0;
            while (xr.Read())
            {
                switch (xr.NodeType)
                {
                    case XmlNodeType.EndElement when xr.Depth == depth:
                        return;
                    case XmlNodeType.EndElement:
                        if (xr.Depth == skip) skip = -1;
                        else if (xr.Depth == t) t = -1;
                        break;
                    case XmlNodeType.Element when skip < 0 && !xr.IsEmptyElement:
                        if (xr.LocalName is "rPh" or "phoneticPr") skip = xr.Depth;
                        else if (xr.LocalName == "t") t = xr.Depth;
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace when t >= 0 && skip < 0:
                        int read;
                        while ((read = xr.ReadValueChunk(_buf, 0, _buf.Length)) > 0)
                        {
                            if ((length += read) > MaxCellChars) throw TooLarge();
                            if (empty) for (var i = 0; i < read && empty; i++) empty = char.IsWhiteSpace(_buf[i]);
                            sb?.Append(_buf, 0, read);
                        }
                        break;
                }
            }
        }

        /// <summary>The text inside the element the reader is on (a cell's <c>&lt;v&gt;</c>), at most <paramref name="cap"/> characters.</summary>
        private string ElementText(XmlReader xr, int cap)
        {
            if (xr.IsEmptyElement) return "";
            var depth = xr.Depth;
            var sb = new StringBuilder();
            while (xr.Read())
            {
                if (xr.NodeType == XmlNodeType.EndElement && xr.Depth == depth) break;
                if (xr.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    int read;
                    while ((read = xr.ReadValueChunk(_buf, 0, _buf.Length)) > 0)
                    {
                        if (sb.Length + read > cap) throw TooLarge();
                        sb.Append(_buf, 0, read);
                    }
                }
            }
            return sb.ToString();
        }

        // -------------------------------------------------------------------------------------------- cells
        /// <summary>A cell as read from the sheet: its value, or the shared string it shows (<see cref="Shared"/> ≥ 0).</summary>
        private readonly record struct Raw(Kind Kind, string? Text, double Number, int Shared);

        /// <summary>"AB12" → 28; 0 when the reference has no valid column.</summary>
        private static int ColumnOf(string? reference)
        {
            if (reference is null) return 0;
            var col = 0;
            var i = 0;
            for (; i < reference.Length && char.IsAsciiLetter(reference[i]); i++)
            {
                if (i >= 3) return 0;
                col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
            }
            return i == 0 || col > MaxSheetColumns ? 0 : col;
        }

        private static int? IntOf(string? s) =>
            int.TryParse(s?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

        /// <summary>A cell's value from its type (<c>t</c>), its format and its <c>&lt;v&gt;</c>; null when blank.</summary>
        private Raw? Value(string? type, Kind numberKind, string? v, string? inline, List<bool> blank)
        {
            switch (type)
            {
                case "s":
                    return IntOf(v) is { } index && index < blank.Count && !blank[index] ? new Raw(Kind.Text, null, 0, index) : null;
                case "inlineStr":
                    return string.IsNullOrWhiteSpace(inline) ? null : new Raw(Kind.Text, inline, 0, -1);
                case "str":
                    return string.IsNullOrWhiteSpace(v) ? null : new Raw(Kind.Text, v, 0, -1);
                case "e":
                    return string.IsNullOrWhiteSpace(v) ? null : new Raw(Kind.Error, v.Trim(), 0, -1);
                case "b":
                    return v is null ? null : new Raw(Kind.Boolean, null, v.Trim() is "1" or "true" ? 1 : 0, -1);
                case "d":
                    return DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
                        ? new Raw(Kind.DateTime, null, date.ToOADate(), -1) : null;
            }
            if (string.IsNullOrWhiteSpace(v)) return null;
            if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
                return new Raw(Kind.Text, v.Trim(), 0, -1);
            switch (numberKind)
            {
                case Kind.DateTime:
                    var serial = _date1904 ? d + 1462 : d;
                    return serial is > -657435.0 and < 2958466.0 ? new Raw(Kind.DateTime, null, serial, -1) : new Raw(Kind.Number, null, d, -1);
                case Kind.TimeSpan:
                    return Math.Abs(d) < TimeSpan.MaxValue.TotalDays ? new Raw(Kind.TimeSpan, null, d, -1) : new Raw(Kind.Number, null, d, -1);
                default:
                    return new Raw(Kind.Number, null, d, -1);
            }
        }

        private Sheet Cells(ZipArchiveEntry sheet, List<Kind> kinds, List<bool> blank, ZipArchiveEntry? shared)
        {
            Raw?[]? headers = null;
            var rows = new List<(int Row, List<(int Column, Raw Cell)> Cells)>();
            var uses = new Dictionary<int, int>();
            var current = new List<(int Column, Raw Cell)>();
            using (var xr = Xml(sheet, o.MaxUnpackedBytes))
            {
                // the cells are in <sheetData>: rows, then cells
                while (xr.Read() && !(xr.NodeType == XmlNodeType.Element && xr.LocalName == "sheetData")) { }
                if (xr.EOF || xr.IsEmptyElement) return new Sheet(null, []);
                var dataDepth = xr.Depth;
                var rowNumber = 0;
                var seen = 0;
                while (xr.Read() && !(xr.NodeType == XmlNodeType.EndElement && xr.Depth == dataDepth))
                {
                    if (xr.NodeType != XmlNodeType.Element || xr.LocalName != "row" || xr.Depth != dataDepth + 1) continue;
                    rowNumber = IntOf(xr.GetAttribute("r")) ?? rowNumber + 1;
                    if (++seen % 1024 == 0) ct.ThrowIfCancellationRequested();
                    current.Clear();
                    if (!xr.IsEmptyElement) ReadRow(xr, kinds, blank, current, headers?.Length ?? int.MaxValue);
                    if (current.Count == 0) continue;
                    if (headers is null)
                    {
                        // the header: its last non-blank cell sets the width (a cell far out would make every row that wide)
                        var last = current.Max(c => c.Column);
                        if (last > o.MaxColumns) throw o.TooManyColumns();
                        headers = new Raw?[last];
                        foreach (var (col, cell) in current) headers[col - 1] = cell;
                        continue;
                    }
                    rows.Add((rowNumber, [.. current]));
                    if (rows.Count > o.MaxRows) break;
                }
            }
            if (headers is null) return new Sheet(null, []);
            // the shared strings the kept cells show (each use counts against the text limit)
            foreach (var cell in headers.Where(h => h is not null).Select(h => h!.Value).Concat(rows.SelectMany(r => r.Cells).Select(c => c.Cell)))
                if (cell.Shared >= 0) uses[cell.Shared] = uses.GetValueOrDefault(cell.Shared) + 1;
            var strings = uses.Count > 0 && shared is not null ? SharedStrings(shared, uses) : [];
            Cell Final(Raw r) => new(r.Kind, r.Shared >= 0 ? strings.GetValueOrDefault(r.Shared) : r.Text, r.Number);
            return new Sheet([.. headers.Select(h => h is { } x ? Final(x) : (Cell?)null)],
                [.. rows.Select(r => (r.Row, r.Cells.Select(c => (c.Column, Final(c.Cell))).ToArray()))]);
        }

        /// <summary>The non-blank cells of the row the reader is on, up to <paramref name="width"/> columns; the reader ends on the row's end.</summary>
        private void ReadRow(XmlReader xr, List<Kind> kinds, List<bool> blank, List<(int Column, Raw Cell)> cells, int width)
        {
            var rowDepth = xr.Depth;
            var column = 0;
            while (xr.Read() && !(xr.NodeType == XmlNodeType.EndElement && xr.Depth == rowDepth))
            {
                if (xr.NodeType != XmlNodeType.Element || xr.LocalName != "c" || xr.Depth != rowDepth + 1) continue;
                var reference = xr.GetAttribute("r");
                column = reference is null ? column + 1 : ColumnOf(reference);
                var type = xr.GetAttribute("t");
                var style = IntOf(xr.GetAttribute("s")) ?? 0;
                if (xr.IsEmptyElement || column is 0) continue; // its children, if any, are passed over by depth
                string? v = null, inline = null;
                var cellDepth = xr.Depth;
                while (xr.Read() && !(xr.NodeType == XmlNodeType.EndElement && xr.Depth == cellDepth))
                {
                    if (xr.NodeType != XmlNodeType.Element || xr.Depth != cellDepth + 1) continue;
                    if (xr.LocalName == "v") v = ElementText(xr, type is "str" or "e" ? MaxCellChars : 256);
                    else if (xr.LocalName == "is" && type == "inlineStr")
                    {
                        var sb = new StringBuilder();
                        var empty = true;
                        StringItem(xr, sb, ref empty);
                        inline = sb.ToString();
                    }
                    // a formula and anything else: never looked into
                }
                if (column > width) continue; // past the header: never kept
                var kind = style >= 0 && style < kinds.Count ? kinds[style] : Kind.Number;
                if (Value(type, kind, v, inline, blank) is not { } value) continue;
                if (value.Shared < 0) CountText(value.Text?.Length ?? 0);
                cells.Add((column, value));
            }
        }
    }
}
