using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The plan of the rules looked at again (docs/spec/COMPOSER.md §2.1): words of the text that say something and changed nothing in it, and
/// steps that make no sense together. The rules are right where they know a wording and may be wrong without noticing where they do not; what
/// is found here makes such a reading uncertain, so that the person is told and a model is asked too. Each check is of words that
/// always mean something — an amount, «هم‌زمان», «در غیر این صورت», «لازم نیست», «قبل از …», a refusal.
/// </summary>
internal static class SecondLook
{
    private static readonly HashSet<string> Money = Lexicon.Set("هزار میلیون میلیارد تومان ریال");
    private static readonly string[][] Compared = [.. Lexicon.More.Concat(Lexicon.Less).Concat(Lexicon.Limits).OrderByDescending(p => p.Length)];
    private static readonly string[][] Needless = Lexicon.Phrases("لازم نیست", "نیازی نیست", "نیازی به", "نیاز به", "معاف", "بدون تایید", "بدون نیاز", "ضرورتی ندارد", "مستثنی", "مستثنا");

    /// <summary>Words of the text it is not certain were understood.</summary>
    public static IEnumerable<string> Doubts(ProcessReading reading, ReadingPlanner read)
    {
        var text = reading.Text;
        var steps = PlanParser.Flatten(read.Plan.Steps).ToList();
        var conditions = TextEvidence.Conditions(steps).ToList();
        string Said(Clause c) => text.Raw(c.At);
        // a clause of the description that says something of the work
        var clauses = text.Clauses.Where(c => c is { Part: 0, Headed: false } && c.At.Count > 0 && !reading.SaysNothing(c) && !read.Settled.Contains(c.Index)).ToList();

        // ------------------------------------------------------------- steps that make no sense together
        // whoever asks approves nothing, unless the text says so
        foreach (var s in read.Steps.Where(s => s.Step is { Kind: StepKinds.Approval, Actor.Kind: ActorKinds.Initiator } && s.Passage.Who.All(w => !Stands(w)) && s.Passage.Clauses.Count > 0)) yield return Said(s.Passage.Clauses[0]);
        bool Stands(SaidActor w) => w.Actor.Kind is not ActorKinds.Initiator || Enumerable.Range(w.From, w.To - w.From + 1).Any(i => text.Starts(i, Lexicon.Applicants) > 0 || Lexicon.Self.Contains(text.Word(i)));
        // «همسایهٔ بالایی نامه را تأیید می‌کند.»: a new sentence that begins with words for somebody no list knows, taken for the one before
        foreach (var p in read.Steps.Select(s => s.Passage).Distinct())
            for (var i = 1; i < p.Clauses.Count; i++)
            {
                var c = p.Clauses[i];
                if (c is not { HasVerb: true, IsCondition: false, IsTime: false } || c.At.Count < 5 || c.Sentence == p.Clauses[i - 1].Sentence || c.At.FindIndex(x => text.Word(x) == "را" && !text.Tokens[x].InParens) is not (> 2 and var ra)) continue;
                var first = 0;
                while (first < ra && text.Starts(c.At[first], Lexicon.Leads) is > 0 and var n) first += n;
                if (ra - first < 3 || text.Tokens[c.At[first]].Number || text.Tokens[c.At[first]].Quoted || Enumerable.Range(first, ra - first).Any(k => text.Word(c.At[k]) is "و" or "از" or "به" or "در" or "با" || text.Tokens[c.At[k]].Comma)) continue;
                var word = text.Word(c.At[first]);
                if (Lexicon.Data.Contains(word) || Lexicon.Things.Contains(word) || Lexicon.Work.Contains(word) || Lexicon.Approve.Contains(word) || Lexicon.Review.Contains(word) || Lexicon.Filler.Contains(word) || word is "کل" or "همه" or "تمام" or "تمامی" or "هر" or "این" or "ان" or "همان" or "همین" or "اصل" or "یک" or "باید" or "خود"
                    || reading.Who(c).Count > 0 || Enumerable.Range(0, c.At[first]).Any(x => ProcessText.SameWord(text.Word(x), word))) continue;
                yield return Said(c);
            }
        // «صبر می‌کنیم»: for how long is not said
        foreach (var s in read.Steps.Where(s => s.Step is { Kind: StepKinds.Wait } && string.IsNullOrWhiteSpace(s.Step.Wait) && s.Passage.Clauses.Count > 0)) yield return Said(s.Passage.Clauses[0]);
        // «… برای … ایمیل می‌شود»: a message to nobody
        foreach (var s in read.Steps.Where(s => s.Step is { Kind: StepKinds.Notify, Notice.To: null } && s.Passage.Clauses.Count > 0)) yield return Said(s.Passage.Clauses[0]);
        // the same someone twice in a row, with nothing else said of it
        for (var i = 1; i < read.Plan.Steps.Count; i++)
            if (read.Plan.Steps[i - 1] is { Kind: StepKinds.Approval, OnlyIf: null, Actor: { } a } && read.Plan.Steps[i] is { Kind: StepKinds.Approval, OnlyIf: null, Fills.Count: 0, Actor: { Name: not null } b } again && a.Kind == b.Kind && a.Name == b.Name && a.Unit == b.Unit
                && read.Steps.FirstOrDefault(s => s.Step == again)?.Passage.Clauses.FirstOrDefault() is { } twice) yield return Said(twice);
        // (something compared, and nobody knows what; «نشد» alone asks nothing)
        foreach (var c in conditions.Where(c => c is { All.Count: 0, Any.Count: 0, Outcome: null, Step: null } && (string.IsNullOrWhiteSpace(c.Field) || c.Field.Contains('(') || ComposerText.Words(c.Field).Select(Lexicon.Read).ToArray() is [var one] && (Lexicon.Finite.Contains(one) || Lexicon.Negative.Contains(one))))) yield return c.Text ?? "";
        // «بیشتر از ۵۰ … و کمتر از ۵۰ …»: never
        foreach (var c in conditions.Where(c => c.All.Count == 2 && ConditionRanges.Of(c.All[0], c.All[1]) == ConditionRelation.Apart)) yield return c.Text ?? c.All[0].Text ?? "";

        // ------------------------------------------------------------- amounts and comparisons
        var values = conditions.Select(c => c.Value is { } v && PersianAmount.TryParse(v, out var n) ? n.Value : (decimal?)null).OfType<decimal>().ToHashSet();
        // («برای مبالغ بالای ۵۰ میلیون تومان پیش‌فاکتور هم لازم است»: what a field is asked under)
        foreach (var part in reading.Passages.SelectMany(p => p.Labels).Select(l => l.When).OfType<string>().SelectMany(w => w.Split(" و [")))
            if (part.LastIndexOfAny(['=', '<', '>']) is > 0 and var op && PersianAmount.TryParse(part[(op + 1)..].Trim(), out var asked)) values.Add(asked.Value);
        // («حداقل سه پیش‌فاکتور»: how many papers)
        values.UnionWith(reading.Passages.SelectMany(p => p.Labels).Where(l => l.Paper).Select(l => l.Min).OfType<decimal>());
        bool Used(decimal v) => values.Contains(v) || values.Contains(v * 10) || values.Contains(v / 10) || reading.Amounts.Any(a => a.Old == v);
        foreach (var c in clauses)
            for (var k = 0; k < c.At.Count; k++)
            {
                var i = c.At[k];
                var compared = text.Starts(i, Compared) is var n && n > 0 && k + n < c.At.Count ? k + n : -1;
                var from = compared > 0 ? compared : k;
                if (Number(c, from) is not { } said) continue;
                // (an amount of money, or a number something is compared with; a count of days is a deadline)
                if (text.Tokens[i].InParens && Limited(said.Value)) { k = Math.Max(k, said.To); continue; }
                if (!said.Money && compared < 0 || text.Tokens[i].Quoted || text.Tokens[i].InParens && !said.Money || Durations(c.At[from])) { k = Math.Max(k, said.To); continue; }
                if (!Used(said.Value) && !reading.Remarks.Any(r => ComposerText.ContainsWords(r, text.Raw([.. c.At.Skip(1)])))) { yield return Said(c); break; }
                k = Math.Max(k, said.To);
            }
        // («مبلغ (حداکثر ۵۰۰ میلیون ریال)»: a limit of the field)
        bool Limited(decimal v) => reading.Passages.SelectMany(p => p.Labels).Any(l => l.Min is not null || l.Max is not null ? new[] { l.Min, l.Max }.OfType<decimal>().Any(x => x == v || x == v * 10 || x % 1000 == 0 && v < 1000 && (x / 1_000 == v || x / 1_000_000 == v || x / 1_000_000_000 == v || x / 10_000 == v || x / 10_000_000 == v || x / 10_000_000_000 == v)) : false);
        bool Durations(int i) => text.Durations.Any(d => i >= d.From && i <= d.To);
        (decimal Value, bool Money, int To)? Number(Clause c, int from)
        {
            if (from >= c.At.Count || !(text.Tokens[c.At[from]].Number || text.Word(c.At[from]) is "نیم" or "صد" or "یک" or "دو" or "سه" or "چهار" or "پنج" or "شش" or "هفت" or "هشت" or "ده" or "بیست" or "سی" or "چهل" or "پنجاه" or "شصت" or "هفتاد" or "هشتاد" or "نود" or "دویست" or "سیصد" or "پانصد" or "هزار")) return null;
            PersianAmount.Result? best = null;
            var to = from;
            for (var j = from; j < c.At.Count && j < from + 9; j++)
            {
                if (j > from && text.Tokens[c.At[j]].Comma) break;
                if (!PersianAmount.TryParse(string.Join(' ', c.At.Skip(from).Take(j - from + 1).Select(text.Word)), out var r)) { if (text.Word(c.At[j]) != "و") break; continue; }
                (best, to) = (r, j);
            }
            // («یک میلیون تومان», not «یک میلیون را»: in «بین ۵۰ تا ۲۰۰ میلیون تومان» the first has no scale)
            return best is { } b ? (b.Value, Enumerable.Range(from, Math.Min(c.At.Count, to + 2) - from).Any(j => Money.Contains(text.Word(c.At[j]))), to) : null;
        }

        // ------------------------------------------------------------- lengths of time
        // «… فوری را ظرف ۲ ساعت و موارد عادی را ظرف ۲ روز رفع کند»: one that is nowhere in the plan, and of which nothing is told
        // (what is said later of deadlines changes what the description says of them)
        if (!text.Clauses.Any(c => c.Part > 0 && c.At.Any(i => text.Word(i) is "مهلت" or "زمان" or "وقت" or "فرصت" or "معطل" || Durations(i))))
        {
            var times = steps.SelectMany(Times).Append(read.Plan.CaseDue).Where(t => !string.IsNullOrEmpty(t)).ToList();
            foreach (var d in text.Durations)
                if (clauses.FirstOrDefault(c => c.At.Contains(d.From)) is { } c && !reading.Changed(c) && !Counted(d)) yield return Said(c);
            bool Counted(SaidDuration d)
            {
                if (times.Any(t => ProcessText.SameTime(t, d.Iso)) || Day(d.Iso) is { } day && times.Any(t => Day(t) is { } its && PlanParser.SameLabel(its.Label, day.Label) && its.Shift == day.Shift)) return true;
                // («تا سه روز قبل از تاریخ شروع …. اگر تا تاریخ شروع تأیید نکرد …»: so long past the deadline, or before it)
                if (Day(d.Iso) is { } then && steps.Any(s => Day(s.Due) is { } due && PlanParser.SameLabel(due.Label, then.Label) && then.FromDeadline(due) is { } from && (s.Reminders.Any(r => PlanMoment.Of(r.At) == from) || !from.Before && s.Escalation is { } late && late.After == (from.Shift ?? "")))) return true;
                // («ارزیابی شش‌ماهه»، «یک روز تعطیل»: what something is called)
                if (d.Kind == SaidDuration.Value && (text.Word(d.To) is "روزه" or "ماهه" or "ساله" or "ساعته" or "هفتهای" || text.Word(d.To + 1) == "تعطیل")) return true;
                // («اگر مدت تأخیر بیشتر از ۱۰ روز بود»: compared; «مدت (۳ ماه، ۶ ماه)»: chosen from; «حداکثر ۳۰ روز»: how much may be entered)
                var said = ComposerText.Norm(text.Raw(d.From, d.To));
                var number = Enumerable.Range(d.From, d.To - d.From + 1).Select(i => PersianAmount.TryParse(text.Word(i), out var n) ? n.Value : (decimal?)null).FirstOrDefault(n => n is not null);
                return conditions.Any(x => x.Value is { } v && (ComposerText.ContainsWords(v, said) || ComposerText.ContainsWords(said, v) || PersianAmount.TryParse(v, out var its) && (its.Value == number || ComposerText.Words(v) is [_, "روز"] && ProcessText.SameTime($"P{its.Value:0}D", d.Iso))))
                    || reading.Passages.SelectMany(p => p.Labels).Any(l => l.From <= d.To && l.To >= d.From || number is { } n && (l.Min == n || l.Max == n) || l.Options.Prepend(l.Label).Any(o => ComposerText.ContainsWords(o, said)))
                    || read.Notes.Concat(reading.Remarks).Concat(reading.Idle()).Any(n => ComposerText.ContainsWords(n, said));
            }
        }
        PlanMoment? Day(string? time) => PlanMoment.Of(time) ?? PlanMoment.Of(reading.Moments.Of(time));
        // every time a step holds, and those the text says from its beginning («یادآوری بعد از ۲ روز و اگر تا ۴ روز …»)
        IEnumerable<string?> Times(PlanStep s)
        {
            foreach (var t in new[] { s.Due, s.Wait, s.Escalation?.After, Both(s.Due, s.Escalation?.After) }) yield return t;
            foreach (var r in s.Reminders)
            {
                yield return r.At;
                yield return r.Every;
                if (PlanMoment.Of(r.At) is not { Label: PlanMoment.Deadline } of) continue;
                yield return of.Shift;
                yield return Both(s.Due, of.Shift);
                if (Day(s.Due) is { } due) yield return new PlanMoment(due.Label, of.Shift, of.Before).ToString();
            }
        }
        static string? Both(string? one, string? other) => IsoDuration.TryParse(one, out var x) && IsoDuration.TryParse(other, out var y) && !x.IsZero && !y.IsZero ? $"PT{Math.Round((x.Approximate + y.Approximate).TotalHours)}H" : null;

        // ------------------------------------------------------------- words that change how the work goes
        foreach (var c in clauses)
        {
            // (what the person said later changes what the description says there)
            if (reading.Changed(c)) continue;
            // «… البته وقتی کارپردازان کالا را تحویل دادند»: somebody who is in no step
            if (c is { IsTime: true, IsCondition: false } && reading.Who(c).Where(w => w.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs or ActorKinds.System)).ToList() is { Count: > 0 } named && !named.Any(w => read.Steps.Any(s => s.Step.Actor is { } a && ReadingPlanner.Alike(a, w.Actor) || s.Step.Notice?.To is { } t && ReadingPlanner.Alike(t, w.Actor)))) { yield return Said(c); continue; }
            // «… و بقیه را معاون شعبه»: another way of a decision
            if (!c.IsCondition && !c.Otherwise && c.At.Count > 2 && c.At.FindIndex(i => text.Word(i) is "بقیه" or "مابقی" or "سایرین") is >= 0 and <= 2 and var rest && text.Word(c.At[Math.Min(rest + 1, c.At.Count - 1)]) is "را" or "هم" or "با"
                && (!steps.Any(s => s.OnlyIf is not null || s.Branches.Count > 0) || reading.Passages.Any(p => p is { When: null, Otherwise: false, Inline: false } && p.Clauses.Any(x => x.Index == c.Index)))) { yield return Said(c); continue; }
            // «هم‌زمان …»
            // (messages go out at once anyway)
            if (c.At.Any(i => text.Starts(i, Lexicon.Together) > 0 && text.Word(i) is not "با") && !c.At.Any(i => Lexicon.Inform.Contains(text.Word(i))) && steps.All(s => s.Kind != StepKinds.Parallel)) { yield return Said(c); continue; }
            // «در غیر این صورت …»: another way, or what is done past a refusal
            if (c.Otherwise && reading.Passages.Where(p => p.Clauses.Any(x => x.Index == c.Index)).ToList() is { Count: > 0 } other && !other.Any(p => p.Otherwise || p.Act is Act.Reject or Act.Exempt or Act.End) && !reading.AfterNo(c)) { yield return Said(c); continue; }
            // «برای مبالغ کمتر از … لازم نیست»
            if (c.At.FindIndex(i => text.Starts(i, Needless) > 0) is >= 0 and var need && (c.At.Skip(need).Any(i => Lexicon.Negative.Contains(text.Word(i))) || text.Word(c.At[need]) is "معاف" or "بدون" or "مستثنی" or "مستثنا")
                && !steps.Any(s => s.OnlyIf is not null || s.Branches.Count > 0)) { yield return Said(c); continue; }
            // «اگر رد شد …»: something becomes of it
            if (c.IsCondition && reading.SaidNo(c) && !reading.Outsider(c) && !reading.Passages.Any(p => p.Act == Act.Escalate && p.When == c) && !(steps.Any(s => s.Escalation is not null) && text.Clauses.Any(x => x.IsCondition && x.Sentence == c.Sentence && reading.Late(x))) && !steps.Any(s => s.OnReject is not null) && !conditions.Any(x => x.Outcome is not null || x.Text == Said(c))) yield return Said(c);
        }
        // «… درخواست رد و دلیلش پیامک می‌شود»: it is refused there, and nothing of the plan ends or goes back
        if (!steps.Any(s => s.Kind == StepKinds.End || s.OnReject is not null || s.Escalation is { Action: "end" }) && !conditions.Any(x => x.Outcome is not null)
            && clauses.FirstOrDefault(c => !c.IsCondition && !reading.Changed(c) && c.At.Any(i => text.Word(i) is "رد" or "مردود" or "مختومه" or "منتفی") && !c.At.Any(i => Lexicon.Approve.Contains(text.Word(i))) && text.Word(c.At[^1]) is "شود" or "میشود" or "گردد" or "میگردد" or "بشود" or "میشه" or "بشه" or "شد" or "است") is { } refused) yield return Said(refused);
        foreach (var words in reading.Unplaced) yield return words;
        // «رئیس شعبه تأیید می‌کند، بیشتر از ۵ روز | مدیر منابع انسانی»: somebody of the organisation who does something and is in no step
        List<PlanActor> people = [.. steps.SelectMany(s => s.Everybody()).Concat(reading.Passages.Where(p => p.Act == Act.Start).SelectMany(p => p.Who).Select(w => w.Actor)).SelectMany(a => (a.Or ?? []).Prepend(a))];
        bool Somewhere(PlanActor a) => people.Any(p => ReadingPlanner.Alike(p, a) || (ComposerText.Words(p.Name ?? p.Text), ComposerText.Words(a.Name ?? a.Text)) is var (x, y) && (x.All(y.Contains) || y.All(x.Contains)));
        foreach (var c in clauses.Where(c => c is { IsCondition: false, IsTime: false } && (c.HasVerb || c.Inline) && !reading.Changed(c)))
            if (reading.Everyone(c).Any(a => !a.Guess && a.Actor.Kind is ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group or ActorKinds.Person && (a.Part is SaidActor.Subject or SaidActor.By || a.Part == SaidActor.Of && c is { Inline: true, HasVerb: false } && a.To >= c.At[^1] - 1) && !Somewhere(a.Actor))) yield return Said(c);

