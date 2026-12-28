using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>Messages while a step waits to be done (docs/spec/COMPOSER.md §2.1): before its deadline, so long after it was given, again and again.</summary>
internal sealed partial class ProcessReading
{
    /// <summary>What stands between a length of time and the deadline it is before («یک روز | قبل از | پایان مهلت»).</summary>
    private static readonly string[][] BeforeIt = Lexicon.Phrases("قبل از", "پیش از", "زودتر از", "مانده به", "مانده تا", "باقی مانده به", "باقی مانده تا", "باقیمانده به", "باقیمانده تا", "مونده به", "مونده تا", "تا");
    /// <summary>The same without a length of time.</summary>
    private static readonly string[][] NearIt = Lexicon.Phrases("قبل از", "پیش از", "نزدیک", "نزدیک به", "در نزدیکی", "در استانه", "در استانه ی", "استانه");
    private static readonly HashSet<string> Closing = Lexicon.Set("پایان اتمام انقضا انقضای تمام انتها انتهای اخر سر رسیدن شدن گذشتن یافتن امدن به پایان‌یافتن");
    private static readonly HashSet<string> Limit = Lexicon.Set("مهلت موعد فرصت سررسید مهلتش موعدش فرصتش مهلتشان مهلتشون سررسیدش ددلاین دیدلاین");
    /// <summary>Who has the step, said without a name.</summary>
    private static readonly HashSet<string> Whoever = Lexicon.Set("او وی ایشان انها خودش خود خودشان همان مسئول مسئولش مسئولان انجامدهنده انجامدهندهاش مربوطه مربوط شخص فرد کاربر همین طرف بهش بهشون");
    /// <summary>Words that say a message is to remind.</summary>
    private static readonly HashSet<string> Reminds = Lexicon.Set("یاداوری هشدار تذکر یاداور اخطار");
    private static readonly HashSet<string> Constantly = Lexicon.Set("مرتب مرتبا مدام پیوسته مکرر مکررا دائم دائما");
    private static readonly string[] Ordinals = ["اول", "دوم", "سوم", "چهارم", "پنجم", "ششم", "هفتم", "هشتم", "نهم", "دهم"];

    /// <summary>The deadline named from a word on («پایان مهلت»، «تمام شدن مهلت»، «سررسید»): its last word.</summary>
    private int? DeadlineAt(int k)
    {
        var s = k < Text.Tokens.Count ? Text.SentenceOf(k) : -1;
        bool In(int i) => i < Text.Tokens.Count && Text.SentenceOf(i) == s;
        for (var n = 0; n < 4 && In(k) && Closing.Contains(W(k)); n++) k++;
        // («پایان زمان مقرر»، «پایان وقت تعیین‌شده»: of a day's work nothing is said)
        if (In(k + 1) && W(k) is "زمان" or "وقت" or "مدت" && W(k + 1) is "مقرر" or "تعیین" or "مشخص" or "تعیینشده" or "مجاز") { k++; while (In(k + 1) && W(k + 1) is "شده") k++; return k; }
        if (!In(k) || !Limit.Contains(W(k))) return null;
        while (In(k + 1) && !Text.Tokens[k + 1].Comma && W(k + 1) is "او" or "وی" or "ایشان" or "ان" or "این" or "خود" or "مقرر" or "مرحله" or "کار" or "انجام" or "تعیین" or "شده" or "هر" or "مربوطه") k++;
        return k;
    }

