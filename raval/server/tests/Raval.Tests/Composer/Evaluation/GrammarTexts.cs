using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// Descriptions put together from ordinary wordings, each with the plan it says by construction (docs/spec/COMPOSER.md §8): who
/// does what is drawn first, then how it is said. A person's text shows whether the rules read what people write; these show
/// whether a wording is read the same in every company — a lead before it, a condition around it, a deadline inside or after
/// it, whoever does it — which is where rules go wrong unseen. The same seed makes the same texts.
/// </summary>
internal sealed class GrammarTexts(int seed)
{
    private readonly Random _random = new(seed);
    private int _made;

    private T Pick<T>(IReadOnlyList<T> of) => of[_random.Next(of.Count)];
    private bool Chance(double p) => _random.NextDouble() < p;
    private List<T> Draw<T>(IEnumerable<T> of, int n) { var a = of.ToArray(); _random.Shuffle(a); return [.. a.Take(n)]; }

    // ================================================================== who and what

    /// <summary>Someone as a text says them, and who that is.</summary>
    private sealed record Someone(string Said, string Kind, string? Name)
    {
        public PlanActor Actor => new() { Text = Said, Kind = Kind, Name = Kind == ActorKinds.UnitManager ? "مدیر " + Name : Name, Unit = Kind == ActorKinds.UnitManager ? Name : null };
    }

    private static readonly Someone[] Organisation =
    [
        .. "رئیس شعبه،معاون شعبه،کارشناس اعتبارات،کارشناس حقوقی،مدیر منابع انسانی،کارشناس منابع انسانی،مسئول تدارکات،مدیر مالی،کارشناس فناوری اطلاعات،مدیر امور شعب".Split('،').Select(n => new Someone(n, ActorKinds.Role, n)),
        .. "کمیته اعتباری،میز خدمت فناوری اطلاعات".Split('،').Select(n => new Someone(n, ActorKinds.Group, n)),
        .. "اداره مالی،اداره حقوقی،اداره بازرسی".Split('،').Select(n => new Someone(n, ActorKinds.Unit, n)),
    ];

    private static readonly Someone[] People =
    [
        .. Organisation,
        new("مدیر مستقیم", ActorKinds.InitiatorManager, null), new("مدیر مستقیم او", ActorKinds.InitiatorManager, null),
        new("مدیر اداره مالی", ActorKinds.UnitManager, "اداره مالی"), new("مدیر اداره حقوقی", ActorKinds.UnitManager, "اداره حقوقی"),
        new("خانم رضایی", ActorKinds.Person, "رضایی"), new("آقای احمدی", ActorKinds.Person, "احمدی"), new("حسین موسوی", ActorKinds.Person, "حسین موسوی"), new("خانم کریمی از اداره حقوقی", ActorKinds.Person, "کریمی"),
    ];

    private static readonly string[] Starters = ["کارمند", "متقاضی", "مشتری", "همکار", "درخواست‌کننده", "کارمند متقاضی"];
    private static readonly string[] Labels = "مبلغ درخواست،تاریخ شروع،تعداد روز،علت درخواست،شماره حساب،شماره همراه،نشانی،نوع درخواست،شرح درخواست،تصویر کارت ملی،نام شرکت،کد ملی،عنوان پروژه،محل تحویل".Split('،');
    private static readonly string[] Results = "شماره سند،تاریخ پرداخت،مبلغ مصوب،نظر کارشناسی،شماره قرارداد،فایل قرارداد،نتیجه بررسی،تاریخ تحویل،شماره پیگیری،شرح اقدام".Split('،');
    private static readonly (string Label, string[] Values)[] Numbers = [("مبلغ درخواست", ["۵۰ میلیون تومان", "۱۰۰ میلیون تومان", "۲ میلیارد ریال", "پانصد میلیون تومان", "۳۰۰ میلیون ریال"]), ("تعداد روز", ["۵ روز", "۱۰ روز", "۳۰ روز"])];
    private static readonly (string Label, string[] Options)[] Choices = [("نوع درخواست", ["عادی", "فوری"]), ("اولویت", ["کم", "متوسط", "زیاد"]), ("نوع قرارداد", ["خرید", "اجاره", "خدمات"]), ("روش پرداخت", ["نقدی", "اقساطی"])];
    private static readonly (string Said, string Iso)[] Times = [("۲ روز کاری", "P2D"), ("دو روز", "P2D"), ("۳ روز کاری", "P3D"), ("یک روز کاری", "P1D"), ("۴ ساعت کاری", "PT4H"), ("یک هفته", "P7D"), ("پنج روز", "P5D"), ("۱۰ روز", "P10D"), ("۴۸ ساعت", "PT48H"), ("سه روز کاری", "P3D")];

    private static string Join(IReadOnlyList<string> list) => list.Count == 1 ? list[0] : string.Join("، ", list.Take(list.Count - 1)) + " و " + list[^1];

    private string Id() => $"s{++_made}";
    private PlanStep Step(string kind, Someone who, params string[] fills) => new() { Id = Id(), Kind = kind, Name = who.Said, Actor = who.Actor, Fills = [.. fills] };
    private PlanStep Approval(Someone who) => Step(StepKinds.Approval, who);
    private PlanStep Task(Someone who, params string[] fills) => Step(StepKinds.Task, who, fills);
    private PlanStep Notice(PlanActor to, string? channel) => new() { Id = Id(), Kind = StepKinds.Notify, Name = "اطلاع", Notice = new PlanNotice { To = to, Channel = channel } };
    private static PlanActor Initiator => new() { Text = "متقاضی", Kind = ActorKinds.Initiator };
    private static PlanCondition When(string field, string op, string value) => new() { Text = $"{field} {value}", Field = field, Op = op, Value = value };