        // «چاپ کارت با متصدی است و تعمیر دستگاه | با مسئول شبکه»: whose it is, without its verb
        foreach (var c in clauses.Where(c => c is { IsCondition: false, IsTime: false, HasVerb: false, Inline: false, At.Count: > 2 } && !reading.Changed(c) && !text.Tokens[c.At[^1]].InParens))
            if (reading.WhoseWork(c) is { Actor.Kind: ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group or ActorKinds.Person } a && !Somewhere(a.Actor)) yield return Said(c);

        // ------------------------------------------------------------- information
        // «کارمند درخواست را با … ثبت می‌کند»: with what
        if (reading.Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person) is { Labels.Count: 0, Clauses.Count: > 0 } start && start.Clauses.FirstOrDefault(c => c.HasVerb && c.At.FindIndex(i => text.Word(i) == "را") is > 0 and var ra && c.At.FindIndex(ra, i => text.Word(i) == "با") is > 0 and var with && with + 2 < c.At.Count) is { } bare) yield return Said(bare);
        // «… (شماره دستگاه، نوع خرابی، شرح)»: a list of information of which nothing is entered, chosen from or asked
        var known = reading.Passages.SelectMany(p => p.Labels).SelectMany(l => l.Options.Prepend(l.Label).Concat((l.Columns ?? []).Select(x => x.Label))).Concat(steps.SelectMany(s => s.Fills)).Select(ComposerText.Norm).ToHashSet(StringComparer.Ordinal);
        foreach (var c in clauses.Where(c => !reading.Changed(c)))
        {
            var inside = c.At.Where(i => text.Tokens[i].InParens).ToList();
            if (inside.Count < 3 || !inside.Skip(1).Any(i => text.Tokens[i].Comma)) continue;
            var items = LabelReader.List(text, inside, within: true);
            // «رأی صادر می‌کند (تبرئه، تذکر، توبیخ)»: choices of nothing the plan enters
            if (c.HasVerb && LabelReader.Options(text, inside) is { Count: >= 3 } ways && ways.All(o => ComposerText.Words(o).Length <= 3) && !ways.Any(o => known.Contains(ComposerText.Norm(o)) || known.Any(k => ComposerText.ContainsWords(k, o)))) { yield return Said(c); continue; }
            if (items.Count >= 2 && items.Any(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) && !items.Any(l => known.Contains(ComposerText.Norm(l.Label)))) yield return Said(c);
        }
        // «خودرو و راننده را مشخص می‌کند»: something is written down there, and nothing is
        foreach (var p in reading.Passages.Where(p => p is { Act: Act.Work or Act.Start, Labels.Count: 0 } && p.Clauses.All(c => c.Part == 0 && !reading.Changed(c))))
            foreach (var c in p.Clauses.Where(c => c.HasVerb && !reading.SaysNothing(c) && reading.VerbNoun(c) is "مشخص" or "تعیین" or "بارگذاری" or "پیوست" or "درج" or "وارد"))
                if (c.At.FindIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens) is > 0 and var ra1 && text.Word(c.At[ra1 - 1]) is not ("درخواست" or "فرم" or "پرونده" or "تکلیف" or "موضوع" or "ان" or "این" or "کار" or "تقاضا" or "نتیجه")) { yield return Said(c); break; }
        // «نام دوره و تاریخ مورد نظرش را انتخاب می‌کند»: each thing written down is some information of the plan
        // (without what only says when: «یک ماه قبل از انقضا»)
        foreach (var c in clauses.Where(c => c.HasVerb && !reading.Changed(c) && Enters(c)).Select(c => reading.Passages.SelectMany(p => p.Clauses).FirstOrDefault(x => x.Index == c.Index && x.At.Count > 2) ?? c))
        {
            var ra2 = c.At.FindLastIndex(i => text.Word(i) == "را" && !text.Tokens[i].InParens);
            // («پیش‌نویس قرارداد را با موضوع، متن و … وارد می‌کند»: what it is entered with says it)
            // («فاکتور را ثبت می‌کند: شماره، مبلغ»: what the list after it says of it)
            if (ra2 <= 0 || c.At.Skip(ra2 + 1).Take(3).Any(i => text.Word(i) == "با") || c.At.Skip(ra2 + 1).Any(i => text.Tokens[i].Colon) && reading.Passages.SelectMany(p => p.Labels).Any(l => l.From > c.At[ra2] && c.At.Contains(l.From))) continue;
            var said = reading.Who(c).Where(w => c.At.Contains(w.To) && c.At.IndexOf(w.To) < ra2).Select(w => c.At.IndexOf(w.To) + 1).DefaultIfEmpty(0).Max();
            while (said < ra2 && text.Starts(c.At[said], Lexicon.Leads) is > 0 and var opens) said += opens;
            // («سند را بررسی و | نظرش را ثبت می‌کند»)
            if (Enumerable.Range(said, ra2 - said).LastOrDefault(k => text.Word(c.At[k]) == "را" && !text.Tokens[c.At[k]].InParens, -1) is >= 0 and var other && Enumerable.Range(other, ra2 - other).FirstOrDefault(k => text.Word(c.At[k]) == "و", -1) is > 0 and var past) said = past + 1;
            foreach (var l in LabelReader.List(text, [.. c.At.Skip(said).Take(ra2 - said)]).Where(l => ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is { Length: > 0 and <= 6 } w && Lexicon.IsData(w) && !(w.Length == 1 && Lexicon.Things.Contains(w[0])) && w[0] is not ("نتیجه" or "گزارش" or "مراتب" or "اطلاعات" or "مدارک" or "موارد") && w is not ["متن"]
                // (why somebody refuses is asked of everybody who does; what a later instruction speaks of may have gone)
                && !(w[0] is "علت" or "دلیل" && reading.Remarks.Contains(ProcessReading.ReasonAsked)) && !text.Clauses.Any(x => x.Part > 0 && x.At.Any(i => ProcessText.SameWord(text.Word(i), w[^1])))))
                if (!Kept(l.Label)) { yield return Said(c); break; }
        }
        bool Enters(Clause c) => reading.VerbNoun(c) is "ثبت" or "وارد" or "درج" or "انتخاب" or "بارگذاری" or "پیوست" or "ضمیمه" or "مشخص" or "تعیین" or "اضافه" or "براورد" or "تخمین" or "اعلام" or "محاسبه" or "یادداشت" || c.At.Any(i => text.Word(i) is "نویسد" or "مینویسد" or "بنویسد" or "نویسه" or "مینویسه" or "بنویسه" or "نویسند" or "مینویسند" or "بنویسند");
        bool Kept(string label)
        {
            var telling = ComposerText.Words(label).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w) && w.Length > 1).ToList();
            return telling.Count == 0 || known.Any(k => ComposerText.Words(k).Select(Lexicon.Read).ToList() is var its && telling.Count(w => its.Any(x => ProcessText.SameWord(x, w))) * 2 >= telling.Count);
        }
        // («رئیس شعبه» is no information, nor is what still holds a verb, nor «صبح تحویلدار موجودی صندوق»، «پایان قرارداد مشخصات ملک»: words before the thing itself)
        foreach (var l in reading.Passages.SelectMany(p => p.Labels).Where(l => l is { YesNo: false, Person: false }))
            if (ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is { Length: >= 3 } called && !Lexicon.IsData(called) && called.Skip(1).Any(w => w is "مشخصات" or "نام" or "تاریخ" or "مبلغ" or "شماره" or "موجودی" || Lexicon.TitleHeads.Contains(w) || w == "تحویلدار") && called[0] is not ("نظر" or "نتیجه" or "تایید" or "جمع" or "مجموع" or "کل" or "میزان" or "اخرین" or "اولین" or "حداقل" or "حداکثر") || reading.IsSomebody(l.Label) || ComposerText.Words(l.Label) is { Length: > 1 } words && (words[0] is "که" or "باید" or "اگر" || words[0] == "تا" && words[1] is not ("تاریخ" or "ساعت") || words[^1] is "باید" or "که" or "تا" or "اگر" || words.Any(w => Lexicon.Continuous.Contains(w)))) yield return l.Label;
    }
}
