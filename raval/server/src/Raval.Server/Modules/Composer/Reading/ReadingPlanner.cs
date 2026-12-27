using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>A step made from the text and the passage it was made from.</summary>
internal sealed record ReadStep(PlanStep Step, Passage Passage, SaidCondition? When);

/// <summary>
/// The plan the text itself gives (docs/spec/COMPOSER.md §2.1): every passage a step — who does it, under its condition, by
/// its deadline, entering what it says —, conditions over one piece of information the branches of a decision, work said to
/// be done together the branches of a parallel step, rejections and escalations put on the step they are about. Nothing is
/// added that the text does not say, except where a condition asks for a fact nobody is said to enter: then someone does,
/// and a note says so.
/// </summary>
internal sealed partial class ReadingPlanner
{
    private readonly ProcessReading _reading;
    private readonly List<SaidLabel> _labels = [];
    private readonly List<ReadStep> _steps = [];
    private int _n;

    public ComposerPlan Plan { get; } = new();
    public IReadOnlyList<ReadStep> Steps => _steps;
    /// <summary>What was decided where the text left something open, for the person.</summary>
    public List<string> Notes { get; } = [];
    /// <summary>What makes it uncertain that the text was understood, in words of the text: work without a name, somebody nobody named, a
    /// condition on something nobody was said to find out, words that changed nothing in the plan. Such a plan is shown, and a
    /// model is asked too where there is one.</summary>
    public List<string> Doubts { get; } = [];
    /// <summary>Clauses that change nothing because the plan has what they say already.</summary>
    public HashSet<int> Settled { get; } = [];
    private void Doubt(string? about) { if (about is { Length: > 0 } && !Doubts.Contains(about)) Doubts.Add(about); }

    private readonly List<Passage> _skipped = [];
    /// <summary>Clauses of the description that are in no step: missed by the reading, or a step too unclear to make.</summary>
    public List<Clause> Unread => [.. _reading.Unread().Concat(_skipped.SelectMany(p => p.Clauses).Where(c => c.At.Count >= 3)).DistinctBy(c => c.Index).OrderBy(c => c.Index)];
    /// <summary>The words of the text for whoever starts the case, when they are not simply the applicant («کارشناس منابع انسانی»).</summary>
    public string? Starter { get; }

    /// <summary>The ids of the steps by where the text says them (<see cref="Place"/>), those of the earlier reading kept.</summary>
    public Dictionary<string, string> Ids { get; }

    private ReadingPlanner(ProcessReading reading, IReadOnlyDictionary<string, string>? ids)
    {
        _reading = reading;
        Ids = ids is null ? new(StringComparer.Ordinal) : new(ids, StringComparer.Ordinal);
        var start = reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
        if (start is not null)
        {
            _labels.AddRange(start.Labels);
            if (start.Who.FirstOrDefault()?.Actor is { Kind: not ActorKinds.Initiator } who) Starter = who.Unit is null ? who.Name ?? who.Text : who.Text;
        }
        Plan.Name = ProcessName.Clean(reading.GivenName ?? Title()) ?? "";
        Plan.CaseDue = reading.CaseDue;
        Build();
        Rejections();
        Exemptions();
        EitherWay();
        Again();
        Escalations();
        InPlaceOf();
        Redundant();
        Over(Plan.Steps);
        Straight();
        Sooner();
        Choices();
        Halves();
        Beside();
        Answered();
        Amend();
        Found();
        Renumber();
        Notes.AddRange(reading.Remarks);
        if (reading.Told) Doubt(reading.Text.Raw(0, Math.Min(reading.Text.Tokens.Count, 12) - 1));
        foreach (var said in reading.Unsure) Doubt(said);
        foreach (var c in reading.Silent().Where(c => !_sayers.Contains(c.Index))) Doubt(reading.Text.Raw(c.At));
        foreach (var words in SecondLook.Doubts(reading, this)) Doubt(words);
        foreach (var told in reading.Untold)
            Notes.Add($"شرح می‌گوید هنگام رد، {(told.Toward is { } whom ? $"به «{PersianText.Clean(whom.Text)}»" : "")} هم خبر داده شود. برای این حالت پیام جدا گذاشته نشد: پرونده برمی‌گردد و گیرندهٔ آن در کارتابل خود می‌بیند.".Replace("  ", " ", StringComparison.Ordinal));
        // «برای مبالغ بالای …» where two amounts were entered: which of them was taken is told
        var amounts = _labels.Where(l => !l.YesNo && LabelTypes.Amount(l.Label)).Select(l => l.Label).Distinct().ToList();
        if (amounts.Count > 1)
            foreach (var c in TextEvidence.Conditions(PlanParser.Flatten(Plan.Steps)).Where(c => c.Field is { } f && c.Text is not null && amounts.Any(a => PlanParser.SameLabel(a, f)) && !ComposerText.Words(f).Where(w => !Lexicon.Filler.Contains(w)).All(w => ComposerText.Words(c.Text).Any(x => ProcessText.SameWord(x, w)))
                // («مبلغ پیشنهادی» of «مبلغ بخشودگی درخواستی» and «مبلغ بخشودگی پیشنهادی»: only one of them has the word)
                && !ComposerText.Words(f).Any(w => !Lexicon.Filler.Contains(w) && w is not ("مبلغ" or "مبالغ" or "هزینه" or "قیمت") && !amounts.Any(a => !PlanParser.SameLabel(a, f) && ComposerText.Words(a).Any(x => ProcessText.SameWord(x, w))) && ComposerText.Words(c.Text).Any(x => ProcessText.SameWord(x, w)))).DistinctBy(c => c.Text))
                Notes.Add($"شرح نمی‌گوید «{c.Text}» دربارهٔ کدام مبلغ است؛ «{c.Field}» گرفته شد.");
        // («اگر مبلغ بیشتر از ۱۰ هزار دلار باشد», where no amount in that money is entered)
        foreach (var c in TextEvidence.Conditions(PlanParser.Flatten(Plan.Steps)).Where(c => c is { Field: not null, Text: not null, Value: not null, Op: ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte }).DistinctBy(c => c.Text))
            if (ComposerText.Words(c.Text!).FirstOrDefault(LabelReader.Currencies.Contains) is { } coin && !(_labels.FirstOrDefault(l => PlanParser.SameLabel(l.Label, c.Field!)) is { } held && LabelTypes.In(held, coin)))
                Notes.Add($"شرح در «{c.Text}» حد را به {coin} می‌گوید، ولی «{c.Field}» به {coin} نیست؛ عدد همان‌طور گذاشته شد. حد را به ریال بنویسید یا مبلغ به {coin} را هم در فرم بخواهید.");
        if (reading.Idle() is { Count: > 0 } idle) Notes.Add($"این جمله‌های شرح در طرح اثری نداشتند: {string.Join("؛ ", idle.Take(3).Select(s => $"«{PlanParser.Short(s, 160)}»"))}. اگر کاری از آن‌ها انتظار دارید، بگویید.");
        // (a length nobody says is the day it was written for)
        reading.Moments.Restore(Plan);
        foreach (var said in new[] { Notes, Doubts }) for (var i = 0; i < said.Count; i++) said[i] = reading.AsWritten(said[i]);
    }

    /// <summary>«می‌بیند کتاب موجود است یا نه و امانت را تأیید می‌کند»: the approval says it; a question of its own only where the text goes on about
    /// the answer.</summary>
    private void Answered()
    {
        foreach (var (step, passage, _) in _steps.Where(s => s.Step.Kind == StepKinds.Approval && s.Step.Fills.Count > 0))
            foreach (var l in passage.Labels.Where(l => l.YesNo && step.Fills.Contains(l.Label)).ToList())
            {
                if (passage.Clauses.FindIndex(c => c.At.Contains(l.From)) is not (>= 0 and var k) || k + 1 >= passage.Clauses.Count || passage.Clauses[k + 1] is not { IsCondition: false } next || next.Sentence != passage.Clauses[k].Sentence || !next.At.Any(i => Lexicon.Approve.Contains(_reading.Text.Word(i)))) continue;
                // («مشخص می‌کند که …»، «ثبت می‌کند …»: written down)
                if (passage.Clauses.Take(k + 1).Where(c => c.Sentence == next.Sentence).Any(c => c.At.Any(i => Lexicon.Enter.Contains(_reading.Text.Word(i)) || _reading.Text.Word(i) is "نویسد" or "بنویسد" or "مینویسه" or "تیک"))) continue;
                if (TextEvidence.Compared(PlanParser.Flatten(Plan.Steps)).Any(f => PlanParser.SameLabel(f, l.Label))) continue;
                step.Fills.Remove(l.Label);
                _labels.RemoveAll(x => x.YesNo && x.Label == l.Label);
            }
    }

    /// <summary>
    /// «کمیسیون برنده را انتخاب می‌کند. اگر مبلغ قرارداد بالای یک میلیارد بود …»: a number the text compares and nobody is said to enter is known to whoever
    /// just found such things out (asked for prices, estimated, chose). What was asked for («مبلغ وام» of a loan) and any other is asked at the start
    /// (<see cref="ComposerReader"/>).
    /// </summary>
    private void Found()
    {
        var entered = PlanParser.Flatten(Plan.Steps).SelectMany(s => s.Fills).Concat(_reading.Passages.Where(p => p.Act == Act.Start).SelectMany(p => p.Labels).Select(l => l.Label)).ToList();
        for (var i = 1; i < Plan.Steps.Count; i++)
            foreach (var c in TextEvidence.Conditions(PlanParser.Flatten([Plan.Steps[i]])).ToList())
            {
                if (c is not { Field: { } field, Op: ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte } || entered.Any(e => PlanParser.SameLabel(e, field))) continue;
                if (field.Any(char.IsDigit) || ComposerText.Words(field).Any(w => w is "تومان" or "ریال" or "میلیون" or "میلیارد")) continue;
                var telling = ComposerText.Words(field).Where(w => !Lexicon.Filler.Contains(w) && !Lexicon.Data.Contains(w)).ToList();
                if (telling.Count == 0 && ComposerText.Words(field) is not ["مبلغ" or "قیمت" or "هزینه"] || telling.Any(w => ComposerText.Words(Plan.Name).Any(x => ProcessText.SameWord(x, w)))) continue;
                if (Plan.Steps.Take(i).Select(s => _steps.Find(x => x.Step == s)).LastOrDefault(s => s is { Step: { Kind: StepKinds.Task, OnlyIf: null } } && s.Passage.Words.Any(w => Lexicon.Finds.Contains(_reading.Text.Word(w)))) is not { } finder) continue;
                var value = ComposerText.Words(c.Value);
                finder.Step.Fills.Add(field);
                finder.Passage.Labels.Add(new SaidLabel(field, [], null, false, -1, -1, Unit: value.Any(w => w is "تومان" or "تومن" or "ریال" or "میلیون" or "میلیارد") ? "تومان" : value.FirstOrDefault(Lexicon.Counted.Contains) ?? "عدد"));
                _labels.Add(finder.Passage.Labels[^1]);
                entered.Add(field);
                Notes.Add($"شرح نمی‌گوید چه کسی «{field}» را وارد می‌کند؛ در مرحلهٔ «{finder.Step.Name}» پرسیده می‌شود.");
            }
    }

    /// <summary>«حد ۳۰۰ میلیون تومان را بکن ۵۰۰ میلیون»: the amounts a later instruction replaced.</summary>
    private void Amend()
    {
        foreach (var (label, of, too) in _reading.Widened)
            foreach (var c in TextEvidence.Conditions(PlanParser.Flatten(Plan.Steps)).SelectMany(x => x.All.Concat(x.Any).Append(x)))
                if (c.Field is { } f && PlanParser.SameLabel(f, label) && c.Op is ConditionOps.Eq or ConditionOps.In && (c.Values.Count > 0 ? c.Values : [c.Value ?? ""]).Any(v => ComposerText.Norm(v) == ComposerText.Norm(of)))
                {
                    (c.Op, c.Values, c.Value) = (ConditionOps.In, [.. (c.Values.Count > 0 ? c.Values : [c.Value!]).Append(too).Distinct()], null);
                    c.Text = $"{label} {string.Join(" یا ", c.Values)} باشد";
                }
        if (_reading.Amounts.Count == 0) return;
        var seen = new HashSet<PlanCondition>(ReferenceEqualityComparer.Instance);
        void Condition(PlanCondition? c)
        {
            if (c is null || !seen.Add(c)) return;
            foreach (var (old, now) in _reading.Amounts)
            {
                if (c.Value is not { } value || !Compile.PersianAmount.TryParse(value, out var said) || said.Value != old) continue;
                // («به‌جای ۵۰ میلیون بگذار ۱۰۰ میلیون»: in what the first was in)
                var unit = ComposerText.Words(now).Any(w => w is "تومان" or "ریال") ? null : ComposerText.Words(value).FirstOrDefault(w => w is "تومان" or "ریال");
                var next = unit is null ? now : now + " " + unit;
                c.Text = c.Text?.Replace(value, next, StringComparison.Ordinal);
                c.Value = next;
            }
            foreach (var x in c.All.Concat(c.Any)) Condition(x);
        }
        foreach (var s in PlanParser.Flatten(Plan.Steps))
        {
            Condition(s.OnlyIf);
            foreach (var b in s.Branches) Condition(b.When);
        }
    }

    /// <summary>The plan, or null when the text does not say who does what well enough to build one.</summary>
    public static ReadingPlanner? Make(ProcessReading reading, IReadOnlyDictionary<string, string>? ids = null)
    {
        var said = reading.Passages.Where(p => p.Person).ToList();
        var known = said.Count(p => p.Who.Count > 0) + (reading.Passages.Any(p => p.Act == Act.Start) ? 1 : 0);
        // passages nobody is named in are words the rules could not read, or work that is asked about
        // («قیمت استعلام می‌شود. قرارداد بسته می‌شود. کالا تحویل گرفته می‌شود»: said of each what is done)
        bool Clear(Passage p) => reading.Stages || p.Clauses is [{ HasVerb: true, At.Count: <= 10 } c] && c.At.Any(i => Lexicon.Work.Contains(reading.Text.Word(i)) || Lexicon.WorkToo.Contains(reading.Text.Word(i)) || Lexicon.Approve.Contains(reading.Text.Word(i)));
        if (known == 0 || said.Count(p => p.Who.Count == 0 && !Clear(p)) > known + 1) return null;
        var planner = new ReadingPlanner(reading, ids);
        planner.Clamp(PlanParser.MaxSteps);
        return planner._steps.Any(s => s.Step.Kind is StepKinds.Task or StepKinds.Approval) ? planner : null;
    }

    /// <summary>
    /// A text of more steps than a plan holds (<see cref="PlanParser.MaxSteps"/>, as a model's answer): its first steps in the plan's order,
    /// the passages of the others read as no step (unread: where there is a model it reads the text too), and a note. A decision or a
    /// parallel step goes with the steps of its ways when none of them has room. Every step costs the compiler lookups in the directory.
    /// </summary>
    private void Clamp(int max)
    {
        if (PlanParser.Flatten(Plan.Steps).Count() <= max) return;
        var dropped = new HashSet<PlanStep>(ReferenceEqualityComparer.Instance);
        int Keep(List<PlanStep> steps, int room)
        {
            for (var i = 0; i < steps.Count; i++)
            {
                if (room == 0 || room == 1 && steps[i].Branches.Count > 0)
                {
                    dropped.UnionWith(PlanParser.Flatten(steps.Skip(i)));
                    steps.RemoveRange(i, steps.Count - i);
                    return 0;
                }
                room--;
                foreach (var b in steps[i].Branches) room = Keep(b.Steps, room);
            }
            return room;
        }
        Keep(Plan.Steps, max);
        foreach (var gone in _steps.Where(s => dropped.Contains(s.Step)).ToList())
        {
            _steps.Remove(gone);
            if (!_steps.Any(s => s.Passage == gone.Passage) && !_skipped.Contains(gone.Passage)) _skipped.Add(gone.Passage);
        }
        var most = PersianText.ToPersianDigits(max.ToString(global::System.Globalization.CultureInfo.InvariantCulture));
        Notes.Add($"شرح بیش از {most} مرحله دارد؛ فقط {most} مرحلهٔ نخست ساخته شد و بقیهٔ آن در فرایند نیامد. فرایند را در چند فرایند کوچک‌تر بسازید.");
    }

    private string NextId() => "s" + ++_n;

    /// <summary>«دربارهٔ شیء تصمیم می‌گیرد و تصمیم نهایی را می‌نویسد»: a decision that is written, which nothing is said to refuse.</summary>
    private bool Decided(Passage p) => p.Clauses.Any(c => _reading.VerbNoun(c) == "تصمیم") && p.Labels.Any(l => ComposerText.Words(l.Label)[0] == "تصمیم" || ComposerText.Norm(l.Label).StartsWith("نتیجه تصمیم", StringComparison.Ordinal))
        && !_reading.Passages.Any(q => q.Act == Act.Reject && q.Index > p.Index && (q.Everywhere || _reading.Passages.Where(x => x.Person && x.Index < q.Index).LastOrDefault() == p)) && !_reading.Passages.Any(q => q.When is { } w && w.Index > p.Clauses[^1].Index && _reading.Refused(w));