    private static ReadingCase Case(string name, string text, IEnumerable<string> start, List<PlanStep> steps, string? caseDue = null, List<string>? instructions = null) => new()
    {
        Name = name, Description = text, Instructions = instructions ?? [], Plan = new ComposerPlan { Name = name, Steps = steps, CaseDue = caseDue },
        Start = [.. start.Select(l => new PlanField { Label = l, Options = Choices.FirstOrDefault(c => c.Label == l && text.Contains($"{l} (", StringComparison.Ordinal)).Options?.ToList() ?? [] })],
    };

    // ================================================================== one step after another, each said in one of many ways

    private static readonly string[] Begins =
    [
        "{s} درخواست را با {L} ثبت می‌کند.", "{s} {L} را ثبت می‌کند.", "{s} {L} را وارد می‌کند و درخواست را می‌فرستد.", "ابتدا {s} درخواست خود را با ذکر {L} ثبت می‌نماید.", "{s} فرم را پر می‌کند: {L}.", "درخواست توسط {s} با ذکر {L} ثبت می‌شود.",
        "{s} فرم درخواست را پر می‌کند و {L} را می‌نویسد.", "{s} باید {L} را وارد کند.", "{s} درخواست می‌دهد و {L} را ثبت می‌کند.", "{s} {L} رو ثبت می‌کنه.", "{s} {L} رو وارد می‌کنه و می‌فرسته.", "ابتدا {s} فرم درخواست را با {L} تکمیل می‌کند.",
        "{s} درخواستش را ثبت می‌کند و {L} را هم می‌نویسد.", "اول {s} {L} را در سامانه ثبت می‌کند.", "{L} را {s} وارد می‌کند.", "درخواست را {s} ثبت می‌کند و {L} را وارد می‌کند.", "{s} با وارد کردن {L} درخواست را ثبت می‌کند.",
        "فرم درخواست شامل {L} توسط {s} تکمیل می‌شود.", "{s} این اطلاعات را وارد می‌کند: {L}.",
    ];

    private static readonly string[] Approves =
    [
        "{p} درخواست را تأیید می‌کند", "{p} تأیید می‌کند", "{p} درخواست را تأیید یا رد می‌کند", "{p} باید تأیید کند", "{p} درخواست را بررسی و تأیید می‌کند", "{p} موافقت می‌کند", "{p} آن را تأیید می‌کند", "{p} تصویب می‌کند", "{p} هم باید تأیید کند",
        "{p} نیز درخواست را تأیید می‌کند", "باید {p} تأیید کند", "درخواست به تأیید {p} می‌رسد", "تأیید {p} لازم است", "درخواست برای تأیید به {p} ارجاع می‌شود", "درخواست به {p} می‌رود تا تأیید کند", "{p} تأییدش می‌کنه", "{p} باید اوکی کنه",
        "{p} درخواست را می‌بیند و تأیید می‌کند", "{p} با درخواست موافقت می‌کند", "{p} درخواست را بررسی می‌کند و تأیید یا رد می‌کند", "درخواست توسط {p} تأیید می‌شود", "تأیید درخواست با {p} است", "تأیید نهایی با {p} است",
        "{p} تأیید نهایی را انجام می‌دهد", "درخواست باید به تأیید {p} برسد", "میره پیش {p} که تأیید کنه",
    ];

    /// <summary>Work, and what is entered in it: «{f}» is a piece of information drawn for the step.</summary>
    private static readonly (string Said, string[] Enters)[] Works =
    [
        ("{p} {f} را ثبت می‌کند", ["{f}"]), ("{p} {f} را وارد می‌کند", ["{f}"]), ("{p} باید {f} را ثبت کند", ["{f}"]), ("ثبت {f} با {p} است", ["{f}"]), ("{p} {f} رو وارد می‌کنه", ["{f}"]), ("{f} توسط {p} ثبت می‌شود", ["{f}"]), ("{p} {f} را می‌نویسد", ["{f}"]),
        ("{p} مدارک را کنترل می‌کند و {f} را می‌نویسد", ["{f}"]), ("{p} {f} را در سامانه درج می‌کند", ["{f}"]), ("{p} پس از بررسی، {f} را ثبت می‌کند", ["{f}"]), ("پرونده به {p} ارجاع می‌شود و {p} {f} را ثبت می‌کند", ["{f}"]),
        ("{p} نظر خود را ثبت می‌کند", ["نظر"]), ("{p} قرارداد را تنظیم می‌کند و فایل قرارداد را بارگذاری می‌کند", ["فایل قرارداد"]), ("{p} کالا را تحویل می‌دهد و شماره رسید را ثبت می‌کند", ["شماره رسید"]), ("{p} مبلغ مصوب و تاریخ پرداخت را وارد می‌کند", ["مبلغ مصوب", "تاریخ پرداخت"]),
        ("{p} پرونده را بررسی می‌کند", []), ("{p} مدارک را بررسی می‌کند", []), ("{p} مبلغ را به حساب متقاضی واریز می‌کند", []), ("{p} پرداخت را انجام می‌دهد", []), ("{p} حساب را فعال می‌کند", []), ("{p} کارت را آماده می‌کند", []),
        ("پرداخت توسط {p} انجام می‌شود", []), ("درخواست توسط {p} بررسی می‌شود", []), ("درخواست برای بررسی به {p} ارجاع می‌شود", []), ("{p} وسایل را تحویل می‌دهد", []), ("انجام پرداخت بر عهده {p} است", []),
    ];

