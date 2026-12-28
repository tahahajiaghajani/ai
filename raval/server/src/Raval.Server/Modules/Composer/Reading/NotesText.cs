using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Descriptions jotted down as notes — a table («مرحله | مسئول | مهلت»), a flow («ثبت درخواست → تأیید مدیر → …»), bullets that name
/// the work, who and what («قیمت‌گذاری - آقای محمدی - قیمت پایه») — written out in the titled stages the reading knows
/// («مرحله ۲: …»، «مسئول: …»، «فیلدها: …»). Only the layout changes, never a word; a text that is not of this kind stays as it is.
/// </summary>
internal static partial class NotesText
{
    [GeneratedRegex(@"\s*(?:→|⟶|⇒|➔|➜|-+>|=+>|»»)\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Arrow();
    [GeneratedRegex(@"^\s*(?:[-–•*▪●◦·](?!-*>)|\(?[0-9۰-۹]{1,2}[.)\-–]?(?=\s))\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bullet();
    [GeneratedRegex(@"\s+[-–—]\s+|\s*[:：]\s*|\s*؛\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Parts();
    [GeneratedRegex(@"\((?<i>[^()]*)\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Parens();
    [GeneratedRegex(@"^\s*#{1,5}\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Heading();
    /// <summary>«3.1) …», «۲-۱. …»: a part of a stage.</summary>
    [GeneratedRegex(@"^\s*\(?(?<a>[0-9۰-۹]{1,2})\s*[.\-–]\s*(?<b>[0-9۰-۹]{1,2})\s*[.)\-–]?\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex PartNumber();
    [GeneratedRegex(@"\[(?<i>[^\[\]\n]*)\]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Brackets();
    /// <summary>«گرفتن قیمت (مسئول تدارکات): …»، «گرفتن قیمت (مسئول تدارکات)».</summary>
    [GeneratedRegex(@"^(?<w>[^:：()؛.]{2,50}?)\s*\((?<a>[^()]{2,45})\)\s*(?:[:：،,؛.]\s*(?<r>.*))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WorkOf();
    /// <summary>«بازگشایی: بازرس. …»: the work, then who.</summary>
    [GeneratedRegex(@"^(?<w>[^:：()؛.،]{2,45}?)\s*[:：]\s*(?<a>[^:：()؛.،,]{2,60})(?:[.،,؛]\s*(?<r>.*))?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WorkThen();
    /// <summary>«خروجی: …»، «ثبت شود: …»، «ورودی: …»: what is entered.</summary>
    [GeneratedRegex(@"^\s*(?:خروجی|خروجی‌ها|ورودی|ورودی‌ها|ثبت شود|ثبت شوند|ثبت می‌شود|فرم(?:\s+\p{L}+)?|فیلدها|فیلد|اطلاعات(?:\s+لازم)?|داده‌ها|چه ثبت شود)\s*[:：]\s*(?<r>.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Entered();
    /// <summary>«رد کرد = برگردد دست …».</summary>
    [GeneratedRegex(@"^(?<a>[^=<>]{2,40}?)\s+=\s+(?<b>[^=<>]{3,}?)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Then();
    /// <summary>«مهلت هر دو حالت: ۴ ساعت کاری»: of the last so many.</summary>
    [GeneratedRegex(@"^\s*مهلت\s+(?:هر\s+)?(?<n>دو|سه|هردو)\s*(?:حالت|مورد|کار|مرحله|تا)?\s*[:：]?\s*(?<d>.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex DueOfThose();

    /// <summary>«فرم تحویل کارت: …»، «برگهٔ ۲ - شناسایی: …»: a line for each form, said in sentences.</summary>
    [GeneratedRegex(@"^\s*(?:[-–•*▪●◦·]\s*|\(?[0-9۰-۹]{1,2}[.)\-–]\s*)?(?:فرم|برگه|برگهٔ|برگه‌ی|کاربرگ)\s+(?!جداگانه|مجزا|مرحله|مرحلهٔ|درخواست\s*[:：]\s*$)(?<t>[^:：.،()\n]{3,45})[:：]\s*(?<r>\S.{12,})$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FormLine();

    private static readonly Dictionary<string, HashSet<string>> Columns = new()
    {
        ["row"] = Lexicon.Set("ردیف شماره"),
        ["work"] = Lexicon.Set("مرحله کار فعالیت گام اقدام عنوان"),
        ["actor"] = Lexicon.Set("مسوول انجام‌دهنده نقش مجری اقدام‌کننده سمت توسط"),
        ["due"] = Lexicon.Set("مهلت زمان مدت موعد"),
        ["fields"] = Lexicon.Set("فرم فیلد فیلدها اطلاعات ورودی خروجی ثبت"),
        ["when"] = Lexicon.Set("شرط"),
    };

    /// <summary>The kind of a column by its title: its first word, else any word of it («چه چیزی ثبت شود»).</summary>
    private static string? Column(string title)
    {
        var words = ComposerText.Words(title);
        if (words.Length is 0 or > 5) return null;
        return Columns.FirstOrDefault(k => k.Value.Contains(words[0])).Key ?? (words.Length < 2 ? null : Columns.FirstOrDefault(k => words.Any(k.Value.Contains)).Key);
    }

    private sealed class Item
    {
        public string Work = "";
        public string? Actor;
        public string? Due;
        public string? When;
        public List<string> Fields = [];
        /// <summary>Whole sentences said about it, for the reading as they are.</summary>
        public List<string> Said = [];
        /// <summary>The words it was read from.</summary>
        public string Raw = "";
        /// <summary>It stands under a heading of its own («## بازدید»): what its lines say is about it.</summary>
        public bool Section;
        /// <summary>What is entered has a form of its own, by this name.</summary>
        public string? OwnForm;
        /// <summary>The number of a part («3-1») of the stage before it.</summary>
        public string? Part;
        /// <summary>Its number in a table.</summary>
        public string? Row;
    }

    /// <summary>«مهمان که رفت»، «نظر هر دو که آمد»: only when.</summary>
    private static bool Moment(string s) => ComposerText.Words(s).Select(Lexicon.Read).ToList() is { Count: >= 2 and <= 7 } w && w.IndexOf("که") > 0 && !w.Any(Lexicon.Inform.Contains) && w[^1] is "رفت" or "امد" or "شد" or "رسید" or "کرد" or "داد" or "گرفت" or "گذشت" or "اومد" or "کردند" or "دادند" or "شدند";

    private static bool Over(string s) => ComposerText.Norm(s) is "تمام" or "پایان" or "تمام شد" or "تمومه" or "تموم" or "پایان کار" or "پایان فرایند" or "خاتمه";

    [GeneratedRegex(@"^(?<a>.{3,60}?)\s*[؟?]\s*(?<b>\S.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asked();
    /// <summary>«فایل پیدا شد؟ بله/خیر»، «… سالم است یا نه (بله/خیر)»: a yes/no.</summary>
    [GeneratedRegex(@"\s*[؟?]\s*\(?\s*(?:بله|بلی|آره)\s*(?:/|یا|،|-)\s*(?:خیر|نه)(?!\p{L})\s*\)?|(?<=یا\s+(?:نه|خیر))\s*\(\s*(?:بله|بلی)\s*(?:/|یا|،|-)\s*(?:خیر|نه)\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex YesNo();
    /// <summary>«پیدا نشد: به کاربر خبر بده + پایان»: only then.</summary>
    [GeneratedRegex(@"^(?<a>[^:：|+،؛()]{3,40}?)\s*[:：]\s*(?<b>\S.*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnlyThen();

    /// <summary>The text in stages, or null when it is not written as notes.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        // «فصل [تابستانی - زمستانی]»: choices
        var plain = Brackets().Replace(YesNo().Replace(text.Replace("\r", ""), m => m.Value.TrimStart()[0] is '؟' or '?' ? " یا نه " : ""), m => "(" + Patterns.Replace(m.Groups["i"].Value, @"\s+[-–/|]\s+", "، ") + ")");
        List<string> written = [.. plain.Split('\n').Select(l => l.TrimEnd())];
        var lines = Pointed(written);
        var pointed = !ReferenceEquals(lines, written);
        var reader = new Reader(names, plain);
        var rows = lines.Count(l => l.Contains('|') && l.Split('|').Length >= 3);
        var flows = lines.Count(l => Arrow().IsMatch(l));
        var dashed = lines.Count(l => Bullet().IsMatch(l) && Patterns.IsMatch(Bullet().Replace(l, "", 1), @"\s[-–]\s"));
        var headed = lines.Count(l => Heading().IsMatch(l));
        var forms = lines.Count(l => FormLine().IsMatch(l));
        if (forms >= 2) lines = [.. lines.SelectMany((l, k) => FormLine().Match(l) is { Success: true } m ? new[] { $"مرحله {lines.Take(k + 1).Count(x => FormLine().IsMatch(x))}: {m.Groups["t"].Value.Trim()}", m.Groups["r"].Value.Trim() } : [l])];
        if (forms >= 2 && rows < 2 && flows == 0 && dashed < 2 && headed < 2) return string.Join('\n', lines);
        // «۱- کارمند: شرح کالا، تعداد», «۲- مدیر مستقیم: تأیید»: someone and what they do, without a verb
        bool Theirs(string l) => Whose().Match(l) is { Success: true } m && !Roles.Contains(ComposerText.Norm(m.Groups["a"].Value)) && reader.IsActor(m.Groups["a"].Value.Trim());
        if (!pointed && lines.Count(l => Theirs(l) && !Reader.Said(Whose().Match(l).Groups["r"].Value)) >= 2)
        {
            pointed = true;
            var n = 0;
            if (!lines.Any(l => Numbered().IsMatch(l))) lines = [.. lines.Select(l => Theirs(l) ? $"{++n}. {l.Trim()}" : l)];
        }
        if (!pointed && rows < 2 && flows == 0 && dashed < 2 && headed < 2 && lines.Count(reader.Short) < 2) return null;
        return reader.Write(lines);
    }

    [GeneratedRegex(@"^\s*\(?[0-9۰-۹]{1,2}\s*[.)\-–]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Numbered();
    /// <summary>«مسئول: …» names the line, nobody.</summary>
    private static readonly HashSet<string> Roles = Lexicon.Set("مسوول مجری متولی عامل اقدامکننده انجامدهنده اقدام کننده شروع");
    [GeneratedRegex(@"^\s*(?:\(?[0-9۰-۹]{1,2}\s*[.)\-–]\s*)?(?<a>[^:：|]{2,40})[:：]\s*(?<r>\S.*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whose();
    [GeneratedRegex(@"(?<w>(?:مرحله|مرحلهٔ|مرحله‌ی|مرحلهی|گام|بند|ردیف)\s+)(?<n>[0-9۰-۹]{1,2})(?![0-9۰-۹])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex StageNumber();

    /// <summary>«1) مدیر مستقیمش => تأیید ؛ رد => برمی‌گرده …»: an arrow in every numbered line says what is done there, not what comes next.</summary>
    private static List<string> Pointed(List<string> lines)
    {
        var pointed = lines.Where(l => Numbered().IsMatch(l) && Arrow().IsMatch(l)).ToList();
        if (pointed.Count < 3 || pointed.Any(l => Arrow().Count(l.Split('؛', ';')[0]) > 1)) return lines;
        return [.. lines.Select(l => !pointed.Contains(l) ? l : string.Join("؛ ", l.Split('؛', ';').Select((part, k) => Arrow().Replace(part.Trim(), k == 0 ? ": " : " = ", 1))))];
    }

    private sealed class Reader(IReadOnlyList<(string Kind, string Name)> names, string whole)
    {
        /// <summary>What was made, in order: a line as it is, or a piece of work.</summary>
        private readonly List<object> _made = [];
        private int _n;
        private List<string?>? _columns;
        private string? _heading;
        private string? _block;
        private int _blockIndent = -1;
        private Item? _section;
        /// <summary>A sentence that goes on in the list under it («معاون شعبه فرم را پر می‌کند:»).</summary>
        private (string Said, List<string> Items)? _list;
        private int _stage;

        /// <summary>The choices the text gives in parentheses, each with its label («نوع قفل (الکترونیکی، مکانیکی)»).</summary>
        private readonly List<(string Label, string Option)> _options = [.. Patterns.Matches(whole, @"(?<p>[،,:：→/+]\s*)?(?<l>[\p{L}\u200c ]{2,40})\((?<o>[^()\n]{3,120})\)")
            .SelectMany(m => m.Groups["o"].Value.Split(['،', ',', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: >= 2 } o && (Lexicon.IsData([.. ComposerText.Words(m.Groups["l"].Value).Select(Lexicon.Read)]) || m.Groups["p"].Success && ComposerText.Words(m.Groups["l"].Value).Length <= 3 && o.All(x => ComposerText.Words(x).Length <= 3))
                ? o.Select(x => (m.Groups["l"].Value.Trim(), x)) : [])];

        private void Line(string line) => _made.Add(line);

        public string Write(List<string> lines)
        {
            var headed = lines.Count(l => Heading().IsMatch(l)) >= 2;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Trim().Length == 0) { _heading = null; EndList(); continue; }
                if (headed && Heading().IsMatch(line))
                {
                    EndList();
                    EndSection();
                    var title = Heading().Replace(line, "", 1).Trim(' ', '#', ':');
                    // the first, over the others: the name of it all
                    if (_made.Count == 0 && i + 1 < lines.Count && lines.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0) is { } after && Heading().IsMatch(after)) { Line(title); continue; }
                    _section = new Item { Work = title, Section = true, Raw = title };
                    continue;
                }
                var indent = line.Length - line.TrimStart().Length;
                if (_block is not null && indent <= _blockIndent) { _block = null; _blockIndent = -1; }
                if (line.Contains('|') && line.Split('|').Length >= 3) { Row(line); continue; }
                var part = PartNumber().Match(line);
                var bullet = part.Success || Bullet().IsMatch(line);
                _number = !part.Success && Numbered().Match(line) is { Success: true } at0 && int.TryParse(ComposerText.Norm(at0.Value).Trim(' ', '(', ')', '.', '-', '–'), out var own) ? own : null;
                var body = (part.Success ? line[part.Length..] : Bullet().Replace(line, "", 1)).Trim();
                if (_section is null && ComposerText.Words(body) is { Length: > 0 and <= 5 } heads && Lexicon.Aside.Concat(Lexicon.Heading).Any(h => h.SequenceEqual(heads))) { EndList(); Line(body.TrimEnd(':', ' ')); continue; }
                if (_list is { } list) { if (bullet) { list.Items.Add(body.TrimEnd('.', '،', '؛')); continue; } EndList(); }
                if (_section is { } section) { Into(section, body, i + 1 < lines.Count && Bullet().IsMatch(lines[i + 1])); continue; }
                // «→ کارشناس IT: …»: a line of a flow
                if (Patterns.Match(body, @"^(?:→|⟶|⇒|➔|➜|-+>|=+>)\s*") is { Success: true, Length: > 0 } lead) { body = body[lead.Length..]; bullet = true; }
                // «3) این دو تا با هم جلو برود:» over «3.1) …»
                if (!part.Success && i + 1 < lines.Count && PartNumber().IsMatch(lines[i + 1])) { _made.Add(new Item { Work = body.TrimEnd(':', ' '), Raw = (++_stage).ToString(System.Globalization.CultureInfo.InvariantCulture) }); _n++; continue; }
                // «مهلت هر دو حالت: ۴ ساعت کاری»
                if (DueOfThose().Match(body) is { Success: true } those && IsDuration(those.Groups["d"].Value.Trim(' ', '.')))
                {
                    foreach (var x in _made.OfType<Item>().TakeLast(those.Groups["n"].Value == "سه" ? 3 : 2)) x.Due ??= those.Groups["d"].Value.Trim(' ', '.');
                    continue;
                }
                // «کاربر: نام فایل + مسیر فایل + دلیل» over the lines of a flow: whoever starts, and what they enter
                if (!bullet && !_made.OfType<Item>().Any() && Whose().Match(body) is { Success: true } first0 && IsActor(first0.Groups["a"].Value.Trim()) && IsFields(first0.Groups["r"].Value) && i + 1 < lines.Count && Arrow().IsMatch(lines[i + 1]))
                {
                    Emit(new Item { Actor = first0.Groups["a"].Value.Trim(), Fields = [first0.Groups["r"].Value.Trim(' ', '.')], Raw = body });
                    continue;
                }
                // «ثبت درخواست (هر همکاری که مهمان داره): نام بازدیدکننده + شرکت + تاریخ بازدید» over the lines of a flow
                if (!bullet && !_made.OfType<Item>().Any() && !Arrow().IsMatch(body) && Whose().Match(body) is { Success: true } asked0 && Patterns.Replace(asked0.Groups["a"].Value, @"\([^()]*\)", "").Trim() is var form0 && ComposerText.Words(form0) is { Length: >= 1 and <= 5 } names0
                    && names0.Any(w => w is "درخواست" or "فرم" or "تقاضا") && !Said(form0) && IsFields(asked0.Groups["r"].Value) && lines.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0) is { } flow && Arrow().IsMatch(flow))
                {
                    Emit(new Item { Work = form0, Actor = "متقاضی", Fields = [asked0.Groups["r"].Value.Trim(' ', '.')], Raw = body });
                    continue;
                }
                // «تایید مدیر اداره IT / اگه reject شد => برگرده به درخواست‌دهنده»: the work, and then a sentence
                if (Patterns.Match(body, @"\s/\s*(?=(?:اگر|اگه|در صورت)\s)") is { Success: true, Index: > 3 } slash && Arrow().IsMatch(body[slash.Index..]) && !Arrow().IsMatch(body[..slash.Index]))
                {
                    Emit(Parse(body[..slash.Index].Trim()));
                    var (if1, then1) = Arrow().Split(body[(slash.Index + slash.Length)..], 2) is [var x1, var x2] ? (x1.Trim(), x2.Trim()) : (body[(slash.Index + slash.Length)..].Trim(), "");
                    if (_made.LastOrDefault() is Item over) over.Said.Add($"{if1}، {then1.TrimEnd('.')}"); else Line($"{if1}، {then1.TrimEnd('.')}.");
                    continue;
                }
                // «پیدا نشد: به کاربر خبر بده + پایان»
                if (OnlyThen().Match(body) is { Success: true } then0 && !Arrow().IsMatch(body) && !IsActor(then0.Groups["a"].Value.Trim()) && ComposerText.Words(then0.Groups["a"].Value) is { Length: >= 2 and <= 6 } said0
                    && Lexicon.Read(said0[^1]) is "شد" or "نشد" or "بود" or "نبود" or "داشت" or "نداشت" or "کرد" or "نکرد" && (Said(then0.Groups["b"].Value) || Over(then0.Groups["b"].Value)))
                {
                    Line($"اگر {then0.Groups["a"].Value.Trim()}، {Patterns.Replace(then0.Groups["b"].Value.TrimEnd('.', ' '), @"\s*\+\s*", " و ")}.");
                    continue;
                }
                // «بالای 60 ساعت؟ مدیر دو سطح بالاتر هم تأیید کنه»
                if (Asked().Match(body) is { Success: true } asked && Condition(asked.Groups["a"].Value) is { } if0) { Line($"اگر {if0}، {asked.Groups["b"].Value.TrimEnd('.')}."); continue; }
                if (!Arrow().IsMatch(body) && WorkLine(body) is { } told) { if (part.Success && _stage > 0) told.Part = _stage + "-" + ComposerText.Norm(part.Groups["b"].Value); Emit(told); continue; }
                var parts = Arrow().Split(body).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
                // a word or two over bullets: what they are about
                if (!bullet && parts.Count == 1 && i + 1 < lines.Count && Bullet().IsMatch(lines[i + 1]) && ComposerText.Words(body).Length <= 3 && _n + _made.Count > 0) { _heading = body; continue; }
                if (!bullet && parts.Count == 1) { Line(body); continue; }
                if (parts.Count >= 3) { foreach (var p in parts.Where(p => !Over(p))) Emit(Parse(p)); continue; }
                if (parts.Count == 2) { Pair(parts[0], parts[1], indent); continue; }
                // «هر کارمندی قطعی دید: …»، a whole sentence: as it is said, one stage
                Emit(Parse(body));
            }
            EndList();
            EndSection();
            // «رد => برمی‌گرده مرحلهٔ ۳»: by the writer's numbers, where another line came before them
            if (_numbers.Any(n => n.Key != n.Value))
                foreach (var item in _made.OfType<Item>())
                    for (var s = 0; s < item.Said.Count; s++)
                        item.Said[s] = StageNumber().Replace(item.Said[s], m => _numbers.TryGetValue(int.Parse(ComposerText.Norm(m.Groups["n"].Value), System.Globalization.CultureInfo.InvariantCulture), out var now) ? m.Groups["w"].Value + now.ToString(System.Globalization.CultureInfo.InvariantCulture) : m.Value);
            return string.Join("\n", _made.SelectMany(Lines));
        }

        /// <summary>The number of the line that is read, and the stage each such number became.</summary>
        private int? _number;
        private readonly Dictionary<int, int> _numbers = [];

        /// <summary>The lines of a piece of work, as a labelled stage.</summary>
        private static IEnumerable<string> Lines(object made)
        {
            if (made is string line) { yield return line; yield break; }
            var item = (Item)made;
            yield return item.Part is { } part ? $"{part}) {item.Work}" : $"مرحله {item.Raw}: {item.Work}";
            if (item.Actor is not null) yield return "مسئول: " + item.Actor;
            if (item.Fields.Count > 0) yield return (item.OwnForm is { } own ? $"فرم جداگانه «{own}» با این فیلدها: " : "فیلدها: ") + string.Join("، ", item.Fields.Select(f => f.Replace(" / ", "، ").Replace(" + ", "، ")));
            if (item.Due is not null) yield return "مهلت: " + item.Due;
            if (item.When is not null) yield return "شرط: اگر " + item.When;
            foreach (var s in item.Said) yield return s.TrimEnd('.', ' ') + ".";
        }

        private void EndList()
        {
            if (_list is not { } list) return;
            _list = null;
            var said = list.Items.Count == 0 ? list.Said + "." : $"{list.Said}: {string.Join("، ", list.Items)}.";
            if (_section is { } section) section.Said.Add(said); else Line(said);
        }

        // ------------------------------------------------------------------ a heading and its lines

        /// <summary>One line under a heading: who, by when, only when, what is entered — of the work the heading names, or a piece
        /// of work of its own («OK رئیس شعبه»).</summary>
        private void Into(Item section, string body, bool opens)
        {
            var text = body.TrimEnd('.', '،', '؛', ' ');
            if (text.Length == 0) return;
            if (opens && text.EndsWith(':') && Said(text)) { _list = (text.TrimEnd(':', ' '), []); return; }
            if (Entered().Match(text) is { Success: true } entered) { section.Fields.Add(entered.Groups["r"].Value.Trim()); return; }
            if (Only(text) is { } only) { section.When ??= only; return; }
            if (DueOf(text) is { } due) { section.Due ??= due; return; }
            // «با اداره پشتیبانی و تدارکات، ظرف 5 روز کاری»، «کارپردازان، max 3 روز کاری»
            var pieces = text.Split(['،', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var left = new List<string>();
            foreach (var p in pieces)
            {
                var who = Patterns.Replace(p, @"^(?:با|توسط|مسئول[:：]?)\s+", "");
                if (section.Actor is null && IsActor(who)) section.Actor = who;
                else if (section.Due is null && DueOf(p) is { } d) section.Due = d;
                else left.Add(p);
            }
            if (left.Count == 0) return;
            var rest = string.Join("، ", left);
            if (left.Count == pieces.Count && WorkLine(rest) is { } own) { Merge(section, own); return; }
            if (Said(rest)) { section.Said.Add(rest); return; }
            if (IsFields(rest)) { section.Fields.Add(rest); return; }
            Merge(section, Parse(rest));
        }

        /// <summary>A line that is a piece of work itself: the first takes the heading's place, another is a stage after it.</summary>
        private void Merge(Item section, Item own)
        {
            if (own.Work.Length == 0 && own.Fields.Count + own.Said.Count > 0) { section.Fields.AddRange(own.Fields); section.Said.AddRange(own.Said); section.Actor ??= own.Actor; section.Due ??= own.Due; return; }
            if (section.Raw.Length > 0)
            {
                section.Work = own.Work.Length > 0 ? own.Work : section.Work;
                section.Raw = "";
                section.Actor ??= own.Actor;
                section.Due ??= own.Due;
                section.When ??= own.When;
                section.Fields.AddRange(own.Fields);
                section.Said.AddRange(own.Said);
                return;
            }
            EndSection();
            own.Section = true;
            own.Raw = "";
            _section = own;
        }

        private void EndSection()
        {
            if (_section is not { } s) return;
            _section = null;
            // only a sentence («معاون شعبه فرم را پر می‌کند: …»): said as it is
            if (s is { Actor: null, Fields.Count: 0, Due: null, When: null, Said.Count: > 0 } && s.Raw.Length > 0) { foreach (var x in s.Said) Line(x.TrimEnd('.', ' ') + "."); return; }
            if (s is { Actor: null, Fields.Count: 0, Said.Count: 0, Due: null } && s.Raw.Length > 0) return;
            Emit(s);
        }

        // ------------------------------------------------------------------ «کار (مسئول): …»، «کار: مسئول. خروجی: …»

        /// <summary>A line that names a piece of work and who does it.</summary>
        public bool Short(string line)
        {
            var part = PartNumber().Match(line);
            return WorkLine((part.Success ? line[part.Length..] : Bullet().Replace(line, "", 1)).Trim()) is not null;
        }

        private Item? WorkLine(string body)
        {
            var said = Patterns.Replace(body, @"^\s*(?:بعد از آن|پس از آن|سپس|بعد|و بعد)[،,]?\s+(?=[^:：]{2,40}[:：])", "");
            var match = WorkOf().Match(said);
            if (!match.Success || !IsActor(Who(match.Groups["a"].Value))) match = WorkThen().Match(said);
            if (!match.Success) return null;
            var work = match.Groups["w"].Value.Trim(' ', '-', '–', '،');
            var who = Who(match.Groups["a"].Value);
            if (work.Length == 0 || !IsActor(who) || IsActor(work) || Said(work) || Condition(work) is not null || ComposerText.Words(work) is not { Length: <= 9 } words || Key(words)) return null;
            var item = new Item { Work = work, Actor = who, Raw = body };
            // «قفل الکترونیکی: میز خدمت …» after «نوع قفل (الکترونیکی، مکانیکی)»: when that is the choice
            foreach (var (label, option) in _options)
                if (ComposerText.Norm(work) is var w && ComposerText.Norm(option) is { Length: > 0 } o && (w == o || w.EndsWith(" " + o, StringComparison.Ordinal) && ComposerText.Words(w[..^(o.Length + 1)]).All(x => ComposerText.ContainsWords(label, x)))) { item.When = label + " " + option + " باشد"; break; }
            foreach (var sentence in Patterns.Split(match.Groups["r"].Value, @"(?<![0-9۰-۹])[.؛](?=\s|$)|(?<=\p{L})[.؛](?=\s|$)").Select(s => s.Trim(' ', '،', ',')).Where(s => s.Length > 0)) More(item, sentence);
            return item;

            static string Who(string a) => a.Trim(' ', '.', '،');
            static bool Key(string[] words) => Lexicon.Keys.Any(k => k.Words.Any(w => w.SequenceEqual(words)));
        }

        /// <summary>One more sentence of such a line.</summary>
        private void More(Item item, string sentence)
        {
            if (Entered().Match(sentence) is { Success: true } entered) { item.Fields.Add(entered.Groups["r"].Value.Trim()); return; }
            // «صورت‌جلسه در فرم جداگانه توسط خود بازرس: تاریخ بازگشایی، …»
            if (sentence.IndexOf(':') is > 3 and < 70 and var colon && ComposerText.ContainsWords(sentence[..colon], "جداگانه") && IsFields(sentence[(colon + 1)..].Trim()))
            {
                item.OwnForm = Patterns.Match(sentence[..colon], @"^(?<n>.+?)\s+(?:در|به|با)\s").Groups["n"].Value is { Length: > 2 } own ? own : "فرم " + item.Work;
                item.Fields.Add(sentence[(colon + 1)..].Trim());
                return;
            }
            if (DueOf(sentence) is { } due) { item.Due ??= due; return; }
            if (Only(sentence) is { } only) { item.When ??= only; return; }
            // «رد کرد = برگردد دست رئیس شعبه»، «مجوز نداد، پایان»
            if (Then().Match(sentence) is { Success: true } equal && Condition(equal.Groups["a"].Value) is { } if0) { item.Said.Add($"اگر {if0}، {equal.Groups["b"].Value}"); return; }
            if (sentence.IndexOf('،') is > 3 and var comma && comma < 40 && Said(sentence[..comma]) && Condition(sentence[..comma]) is { } when && !sentence.StartsWith("اگر", StringComparison.Ordinal)) { item.Said.Add($"اگر {when}، {sentence[(comma + 1)..].Trim()}"); return; }
            // «به نوبت بین اعضا»
            if (ComposerText.Norm(sentence) is var pick && ComposerText.Words(pick) is { Length: <= 5 } p && (ComposerText.ContainsWords(pick, "به نوبت") || p[0] is "نوبتی" or "چرخشی")) { item.Actor += "، به نوبت"; return; }
            // «تعداد تأییدشده را وارد کند، 2 روز کاری»
            var pieces = sentence.Split('،', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var left = new List<string>();
            foreach (var x in pieces)
                if (item.Due is null && DueOf(x) is { } d) item.Due = d;
                else if (left.Count == 0 && pieces.Count > 1 && ComposerText.ContainsWords(x, "به نوبت") && ComposerText.Words(x).Length <= 5) item.Actor += "، به نوبت";
                else left.Add(x);
            if (left.Count == 0) return;
            var rest = string.Join("، ", left);
            if (Said(rest)) item.Said.Add(rest);
            else if (IsFields(rest) || left.Count > 1) item.Fields.Add(rest);
            else item.Said.Add(rest);
        }

        /// <summary>«فقط وقتی نقص دارد»، «فقط تعمیر اساسی»، «اگر سیار بود»: when alone, without what then happens.</summary>
        private static string? Only(string text)
        {
            var match = Patterns.Match(text.Trim(), @"^(?:فقط|تنها)?\s*(?:وقتی(?:\s+که)?|اگر|اگه|در صورتی که|برای|در صورت|شرط\s*[:：])\s+(?<c>.+)$|^(?:فقط|تنها)\s+(?<c>.+)$");
            if (!match.Success || text.Contains('،')) return null;
            var c = Patterns.Replace(match.Groups["c"].Value.Trim(' ', '.'), @"\s*=\s*", " ");
            if (ComposerText.Words(c) is not { Length: > 0 and <= 9 }) return null;
            var clauses = new ProcessText("اگر " + c).Clauses;
            if (clauses.Count > 1) return null;
            return clauses.Any(x => x.HasVerb) ? c : c + " باشد";
        }

        /// <summary>«مهلت: ۲ روز کاری»، «max 3 روز کاری»، «ظرف 5 روز کاری»: a length of time alone.</summary>
        private static string? DueOf(string text)
        {
            var t0 = Patterns.Replace(text.Trim(' ', '.'), @"^(?:مهلت|SLA|deadline|max|موعد|زمان)\s*[:：=]?\s*", "", RegexOptions.IgnoreCase);
            return t0.Length > 0 && IsDuration(t0) ? t0 : null;
        }

        // ------------------------------------------------------------------ a table

        private void Row(string line)
        {
            var cells = line.Split('|').Select(c => c.Trim()).ToList();
            // the line under the titles («|---|---|»)
            if (cells.All(c => c.Trim('-', '–', '—', ':', ' ').Length == 0)) return;
            var kinds = cells.Select(Column).ToList();
            if (_columns is null && kinds.Count(k => k is not null) >= 2) { _columns = kinds; return; }
            var item = new Item();
            for (var i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                if (cell.Length == 0 || cell.Trim('-', '–', '—', '_', ' ').Length == 0) continue;
                var kind = _columns is not null && i < _columns.Count ? _columns[i] : i == 0 ? "work" : IsActor(cell) ? "actor" : IsDuration(cell) ? "due" : "fields";
                switch (kind)
                {
                    case "row": item.Row = ComposerText.Norm(cell).Trim(); break;
                    case null when cell.All(ch => char.IsDigit(ch) || ch is '.' or ')' or '-'): break;
                    case "actor": item.Actor = cell; break;
                    case "due": item.Due = cell; break;
                    case "when": item.When = cell; break;
                    case "fields": item.Fields.Add(cell); break;
                    default:
                        var parsed = Parse(cell);
                        (item.Work, item.Fields) = (parsed.Work, [.. parsed.Fields, .. item.Fields]);
                        (item.When, item.Due, item.Actor) = (item.When ?? parsed.When, item.Due ?? parsed.Due, item.Actor ?? parsed.Actor);
                        break;
                }
            }
            Emit(item);
        }

        // ------------------------------------------------------------------ «الف → ب»

        private void Pair(string a, string b, int indent)
        {
            // «کارمند → فرم درخواست: نام نرم‌افزار / تعداد کاربر»: what the form holds
            if (Entered().Match(b) is { Success: true } form && IsActor(a)) { Emit(new Item { Work = ComposerText.Words(b[..form.Groups["r"].Index]) is { Length: > 1 } w ? b[..form.Groups["r"].Index].Trim(' ', ':') : "", Actor = a, Fields = [form.Groups["r"].Value], Raw = a }); return; }
            var opens = b.EndsWith(':') || b.EndsWith('：');
            // «نظر هر دو که آمد -> خود کارمند …»؛ «… اگر نخوند رد -> برمی‌گرده به کارمند»: one sentence
            if (Moment(a)) { Emit(Parse(b)); return; }
            if (Said(a) && ComposerText.Words(a).Select(Lexicon.Read).Any(w => w is "اگر" or "چنانچه")) { Line($"{a}، {b.TrimEnd('.')}."); return; }
            if ((Choice(a) ?? Condition(a)) is { } when)
            {
                // («محیط عملیاتی → … (برای تست لازم نیست)»: said twice)
                b = Patterns.Replace(b, @"\s*\((?:برای|در|واسه)\s+[^()]{1,30}\s+(?:لازم|نیاز|نیازی)\s+(?:نیست|ندارد|نداره)\)", "");
                // «100 میلیون تومان و بالاتر => مزایده:» over its own bullets
                if (opens) { _block = when; _blockIndent = indent; return; }
                var then = Parse(b);
                if (then.Actor is null && then.Fields.Count == 0) { Line($"اگر {when}، {b}."); return; }
                then.When = when;
                Emit(then);
                return;
            }
            // «میز خدمت (به نوبت) → علت قطعی + اقدام انجام‌شده»، «ارسال: خود کارمند -> شماره نامه، تاریخ ارسال»
            var first = Parse(a);
            if (IsDuration(b)) { first.Due = b; Emit(first); return; }
            var second = Parse(b);
            if (second.Actor is null && (first.Actor is not null || IsFields(b)))
            {
                first.Fields.AddRange(IsFields(b) || second.Fields.Count == 0 ? [b] : second.Fields);
                Emit(first);
                return;
            }
            Emit(first);
            Emit(second);
        }

        /// <summary>«محیط عملیاتی» after «محیط (تست / عملیاتی)»: some information and one of its choices; null for anything else.</summary>
        private string? Choice(string text)
        {
            var said = ComposerText.Norm(text);
            foreach (var (label, option) in _options)
                if (ComposerText.Norm(option) is { Length: > 0 } o && said.EndsWith(" " + o, StringComparison.Ordinal) && ComposerText.Words(said[..^(o.Length + 1)]) is { Length: >= 1 and <= 4 } of && of.All(x => ComposerText.ContainsWords(label, x))) return $"{label} {option} باشد";
            return null;
        }

        /// <summary>«رد = …»، «عدم تأیید = …»: what somebody decided, in one word.</summary>
        private static string? Outcome(string text) => ComposerText.Norm(text) switch { "رد" or "رد شدن" or "عدم تایید" or "مخالفت" => "رد شد", "تایید" or "موافقت" or "قبول" => "تأیید شد", _ => null };

        /// <summary>«شدت بحرانی»، «قیمت پایه زیر ۱۰۰ میلیون تومان»، «مدیر رد کرد»: when something happens; null for work.</summary>
        private static string? Condition(string text)
        {
            var words = ComposerText.Words(text).Select(Lexicon.Read).ToList();
            if (words.Count is 0 or > 10) return null;
            // («تجهیزات همراه = بله»: it is so)
            if (words[0] is "اگر" or "وقتی" or "چنانچه") return Patterns.Replace(Patterns.Replace(text, @"^\s*(?:اگر|اگه|وقتی|چنانچه)\s*", ""), @"^(?<a>[^=<>]{2,40}?)\s*=\s*(?<b>[^=<>،]{2,30})$", "${a} ${b} باشد");
            // «مهلت رد شد»: it passed
            if (words[0] == "مهلت" && words.Any(w => w is "رد" or "گذشت" or "تمام")) return "مهلت گذشت";
            if (words[^1] is "کرد" or "شد" or "نشد" or "نکرد" or "بود" or "نبود" or "باشد" or "داشت" or "نداشت" or "نخوند" or "شده" or "نشده" or "نداد" or "داد" or "نپذیرفت" or "پذیرفت" or "دارد" or "ندارد") return text;
            var compared = Patterns.IsMatch(text, @"[<>≥≤]\s*[0-9۰-۹]") || words.Any(w => w is "زیر" or "بالای" or "بیشتر" or "کمتر" or "بالاتر" or "کمتراز" or "بیش") && words.Any(w => char.IsAsciiDigit(w[0]) || w is "میلیون" or "میلیارد");
            // «شدت بحرانی»: a label and one of its choices
            var chosen = words.Count is 2 or 3 && Lexicon.Data.Contains(words[0]) && !words.Any(w => Lexicon.Work.Contains(w));
            return compared || chosen ? text + " باشد" : null;
        }

        // ------------------------------------------------------------------ one piece of work

        private Item Parse(string text)
        {
            var item = new Item { Raw = text };
            // «(معاون شعبه)»، «(۲ روز کاری)»، «(نام مهمان، شرکت، …)»
            var rest = Parens().Replace(text, m =>
            {
                var inside = m.Groups["i"].Value.Trim();
                if (inside.Length == 0) return " ";
                // choices or a type belong to the word before them; more information than that is the form's
                var before = text[..m.Index].TrimEnd();
                // («ثبت رتبه (الف، ب، ج)»: of «رتبه»)
                var label = before.Length > 0 && Lexicon.IsData([.. ComposerText.Words(before[(before.LastIndexOfAny(['،', ',', ':', '-', '/', '+']) + 1)..]).Select(Lexicon.Read).SkipWhile(w => Lexicon.Enter.Contains(w) || w is "ورود" or "انتخاب")]);
                var several = inside.Contains('،') || inside.Contains(',') || inside.Contains('/');
                if (label && several) return m.Value;
                if (IsActor(inside)) { item.Actor ??= inside; return " "; }
                if (DueOf(inside) is { } due) { item.Due ??= due; return " "; }
                if (ComposerText.Norm(inside) is "شروع" or "اغاز" or "پایان" or "اختتام") return " ";
                if (Only(inside) is { } only) { item.When ??= only; return " "; }
                // «(هر کی زودتر برداشت)»: whoever takes it first, as it always is
                if (ComposerText.Words(inside) is { Length: <= 7 } first0 && first0.Contains("زودتر")) return " ";
                if (ComposerText.Norm(inside) is "به نوبت" or "نوبتی" or "کم کارترین" || ComposerText.Words(inside) is { Length: <= 6 } turns && turns[0] == "به" && turns[1..] is ["نوبت", "بین" or "میان", ..]) { item.Actor = (item.Actor ?? "") + "|" + inside; return " "; }
                if (Said(inside) || label || !several) return m.Value;
                item.Fields.Add(inside);
                return " ";
            });
            var picked = item.Actor?.StartsWith('|') == true ? item.Actor[1..] : null;
            if (picked is not null) item.Actor = null;
            var segments = Parts().Split(rest).Select(s => s.Trim(' ', '،', ',', '.')).Where(s => s.Length > 0).ToList();
            var work = new List<string>();
            foreach (var (segment, k) in segments.Select((s, k) => (s, k)))
            {
                // «در هر دو حالت: …»، «مهمان که رفت: …»
                if (Moment(segment) || (segments.Count > 1 && new ProcessText(segment) is var lead && lead.OnlyLeads([.. Enumerable.Range(0, lead.Tokens.Count)]))) continue;
                if (IsActor(segment)) { item.Actor ??= segment; continue; }
                if (IsDuration(segment)) { item.Due ??= segment; continue; }
                // «فقط اگه نوع داده = «با مشخصات مشتری»: مدیر اداره حقوقی هم تأیید کنه»، «رد = برمی‌گرده مرحلهٔ ۳»
                if (k == 0 && segments.Count > 1 && Patterns.IsMatch(segment, @"^\s*(?:فقط|تنها|اگر|اگه|وقتی)\s") && Only(segment) is { } only0) { item.When ??= only0; continue; }
                if (k > 0 && Then().Match(segment) is { Success: true } equal && (Condition(equal.Groups["a"].Value) ?? Outcome(equal.Groups["a"].Value)) is { } if0) { item.Said.Add($"اگر {if0}، {equal.Groups["b"].Value}"); continue; }
                if (Said(segment) && k > 0) { item.Said.Add(segment); continue; }
                if (Works(item, segment) is { } does) { if (does.Length > 0) work.Add(does); continue; }
                if (k > 0 && IsFields(segment)) { item.Fields.AddRange(segment.Split('+').Select(s => s.Trim())); continue; }
                // «فروش مستقیم ، نام خریدار و قیمت فروش»
                var comma = segment.IndexOf('،');
                // «تایید مدیر مستقیم، SLA = ۴ ساعت کاری»
                if (comma > 0 && item.Due is null && !Said(segment) && DueOf(segment[(comma + 1)..]) is { } within) { item.Due = within; work.Add(segment[..comma].Trim()); continue; }
                if (comma > 0 && IsFields(segment[(comma + 1)..]) && !Said(segment)) { item.Fields.Add(segment[(comma + 1)..].Trim()); work.Add(segment[..comma].Trim()); continue; }
                work.Add(segment);
            }
            // «تحویل کارت مهمان + ثبت شماره کارت مهمان»: the work, and what is entered
            foreach (var (piece, k) in string.Join(" ", work).Split('+').Select((p, k) => (p.Trim(), k)))
            {
                if (piece.Length == 0) continue;
                var words = ComposerText.Words(piece).Select(Lexicon.Read).ToList();
                if (words.Count == 0) continue;
                if (Lexicon.Enter.Contains(words[0]) && Lexicon.IsData([.. words.Skip(1)]) && !(words.IndexOf("در") > 1 && words.IndexOf("و") > 0) && (k > 0 || item.Fields.Count == 0 && words.Count > 1)) { item.Fields.Add(piece[(piece.IndexOf(' ') + 1)..].Trim()); if (item.Work.Length == 0) item.Work = piece; continue; }
                // «ارسال رول‌ها و ثبت شماره مرسوله»
                var and = Patterns.Match(piece, @"\s+و\s+(?:ثبت|درج|وارد کردن|اعلام)\s+(?<l>.+)$");
                if (and.Success && Lexicon.IsData([.. ComposerText.Words(and.Groups["l"].Value).Select(Lexicon.Read)])) { item.Fields.Add(and.Groups["l"].Value.Trim()); item.Work = piece[..and.Index].Trim(); continue; }
                if (k > 0 && Lexicon.IsData(words) && !Said(piece)) { item.Fields.Add(piece); continue; }
                item.Work = item.Work.Length == 0 ? piece : item.Work + " و " + piece;
            }
            // «درخواست فروش - مسئول تدارکات: …» names who inside: «تأیید مدیر مستقیم» stays whole
            if (picked is not null) { item.Actor ??= item.Work; if (item.Actor == item.Work) item.Work = ""; item.Actor += "، به نوبت"; }
            return item;
        }

        /// <summary>«اعتبارسنجی، ثبت رتبه (الف، ب، ج)، مهلت ۲ روز»: some work, what is entered and by when, in one list; the work, or null when it is no such list.</summary>
        private static string? Works(Item item, string segment)
        {
            var pieces = Patterns.Split(segment, @"\s*[،,]\s*(?![^()]*\))").Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (pieces.Count < 2 || Said(segment)) return null;
            string[] Read(string s) => [.. ComposerText.Words(Patterns.Replace(s, @"\([^()]*\)", "")).Select(Lexicon.Read)];
            bool Enters(string s) => Read(s) is { Length: > 1 } w && Lexicon.Enter.Contains(w[0]) && Lexicon.IsData(w[1..]);
            if (!pieces.Any(Enters)) return null;
            var work = new List<string>();
            foreach (var p in pieces)
                if (DueOf(p) is { } due) item.Due ??= due;
                else if (Enters(p)) item.Fields.Add(p[(p.IndexOf(' ') + 1)..].Trim());
                else if (Lexicon.IsData(Read(p))) item.Fields.Add(p);
                else work.Add(p);
            // (the information one enters names the work when nothing else does)
            return work.Count > 0 ? string.Join(" و ", work) : "ثبت " + PersianText.Clean(Patterns.Replace(item.Fields[0], @"\([^()]*\)", ""));
        }

        private void Emit(Item item)
        {
            // «SLA = 4 ساعت کاری»: of the stage it stands under
            if (item is { Work.Length: 0, Actor: null, Fields.Count: 0, Due: { } only, Said.Count: 0 }) { Line("مهلت: " + only); return; }
            // a sentence is read as it is
            if (item is { Work.Length: 0, Actor: null, Fields.Count: 0, Said.Count: > 0 } && (item.When ?? _block) is null) { foreach (var s in item.Said) Line(s.TrimEnd('.') + "."); return; }
            var title = item.Work.Length > 0 ? item.Work : _heading ?? (item.Fields.Count > 0 ? "ثبت " + PersianText.Clean(item.Fields[0].Split('،', ',', '/')[0]) : "کار");
            _heading = null;
            _n++;
            // the first of all with no name is whoever asks
            if (item.Actor is null && _n == 1 && item.Fields.Count > 0) item.Actor = "متقاضی";
            // a sentence of its own is read as it is
            if (Said(title) && item.Actor is null && item.Fields.Count == 0 && item.When is null && _block is null) { Line(item.Raw.TrimEnd('.') + "."); return; }
            item.Work = title;
            item.When ??= _block;
            if (item.Part is null) item.Raw = (++_stage).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (_number is { } mine) { _numbers.TryAdd(mine, _stage); _number = null; }
            if (item.Row is { } row && int.TryParse(row, out var n) && n >= _stage) { _stage = n; item.Raw = row; }
            _made.Add(item);
        }

        // ------------------------------------------------------------------ what a piece of text is

        private (ProcessText Text, Clause? Clause) Read(string s)
        {
            var text = new ProcessText(s);
            return (text, text.Clauses.Count == 1 ? text.Clauses[0] : null);
        }

        /// <summary>Only somebody: «آقای محمدی»، «معاون شعبه»، «یکی از بچه‌های پشتیبانی و تدارکات».</summary>
        public bool IsActor(string s)
        {
            if (ComposerText.Words(s).Length is 0 or > 9) return false;
            var (text, clause) = Read(s);
            if (clause is null || clause.HasVerb || Lexicon.Work.Contains(text.Word(0)) || Lexicon.Approve.Contains(text.Word(0))) return false;
            var all = new ActorReader(text, names).All(clause, labelled: true);
            return all.Count > 0 && all[^1].To == clause.At[^1] && Enumerable.Range(0, clause.At.IndexOf(all[0].From)).All(k => text.Word(clause.At[k]) is "توسط" or "یکی" or "از" or "یک" or "نفر" or "های" or "بچه" or "کم" or "کارترین" or "عضو" or "خود" or "همان");
        }

        private static bool IsDuration(string s)
        {
            var text = new ProcessText(s);
            return text.Durations.Count == 1 && text.Tokens.Count(t => !(t.Word is "مهلت" or "ظرف" or "حداکثر" or "تا" or "کاری" or "اداری" or "در" or "مدت")) <= text.Durations[0].To - text.Durations[0].From + 1;
        }

        /// <summary>It says something with a verb.</summary>
        public static bool Said(string s) => new ProcessText(s).Clauses.Any(c => c.HasVerb);

        private static bool IsFields(string s)
        {
            if (Said(s)) return false;
            var items = s.Split(['،', ',', '/', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return items.Length > 0 && (items.Length >= 2 || Lexicon.IsData([.. ComposerText.Words(items[0]).Select(Lexicon.Read)])) && !Lexicon.Work.Contains(ComposerText.Words(items[0]).FirstOrDefault() ?? "");
        }
    }
}
