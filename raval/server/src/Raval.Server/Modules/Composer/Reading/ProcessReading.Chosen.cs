namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Choices the text never lists but speaks of in its conditions (docs/spec/COMPOSER.md §2.1): «… را با نوع درخواست ثبت می‌کند. اگر نوع درخواست فوری بود
/// رئیس شعبه تأیید می‌کند. اگر عادی بود معاون شعبه …» makes «نوع درخواست» one of «فوری» and «عادی», and both conditions are about it. A result somebody
/// writes down is one as well («نتیجه مصاحبه را ثبت می‌کند. اگر قبول شد …، وگرنه …»: قبول or رد). The person is told where the choices come from.
/// </summary>
internal sealed partial class ProcessReading
{
    /// <summary>How information that is one of a few begins.</summary>
    private static readonly HashSet<string> OneOfFew = Lexicon.Set("نوع سطح رتبه وضعیت درجه نتیجه شدت اولویت گروه طبقه کلاس دسته حالت روش فوریت ریسک اهمیت جنسیت رده");

    /// <summary>What a result is, and what it is otherwise.</summary>
    private static readonly Dictionary<string, string> Results = new(StringComparer.Ordinal) { ["قبول"] = "رد", ["مثبت"] = "منفی", ["منفی"] = "مثبت", ["موفق"] = "ناموفق", ["ناموفق"] = "موفق", ["مردود"] = "قبول", ["پذیرفته"] = "رد" };

    /// <summary>How a thing is found to be, not which of its kinds it is («مدارک کامل»، «کالا موجود»).</summary>
    private static readonly HashSet<string> Found = Lexicon.Set("کامل ناقص درست نادرست صحیح غلط معتبر نامعتبر اماده لازم موجود ناموجود تکراری مشخص نامشخص خالی پر سالم معیوب خراب باز بسته تمام حاضر غایب کافی ناکافی صفر جدید قدیمی اشتباه");

    private const string Other = "سایر";

    private static readonly string[][] GoesBy = Lexicon.Phrases("بر اساس", "براساس", "بسته به", "با توجه به", "بر حسب", "برحسب", "به تفکیک", "بر مبنای");