    private static readonly string[] Leads = ["", "بعد ", "سپس ", "پس از آن ", "بعد از آن ", "در ادامه ", "در مرحله بعد ", "آنگاه ", "بعدش ", "در گام بعد ", "و بعد ", "آن‌گاه ", "حالا ", "در مرحله بعدی "];

    /// <summary>A deadline inside the sentence («in»), at its end («end»), or in a sentence of its own.</summary>
    private static readonly string[] Deadlines =
    [
        "in:ظرف {d} ", "in:حداکثر ظرف {d} ", "in:حداکثر تا {d} ", "in:در مدت {d} ", "in:طی {d} ", "end: و {d} مهلت دارد", "end: و برای این کار {d} وقت دارد", "{p} {d} مهلت دارد.", "{p} {d} وقت دارد.", "{p} برای این کار {d} مهلت دارد.",
        "مهلت این کار {d} است.", "مهلت این مرحله {d} است.", "این کار باید ظرف {d} انجام شود.", "{p} حداکثر {d} فرصت دارد.", "مهلت {p} {d} است.",
    ];

    private static readonly (string Said, string Back)[] Refusals =
    [
        ("در صورت رد، درخواست به متقاضی برمی‌گردد.", "initiator"), ("در صورت عدم تأیید، درخواست برای اصلاح به متقاضی برگردانده می‌شود.", "initiator"), ("اگر تأیید نکرد به متقاضی برگردد.", "initiator"), ("اگر رد کرد برگردد به متقاضی.", "initiator"),
        ("در صورت رد به متقاضی بازگردانده می‌شود تا اصلاح کند.", "initiator"), ("اگه رد کرد برمی‌گرده به متقاضی.", "initiator"), ("در صورت رد، متقاضی باید درخواست را اصلاح کند.", "initiator"), ("اگر موافقت نکرد برگردد به متقاضی تا اصلاح کند.", "initiator"),
        ("اگر رد شد به مرحله قبل برمی‌گردد.", "previous"), ("اگر رد کند درخواست به مرحله قبل برمی‌گردد.", "previous"),
        ("اگر رد کرد، پرونده بسته می‌شود.", "end"), ("در صورت رد، فرایند پایان می‌یابد.", "end"), ("در صورت مخالفت، پرونده مختومه می‌شود.", "end"), ("اگر تأیید نشد فرایند پایان می‌یابد.", "end"), ("در صورت مخالفت، درخواست خاتمه می‌یابد.", "end"),
        ("اگر رد شد کار تمام است.", "end"), ("در صورت عدم موافقت، پرونده مختومه می‌گردد.", "end"),
    ];

    /// <summary>A condition on a number, before the sentence — or after it («;…»).</summary>
    private static readonly (string Said, string Op)[] Measures =
    [
        ("اگر {n} بیشتر از {v} باشد، ", ConditionOps.Gt), ("اگر {n} از {v} بیشتر بود ", ConditionOps.Gt), ("در صورتی که {n} بیش از {v} باشد، ", ConditionOps.Gt), ("چنانچه {n} بالای {v} باشد، ", ConditionOps.Gt), ("فقط اگر {n} کمتر از {v} باشد ", ConditionOps.Lt),
        ("وقتی {n} بیشتر از {v} است، ", ConditionOps.Gt), ("اگه {n} بالای {v} بود ", ConditionOps.Gt), ("در صورتی که {n} کمتر از {v} باشد ", ConditionOps.Lt), ("اگر {n} حداقل {v} باشد، ", ConditionOps.Gte), ("اگر {n} حداکثر {v} باشد، ", ConditionOps.Lte),
        ("فقط وقتی {n} بالاتر از {v} باشد، ", ConditionOps.Gt), ("چنانچه {n} از {v} کمتر باشد، ", ConditionOps.Lt), (";، فقط اگر {n} بیشتر از {v} باشد", ConditionOps.Gt), (";، فقط اگر {n} کمتر از {v} باشد", ConditionOps.Lt), (";، فقط اگر {n} حداقل {v} باشد", ConditionOps.Gte),
    ];

    private static readonly string[] Kinds = ["اگر {n} {v} باشد، ", "اگر {n} {v} بود ", "در صورتی که {n} {v} باشد، ", "فقط وقتی {n} {v} است ", "اگه {n} {v} بود ", "چنانچه {n} {v} باشد، "];

    private static readonly (string Said, string? Channel)[] Notices =
    [
        ("در پایان به متقاضی اطلاع داده می‌شود.", null), ("در پایان به متقاضی پیامک ارسال شود.", "sms"), ("در نهایت نتیجه به متقاضی ایمیل می‌شود.", "email"), ("آخر کار به درخواست‌کننده خبر داده شود.", null), ("نتیجه با پیامک به متقاضی اعلام می‌شود.", "sms"),
        ("آخرش به متقاضی خبر بدهید.", null), ("در پایان نتیجه به اطلاع متقاضی می‌رسد.", null), ("سپس پیامکی برای متقاضی ارسال می‌شود.", "sms"), ("و در آخر متقاضی با ایمیل باخبر می‌شود.", "email"),
    ];