    /// <summary>«یک روز قبل از پایان مهلت»، «۲ روز به پایان مهلت مانده بود»: how long before the deadline (null where it is not said), and where it stands.</summary>
    private (string? Iso, int From, int To)? BeforeDeadline(IReadOnlyList<int> at)
    {
        if (at.Count == 0) return null;
        foreach (var d in Text.Durations.Where(d => at.Contains(d.From)))
        {
            if (Text.Starts(d.To + 1, BeforeIt) is > 0 and var n && DeadlineAt(d.To + 1 + n) is { } end && (W(d.To + 1) != "تا" || W(end + 1) is "مانده" or "باقی" or "مونده" or "وقت" or "فرصت")) return (d.Iso, d.From, W(d.To + 1) == "تا" ? end + 1 : end);
            // «هر کار ۳ روز مهلت دارد و یک روز قبلش …»
            var it = W(d.To + 1) is "قبلش" or "پیشش" or "زودتر" ? d.To + 1 : W(d.To + 1) is "قبل" or "پیش" && W(d.To + 2) == "از" && W(d.To + 3) is "ان" or "این" ? d.To + 3 : -1;
            if (it > 0 && DeadlineBefore(d.From) is not null) return (d.Iso, d.From, it);
            if (W(d.To + 1) == "به" && DeadlineAt(d.To + 2) is { } last && W(last + 1) is "مانده" or "باقی" or "مونده") return (d.Iso, d.From, last + 1);
        }
        foreach (var i in at)
            if (Text.Starts(i, NearIt) is > 0 and var n && DeadlineAt(i + n) is { } end && !Text.Durations.Any(d => d.To == i - 1)) return (null, i, end);
        return null;
    }

    /// <summary>«یک روز بعد از پایان مهلت»، «دو روز پس از اتمام مهلت»: how long after the deadline is over, and where it stands.</summary>
    private (string Iso, int From, int To)? AfterDeadline(IReadOnlyList<int> at)
    {
        foreach (var d in Text.Durations.Where(d => at.Contains(d.From)))
            if (W(d.To + 1) is "بعد" or "پس" && W(d.To + 2) == "از" && DeadlineAt(d.To + 3) is { } end) return (d.Iso, d.From, end);
        return null;
    }

    /// <summary>«هر روز»، «هر دو روز یک بار»، «روزانه»، «یک روز در میان»: how often, and where it stands.</summary>
    private (string Iso, int From, int To)? HowOften(IReadOnlyList<int> at)
    {
        foreach (var i in at)
        {
            if (W(i) is "روزانه" or "روزی" && (W(i) == "روزانه" || W(i + 1) is "یک" or "1" or "یکبار")) return ("P1D", i, W(i) == "روزی" ? W(i + 1) == "یکبار" ? i + 1 : i + 2 : i);
            if (W(i) is "هفتگی") return ("P1W", i, i);
            if (Constantly.Contains(W(i))) return ("P1D", i, i);
            var to = -1;
            string? iso = null;
            if (W(i) == "هر" && Text.Durations.FirstOrDefault(d => d.From == i + 1) is { } d1) (iso, to) = (d1.Iso, d1.To);
            else if (W(i) == "هر" && W(i + 1) is "روز" or "هفته" or "ساعت") (iso, to) = (W(i + 1) == "روز" ? "P1D" : W(i + 1) == "هفته" ? "P1W" : "PT1H", i + 1);
            else if (Text.Durations.FirstOrDefault(d => d.From == i) is { Iso: "P1D" } day && W(day.To + 1) == "در" && W(day.To + 2) == "میان") return ("P2D", i, day.To + 2);
            if (iso is null) continue;
            while (W(to + 1) is "کاری" or "یک" or "یکبار" or "بار" or "1" or "صبح" or "مرتبه" && at.Contains(to + 1)) to++;
            return (iso, i, to);
        }
        return null;
    }

    /// <summary>«بعد از ۲ روز»، «۲ روز بعد»، «از روز سوم»: how long after the step was given, and where it stands.</summary>
    private (string Iso, int From, int To)? SinceGiven(IReadOnlyList<int> at)
    {
        foreach (var d in Text.Durations.Where(d => at.Contains(d.From)))
        {
            var from = d.From;
            while (from > at[0] && W(from - 1) is "بعد" or "پس" or "از" or "گذشت" or "با" or "گذشتن") from--;
            if (from < d.From) return (d.Iso, from, d.To);
            if (W(d.To + 1) is "بعد" or "پس") return (d.Iso, d.From, W(d.To + 2) == "از" && W(d.To + 3) is "ان" or "این" ? d.To + 3 : d.To + 1);
        }
        foreach (var i in at)
            if (W(i) == "روز" && Array.IndexOf(Ordinals, W(i + 1)) is > 0 and var nth && at.Contains(i + 1) && W(i - 1) is not ("هر" or "ان")) return ($"P{nth}D", W(i - 1) is "از" or "در" && at.Contains(i - 1) ? i - 1 : i, i + 1);
        return null;
    }