    /// <summary>«بر اساس حوزه پیشنهاد (مالی، فناوری، عملیات) به کارشناس مربوطه ارجاع می‌شود»: what it goes by, its choices beside it, and nobody said to enter it: whoever
    /// starts knows it.</summary>
    private void ChosenAhead()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person && p.Who.Count > 0) is not { } starts) return;
        foreach (var c in Text.Clauses.Where(c => c is { Part: 0, HasVerb: true, IsCondition: false } && !_nothing.Contains(c.Index)))
            for (var k = 0; k + 3 < c.At.Count; k++)
            {
                if (Text.Starts(c.At[k], GoesBy) is not (> 0 and var n)) continue;
                var about = c.At.Skip(k + n).TakeWhile((i, x) => Text.Tokens[i].InParens || x < 6 && !Text.Tokens[i].Comma && W(i) is not ("به" or "را" or "که" or "از" or "و")).ToList();
                if (about.Count < 3 || starts.Clauses.Count > 0 && starts.Clauses[0].Index >= c.Index || LabelReader.List(Text, about) is not [{ Options.Count: >= 2 } of] || Passages.SelectMany(p => p.Labels).Any(l => Pipeline.PlanParser.SameLabel(l.Label, of.Label))) continue;
                starts.Labels.Add(of);
                Remarks.Add($"شرح نمی‌گوید چه کسی «{of.Label}» را وارد می‌کند؛ به آنچه آغازکننده وارد می‌کند اضافه شد.");
                break;
            }
    }

    private void ChosenByUse()
    {
        ChosenAhead();
        var used = new List<(Passage In, int At, List<string> Values, Clause Last)>();
        (Passage In, int At)? about = null;
        Clause? before = null;
        var spoken = new HashSet<int>();
        foreach (var c in Text.Clauses.Where(c => c is { IsCondition: true, At.Count: > 1 } && !_nothing.Contains(c.Index)))
        {
            if (Body(c) is not { Count: > 0 } body) { about = null; continue; }
            var found = Direct(c, body) ?? Result(c, body) ?? Unsaid(c, body)
                // «اگر عادی بود»: of the same information as the condition before it
                ?? (about is { } same && before is not null && c.Part == before.Part && c.Sentence - before.Sentence is >= 0 and <= 2 && body.Count <= 3 && Values(body) is { Count: > 0 } more && !body.Any(i => Lexicon.Data.Contains(W(i)) || Lexicon.Things.Contains(W(i)) || Lexicon.Approve.Contains(W(i)))
                    && (Results.ContainsKey(ComposerText.Norm(more[0])) || !body.Any(i => Lexicon.Refusal.Contains(W(i)) || Lexicon.Findings.Contains(W(i)) || Found.Contains(W(i))) || used.Any(u => (u.In, u.At) == same && u.Values.Any(v => Results.ContainsKey(ComposerText.Norm(v))))) ? (same.In, same.At, more) : null);
            if (found is not { } said) { about = null; continue; }
            about = (said.In, said.At);
            before = c;
            spoken.Add(c.Index);
            var known = used.FindIndex(u => u.In == said.In && u.At == said.At);
            if (known < 0) used.Add((said.In, said.At, [.. said.Values], c));
            else
            {
                used[known].Values.AddRange(said.Values.Where(v => !used[known].Values.Any(x => ComposerText.Norm(x) == ComposerText.Norm(v))));
                used[known] = used[known] with { Last = c };
            }
        }
        // «اگر افزایش باشد … و اگر کاهش باشد …»: one of two things nobody is said to enter; whoever starts knows which
        var lone = Text.Clauses.Where(c => c is { IsCondition: true, Part: 0 } && !_nothing.Contains(c.Index) && !spoken.Contains(c.Index) && Body(c) is [var word] && Named(word)).ToList();
        for (var k = 0; k + 1 < lone.Count; k++)
        {
            var (one, other) = (Body(lone[k])![0], Body(lone[k + 1])![0]);
            if (lone[k + 1].Sentence - lone[k].Sentence is not (0 or 1) || W(one) == W(other) || Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person && p.Who.Count > 0) is not { } starts || starts.Clauses.Count > 0 && starts.Clauses[0].Index > lone[k].Index) continue;
            var label = Text.Clauses.Any(x => x.Index < lone[k].Index && x.At.Any(i => W(i) == "تغییر")) && W(one) is "افزایش" or "کاهش" ? "نوع تغییر" : "نوع درخواست";
            if (Passages.SelectMany(p => p.Labels).Any(l => ComposerText.Norm(l.Label) == ComposerText.Norm(label))) continue;
            starts.Labels.Add(new SaidLabel(label, [Text.Raw(one, one), Text.Raw(other, other)], null, false, one, one));
            Remarks.Add($"شرح نمی‌گوید چه کسی «{Text.Raw(one, one)}» یا «{Text.Raw(other, other)}» بودن را وارد می‌کند؛ فیلد «{label}» به آنچه آغازکننده وارد می‌کند اضافه شد.");
            k++;
        }
        // (a noun that is no finding, no result and no choice of something entered)
        bool Named(int i) => W(i).Length > 2 && !Found.Contains(W(i)) && !Results.ContainsKey(W(i)) && !Lexicon.Findings.Contains(W(i)) && !Lexicon.Approve.Contains(W(i)) && !Lexicon.Refusal.Contains(W(i)) && !Lexicon.Data.Contains(W(i)) && !Lexicon.Negative.Contains(W(i)) && !Lexicon.Finite.Contains(W(i))
            && W(i) is not ("چنین" or "اینطور" or "نیاز" or "ضروری" or "موافق" or "مخالف" or "خودش" or "او" or "کافی" or "ممکن")
            && !Passages.SelectMany(p => p.Labels).Any(l => l.Options.Any(o => ComposerText.Words(o).Any(w => ProcessText.SameWord(w, W(i)))) || l.YesNo && ComposerText.Words(l.Label).Any(w => ProcessText.SameWord(w, W(i))));
        foreach (var (p, at, values, last) in used)
        {
            var label = p.Labels[at];
            // «وگرنه …»، «بقیه …»: there are others
            var rest = Text.Clauses.Any(x => x.Index > last.Index && x.Part == last.Part && x.Sentence - last.Sentence <= 2 && (x.Otherwise || x.At.Take(3).Any(i => W(i) is "بقیه" or "سایر" or "باقی")));
            if (values.Count == 1 && Results.TryGetValue(ComposerText.Norm(values[0]), out var opposite)) values.Add(opposite);
            else if (values.Count == 1 || rest && !values.Any(v => Results.ContainsKey(ComposerText.Norm(v)))) values.Add(Other);
            p.Labels[at] = label with { Options = values };
            var told = $"شرح گزینه‌های «{label.Label}» را جدا نگفته است؛ از شرط‌ها گرفته شد: {string.Join("، ", values)}.";
            if (!Remarks.Contains(told)) Remarks.Add(told);
        }

        // what a condition says, without its opening and its verb; null when it says something else than what a thing is
        List<int>? Body(Clause c)
        {
            var at = c.At;
            var from = 0;
            while (from < at.Count && W(at[from]) is "و" or "ولی" or "اما" or "حالا" or "حال") from++;
            if (from >= at.Count || Math.Max(Text.Starts(at[from], Lexicon.If), Text.Starts(at[from], Lexicon.When)) is not (> 0 and var opens)) return null;
            var to = at.Count;
            if (!(W(at[to - 1]) is "بود" or "باشد" or "است" or "هست" or "باشه" or "بودند" or "باشند" or "نبود" or "نباشد" or "نیست" or "نباشه" or "شد" or "شود" or "نشد" or "بشه" or "میبود")) return null;
            var became = W(at[to - 1]) is "شد" or "شود" or "نشد" or "بشه";
            to--;
            // «اگر رتبه خوب تشخیص داده شد»
            if (became && to - from > 2 && W(at[to - 1]) is "داده" && W(at[to - 2]) is "تشخیص") { to -= 2; became = false; }
            else if (became && to - from > 1 && W(at[to - 1]) is "اعلام" or "تعیین" or "مشخص") { to--; became = false; }
            var body = at.Skip(from + opens).Take(to - from - opens).Where(i => W(i) is not ("هم" or "نیز" or "ان")).ToList();
            if (body.Count is 0 or > 7 || body.Any(i => Text.Tokens[i].Number || Text.Tokens[i].InParens || Lexicon.Finite.Contains(W(i)) || Lexicon.Continuous.Contains(W(i)) || W(i) is "را" or "به" or "از" or "که" or "تا" or "در" or "با" or "بیش" or "بیشتر" or "کمتر" or "بالاتر" or "بالای" or "زیر" or "حداقل" or "حداکثر")) return null;
            // («شد» is of a result alone)
            return became && !body.Any(i => Results.ContainsKey(W(i)) || W(i) == "رد") ? null : body;
        }

        // «نوع درخواست فوری»، «رتبه خوب»، «ریسک بالا»، «مشکل نرم‌افزاری»: the information by its name, or by what it is of
        (Passage In, int At, List<string> Values)? Direct(Clause c, List<int> body)
        {
            // («اگر نوع اعتبار مدت‌دار باشد», whose choices are said: it is no choice of «نوع ارز»)
            if (Passages.SelectMany(p => p.Labels).Any(l => l.Options.Count > 0 && ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is { Length: > 1 } own && own.Length < body.Count && own.Select((w, x) => ProcessText.SameWord(W(body[x]), w)).All(same => same))) return null;
            ((Passage In, int At, List<string> Values) Said, int Length)? best = null;
            foreach (var p in Passages.Where(p => p.Act is Act.Start or Act.Work or Act.Approve or Act.System && p.Clauses.Count > 0 && (p.Clauses[0].Index < c.Index || p.Clauses[0].Part < c.Part)))
                for (var k = 0; k < p.Labels.Count; k++)
                {
                    if (p.Labels[k] is not { Options.Count: 0, YesNo: false, List: null } l) continue;
                    var name = ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray();
                    if (name.Length == 0 || !OneOfFew.Contains(name[0])) continue;
                    foreach (var (prefix, of) in new[] { (name, false), (name[..1], false), (name.Length > 1 ? name[1..] : [], true), (name.Length > 2 ? name[1..2] : [], true) })
                    {
                        if (prefix.Length == 0 || prefix.Length >= body.Count || !prefix.Select((w, x) => ProcessText.SameWord(W(body[x]), w)).All(same => same)) continue;
                        var rest = body.Skip(prefix.Length).ToList();
                        // («ها» of «درخواست‌های فوری»)
                        while (rest.Count > 1 && W(rest[0]) is "ها" or "های") rest.RemoveAt(0);
                        // (the rest of the name is no value: «نوع درخواست» alone of «نوع درخواست مشتری فوری»)
                        while (rest.Count > 1 && name.Any(w => ProcessText.SameWord(w, W(rest[0])))) rest.RemoveAt(0);
                        if (rest.Count > 5 || of && rest.Any(i => Found.Contains(W(i)) || Lexicon.Findings.Contains(W(i)) || Lexicon.Data.Contains(W(i))) || rest.Any(i => Lexicon.Approve.Contains(W(i)) || W(i) is "رد" && name[0] != "نتیجه") || Values(rest) is not { Count: > 0 } values) continue;
                        if (best is null || prefix.Length >= best.Value.Length) best = ((p, k, values), prefix.Length);
                        break;
                    }
                }
            return best?.Said;
        }

        // «… و نتیجه مصاحبه را ثبت می‌کند. اگر قبول شد …»: what whoever worked last wrote down
        (Passage In, int At, List<string> Values)? Result(Clause c, List<int> body)
        {
            if (body.Count != 1 || !Results.ContainsKey(W(body[0]))) return null;
            var last = Passages.LastOrDefault(p => p.Act is Act.Start or Act.Work or Act.Approve && p.Clauses.Count > 0 && p.Clauses[^1].Index < c.Index && p.Clauses[^1].Part == c.Part);
            if (last is not { Act: Act.Start or Act.Work }) return null;
            var k = last.Labels.FindLastIndex(l => l is { Options.Count: 0, YesNo: false, List: null } && ComposerText.Words(l.Label)[0] == "نتیجه");
            return k < 0 ? null : (last, k, [Text.Raw(body)]);
        }

        // «کارمند درخواست را ثبت می‌کند. اگر نوع درخواست فوری باشد …»: nobody is said to enter it. Of what kind it is, whoever starts knows; what was found
        // of it, whoever worked last
        (Passage In, int At, List<string> Values)? Unsaid(Clause c, List<int> body)
        {
            if (body.Count is < 3 or > 6 || c.Part > 0 || !OneOfFew.Contains(W(body[0])) && W(body[0]) is not ("موضوع" or "علت" or "دلیل") || body.Skip(1).Any(i => Lexicon.Approve.Contains(W(i)) || Lexicon.Findings.Contains(W(i)) || Found.Contains(W(i))) || Values([.. body.Skip(2)]) is not { Count: > 0 } values
                || Passages.SelectMany(p => p.Labels).Any(l => ProcessText.SameWord(ComposerText.Words(l.Label)[0], W(body[0])))) return null;
            var kind = W(body[0]) is "نوع" or "موضوع" or "علت" or "دلیل" or "گروه" or "دسته" or "روش" or "اولویت" or "فوریت" or "جنسیت";
            var by = kind ? Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person && p.Who.Count > 0) : Passages.LastOrDefault(p => p.Act is Act.Start or Act.Work && p.Clauses.Count > 0 && p.Clauses[^1].Index < c.Index);
            if (by is null || !kind && by.Act == Act.Start || kind && by.Clauses.Count > 0 && by.Clauses[0].Index > c.Index) return null;
            var label = Text.Raw([.. body.Take(2)]);
            by.Labels.Add(new SaidLabel(label, [], null, false, body[0], body[1]));
            Remarks.Add($"شرح نمی‌گوید چه کسی «{label}» را وارد می‌کند؛ {(kind ? "به آنچه آغازکننده وارد می‌کند" : $"به آنچه «{by.Who.FirstOrDefault()?.Actor.Text}» وارد می‌کند")} اضافه شد.");
            return (by, by.Labels.Count - 1, values);
        }

        // «A یا B»
        List<string> Values(List<int> at)
        {
            var values = new List<List<int>> { new() };
            foreach (var i in at) if (W(i) is "یا" or "و" || Text.Tokens[i].Comma && values[^1].Count > 0) { values.Add([]); if (W(i) is not ("یا" or "و")) values[^1].Add(i); } else values[^1].Add(i);
            return values.Any(v => v.Count > 3) ? [] : [.. values.Where(v => v.Count > 0).Select(v => Text.Raw(v).Trim('«', '»', ' ', '،'))];
        }
    }
}