    /// <summary>Two to four steps in order: approvals and work with conditions, deadlines, refusals, and perhaps a notice at the end.</summary>
    public ReadingCase InOrder()
    {
        _made = 0;
        var (number, values) = Pick(Numbers);
        var (choice, options) = Pick(Choices);
        var chosen = Chance(0.5);
        var start = Draw(Labels.Where(l => l != number && l != "نوع درخواست"), _random.Next(1, 4)).Append(number).ToList();
        if (chosen) start.Add(choice);
        start = Draw(start, start.Count);
        var text = new List<string> { Pick(Begins).Replace("{s}", Pick(Starters)).Replace("{L}", Join([.. start.Select(l => l == choice && chosen ? $"{l} ({string.Join("، ", options)})" : l)])) };
        var steps = new List<PlanStep>();
        var results = Draw(Results, 4);
        foreach (var (p, k) in Draw(People, _random.Next(2, 5)).Select((p, k) => (p, k)))
        {
            PlanStep step;
            string body;
            if (Chance(0.5)) { step = Approval(p); body = Pick(Approves); }
            else { var (said, enters) = Pick(Works); step = Task(p, [.. enters.Select(e => e.Replace("{f}", results[k]))]); body = said.Replace("{f}", results[k]); }
            body = body.Replace("{p}", p.Said);
            var (before, after, next) = ("", "", (string?)null);
            if (Chance(0.25))
            {
                var (said, op) = Pick(Measures);
                var value = Pick(values);
                said = said.Replace("{n}", number).Replace("{v}", value);
                if (said[0] == ';') after = said[1..]; else before = said;
                step.OnlyIf = When(number, op, value);
            }
            else if (chosen && Chance(0.2)) { var value = Pick(options); before = Pick(Kinds).Replace("{n}", choice).Replace("{v}", value); step.OnlyIf = When(choice, ConditionOps.Eq, value); }
            if (Chance(0.35))
            {
                var (d, iso) = Pick(Times);
                var way = Pick(Deadlines).Replace("{d}", d).Replace("{p}", p.Said);
                var inside = way.StartsWith("in:", StringComparison.Ordinal);
                if (!inside && !way.StartsWith("end:", StringComparison.Ordinal)) { next = way; step.Due = iso; }
                else if (body.StartsWith(p.Said + " ", StringComparison.Ordinal) && (inside || after.Length == 0))
                {
                    var rest = body[(p.Said.Length + 1)..];
                    body = !inside ? body + way[4..] : rest.StartsWith("باید ", StringComparison.Ordinal) ? $"{p.Said} باید {way[3..]}{rest[5..]}" : $"{p.Said} {way[3..]}{rest}";
                    step.Due = iso;
                }
            }
            // (two limits of one number right after one another may be a ladder, unless the second is said to come next)
            var ladder = before.Length > 0 && step.OnlyIf?.Field == number && steps.LastOrDefault()?.OnlyIf?.Field == number;
            text.Add(Pick(ladder ? Leads[1..] : Leads) + before + body + after + ".");
            if (next is not null) text.Add(next);
            if (step.Kind == StepKinds.Approval && Chance(0.4)) { var (said, back) = Pick(Refusals); text.Add(said); step.OnReject = back; }
            steps.Add(step);
        }
        if (Chance(0.45)) { var (said, channel) = Pick(Notices); text.Add(said); steps.Add(Notice(Initiator, channel)); }
        return Case("in order", string.Join(' ', text), start, steps);
    }

    // ================================================================== decisions, work at the same time, lateness, waits, turns