    /// <summary>
    /// «یک روز قبل از پایان مهلت به او یادآوری شود»، «هر روز یادآوری شود تا انجام دهد»: no step of the case but a message while one waits to be done — null for anything that is not
    /// said to come before a deadline, again and again, or so long after a step was given to whoever has it.
    /// </summary>
    private Passage? Reminder(Clause c, List<string> words)
    {
        if (c.At.Count < 2 || c.IsCondition || words.Any(w => w is "ارجاع" or "واگذار" or "محول" or "سپرده")) return null;
        if (!words.Any(w => Lexicon.Inform.Contains(w) || Reminds.Contains(w))) return null;
        // (what is said of every step may be said before the first of them)
        if (!Passages.Any(p => p.Person) && !EachOne(c)) return null;
        var under = c.Under?.At ?? [];
        var before = BeforeDeadline(c.At) ?? BeforeDeadline(under);
        var often = before is null ? HowOften(c.At) : null;
        var past = before is null && under.Count == 0 ? AfterDeadline(c.At) : null;
        var since = before is null && past is null && under.Count == 0 ? SinceGiven(c.At) : null;
        // «ظرف ۲ روز تأیید می‌کند. اگر تأیید نکرد به او یادآوری شود»: nobody who refused is reminded — they are late
        var missed = before is null && often is null && since is null && c.Under is { } no && Lexicon.Negative.Contains(W(no.At[^1])) && !Words(no.At).Any(Lexicon.Refusal.Contains) && !Late(no) && words.Any(Reminds.Contains);
        if (before is null && often is null && since is null && past is null && !missed) return null;
        var last = Passages.LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt));
        var place = new[] { before is { } b ? (b.From, b.To) : (-1, -1), often is { } o ? (o.From, o.To) : (-1, -1), since is { } g ? (g.From, g.To) : (-1, -1), past is { } over ? (over.From, over.To) : (-1, -1) };
        // whoever it names, apart from the words of the time («… به پایان مهلت مدیر مالی»)
        var told = _who.All(c, labelled: true).Where(a => a.Part == SaidActor.Toward && !place.Any(x => a.From >= x.Item1 && a.To <= x.Item2)).ToList();
        var nobody = told.Count == 0 && !words.Any(Above.Contains) || told.Count > 0 && told.All(a => a.Actor.Kind == ActorKinds.SameAs || ComposerText.Words(a.Actor.Text).All(Whoever.Contains) || Concerned(a.Actor));
        // «به ناظر و مدیر پروژه هشدار داده شود»: whoever has the step, and somebody else
        var whole = nobody || told.Count == 0 ? null : Beside(told[0], _who.All(c, labelled: true));
        List<PlanActor> all = whole is null ? [] : [Alone(whole), .. whole.Or ?? []];
        // (the step they have is still to be done where they are told of nothing else)
        var theirs = all.Count == 0 ? null : Passages.LastOrDefault(p => p.Person && p.Who.Any(w => all.Any(a => SameWho(w.Actor, a))));
        if (theirs is not null && !(theirs == last || before is not null || past is not null)) theirs = null;
        all.RemoveAll(a => theirs is not null && theirs.Who.Any(w => SameWho(w.Actor, a)));
        if (before is null && past is null && !(words.Any(Reminds.Contains) && (last is { Person: true } && (nobody || theirs == last) || nobody && EachOne(c)))) return null;
        // («قرارداد و تاریخ انقضا را ثبت می‌کند. یک ماه قبل از تاریخ انقضا به او یادآوری شود»: once that is done, they are told later on)
        if (since is { } then && PlanMoment.Of(Moments.Of(then.Iso)) is { } day && last is not null && last.Labels.Any(l => Pipeline.PlanParser.SameLabel(l.Label, day.Label))) return null;
        var p = New(Act.Escalate, c);
        p.Everywhere = EachOne(c) || nobody && DeadlineBefore(c.At[0]) is { Scope: SaidDuration.Each };
        p.Of = theirs;
        p.Toward = all.Count == 0 ? null : Alone(all[0], all.Count > 1 ? all[1..] : null);
        p.TheirBoss = told.Count == 0 ? !nobody : p.Toward is { Or: null } && TheirBoss(told[0]);
        p.Both = theirs is not null && p.Toward is not null;
        p.Channel = p.Toward is null && !p.TheirBoss ? "remind" : "notify";
        if (before is { } near)
        {
            // (with no length of time said the engine's own warning is what is asked for)
            if (near.Iso is null && p is { Toward: null, TheirBoss: false }) { Remarks.Add("شرح می‌گوید پیش از پایان مهلت یادآوری شود و نمی‌گوید چه مدت پیش از آن؛ سامانه وقتی چهارپنجم مهلت گذشت خودش به انجام‌دهنده یادآوری می‌کند."); Left(c); p.Channel = null; return p; }
            if (near.Iso is null) Remarks.Add($"شرح نمی‌گوید چه مدت پیش از پایان مهلت به «{p.Toward?.Text ?? "مدیر انجام‌دهنده"}» خبر داده شود؛ یک روز پیش از آن گذاشته شد.");
            (p.Before, p.Pause) = (true, near.Iso ?? "P1D");
            return p;
        }
        if (past is { } later) { (p.Pause, p.FromStart) = (later.Iso, false); return p; }
        p.Every = often?.Iso;
        if (often is { } any && Constantly.Contains(W(any.From))) Remarks.Add("شرح نمی‌گوید هر چند وقت یک بار یادآوری شود؛ روزی یک بار گذاشته شد.");
        (p.Pause, p.FromStart) = (since?.Iso, since is not null);
        // «اگر تا ۳ روز تأیید نکرد هر روز به او یادآوری شود»
        if (c.Under is { } waited && Late(waited)) (p.Pause, p.FromStart) = (Text.Durations.FirstOrDefault(d => waited.At.Contains(d.From))?.Iso, !waited.At.Any(i => Text.Starts(i, Passed) > 0));
        return p;
    }

    /// <summary>
    /// When what comes of a late step comes: so long since the step was given («اگر تا ۴ روز تأیید نکرد»), or since its deadline («اگر یک روز از مهلت گذشت»); said after another, from that one on
    /// («اگر باز هم تا ۲ روز دیگر تأیید نکرد»).
    /// </summary>
    private void Timing(Passage p, Clause c)
    {
        var at = c.At.Concat(c.Under?.At ?? []).ToList();
        if (Text.Durations.FirstOrDefault(d => at.Contains(d.From)) is not { } time) return;
        (p.Pause, p.FromStart) = (time.Iso, !at.Any(i => Text.Starts(i, Passed) > 0));
        // («ظرف سه روز تأیید کند. اگر دو روز دیگر هم تأیید نکرد …»: two days past the deadline)
        if (p.FromStart && W(time.To + 1) is "دیگر" or "دیگه" && Passages.LastOrDefault() is { Person: true } && DeadlineBefore(at.Min()) is { Scope: SaidDuration.Step }) { p.FromStart = false; return; }
        if (!p.FromStart || Passages.LastOrDefault() is not { Act: Act.Escalate, Clauses.Count: > 0 } was || c.Sentence - was.Clauses[^1].Sentence is < 0 or > 1) return;
        if (W(time.To + 1) is "دیگر" or "دیگه" || at.Any(i => W(i) == "باز" && W(i + 1) == "هم")) (p.Pause, p.FromStart) = (was.Before ? time.Iso : Longer(was.Pause, time.Iso), was.FromStart);
        // «اگر یک روز از مهلت گذشت … و اگر سه روز گذشت …»
        else if (!was.FromStart && was.Pause is not null && c.Under is { } passed && W(passed.At[^1]) is "گذشت" or "بگذرد" or "گذشته" or "بگذره" or "شد") p.FromStart = false;
    }

    private static readonly HashSet<string> ItsOwn = Lexicon.Set("مربوط مربوطه ذیربط ذی‌ربط مسئول");
    private static readonly HashSet<string> Any0 = Lexicon.Set("واحد اداره بخش دایره قسمت کارشناس کارمند همکار فرد شخص مسئول متصدی مدیر");

    /// <summary>«به واحد مربوط یادآوری شود»، «به کارشناس مربوطه»: whoever has the step — unless the case has a unit of that name, chosen or entered in it.</summary>
    private bool Concerned(PlanActor a) => ComposerText.Words(a.Text).Select(Lexicon.Read).ToArray() is [var head, var which] && Any0.Contains(head) && ItsOwn.Contains(which) && a.Kind is not ActorKinds.UnitManager and not ActorKinds.InitiatorManager
        && !Passages.Any(p => p.Labels.Any(l => ComposerText.ContainsWords(l.Label, a.Text)) || p.Person && p.Who.Any(w => SameWho(w.Actor, a)));

    /// <summary>«۱۰ روز کاری صبر می‌کنیم»: a wait in working time.</summary>
    public bool InWorkingTime(Passage p) => p.Pause is not null && Text.Durations.Any(d => ProcessText.SameTime(d.Iso, p.Pause) && p.Clauses.Any(c => c.At.Contains(d.From)) && InWorkingTime(d));
    public bool InWorkingTime(string wait) => Text.Durations.Any(d => d.Kind == SaidDuration.Wait && ProcessText.SameTime(d.Iso, wait) && InWorkingTime(d));
    private bool InWorkingTime(SaidDuration d) => W(d.To) is "کاری" or "اداری" || W(d.To + 1) is "کاری" or "اداری";

    /// <summary>The deadline that was said last before a word, in its sentence or the one before.</summary>
    private SaidDuration? DeadlineBefore(int at) =>
        Text.Durations.LastOrDefault(d => d.To < at && d.Kind == SaidDuration.Deadline && Text.SentenceOf(at) - Text.SentenceOf(d.From) <= 1);

    /// <summary>Said of every step: «در هر مرحله اگر مهلت گذشت …»، «هر مرحله دو روز مهلت دارد و اگر دیر شد …»، «هر کدام ۲ روز وقت دارند. اگر در این مدت …».</summary>
    private bool EachOne(Clause c)
    {
        var at = c.At.Concat(c.Under?.At ?? []).ToList();
        if (at.Any(i => W(i) is "هر" or "همه" or "تمام" or "تمامی" or "کلیه" or "کدام" or "هرکدام" or "هریک" && W(i + 1) is "مرحله" or "مراحل" or "گام" or "گامها" or "کارها" or "یک" or "از" && (W(i + 1) is not ("یک" or "از") || Enumerable.Range(i + 2, 4).Any(k => W(k) is "مراحل" or "مرحله")))) return true;
        // (the deadline it speaks of is every step's, and it names none of them)
        return c.Under is not null && DeadlineBefore(c.Under.At[0]) is { Scope: SaidDuration.Each } && Text.Durations.All(d => !c.Under.At.Contains(d.From)) && _who.All(c.Under, labelled: true).Count == 0;
    }

    private static PlanActor Alone(PlanActor a, List<PlanActor>? or = null) => new() { Text = a.Text, Kind = a.Kind, Name = a.Name, Unit = a.Unit, Levels = a.Levels, Of = a.Of, Pick = a.Pick, Step = a.Step, After = a.After, Or = or };

    private static readonly HashSet<string> Above = Lexicon.Set("مافوق مافوقش مافوقشان بالادست بالادستی بالادستش بالاترش بالاترشان");

    /// <summary>«به مدیرش»، «به مدیر مستقیم او»، «به مدیر همان شخص»، «به مدیر بالاتر»: the manager of whoever is late, and not of whoever asked.</summary>
    private bool TheirBoss(SaidActor to)
    {
        var words = ComposerText.Words(to.Actor.Text);
        if (to.Actor.Kind == ActorKinds.ManagerChain || words.Any(Above.Contains) || Above.Contains(W(to.To + 1))) return true;
        static bool Theirs(string w) => w is "خودش" or "خود" or "خودشان" or "او" or "وی" or "ایشان" or "همان" or "همین" or "ان" or "مربوطه" or "مربوط" or "انجامدهنده" or "هر" or "انها";
        var said = words.Any(Theirs) || Theirs(W(to.To)) || Theirs(W(to.To + 1));
        // («مدیر آن واحد» of a unit the case chooses is that unit's)
        if (to.Actor.Kind == ActorKinds.UnitManager) return to.Actor.Unit is null && said && !Passages.Any(p => p.Who.Any(w => w.Actor is { Kind: ActorKinds.Unit } u && (u.Of is not null || Lexicon.WhichUnit.Contains(ComposerText.Words(u.Name ?? u.Text).LastOrDefault() ?? ""))));
        if (to.Actor.Kind != ActorKinds.InitiatorManager) return false;
        // («مدیر مستقیم» with nothing beside it is, as everywhere, whose request it is; «مدیر» who has a step of his own is that one)
        return said || Text.Tokens[to.To].Owned || W(to.To).EndsWith('ش') || !words.Contains("مستقیم") && !Passages.Any(p => p.Who.Any(w => w.Actor.Kind == ActorKinds.InitiatorManager));
    }

    /// <summary>A clause that tells (or hands the work to) the manager of whoever is late, whom no plan names.</summary>
    public bool OfWhoeverIsLate(Clause c) => Passages.Any(p => p is { Act: Act.Escalate, TheirBoss: true } && p.Clauses.Any(x => x.Index == c.Index));

    /// <summary>
    /// «اگر در این مدت نظر نداد یادآوری شود و بعد از ۲ روز دیگر به معاون حقوقی ارجاع شود»، «بعد از ۲ روز یادآوری شود و بعد از ۴ روز به مدیر … ارجاع شود»: after a message about a step that waits,
    /// so long later it is handed over or somebody else is told.
    /// </summary>
    private Passage? NextLevel(Clause c, List<string> words)
    {
        if (Passages.LastOrDefault() is not { Act: Act.Escalate, Channel: "remind" or "notify", Clauses.Count: > 0 } was || c.IsCondition || c.Under is not null && c.Under != was.When || c.Sentence - was.Clauses[^1].Sentence is < 0 or > 1) return null;
        if (!words.Any(w => w is "ارجاع" or "واگذار" or "محول" or "سپرده" or "گزارش" || Lexicon.Inform.Contains(w) || Reminds.Contains(w))) return null;
        // («۲ روز دیگر»: from the message on)
        var more = Text.Durations.FirstOrDefault(d => c.At.Contains(d.From) && W(d.To + 1) is "دیگر" or "دیگه" or "بعدش" or "بعدتر");
        if ((more?.Iso ?? SinceGiven(c.At)?.Iso) is not { } iso || Remind(c) is not { Toward: not null } p) return null;
        p.When = was.When;
        // («اگر ننوشت دو روز یک بار یادآوری شود و بعد از ۱۵ روز به معاون گزارش شود»: since the deadline)
        (p.Pause, p.FromStart) = more is not null ? (was.Before ? iso : Longer(was.Pause, iso), was.FromStart) : (iso, was.FromStart || was.When is null || was.Pause is null && was.Every is not null && !was.When.At.Any(i => Text.Starts(i, Passed) > 0));
        return p;
    }

    /// <summary>One length of time after another.</summary>
    private static string Longer(string? a, string b) =>
        a is not null && Bpm.Calendar.IsoDuration.TryParse(a, out var x) && Bpm.Calendar.IsoDuration.TryParse(b, out var y)
            ? new Bpm.Calendar.IsoDuration(x.Years + y.Years, x.Months + y.Months, x.Weeks + y.Weeks, x.Days + y.Days, x.Hours + y.Hours, x.Minutes + y.Minutes, x.Seconds + y.Seconds).ToString() : b;
}
