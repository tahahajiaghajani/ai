using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// Every ordinary wording of <c>readings/wordings.txt</c> put into short descriptions whose plan is known (docs/spec/COMPOSER.md §8): the same thing
/// said in the ways people say it, by several performers, with and without a lead, first and between other steps. A wording that is
/// read once and misread beside somebody else is found here, and named.
/// </summary>
internal sealed class WordingTexts(string file)
{
    /// <summary>A line of the list, what it means (its section) and a comparison other than the section's own.</summary>
    public sealed record Wording(string Meaning, string Said, string? Op);

    public IReadOnlyList<Wording> All { get; } = Read(file);

    private static List<Wording> Read(string file)
    {
        var (found, meaning) = (new List<Wording>(), "");
        foreach (var line in File.ReadLines(file))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { meaning = line[1..line.IndexOf(']')]; continue; }
            var op = line.EndsWith(" (gte)", StringComparison.Ordinal) ? ConditionOps.Gte : null;
            found.Add(new Wording(meaning, op is null ? line : line[..^6], op));
        }
        return found;
    }

    private sealed record Someone(string Said, string Kind, string? Name);

    private static readonly Someone[] People =
    [
        new("رئیس شعبه", ActorKinds.Role, "رئیس شعبه"), new("مدیر مالی", ActorKinds.Role, "مدیر مالی"), new("اداره حقوقی", ActorKinds.Unit, "اداره حقوقی"), new("کارشناس اعتبارات", ActorKinds.Role, "کارشناس اعتبارات"),
        new("کمیته اعتباری", ActorKinds.Group, "کمیته اعتباری"), new("مدیر منابع انسانی", ActorKinds.Role, "مدیر منابع انسانی"), new("خانم رضایی", ActorKinds.Person, "رضایی"), new("معاون شعبه", ActorKinds.Role, "معاون شعبه"),
        new("مدیر مستقیم", ActorKinds.InitiatorManager, null), new("مسئول تدارکات", ActorKinds.Role, "مسئول تدارکات"), new("اداره مالی", ActorKinds.Unit, "اداره مالی"), new("کارشناس حقوقی", ActorKinds.Role, "کارشناس حقوقی"),
    ];

    private static readonly string[] Starters = ["کارمند", "متقاضی", "مشتری", "کارمند"];
    private static readonly string[] Fields = ["علت درخواست", "تاریخ شروع", "شماره حساب", "نشانی", "شماره همراه", "عنوان پروژه", "نام شرکت"];
    private static readonly string[] Entered = ["شماره سند", "تاریخ پرداخت", "نتیجه بررسی", "شماره قرارداد", "تاریخ تحویل", "شرح اقدام"];
    private static readonly (string Label, string Value)[] Numbers = [("مبلغ", "۵۰ میلیون تومان"), ("تعداد روز", "۵ روز"), ("مبلغ درخواست", "۲ میلیارد ریال"), ("مبلغ", "۱۰۰ میلیون تومان")];
    private static readonly (string Label, string[] Options)[] Choices = [("نوع درخواست", ["عادی", "فوری"]), ("نوع خرید", ["کالا", "خدمات"]), ("نوع درخواست", ["معمولی", "ویژه"])];
    /// <summary>What is asked for, and two kinds of it.</summary>
    private static readonly (string Thing, string[] Kinds)[] Things = [("خرید", ["جزئی", "عمده"]), ("مرخصی", ["استحقاقی", "استعلاجی"]), ("وام", ["ضروری", "مسکن"]), ("کارت", ["نقدی", "اعتباری"]), ("قرارداد", ["داخلی", "خارجی"]), ("تعمیر", ["فوری", "عادی"])];
    private static readonly (string Said, string Iso)[] Times = [("۲ روز", "P2D"), ("سه روز کاری", "P3D"), ("یک هفته", "P7D"), ("۴ ساعت کاری", "PT4H")];

    private static string Join(IReadOnlyList<string> list) => list.Count == 1 ? list[0] : string.Join("، ", list.Take(list.Count - 1)) + " و " + list[^1];
    private static PlanActor Actor(Someone p) => new() { Text = p.Said, Kind = p.Kind, Name = p.Name };
    private static PlanActor Initiator => new() { Text = "متقاضی", Kind = ActorKinds.Initiator };
    private static PlanReminder Reminded(string meaning, PlanActor? to) => meaning.EndsWith("again", StringComparison.Ordinal) ? new() { Every = "P1D", To = to } : new() { At = $"[{PlanMoment.Deadline}] - P1D", To = to };

    // ================================================================== whole processes

    private static readonly string[] Leads = ["", "بعد ", "سپس ", "پس از آن ", "در ادامه ", "در مرحله بعد "];
    /// <summary>Openings that say themselves what they come after.</summary>
    private static readonly string[] Opens = ["بعد", "پس", "اگر", "وقتی", "در ", "با ", "حالا", "سپس", "از ", "تا ", "برای", "نفر", "قدم", "مرحله", "حداکثر", "ظرف", "طی", "به جز"];

    /// <summary>A whole process of wordings drawn from the list: a start, two to four steps, each perhaps under a condition, with a deadline, what
    /// happens when it passes and what a refusal does, and what is told at the end.</summary>
    /// <param name="used">The wordings it was put together from.</param>
    public ReadingCase Mixed(Random random, List<Wording> used)
    {
        var made = 0;
        T Pick<T>(IReadOnlyList<T> of) => of[random.Next(of.Count)];
        bool Chance(double p) => random.NextDouble() < p;
        Wording Say(string meaning, Func<Wording, bool>? but = null) { var w = Pick([.. All.Where(x => x.Meaning == meaning && (but is null || but(x)))]); used.Add(w); return w; }
        PlanStep Step(string kind, PlanActor who, params string[] fills) => new() { Id = $"s{++made}", Kind = kind, Name = who.Text ?? "", Actor = who, Fills = [.. fills] };
        PlanStep Notice(PlanActor to, string? channel) => new() { Id = $"s{++made}", Kind = StepKinds.Notify, Name = "اطلاع", Notice = new PlanNotice { To = to, Channel = channel } };

        var people = People.ToArray();
        random.Shuffle(people);
        var free = new Queue<Someone>(people);
        var entered = Entered.ToArray();
        random.Shuffle(entered);
        var s = Pick(Starters);
        var (number, value) = Pick(Numbers);
        var (choice, options) = Pick(Choices);
        var fields = Fields.ToArray();
        random.Shuffle(fields);
        var (counts, chooses) = (Chance(0.5), Chance(0.3));
        var start = fields.Take(random.Next(1, 3)).ToList();
        if (counts) start.Insert(random.Next(start.Count + 1), number);
        if (chooses) start.Insert(random.Next(start.Count + 1), choice);
        var list = Join([.. start.Select(l => l == choice && chooses ? $"{l} ({string.Join("، ", options)})" : l)]);
        var text = new List<string> { Say("begin").Said.Replace("{s}", s).Replace("{L}", list) };
        var steps = new List<PlanStep>();
        var each = Chance(0.12);
        PlanStep? last = null;
        for (int k = 0, n = random.Next(2, 5); k < n; k++)
        {
            var p = free.Dequeue();
            var f = entered[k];
            PlanStep step;
            string body;
            var condition = counts && Chance(0.25) ? "when more" : chooses && Chance(0.25) ? "when it is that kind" : null;
            if (condition is not null)
            {
                step = Step(StepKinds.Approval, Actor(p));
                var w = Say(condition);
                step.OnlyIf = chooses && condition.Contains("kind", StringComparison.Ordinal) ? new PlanCondition { Text = w.Said, Field = choice, Op = ConditionOps.Eq, Value = options[1] } : new PlanCondition { Text = w.Said, Field = number, Op = ConditionOps.Gt, Value = value };
                body = w.Said.Replace("{n}", number).Replace("{v}", value).Replace("{k}", choice).Replace("{o}", options[1]) + p.Said + (k == 0 ? " تأیید می‌کند" : " هم تأیید می‌کند");
            }
            else if (Chance(0.55)) { step = Step(StepKinds.Approval, Actor(p)); body = Say("approve").Said.Replace("{p}", p.Said); }
            else if (last is { Kind: StepKinds.Approval, OnlyIf: null, Due: null, OnReject: null } && Chance(0.4)) { step = Step(StepKinds.Task, Actor(p), f); body = Say("work, handed over after an approval").Said.Replace("{p}", p.Said).Replace("{f}", f).TrimEnd('.'); }
            else if (Chance(0.2)) { step = Step(StepKinds.Task, Actor(p), "نظر"); body = Say("an opinion").Said.Replace("{p}", p.Said); }
            else { step = Step(StepKinds.Task, Actor(p), f); body = Say("work").Said.Replace("{p}", p.Said).Replace("{f}", f); }
            var after = new List<string>();
            if (!each && condition is null && Chance(0.35))
            {
                var (d, iso) = Pick(Times);
                var way = Pick(["due front", "due in", "due end", "due own"]);
                if (way is "due front" or "due in" && !body.StartsWith(p.Said + " ", StringComparison.Ordinal) || body.Contains(" باید ", StringComparison.Ordinal) || body.Contains(" هم ", StringComparison.Ordinal)) way = "due own";
                var said = Say(way, w => !w.Said.StartsWith("باید", StringComparison.Ordinal)).Said.Replace("{d}", d).Replace("{p}", p.Said);
                step.Due = iso;
                if (way == "due front") body = said + body;
                else if (way == "due in") body = $"{p.Said} {said} {body[(p.Said.Length + 1)..]}";
                else if (way == "due end") body += said;
                else after.Add(said);
                if (Chance(0.3))
                {
                    var soon = Pick(["reminded, before the deadline", "told, before the deadline", "reminded, again and again"]);
                    var q = soon.StartsWith("told", StringComparison.Ordinal) ? free.Dequeue() : null;
                    after.Add(Say(soon).Said.Replace("{q}", q?.Said));
                    step.Reminders.Add(Reminded(soon, q is null ? null : Actor(q)));
                }
                if (Chance(0.35))
                {
                    var q = free.Dequeue();
                    var late = Pick(["late notify, after the deadline", "late reassign, after the deadline", "late remind, after the deadline"]);
                    after.Add(Say(late).Said.Replace("{q}", q.Said));
                    step.Escalation = late.Contains("remind", StringComparison.Ordinal) ? new PlanEscalation { Action = "remind" } : new PlanEscalation { Action = late.Contains("reassign", StringComparison.Ordinal) ? "reassign" : "notify", To = Actor(q) };
                }
            }
            if (step.Kind == StepKinds.Approval && step.Escalation is null && Chance(0.4))
            {
                var back = Pick(["refused, back to whoever started", "refused, over"]);
                after.Add(Say(back).Said.Replace("{s}", s));
                step.OnReject = back.EndsWith("over", StringComparison.Ordinal) ? "end" : "initiator";
            }
            text.Add((k > 0 && !Opens.Any(o => body.StartsWith(o, StringComparison.Ordinal)) ? Pick(Leads) : "") + body + ".");
            text.AddRange(after);
            steps.Add(step);
            last = step;
        }
        string? whole = null;
        if (each) { var (d, iso) = Pick(Times); text.Add(Say("every step").Said.Replace("{d}", d)); foreach (var x in steps) x.Due = iso; }
        else if (Chance(0.12)) { (var d, whole) = Pick(Times); text.Add(Say("whole case").Said.Replace("{d}", d)); }
        if (Chance(0.5))
        {
            var to = Pick(["notice to whoever started", "text message to whoever started", "notice to somebody"]);
            var q = free.Dequeue();
            text.Add(Say(to).Said.Replace("{s}", s).Replace("{q}", q.Said));
            steps.Add(Notice(to.EndsWith("somebody", StringComparison.Ordinal) ? Actor(q) : Initiator, to.StartsWith("text", StringComparison.Ordinal) ? "sms" : null));
        }
        return new ReadingCase
        {
            Name = "mixed", Description = string.Join(' ', text), Plan = new ComposerPlan { Name = "mixed", Steps = steps, CaseDue = whole },
            Start = [.. start.Select(l => new PlanField { Label = l, Options = chooses && l == choice ? [.. options] : [] })],
        };
    }

    /// <summary>How many texts each wording is put into.</summary>
    public const int Each = 6;

    /// <summary>The <paramref name="n"/>th text of a wording: who, what, and what stands around it change with it.</summary>
    public ReadingCase Text(Wording w, int n)
    {
        var made = 0;
        PlanStep Step(string kind, PlanActor who, params string[] fills) => new() { Id = $"s{++made}", Kind = kind, Name = who.Text ?? "", Actor = who, Fills = [.. fills] };
        PlanStep Approval(Someone p) => Step(StepKinds.Approval, Actor(p));
        PlanStep Task(Someone p, string f) => Step(StepKinds.Task, Actor(p), f);
        PlanStep Notice(PlanActor to, string? channel = null) => new() { Id = $"s{++made}", Kind = StepKinds.Notify, Name = "اطلاع", Notice = new PlanNotice { To = to, Channel = channel } };

        var (p, q, r) = (People[(n * 5 + w.Said.Length) % People.Length], People[(n * 5 + w.Said.Length + 4) % People.Length], People[(n * 5 + w.Said.Length + 7) % People.Length]);
        // (a manager is whose the text says: nobody hands work to «مدیر مستقیم» in a later instruction)
        if (w.Meaning.StartsWith("later", StringComparison.Ordinal) && q.Kind == ActorKinds.InitiatorManager) q = People[1];
        var s = Starters[n % Starters.Length];
        var (f, g) = (Entered[(n + w.Said.Length) % Entered.Length], Entered[(n + w.Said.Length + 1) % Entered.Length]);
        var (number, value) = Numbers[n % Numbers.Length];
        var (choice, options) = Choices[n % Choices.Length];
        var option = options[1];
        var (d, iso) = Times[n % Times.Length];
        var chooses = w.Meaning.Contains("kind", StringComparison.Ordinal) && !w.Meaning.StartsWith("kinds", StringComparison.Ordinal);
        var counts = w.Meaning.Contains("more", StringComparison.Ordinal) && !w.Meaning.Contains("one more", StringComparison.Ordinal) || w.Meaning.Contains("below", StringComparison.Ordinal) || w.Meaning.Contains("less", StringComparison.Ordinal) || w.Meaning.Contains("at least", StringComparison.Ordinal) || w.Meaning.Contains("number", StringComparison.Ordinal);
        var start = new List<string> { Fields[(n + w.Said.Length) % Fields.Length], Fields[(n + w.Said.Length + 2) % Fields.Length] };
        if (counts) start.Insert(1, number);
        if (chooses) start.Insert(1, choice);
        string Fill(string said) => said.Replace("{s}", s).Replace("{L}", Join(start)).Replace("{p}", p.Said).Replace("{q}", q.Said).Replace("{f}", f).Replace("{g}", g).Replace("{d}", d).Replace("{n}", number).Replace("{v}", value).Replace("{k}", choice).Replace("{o}", option);
        var begin = $"{s} درخواست را با {Join([.. start.Select(l => l == choice && chooses ? $"{l} ({string.Join("، ", options)})" : l)])} ثبت می‌کند.";
        var said = Fill(w.Said);
        PlanCondition When(string op) => new() { Text = said, Field = number, Op = w.Op ?? op, Value = value };
        PlanCondition Is() => new() { Text = said, Field = choice, Op = ConditionOps.Eq, Value = option };

        var steps = new List<PlanStep>();
        var text = new List<string> { begin };
        var later = new List<string>();
        string? whole = null;
        // somebody before it (every other text), somebody after it (every third)
        void Before() { if (n % 2 == 1) { text.Add($"{r.Said} درخواست را تأیید می‌کند."); steps.Add(Approval(r)); } }
        string Lead() => n % 2 == 1 && !w.Said.StartsWith("از ", StringComparison.Ordinal) ? new[] { "", "بعد ", "سپس ", "پس از آن " }[n / 2 % 4] : "";
        void After() { if (n % 3 == 2) { text.Add($"سپس {q.Said} {g} را ثبت می‌کند."); steps.Add(Task(q, g)); } }
        // a step of {p} that something is said of
        PlanStep Said(bool approves, Func<string, string> put)
        {
            var (verb, step) = approves ? ("درخواست را تأیید می‌کند", Approval(p)) : ($"{f} را ثبت می‌کند", Task(p, f));
            text.Add(Lead() + put(verb));
            steps.Add(step);
            return step;
        }
        PlanBranch Way(PlanCondition? when, PlanStep then) => new() { When = when, Otherwise = when is null, Steps = [then] };
        PlanStep Decision(PlanCondition when) => new() { Id = $"s{++made}", Kind = StepKinds.Decision, Name = "تصمیم", Branches = [Way(when, Approval(p)), Way(null, Approval(q))] };

        switch (w.Meaning)
        {
            case "begin":
                text = [said, $"{p.Said} درخواست را تأیید می‌کند."];
                steps.Add(Approval(p));
                After();
                break;
            case "approve":
                Before();
                text.Add(Lead() + said + ".");
                steps.Add(Approval(p));
                After();
                break;
            case "work":
                Before();
                text.Add(Lead() + said + ".");
                steps.Add(Task(p, f));
                break;
            case "work, handed over after an approval":
                text.Add($"{q.Said} درخواست را تأیید می‌کند.");
                steps.Add(Approval(q));
                text.Add(said);
                steps.Add(Task(p, f));
                break;
            case "work, nothing entered":
                Before();
                text.Add(Lead() + said + ".");
                steps.Add(Step(StepKinds.Task, Actor(p)));
                After();
                break;
            case "an opinion":
                Before();
                text.Add(Lead() + said + ".");
                steps.Add(Task(p, "نظر"));
                After();
                break;
            // (how the kinds are told, with what is done in each; and what is done in each, with how they are told)
            case "kinds, told" or "kinds, and who does what":
                var tells = w.Meaning == "kinds, told";
                var with = All.Where(x => x.Meaning == (tells ? "kinds, and who does what" : "kinds, told")).ToList();
                var beside = with[(n * 7 + w.Said.Length) % with.Count].Said;
                var (lists, does) = tells ? (w.Said, beside) : (beside, w.Said);
                // (kinds nobody lists are known only where each is told with its thing)
                if (lists == "—" && !does.Contains("{x} {b}", StringComparison.Ordinal) && !does.Contains("{x}های {b}", StringComparison.Ordinal)) if (tells) does = with[0].Said; else lists = with[1].Said;
                var (thing, kinds) = Things[(n * 5 + w.Said.Length) % Things.Length];
                string Of(string x) => x.Replace("{x}", thing).Replace("{a}", kinds[0]).Replace("{b}", kinds[1]).Replace("{p}", p.Said).Replace("{q}", q.Said);
                text = [$"{s} درخواست {thing} را با {Join(start)} ثبت می‌کند."];
                if (lists != "—") text.Add(Of(lists));
                text.Add(Of(does));
                (chooses, choice, options) = (true, $"نوع {thing}", kinds);
                start.Add(choice);
                PlanCondition Kind(int k) => new() { Text = kinds[k], Field = choice, Op = ConditionOps.Eq, Value = kinds[k] };
                steps.Add(new() { Id = $"s{++made}", Kind = StepKinds.Decision, Name = "تصمیم", Branches = [Way(Kind(0), Approval(p)), Way(does.Contains("بقیه", StringComparison.Ordinal) ? null : Kind(1), Approval(q))] });
                break;
            case "a choice whoever starts makes" or "something they may leave empty":
                var more = w.Meaning.StartsWith("a choice", StringComparison.Ordinal) ? "نوع درخواست" : Fields[(n + w.Said.Length + 4) % Fields.Length];
                said = said.Replace("{x}", more);
                text = [w.Said.Contains("{s}", StringComparison.Ordinal) ? said : $"{s} درخواست را با {string.Join("، ", start)} و {said} ثبت می‌کند.", $"{p.Said} درخواست را تأیید می‌کند."];
                start.Add(more);
                chooses = more == "نوع درخواست";
                (choice, options) = ("نوع درخواست", ["عادی", "فوری"]);
                steps.Add(Approval(p));
                After();
                break;
            case "due front":
                Before();
                Said(n % 3 != 0, v => $"{said}{p.Said} {v}.").Due = iso;
                After();
                break;
            case "due in":
                Before();
                Said(n % 3 != 0, v => $"{p.Said} {said} {(said.StartsWith("باید", StringComparison.Ordinal) ? v.Replace("می‌کند", "کند") : v)}.").Due = iso;
                After();
                break;
            case "due end":
                Before();
                Said(n % 3 != 0, v => $"{p.Said} {v}{said}.").Due = iso;
                After();
                break;
            case "due own":
                Before();
                Said(n % 3 != 0, v => $"{p.Said} {v}. {said}").Due = iso;
                After();
                break;
            case "late notify, after the deadline" or "late reassign, after the deadline" or "late remind, after the deadline":
                Before();
                var late = Said(n % 3 != 0, v => $"{p.Said} ظرف {d} {v}. {said}");
                late.Due = iso;
                late.Escalation = w.Meaning.Contains("remind", StringComparison.Ordinal) ? new PlanEscalation { Action = "remind" } : new PlanEscalation { Action = w.Meaning.Contains("reassign", StringComparison.Ordinal) ? "reassign" : "notify", To = Actor(q) };
                break;
            case "reminded, before the deadline" or "told, before the deadline" or "reminded, again and again":
                Before();
                var soon = Said(n % 3 != 0, v => $"{p.Said} ظرف {d} {v}. {said}");
                soon.Due = iso;
                soon.Reminders.Add(Reminded(w.Meaning, w.Said.Contains("{q}", StringComparison.Ordinal) ? Actor(q) : null));
                After();
                break;
            case "late notify, since the start":
                Before();
                var limited = n % 4 == 3;
                var waits = Said(n % 3 != 0, v => $"{p.Said} {(limited ? $"ظرف {d} " : "")}{v}. {said}");
                waits.Due = limited ? iso : null;
                waits.Escalation = new PlanEscalation { Action = "notify", To = Actor(q), After = limited ? "" : iso };
                break;
            case "refused, back to whoever started" or "refused, over" or "refused, back to the one before":
                if (w.Meaning.EndsWith("before", StringComparison.Ordinal)) { text.Add($"{q.Said} درخواست را تأیید می‌کند."); steps.Add(Approval(q)); }
                Said(true, v => $"{p.Said} {v}. {said}").OnReject = w.Meaning.EndsWith("over", StringComparison.Ordinal) ? "end" : w.Meaning.EndsWith("before", StringComparison.Ordinal) ? "previous" : "initiator";
                if (n % 2 == 0) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "when more" or "when less" or "when at least":
                text.Add($"{q.Said} درخواست را تأیید می‌کند.");
                steps.Add(Approval(q));
                Said(true, _ => $"{said}{p.Said} هم تأیید می‌کند.").OnlyIf = When(w.Meaning == "when more" ? ConditionOps.Gt : w.Meaning == "when less" ? ConditionOps.Lt : ConditionOps.Gte);
                break;
            case "when more, after":
                text.Add($"{q.Said} درخواست را تأیید می‌کند.");
                steps.Add(Approval(q));
                Said(true, _ => $"{p.Said} هم تأیید می‌کند{said}.").OnlyIf = When(ConditionOps.Gt);
                break;
            case "when more, whole" or "when it is that kind, whole":
                text.Add($"{q.Said} درخواست را تأیید می‌کند.");
                steps.Add(Approval(q));
                Said(true, _ => said).OnlyIf = chooses ? Is() : When(ConditionOps.Gt);
                if (n % 3 == 2) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "when it is that kind":
                text.Add($"{q.Said} درخواست را تأیید می‌کند.");
                steps.Add(Approval(q));
                Said(true, _ => $"{said}{p.Said} هم تأیید می‌کند.").OnlyIf = Is();
                break;
            case "not needed below":
                text.AddRange([$"{q.Said} درخواست را تأیید می‌کند.", $"سپس {p.Said} تأیید می‌کند.", said]);
                steps.AddRange([Approval(q), Approval(p)]);
                steps[1].OnlyIf = When(ConditionOps.Gte);
                if (n % 3 == 2) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "one or the other, by a number" or "one or the other, by a kind":
                text.Add(Lead() + said);
                steps.Add(Decision(chooses ? Is() : When(ConditionOps.Gt)));
                if (n % 3 == 2) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "one after the other":
                text.Add(said);
                steps.AddRange([Approval(p), Approval(q)]);
                if (n % 3 == 2) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "at the same time":
                text.Add(Lead() + said);
                steps.Add(new PlanStep { Id = $"s{++made}", Kind = StepKinds.Parallel, Name = "هم‌زمان", Branches = [new PlanBranch { Steps = [Approval(p)] }, new PlanBranch { Steps = [Approval(q)] }] });
                if (n % 3 == 2) { text.Add($"سپس {r.Said} {g} را ثبت می‌کند."); steps.Add(Task(r, g)); }
                break;
            case "either of them":
                Before();
                text.Add(Lead() + said);
                var any = Approval(p);
                any.Actor!.Or = [Actor(q)];
                steps.Add(any);
                break;
            case "the same person again" or "whoever started, again":
                text.AddRange([$"{p.Said} {f} را ثبت می‌کند.", $"سپس {q.Said} تأیید می‌کند.", said]);
                steps.AddRange([Task(p, f), Approval(q), w.Meaning == "the same person again" ? Task(p, g) : Step(StepKinds.Task, Initiator, g)]);
                break;
            case "a wait, then work":
                text.AddRange([$"{r.Said} درخواست را تأیید می‌کند.", said]);
                steps.AddRange([Approval(r), new PlanStep { Id = $"s{++made}", Kind = StepKinds.Wait, Name = "انتظار", Wait = iso }, Task(p, f)]);
                break;
            case "notice to whoever started" or "text message to whoever started" or "mail to whoever started" or "notice to somebody":
                Before();
                Said(n % 3 != 0, v => $"{p.Said} {v}.");
                text.Add(said);
                steps.Add(Notice(w.Meaning.EndsWith("somebody", StringComparison.Ordinal) ? Actor(q) : Initiator, w.Meaning.StartsWith("text", StringComparison.Ordinal) ? "sms" : w.Meaning.StartsWith("mail", StringComparison.Ordinal) ? "email" : null));
                break;
            case "whole case" or "every step":
                Before();
                Said(n % 3 != 0, v => $"{p.Said} {v}.");
                text.Add($"سپس {q.Said} {g} را ثبت می‌کند.");
                steps.Add(Task(q, g));
                text.Add(said);
                if (w.Meaning == "whole case") whole = iso; else foreach (var x in steps) x.Due = iso;
                break;
            case "their manager" or "the manager of their unit":
                Before();
                text.Add($"{Lead()}{said} {new[] { "تأیید می‌کند", "درخواست را تأیید می‌کند", "باید تأیید کند" }[n % 3]}.");
                steps.Add(Step(StepKinds.Approval, w.Meaning == "their manager" ? new PlanActor { Text = said, Kind = ActorKinds.InitiatorManager } : new PlanActor { Text = said, Kind = ActorKinds.UnitManager, Name = "مدیر واحد", Unit = "واحد متقاضی" }));
                After();
                break;
            default:
                Later();
                break;
        }
        return new ReadingCase
        {
            Name = w.Meaning, Description = string.Join(' ', text), Instructions = later, Plan = new ComposerPlan { Name = w.Meaning, Steps = steps, CaseDue = whole },
            Start = [.. start.Select(l => new PlanField { Label = l, Options = chooses && l == choice ? [.. options] : [] })],
        };

        // a plain process, and one later instruction
        void Later()
        {
            var twice = w.Meaning is "later: at the same time" or "later: the other way round";
            text.Add($"{p.Said} درخواست را تأیید می‌کند.");
            var one = Approval(p);
            steps.Add(one);
            if (twice) { text.Add($"سپس {q.Said} تأیید می‌کند."); steps.Add(Approval(q)); }
            text.Add($"سپس {r.Said} {g} را ثبت می‌کند.");
            var work = Task(r, g);
            steps.Add(work);
            later.Add(said);
            switch (w.Meaning)
            {
                case "later: without that approval": steps.Remove(one); break;
                case "later: somebody else approves": one.Actor = Actor(q); break;
                case "later: one more approval, after": steps.Insert(1, Approval(q)); break;
                case "later: one more approval, before": steps.Insert(0, Approval(q)); break;
                case "later: one more piece of work, after": steps.Insert(1, Task(q, f)); break;
                case "later: one more field, for that step": one.Fills.Add(f); break;
                case "later: a deadline": one.Due = iso; break;
                case "later: every step has a deadline": one.Due = work.Due = iso; break;
                case "later: the whole case has a deadline": whole = iso; break;
                case "later: one more field": start.Add(f); break;
                case "later: without that field": later[0] = w.Said.Replace("{f}", start[0]); start.RemoveAt(0); break;
                case "later: refused, back to whoever started": one.OnReject = "initiator"; break;
                case "later: refused, over": one.OnReject = "end"; break;
                case "later: only when more": one.OnlyIf = When(ConditionOps.Gt); break;
                case "later: a notice at the end": steps.Add(Notice(Actor(q))); break;
                case "later: either of them": one.Actor!.Or = [Actor(q)]; break;
                case "later: a stand-in, who is no step": break;
                case "later: at the same time": steps = [new PlanStep { Id = $"s{++made}", Kind = StepKinds.Parallel, Name = "هم‌زمان", Branches = [new PlanBranch { Steps = [one] }, new PlanBranch { Steps = [steps[1]] }] }, work]; break;
                case "later: the other way round": steps = [steps[1], one, work]; break;
                default: throw new InvalidOperationException(w.Meaning);
            }
        }
    }
}