    /// <summary>One or two structures: a decision with its «otherwise», work at the same time, an order said the other way round,
    /// lateness, the same person again, a wait, turns, amounts, a notice to someone else — and perhaps a deadline for all.</summary>
    public ReadingCase Structured()
    {
        _made = 0;
        var (number, values) = Pick(Numbers);
        var v = Pick(values);
        var start = Draw(Draw(Labels.Where(l => l != number), 2).Append(number), 3);
        var text = new List<string> { $"{Pick(Starters[..3])} درخواست را با {Join(start)} ثبت می‌کند." };
        var steps = new List<PlanStep>();
        var who = new Queue<Someone>(Draw(Organisation, 6));
        // («مبالغ» may mean either of two amounts)
        var results = new Queue<string>(Draw(Results.Where(r => r != "مبلغ مصوب"), 8));
        for (var n = _random.Next(1, 3); n > 0; n--)
        {
            var lead = Pick(Leads[..6]);
            var (a, b) = (who.Dequeue(), who.Dequeue());
            var (f, g) = (results.Dequeue(), results.Dequeue());
            switch (_random.Next(12))
            {
                case 0:
                    var (said, op) = Pick<(string, string)>([("بیشتر از {v} باشد", ConditionOps.Gt), ("از {v} بیشتر باشد", ConditionOps.Gt), ("کمتر از {v} باشد", ConditionOps.Lt)]);
                    text.Add($"{lead}اگر {number} {said.Replace("{v}", v)}، {a.Said} تأیید می‌کند و {Pick(["در غیر این صورت", "وگرنه", "در غیر این صورت،"])} {b.Said} تأیید می‌کند.");
                    steps.Add(Decision(When(number, op, v), Approval(a), Approval(b)));
                    break;
                case 1:
                    text.Add($"{lead}اگر {number} بیشتر از {v} باشد، {a.Said} تأیید می‌کند. در غیر این صورت {b.Said} تأیید می‌کند.");
                    steps.Add(Decision(When(number, ConditionOps.Gt, v), Approval(a), Approval(b)));
                    break;
                case 2:
                    text.Add(lead + Pick([$"هم‌زمان {a.Said} {f} را ثبت می‌کند و {b.Said} {g} را ثبت می‌کند.", $"{a.Said} {f} را ثبت می‌کند و هم‌زمان {b.Said} {g} را ثبت می‌کند.", $"دو کار هم‌زمان انجام می‌شود: {a.Said} {f} را ثبت می‌کند و {b.Said} {g} را ثبت می‌کند."]));
                    steps.Add(Together(Task(a, f), Task(b, g)));
                    break;
                case 3:
                    text.Add(lead + Pick([$"{a.Said} و {b.Said} هم‌زمان درخواست را بررسی می‌کنند.", $"{a.Said} و {b.Said} به‌طور هم‌زمان مدارک را بررسی می‌کنند."]));
                    steps.Add(Together(Task(a), Task(b)));
                    break;
                case 4:
                    text.Add(lead + Pick([$"{a.Said} و سپس {b.Said} درخواست را تأیید می‌کنند.", $"{a.Said} و بعد {b.Said} تأیید می‌کنند."]));
                    steps.AddRange([Approval(a), Approval(b)]);
                    break;
                case 5:
                    text.Add(lead + Pick([$"{a.Said} درخواست را تأیید می‌کند. قبل از تأیید {a.Said}، {b.Said} {f} را ثبت می‌کند.", $"{a.Said} درخواست را تأیید می‌کند. پیش از آن {b.Said} {f} را ثبت می‌کند."]));
                    steps.AddRange([Task(b, f), Approval(a)]);
                    break;
                case 6:
                    var (late, past) = Pick<(string, string?)>([($"اگر تا پایان مهلت انجام نشد به {b.Said} اطلاع داده شود.", null), ($"در صورت تأخیر به {b.Said} اطلاع داده می‌شود.", null), ($"اگر یک روز از مهلت گذشت به {b.Said} اطلاع داده شود.", "P1D"), ($"در صورت گذشتن مهلت به {b.Said} یادآوری شود.", null)]);
                    text.Add($"{lead}{a.Said} ظرف ۲ روز کاری {f} را ثبت می‌کند. {late}");
                    var due = Task(a, f);
                    due.Due = "P2D";
                    due.Escalation = new PlanEscalation { Action = "notify", To = b.Actor, After = past ?? "" };
                    steps.Add(due);
                    break;
                case 7:
                    var first = Task(a, f);
                    var again = Task(a, g);
                    var same = Chance(0.5);
                    if (same) again.Actor = new PlanActor { Text = "همان " + a.Said, Kind = ActorKinds.SameAs, Step = first.Id };
                    text.Add($"{lead}{a.Said} {f} را ثبت می‌کند. سپس {b.Said} تأیید می‌کند. بعد {(same ? "همان" : "دوباره")} {a.Said} {g} را ثبت می‌کند.");
                    steps.AddRange([first, Approval(b), again]);
                    break;
                case 8:
                    var (length, iso) = Pick<(string, string)>([("۳۰ روز", "P30D"), ("سه روز", "P3D"), ("یک هفته", "P7D")]);
                    text.Add(Pick([$"{lead}{length} صبر می‌کنیم. بعد {a.Said} {f} را ثبت می‌کند.", $"{length} بعد {a.Said} {f} را ثبت می‌کند.", $"پس از {length}، {a.Said} {f} را ثبت می‌کند."]));
                    steps.AddRange([new PlanStep { Id = Id(), Kind = StepKinds.Wait, Name = "انتظار", Wait = iso }, Task(a, f)]);
                    break;
                case 9:
                    var group = Pick([.. Organisation.Where(p => p.Kind == ActorKinds.Group)]);
                    var shared = Chance(0.5);
                    text.Add(lead + (shared ? $"درخواست به نوبت بین اعضای {group.Said} تقسیم می‌شود." : $"یکی از اعضای {group.Said} به نوبت {f} را ثبت می‌کند."));
                    var turn = shared ? Task(group) : Task(group, f);
                    turn.Actor!.Pick = "roundRobin";
                    steps.Add(turn);
                    break;
                case 10:
                    var large = number == "مبلغ درخواست";
                    text.Add(lead + (large ? Pick([$"برای مبالغ بالای ۵۰ میلیون تومان {a.Said} هم باید تأیید کند.", $"فقط برای مبالغ بیشتر از ۵۰ میلیون تومان {a.Said} تأیید می‌کند."]) : $"اگر {number} بیشتر از {v} باشد {a.Said} هم تأیید می‌کند."));
                    var some = Approval(a);
                    some.OnlyIf = When(number, ConditionOps.Gt, large ? "۵۰ میلیون تومان" : v);
                    steps.Add(some);
                    break;
                default:
                    var (told, channel) = Pick<(string, string?)>([($"به {b.Said} اطلاع داده می‌شود.", null), ($"سپس به {b.Said} پیامک ارسال می‌شود.", "sms"), ($"{b.Said} هم در جریان قرار می‌گیرد.", null)]);
                    text.Add($"{lead}{a.Said} {f} را ثبت می‌کند. {told}");
                    steps.AddRange([Task(a, f), Notice(b.Actor, channel)]);
                    break;
            }
        }
        string? whole = null;
        if (Chance(0.2))
        {
            var (said, iso) = Pick<(string, string)>([("هر مرحله ۳ روز کاری مهلت دارد.", "P3D"), ("مهلت هر مرحله یک روز کاری است.", "P1D"), ("برای هر مرحله حداکثر ۲ روز وقت در نظر گرفته شود.", "P2D")]);
            text.Add(said);
            foreach (var s in steps.Concat(steps.SelectMany(s => s.Branches).SelectMany(b => b.Steps)).Where(s => s.Kind is StepKinds.Task or StepKinds.Approval)) s.Due ??= iso;
        }
        else if (Chance(0.25)) { (var said, whole) = Pick<(string, string)>([("کل فرایند نباید بیش از ۱۰ روز کاری طول بکشد.", "P10D"), ("کل کار حداکثر ۵ روز کاری مهلت دارد.", "P5D"), ("در مجموع ظرف یک هفته باید تمام شود.", "P7D")]); text.Add(said); }
        return Case("structures", string.Join(' ', text), start, steps, whole);

        PlanStep Decision(PlanCondition when, PlanStep then, PlanStep other) => new() { Id = Id(), Kind = StepKinds.Decision, Name = "تصمیم", Branches = [new PlanBranch { When = when, Steps = [then] }, new PlanBranch { Otherwise = true, Steps = [other] }] };
        PlanStep Together(PlanStep one, PlanStep other) => new() { Id = Id(), Kind = StepKinds.Parallel, Name = "هم‌زمان", Branches = [new PlanBranch { Steps = [one] }, new PlanBranch { Steps = [other] }] };
    }