    /// <summary>«در صورت تأیید …» after an approval whose rejection ends or returns the case says nothing more: the case is there
    /// only when it was given.</summary>
    private void Redundant()
    {
        var approvals = PlanParser.Flatten(Plan.Steps).Where(s => s.Kind == StepKinds.Approval).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var s in PlanParser.Flatten(Plan.Steps))
            if (s.OnlyIf is { Step: { } id, Outcome: "approve" } && approvals.TryGetValue(id, out var approval) && approval.OnReject != "continue") s.OnlyIf = null;
    }

    /// <summary>«قرارداد تمدید نمی‌شود و فرایند تمام می‌شود»: it ends once.</summary>
    private static void Over(List<PlanStep> steps)
    {
        for (var k = steps.Count - 1; k > 0; k--) if (steps[k] is { Kind: StepKinds.End } && steps[k - 1] is { Kind: StepKinds.End, OnlyIf: null }) steps.RemoveAt(k);
        foreach (var b in steps.SelectMany(s => s.Branches)) Over(b.Steps);
    }

    /// <summary>A step of which the text only says that the case goes to somebody.</summary>
    private bool Sent(ReadStep s) => s.Passage.Clauses.Count > 0 && s.Passage.Clauses.All(c => c.HasVerb && (_reading.VerbNoun(c) is { } noun && Lexicon.Route.Contains(noun) || c.At.Any(i => _reading.Text.Word(i) is "رود" or "برود" or "میرود" or "بره" or "میره" or "ره")));

    /// <summary>«اگر فوری بود مستقیم به مدیر پشتیبانی برود وگرنه اول کارشناس بازدید کند، بعد مدیر پشتیبانی تصمیم بگیرد»: sent straight to whoever does the step after the
    /// decision anyway, a way has nothing of its own.</summary>
    private void Straight()
    {
        // «… مستقیم به مدیر مالی می‌رود. در غیر این صورت اول مدیر مستقیم و بعد مدیر مالی تأیید می‌کند»: what they are sent for is what they do in the other way
        foreach (var d in PlanParser.Flatten(Plan.Steps).Where(s => s.Kind == StepKinds.Decision).ToList())
            foreach (var b in d.Branches)
                if (b.Steps is [{ Kind: StepKinds.Task, Fills.Count: 0, Actor: { } sent } only] && _steps.Find(s => s.Step == only) is { } routed && Sent(routed)
                    && d.Branches.Where(x => x != b).Select(x => x.Steps.LastOrDefault()).OfType<PlanStep>().FirstOrDefault(s => s is { Kind: StepKinds.Approval, Actor: { } same } && Alike(sent, same) && sent.Unit == same.Unit) is { } does)
                    (only.Kind, only.Name, only.OnReject) = (does.Kind, does.Name, does.OnReject);
        for (var k = 0; k + 1 < Plan.Steps.Count; k++)
            if (Plan.Steps[k] is { Kind: StepKinds.Decision } d && Plan.Steps[k + 1] is { Kind: StepKinds.Task or StepKinds.Approval, OnlyIf: null, Actor: { } next })
                foreach (var b in d.Branches)
                    if (b.Steps.LastOrDefault() is { Kind: StepKinds.Task, Fills.Count: 0, Due: null, Actor: { } sent } last && Alike(sent, next) && sent.Unit == next.Unit && _steps.Find(s => s.Step == last) is { } read && Sent(read))
                    {
                        b.Steps.Remove(last);
                        _steps.Remove(read);
                    }
    }

    /// <summary>
    /// Ids in the order of the plan (a step added later for a condition sits before it), references with them. A step the
    /// earlier reading had keeps its id — a later instruction adds and removes steps, and the answers about the others still
    /// belong to them —, a new one gets the next number.
    /// </summary>
    private void Renumber()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var all = PlanParser.Flatten(Plan.Steps).ToList();
        var places = Places(all);
        var next = Ids.Values.Select(v => v.Length > 1 && int.TryParse(v[1..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
        foreach (var s in all)
        {
            if (!Ids.TryGetValue(places[s], out var id)) Ids[places[s]] = id = "s" + ++next;
            map[s.Id] = id;
            s.Id = id;
        }
        string? To(string? id) => id is not null && map.TryGetValue(id, out var to) ? to : id;
        var seen = new HashSet<PlanCondition>(ReferenceEqualityComparer.Instance);
        void Condition(PlanCondition? c)
        {
            if (c is null || !seen.Add(c)) return;
            c.Step = To(c.Step);
            foreach (var x in c.All.Concat(c.Any)) Condition(x);
        }
        foreach (var s in all)
        {
            foreach (var a in s.Everybody().SelectMany(a => (a.Or ?? []).Prepend(a))) a.Step = To(a.Step);
            s.RejectTo = To(s.RejectTo);
            Condition(s.OnlyIf);
            foreach (var b in s.Branches) Condition(b.When);
        }
    }

    /// <summary>Where the text says each step: its passage's first word, and which of the passage's people it is.</summary>
    private Dictionary<PlanStep, string> Places(List<PlanStep> all)
    {
        var places = new Dictionary<PlanStep, string>(ReferenceEqualityComparer.Instance);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in all)
        {
            var passage = _steps.FirstOrDefault(x => x.Step == s)?.Passage;
            var at = passage?.Clauses.FirstOrDefault(c => c.At.Count > 0)?.At[0] ?? 0;
            var place = (s.Kind is StepKinds.Decision ? "if" : s.Kind is StepKinds.Parallel ? "all" : "at") + at;
            var key = place;
            for (var i = 2; !taken.Add(key); i++) key = place + "." + i;
            places[s] = key;
        }
        return places;
    }

    // ================================================================== steps

    /// <summary>Passages under one condition, or none.</summary>
    private sealed record Group(Clause? When, bool Otherwise, SaidCondition? Condition, List<Passage> Passages);

    private void Build()
    {
        var groups = new List<Group>();
        foreach (var p in _reading.Passages)
        {
            if (p.Act is Act.Start or Act.Reject or Act.Escalate or Act.Exempt) continue;
            if (p.Person && p.Who.Count == 0 && !_reading.Real(p)) { _skipped.Add(p); continue; }
            if (groups.LastOrDefault() is { } last && last.When == p.When && last.Otherwise == p.Otherwise && !p.Loose) { last.Passages.Add(p); continue; }
            groups.Add(new Group(p.When, p.Otherwise, null, [p]));
        }
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (group is { When: null, Otherwise: false } || (g > 0 && group.Passages[0].Loose && groups[g - 1].When == group.When && Beyond(groups, g - 1))) { Add(Plan.Steps, group.Passages, null); continue; }
            // «در صورت مثبت بودن نظر، مدیر مالی تأیید می‌کند. حسابداری پرداخت می‌کند. اگر نظر منفی بود، به مشتری خبر داده می‌شود»: what stands between the yes and
            // the no is of the yes
            if (g + 2 < groups.Count && groups[g + 1] is { When: null, Otherwise: false } between && groups[g + 2] is { When: { } no, Otherwise: false } && between.Passages.All(p => p.Person && !p.Together && !p.Words.Any(i => _reading.Text.Word(i) is "حال" or "هر")) && groups[g + 2].Passages.All(p => p.Act is Act.Notify or Act.End || p.Who.Count == 0)
                && Condition(group.When) is { OnOutcome: false, Fact: null, Condition: { Op: ConditionOps.IsTrue, Field: { } yes } } && Condition(no) is { OnOutcome: false, Fact: null, Condition: { Op: ConditionOps.IsFalse, Field: { } asked } } && PlanParser.SameLabel(yes, asked))
            {
                group = group with { Passages = [.. group.Passages, .. between.Passages] };
                Notes.Add($"«{PlanParser.Short(_reading.Text.Raw(between.Passages[0].Clauses[0].At), 80)}» فقط وقتی انجام می‌شود که «{yes}» باشد، چون شرح حالت دیگر را بعد از آن گفته است. اگر برای همهٔ پرونده‌هاست، بگویید.");
                groups.RemoveAt(g + 1);
            }
            // the conditions right after it over the same information (or «otherwise») are the other branches
            var branches = new List<Group> { group with { Condition = Condition(group.When) } };
            // «اگر قطعه لازم داشت، انبار آن را تحویل می‌دهد و اگر در انبار نبود تدارکات می‌خرد»: asked only where it was needed
            if (g > 0 && Within(groups[g - 1], branches[0]) is { } inner) branches[0] = branches[0] with { Condition = inner };
            while (g + 1 < groups.Count && (groups[g + 1].Otherwise || groups[g + 1].When is not null))
            {
                var other = groups[g + 1];
                // «… و سپس اداره مالی …» in the same sentence: past an approval said to come on top («هم»), else still under it
                if (other.When is not null && other.When == branches[^1].When)
                {
                    if (branches.Count == 1 && Beyond(groups, g)) break;
                    branches[^1].Passages.AddRange(other.Passages);
                    g++;
                    continue;
                }
                var condition = Condition(other.When);
                // «… رئیس شعبه تصمیم بگیرد که … یا …؛ اگر قرار شد به ستاد فرستاده شود …»: about what is decided under the condition before
                if (condition is { Fact: not null } && ConditionReader.Read(_reading, other.When!, [.. _labels, .. branches.SelectMany(b => b.Passages).SelectMany(p => p.Labels)]) is { Fact: null, OnOutcome: false }) break;
                if (!other.Otherwise)
                {
                    if (!Alternative(branches[^1].Condition, condition)) break;
                    // («بیشتر از ۵۰ … مدیر مالی، بیشتر از ۲۰۰ … مدیر عامل، در غیر این صورت …»: the narrower is asked first)
                    var place = Place(branches, other, condition, closed: g + 2 < groups.Count && groups[g + 2].Otherwise);
                    if (place < 0) break;
                    branches.Insert(place, other with { Condition = condition });
                    g++;
                    continue;
                }
                branches.Add(other with { Condition = condition });
                g++;
                if (other.Otherwise) break;
            }
            if (branches.Count == 1 && branches[0].Passages.All(p => p.Act != Act.End)) Add(Plan.Steps, branches[0].Passages, branches[0].Condition);
            else Decision(branches);
        }
    }

    /// <summary>The condition of a group said in the same sentence as the one before it, about what was done there («و اگر در انبار نبود»): both hold.</summary>
    private SaidCondition? Within(Group before, Group group)
    {
        if (before is not { When: { } when, Otherwise: false } || group is not { When: { } then, Condition: { Fact: { } fact, OnOutcome: false } own } || when.Sentence != then.Sentence || ComposerText.Words(fact).Length > 6
            || then.At.Select(_reading.Text.Word).SkipWhile(w => w is "و" or "ولی" or "اما" or "اگر" or "چنانچه").FirstOrDefault() is not "در") return null;
        if (Condition(when) is not { OnOutcome: false, Fact: null, Condition: { } first }) return null;
        return own with { Condition = new PlanCondition { Text = own.Condition.Text, All = [first, own.Condition] } };
    }

    /// <summary>
    /// Where among the ways of a decision another case is asked, or -1 when it is no other way but a condition of its own: a decision
    /// goes one way, so what can hold together with a case before («بیشتر از ۱۰ روز … هم»، «بیشتر از ۲۰ روز … هم») is no other way of it.
    /// </summary>
    /// <param name="closed">«در غیر این صورت …» follows.</param>
    private int Place(List<Group> branches, Group other, SaidCondition? condition, bool closed)
    {
        // («… را ثبت می‌کند، فقط اگر …»: a limit of that step alone, as what a later instruction says of it is)
        var first = other.Passages[0].Clauses.FirstOrDefault();
        var after = _reading.Text.Opens(other.When!, Lexicon.Next) || first is not null && (other.When!.Index > first.Index || _reading.Text.Opens(first, Lexicon.Next));
        var alike = other.Passages[0].Act == branches[^1].Passages[0].Act && (other.Passages[0].Act == Act.Approve || _reading.SameVerb(other.Passages[0], branches[^1].Passages[0]));
        // «… هم تأیید می‌کند. سپس اگر … وگرنه …»: a decision of its own
        if (after && closed) return -1;
        var place = branches.Count;
        for (var i = branches.Count - 1; i >= 0; i--)
        {
            if (branches[i].Condition is not { } before || condition is null) continue;
            switch (Compile.ConditionRanges.Of(before.Condition, condition.Condition))
            {
                case Compile.ConditionRelation.Unknown or Compile.ConditionRelation.Apart: break;
                // «تا ۱۰۰ میلیون رئیس شعبه، تا ۵۰۰ میلیون مدیر مالی»: what is left of the case before
                case Compile.ConditionRelation.Narrower when !after && (alike || closed) && !Additive(other): break;
                case Compile.ConditionRelation.Wider when !after && closed && !Additive(other): place = i; break;
                default: return -1;
            }
        }
        return place;
    }

    /// <summary>What «و بعد …» says after this group is of every case: the approval before it was one more («هم»), or a gate of the larger amounts
    /// alone («اگر مبلغ بیشتر از ۵۰ میلیون بود رئیس شعبه تأیید کند و بعد اداره مالی پول را برگرداند»: the rest would come to nothing).</summary>
    private bool Beyond(List<Group> groups, int g)
    {
        if (Additive(groups[g])) return true;
        if (g + 1 >= groups.Count || !groups[g + 1].Passages[0].Loose || groups[g].Otherwise || groups[g].Passages.Any(p => p.Act != Act.Approve) || groups[g + 1].Passages.Any(p => p.Act == Act.End)) return false;
        if (Condition(groups[g].When) is not { OnOutcome: false, Fact: null, Condition: { Op: ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte } } amount) return false;
        if (groups[g + 1].Passages.SelectMany(p => p.Who).Any(w => groups[g].Passages.SelectMany(p => p.Who).Any(a => Alike(a.Actor, w.Actor) || w.Actor.Kind == ActorKinds.SameAs))) return false;
        if (groups.Skip(g + 2).Any(x => x.Otherwise || x.When is not null && Alternative(amount, Condition(x.When)))) return false;
        var told = $"شرح نمی‌گوید «{PlanParser.Short(_reading.Text.Raw(groups[g + 1].Passages[0].Clauses[0].At), 80)}» فقط در همین حالت است؛ برای همهٔ پرونده‌ها گذاشته شد.";
        if (!Notes.Contains(told)) Notes.Add(told);
        return true;
    }

    /// <summary>«اگر … باشد مدیر بالاتر هم تأیید می‌کند»: one more on the way everyone goes.</summary>
    private bool Additive(Group group) => group.Passages.All(p => p.Person) && group.Passages.Any(p => p.Words.Any(i => _reading.Text.Word(i) is "هم" or "نیز" or "علاوه"));

    private SaidCondition? Condition(Clause? when) => when is null ? null : ConditionReader.Read(_reading, when, _labels);

    /// <summary>Two conditions of which one holds: over the same information, or a fact and its opposite.</summary>
    private static bool Alternative(SaidCondition? a, SaidCondition? b)
    {
        if (a is null || b is null || a.OnOutcome || b.OnOutcome) return false;
        if (a.Fact is null && b.Fact is null) return Field(a.Condition) is { } f && Field(b.Condition) is { } g && PlanParser.SameLabel(f, g) || Exclusive(a.Condition, b.Condition);
        // a fact beside a yes/no already asked is its opposite («اگر آمده بود … ولی اگر مراجعه نکرده بود»); beside a choice or an
        // amount it is something else
        if (a.Fact is null || b.Fact is null) return (a.Fact is null ? a : b).Condition.Op is ConditionOps.IsTrue or ConditionOps.IsFalse && a.Condition.Op != b.Condition.Op;
        // two facts, one of them «no»: about one thing when they share a word, or the second says little of its own («اگر نبود»)
        if (a.Negative == b.Negative) return false;
        HashSet<string> Telling(string fact) => [.. ComposerText.Words(fact).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Done.Contains(w))];
        var (x, y) = (Telling(a.Fact), Telling(b.Fact));
        // («اگر قطعه لازم داشت … و اگر در انبار نبود …»: where it is, is a question of its own)
        var said = ComposerText.Words(b.Fact).Select(Lexicon.Read).ToList();
        if (said.IndexOf("در") is >= 0 and var where && where + 1 < said.Count && y.Contains(said[where + 1]) && !x.Any(w => ProcessText.SameWord(w, said[where + 1]))) return false;
        return y.Count <= 1 || x.Any(w => y.Any(v => ProcessText.SameWord(w, v)));
    }

    /// <summary>Two conditions that cannot both hold: another choice of the same information, or a yes and a no.</summary>
    private static bool Exclusive(PlanCondition a, PlanCondition b)
    {
        List<PlanCondition> Parts(PlanCondition c) => c.All.Count > 0 ? c.All : [c];
        static HashSet<string> Values(PlanCondition c) => [.. (c.Value is { } v ? c.Values.Append(v) : c.Values).Select(ComposerText.Norm)];
        return Parts(a).Any(x => Parts(b).Any(y => x.Field is { } f && y.Field is { } g && PlanParser.SameLabel(f, g)
            && (x.Op is ConditionOps.IsTrue && y.Op is ConditionOps.IsFalse || x.Op is ConditionOps.IsFalse && y.Op is ConditionOps.IsTrue
                || x.Op is ConditionOps.Eq or ConditionOps.In && y.Op is ConditionOps.Eq or ConditionOps.In && !Values(x).Overlaps(Values(y)))));
    }

    /// <summary>
    /// «محصول تسهیلاتی را کمیته تصویب می‌کند، محصول سپرده‌ای را مدیر مالی و …»: steps one after another, each for another choice of the same
    /// information, are the branches of one decision.
    /// </summary>
    private void Choices()
    {
        for (var i = 0; i < Plan.Steps.Count; i++)
        {
            bool Of(PlanStep s, string? field) => s.Kind is StepKinds.Task or StepKinds.Approval && s.OnlyIf is { Field: { } f } on && (on is { Op: ConditionOps.Eq, Value: not null } || on is { Op: ConditionOps.In, Values.Count: > 0 }) && (field is null || PlanParser.SameLabel(f, field));
            if (!Of(Plan.Steps[i], null)) continue;
            var label = Plan.Steps[i].OnlyIf!.Field!;
            var run = Plan.Steps.Skip(i).TakeWhile(s => Of(s, label)).ToList();
            var values = run.SelectMany(s => s.OnlyIf!.Op == ConditionOps.In ? s.OnlyIf.Values : [s.OnlyIf.Value!]).Select(ComposerText.Norm).ToList();
            if (run.Count < 2 || values.Distinct().Count() < values.Count) continue;
            var step = new PlanStep { Id = NextId(), Kind = StepKinds.Decision, Name = PlanParser.Short(label, 60) + "؟" };
            foreach (var s in run) { step.Branches.Add(new PlanBranch { When = s.OnlyIf, Name = BranchName(s.OnlyIf), Steps = [s] }); s.OnlyIf = null; }
            Plan.Steps.RemoveRange(i, run.Count);
            Plan.Steps.Insert(i, step);
            if (_steps.FirstOrDefault(x => x.Step == run[0]) is { } first) _steps.Insert(_steps.IndexOf(first), new ReadStep(step, first.Passage, null));
        }
    }

    /// <summary>
    /// «اصلاح اسناد تا ۵۰ میلیون را مدیر مستقیم و بالاتر از آن را مدیر مالی تأیید کند»: two steps one after another, one for what is not
    /// the other's, are the branches of one decision.
    /// </summary>
    private void Halves()
    {
        for (var i = 0; i + 1 < Plan.Steps.Count; i++)
        {
            var (a, b) = (Plan.Steps[i], Plan.Steps[i + 1]);
            if (a.Kind is not (StepKinds.Task or StepKinds.Approval) || b.Kind is not (StepKinds.Task or StepKinds.Approval) || a.OnlyIf is not { Field: { } f, Value: { } v } first || b.OnlyIf is not { Field: { } g, Value: { } w } second || !PlanParser.SameLabel(f, g)) continue;
            if (!Compile.PersianAmount.TryParse(v, out var x) || !Compile.PersianAmount.TryParse(w, out var y) || x.Value != y.Value) continue;
            if ((first.Op, second.Op) is not ((ConditionOps.Lte, ConditionOps.Gt) or (ConditionOps.Gt, ConditionOps.Lte) or (ConditionOps.Lt, ConditionOps.Gte) or (ConditionOps.Gte, ConditionOps.Lt) or (ConditionOps.Lt, ConditionOps.Gt) or (ConditionOps.Gt, ConditionOps.Lt))) continue;
            var step = new PlanStep { Id = NextId(), Kind = StepKinds.Decision, Name = PlanParser.Short(f, 60) + "؟" };
            // (the amount itself is with «not more than» when the text gives it to neither)
            step.Branches.Add(new PlanBranch { When = first, Name = Limit(first), Steps = [a] });
            step.Branches.Add(new PlanBranch { Otherwise = true, Name = Limit(second), Steps = [b] });
            a.OnlyIf = b.OnlyIf = null;
            Plan.Steps.RemoveRange(i, 2);
            Plan.Steps.Insert(i, step);
            if (_steps.FirstOrDefault(s => s.Step == a) is { } made) _steps.Insert(_steps.IndexOf(made), new ReadStep(step, made.Passage, null));
        }

        static string Limit(PlanCondition c) => PlanParser.Short((c.Op is ConditionOps.Gt ? "بیش از " : c.Op is ConditionOps.Gte ? "از " : c.Op is ConditionOps.Lt ? "کمتر از " : "تا ") + c.Value, 60) ?? "";
    }

    /// <summary>
    /// «اگر وسیلهٔ سفر هواپیما بود واحد تدارکات بلیت تهیه می‌کند. هم‌زمان امور مالی علی‌الحساب را پرداخت می‌کند»: what goes on at the same time as a step that not every
    /// case has; two that every case has are put together where they are added.
    /// </summary>
    private void Beside()
    {
        for (var i = 1; i < Plan.Steps.Count; i++)
        {
            var (a, b) = (Plan.Steps[i - 1], Plan.Steps[i]);
            if (b.Kind is not (StepKinds.Task or StepKinds.Approval) || b.OnlyIf is not null || a.OnlyIf is null || a.Kind is not (StepKinds.Task or StepKinds.Approval)) continue;
            if (_steps.FirstOrDefault(s => s.Step == a)?.Passage is not { Clauses.Count: > 0 } before || _steps.FirstOrDefault(s => s.Step == b)?.Passage is not { Clauses.Count: > 0 } now || now.Clauses[0].Sentence - before.Clauses[^1].Sentence is not (0 or 1)) continue;
            var c = now.Clauses[0];
            if (c.At.Count == 0 || !Enumerable.Range(0, Math.Min(2, c.At.Count)).Any(k => (k == 0 || _reading.Text.Word(c.At[0]) == "و") && _reading.Text.Starts(c.At[k], Lexicon.Together) > 0)) continue;
            var step = new PlanStep { Id = NextId(), Kind = StepKinds.Parallel, Name = "کارهای هم‌زمان" };
            foreach (var s in new[] { a, b }) step.Branches.Add(new PlanBranch { Name = PlanParser.Short(s.Name, 60), Steps = [s] });
            Plan.Steps.RemoveRange(i - 1, 2);
            Plan.Steps.Insert(i - 1, step);
            _steps.Insert(_steps.FindIndex(s => s.Step == a), new ReadStep(step, before, null));
        }
    }

    private static string? Field(PlanCondition c) => Compile.ConditionRanges.Field(c);

    /// <summary>The steps of passages done one after another (or together) in a list of the plan.</summary>
    private void Add(List<PlanStep> into, List<Passage> passages, SaidCondition? when)
    {
        for (var i = 0; i < passages.Count; i++)
        {
            var together = Along(passages, i);
            var made = together.Sum(p => Math.Max(1, p.Who.Count));
            if (made >= 2)
            {
                var split = new PlanStep { Id = NextId(), Name = "کارهای هم‌زمان", Kind = StepKinds.Parallel };
                Track(split, together[0], when);
                foreach (var p in together) foreach (var step in People(p)) split.Branches.Add(new PlanBranch { Name = PlanParser.Short(step.Name, 60), Steps = [step] });
                into.Add(Only(split, when));
                _labels.AddRange(together.SelectMany(p => p.Labels));
                i += together.Count - 1;
                continue;
            }
            foreach (var step in Make(passages[i]))
            {
                if (_steps.All(s => s.Step != step)) Track(step, passages[i], when);
                into.Add(Only(step, when, passages[i]));
            }
            _labels.AddRange(passages[i].Labels);
        }
    }

    /// <summary>The passages from here on done at the same time. «… هم‌زمان … می‌کنند. سپس … و … هم‌زمان …»: the second two after the first two.</summary>
    private List<Passage> Along(List<Passage> passages, int from)
    {
        var all = passages.Skip(from).TakeWhile(p => p.Together && p.Person).ToList();
        static int People(IEnumerable<Passage> of) => of.Sum(p => Math.Max(1, p.Who.Count));
        for (var k = 1; k < all.Count; k++)
        {
            if (all[k].Clauses.Count == 0 || all[k - 1].Clauses.Count == 0 || all[k].Clauses[0].Sentence == all[k - 1].Clauses[^1].Sentence || People(all.Take(k)) < 2 || People(all.Skip(k)) < 2) continue;
            if (_reading.Text.Opens(all[k].Clauses[0], Lexicon.Next) || _reading.Text.Says(all[k].Clauses[0].Sentence, Lexicon.Together)) return all[..k];
        }
        return all;
    }

    private void Track(PlanStep step, Passage p, SaidCondition? when) => _steps.Add(new ReadStep(step, p, when));

    /// <summary>Keeps a step to its condition.</summary>
    private PlanStep Only(PlanStep step, SaidCondition? when, Passage? p = null)
    {
        if (when is not null) step.OnlyIf = Resolve(when, step);
        PlanCondition? own = null;
        if (p is { Inline: true, Act: not Act.Exempt } && p.Clauses.FirstOrDefault(c => c.Inline) is { } clause && ConditionReader.Read(_reading, clause, _labels) is { OnOutcome: false, Fact: null } said) own = said.Condition;
        else if (p is not null) own = Among(p);
        // «برای سپرده‌های بالای یک میلیارد رئیس شعبه نرخ ترجیحی پیشنهاد می‌کند و مدیریت شعب آن را تأیید می‌کند»: what there is only then
        if (own is null && when is null && p is { When: null, Otherwise: false, Inline: false, Clauses: [{ } it, ..] } && it.At.FindIndex(i => _reading.Text.Word(i) is "ان" or "انها") is >= 0 and var that && that + 1 < it.At.Count && _reading.Text.Word(it.At[that + 1]) == "را"
            && _steps.LastOrDefault(s => s.Step != step) is { Step.OnlyIf: { Step: null } only, Passage: { Inline: true, Clauses.Count: > 0 } made } && made.Clauses[^1].Sentence == it.Sentence) own = only;
        if (own is not null) step.OnlyIf = step.OnlyIf is { } both ? (both.Field == own.Field && both.Op == own.Op && both.Value == own.Value && both.All.Count + both.Any.Count == 0 ? both : new PlanCondition { All = [both, own] }) : own;
        return step;
    }

    private static readonly string[][] For = Lexicon.Phrases("برای", "فقط برای", "تنها برای", "در مورد", "در خصوص", "فقط", "ویژه", "مخصوص");

    /// <summary>«برای صندوق‌های بزرگ تأیید مدیر امور شعب هم الزامی است»: a choice named without «اگر».</summary>
    private PlanCondition? Among(Passage p)
    {
        foreach (var c in p.Clauses)
        {
            var at = c.At.FindIndex(i => _reading.Text.Starts(i, For) > 0);
            if (at < 0) continue;
            var end = p.Who.FirstOrDefault(w => w.From > c.At[at])?.From ?? int.MaxValue;
            // «برای چک و سفته | به نامه نیازی نیست»
            var about = new Clause { At = [.. c.At.Skip(at).TakeWhile((i, k) => i < end && !(k > 1 && _reading.Text.Word(i) is "به" or "نیازی" or "لازم" or "را"))] };
            // (a question is meant only where its words are said: «فقط تو را به خدا …» asks nothing)
            if (ConditionReader.Read(_reading, about, _labels) is { OnOutcome: false, Fact: null } said
                && !(said.Condition is { Op: ConditionOps.IsTrue or ConditionOps.IsFalse, Field: { } asked } && _reading.Text.Covers(asked, about.At) < 0.3)) return said.Condition;
        }
        // «محصول تسهیلاتی را کمیته اعتباری تصویب می‌کند»: the choice as a quality of the thing
        foreach (var c in p.Clauses.Take(1))
        {
            var ra = c.At.FindIndex(i => _reading.Text.Word(i) == "را");
            if (ra is < 2 or > 6 || p.Who.Any(w => w.From < c.At[ra])) continue;
            var those = c.At.Take(ra).SkipWhile(i => _reading.Text.Starts(i, Lexicon.Leads) > 0).ToList();
            if (those.Count < 2) continue;
            static string Plain(string w) => w.EndsWith("ه", StringComparison.Ordinal) ? w[..^1] : w;
            static string Quality(IEnumerable<string> words) => string.Join(' ', words.Where(w => w is not ("ای" or "ی"))).Replace(" های", "", StringComparison.Ordinal);
            var quality = Quality(those.Skip(1).Select(_reading.Text.Word));
            var named = _labels.Where(l => l.Options.Count >= 2 && ComposerText.Words(l.Label).Any(w => ProcessText.SameWord(w, _reading.Text.Word(those[0]))))
                .SelectMany(l => l.Options.Where(o => ComposerText.Norm(o) is var n && (n == quality || n + "ی" == quality || Plain(n) + "ی" == quality || n + "ای" == quality)).Select(o => (l, o))).ToList();
            if (named is [var one]) return new PlanCondition { Text = _reading.Text.Raw(those), Field = one.l.Label, Op = ConditionOps.Eq, Value = one.o };
        }
        // «نامه‌های محرمانه را اداره بازرسی هم می‌خواند»، «املاک تجاری می‌بایست …»: only those
        foreach (var c in p.Clauses.Take(1))
        {
            var until = c.At.FindIndex(i => _reading.Text.Word(i) is "را" or "باید" or "بایست" or "می");
            var plural = c.At.FindIndex(i => _reading.Text.Word(i) is "های" or "ها" || Lexicon.Singular(_reading.Text.Word(i)) != _reading.Text.Word(i) || _reading.Text.Word(i).EndsWith("های", StringComparison.Ordinal));
            if (plural < 0 || plural > 3 || until <= plural || until > plural + 5 || p.Who.Any(w => c.At[plural] >= w.From && c.At[plural] <= w.To)) continue;
            var those = c.At.Skip(plural + 1).Take(until - plural - 1).ToList();
            var named = _labels.Where(l => l.Options.Count >= 2).SelectMany(l => l.Options.Where(o => ComposerText.Norm(_reading.Text.Raw(those)).Equals(ComposerText.Norm(o), StringComparison.Ordinal)).Select(o => (l, o))).ToList();
            if (those.Count > 0 && named is [var one]) return new PlanCondition { Text = _reading.Text.Raw([.. c.At.Skip(Math.Max(0, plural - 1)).Take(until - Math.Max(0, plural - 1))]), Field = one.l.Label, Op = ConditionOps.Eq, Value = one.o };
        }
        return null;
    }

    private PlanCondition? Resolve(SaidCondition when, PlanStep step)
    {
        if (!when.OnOutcome) return Entered(when, step);
        PlanCondition Of(PlanStep a) => new() { Text = when.Condition.Text, Step = a.Id, Outcome = when.Condition.Outcome };
        // («اگر هر دو تأیید کردند»: not one of them)
        var both = when.Condition.Outcome == "approve" && ComposerText.Words(when.Condition.Text) is var said0 && (said0.Any(w => w is "همه" or "همگی" or "هردو") || Enumerable.Range(0, Math.Max(0, said0.Length - 1)).Any(k => said0[k] == "هر" && said0[k + 1] is "دو" or "سه" or "چهار"));
        PlanCondition Any(List<PlanStep> of) => of.Count == 1 ? Of(of[0]) : both ? new PlanCondition { Text = when.Condition.Text, All = [.. of.Select(Of)] } : new PlanCondition { Text = when.Condition.Text, Any = [.. of.Select(Of)] };
        // («در صورت تأیید، کارشناس حقوقی و کارشناس اعتبارات مدارک را بررسی می‌کنند»: of the same approval for both)
        if (_outcomes.TryGetValue(when.Condition, out var same)) return Any(same);
        var approval = LastApproval();
        // «بررسی می‌کند و اگر ایراد داشت، پرونده بسته می‌شود»، «آن را بررسی می‌کند. در صورت تأیید …»: whoever looked at it last decides
        if (Placed().LastOrDefault(s => s.Step != step && s.Step.Kind is StepKinds.Task or StepKinds.Approval) is { Step.Kind: StepKinds.Task } decides && (Looks(decides) || Answers(decides) || approval is null && when.Condition.Outcome == "reject"))
        {
            // («سرپرست ظرف یک روز پاسخ می‌دهد. در صورت موافقت، …»: the answer is that itself)
            decides.Step.Fills.RemoveAll(f => ComposerText.Norm(f) is "پاسخ" or "جواب");
            decides.Passage.Labels.RemoveAll(l => ComposerText.Norm(l.Label) is "پاسخ" or "جواب");
            decides.Step.Kind = StepKinds.Approval;
            approval = decides.Step;
        }
        if (approval is null) { Doubt(when.Condition.Text); return null; }
        // after an approval the case only goes on when it was given; the condition says something only where a rejection goes on too
        var of = Deciders(approval);
        if (when.Condition.Outcome == "reject") foreach (var a in of) a.OnReject = "continue";
        return Any(_outcomes[when.Condition] = of);
    }

    /// <summary>The approvals each condition on an outcome was found to speak of.</summary>
    private readonly Dictionary<PlanCondition, List<PlanStep>> _outcomes = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The approvals whose outcome is spoken of after one: it alone; those given together with it; or the other ways of its decision («تا ۵۰
    /// میلیون … رئیس شعبه، در غیر این صورت کمیته. در صورت رد …»: whichever of them it was).
    /// </summary>
    private List<PlanStep> Deciders(PlanStep approval)
    {
        if (Plan.Steps.FirstOrDefault(d => d.Branches.Any(b => b.Steps.Contains(approval))) is { } block)
        {
            var all = block.Branches.Select(b => b.Steps.LastOrDefault()).OfType<PlanStep>().Where(s => s.Kind == StepKinds.Approval).ToList();
            return all.Contains(approval) ? all : [approval];
        }
        var at = Plan.Steps.IndexOf(approval);
        var from = at;
        // (steps one after another, each under another condition, become the ways of one decision)
        while (from > 0 && Plan.Steps[from].OnlyIf is { Step: null } && Plan.Steps[from - 1] is { Kind: StepKinds.Approval, OnlyIf.Step: null }) from--;
        return at < 0 || from == at ? [approval] : Plan.Steps[from..(at + 1)];
    }

    /// <summary>A step that only looks at the case («آن را بررسی می‌کند»): what comes of it is a yes or a no, unless it writes down what it found.</summary>
    private bool Looks(ReadStep s) => s.Step.Fills.Count == 0 && s.Step.Actor is { Kind: not ActorKinds.Initiator } && Reviews(s);

    /// <summary>A step that only gives an answer or an opinion («پاسخ می‌دهد»، «نظرش را اعلام می‌کند»).</summary>
    private static bool Answers(ReadStep s) => s.Step.Actor is { Kind: not ActorKinds.Initiator } && s.Step.Fills.Count > 0 && s.Step.Fills.All(f => ComposerText.Norm(f) is "پاسخ" or "جواب" or "نظر" or "نظر خود");

    private bool Reviews(ReadStep s) => s.Passage.Clauses.Count > 0 && s.Passage.Clauses.Any(c => c.HasVerb && (_reading.VerbNoun(c) is { } noun && Lexicon.Review.Contains(noun)
        // («مدیر مستقیم درخواست را می‌بیند؛ اگر تأیید کرد …»)
        || _reading.Text.Word(c.At[^1]) is "بیند" or "میبیند" or "ببیند" or "بینه" or "میبینه" or "ببینه" or "بینند" or "میبینند" or "ببینند" or "خواند" or "میخواند" or "بخواند"));

    private PlanStep? LastApproval() => Placed().LastOrDefault(s => s.Step.Kind == StepKinds.Approval && s.Step.Id.Length > 0)?.Step;

    /// <summary>The steps that stand in the plan already: those a condition is being put on come only after it («اگر کالا سرمایه‌ای باشد مدیر مالی و
    /// رئیس شعبه تأیید می‌کنند»: neither of them says whether it is).</summary>
    private List<ReadStep> Placed()
    {
        var there = PlanParser.Flatten(Plan.Steps).ToHashSet(ReferenceEqualityComparer.Instance);
        return [.. _steps.Where(s => there.Contains(s.Step))];
    }

    private readonly Dictionary<string, PlanCondition> _facts = new(StringComparer.Ordinal);

    /// <summary>What came of the work before it («اگر رفع نشد»، «اگر موفق بود»، «اگر قطعه پیدا نکرد»), and not how something is.</summary>
    private bool Outcome(Clause clause) => clause.At.Any(i => _reading.Text.Word(i) is "حل" or "رفع" or "برطرف" or "موفق" or "ناموفق" or "انجام" or "اتمام" or "تمام" or "تکرار" or "دوباره" or "هنوز" or "همچنان" or "ادامه" or "باقی" or "کافی" or "نتوانست" or "نتواند" or "توانست" or "بتواند"
        or "نشد" or "نشود" or "نکرد" or "نکند" or "نداد" or "ندهد" or "نرسید" or "نیامد" or "برنگشت" or "نپذیرفت" or "نگرفت");

    /// <summary>A condition over a fact nobody is said to enter: someone enters it before — the applicant when it is about
    /// them, else whoever did the step before.</summary>
    private PlanCondition Entered(SaidCondition when, PlanStep before)
    {
        if (when.Fact is not { } fact) return when.Condition;
        // («اگر مدارک کامل نبود» is asked of whoever looked at them; a long one may be more than a condition)
        // («اگر مشتری تراکنش را تأیید کرد»: what they answer is one question)
        var after0 = Placed().LastOrDefault(s => s.Step != before)?.Step.Kind == StepKinds.Wait;
        if (!after0 && ComposerText.Words(fact) is { Length: > 6 } || !after0 && ComposerText.Words(when.Condition.Text).Contains("را") && !_reading.Text.Clauses.Any(c => c.IsCondition && c.At.Count > 0 && _reading.Text.Raw(c.At) == when.Condition.Text && _reading.Outsider(c))) Doubt(when.Condition.Text);
        var key = when.Condition.Text ?? fact;
        if (_facts.TryGetValue(key, out var known)) return known;
        // (a condition pieced together of several has no clause of its own: it is asked at the start)
        if ((_reading.Text.Clauses.FirstOrDefault(c => c.IsCondition && c.At.Count > 0 && _reading.Text.Raw(c.At) == when.Condition.Text) ?? _reading.Text.Clauses.FirstOrDefault(c => c.IsCondition && c.At.Count > 0 && when.Condition.Text is { Length: > 3 } said && _reading.Text.Raw(c.At).Contains(said, StringComparison.Ordinal))) is not { } clause)
        {
            Doubt(when.Condition.Text);
            return when.Condition;
        }
        var placed = Placed();
        var last = placed.LastOrDefault(s => s.Step != before && s.Step.Kind is StepKinds.Task or StepKinds.Approval);
        // («کارشناس سوابق مشتری را بررسی می‌کند. اگر مشتری چک برگشتی داشت …»: found by whoever looked)
        // («استعلام چک برگشتی می‌گیرد و نتیجه را ثبت می‌کند. اگر مشتری چک برگشتی داشت»: what they looked for)
        bool Sought(ReadStep s) => clause.At.Where(i => _reading.Text.Starts(i, Lexicon.Applicants) == 0).Select(_reading.Text.Word).Where(w => w.Length > 2 && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Loose.Contains(w) && !Lexicon.Done.Contains(w) && w is not ("اگر" or "چنانچه" or "داشته" or "نداشته")).ToList() is { Count: > 0 } telling && telling.All(w => s.Passage.Words.Any(i => ProcessText.SameWord(_reading.Text.Word(i), w)));
        // («کارشناس با مشتری تماس می‌گیرد. اگر مشتری تأیید کرد …»: heard by whoever asked them)
        bool Asks(ReadStep s) => s.Step.Kind == StepKinds.Task && s.Passage.Words.Any(i => _reading.Text.Word(i) is "تماس" or "مذاکره" or "صحبت" or "جلسه" or "مصاحبه" or "گفتگو" or "پرسد" or "میپرسد" or "بپرسد" or "نظرخواهی" or "نظرسنجی") && s.Passage.Words.Any(i => clause.At.Any(k => _reading.Text.Starts(k, Lexicon.Applicants) > 0 && ProcessText.SameWord(_reading.Text.Word(k), _reading.Text.Word(i))));
        // («بررسی می‌کند. اگر جزئی بود خودش انجام می‌دهد. اگر نیاز به شرکت بود …»: known to whoever looked, not only when the first was so)
        // (what is in stock is known to whoever keeps it)
        bool Keeps(ReadStep s) => s.Passage.Who.Any(w => ComposerText.Words(w.Actor.Text).Select(Lexicon.Read).Any(x => Lexicon.Office(x) is { } office && clause.At.Any(i => _reading.Text.Word(i) == office)));
        if (last is { Step.OnlyIf: { Step: null } } && !Reviews(last) && !Sought(last) && !Asks(last) && !Keeps(last) && clause.Sentence != last.Passage.Clauses[^1].Sentence && placed.LastOrDefault(s => s.Step != before && s.Step is { OnlyIf: null, Kind: StepKinds.Task } && Plan.Steps.Contains(s.Step) && Reviews(s)) is { } looked) last = looked;
        // («اگر سفر خارجی باشد امور بین‌الملل اقدام می‌کند. اگر ویزا لازم باشد حراست …»: no outcome of a step that is only done in another case, so it is asked where everybody comes by, or where the case begins)
        else if (last is { Step.OnlyIf: { Step: null } } && !Reviews(last) && !Sought(last) && !Asks(last) && !Keeps(last) && !Outcome(clause))
            last = placed.LastOrDefault(s => s.Step != before && s.Step is { OnlyIf: null, Kind: StepKinds.Task or StepKinds.Approval } && Plan.Steps.Contains(s.Step));
        var about = clause.At.Any(i => _reading.Text.Starts(i, Lexicon.Applicants) > 0) && !(last is not null && (Reviews(last) || Sought(last) || Asks(last)) && (clause.Sentence - last.Passage.Clauses[^1].Sentence is 0 or 1 || Reviews(last) && _reading.Earlier.Contains(clause)
            // («… را بررسی می‌کند. گواهی باید مهر داشته باشد. اگر مشتری قسط معوق داشته باشد …»: only something nobody does between them)
            || clause.Sentence - last.Passage.Clauses[^1].Sentence == 2 && _reading.Text.Clauses.Where(c => c.Sentence == clause.Sentence - 1).All(_reading.SaysNothing)));
        // («این بار …»: known only later)
        var waited = placed.LastOrDefault(s => s.Step != before)?.Step.Kind == StepKinds.Wait || fact.StartsWith(AskedAgain, StringComparison.Ordinal);
        // «معاون شعبه مدارک را کنترل می‌کند و اگر مدارک کامل نبود …»: whoever did that work says it there
        if (!about && !waited && last is not null)
        {
            // «چنانچه در شمارش مغایرتی مشاهده شد»: the step whose work it speaks of, else the last
            var words = clause.At.Select(_reading.Text.Word).Where(w => Lexicon.Work.Contains(w) || Lexicon.Review.Contains(w) || Lexicon.WorkToo.Contains(w)).ToList();
            last = placed.LastOrDefault(s => s.Step != before && s.Step.Kind == StepKinds.Task && words.Count > 0 && words.Any(w => s.Passage.Words.Any(i => _reading.Text.Word(i) == w))) ?? last;
            _labels.Add(new SaidLabel(fact, [], null, false, clause.At[0], clause.At[^1], YesNo: true));
            var asked = Ways(last);
            foreach (var one in asked)
            {
                one.Step.Fills.Add(fact);
                one.Passage.Labels.Add(_labels[^1]);
            }
            Notes.Add($"شرح نمی‌گوید چه کسی «{fact}» را وارد می‌کند؛ {(asked.Count == 1 ? "در مرحلهٔ" : "در مرحله‌های")} {string.Join(" و ", asked.Select(a => $"«{a.Step.Name}»"))} به‌صورت بله/خیر پرسیده می‌شود.");
            // («اگر … کارشناس آن را رفع می‌کند. اگر رفع نشد …»: where it was not asked, it is not «no» either)
            return _facts[key] = last.Step.OnlyIf is { } only && asked.Count == 1 && when.Condition is { Op: ConditionOps.IsFalse } no ? new PlanCondition { Text = no.Text, All = [only, no] } : when.Condition;
        }
        // «تحویلدار … مغایرت را ثبت می‌کند. اگر مغایرت داشت …»: nobody worked on it yet, so whoever starts says so in the start form
        if (last is null && !waited && _reading.Passages.FirstOrDefault(p => p.Act == Act.Start) is { } starts)
        {
            var asked = new SaidLabel(fact, [], null, false, clause.At[0], clause.At[^1], YesNo: true);
            _labels.Add(asked);
            starts.Labels.Add(asked);
            Notes.Add($"شرح نمی‌گوید چه کسی «{fact}» را وارد می‌کند؛ در فرم شروع به‌صورت بله/خیر پرسیده می‌شود.");
            return _facts[key] = when.Condition;
        }
        // (what was waited for is seen by whoever has the case in hand: whoever last worked on it, one of the organisation who opened it, else whoever approved it)
        // (not whoever has it on one way of a decision: in the other cases that is nobody)
        var hand = !waited ? null : placed.LastOrDefault(s => s.Step != before && Plan.Steps.Contains(s.Step) && s.Step is { Kind: StepKinds.Task, OnlyIf: null, Actor: { Kind: not ActorKinds.Initiator, Text.Length: > 0 } })
            ?? (_reading.Passages.Any(p => p.Act == Act.Start && p.Who.Any(w => w.Actor.Kind != ActorKinds.Initiator)) || last is not null && !Plan.Steps.Contains(last.Step) ? null : last);
        var check = new PlanStep
        {
            Id = NextId(), Kind = StepKinds.Task, Name = PlanParser.Short("بررسی: " + fact, 100)!, Fills = [fact],
            Actor = hand is { Step.Actor: { Kind: not ActorKinds.Initiator, Text.Length: > 0 } } ? new PlanActor { Text = hand.Step.Actor.Text, Kind = ActorKinds.SameAs, Step = hand.Step.Id }
                : about || last is null || waited ? new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator } : new PlanActor { Text = last.Step.Actor?.Text ?? "", Kind = ActorKinds.SameAs, Step = last.Step.Id },
        };
        _labels.Add(new SaidLabel(fact, [], null, false, clause.At[0], clause.At[^1], YesNo: true));
        var list = Plan.Steps;
        list.Add(check);
        var passage = new Passage { Act = Act.Work, When = null };
        passage.Clauses.Add(clause);
        passage.Labels.Add(_labels[^1]);
        // (before whatever waits for its place)
        var waits = _steps.FindIndex(s => s.Step == before || !placed.Contains(s));
        _steps.Insert(waits < 0 ? _steps.Count : waits, new ReadStep(check, passage, null));
        Notes.Add($"شرح نمی‌گوید چه کسی «{fact}» را وارد می‌کند؛ مرحلهٔ «{check.Name}» برای {(check.Actor.Kind == ActorKinds.Initiator ? "آغازکننده" : hand is null ? "انجام‌دهندهٔ مرحلهٔ پیش" : $"انجام‌دهندهٔ «{hand.Step.Name}»")} گذاشته شد.");
        return _facts[key] = when.Condition;
    }

    /// <summary>«اگر … خود شعبه رفع می‌کند. در غیر این صورت میز خدمت رسیدگی می‌کند. اگر رفع نشد …»: what is asked after a decision is asked at the end of
    /// every way of it that goes on, whichever the case took.</summary>
    private List<ReadStep> Ways(ReadStep last)
    {
        if (Plan.Steps.LastOrDefault(d => d.Kind == StepKinds.Decision && d.Branches.Any(b => b.Steps.Contains(last.Step))) is not { } decision) return [last];
        var ways = new List<ReadStep>();
        foreach (var b in decision.Branches.Where(b => b.Steps.LastOrDefault()?.Kind != StepKinds.End))
            if (b.Steps.Contains(last.Step)) ways.Add(last);
            else if (b.Steps.LastOrDefault(s => s.Kind is StepKinds.Task or StepKinds.Approval) is { } person && _steps.FirstOrDefault(s => s.Step == person) is { } there) ways.Add(there);
        return ways.Count == 0 ? [last] : ways;
    }

    private void Decision(List<Group> branches)
    {
        // conditions over an outcome need no decision of their own
        if (branches.Any(b => b.Condition is { OnOutcome: true }) && branches.All(b => b.Passages.All(p => p.Act != Act.End)))
        {
            foreach (var b in branches)
                if (b.Otherwise && LastApproval() is { } approval)
                {
                    var no = branches.Any(x => x.Condition?.Condition.Outcome == "reject");
                    var of = branches.Select(x => x.Condition is { OnOutcome: true } c ? _outcomes.GetValueOrDefault(c.Condition) : null).FirstOrDefault(x => x is not null);
                    approval.OnReject = "continue";
                    var other = new PlanCondition { Text = no ? "در صورت تأیید" : null, Outcome = no ? "approve" : "reject" };
                    if (of is not null) { foreach (var a in of) a.OnReject = "continue"; _outcomes[other] = of; }
                    Add(Plan.Steps, b.Passages, new SaidCondition(other, OnOutcome: true));
                }
                else Add(Plan.Steps, b.Passages, b.Condition);
            return;
        }
        // a fact is entered before the decision; one beside a condition over known information is its opposite («اگر آمده بود … ولی
        // اگر مراجعه نکرده بود»)
        var step = new PlanStep { Kind = StepKinds.Decision };
        var known = branches.FirstOrDefault(b => b.Condition is { Fact: null, OnOutcome: false })?.Condition?.Condition;
        // («اگر ۱۰ روز بعد هم پرداخت نکرد … . اگر پرداخت کرد …»: of what is asked again, not of what was known before)
        var anew = known is not { Field: { } first, Op: ConditionOps.IsTrue } ? null : branches.FirstOrDefault(b => b.Condition is { Fact: { } f, OnOutcome: false, Condition.Op: ConditionOps.IsFalse } && f.StartsWith(AskedAgain, StringComparison.Ordinal) && OneFact(first, f[AskedAgain.Length..]))?.Condition;
        var whens = branches.Select(b => b.Condition is null ? null
            : b.Condition.OnOutcome ? Resolve(b.Condition, step)
            : anew is not null && b.Condition == anew ? Entered(anew, step)
            : anew is not null && b.Condition.Condition == known ? PlanParser.Opposite(Entered(anew, step))
            : b.Condition.Fact is not null && known is not null && PlanParser.Opposite(known) is { } turned ? turned : Entered(b.Condition, step)).ToList();
        // «اگر … نه» against a fact already asked: its opposite
        for (var i = 1; i < whens.Count; i++)
            if (branches[i].Condition is { Fact: not null } && branches[0].Condition is { Fact: not null } && whens[0] is { } w0 && PlanParser.Opposite(w0) is { } opposite)
            {
                Undo(branches[i].Condition!.Fact!);
                whens[i] = opposite;
            }
        step.Id = NextId();
        var field = whens.FirstOrDefault(w => w?.Field is not null)?.Field;
        step.Name = field is not null ? PlanParser.Short(field, 60) + "؟" : whens.Any(w => w?.Outcome is not null) ? "نتیجهٔ تأیید" : "تصمیم";
        Plan.Steps.Add(step);
        Track(step, branches[0].Passages[0], null);
        for (var i = 0; i < branches.Count; i++)
        {
            var b = branches[i];
            var branch = new PlanBranch { When = b.Otherwise ? null : whens[i], Otherwise = b.Otherwise, Name = b.Otherwise ? "در غیر این صورت" : BranchName(whens[i]) };
            Add(branch.Steps, b.Passages, null);
            step.Branches.Add(branch);
        }
        // «اگر مردود بود پایان می‌یابد؛ در غیر این صورت …»: what is «otherwise» is the way on
        if (step.Branches.Count >= 2 && step.Branches.Find(b => b.Otherwise) is { Steps.Count: > 0 } rest && step.Branches.Where(b => b != rest).All(b => b.Steps.LastOrDefault()?.Kind == StepKinds.End))
        {
            Plan.Steps.AddRange(rest.Steps);
            rest.Steps.Clear();
        }
        // one branch alone: the rest goes on past it
        if (step.Branches.Count == 1) step.Branches.Add(new PlanBranch { Otherwise = true, Name = "در غیر این صورت" });
    }

    /// <summary>Takes back the step that was to enter a fact.</summary>
    private void Undo(string fact)
    {
        if (_steps.LastOrDefault(s => s.Step.Fills.Contains(fact)) is not { } check)
        {
            // (asked in the start form)
            if (_reading.Passages.FirstOrDefault(p => p.Act == Act.Start) is not { } starts || starts.Labels.RemoveAll(l => l.YesNo && l.Label == fact) == 0) return;
            _labels.RemoveAll(l => l.YesNo && l.Label == fact);
            Notes.RemoveAll(n => n.Contains("«" + fact + "»", StringComparison.Ordinal));
            return;
        }
        foreach (var asked in _steps.Where(s => s.Step.Fills.Contains(fact)))
        {
            asked.Step.Fills.Remove(fact);
            asked.Passage.Labels.RemoveAll(l => l.YesNo && l.Label == fact);
        }
        if (check.Step.Name.StartsWith("بررسی: ", StringComparison.Ordinal) && check.Step.Fills.Count == 0) { _steps.Remove(check); Plan.Steps.Remove(check.Step); }
        _labels.RemoveAll(l => l.YesNo && l.Label == fact);
        Notes.RemoveAll(n => n.Contains("«" + fact + "»", StringComparison.Ordinal));
    }

    private static string? BranchName(PlanCondition? c) => c is null ? null
        : c.Op is ConditionOps.Eq && c.Value is { } v ? v : c.Values.Count > 0 ? string.Join(" یا ", c.Values) : PlanParser.Short(c.Text, 60);

    // ------------------------------------------------------------------ one passage

    private List<PlanStep> Make(Passage p)
    {
        switch (p.Act)
        {
            case Act.Notify:
            {
                var to = p.Toward is null ? null : Clone(p.Toward);
                // «به رئیس شعبه یا معاون شعبه خبر داده شود»: a message to each of them
                if (to is { Or: { Count: > 0 } others })
                {
                    to.Or = null;
                    return [.. others.Prepend(to).SelectMany(one => { var each = Alone(p, one); return Make(each); })];
                }
                if (to is { Kind: ActorKinds.SameAs }) Same(to, p);
                // whoever started, named again by their job
                else if (to is not null && (_reading.Again(to) || Starts(to))) to = new PlanActor { Text = to.Text, Kind = ActorKinds.Initiator };
                // («به شرکت ایمیل می‌فرستد»: nor is the company it is for)
                if (to is { Kind: ActorKinds.Role or ActorKinds.Unit, Name: { } name0 } && (ComposerText.Words(name0) is [var alone0] && Lexicon.Outside.Contains(alone0) || ComposerText.Words(name0) is ["تامین", "کننده"]) && StartedBy() is not null) to = new PlanActor { Text = to.Text, Kind = ActorKinds.Initiator };
                // «کارمند شعبه درخواست مشتری را ثبت می‌کند. … به مشتری پیامک می‌شود»: the customer is nobody of the system
                if (to is { Kind: ActorKinds.Initiator } && (Lexicon.Outside.Contains(ComposerText.Words(to.Text).FirstOrDefault() ?? "") || Lexicon.Supplier(to.Text)) && StartedBy() is { } by && !ComposerText.Words(by).Any(Lexicon.Outside.Contains) && (Lexicon.Supplier(to.Text) || ComposerText.Words(by).Any(w => Lexicon.Jobs.Contains(w) || w is "همکار")
                    || _reading.Passages.First(p => p.Act == Act.Start).Who[0].Actor.Kind is ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group or ActorKinds.Person))
                {
                    // («مسئول رستوران سفارش‌ها را جمع می‌زند و به پیمانکار اعلام می‌کند»: no customer of whoever started, so whoever works with them tells them)
                    if (Lexicon.Supplier(to.Text) && p.Clauses.Count > 0 && _steps.LastOrDefault(s => s.Passage.Person && s.Passage.Index < p.Index && s.Passage.Clauses.Count > 0) is { Step: { Kind: StepKinds.Task or StepKinds.Approval, Actor.Kind: not (ActorKinds.Initiator or ActorKinds.SameAs) } } doer && doer.Passage.Clauses[^1].Sentence == p.Clauses[0].Sentence)
                    {
                        Notes.Add($"«{PersianText.Clean(to.Text)}» کاربر سامانه نیست؛ «{NoticeName(p)}» به انجام‌دهندهٔ «{doer.Step.Name}» می‌رسد تا به او خبر بدهد.");
                        to = new PlanActor { Text = to.Text, Kind = ActorKinds.SameAs, Step = doer.Step.Id };
                    }
                    else Notes.Add($"«{PersianText.Clean(to.Text)}» آغازکنندهٔ این پرونده نیست («{PersianText.Clean(by)}» آن را ثبت می‌کند) و سامانه به کاربران خود پیام می‌دهد؛ «{NoticeName(p)}» به آغازکننده می‌رسد تا به او خبر بدهد.");
                }
                return [new PlanStep { Id = NextId(), Kind = StepKinds.Notify, Name = NoticeName(p), Notice = new PlanNotice { To = to, Channel = p.Channel ?? "inbox", Message = Message(p) } }];
            }
            case Act.Wait:
                return [new PlanStep { Id = NextId(), Kind = StepKinds.Wait, Name = "انتظار " + (p.Pause is null ? "" : DurationWords(p.Pause) + (_reading.InWorkingTime(p) ? " کاری" : "")), Wait = p.Pause, WaitWorking = _reading.InWorkingTime(p) }];
            case Act.End:
                return [new PlanStep { Id = NextId(), Kind = StepKinds.End, Name = "پایان" }];
            case Act.System:
                return [System(p)];
            default:
                return People(p);
        }
    }

    /// <summary>A notice as one to somebody alone.</summary>
    private static Passage Alone(Passage p, PlanActor to)
    {
        var one = new Passage { Act = p.Act, Index = p.Index, Title = p.Title, When = p.When, Otherwise = p.Otherwise, Loose = p.Loose, Inline = p.Inline, Toward = to, Channel = p.Channel, Message = p.Message };
        one.Clauses.AddRange(p.Clauses);
        return one;
    }

    /// <summary>The words for whoever starts the case.</summary>
    private string? StartedBy() => _reading.Passages.FirstOrDefault(p => p.Act == Act.Start)?.Who.FirstOrDefault()?.Actor.Text;

    /// <summary>A step for each person who does it, in the order said.</summary>
    private List<PlanStep> People(Passage p)
    {
        var made = new List<PlanStep>();
        if (p.Who.Count == 0)
        {
            // nobody is named: the same as the one before nobody was named for either, else to be asked — so is each stage of a list
            var unknown = p.Clauses.Any(c => _reading.AsWritten(c) is not null) ? null : _steps.LastOrDefault(s => s.Step.Kind is StepKinds.Task or StepKinds.Approval) is { Passage.Who.Count: 0 } before && (before.Step.Kind == StepKinds.Approval) == (p.Act == Act.Approve) && (before.Passage.When == p.When && before.Passage.Otherwise == p.Otherwise || before.Passage is { When: null, Otherwise: false }) ? before.Step : null;
            while (unknown is { Actor.Step: { } of } && _steps.FirstOrDefault(s => s.Step.Id == of)?.Step is { } first) unknown = first;
            var step = new PlanStep
            {
                Id = NextId(), Kind = p.Act == Act.Approve ? StepKinds.Approval : StepKinds.Task, Due = p.NoDue ? null : p.Due ?? _reading.EachDue, Fills = [.. p.Labels.Select(l => l.Label)],
                Actor = unknown is null ? new PlanActor { Text = "" } : new PlanActor { Text = "", Kind = ActorKinds.SameAs, Step = unknown.Id },
            };
            step.Name = StepName(p, step.Actor, false);
            made.Add(step);
            Track(step, p, null);
            if (p.Labels.Count == 0) Doubt(p.Clauses.Count > 0 ? _reading.AsWritten(p.Clauses[0]) ?? _reading.Text.Raw(p.Clauses[0].At) : step.Name);
            return made;
        }
        foreach (var who in p.Who)
        {
            // «حقوقی و بازرسی … (نظر حقوقی / نظر بازرسی)»: each their own
            var others = p.Who.Count > 1 ? p.Who.Where(w => w != who).SelectMany(w => ComposerText.Words(w.Actor.Name)).Except(ComposerText.Words(who.Actor.Name)).ToHashSet(StringComparer.Ordinal) : [];
            var actor = Clone(who.Actor);
            if (_reading.Again(actor)) actor = new PlanActor { Text = actor.Text, Kind = ActorKinds.Initiator };
            if (actor.Kind == ActorKinds.SameAs) Same(actor, p);
            foreach (var other in actor.Or ?? []) if (other.Kind == ActorKinds.SameAs) Same(other, p);
            var step = new PlanStep
            {
                Id = NextId(), Actor = actor, Kind = p.Act == Act.Approve && !Decided(p) ? StepKinds.Approval : StepKinds.Task,
                Due = p.NoDue ? null : p.Dues.FirstOrDefault(d => d.Who.Kind == who.Actor.Kind && d.Who.Name == who.Actor.Name).Iso ?? p.Due ?? _reading.EachDue,
                // (and «نظر» alone says nothing more than «نظر حقوقی»)
                Fills = [.. p.Labels.Where(l => !ComposerText.Words(l.Label).Any(others.Contains) && !(ComposerText.Words(l.Label).Length == 1 && p.Labels.Any(x => x != l && ComposerText.Words(x.Label) is { Length: > 1 } w && w[0] == ComposerText.Norm(l.Label)))).Select(l => l.Label)],
            };
            step.Name = StepName(p, who.Actor, p.Who.Count > 1);
            made.Add(step);
            Track(step, p, null);
        }
        return made;
    }

    /// <summary>The role or the group whoever starts the case was named by.</summary>
    private bool Starts(PlanActor who) => who is { Kind: ActorKinds.Role, Name: { } name, Unit: null } && _reading.Passages.FirstOrDefault(p => p.Act == Act.Start)?.Who.FirstOrDefault()?.Actor is { Kind: ActorKinds.Role, Unit: null } first && ComposerText.Norm(first.Name) == ComposerText.Norm(name);

    /// <summary>The same somebody, by name.</summary>
    internal static bool Alike(PlanActor a, PlanActor b) => a.Kind == b.Kind && (a.Kind is ActorKinds.InitiatorManager or ActorKinds.ManagerChain ? a.Levels == b.Levels && a.Of == b.Of : ComposerText.Norm(a.Name ?? a.Text) == ComposerText.Norm(b.Name ?? b.Text)) || (a.Or ?? []).Any(x => Alike(x, b));

    private static PlanActor Clone(PlanActor a) => new() { Text = a.Text, Kind = a.Kind, Name = a.Name, Unit = a.Unit, Levels = a.Levels, Of = a.Of, Pick = a.Pick, Step = a.Step, After = a.After, Or = a.Or is null ? null : [.. a.Or.Select(Clone)] };

    /// <summary>«همان مدیری که تأیید کرده بود»: the step those words describe — by what was done in it, then by who did it.</summary>
    private void Same(PlanActor actor, Passage doing)
    {
        // «پول را مسئول صندوق می‌دهد …. پیش از آن همان مسئول صندوق …»: named first in a passage that comes later: here by name, there «the same»
        var place = doing.Clauses.Count > 0 ? doing.Clauses[0].Index : int.MaxValue;
        var called = ComposerText.Words(actor.Text).Where(w => w is not ("همان" or "خود")).ToList();
        if (called.Count > 0 && !called.Contains("که"))
            foreach (var later in _reading.Passages.SkipWhile(p => p != doing).Skip(1).Where(p => p.Person && p.Clauses.Count > 0 && p.Clauses[0].Index < place))
                if (later.Who.FindIndex(w => w.Actor.Kind is not (ActorKinds.SameAs or ActorKinds.Initiator) && ComposerText.Words(w.Actor.Name ?? w.Actor.Text) is { Length: > 0 } n && called.All(n.Contains)) is >= 0 and var i)
                {
                    var who = later.Who[i].Actor;
                    (actor.Text, actor.Kind, actor.Name, actor.Unit, actor.Levels, actor.Of, actor.Pick, actor.After) = (who.Text, who.Kind, who.Name, who.Unit, who.Levels, who.Of, who.Pick, who.After);
                    later.Who[i] = later.Who[i] with { Actor = new PlanActor { Text = "همان " + who.Text, Kind = ActorKinds.SameAs } };
                    return;
                }
        var words = ComposerText.Words(actor.Text).Select(Lexicon.Read).Where(w => w is not ("همان" or "که" or "را" or "کرده" or "بود" or "کسی" or "شخص" or "خود" or "است" or "ان") && !Lexicon.Done.Contains(w)).ToList();
        double Score(IEnumerable<string> have) => words.Count == 0 ? 0 : (double)words.Count(w => have.Any(h => ProcessText.SameWord(h, w) || ProcessText.SameWord(h + "ی", w))) / words.Count;
        var text = _reading.Text;
        var steps = _steps.Where(s => s.Step.Kind is StepKinds.Task or StepKinds.Approval)
            .Select((s, i) => (s, i, score: Score(s.Passage.Words.Select(text.Word).Concat(ComposerText.Words(s.Step.Actor?.Text)).Concat(ComposerText.Words(s.Step.Name))) + (words.Any(Lexicon.Approve.Contains) == (s.Step.Kind == StepKinds.Approval) ? 0.1 : 0)))
            .OrderByDescending(x => x.score).ThenByDescending(x => x.i).FirstOrDefault();
        var start = _reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
        // (no approval either: as a step of work; and to register, ask or report is what the one who starts does, unless a step says all of it)
        var atStart = start is null ? 0 : Score(start.Words.Select(text.Word)) + (words.Any(Lexicon.Approve.Contains) ? 0 : 0.1) + (steps.score < 1 && words.Any(w => w is "ثبت" or "درخواست" or "گزارش" or "اعلام" or "شروع" or "خبر") ? 0.05 : 0);
        if (steps.s is null || atStart > steps.score) { actor.Kind = ActorKinds.Initiator; return; }
        // «همان معاون» of a step that was itself «همان معاونی که …»: whoever that was
        var first = steps.s.Step;
        while (first.Actor is { Kind: ActorKinds.SameAs, Step: { } of } && _steps.FirstOrDefault(s => s.Step.Id == of)?.Step is { } earlier && earlier != first) first = earlier;
        if (first.Actor?.Kind == ActorKinds.Initiator) { actor.Kind = ActorKinds.Initiator; return; }
        // («در صورت عدم تمدید معاونت منابع انسانی تأیید می‌کند. در صورت تمدید قرارداد جدید تهیه می‌شود»: whoever did the step of the other way did nothing in
        // this one: it is theirs by name)
        if (first.Actor is { Kind: ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit or ActorKinds.UnitManager or ActorKinds.Person } named && _steps.FirstOrDefault(s => s.Step == first)?.Passage is { } then && doing.When is { } now && then.When is { } other && other != now
            && Alternative(Condition(other), Condition(now)) && Exclusive(Condition(other)!.Condition, Condition(now)!.Condition))
        {
            (actor.Kind, actor.Name, actor.Unit, actor.Levels, actor.Of, actor.Pick) = (named.Kind, named.Name, named.Unit, named.Levels, named.Of, named.Pick);
            return;
        }
        actor.Step = first.Id;
    }

    // ------------------------------------------------------------------ names and messages

    private static readonly Dictionary<string, string> Nominal = new()
    {
        ["صادر"] = "صدور", ["پر"] = "تکمیل", ["برطرف"] = "رفع", ["داده"] = "ارائه", ["فرستاده"] = "ارسال", ["منتشر"] = "انتشار", ["اماده"] = "آماده‌سازی", ["برگزار"] = "برگزاری", ["مشخص"] = "تعیین", ["وارد"] = "ثبت",
        ["تایید"] = "تأیید", ["ارایه"] = "ارائه", ["گرفته"] = "گرفتن", ["مستقر"] = "استقرار", ["نگاه"] = "بررسی", ["منتقل"] = "انتقال", ["چک"] = "کنترل", ["معرفی"] = "معرفی", ["اجرا"] = "اجرای", ["امضا"] = "امضای",
        ["هماهنگ"] = "هماهنگی", ["برگشت"] = "برگشت", ["عودت"] = "عودت", ["مرجوع"] = "عودت", ["مسترد"] = "استرداد", ["برگردانده"] = "برگشت", ["بازگردانده"] = "برگشت", ["مسدود"] = "مسدودسازی", ["بسته"] = "بستن", ["باز"] = "باز کردن", ["باطل"] = "ابطال", ["منعقد"] = "انعقاد", ["نهایی"] = "نهایی‌سازی", ["فعال"] = "فعال‌سازی", ["غیرفعال"] = "غیرفعال‌سازی", ["ابلاغ"] = "ابلاغ", ["جمع"] = "جمع‌آوری", ["مطابقت"] = "تطبیق", ["حذف"] = "حذف", ["ثبتنام"] = "ثبت‌نام", ["رای"] = "رأی", ["حساب"] = "محاسبه", ["عوض"] = "تعویض",
    };

    /// <summary>Work that is said to be of whoever does it («بررسی اداره حقوقی»); other work is done by them («نصب توسط …»: «نصب میز خدمت» would
    /// be to install them).</summary>
    private static readonly HashSet<string> Theirs = Lexicon.Set("تایید تصویب موافقت تصمیم نظر اظهارنظر بررسی امضا امضای مطالعه ارزیابی رسیدگی بازبینی بازدید کنترل پیگیری پاسخ نظارت کار انتخاب گزارش جمعبندی حضور مصاحبه رای");

    /// <summary>Verbs without a noun of work, as one.</summary>
    private static readonly Dictionary<string, string> Verbs = new()
    {
        ["خواند"] = "مطالعهٔ", ["خوانند"] = "مطالعهٔ", ["بندد"] = "عقد", ["گرداند"] = "بازگرداندن", ["نویسد"] = "نوشتن", ["بنویسد"] = "نوشتن", ["بیند"] = "بررسی", ["سازد"] = "ساخت", ["بیندازد"] = "راه‌اندازی",
        ["مینویسه"] = "نوشتن", ["میخونه"] = "مطالعهٔ",
    };

    /// <summary>Someone as a name says them: the organisation's own name for them where there is one.</summary>
    internal static string Called(PlanActor who) => who.Or is { Count: > 0 } or ? string.Join(" یا ", or.Select(Called).Prepend(Alone(who)).Where(n => n.Length > 0)) : Alone(who);

    private static string Alone(PlanActor who) => who.Kind switch
    {
        ActorKinds.SameAs or ActorKinds.Initiator => "",
        ActorKinds.InitiatorManager => "مدیر مستقیم",
        ActorKinds.ManagerChain => "مدیر بالاتر",
        ActorKinds.UnitManager => who.Name is { Length: > 0 } unit ? "مدیر " + unit : "مدیر واحد",
        ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group when who.Name is { Length: > 0 } name => name,
        // (the writer's own name is in no name of a step)
        ActorKinds.Person when who.Text == WriterText.Writer => "",
        _ => PersianText.Clean(who.Text),
    };

    /// <summary>A short name for a step from its passage: its stage's title, «تأیید رئیس شعبه», the work and what it is done on
    /// («بررسی مدارک»), or the information it enters («ثبت نظر حقوقی»).</summary>
    private string StepName(Passage p, PlanActor who, bool several)
    {
        _sayer = -1;
        var name = NameFrom(p, who, several);
        if (_sayer >= 0) _sayers.Add(_sayer);
        return name;
    }

    /// <summary>The clauses the names of steps came from: they are in the plan, though they gave it nothing else.</summary>
    private readonly HashSet<int> _sayers = [];
    private int _sayer = -1;

    private string NameFrom(Passage p, PlanActor who, bool several)
    {
        // («کارشناس IT: …» in notes names no work)
        // («مرحله ۲ (مدیر مستقیم): تأیید»: whose it is, not what it is called)
        if (p.Title is { Length: > 0 } title && !several && title != "کار" && ComposerText.Norm(title) != ComposerText.Norm(who.Text) && ComposerText.Norm(title) != ComposerText.Norm(Called(who)))
        {
            // («تأیید»، «خرید»: whose it is too)
            if (StagesText.Work(title) is not null && ComposerText.Words(title).Length == 1 && Called(who) is { Length: > 0 } whose) return Named(title.Trim(' ', ':', '.'), " " + whose);
            // «پس از پایان هر دو کار، تأیید نهایی»
            var comma = title.IndexOf('،');
            return PlanParser.Short(comma > 0 && ComposerText.Words(title)[0] is "پس" or "بعد" ? title[(comma + 1)..] : title, 60)!;
        }
        var text = _reading.Text;
        var by = Called(who) is { Length: > 0 } called ? " " + called : "";
        // («اخذ ۲۰ درصد پیش‌پرداخت»، «پاسخ به مشتری» of a list: called so, not by the sentence it was written out in)
        if (!several && p.Clauses.Select(_reading.AsWritten).FirstOrDefault(x => x is not null) is { } listed) return Named(listed, by);
        // «تطبیق امضای نامه با کارشناس حقوقی است»: the work is what is with them
        // (but «وام با امور مالی تسویه می‌شود» has a work of its own)
        if (!several && p.Who is [{ Part: SaidActor.With } with] && p.Clauses.FirstOrDefault(c => c.At.Contains(with.From)) is { } theirs && (!theirs.HasVerb || text.Word(theirs.At[^1]) is not ("شود" or "میشود" or "شوند" or "گردد" or "بشود" or "میشه" or "بشه")))
        {
            var before = theirs.At.TakeWhile(i => i < with.From).ToList();
            while (before.Count > 0 && (text.Starts(before[0], Lexicon.Leads) > 0 || text.Word(before[0]) is "این")) before.RemoveAt(0);
            while (before.Count > 0 && text.Word(before[^1]) is "با" or "هم" or "نیز" or "فقط" or "یکی" or "از" or "کارکنان") before.RemoveAt(before.Count - 1);
            // («مرحله آخر با خانم رضایی است که …»: which stage, not what is done)
            if (before.Count is >= 1 and <= 6 && text.Word(before[0]) is not ("کار" or "ان" or "مسوولیت" or "مرحله" or "گام" or "قدم") && !before.Any(i => text.Word(i) is "که" or "را" || text.Tokens[i].Comma)) return Named(text.Raw(before), by);
        }
        if (p.Act == Act.Approve || Decided(p))
        {
            var noun = p.Clauses.Select(c => _reading.VerbNoun(c)).FirstOrDefault(n => n is "تصمیم" or "امضا");
            // («تأیید نهایی انجام می‌شود»: said so)
            if (by.Length == 0 && Object(p) is { } itself && ComposerText.Words(itself) is [var approves, ..] && Lexicon.Approve.Contains(Lexicon.Read(approves))) return PlanParser.Short(itself, 80)!;
            return PlanParser.Short((noun == "تصمیم" ? "تصمیم" : noun == "امضا" ? "امضای" : "تأیید") + (by.Length > 0 ? by : Object(p) is { } o ? " " + o : who.Kind == ActorKinds.Initiator ? " " + (Lexicon.Applicants.Any(a => a.SequenceEqual(ComposerText.Words(who.Text).Select(Lexicon.Read))) ? PersianText.Clean(who.Text) : "آغازکننده") : ""), 80)!;
        }
        // («کارشناس خرید فرم «استعلام قیمت» را پر می‌کند»)
        // (but «صندوق وام را پرداخت می‌کند و فرم «پرداخت» را پر می‌کند»: what is done there)
        if (_reading.FormOf(p) is { } form && p.Clauses.FirstOrDefault(c => c.HasVerb) is { } does && _reading.FormOf(does) is not null) return PlanParser.Short("تکمیل " + (ComposerText.Words(form)[0] == "فرم" ? form : "فرم " + form), 80)!;
        // «به نوبت بین … تقسیم می‌شود و … پاسخ داده شود»: the work, not how it is handed out
        // («خودرو را تخصیص می‌دهد»: whoever does it does just that)
        var worked = p.Clauses.Where(c => c.HasVerb && !(WorkNoun(c, p) is { } w && Lexicon.Route.Contains(w)
            && !(w is "تخصیص" or "تحویل" or "ارسال" && Object(p, c) is { } handed && p.Who.Any(x => x.Part is SaidActor.Subject or SaidActor.By && (c.At.Contains(x.From) || Lexicon.Goods.Contains(Lexicon.Read(ComposerText.Words(handed).FirstOrDefault() ?? ""))))))).ToList();
        // («پاسخ می‌دهد و فرم را پر می‌کند: پاسخ، تاریخ پاسخ»: a form without a name tells nothing of the work)
        if (p.Clauses.Count(c => c.HasVerb) > 1 || p.Labels.Count > 0) worked.RemoveAll(c => _reading.VerbNoun(c) is "پر" or "تکمیل" && c.At.FindIndex(i => text.Word(i) == "فرم") is >= 0 and var form0 && form0 + 1 < c.At.Count && text.Word(c.At[form0 + 1]) is "را" or "رو");
        bool Done(Clause c) => text.Word(c.At[^1]) is "شود" or "میشود" or "گردد" or "میگردد" or "بشود" or "بشه" or "میشه" or "شه";
        // («کلید را بهش تحویل بدهند»: nothing else is said of it)
        if (worked.Count == 0 && p.Labels.Count == 0) worked = [.. p.Clauses.Where(c => c.HasVerb)];
        // («شماره حواله را ثبت می‌کند و کالا را تحویل می‌دهد»: the work, not what is written down of it)
        bool Writes(Clause c) => p.Labels.Any(l => l.From >= 0 && c.At.Contains(l.From)) && (_reading.VerbNoun(c) is "ثبت" or "وارد" or "درج" || c.At.Any(i => text.Word(i) is "نویسد" or "بنویسد" or "مینویسد" or "نویسند" or "مینویسند" or "نویسه" or "بنویسه" or "مینویسه"));
        if (worked.Count > 1 && worked.Any(Writes)) worked = [.. worked.OrderBy(c => Writes(c) ? 1 : 0)];
        foreach (var clause in worked)
        {
            // («و دوباره بازدید انجام شود»: not theirs)
            _sayer = Done(clause) ? -1 : clause.Index;
            if (Done(clause) && worked.Any(c => !Done(c) && c.Sentence == clause.Sentence && c.Index < clause.Index)) continue;
            // («پیمانکار باید رفع نقص کند»)
            if (clause.At.FindIndex(i => text.Word(i) == "رفع") is >= 0 and var mends && clause.At.Skip(mends).TakeWhile(i => !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.JoinedVerb(text.Word(i))).ToList() is { Count: 2 or 3 } mended) return PlanParser.Short(text.Raw(mended), 80)!;
            // («نقاط قوت را می‌نویسد و فرم «ارزیابی مدیر» را پر می‌کند»)
            if (_reading.VerbNoun(clause) is "پر" or "تکمیل" && _reading.FormOf(clause) is { } filled) return PlanParser.Short("تکمیل " + (ComposerText.Words(filled)[0] == "فرم" ? filled : "فرم " + filled), 80)!;
            // («متصدی باجه احراز هویت می‌کند»: two words of one work)
            if (clause.At.Any(i => text.Word(i) == "احراز" && text.Word(i + 1) == "هویت") && p.Labels.Count == 0) return Named("احراز هویت", several ? by : "");
            var noun = WorkNoun(clause, p);
            // («وارد سامانه می‌شود و مدارک را بارگذاری می‌کند»: how they get to the work)
            if (noun == "وارد" && worked.Count > 1 && clause.At.Any(i => text.Word(i) == "وارد" && text.Word(i + 1) is "سامانه" or "سیستم" or "سایت" or "وبسایت" or "پنل" or "پورتال" or "کارتابل" or "حساب" or "نرمافزار" or "برنامه" or "اپلیکیشن")) continue;
            // «یک نسخه برای بایگانی ارسال شود»: they get it
            if (noun is null or "ارسال" or "ارجاع" or "تحویل" or "اختصاص" or "تخصیص" or "واگذار" or "محول" or "فرستاده" or "سپرده" or "داده" && HandedOver(clause) is { } got) return got;
            var thing = Object(p, clause);
            // («… گزارش اقدام می‌دهد»: the noun is of what they give; «… رضایت داشت یا نه را اعلام می‌کند»; «مبلغ وام را تعیین می‌کند»)
            var enters = p.Labels.FirstOrDefault(l => l.From >= 0 && clause.At.Contains(l.From));
            if (enters is { YesNo: true } && noun is "اعلام" or "مشخص" or "تعیین") return PlanParser.Short((ComposerText.Words(enters.Label).Length == 1 ? "اعلام " : "بررسی: ") + enters.Label, 80)!;
            if (enters is { YesNo: false } given && ComposerText.Words(given.Label).Length > 1 && noun is not null && !text.Tokens[given.To].InParens && Enumerable.Range(given.From, Math.Max(0, given.To - given.From + 1)).Any(i => text.Word(i) == noun)) return PlanParser.Short("ثبت " + given.Label, 80)!;
            if (thing is null && enters is { YesNo: false } only && noun is "اعلام" or "تعیین" or "مشخص" or "محاسبه" or "براورد" or "تخمین" or "بارگذاری" or "پیوست" or "ضمیمه") thing = only.Label;
            // «مصاحبه با همان کارشناس است»: the work itself
            if (thing is not null && Lexicon.Work.Contains(ComposerText.Norm(thing))) return Named(thing, by);
            var verb = noun is not null && (Lexicon.Work.Contains(noun) || Lexicon.WorkToo.Contains(noun) || Nominal.ContainsKey(noun)) ? Nominal.GetValueOrDefault(noun, Written(clause, noun)) : clause.At.Select(text.Word).Select(w => Verbs.GetValueOrDefault(w)).LastOrDefault(v => v is not null);
            // («گزارش را می‌بندد»: a contract alone is «منعقد»)
            if (verb == "عقد" && !clause.At.Any(i => text.Word(i) is "قرارداد" or "قراردادها" or "تفاهم" or "تفاهمنامه" or "پیمان" or "موافقتنامه" or "عقد")) verb = "بستن";
            // («اگر تمدید نشد، در تاریخ پایان قرارداد را می‌بندد»: that is its end)
            if (verb == "عقد" && (clause.Under?.At ?? []).Any(i => text.Word(i) is "تمدید" or "فسخ" or "پایان" or "خاتمه" or "منقضی")) verb = "بستن";
            // («پیمانکار کار را انجام می‌دهد»)
            // («تیک می‌زند که کالا تحویل شد»: what is marked, not that something is settled)
            if (noun is "مشخص" or "تعیین" or "اعلام" && thing is null && enters is null && p.Labels.Any(l => l.YesNo)) continue;
            if (noun == "انجام" && thing is not null) return ComposerText.Norm(thing) == "کار" ? PlanParser.Short("انجام کار" + (by.Length > 0 ? " توسط" + by : ""), 80)! : Named(thing, by);
            // («شماره بیمه‌نامه و تاریخ شروع پوشش را می‌نویسد»: what they write says more)
            if (verb == "نوشتن" && thing is null && p.Labels.Count > 0) continue;
            if (verb is null || (noun is "ثبت" or "وارد" or "درج" && thing is null)) continue;
            // «اجرای تغییر», but «اجرا»
            if (thing is null && noun is "اجرا" or "امضا") verb = verb.TrimEnd('ی');
            // («پرداخت | پرداخت حق بیمه»، «بررسی | نتیجهٔ بررسی نوشته»: the thing names the work)
            if (thing is not null && ComposerText.Norm(thing) is var called0 && (called0.StartsWith(ComposerText.Norm(verb) + " ", StringComparison.Ordinal) || called0.StartsWith(noun + " ", StringComparison.Ordinal))) return Named(thing, by);
            return Named(verb.TrimEnd('ٔ') + (thing is null ? "" : (verb.EndsWith('ٔ') ? "ٔ" : "") + " " + thing), by);
        }
        _sayer = -1;
        // («درصد و مدت کسر را ثبت می‌کند»: one word alone tells little)
        if (p.Labels is [{ } one0, { } two0] && ComposerText.Words(one0.Label).Length == 1 && one0.Label.Length + two0.Label.Length <= 40) return PlanParser.Short($"ثبت {one0.Label} و {two0.Label}", 80)!;
        if (p.Labels is [{ YesNo: true } mark]) return PlanParser.Short(ComposerText.Norm(mark.Label) == "کار انجام شد" ? "انجام کار" + (by.Length > 0 ? " توسط" + by : "") : "بررسی: " + mark.Label, 80)!;
        if (Marks(p.Labels) is { } marks) return PlanParser.Short("ثبت " + marks, 80)!;
        if (p.Labels.Count > 0) return PlanParser.Short("ثبت " + p.Labels[0].Label, 80)!;
        // («آن را به مشتری تحویل دهد و امضای مشتری را بگیرد»: the first of them)
        if (p.Clauses.FirstOrDefault(c => c.HasVerb && _reading.VerbNoun(c) == "تحویل") is { } hands) return Named("تحویل" + (Object(p, hands) is { } o1 ? " " + o1 : ""), by);
        // «شماره را در همراه‌بانک عوض می‌کنند»، «صندلی اضافه بگذارد»: the verb itself
        foreach (var clause in p.Clauses.Where(c => c.HasVerb))
        {
            // «آن را در سیستم حضور و غیاب ثبت می‌کند»: where it is put
            if (_reading.VerbNoun(clause) is "ثبت" or "وارد" or "درج" && clause.At.FindIndex(i => text.Word(i) == "در" && text.Word(i + 1) is "سیستم" or "سامانه" or "نرمافزار" or "دفتر" or "پورتال" or "اتوماسیون") is >= 0 and var place
                && clause.At.Skip(place).TakeWhile(i => text.Word(i) is not ("ثبت" or "وارد" or "درج" or "را")).ToList() is { Count: >= 2 and <= 6 } where) return PlanParser.Short("ثبت " + text.Raw(where), 80)!;
            // («دسترسی‌ها را قطع می‌کند»: the noun says it alone)
            if (Infinitive(clause) is { } said && (said.EndsWith(" کردن", StringComparison.Ordinal) && said[..^5] is "تسویه" or "قطع" or "وصل" or "حذف" or "کسر" or "ثبت" or "احراز" ? said[..^5] : said) is var deed)
                return Named(deed + (Object(p, clause) is { } o && !ComposerText.ContainsWords(deed, o) ? " " + o : ""), by);
        }
        if (p.Clauses.Select(c => _reading.VerbNoun(c)).FirstOrDefault(n => n == "پاسخ") is { } answer) return Named(answer, by);
        // «فاکتور به حسابداری می‌رود»، «پرونده به دبیرخانه می‌رسد»: they get it, and see to it
        foreach (var clause in p.Clauses.Where(c => c.HasVerb)) if (HandedOver(clause) is { } got) return got;
        // «تکنسین به محل می‌رود»، «تکنسین می‌رود محل مشتری»: where they go
        foreach (var clause in p.Clauses.Where(c => c.HasVerb))
            if (clause.At.FindLastIndex(i => text.Word(i) is "رود" or "میرود" or "برود" or "ره" or "میره" or "بره" or "روند" or "میروند" or "بروند") is > 0 and var goes)
            {
                var to = clause.At.FindLastIndex(goes, i => text.Word(i) == "به");
                var where = (goes == clause.At.Count - 1 && to >= 0 ? clause.At.Skip(to + 1).Take(goes - to - 1) : clause.At.Skip(goes + 1)).Where(i => !Lexicon.Continuous.Contains(text.Word(i))).ToList();
                if (where.Count is >= 1 and <= 4 && text.Word(where[0]) is "محل" or "مکان" or "منزل" or "دفتر" or "سایت" or "شعبه" or "بازدید") return PlanParser.Short("مراجعه به " + text.Raw(where), 80)!;
            }
        // the work has no name the rules know
        Doubt(p.Clauses.Count > 0 ? text.Raw(p.Clauses[0].At) : null);
        return PlanParser.Short("کار" + by, 80)!;

        // («به تیم توسعه فرستاده می‌شود»، «نامه به دبیرخانه می‌رود»)
        string? HandedOver(Clause c)
        {
            if (!p.Who.Any(w => c.At.Contains(w.From)) || !p.Who.All(w => w.Part == SaidActor.Toward) || !(text.Word(c.At[^1]) is "رود" or "میرود" or "برود" or "بره" or "میره" or "ره" or "رسد" or "میرسد" or "برسد" or "میرسه" or "برسه" or "رسه"
                || text.Word(c.At[^1]) is "شود" or "میشود" or "گردد" or "میگردد" or "بشود" or "میشه" or "بشه" && c.At.Any(i => text.Word(i) is "ارسال" or "ارجاع" or "فرستاده" or "تحویل" or "سپرده" or "محول" or "واگذار" or "اختصاص" or "تخصیص" or "داده")
                // («داخلی‌ها را به واحد گیرنده ارجاع می‌دهد»)
                || text.Word(c.At[^1]) is "دهد" or "میدهد" or "بدهد" or "دهند" or "میدهند" or "کند" or "میکند" && c.At.Any(i => text.Word(i) is "ارجاع" or "محول" or "واگذار"))) return null;
            var what = c.At.TakeWhile(i => text.Word(i) is not ("به" or "پیش" or "نزد" or "دست" or "برای" or "جهت") && !p.Who.Any(w => i >= w.From)).ToList();
            while (what.Count > 0 && (text.Starts(what[0], Lexicon.Leads) > 0 || text.Word(what[0]) is "این" or "ان" or "همین" or "باید" or "یک" or "همه" or "همگی" or "مستقیم" or "اخر" or "سر" or "اخرش")) what.RemoveAt(0);
            // («همه در آخر به حسابداری می‌رود که پرداخت کند»: what they do with it)
            while (what.Count > 0 && (text.Word(what[^1]) is "اخر" or "پایان" or "نهایت" or "انتها" or "مستقیم" or "مستقیما" or "هم" || text.Word(what[^1]) == "در")) what.RemoveAt(what.Count - 1);
            if (what.Count == 0 && p.Clauses.FirstOrDefault(x => x.Index == c.Index + 1 && x.HasVerb && text.Word(x.At[0]) is "که" or "تا") is { } then && _reading.VerbNoun(then) is { } deed0 && Lexicon.Work.Contains(deed0)) return Named(Nominal.GetValueOrDefault(deed0, Written(then, deed0)).TrimEnd('ٔ') + (Object(p, then) is { } of0 ? " " + of0 : ""), by);
            return Named(what.Count is > 0 and <= 4 && !what.Any(i => text.Word(i) is "درخواست" or "پرونده" or "کار" or "موضوع" or "فرم" or "تقاضا" or "که" or "را" or "بعد" or "پس" || text.Tokens[i].Comma || Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.NounVerbs.Contains(text.Word(i))) ? "دریافت " + text.Raw(what) : "رسیدگی", by);
        }

        static string Named(string name, string by) => PlanParser.Short(name.Trim().Split(' ').Length != 1 || by.Length == 0 ? name : Theirs.Contains(ComposerText.Norm(name).Replace(" ", "", StringComparison.Ordinal)) ? (name.EndsWith("ضا", StringComparison.Ordinal) ? name + "ی" : name) + by : name + " توسط" + by, 80)!;
    }

    /// <summary>«امتیاز نظم، امتیاز کیفیت کار و امتیاز همکاری»: all of them («امتیازها»), and whose they are where each says so («از نظر مدیر منابع انسانی»: «امتیازهای مدیر منابع انسانی»); null for other information.</summary>
    private static string? Marks(IReadOnlyList<SaidLabel> labels)
    {
        var marks = labels.Where(l => l.Formula is null).Select(l => l.Label).ToList();
        if (marks.Count < 2 || (marks.All(l => l.StartsWith("امتیاز ", StringComparison.Ordinal)) ? "امتیاز" : marks.All(l => l.StartsWith("نمره ", StringComparison.Ordinal)) ? "نمره\u200c" : null) is not { } mark) return null;
        const string view = " از نظر ";
        var whose = marks.Select(l => l.IndexOf(view, StringComparison.Ordinal) is > 0 and var at ? l[(at + view.Length)..] : "").Distinct().ToList();
        return whose is [{ Length: > 0 } one] ? $"{mark}های {one}" : mark + "ها";
    }

    /// <summary>Present stems and their infinitives («گذار» → گذاشتن), spoken ones too.</summary>
    private static readonly Dictionary<string, string> Infinitives = new[]
    {
        ("گذار ذار", "گذاشتن"), ("ده د", "دادن"), ("بر", "بردن"), ("اور ار", "آوردن"), ("گیر", "گرفتن"), ("فرست", "فرستادن"), ("نشان", "نشاندن"), ("ساز", "ساختن"), ("خر", "خریدن"), ("فروش", "فروختن"), ("شمار شمر", "شمردن"),
        ("رسان", "رساندن"), ("سنج", "سنجیدن"), ("پرداز", "پرداختن"), ("کش", "کشیدن"), ("پرس", "پرسیدن"), ("بند", "بستن"), ("پذیر", "پذیرفتن"), ("چین", "چیدن"), ("شو شوی", "شستن"), ("ریز", "ریختن"), ("انداز", "انداختن"), ("دوز", "دوختن"),
        ("گردان رگردان", "برگرداندن"), ("ازگردان", "بازگرداندن"), ("چسبان", "چسباندن"), ("خوان خون", "خواندن"), ("یاب", "یافتن"), ("سپار", "سپردن"), ("بین", "دیدن"), ("گو گوی گ", "گفتن"), ("نویس", "نوشتن"), ("پیچ", "پیچیدن"), ("اموز", "آموختن"), ("کوب", "کوبیدن"), ("ردار بردار", "برداشتن"), ("تراش", "تراشیدن"), ("پوشان", "پوشاندن"),
    }.SelectMany(x => x.Item1.Split(' ').Select(stem => (stem, x.Item2))).ToDictionary(x => x.stem, x => x.Item2, StringComparer.Ordinal);

    /// <summary>The deed of a clause's verb: «عوض می‌کند» → عوض کردن، «بگذارد» → گذاشتن.</summary>
    private string? Infinitive(Clause c)
    {
        var text = _reading.Text;
        for (var k = c.At.Count - 1; k >= 0; k--)
        {
            var w = text.Word(c.At[k]);
            if (text.Tokens[c.At[k]].InParens || !(Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || k > 0 && Lexicon.Continuous.Contains(text.Word(c.At[k - 1])))) continue;
            if (w is "شود" or "شوند" or "میشود" or "میشوند" or "بشود" or "بشوند" or "میشه" or "میشن" or "بشه" or "بشن" or "شد" or "شدند") return null;
            var stem = w;
            foreach (var before in new[] { "نمی", "می", "بی", "ب" }) if (stem.Length > before.Length + 1 && stem.StartsWith(before, StringComparison.Ordinal) && !(before == "ب" && stem is "برد" or "برند")) { stem = stem[before.Length..]; break; }
            // («برمی‌گرداند»، «می‌رساند»: the «ن» is the verb's own)
            var stems = new[] { "ند", "ید", "یم", "د", "ن", "ه", "م" }.Where(end => stem.Length > end.Length && stem.EndsWith(end, StringComparison.Ordinal)).Select(end => stem[..^end.Length]).ToList();
            stem = stems.FirstOrDefault(x => x is "کن" or "ک" or "نمای" or "نما" || Infinitives.ContainsKey(x)) ?? stems.FirstOrDefault() ?? stem;
            // «… عوض می‌کند»: its noun
            if (stem is "کن" or "ک" or "نمای" or "نما")
            {
                var at = k - 1;
                while (at >= 0 && Lexicon.Continuous.Contains(text.Word(c.At[at]))) at--;
                if (at < 0 || text.Word(c.At[at]) is not { } noun || noun.Length <= 2 && noun != "کم" || noun is "را" or "هم" or "باید" or "کار" or "این" or "ان" || Lexicon.Finite.Contains(noun)) return null;
                // («نمونه‌برداری می‌کند»: the whole word is the work)
                if (at > 0 && text.Joined(c.At[at])) { var whole = at; while (whole > 0 && text.Joined(c.At[whole])) whole--; return text.Raw(c.At[whole], c.At[at]) is var deed0 && ComposerText.Norm(deed0).Replace(" ", "") == "بهروز" ? "به‌روزرسانی" : deed0; }
                return text.Raw(c.At[at], c.At[at]) + " کردن";
            }
            return Infinitives.GetValueOrDefault(stem);
        }
        return null;
    }

    /// <summary>The noun of the work a clause says: the first of a joined pair («صادر و … ثبت می‌کند»), else its verb's.</summary>
    private string? WorkNoun(Clause c, Passage? p = null)
    {
        var text = _reading.Text;
        bool Who(int i) => p is not null && p.Who.Any(w => i >= w.From && i <= w.To);
        var ra = Math.Max(c.At.FindIndex(i => text.Word(i) == "را" && !Who(i)), 0);
        for (var k = ra; k + 1 < c.At.Count; k++)
            if (Lexicon.Work.Contains(text.Word(c.At[k])) && text.Word(c.At[k + 1]) == "و" && !text.Tokens[c.At[k]].InParens && !Who(c.At[k])) return text.Word(c.At[k]);
        // («کتاب تحویل داده می‌شود»)
        if (_reading.VerbNoun(c) is "داده" or "گرفته" && c.At.FindLastIndex(i => text.Word(i) is "داده" or "گرفته") is > 0 and var given && (Lexicon.Work.Contains(text.Word(c.At[given - 1])) || Lexicon.WorkToo.Contains(text.Word(c.At[given - 1])) || text.Word(c.At[given - 1]) is "برگشت" or "عودت" or "اعاده") && !Who(c.At[given - 1])) return text.Word(c.At[given - 1]);
        if (_reading.VerbNoun(c) is { } verb && (Lexicon.Work.Contains(verb) || Lexicon.WorkToo.Contains(verb) || Nominal.ContainsKey(verb) || verb == "پاسخ")) return verb;
        for (var k = ra; k < c.At.Count; k++)
            if (Lexicon.Work.Contains(text.Word(c.At[k])) && !text.Tokens[c.At[k]].InParens && !Who(c.At[k])
                // («تأمین‌کننده از لیست حذف می‌شود»: somebody, no work)
                && !(k + 1 < c.At.Count && text.Word(c.At[k + 1]) is "کننده" or "کنندگان")) return text.Word(c.At[k]);
        return ra == 0 ? null : _reading.VerbNoun(c);
    }

    private string Written(Clause c, string noun) =>
        c.At.FirstOrDefault(i => _reading.Text.Word(i) == noun, -1) is >= 0 and var i ? _reading.Text.Raw(i, i) : noun;

    /// <summary>What the work is done on: the words before «را», after who does it.</summary>
    private string? Object(Passage p, Clause? of = null)
    {
        var text = _reading.Text;
        string W(int i) => text.Word(i);
        foreach (var c in p.Clauses.Where(c => c.HasVerb && (of is null || c == of)))
        {
            // «تغییر نرم‌افزاری توسط … انجام می‌شود»: what is before «توسط»
            if (p.Who.FirstOrDefault(w => w.Part == SaidActor.By && c.At.Contains(w.From)) is { } by && c.At.IndexOf(by.From) - 1 is > 0 and var agent && text.Word(c.At[0]) is not ("یک" or "یکی" or "کسی" or "شخصی" or "فردی")
                && Thing(c.At.Take(agent)) is { } passive) return passive;
            // «همان کسی که تغییر را ثبت کرده بود آن را اجرا می‌کند»: the one after who does it
            // («یک نفر که مهارت … را در سطح ۳ یا بالاتر دارد، پیش‌نویس را …»: not what they have)
            bool Has(int i) => p.Who.Any(w => w.Actor.Kind == ActorKinds.Skill) && c.At.SkipWhile(x => x <= i).TakeWhile(x => !text.Tokens[x].Comma && text.Word(x) != "را").Any(x => text.Word(x) is "دارد" or "دارند" or "داره" or "دارن" or "داشته");
            var ra = c.At.FindIndex(i => text.Word(i) == "را" && !p.Who.Any(w => i >= w.From && i <= w.To) && !Has(i));
            var from = p.Who.Select(w => c.At.IndexOf(w.To)).DefaultIfEmpty(-1).Where(x => ra < 0 || x < ra).DefaultIfEmpty(-1).Max() + 1;
            var to = ra;
            // «یک نفر با مهارت …، دست‌کم در سطح ۲، پیش‌نویس قرارداد را …»
            if (ra > 0 && Enumerable.Range(from, Math.Max(0, ra - from)).LastOrDefault(k => k > from && text.Tokens[c.At[k]].Comma && !text.Tokens[c.At[k]].InParens, -1) is > 0 and var comma) from = comma;
            if (ra > 0 && (ra - from == 1 || ra - from == 2 && text.Word(c.At[from + 1]) == "ها") && text.Word(c.At[from]) is "ان" or "این")
            {
                // «آن»: what those words about the person name
                var within = c.At.Where(i => p.Who.Any(w => i >= w.From && i <= w.To)).ToList();
                var that = within.FindIndex(i => text.Word(i) == "که");
                var stop = within.FindIndex(i => text.Word(i) == "را");
                return that >= 0 && stop > that + 1 ? Thing(within.Skip(that + 1).Take(stop - that - 1)) : null;
            }
            if (ra < 0)
            {
                // «استعلام قیمت می‌گیرد»: the words between who and the verb
                to = c.At.FindIndex(from, i => Lexicon.Continuous.Contains(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i)));
                if (to < 0) continue;
                var noun = WorkNoun(c);
                if (noun is not null) { var at = c.At.FindIndex(from, i => text.Word(i) == noun); if (at >= 0) { if (at + 1 < to && !(at + 2 == to && text.Word(c.At[at + 1]) is "داده" or "گرفته")) { from = at + 1; } else to = at; } }
            }
            while (to > from && text.Word(c.At[to - 1]) is "خود" or "مربوطه") to--;
            // («واحد مربوطه باید ظرف ۳ ساعت مشکل را حل کند»: whichever it was sent to, not what is mended)
            if (from + 2 < to && text.Word(c.At[from]) is "واحد" or "اداره" or "بخش" or "گروه" or "تیم" or "کارشناس" && text.Word(c.At[from + 1]) is "مربوطه" or "مربوط" or "ذیربط") from += 2;
            while (from < to && (text.Starts(c.At[from], Lexicon.Leads) > 0 || text.Word(c.At[from]) == "یکی" && from + 1 < to && text.Word(c.At[from + 1]) != "از" || text.Word(c.At[from]) is "نیز" or "هم" or "باید" or "یک" or "هر" or "کدام" or "هرکدام" or "هریک" || text.Tokens[c.At[from]].Number || Lexicon.Units.Contains(text.Word(c.At[from])) || text.Word(c.At[from]) is "ظرف" or "کاری" or "حداکثر" or "موظف" or "مکلف" or "ملزم" or "متعهد" or "است" or "اند" or "هستند")) from += Math.Max(1, text.Starts(c.At[from], Lexicon.Leads));
            // («تا پایان مدت | سند را برگرداند»: by when)
            if (from > 0 && from + 2 < to && text.Word(c.At[from - 1]) == "تا" && text.Word(c.At[from]) is "پایان" or "اتمام" or "انتهای" or "اخر" && text.Word(c.At[from + 1]) is "مدت" or "مهلت" or "دوره" or "زمان" or "وقت" or "روز" or "هفته" or "ماه" or "سال" or "قرارداد") from += 2;
            if (Thing(c.At.Skip(from).Take(Math.Max(0, to - from))) is { } thing) return thing;
            // («تأمین‌کننده | از لیست حذف می‌شود»: what, before from where)
            if (ra < 0 && W(c.At[^1]) is "شود" or "میشود" or "بشود" or "گردد" or "میگردد" or "بشه" or "میشه" && Enumerable.Range(from, Math.Max(0, to - from)).FirstOrDefault(k => W(c.At[k]) is "از" or "در", -1) is var where && where > from && where - from <= 4 && Thing(c.At.Skip(from).Take(where - from)) is { } what) return what;
            if (ra >= 0) return null;
        }
        return null;

        string? Thing(IEnumerable<int> at)
        {
            // (neither how long it may take, nor whose duty it is)
            var words = at.Where(i => !text.Durations.Any(d => i >= d.From && i <= d.To) && text.Word(i) is not ("ظرف" or "حداکثر" or "طی" or "مدت" or "میبایست" or "بایست" or "بایستی" or "باید" or "می")).SkipWhile(i => text.Starts(i, Lexicon.Leads) > 0 || text.Word(i) is "پس" or "از" or "ان" or "مسوولیت" or "وظیفه" or "انتها" or "خودش" or "خودشان" or "شخصا").ToList();
            // («بر اساس تعداد مهمان | پذیرایی را سفارش می‌دهد»: by what, not what)
            if (words.FindIndex(i => text.Word(i) is "اساس" or "براساس" or "مبنای") is >= 0 and <= 1 and var by0)
            {
                var after = words.Skip(by0 + 1).ToList();
                var known = Enumerable.Range(1, Math.Max(0, after.Count - 1)).Reverse().FirstOrDefault(n => _labels.Any(l => PlanParser.SameLabel(l.Label, text.Raw([.. after.Take(n)]))));
                words = [.. after.Skip(known > 0 ? known : after.Count)];
            }
            // («ماهی یک بار | پیشرفت پروژه»، «بعد از جلسه | کارت را …»: when; «فوراً | حساب»: how)
            words = [.. words.Where(i => !p.Asides.Any(x => i >= x.From && i <= x.To) && !Lexicon.Manner.Contains(text.Word(i)))];
            // («خودش مدارک را کنترل می‌کند»: who, not what)
            while (words.Count > 1 && text.Word(words[0]) is "بار" or "نوبت" or "دفعه" or "خود" or "خودش") words.RemoveAt(0);
            // («از بین رزومه‌ها | افراد مناسب را»)
            if (words.Count > 2 && text.Word(words[0]) is "بین" or "میان" && words.FindIndex(i => text.Word(i) is "ها" or "های" || text.Word(i).EndsWith("ها", StringComparison.Ordinal)) is > 0 and var among && among + 1 < words.Count) words.RemoveRange(0, among + 1);
            while (words.Count > 1 && text.Word(words[^1]) is "ابتدا" or "مذکور" or "واصله" or "فوق" or "مربوطه" or "خود" or "نیز" or "سپس") words.RemoveAt(words.Count - 1);
            while (words.Count > 1 && text.Word(words[^1]) is "بر" or "عهده" or "با" or "هم") words.RemoveAt(words.Count - 1);
            // («دفاعیه‌اش»: whose it is)
            while (words.Count > 1 && text.Word(words[^1]) is "اش" or "شان" or "شون") words.RemoveAt(words.Count - 1);
            // «آخر کار هم | برگهٔ تسویه صادر بشه»، «او باید | پایانه را …»
            words = [.. words.Skip(words.FindLastIndex(i => text.Word(i) is "هم" or "نیز" or "او" or "وی" or "ایشان") + 1)];
            // («یک نفر … را بارگذاری می‌کند»، «ایشان …»: who, not what)
            if (words.Count > 0 && words.All(i => text.Word(i) is "یک" or "یکی" or "نفر" or "کسی" or "شخصی" or "فردی" or "ایشان" or "او" or "وی" or "اینها" or "انها" or "چیزی")) return null;
            return words.Count is 0 or > 6 || words.Any(i => text.Word(i) is "به" or "است" or "از" or "و" or "که" or "تا" or "در" or "برای" or "با" || text.Tokens[i].InParens) ? null : Bare(Joined(words), words[^1]);
        }

        // («توضیحاتش»: whose they are is no part of it)
        string Bare(string said, int last) => text.Tokens[last].Ending is { } its && said.EndsWith(its, StringComparison.Ordinal) ? said[..^its.Length].TrimEnd(' ', '\u200c') : said;

        // (words with others between them)
        string Joined(List<int> words)
        {
            var runs = new List<List<int>>();
            foreach (var i in words) if (runs.Count > 0 && runs[^1][^1] == i - 1) runs[^1].Add(i); else runs.Add([i]);
            return string.Join(' ', runs.Select(text.Raw));
        }
    }

    private string NoticeName(Passage p)
    {
        if (p.Title is { Length: > 0 } title) return PlanParser.Short(title.IndexOf('«') is > 6 and var said ? title[..said].TrimEnd(' ', ':', '-') : title, 60)!;
        // («به همان همکاری که درخواست داده بود»)
        var to = p.Toward is { } t ? " به " + (t.Kind == ActorKinds.Initiator && ComposerText.Words(t.Text).Contains("که") ? "درخواست‌کننده" : PersianText.Clean(t.Text)) : "";
        return PlanParser.Short((p.Channel == "sms" ? "پیامک" : p.Channel == "email" ? "ایمیل" : "اطلاع") + (p.Words.Any(i => _reading.Text.Word(i) == "نتیجه") ? " نتیجه" : "") + to, 80)!;
    }

    private string? Message(Passage p)
    {
        if (p.Message is { } said) return PlanParser.Short(said, 400);
        // «پیامک «صندوق شما تحویل شد»»
        var quoted = p.Words.Where(i => _reading.Text.Tokens[i].Quoted).ToList();
        return quoted.Count >= 2 ? PlanParser.Short(_reading.Text.Raw(quoted), 400) : null;
    }

    private static string DurationWords(string iso) => Raval.Modules.Bpm.Calendar.IsoDuration.TryParse(iso, out var d) ? Compile.CompileText.Duration(d, false) : "";

    // ------------------------------------------------------------------ the system's work

    private static readonly string[][] Tables = Lexicon.Phrases("جدول تصمیم");
    private static readonly string[][] Lists = Lexicon.Phrases("در فهرست", "در لیست", "در دفتر", "در بانک اطلاعات", "در فرم");

    private PlanStep System(Passage p)
    {
        var text = _reading.Text;
        var clause = p.Clauses[0];
        string? Name(int after) => Until(clause, after) is { Count: > 0 } at ? text.Raw(at).Trim('«', '»', ' ') : null;
        var step = new PlanStep { Id = NextId(), Kind = StepKinds.Operation, Actor = new PlanActor { Text = "سامانه", Kind = ActorKinds.System }, Fills = [] };
        for (var k = 0; k < clause.At.Count; k++)
        {
            if (text.Starts(clause.At[k], Tables) is > 0 and var t) { step.Operation = new PlanOperation { Type = "decision", Name = Name(k + t) ?? "" }; break; }
            if (text.Starts(clause.At[k], Lists) is > 0 and var l && !clause.At.Any(i => text.Word(i) == "استعلام")) { step.Operation = new PlanOperation { Type = "record", Name = Name(k + l) ?? "" }; break; }
        }
        step.Operation ??= new PlanOperation { Type = clause.At.Any(i => text.Word(i) == "استعلام") ? "inquiry" : "record", Name = clause.At.FindIndex(i => text.Word(i) == "از") is >= 0 and var of ? Name(of + 1) ?? "" : "" };
        // «استعلام شناسه ملی»، «محاسبه کسورات»: the words up to «از / با / در / توسط»
        var name = clause.At.SkipWhile(i => text.Starts(i, Lexicon.Leads) > 0 || text.Word(i) is "پس" or "از" or "تایید" || text.Tokens[i].Comma && false)
            .TakeWhile(i => text.Word(i) is not ("از" or "با" or "در" or "توسط" or "به" or "را") && !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.Continuous.Contains(text.Word(i))).Take(6).ToList();
        // («استعلام چک برگشتی گرفته می‌شود»)
        while (name.Count > 1 && text.Word(name[^1]) is "گرفته" or "انجام" or "اخذ" or "صورت" or "باید" or "بایستی") name.RemoveAt(name.Count - 1);
        // («کد ملی استعلام می‌شود»: «استعلام کد ملی»)
        if (name.Count > 1 && text.Word(name[^1]) == "استعلام") return Called2(step, $"{text.Raw(name[^1], name[^1])} {text.Raw(name.SkipLast(1).ToList())}", p.Title);
        step.Name = p.Title ?? (name.Count == 0 ? "کار سامانه" : PlanParser.Short((step.Operation.Type == "record" && !name.Any(i => text.Word(i) == "ثبت") ? "ثبت " : "") + text.Raw(name), 80)!);
        return step;
    }

    private static PlanStep Called2(PlanStep step, string name, string? title) { step.Name = title ?? PlanParser.Short(name, 80)!; return step; }

    /// <summary>A name after a word of the clause: quoted, or up to the verb.</summary>
    private List<int> Until(Clause c, int k)
    {
        var text = _reading.Text;
        var rest = c.At.Skip(k).ToList();
        if (rest.Count > 0 && text.Tokens[rest[0]].Quoted) return [.. rest.TakeWhile(i => text.Tokens[i].Quoted)];
        return [.. rest.TakeWhile(i => !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.Finite.Contains(text.Word(i)) && text.Word(i) is not ("انجام" or "ثبت" or "درج" or "را" or "محاسبه")).Take(6)];
    }

    // ================================================================== what is said about other steps

    private void Rejections()
    {
        foreach (var p in _reading.Passages.Where(p => p.Act == Act.Reject))
        {
            // a later instruction about one step («اگر او رد کرد …»): what it says stands, whatever was said before
            if (p.Of is { } of)
            {
                foreach (var s in _steps.Where(s => s.Passage == of)) { if (s.Step.Kind == StepKinds.Task) s.Step.Kind = StepKinds.Approval; Returns(s.Step, p); }
                continue;
            }
            if (p.Everywhere)
            {
                var all = _steps.Where(s => s.Step.Kind == StepKinds.Approval && (s.Passage.Index < p.Index || p.Clauses[0].Part > 0)).ToList();
                foreach (var s in p.Since is { } n ? all.TakeLast(n) : all) Returns(s.Step, p);
                continue;
            }
            // «اگر تأمین‌کننده در ردیف ۵ یا ۶ تصویب نشود»: those stages
            // («رد شد، برمی‌گردد مرحلهٔ ۳»، «… به مرحلهٔ ۳ بازگردانده می‌شود»: where it goes, not where it is refused)
            string Said(int i) => _reading.Text.Word(i);
            bool Goal(int i) => Said(i - 1) is "به" or "همان" or "برگردد" or "برمیگردد" or "برگرده" or "برمیگرده" or "بازگردد" or "گردد" or "گرده" or "پیش" or "سر" or "برگرداند";
            if (_reading.Text.StagesAt([.. p.When?.At ?? [], .. p.Words.Where(i => !Goal(i))]) is { Count: > 0 } rows && _steps.Where(s => s.Step.Kind is StepKinds.Approval or StepKinds.Task && s.Passage.Clauses.Any(c => rows.Contains(c.Stage))).ToList() is { Count: > 0 } there)
            {
                foreach (var s in there) { s.Step.Kind = StepKinds.Approval; Returns(s.Step, p); }
                continue;
            }
            var everywhere = p.Words.Concat(p.When?.At ?? []).Any(i => _reading.Text.Word(i) is "هر" or "همه" or "هرکدام" or "تاییدکننده" || _reading.Text.Word(i) == "تایید" && _reading.Text.Word(i + 1) == "کننده");
            var before = _steps.Where(s => s.Passage.Index < p.Index && s.Passage.Person && s.Step.Kind is StepKinds.Approval or StepKinds.Task && (s.Step.Fills is not [_] || s.Passage.Words.Any(i => Lexicon.Review.Contains(_reading.Text.Word(i)))) || s.Passage.Index < p.Index && s.Step.Kind == StepKinds.Approval).ToList();
            // «… تطبیق می‌دهد و ساعت تأییدشده را می‌نویسد، اگر نخواند رد»: what was said in the same sentence
            if (_steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person && s.Step.Kind is StepKinds.Approval or StepKinds.Task && s.Passage.Clauses.Count > 0 && p.Clauses.Count > 0 && s.Passage.Clauses[^1].Sentence == p.Clauses[0].Sentence) is { } near && !before.Contains(near)) before.Add(near);
            if (before.Count == 0) continue;
            var target = before[^1];
            // «در صورت تأیید اداره مالی پرداخت می‌کند و در صورت رد به متقاضی برمی‌گردد»: the «no» of the same approval, not of what its «yes» leads to
            if (target.Step.Kind == StepKinds.Task && target.Passage.When is { } yes && _reading.Approved(yes) && before.LastOrDefault(s => s.Passage.Index < target.Passage.Index && s.Step.Kind == StepKinds.Approval) is { } decided) target = decided;
            var whose = target;
            // «مدیر مالی تأیید می‌کند و حسابداری واریز می‌کند. اگر فاکتور ناخوانا بود به کارمند برگردانده شود»: whoever looked at it, not whoever pays at the end
            if (target.Step.Kind == StepKinds.Task && p.When is { At.Count: > 0 } fault && target.Passage.Clauses.Count > 0 && fault.Sentence != target.Passage.Clauses[^1].Sentence && target.Passage.Clauses.Any(c => _reading.VerbNoun(c) is { } deed && ProcessReading.Fulfils.Contains(deed)))
            {
                var things = fault.At.Select(_reading.Text.Word).Where(w => w.Length > 2 && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Flaws.Contains(w) && !Lexicon.Findings.Contains(w) && w is not ("اگر" or "چنانچه" or "صورت")).ToList();
                target = before.LastOrDefault(s => s != target && (Reviews(s) || s.Passage.Words.Any(i => _reading.Text.Word(i) is "تطبیق" or "کنترل" or "مقایسه")) && things.Any(w => s.Passage.Words.Any(i => ProcessText.SameWord(_reading.Text.Word(i), w))))
                    ?? before.LastOrDefault(s => s != target && s.Step.Kind == StepKinds.Approval) ?? target;
            }
            // «اگر مدیر مستقیم موافقت نکرد، …»: that approval
            if ((p.When ?? p.Clauses.FirstOrDefault()) is { } said && _reading.Named(said) is { Count: > 0 } named && before.LastOrDefault(s => named.Any(n => n.Kind == s.Step.Actor?.Kind && n.Name == s.Step.Actor?.Name)) is { } theirs) target = theirs;
            // «مدیر مالی و معاون شعبه هم‌زمان تأیید می‌کنند. اگر یکی از آن‌ها رد کند …»: either of them
            if (!everywhere && target == whose && (p.When ?? p.Clauses.FirstOrDefault())?.At.Any(i => _reading.Text.Word(i) is "یکی" or "یکیشون" or "هرکدوم" or "کسی") == true)
            {
                var those = Plan.Steps.FirstOrDefault(d => d.Kind == StepKinds.Parallel && d.Branches.Any(b => b.Steps.Contains(target.Step))) is { } together
                    ? before.Where(s => together.Branches.Any(b => b.Steps.Contains(s.Step))).ToList() : before.Where(s => s.Passage == target.Passage).ToList();
                if (those.Count < 2) those = [.. before.Where(s => s.Step.Kind == StepKinds.Approval && s.Step.OnReject is null)];
                // («هم‌زمان پیش‌نویس را بررسی می‌کنند. اگر یکی از آن‌ها رد کند …»: each of them decides)
                foreach (var s in those.Where(s => s != target && (s.Step.Kind == StepKinds.Approval || s.Step.Kind == StepKinds.Task && s.Passage == target.Passage))) { s.Step.Kind = StepKinds.Approval; Returns(s.Step, p); }
            }
            // «بررسی می‌کند و اگر ایراد داشت برمی‌گردد»: whoever can send it back decides
            if (target.Step.Kind == StepKinds.Task && !everywhere) target.Step.Kind = StepKinds.Approval;
            if (everywhere)
            {
                // («هم‌زمان بررسی می‌کنند و هر کدام نظر خود را می‌نویسند. اگر هر کدام رد کردند …»: those who look at it decide)
                if (!before.Any(s => s.Step.Kind == StepKinds.Approval)) foreach (var s in before.Where(s => s.Passage == target.Passage)) s.Step.Kind = StepKinds.Approval;
                foreach (var s in before.Where(s => s.Step.Kind == StepKinds.Approval && s.Step.OnReject is null)) Returns(s.Step, p);
            }
            else
            {
                Returns(target.Step, p);
                // «تا ۵۰ میلیون … رئیس شعبه، … در غیر این صورت کمیته اعتباری. اگر رد شد، …»: whichever of them it was
                if (target == before[^1] && target.Passage.Clauses.Count > 0 && (p.When ?? p.Clauses.FirstOrDefault()) is { } after && after.Sentence != target.Passage.Clauses[^1].Sentence && Plan.Steps.FirstOrDefault(d => d.Kind == StepKinds.Decision && d.Branches[^1].Steps.LastOrDefault() == target.Step) is { } decision
                    // («سپس اگر …»: a step of its own, not another case)
                    && decision.Branches.Skip(1).All(b => _steps.FirstOrDefault(s => s.Step == b.Steps.FirstOrDefault())?.Passage is { Clauses.Count: > 0 } one && !_reading.Text.Opens(one.When ?? one.Clauses[0], Lexicon.Next) && !_reading.Text.Opens(one.Clauses[0], Lexicon.Next)))
                    foreach (var s in decision.Branches.Select(b => b.Steps.LastOrDefault()).OfType<PlanStep>().Where(s => s.Kind == StepKinds.Approval && s.OnReject is null)) Returns(s, p);
            }
        }
    }

    /// <summary>What a refusal of a step does: where the case goes, and to whose step when the text names one that is not right before it.</summary>
    private void Returns(PlanStep step, Passage said)
    {
        // «اگر ایراد داشت برای اصلاح به متقاضی و اگر غیرقابل قبول بود پرونده بسته می‌شود»: one «no» of a step does one thing
        // (what a later instruction says of it stands, in whatever order they are read)
        var later = (said.When ?? said.Clauses.FirstOrDefault())?.Part > 0;
        if (!later && _instructed.Contains(step)) return;
        if (later) _instructed.Add(step);
        if (said.Of is null && !later && _returned.Contains(step) && step.OnReject is { } first && first != said.Back && (first, said.Back) is (not "continue", not "continue"))
        {
            var kept = first == "end" ? said.Back : first;
            Notes.Add($"شرح برای رد در «{step.Name}» دو راه گفته است؛ {(kept == "end" ? "پایان پرونده" : "برگشت برای اصلاح")} گذاشته شد{(kept == "initiator" ? " و آغازکننده در آن مرحله می‌تواند انصراف هم بدهد تا پرونده بسته شود" : "")}.");
            if (first == kept) return;
        }
        _returned.Add(step);
        (step.OnReject, step.RejectTo) = (said.Back, null);
        // («درخواست‌دهنده تأیید کند که مشکل حل شده. اگر حل نشده بود دوباره برگردد به پشتیبانی»: whoever asked, and now says how it went, does not send it to themselves)
        if (step is { Actor.Kind: ActorKinds.Initiator, OnReject: "initiator" } && PlanParser.Flatten(Plan.Steps).TakeWhile(s => s != step).Any(s => s is { Kind: StepKinds.Task or StepKinds.Approval, Actor.Kind: not ActorKinds.Initiator })) { step.OnReject = "previous"; return; }
        if (said is not { Back: "previous", BackTo: { } to }) return;
        if (to.Act == Act.Start) { step.OnReject = "initiator"; return; }
        var all = PlanParser.Flatten(Plan.Steps).ToList();
        if (_steps.LastOrDefault(s => s.Passage == to && s.Step != step && s.Step.Kind is StepKinds.Task or StepKinds.Approval && all.IndexOf(s.Step) < all.IndexOf(step)) is { } back && back.Step != Before(Plan.Steps, step)) step.RejectTo = back.Step.Id;
    }

    /// <summary>Approvals the text says what a refusal of does.</summary>
    private readonly HashSet<PlanStep> _returned = [];
    /// <summary>Those of them a later instruction speaks of.</summary>
    private readonly HashSet<PlanStep> _instructed = [];

    /// <summary>The step a person does (or the block) right before one, on its way.</summary>
    private static PlanStep? Before(List<PlanStep> steps, PlanStep step)
    {
        PlanStep? last = null;
        foreach (var s in steps)
        {
            if (s == step) return last;
            foreach (var b in s.Branches) if (b.Steps.Contains(step)) return Before(b.Steps, step) ?? last;
            if (s.Kind is StepKinds.Task or StepKinds.Approval || s.Branches.Count > 0) last = s;
        }
        return last;
    }

    /// <summary>
    /// «کمیته امتیاز را ثبت کند. مدیر مالی و مدیر منابع انسانی تأیید کنند. اگر امتیاز کمتر از ۶ بود پروژه رد شود»: what ends the case by something an earlier step found
    /// out is asked right after that step, not once others have approved what is refused anyway. The person is told.
    /// </summary>
    private void Sooner()
    {
        for (var i = 2; i < Plan.Steps.Count; i++)
        {
            if (Plan.Steps[i] is not { Kind: StepKinds.Decision, OnlyIf: null } asks || asks.Branches.Where(b => b.Steps.Count > 0).ToList() is not [{ When: { } when, Steps: [.., { Kind: StepKinds.End }] } ends] || ends.Steps.Any(s => s.Kind is not (StepKinds.Notify or StepKinds.End))) continue;
            if (TextEvidence.Conditions([asks]).Any(c => c.All.Count + c.Any.Count == 0 && string.IsNullOrWhiteSpace(c.Field))) continue;
            var fields = TextEvidence.Compared([asks]).ToList();
            if (fields.Count == 0) continue;
            // (what whoever starts entered is there already)
            bool Entered(int by, string f) => Plan.Steps.Take(by + 1).Any(s => s is { OnlyIf: null, Kind: StepKinds.Task or StepKinds.Approval } && s.Fills.Any(x => PlanParser.SameLabel(x, f)));
            var later = fields.Where(f => Entered(i - 1, f)).ToList();
            if (later.Count == 0 || fields.Count != later.Count && fields.Except(later).Any(f => !_labels.Any(l => PlanParser.SameLabel(l.Label, f)))) continue;
            var found = Plan.Steps.FindLastIndex(i - 1, i, s => s is { OnlyIf: null, Kind: StepKinds.Task or StepKinds.Approval } && later.Any(f => s.Fills.Any(x => PlanParser.SameLabel(x, f))));
            if (found >= 0 && !later.All(f => Entered(found, f))) continue;
            // («فرم نظر …، فرم حکم …. اگر رئیس شعبه مخالف بود درخواست رد می‌شود»: after the last of them it would end what is at its end anyway)
            var last = i == Plan.Steps.Count - 1 && asks.Branches.All(b => b.Steps.Count == 0 || b == ends);
            if (found < 0 || i - found < 2 || !last && Plan.Steps.Skip(found + 1).Take(i - found - 1).Any(s => s is not { Kind: StepKinds.Approval, OnlyIf: null, Fills.Count: 0 })) continue;
            Plan.Steps.RemoveAt(i);
            Plan.Steps.Insert(found + 1, asks);
            Notes.Add($"«{when.Text}» همان‌جا که «{fields[0]}» ثبت می‌شود (پس از «{Plan.Steps[found].Name}») سنجیده می‌شود، تا درخواستی که رد می‌شود به مرحله‌های بعد نرود.");
        }
    }

    /// <summary>
    /// «در هر صورت نتیجه به متقاضی پیامک شود»: after an approval whichever way it went — a refusal goes on, and what is between the two is of
    /// what was approved. Where an approval among them is given only sometimes, the text is not followed so far, and that is told.
    /// </summary>
    private void EitherWay()
    {
        for (var i = 1; i < Plan.Steps.Count; i++)
        {
            var step = Plan.Steps[i];
            if (_steps.FirstOrDefault(s => s.Step == step)?.Passage is not { Clauses.Count: > 0, When: null, Otherwise: false } said || !_reading.EitherWay(said.Clauses[0])) continue;
            var approvals = Plan.Steps.Take(i).Where(s => s is { Kind: StepKinds.Approval, OnReject: null }).ToList();
            // («برای وارث اداره حقوقی تأیید کند و بعد …. نتیجه هر چه بود …»: approvals of one way only, with nothing between the ways and this; not «در هر دو صورت حسابداری …», which is of the two ways)
            if (approvals.Count == 0 && step.Kind == StepKinds.Notify && !said.Clauses[0].At.Take(4).Any(k => _reading.Text.Word(k) is "دو" or "سه" or "چهار" or "هردو") && i == 1 + Plan.Steps.FindIndex(s => s.Branches.Count > 0) && Plan.Steps[i - 1] is { Kind: StepKinds.Decision } ways && ways.Branches.SelectMany(b => PlanParser.Flatten(b.Steps)).All(s => s.Branches.Count == 0))
            {
                foreach (var way in ways.Branches) Onward(way.Steps, way.Steps.Count, [.. way.Steps.Where(s => s is { Kind: StepKinds.Approval, OnReject: null })]);
                continue;
            }
            if (approvals.Count == 0) continue;
            if (approvals.Any(a => a.OnlyIf is not null) || Plan.Steps.Take(i).Any(s => s.Branches.Count > 0)) { Notes.Add($"شرح می‌گوید «{step.Name}» در هر صورت انجام شود؛ اگر پرونده پیش از آن رد شود، بسته می‌شود و به این مرحله نمی‌رسد."); continue; }
            Onward(Plan.Steps, i, approvals);
        }

        // a refusal goes on, and what is after it is of what was approved
        static void Onward(List<PlanStep> steps, int until, List<PlanStep> approvals)
        {
            if (approvals.Count == 0) return;
            for (var k = steps.IndexOf(approvals[0]) + 1; k < until; k++)
            {
                var given = new PlanCondition { Text = "در صورت تأیید", Step = approvals.Last(a => steps.IndexOf(a) < k).Id, Outcome = "approve" };
                steps[k].OnlyIf = steps[k].OnlyIf is { } has ? new PlanCondition { All = [has, given] } : given;
            }
            foreach (var a in approvals) a.OnReject = "continue";
        }
    }

    private void Exemptions()
    {
        foreach (var p in _reading.Passages.Where(p => p.Act == Act.Exempt))
        {
            var clause = p.Clauses[0];
            if (p.OfStage is { } stage)
            {
                var about0 = ConditionReader.Read(_reading, clause, _labels);
                if (about0.OnOutcome) continue;
                foreach (var s in _steps.Where(s => s.Passage.Person && s.Passage.Clauses.Any(c => c.Stage == stage)))
                    if (p.Included) s.Step.OnlyIf = s.Step.OnlyIf is null ? null : new PlanCondition { Text = s.Step.OnlyIf.Text + " یا " + about0.Condition.Text, Any = [s.Step.OnlyIf, about0.Condition] };
                    else if (ConditionReader.Not(about0.Condition) is { } besides) s.Step.OnlyIf = s.Step.OnlyIf is { } has ? new PlanCondition { All = [has, besides] } : besides;
                continue;
            }
            var steps = _steps.Where(s => s.Passage.Index < p.Index && s.Passage.Person).ToList();
            // «برای سفته و سپرده از این مرحله بگذرید» of a later instruction
            if (p.Of is { } of)
            {
                var skipped = ConditionReader.Read(_reading, p.When ?? clause, _labels);
                if (!skipped.OnOutcome && ConditionReader.Not(skipped.Condition) is { } otherwise)
                    foreach (var s in _steps.Where(s => s.Passage == of && !Says(s.Step.OnlyIf, otherwise))) s.Step.OnlyIf = s.Step.OnlyIf is { } has ? new PlanCondition { All = [has, otherwise] } : otherwise;
                continue;
            }
            // («خرید زیر ۱۰۰ میلیون تومان نیاز به تأیید مدیر مالی ندارد. کارمند … ثبت می‌کند، … مدیر مالی تأیید می‌کند»: said before what it frees)
            if (!steps.Any(s => s.Step.Kind == StepKinds.Approval)) steps = [.. _steps.Where(s => s.Passage.Person)];
            bool Theirs(ReadStep s) => p.Who.Any(w => w.Actor.Kind == s.Step.Actor?.Kind && w.Actor.Name == s.Step.Actor?.Name);
            var target = p.Who.Count > 0
                ? steps.LastOrDefault(Theirs) ?? _steps.FirstOrDefault(s => s.Passage.Person && s.Passage.Index > p.Index && s.Step.Kind == StepKinds.Approval && Theirs(s))
                : steps.Select((s, i) => (s, i, score: _reading.Text.Covers(s.Step.Name + " " + s.Step.Actor?.Name, clause.At.SkipWhile(i => _reading.Text.Word(i) is not ("نیازی" or "نیاز"))))).Where(x => x.score > 0)
                    .OrderByDescending(x => x.score).ThenByDescending(x => x.i).Select(x => x.s).FirstOrDefault()
                  ?? steps.LastOrDefault(s => s.Step.Kind == StepKinds.Approval);
            // (nobody of that name approves anything before it)
            if (target is null) { Doubt(_reading.Text.Raw(clause.At)); continue; }
            var about = new Clause { At = [.. clause.At.TakeWhile(i => _reading.Text.Word(i) is not ("نیازی" or "نیاز"))] };
            var said = p.When is { } when ? ConditionReader.Read(_reading, when, _labels) : ConditionReader.Read(_reading, about, _labels);
            if (said is not { OnOutcome: false, Fact: null } || PlanParser.Opposite(said.Condition) is not { } needed) continue;
            // («… نیازی به تأیید ندارد», after «مدیر مستقیم تأیید می‌کند. اگر … بیشتر از ۵ روز باشد مدیر منابع انسانی هم …»: no approval at all, not only «بررسی حقوقی»; one that is asked for more than that anyway stays as it is)
            var any = p.Who.Count == 0 && target.Step.Kind == StepKinds.Approval && clause.At.Select(_reading.Text.Word).SkipWhile(w => w is not ("نیازی" or "نیاز")).Skip(2).TakeWhile(w => !Lexicon.Negative.Contains(w)).All(Lexicon.Approve.Contains);
            foreach (var free in any ? steps.Where(s => s.Step.Kind == StepKinds.Approval) : [target])
                // (in a way of a decision that such a case never goes)
                if (free != target && PlanParser.Flatten(Plan.Steps).SelectMany(s => s.Branches).FirstOrDefault(b => b.Steps.Contains(free.Step))?.When is { } way && ConditionRanges.Of(way, said.Condition) == ConditionRelation.Apart) continue;
                else if (free.Step.OnlyIf is not { } has) free.Step.OnlyIf = needed;
                else if (ConditionRanges.Of(has, said.Condition) is var lies && lies is not (ConditionRelation.Apart or ConditionRelation.Unknown)) free.Step.OnlyIf = new PlanCondition { All = [has, needed] };
                else if (lies == ConditionRelation.Apart) Settled.Add(clause.Index);
        }
    }

    /// <summary>
    /// «رئیس شعبه تأیید می‌کند. اگر مبلغ بیشتر از … باشد کمیته اعتباری به‌جای رئیس شعبه تأیید می‌کند»: then the one, otherwise the other — a
    /// decision, where the two stand side by side.
    /// </summary>
    private void InPlaceOf()
    {
        foreach (var made in _steps.Where(s => s.Step.Kind is StepKinds.Task or StepKinds.Approval && s.Passage.Clauses.Count > 0 && s.Passage.Clauses[0].Part == 0).ToList())
        {
            if (_reading.InPlaceOf(made.Passage) is not { } of) continue;
            var at = Plan.Steps.IndexOf(made.Step);
            if (at < 0 || Plan.Steps.Take(at).LastOrDefault(s => s.Kind == made.Step.Kind && s.OnlyIf is null && s.Actor is { } a && a.Kind == of.Kind && ComposerText.Norm(a.Name ?? a.Text) == ComposerText.Norm(of.Name ?? of.Text)) is not { } theirs) { Doubt(_reading.Text.Raw(made.Passage.Clauses[0].At)); continue; }
            var before = Plan.Steps.IndexOf(theirs);
            if (made.Step.OnlyIf is not { } when) { Plan.Steps.RemoveAt(before); _steps.RemoveAll(s => s.Step == theirs); continue; }
            if (before != at - 1)
            {
                if (ConditionReader.Not(when) is { } otherwise) theirs.OnlyIf = otherwise; else Doubt(when.Text);
                continue;
            }
            var step = new PlanStep { Id = NextId(), Kind = StepKinds.Decision, Name = Field(when) is { } f ? PlanParser.Short(f, 60) + "؟" : "تصمیم" };
            made.Step.OnlyIf = null;
            step.Branches.Add(new PlanBranch { When = when, Name = BranchName(when), Steps = [made.Step] });
            step.Branches.Add(new PlanBranch { Otherwise = true, Name = "در غیر این صورت", Steps = [theirs] });
            Plan.Steps.RemoveRange(before, 2);
            Plan.Steps.Insert(before, step);
            _steps.Insert(_steps.FindIndex(s => s.Step == theirs), new ReadStep(step, made.Passage, null));
        }
    }

    /// <summary>A condition holds another already.</summary>
    private static bool Says(PlanCondition? has, PlanCondition other) => has is not null && (has.All.Any(x => Says(x, other))
        || has.Field is { } f && other.Field is { } g && PlanParser.SameLabel(f, g) && has.Op == other.Op && ComposerText.Norm(has.Value) == ComposerText.Norm(other.Value) && has.Values.Select(ComposerText.Norm).Order().SequenceEqual(other.Values.Select(ComposerText.Norm).Order()));

    /// <summary>«ظرف ۲ روز تأیید می‌کند. اگر تا ۴ روز تأیید نکرد …»: two days past the deadline; as long as the deadline is at the deadline.</summary>
    private static string Past(string due, string since)
    {
        if (!IsoDuration.TryParse(due, out var limit) || !IsoDuration.TryParse(since, out var passed) || ProcessText.SameTime(due, since) || passed.Approximate <= limit.Approximate) return "";
        var more = passed.Approximate - limit.Approximate;
        return more.TotalDays == Math.Floor(more.TotalDays) ? $"P{more.TotalDays:0}D" : $"PT{Math.Ceiling(more.TotalHours):0}H";
    }

    /// <summary>What begins the name of a fact that is asked a second time («این بار پرداخت کرد»).</summary>
    private const string AskedAgain = "این بار ";

    /// <summary>«اگر ۱۰ روز بعد هم پرداخت نشد»: waited for and asked again only where it was not so the first time, and what comes of it comes of both.</summary>
    private void Again()
    {
        const string again = AskedAgain;
        var all = PlanParser.Flatten(Plan.Steps).ToList();
        foreach (var check in all.Where(s => s.OnlyIf is null && s.Fills.Any(f => f.StartsWith(again, StringComparison.Ordinal))))
        {
            var fact = check.Fills.First(f => f.StartsWith(again, StringComparison.Ordinal));
            // (as a condition of a step, or as one way of a decision: «اگر تا ۱۰ روز پرداخت نکرد … تماس می‌گیرد، وگرنه رسید صادر می‌کند»)
            if (all.TakeWhile(s => s != check).SelectMany(s => s.Branches.Select(b => b.When).Prepend(s.OnlyIf)).OfType<PlanCondition>().LastOrDefault(c => c is { Field: { } f, Op: ConditionOps.IsFalse } && (PlanParser.SameLabel(f, fact[again.Length..]) || OneFact(f, fact[again.Length..]))) is not { } first) continue;
            PlanCondition First() => new() { Text = first.Text, Field = first.Field, Op = first.Op, Value = first.Value };
            PlanCondition Both(PlanCondition then) => new() { Text = then.Text, All = [First(), then] };
            bool Reads(PlanCondition? c) => c?.Field is { } f && PlanParser.SameLabel(f, fact);
            var list = Plan.Steps.Contains(check) ? Plan.Steps : all.SelectMany(s => s.Branches).First(b => b.Steps.Contains(check)).Steps;
            if (list.IndexOf(check) is > 0 and var at && list[at - 1] is { Kind: StepKinds.Wait, OnlyIf: null } wait) wait.OnlyIf = First();
            check.OnlyIf = First();
            foreach (var s in all.SkipWhile(s => s != check).Skip(1))
            {
                if (Reads(s.OnlyIf)) s.OnlyIf = Both(s.OnlyIf!);
                if (!s.Branches.Any(b => Reads(b.When))) continue;
                // «… و اگر ۱۰ روز بعد هم پرداخت نکرد پرونده بسته می‌شود»: a case that was right the first time was not asked again, and that is no «no» — it goes past the
                // decision, or the other way where something is done there
                if (s.Branches.Where(b => !Reads(b.When)).All(b => b.Steps.Count == 0) && s.Branches.Count(b => Reads(b.When)) == 1) s.OnlyIf = s.OnlyIf is { } has ? Both(has) : First();
                else foreach (var b in s.Branches.Where(b => Reads(b.When)))
                    if (b.When!.Op == ConditionOps.IsFalse) b.When = Both(b.When);
                    else if (s.Branches.Any(x => x.Otherwise)) b.When = new PlanCondition { Text = b.When.Text, Any = [new PlanCondition { Text = first.Text, Field = first.Field, Op = ConditionOps.IsTrue }, b.When] };
                    else (b.When, b.Otherwise, b.Name) = (null, true, "در غیر این صورت");
            }
        }
    }

    /// <summary>The same thing, said with another verb or without what it is done on («پرداخت کرد» — «پرداخت شد»، «کتاب را پس داد» — «پس داد»، «کالا را فرستاد» — «فرستاده است»).</summary>
    private static bool OneFact(string first, string then)
    {
        static List<string> Of(string s) => [.. ComposerText.Words(s).Where(w => w is not ("را" or "رو" or "هم" or "است" or "بود")).Select(w => w is "کرد" or "شد" or "شده" or "کرده" or "نمود" ? "کرد" : w.Length > 3 && w[^1] == 'ه' ? w[..^1] : w)];
        var (a, b) = (Of(first), Of(then));
        return b.Count > 0 && b.All(a.Contains) && b.Any(w => w != "کرد");
    }

    private void Escalations()
    {
        foreach (var p in _reading.Passages.Where(p => p.Act == Act.Escalate))
        {
            // «اگر یک روز از مهلت بودجه گذشت»: the step it speaks of, else the last with a deadline
            var words = (p.When?.At ?? []).Select(_reading.Text.Word).Where(w => w.Length > 3 && !Lexicon.Filler.Contains(w) && !Lexicon.Units.Contains(w) && w is not ("مهلت" or "گذشت" or "گذشته" or "بگذرد" or "انجام" or "پاسخ" or "کاری" or "اداری" or "اگر" or "تمام" or "پایان" or "سپری" or "منقضی" or "فرصت" or "زمان" or "موعد" or "رسید" or "سررسید" or "مانده")).ToList();
            // «فقط در مورد اداره حقوقی، اگر مهلت بگذرد …»: theirs
            var named = p.Clauses.Concat(p.When is { } on ? [on] : []).SelectMany(_reading.Named).Where(n => p.Toward is null || n.Kind != p.Toward.Kind || n.Name != p.Toward.Name).ToList();
            var theirs = _steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person && named.Any(n => n.Kind == s.Step.Actor?.Kind && n.Name == s.Step.Actor?.Name && n.Levels == s.Step.Actor?.Levels && (n.Name is not null || n.Kind is ActorKinds.InitiatorManager or ActorKinds.ManagerChain)));
            var target = (p.Of is { } its ? _steps.LastOrDefault(s => s.Passage == its) : null) ?? theirs
                ?? _steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person && s.Step.Due is not null && words.Any(w => s.Passage.Words.Any(i => ProcessText.SameWord(_reading.Text.Word(i), w))))
                // (a message while a step waits is of the one just told of)
                ?? (p.Before || p.Every is not null ? _steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person && (!p.Before || s.Step.Due is not null)) : null)
                ?? _steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person && s.Step.Due is not null) ?? _steps.LastOrDefault(s => s.Passage.Index < p.Index && s.Passage.Person);
            // «هر مرحله دو روز مهلت دارد و اگر دیر شد …» before any of them is told
            // «ناظر یک هفته و مدیر پروژه سه روز وقت دارند. اگر هر کدام دیر کرد …»: those whose deadlines were told right before
            var both = theirs is null ? Those(p) : [];
            var everywhere = p.Everywhere && (theirs is null || p.Of is not null) || both.Count > 1;
            var each = both.Count > 1 ? both : everywhere ? _steps.Where(s => s.Passage.Person && s.Step.Due is not null).ToList() : [];
            target ??= each.FirstOrDefault();
            if (target is null) { Doubt(string.Join(' ', p.Clauses.Where(c => c.At.Count > 0).Select(c => _reading.Text.Raw(c.At)))); continue; }
            var to = p.Toward is null ? null : Clone(p.Toward);
            if (to is { Kind: ActorKinds.SameAs }) Same(to, p);
            foreach (var other in to?.Or ?? []) if (other.Kind == ActorKinds.SameAs) Same(other, p);
            // «در پایان مهلت به خود اداره مالی یادآوری می‌شود»: whoever is late
            var late = to is not null && (to.Kind == ActorKinds.SameAs && (to.Step == target.Step.Id || ComposerText.Words(to.Text).FirstOrDefault() == "خود") || to.Name is not null && to.Kind == target.Step.Actor?.Kind && to.Name == target.Step.Actor.Name);
            // («اگر تا تاریخ بازگشت برنگشت …»: that day is the deadline)
            if (_reading.Moments.Is(p.Pause) && !p.Before && p.When is not null) { target.Step.Due ??= p.Pause; if (target.Step.Due == p.Pause) (p.Pause, p.FromStart) = (null, false); }
            // «در هر مرحله یک روز قبل از پایان مهلت به مسئولش یادآوری شود»: each of them
            List<ReadStep> of = each.Count > 0 ? each : [target];
            // («… به خزانه، وگرنه به پشتیبانی. واحد مربوطه باید ظرف ۳ ساعت …»، «فوری ظرف ۴ ساعت و عادی ظرف ۲ روز»: whichever way the case went)
            if (!everywhere && !p.Before && p.Every is null)
                of.AddRange(_steps.Where(s => s != target && s.Step is { Due: not null, Escalation: null } && s.Passage.Index < p.Index && s.Passage is { Person: true, Conditional: true } && target.Passage.Conditional && target.Step.Due is not null
                    && (s.Passage.Clauses.Any(c => c.HasVerb && target.Passage.Clauses.Contains(c) && _reading.Text.Durations.Any(d => c.At.Contains(d.From))) || s.Step.Actor is { } a && target.Step.Actor is { } b && Alike(a, b))));
            // («کارت را اداره بانکداری … ظرف سه روز بررسی می‌کند. تسهیلات را اداره اعتبارات ظرف سه روز بررسی می‌کند. یک روز قبل از پایان مهلت به او یادآوری شود»: of each of them)
            if (!everywhere && theirs is null && p.Of is null && p.Clauses.Count > 0 && target.Passage.Clauses.All(c => c.Sentence < p.Clauses[0].Sentence)) of.AddRange(OtherWays(target).Where(s => !of.Contains(s) && (p.Before || p.Every is not null || s.Step.Escalation is null)));
            foreach (var s in of)
            {
                // (whom the engine tells where nobody is named; whoever asked has the manager the text means)
                var boss = p.TheirBoss && s.Step.Actor is not { Kind: ActorKinds.Initiator };
                Level(s.Step, p, late || to is null || boss ? null : Clone(to), boss, late ? "remind" : p.Channel ?? "remind");
            }
        }
    }

    /// <summary>The same work on the other ways of the decision a step is one way of, each with a deadline as it has.</summary>
    private IEnumerable<ReadStep> OtherWays(ReadStep of)
    {
        var all = PlanParser.Flatten(Plan.Steps).ToList();
        var ways = all.FirstOrDefault(d => d.Kind == StepKinds.Decision && d.Branches.Any(b => b.Steps.Contains(of.Step)))?.Branches.Where(b => !b.Steps.Contains(of.Step)).SelectMany(b => b.Steps)
            // (still steps one after another, each for another choice of the same information)
            ?? (of.Step.OnlyIf is { } own ? all.TakeWhile(s => s != of.Step).Reverse().TakeWhile(s => s.OnlyIf is { } other && Exclusive(own, other)) : []);
        return _steps.Where(s => ways.Contains(s.Step) && s.Step.Kind == of.Step.Kind && (s.Step.Due is null) == (of.Step.Due is null) && _reading.SameVerb(s.Passage, of.Passage));
    }

    /// <summary>The steps «هر کدام» of a sentence about being late speaks of: those with the deadlines the sentence before (or itself) told; none where it says no such word.</summary>
    private List<ReadStep> Those(Passage p)
    {
        var text = _reading.Text;
        var at = (p.When?.At ?? []).Concat(p.Clauses.SelectMany(c => c.At)).ToList();
        if (at.Count == 0 || !at.Any(i => text.Word(i) is "هرکدام" or "هریک" || text.Word(i) == "هر" && text.Word(i + 1) is "کدام" or "یک" or "کس" && !(text.Word(i + 2) == "از" && text.Word(i + 3) is "مراحل" or "مرحله" or "این"))) return [];
        var here = text.SentenceOf(at.Min());
        var told = new List<SaidDuration>();
        for (var s = here; s >= 0 && here - s <= 5; s--)
        {
            var its = text.Durations.Where(d => d.Kind == SaidDuration.Deadline && !at.Contains(d.From) && text.SentenceOf(d.From) == s).ToList();
            if (its.Count == 0 && s < here) break;
            told.AddRange(its);
        }
        return told.Count < 2 ? [] : [.. _steps.Where(s => s.Passage.Person && s.Passage.Index < p.Index && s.Step.Due is { } due && told.Any(d => ProcessText.SameTime(due, d.Iso) || due == d.Iso)).TakeLast(told.Count)];
    }

    /// <summary>One thing said to come of a step that waits or is late. The last thing done with a late step is its escalation; what somebody is only told besides is a reminder.</summary>
    private void Level(PlanStep step, Passage p, PlanActor? to, bool boss, string action)
    {
        var due = _reading.Moments.Is(step.Due) ? null : step.Due;
        // «یک روز قبل از پایان مهلت»، «هر روز»، «بعد از ۲ روز» (of 5)
        var early = p.FromStart && due is not null && p.Pause is not null && Sooner(p.Pause, due);
        if (p.Before || p.Every is not null || action is "remind" or "notify" && (early || p is { When: null, FromStart: true }))
        {
            string? ofDay = null;
            // (a day the case knows, said of a step without a deadline of its own, is its deadline: «یک روز قبل از تاریخ سررسید به او یادآوری شود»)
            if (p.FromStart && _reading.Moments.Is(p.Pause) && PlanMoment.Of(_reading.Moments.Of(p.Pause)) is { } day)
            {
                var said = string.Join(' ', p.Clauses.Where(c => c.At.Count > 0).Select(c => _reading.Text.Raw(c.At)));
                if (step.Due is null)
                {
                    Notes.Add($"شرح برای «{step.Name}» مهلتی نگفته است؛ «{day.Label}» مهلت آن گذاشته شد تا یادآوری نسبت به آن فرستاده شود.");
                    step.Due = new PlanMoment(day.Label).ToString();
                }
                // «تا یک روز قبل از تاریخ جلسه سالن را آماده می‌کند. دو روز قبل از تاریخ جلسه به او یادآوری شود»: a day before that deadline
                if (Since(step.Due, day) is not { } from)
                {
                    Notes.Add($"شرح می‌گوید «{PlanParser.Short(said, 100)}»، ولی مهلت «{step.Name}» به «{day.Label}» بسته نیست. یادآوری هر مرحله از رسیدن کار یا از پایان مهلت آن شمرده می‌شود، پس گذاشته نشد؛ بگویید چند روز پیش از پایان مهلت فرستاده شود.");
                    Doubt(said);
                    return;
                }
                // (after the deadline is over: is it that day they are reminded of, or something else?)
                if (from is { Shift: not null, Before: false }) Doubt(said);
                ofDay = from.ToString();
            }
            var reminder = new PlanReminder
            {
                At = ofDay ?? (p.Before ? $"[{PlanMoment.Deadline}] - {p.Pause}" : p.FromStart ? due is not null && ProcessText.SameTime(due, p.Pause!) ? $"[{PlanMoment.Deadline}]" : p.Pause!
                    : p.When is null ? p.Pause ?? "" : step.Due is null ? p.Pause ?? "" : p.Pause is null ? $"[{PlanMoment.Deadline}]" : $"[{PlanMoment.Deadline}] + {p.Pause}"),
                Every = p.Every, To = to, Manager = boss,
            };
            if (p.Both) step.Reminders.Add(new PlanReminder { At = reminder.At, Every = reminder.Every });
            step.Reminders.Add(reminder);
            return;
        }
        // («تا سه روز قبل از تاریخ شروع تأیید کند. اگر تا تاریخ شروع تأیید نکرد …»: three days past the deadline)
        var past = p.FromStart && _reading.Moments.Is(p.Pause) && PlanMoment.Of(_reading.Moments.Of(p.Pause)) is { } until && Since(step.Due, until) is { Shift: { } more, Before: false } ? more : "";
        var level = new PlanEscalation { After = p.FromStart && step.Due is not null ? due is null ? past : Past(due, p.Pause!) : p.Pause ?? "", Action = action, To = to };
        if (step.Escalation is not { } was) { step.Escalation = level; return; }
        static bool Tells(PlanEscalation e) => e.Action is "remind" or "notify";
        // «اگر تا ۲ روز نظر نداد یادآوری شود و اگر تا ۴ روز نظر نداد به معاون ارجاع شود»
        var (told, last) = Tells(was) ? (was, level) : (level, was);
        if (!Tells(told)) { Doubt(string.Join(' ', p.Clauses.Select(c => _reading.Text.Raw(c.At)))); return; }
        step.Escalation = last;
        // «دو بار یادآوری شود و بعد به مدیرعامل ارجاع شود»: how long after it is not said
        if (last == level && !Tells(last) && last.After == told.After) Notes.Add($"شرح نمی‌گوید چه مدت پس از یادآوری «{step.Name}» به «{last.To?.Text ?? "مدیر انجام‌دهنده"}» سپرده شود؛ هم‌زمان با یادآوری گذاشته شد. مهلت آن را در طراح فرایند تنظیم کنید.");
        step.Reminders.Add(new PlanReminder { At = step.Due is null ? told.After : told.After.Length == 0 ? $"[{PlanMoment.Deadline}]" : $"[{PlanMoment.Deadline}] + {told.After}", To = told.To, Manager = told is { Action: "notify", To: null } });
    }

    private static bool Sooner(string a, string b) => IsoDuration.TryParse(a, out var x) && IsoDuration.TryParse(b, out var y) && x.Approximate < y.Approximate;

    /// <summary>A day of the case counted from a step's deadline, where that is a time of the same day («[مهلت] - P1D»); null for any other deadline.</summary>
    private PlanMoment? Since(string? due, PlanMoment day) => PlanMoment.Of(_reading.Moments.Of(due)) is { } by && PlanParser.SameLabel(by.Label, day.Label) ? day.FromDeadline(by) : null;

    // ================================================================== the process's name

    private const string Flow = @"(?:فرایند|فرآیند|پروسه|روال|گردش[\s\u200c]*کار|جریان[\s\u200c]*کار)";
    private const string NameEnds = @"(?=\s*[،,؛.:!؟\n]|\s+(?:یک|یه|این|دو|سه|چهار|پنج|هر\s+(?:بار|دفعه|روز|ماه|هفته)|همیشه|خیلی|کلی|معمولا\p{M}*|مشکل|به\s+شرح|به\s+ترتیب|به\s+این|بدین|از\s+تاریخ|از\s+این|درخواست|درخواستی|درخواستش|در\s+سامانه|گردش|روال|فرایند|فرآیند|نامه|باید|الان|می[\s\u200c]\p{L}+|میخوا\p{L}+|را|رو|فرم|مورد\s+نیاز|پیشنهاد\s+می|لازم|به\s+صورت|" + Modern + @"|بساز\p{L}*|درست\s+کن\p{L}*|طراحی\s+کن\p{L}*|ایجاد\s+کن\p{L}*|تعریف\s+کن\p{L}*)(?!\p{L}))";
    private const string Modern = @"(?:اتوماتیک|مکانیزه|سیستمی|خودکار|الکترونیکی?|دیجیتالی?|آنلاین|اینترنتی|غیر\s?حضوری|یکپارچه|هوشمند)";
    /// <summary>«گردش کار رسیدگی به پیشنهاد کارکنان را بساز»، «یک روال برای بازدید مدرسه‌ها می‌خواهم».</summary>
    [GeneratedRegex(@"(?<!\p{L})" + Flow + @"(?:\s+(?:ساده|کامل|جدید|مناسب|ما))*\s+(?:برای\s+|جهت\s+)?(?!(?:داشته|لازم|نیاز|درست|بساز\p{L}*|طراحی|تعریف|ایجاد|می[\s\u200c]?\p{L}+)\s)(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{3,69}?)" + NameEnds, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex FlowOf();
    /// <summary>«برای رزرو ویلای بانک در شمال یک فرایند می‌خواهم»، «کارکنان برای اجارهٔ ویلا درخواست می‌دهند».</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:برای|واسه|جهت|به[\s\u200c]منظور)\s+(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{3,69}?)" + NameEnds, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ForWhat();
    /// <summary>«موضوع پیشنهادهای کارمندهاست»، «امحای کارتن‌های بایگانی به ترتیب زیر انجام می‌شود»، «می‌خواهم سوخت‌رسانی به ژنراتورها نظم بگیرد».</summary>
    [GeneratedRegex(@"^\s*موضوع\s+(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{3,59}?)(?:ست|\s+است|ه)?\s*[.\n]|(?:^|[.\n؛،])\s*(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{5,69}?)\s+(?:به\s+(?:شرح|ترتیب)\s+زیر|به\s+این\s+(?:ترتیب|شکل|صورت)|بدین\s+(?:ترتیب|شکل|صورت)|این[\s\u200c]?(?:طور|طوری|جوری|گونه))\s|(?:نیاز\s+داریم|می[\s\u200c]?خواهیم|می[\s\u200c]?خواهم|می[\s\u200c]?خوام|می[\s\u200c]?خوایم|قرار\s+است)\s+(?:که\s+)?(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{5,59}?)\s+(?:را\s+|رو\s+)?(?:(?:به\s+صورت\s+)?" + Modern + @"\s+(?:انجام\s+)?(?:شود|بشه|بشود|کنیم|کنم|باشد|بشن))|می[\s\u200c]?خواهم\s+(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{5,59}?)\s+(?:نظم|سر\s+و\s+سامان|سامان)\s+بگیر", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Subject();
    /// <summary>«کارمندی که گواهی اشتغال به کار لازم دارد»: what they want.</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:کارمندی|کارمندانی|همکاری|همکارانی|مشتری|کسی|هرکی|هر\s+کی|هرکس|هر\s+کس|هر\s+کسی|شخصی|کارکنانی)[\s\u200c]+(?:که\s+)?(?<n>[^\s،,؛.:!؟«»()][^،,؛.:!؟\n«»()]{3,49}?)\s+(?:لازم\s+(?:دارد|دارند|داره|دارن|داشت)|می[\s\u200c]?خواهد|می[\s\u200c]?خواهند|می[\s\u200c]?خواد|می[\s\u200c]?خوان|نیاز\s+دار\p{L}+)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wanted();
    [GeneratedRegex(@"^(?:(?:راه[\s\u200c]?اندازی\s+)?(?:فرایند|فرآیند|روال|گردش[\s\u200c]*کار)|یکسان[\s\u200c]?سازی|ساماندهی|سامان[\s\u200c]?دادن\s+به|بهبود|تسریع(?:\s+در)?|انجام|ثبت\s+و\s+پیگیری)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Purpose();

    /// <summary>What the text asks the process for, in its opening words.</summary>
    private string? AskedFor()
    {
        var text = _reading.Text;
        // a sentence of its own that says only what it is («گواهی اشتغال به کار.»), before anybody does anything
        var begins = _reading.Passages.Where(p => p.Person || p.Act == Act.Start).SelectMany(p => p.Clauses).Where(c => c.Part == 0).Select(c => c.Sentence).DefaultIfEmpty(0).Min();
        if (text.Clauses.FirstOrDefault(c => c is { Part: 0, HasVerb: false, At.Count: >= 2 and <= 8 } && c.Sentence < begins && !text.Clauses.Any(x => x != c && x.Sentence == c.Sentence) && !c.At.Any(i => Lexicon.Polite.Contains(text.Word(i)) || text.Tokens[i].Comma) && _reading.Named(c).Count == 0) is { } alone && Fits(text.Raw(alone.At)) is { } said) return said;
        // the opening: up to the end of the first sentence somebody does something in
        var last = text.Clauses.LastOrDefault(c => c.Part == 0 && c.Sentence <= begins && c.At.Count > 0);
        if (last is null) return null;
        var opening = text.Raw(0, last.At[^1]);
        if (opening.Length > 420) opening = opening[..420];
        foreach (var match in new[] { FlowOf(), Subject(), ForWhat(), Wanted() }.SelectMany(r => r.Matches(opening)))
            if (Fits(match.Groups["n"].Value) is { } name) return name;
        return null;
    }

    /// <summary>The words as a name, or null when they cannot be one: somebody, a sentence, a pronoun.</summary>
    private static string? Fits(string words)
    {
        var name = Purpose().Replace(PersianText.Clean(words).Trim(), "");
        name = Patterns.Replace(name, @"\s+(?:ما|خود|خودش|هم|نیز|زیر|یک|بانک\s+ما)$", "");
        // («هزینه‌هایش»: whose they are is no name)
        name = Patterns.Replace(name, @"(?<=\p{L}[\u200c]?ها)(?:ی?(?:ش|شان|شون))$", "");
        var said = ComposerText.Words(name).Select(Lexicon.Read).ToList();
        if (said.Count(w => w is not ("ها" or "های" or "هایی" or "ی")) is < 2 or > 10 || ProcessName.Notice(said) || ProcessName.Somebody(said[0])) return null;
        // («تأیید پوستر تبلیغاتی شعبه‌ها», but not «تأیید مدیر مالی»)
        if (said is ["تایید" or "بررسی", var of, _, ..] && !Lexicon.Jobs.Contains(of) && !Lexicon.Work.Contains(of) && of is not ("ان" or "این" or "درخواست" or "پرونده" or "نهایی" or "اولیه" or "مدارک") && !said.Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "را" or "که" or "به" or "از" or "توسط")) return PlanParser.Short(name, 120);
        if (said[0] is "هر" or "شامل" or "دارای" or "همه" or "این" or "ان" or "من" or "ما" or "خود" or "کسی" or "بقیه" or "سایر" or "مرحله" or "تایید" or "بررسی" or "اطلاع" or "تک" or "وقتی" or "اگر" or "کار" or "کارها" or "چی" or "چه" or "چیست" or "همین" or "همان" or "مثال" or "اینکه" or "انکه" or "کارهای" or "از" or "به" or "در" or "با" or "تا" or "یک" or "برای" or "بین" or "نفر" or "زیر" or "ذیل" or "ان‌ها") return null;
        // «نامه‌ای خطاب به …»، «حساب‌هایی که …»: one of them, not the name of all
        if (Patterns.IsMatch(name, @"^\p{L}+(?:\u200cای|\u200c?هایی)(?:\s|$)")) return null;
        if (said.Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "را" or "که" or "باید")) return null;
        if (said[^1] is "به" or "از" or "در" or "با" or "و" or "برای" or "تا" or "یا") return null;
        // «برای مشتری …»: for whom
        return Lexicon.Applicants.Concat(Lexicon.Anyone).Any(a => a.Length == said.Count && a.SequenceEqual(said)) || Lexicon.Jobs.Contains(said[0]) && said.Count <= 3 || Lexicon.Doer(said[0]) || said[0] is "تهیه" && said[1] is "کننده" ? null : PlanParser.Short(name, 120);
    }

    /// <summary>«فرایند: …», a title line, or what the first sentence registers («درخواست خرید»).</summary>
    private string? Title()
    {
        var text = _reading.Text;
        if (text.Clauses.FirstOrDefault(c => c.Key == "name" && c.At.Count is > 0 and <= 12) is { } named) return PlanParser.Short(text.Raw(named.At), 120);
        if (text.Structured && text.Clauses.FirstOrDefault() is { Stage: 0, HasVerb: false, At.Count: >= 2 and <= 12 } line) return PlanParser.Short(text.Raw(line.At), 120);
        return AskedFor() ?? (_reading.RequestedThing is { } asked ? Fits(asked) : null) ?? (Registered() is { } registered ? Fits(registered) : null);
    }

    /// <summary>What the first sentence registers («درخواست خرید»).</summary>
    private string? Registered()
    {
        var text = _reading.Text;
        var start = _reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
        if (start is null) return null;
        var past = start.Who.Count > 0 ? start.Who[0].To : -1;
        // «درخواست نصب دستگاه کارتخوان توسط پذیرنده با ذکر … ثبت می‌گردد»
        if (start.Who.FirstOrDefault() is { Part: SaidActor.By } by && start.Clauses.FirstOrDefault(c => c.At.Contains(by.From)) is { } passive)
        {
            var before = passive.At.TakeWhile(i => i < by.From).SkipWhile(i => text.Starts(i, Lexicon.Leads) > 0 || text.Word(i) == "فرم").ToList();
            while (before.Count > 1 && text.Word(before[^1]) is "توسط" or "از" or "سوی" or "طرف" or "جانب" or "به" or "وسیله" or "خود" or "مذکور") before.RemoveAt(before.Count - 1);
            if (before.Count is >= 2 and <= 7 && !before.Any(i => text.Word(i) is "که" or "را" or "با" || text.Tokens[i].Comma)) return PlanParser.Short(text.Raw(before), 120);
        }
        foreach (var c in start.Clauses)
        {
            // what is registered: the words before «را», without who does it
            var ra = c.At.FindIndex(i => text.Word(i) == "را");
            if (ra > 0)
            {
                var thing = c.At.Take(ra).Where(i => start.Who.All(w => i < w.From || i > w.To)).SkipWhile(i => text.Starts(i, Lexicon.Leads) > 0 || text.Word(i) is "فرم" or "یک" || text.Word(i).EndsWith('ی') && Lexicon.Applicants.Any(a => a is [var app] && app == text.Word(i)[..^1])).ToList();
                while (thing.Count > 1 && text.Word(thing[^1]) is "خود" or "مربوطه") thing.RemoveAt(thing.Count - 1);
                if (thing.Count is >= 2 and <= 7 && thing[^1] - thing[0] == thing.Count - 1 && !thing.Any(i => text.Word(i) is "که" or "به" or "از" or "با" or "در" or "و" || text.Tokens[i].Comma || Lexicon.Continuous.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i)) || start.Labels.Any(l => i >= l.From && i <= l.To)))
                    // «متقاضی اجاره صندوق امانات درخواست خود را …»: the request for it
                    return PlanParser.Short(text.Word(thing[^1]) == "درخواست" ? text.Raw(thing[^1], thing[^1]) + " " + text.Raw(thing.SkipLast(1).ToList()) : text.Raw(thing), 120);
            }
            // («همکارانی که می‌خواهند از باشگاه‌های طرف قرارداد بانک استفاده کنند، درخواست عضویت را …»: past what is said about them)
            var about = c.At.FindIndex(i => i > past && text.Word(i) == "که") is >= 0 and var that && that <= c.At.IndexOf(Math.Max(past, c.At[0])) + 3 ? c.At.Skip(that + 1).FirstOrDefault(i => (Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.NounVerbs.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i))) && (i == c.At[^1] || text.Tokens[i + 1].Comma), past) : past;
            // («خسارت را گزارش می‌کند»: the verb, no thing)
            var from = c.At.FindIndex(i => i > about && Lexicon.Things.Contains(text.Word(i)) && !start.Labels.Any(l => i >= l.From && i <= l.To) && !(text.Word(i) is "گزارش" or "خبر" or "پیشنهاد" && i > 0 && text.Word(i - 1) is "را" or "رو" && (Lexicon.Continuous.Contains(text.Word(i + 1)) || Lexicon.Finite.Contains(text.Word(i + 1)) || Lexicon.JoinedVerb(text.Word(i + 1)))));
            if (from < 0) continue;
            if (text.Word(c.At[from]) == "فرم" && from + 1 < c.At.Count) from++;
            // («فرم دوم «داوری» است»: another form of it)
            if (text.Word(c.At[from]) is "دوم" or "سوم" or "چهارم" or "بعدی" or "دیگر" || text.Tokens[c.At[from]].Quoted) continue;
            // («درخواست خرید و مبلغ را ثبت می‌کند»: up to what is written down of it)
            var words = c.At.Skip(from).TakeWhile((i, k) => (k == 0 || !text.Tokens[i].Comma) && !text.Tokens[i].InParens && !(text.Word(i) == "و" && start.Labels.Any(l => l.From == i + 1)) && text.Word(i) is not ("را" or "با" or "از" or "خود" or "به" or "توسط" or "که") && !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.Continuous.Contains(text.Word(i)) && !Lexicon.Work.Contains(text.Word(i)) || (Lexicon.Work.Contains(text.Word(i)) && i == c.At[from] + 1 && !(Lexicon.Continuous.Contains(text.Word(i + 1)) || Lexicon.Finite.Contains(text.Word(i + 1)) || Lexicon.JoinedVerb(text.Word(i + 1))))).Take(7).ToList();
            // («پرونده تشکیل می‌دهد»: what is done to it)
            if (words.Count >= 2 && text.Word(words[^1]) is "تشکیل" or "باز" or "ایجاد" or "تهیه" or "ارایه" or "تکمیل" && words[^1] + 1 < text.Tokens.Count && (Lexicon.Continuous.Contains(text.Word(words[^1] + 1)) || Lexicon.JoinedVerb(text.Word(words[^1] + 1)))) words.RemoveAt(words.Count - 1);
            if (words.Count >= 2) return PlanParser.Short(text.Raw(words), 120);
            // «شکایت خود را»: whose it is («درخواست متقاضی» says nothing)
            if (words.Count == 1 && text.Word(words[0]) is not ("درخواست" or "فرم" or "تقاضا" or "اطلاعات") && start.Who.FirstOrDefault()?.Actor is { Kind: ActorKinds.Initiator } who)
                return PlanParser.Short((text.Tokens[words[0]].Ending is { } own ? text.Source[text.Tokens[words[0]].Start..(text.Tokens[words[0]].End - own.Length)].TrimEnd('\u200c') : text.Raw(words)) + " " + Patterns.Replace(who.Text, @"^(?:هر\s+یک\s+از|هریک\s+از|یکی\s+از|هر)\s+", ""), 120);
        }
        // «کارمند قرارداد را ثبت می‌کند»، «کارمند کالا را سفارش می‌دهد»: what is done with it
        foreach (var c in start.Clauses.Where(c => c.HasVerb && start.Who is [_]))
            if (_reading.VerbNoun(c) is "ثبت" or "اعلام" or "گزارش" or "سفارش" or "معرفی" or "رزرو" or "ارسال" && _reading.VerbNoun(c) is { } does && c.At.FindIndex(i => text.Word(i) == "را") is > 0 and var past1
                // («۱۴۰۵/۰۲/۰۱: …»: when it was written)
                && c.At.Take(past1).Where(i => start.Who.All(w => i < w.From || i > w.To)).SkipWhile(i => text.Starts(i, Lexicon.Leads) > 0 || text.Tokens[i].Number).ToList() is { Count: 1 or 2 } thing1 && text.Word(thing1[0]) is not ("درخواست" or "فرم" or "تقاضا" or "اطلاعات" or "پرونده" or "کار" or "موضوع" or "ان" or "این") && !thing1.Any(i => text.Tokens[i].Owned || text.Tokens[i].Comma))
                return PlanParser.Short($"{does} {text.Raw(thing1)}", 120);
        return null;
    }
}