    // ================================================================== whose approval how much needs

    private static readonly (string Label, string[] Limits)[] Ladders =
    [
        ("مبلغ درخواست", ["۲۰ میلیون تومان", "۵۰ میلیون تومان", "۲۰۰ میلیون تومان", "۵۰۰ میلیون تومان"]), ("مبلغ وام", ["۱۰۰ میلیون ریال", "پانصد میلیون ریال", "۲ میلیارد ریال", "۱۰ میلیارد ریال"]), ("تعداد روز", ["۳ روز", "۱۰ روز", "۲۰ روز", "۳۰ روز"]),
    ];

    /// <summary>Two to four rungs of a ladder, said in one sentence that leaves out what the rungs share, or a line for each.</summary>
    public ReadingCase Ladder()
    {
        _made = 0;
        var (field, all) = Pick(Ladders);
        var days = field == "تعداد روز";
        var limits = all.Skip(_random.Next(2)).Take(_random.Next(1, 4)).ToList();
        var who = Draw(Organisation, limits.Count + 1);
        var start = Draw(Draw(Labels.Where(l => l != field && !(l.StartsWith("مبلغ", StringComparison.Ordinal) || l == "تعداد روز")), 2).Append(field), 3);
        var (verb, noun) = Pick<(string, string)>([("تأیید می‌کند", "تأیید"), ("تصویب می‌کند", "تصویب")]);
        var things = days ? "درخواست‌های" : Pick(["مبالغ", "درخواست‌های"]);
        var n = limits.Count;
        // the ranges, each in the words of one way of saying
        var below = _random.Next(3);
        string Up(int i) => (below switch { 0 => "تا ", 1 => "تا سقف ", _ => "حداکثر " }) + limits[i];
        string Over() => Pick([$"بیشتر از {limits[^1]}", $"بالای {limits[^1]}", "بیشتر از آن", "بالاتر از آن"]);
        string Middle(int i) => Pick([Up(i), $"از {limits[i - 1]} تا {limits[i]}", $"بین {limits[i - 1]} تا {limits[i]}"]);
        string Said(int i) => i == 0 ? Up(0) : i < n ? Middle(i) : Over();
        var form = _random.Next(9);
        // («تا ۳ روز» beside who does it, without «برای», is a deadline)
        if (days && form is 2 or 5 or 6) form = 0;
        var rungs = Enumerable.Range(0, n + 1).ToList();
        string List(Func<int, string> one) => string.Join("، ", rungs.Take(n).Select(one)) + " و " + one(n);
        var said = form switch
        {
            0 => List(i => $"{(i == 0 ? things + " " : "")}{Said(i)} را {who[i].Said}{(i == n ? " " + verb : "")}") + ".",
            1 => List(i => $"{(i == 0 ? things + " " : "")}{Said(i)} را {who[i].Said}{(i == 0 ? " " + verb : "")}") + ".",
            2 => $"{noun} درخواست‌های " + List(i => $"{Said(i)} با {who[i].Said}") + " است.",
            3 => List(i => $"برای {(i == 0 ? things + " " : "")}{Said(i)} {noun} {who[i].Said}") + " لازم است.",
            4 => List(i => i < n ? $"اگر {(i == 0 ? field + " " : "")}{Up(i)} باشد {who[i].Said}" : $"اگر بیشتر باشد {who[i].Said} {verb}") + ".",
            5 => $"{noun} بر اساس مبلغ است:\n" + string.Join("\n", rungs.Select(i => $"- {Said(i)}: {who[i].Said}")) + "\n",
            6 => string.Join("، ", rungs.Take(n).Select(i => $"{who[i].Said} {Up(i)}{(i == 0 ? " " + verb : "")}")) + $" و {Over()} با {who[n].Said} است.",
            7 => $"{things} {Up(0)} را {who[0].Said} {verb}" + string.Concat(rungs.Skip(1).Select(i => $"؛ {Said(i)} را {who[i].Said}")) + ".",
            _ => $"{things} بالای {limits[^1]} را {who[n].Said}" + string.Concat(Enumerable.Range(0, n - 1).Reverse().Select(i => $"، بالای {limits[i]} را {who[i + 1].Said}")) + $" و {Pick(["کمتر از آن", "بقیه"])} را {who[0].Said} {verb}.",
        };
        var text = $"{Pick(Starters[..3])} درخواست را با {Join(start)} ثبت می‌کند. {(form is 5 or 3 ? "" : Pick(["", "", "سپس ", "بعد ", "پس از آن "]))}{said}";
        // (the rung that is written first is asked first; the last is whatever is left)
        var branches = rungs.Select(i => new PlanBranch
        {
            When = i == n ? When(field, ConditionOps.Gt, limits[^1]) : i == 0 ? When(field, ConditionOps.Lte, limits[0]) : new PlanCondition { All = [When(field, ConditionOps.Gt, limits[i - 1]), When(field, ConditionOps.Lte, limits[i])] },
            Steps = [Approval(who[i])],
        }).ToList();
        var steps = new List<PlanStep> { new() { Id = Id(), Kind = StepKinds.Decision, Name = "تصمیم", Branches = branches } };
        if (Chance(0.25)) { var (d, iso) = Pick(Times); text = text.TrimEnd(' ') + (text[^1] == '\n' ? "" : " ") + $"مهلت {Pick(["تأیید", "این مرحله"])} {d} است."; foreach (var b in branches) b.Steps[0].Due = iso; }
        if (Chance(0.4)) { var (back, to) = Pick(Refusals[..5]); text = text.TrimEnd(' ') + (text[^1] == '\n' ? "" : " ") + back; foreach (var b in branches) b.Steps[0].OnReject = to; }
        if (Chance(0.5)) { var p = Pick([.. Organisation.Where(p => !who.Contains(p))]); var f = Pick(Results); text = text.TrimEnd(' ') + (text[^1] == '\n' ? "" : " ") + $"{Pick(["بعد", "سپس", "در پایان"])} {p.Said} {f} را ثبت می‌کند."; steps.Add(Task(p, f)); }
        return Case("ladders", text, start, steps);
    }

    // ================================================================== later instructions

    /// <summary>A plain process and one to three later instructions, each a change of the plan: a step taken out, put before or after
    /// another or handed to someone else, a deadline, a condition, a field, a refusal, a notice.</summary>
    public ReadingCase Instructed()
    {
        while (true)
        {
            _made = 0;
            var (number, values) = Pick(Numbers);
            var start = Draw(Draw(Labels.Where(l => l != number), 2).Append(number), 3);
            var who = Draw(People.Where(p => p.Said != "مدیر مستقیم او"), 3);
            var results = Draw(Results, 2);
            var last = Chance(0.5) ? Approval(who[2]) : Task(who[2], results[1]);
            var steps = new List<PlanStep> { Approval(who[0]), Task(who[1], results[0]), last };
            var text = new List<string>
            {
                $"{Pick(Starters[..3])} درخواست را با {Join(start)} ثبت می‌کند.", $"{who[0].Said} درخواست را تأیید می‌کند.", $"{Pick(["بعد ", "سپس ", ""])}{who[1].Said} {results[0]} را ثبت می‌کند.",
                $"{Pick(["پس از آن ", "در ادامه ", ""])}{who[2].Said} {(last.Kind == StepKinds.Approval ? "درخواست را تأیید می‌کند." : results[1] + " را ثبت می‌کند.")}",
            };
            if (Chance(0.5)) { text.Add("در پایان به متقاضی اطلاع داده می‌شود."); steps.Add(Notice(Initiator, null)); }
            var after = new After(steps, start, number, values);
            var said = new List<string>();
            for (var n = _random.Next(1, 4); n > 0; n--) if (Change(after) is { } change) said.Add(change); else { said.Clear(); break; }
            if (said.Count > 0) return Case("instructions", string.Join(' ', text), after.Start, after.Steps, after.CaseDue, said);
        }
    }

    /// <summary>The plan as the instructions so far leave it.</summary>
    private sealed record After(List<PlanStep> Steps, List<string> Start, string Number, string[] Values)
    {
        public string? CaseDue { get; set; }
        /// <summary>A deadline said for every step: one put in later has it too.</summary>
        public string? Each { get; set; }
        public IEnumerable<PlanStep> Work => Steps.Where(s => s.Kind is StepKinds.Task or StepKinds.Approval);
    }

    /// <summary>One instruction, and the plan changed by it; null when the drawn change does not suit the plan.</summary>
    private string? Change(After plan)
    {
        var (steps, start, number, values) = plan;
        var work = plan.Work.ToList();
        var step = Pick(work);
        var (p, approval, enters) = (step.Actor!.Text!, step.Kind == StepKinds.Approval, step.Fills.FirstOrDefault());
        var other = Pick([.. People.Where(x => x.Said != "مدیر مستقیم او" && work.All(s => s.Actor!.Text != x.Said))]);
        var result = Pick([.. Results.Where(r => !work.Any(s => s.Fills.Contains(r)))]);
        var (d, iso) = Pick(Times);
        var at = steps.IndexOf(step);
        PlanStep New(PlanStep made) { made.Due = plan.Each; return made; }
        switch (_random.Next(17))
        {
            case 0:
                if (work.Count < 3) return null;
                steps.Remove(step);
                return approval ? Pick([$"مرحلهٔ تأیید {p} را حذف کن.", $"تأیید {p} لازم نیست.", $"تأیید {p} را بردار."]) : Pick([$"مرحلهٔ {p} را حذف کن.", $"مرحلهٔ ثبت {enters} را حذف کن."]);
            case 1:
                step.Actor = other.Actor;
                return !approval ? Pick([$"به‌جای {p}، {other.Said} این کار را انجام بدهد.", $"ثبت {enters} را {other.Said} انجام بدهد، نه {p}."])
                    : work.Count(s => s.Kind == StepKinds.Approval) == 1 ? Pick([$"به‌جای {p}، {other.Said} تأیید کند.", $"تأیید را به‌جای {p} به {other.Said} بسپار.", $"تأیید با {other.Said} باشد، نه {p}."]) : $"به‌جای {p}، {other.Said} تأیید کند.";
            case 2:
                step.Due = iso;
                return Pick([$"{p} {d} وقت داشته باشد.", $"مهلت {p} {d} باشد.", $"برای {p} {d} مهلت بگذار.", $"{p} حداکثر {d} فرصت دارد.", $"به {p} {d} وقت بده."]);
            case 3:
                var more = Pick([.. Labels.Where(l => !start.Contains(l) && l != number)]);
                start.Add(more);
                return Pick([$"{more} را هم بپرس.", $"{more} را هم به فرم اضافه کن.", $"در فرم درخواست {more} را هم بگیر.", $"فیلد {more} را هم اضافه کن."]);
            case 4:
                if (start.Count(l => l != number) < 2) return null;
                var less = Pick([.. start.Where(l => l != number)]);
                start.Remove(less);
                return Pick([$"{less} را از فرم حذف کن.", $"{less} را نپرس.", $"{less} لازم نیست.", $"فیلد {less} را بردار."]);
            case 5:
                steps.Insert(at + 1, New(Approval(other)));
                return Pick([$"بعد از {p}، {other.Said} هم تأیید کند.", $"پس از {p} {other.Said} هم باید درخواست را تأیید کند."]);
            case 6:
                steps.Insert(at, New(Approval(other)));
                return Pick([$"قبل از {p}، {other.Said} هم تأیید کند.", $"پیش از {p} {other.Said} هم باید تأیید کند."]);
            case 7:
                if (!approval) return null;
                step.OnReject = "initiator";
                return Pick([$"اگر {p} رد کرد به متقاضی برگردد.", $"اگر {p} تأیید نکرد، درخواست به متقاضی برگردد تا اصلاح کند.", $"در صورت رد {p}، به متقاضی برگردد."]);
            case 8:
                if (!approval) return null;
                step.OnReject = "end";
                return Pick([$"اگر {p} رد کرد پرونده بسته شود.", $"اگر {p} رد کرد فرایند تمام شود."]);
            case 9:
                var v = Pick(values);
                step.OnlyIf = When(number, ConditionOps.Gt, v);
                return approval ? Pick([$"تأیید {p} فقط وقتی لازم است که {number} بیشتر از {v} باشد.", $"{p} فقط اگر {number} بیشتر از {v} بود تأیید کند."]) : $"ثبت {enters} فقط وقتی لازم است که {number} بیشتر از {v} باشد.";
            case 10:
                steps.Add(Notice(other.Actor, "sms"));
                return Pick([$"در پایان به {other.Said} پیامک بزن.", $"آخرش به {other.Said} پیامک ارسال شود."]);
            case 11:
                plan.Each = iso;
                foreach (var s in work) s.Due = iso;
                return Pick([$"هر مرحله {d} مهلت داشته باشد.", $"برای همه مراحل {d} مهلت بگذار."]);
            case 12:
                steps.Insert(at + 1, New(Task(other, result)));
                return $"بعد از {p}، {other.Said} {result} را ثبت کند.";
            case 13:
                step.Fills.Add(result);
                return Pick([$"{p} {result} را هم ثبت کند.", $"{p} {result} را هم وارد کند."]);
            case 14:
                if (work.IndexOf(step) + 1 is var next && next >= work.Count) return null;
                (steps[at], steps[at + 1]) = (steps[at + 1], steps[at]);
                return $"جای {p} و {steps[at].Actor!.Text} را عوض کن.";
            case 15:
                plan.CaseDue = iso;
                return Pick([$"کل فرایند نباید بیش از {d} طول بکشد.", $"مهلت کل پرونده {d} باشد."]);
            default:
                if (steps.FirstOrDefault(s => s.Notice?.To?.Kind == ActorKinds.Initiator) is { } told && Chance(0.5)) { steps.Remove(told); return Pick(["اطلاع‌رسانی به متقاضی را حذف کن.", "به متقاضی اطلاع ندهید.", "لازم نیست به متقاضی خبر داده شود."]); }
                var named = Pick(["عنوان تازه", "مشخصات تکمیلی", "کد رهگیری"]);
                var was = Pick([.. start.Where(l => l != number)]);
                if (start.Contains(named)) return null;
                start[start.IndexOf(was)] = named;
                return Pick([$"اسم «{was}» را بگذار «{named}».", $"به‌جای «{was}» بنویس «{named}».", $"عنوان فیلد «{was}» را به «{named}» تغییر بده."]);
        }
    }
}
