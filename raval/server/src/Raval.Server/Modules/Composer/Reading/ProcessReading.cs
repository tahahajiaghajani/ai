using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>What a passage of the description says happens.</summary>
internal enum Act
{
    /// <summary>The case's first information is entered: the start, not a step.</summary>
    Start,
    Work,
    Approve,
    Notify,
    Wait,
    /// <summary>The system does it (a record, a decision table, an inquiry): nobody is named.</summary>
    System,
    /// <summary>What a rejection leads to («در صورت رد … به متقاضی برمی‌گردد»).</summary>
    Reject,
    /// <summary>What happens when a deadline passes.</summary>
    Escalate,
    /// <summary>The case ends when its condition holds («اگر مردود بود، پرونده پایان می‌یابد»).</summary>
    End,
    /// <summary>When a step named elsewhere is not needed («مبالغ کمتر از … نیازی به تأیید رئیس شعبه ندارد»).</summary>
    Exempt,
}

/// <summary>Someone the text names, where, and in what part: the one who does it, or the one it goes to.</summary>
/// <param name="Guess">The directory holds no such name: read by the word for a job or an office it begins with.</param>
internal sealed record SaidActor(PlanActor Actor, int From, int To, string Part, bool Guess = false)
{
    public const string Subject = "subject", By = "by", Toward = "to", Among = "among", Of = "of", Aside = "aside", With = "with";
}

/// <summary>Where a clause places itself: before or after something else that happens (<see cref="Event"/>: its words, and
/// <see cref="Who"/> when it is somebody's), maybe only when that approval was given (<see cref="Needed"/>), maybe some time after it
/// (<see cref="Pause"/>).</summary>
internal sealed record Aside(bool Before, int From, int To, IReadOnlyList<int> Event, SaidActor? Who, bool Needed, string? Pause);

/// <summary>A piece of information the text says someone enters.</summary>
/// <param name="Was">What the description called it, when a later instruction gave it another name.</param>
/// <param name="Unit">What it is counted in, when the text says («میزان اضافه‌کار (به ساعت)»، «سهم از درآمد به درصد»).</param>
/// <param name="Person">Somebody is chosen there who does a later step («کارمند» of a case their manager starts).</param>
/// <param name="Min">The least the text allows («نمره (۱ تا ۵)»); an amount of money in rials.</param>
/// <param name="Max">The most the text allows («مبلغ (حداکثر ۵۰۰ میلیون ریال)»).</param>
/// <param name="Kind">How it is entered, when the text says («(کشویی: …)»، «از نوع عدد»: <see cref="FieldRule"/>).</param>
/// <param name="Must">The text says it must be filled.</param>
/// <param name="Least">The fewest letters or digits, and <paramref name="Most"/> the most.</param>
/// <param name="Given">What stands there at first.</param>
/// <param name="Formula">Nobody enters it: it is worked out so (<see cref="WorkedOut"/>).</param>
/// <param name="Check">How it must stand to other information («&lt;= [تعداد درخواستی]»).</param>
/// <param name="Columns">It is a table: what each of its rows holds («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»).</param>
/// <param name="When">It is asked only when this holds of other information («[نوع مرخصی] = استعلاجی»).</param>
internal sealed record SaidLabel(string Label, IReadOnlyList<string> Options, string? List, bool Optional, int From, int To, bool YesNo = false, string? Unit = null, string? Was = null, bool Person = false, decimal? Min = null, decimal? Max = null, bool Paper = false,
    string? Kind = null, bool Must = false, int? Least = null, int? Most = null, string? Given = null, string? Formula = null, string? Check = null, IReadOnlyList<SaidLabel>? Columns = null, string? When = null);

/// <summary>What the text says about one thing that happens: the clauses about it, who, when, and what is entered.</summary>
internal sealed class Passage
{
    public int Index { get; set; }
    public Act Act { get; set; }
    /// <summary>The title of its stage («مرحله ۲: تأیید درخواست»), when it has one.</summary>
    public string? Title { get; set; }
    public List<Clause> Clauses { get; } = [];
    /// <summary>The condition it stands under.</summary>
    public Clause? When { get; set; }
    /// <summary>It happens when the conditions before it do not hold.</summary>
    public bool Otherwise { get; set; }
    /// <summary>The condition may not reach it.</summary>
    public bool Loose { get; set; }
    /// <summary>Its own words hold a comparison («برای مبالغ بالای …»).</summary>
    public bool Inline { get; set; }
    public bool Together { get; set; }
    /// <summary>Who does it, in the order said («الف و ب به ترتیب تأیید می‌کنند»).</summary>
    public List<SaidActor> Who { get; } = [];
    /// <summary>notify, escalate: whom it reaches.</summary>
    public PlanActor? Toward { get; set; }
    /// <summary>notify: sms | email | null; escalate: remind | notify | reassign.</summary>
    public string? Channel { get; set; }
    public List<SaidLabel> Labels { get; } = [];
    public string? Due { get; set; }
    /// <summary>A later instruction wants no deadline here, whatever is said for every step.</summary>
    public bool NoDue { get; set; }
    /// <summary>Deadlines said for one of those who do it («برای اداره بازرسی ۱۵ روز کاری»).</summary>
    public List<(PlanActor Who, string Iso)> Dues { get; } = [];
    /// <summary>wait: how long; escalate: how long after the deadline.</summary>
    public string? Pause { get; set; }
    /// <summary>escalate: how long since the work came («اگر تا ۲ روز تأیید نکرد»), not since its deadline passed.</summary>
    public bool FromStart { get; set; }
    /// <summary>escalate: so long before the deadline («یک روز قبل از پایان مهلت»).</summary>
    public bool Before { get; set; }
    /// <summary>escalate, a message while the step waits: whoever has it is told as well as whom it names.</summary>
    public bool Both { get; set; }
    /// <summary>escalate: whom it reaches is the manager of whoever is late («به مدیرش»، «به مدیر همان شخص»).</summary>
    public bool TheirBoss { get; set; }
    /// <summary>escalate: again each time so long has passed («هر روز»).</summary>
    public string? Every { get; set; }
    /// <summary>notify: what it says, in the text's own words.</summary>
    public string? Message { get; set; }
    /// <summary>reject: end | initiator | previous | continue.</summary>
    public string? Back { get; set; }
    /// <summary>reject, previous: the passage it goes back to, when the text names whose or which.</summary>
    public Passage? BackTo { get; set; }
    /// <summary>«در فرم جداگانه‌ای …»: a form of its own.</summary>
    public bool OwnForm { get; set; }
    /// <summary>exempt: the stage it is about («مشمول ماده ۳ نیستند»), and whether it is the other way («… مشمول ماده ۳ هستند»).</summary>
    public int? OfStage { get; set; }
    public bool Included { get; set; }
    /// <summary>exempt, reject: the passage a later instruction speaks of; reject: every approval («در صورت رد، به متقاضی برگردد»).</summary>
    public Passage? Of { get; set; }
    public bool Everywhere { get; set; }
    /// <summary>reject: only of the last so many approvals («در هر سه حالت»).</summary>
    public int? Since { get; set; }
    /// <summary>What it is said to come before or after.</summary>
    public List<Aside> Asides { get; } = [];

    /// <summary>Somebody does it, the text does not know who («یکی مدارک را نگاه کند»).</summary>
    public bool Nobody { get; set; }

    public bool Conditional => When is not null || Otherwise || Inline;
    public bool Person => Act is Act.Work or Act.Approve;
    public IEnumerable<int> Words => Clauses.SelectMany(c => c.At);
}

/// <summary>
/// The description read as a process (docs/spec/COMPOSER.md §2.1): its passages in order, each with who does it, under what
/// condition, by when, and what is entered — by rules over <see cref="ProcessText"/> and the names of the directory. A plan
/// is checked against it and completed from it; where the text cannot be read by rules it says less, never something else.
/// </summary>
internal sealed partial class ProcessReading
{
    public ProcessText Text { get; }
    public List<Passage> Passages { get; } = [];
    /// <summary>The description was a wish in speech, written out (<see cref="SpokenText"/>), or took something back or answered its own
    /// questions (<see cref="PlainText"/>): how it was understood is to be looked at.</summary>
    public bool Told { get; }
    /// <summary>The description was a list of works without verbs (<see cref="StagesText"/>): every line of it is a stage, whoever does it.</summary>
    public bool Stages { get; }
    /// <summary>What such a list calls a stage nobody is named for, by the sentence it was written out in («کارت صادر می‌شود»: «صدور کارت»), and both as they are quoted.</summary>
    private readonly Dictionary<string, string> _listed = new(StringComparer.Ordinal);
    private readonly List<(string Said, string Own)> _quoted = [];

    /// <summary>What the person's list calls what a clause says; null for a clause that was not written out of one.</summary>
    public string? AsWritten(Clause c) => _listed.Count == 0 || c.At.Count == 0 ? null : _listed.GetValueOrDefault(ComposerText.Norm(Text.Raw([.. c.At.Where(i => !Text.Tokens[i].InParens)])));

    /// <summary>What the person wrote, in words made of the text that was read: its times (<see cref="Moments"/>) and the stages of its list.</summary>
    public string AsWritten(string text)
    {
        text = Moments.Words(text);
        if (_listed.Count == 0) return text;
        if (_listed.TryGetValue(ComposerText.Norm(text), out var own)) return own;
        foreach (var (said, whole) in _quoted) text = text.Replace(said, whole, StringComparison.Ordinal);
        return text;
    }

    /// <summary>What the plain ways (<see cref="WaysText"/>) could not hold, for the person.</summary>
    public List<string> Remarks { get; } = [];
    /// <summary>Sentences the rewrites left as they stand because they may be meant in more than one way (<see cref="Bands"/>): the reading is not sure.</summary>
    public List<string> Unsure { get; } = [];
    /// <summary>A deadline said for every step.</summary>
    public string? EachDue { get; private set; }
    /// <summary>A deadline said for the whole case.</summary>
    public string? CaseDue { get; private set; }

    /// <summary>The times that are a day the case knows, and what the person wrote for them.</summary>
    public Moments Moments { get; } = new();

    private readonly ActorReader _who;
    private Passage? _stageMain;
    private bool _listing;

    /// <param name="names">Names of the directory the person may see: role, group, unit, skill, and people the text names in full.</param>
    /// <param name="proposed">What was proposed for the start of a description that says nothing of it: later instructions speak of it too.</param>
    public ProcessReading(string description, IReadOnlyList<string>? instructions, IEnumerable<(string Kind, string Name)> names, IReadOnlyList<SaidLabel>? proposed = null)
    {
        // (made ready once: every pass and every item of a list looks its words up in it)
        var known = new DirectoryNames(names);
        var bands = new Bands();
        var whole = PlainText.Fold(description);
        // (each step in turn; one that runs out of time is not taken and the text stays as it was: ReadingTime)
        var text = Step("Letters", description, PlainText.Letters);
        text = Step("Memo", text, MemoText.Rewrite);
        text = Step("Talk", text, t => TalkText.Rewrite(t, Remarks));
        text = Step("Today", text, t => TodayText.Rewrite(t, known, Remarks));
        text = Step("Asked", text, t => AskedText.Rewrite(t, whole, Remarks));
        text = Step("If", text, t => IfText.Rewrite(t, known, Remarks));
        text = Step("Cases", text, t => CasesText.Rewrite(t, known));
        text = Step("Between", text, Bands.Between);
        text = Step("Bands", text, bands.Take);
        text = Step("Time", text, t => TimeText.Rewrite(t, Remarks));
        text = Step("Start", text, StartText.Rewrite);
        text = Step("Kinds", text, t => KindsText.Rewrite(t, Remarks, bands.Kinds, bands.Held, Unsure));
        Unsure.AddRange(bands.Unsure);
        List<WorkedOut.Said> worked = [];
        description = Step("Worked", text, t => { (var rest, worked) = WorkedOut.Take(t); return rest; });
        instructions = instructions?.Select(x => Step("Instructions", x, i => { var (rest, more) = WorkedOut.Take(TimeText.Rewrite(Bands.Between(IfText.Rewrite(PlainText.Letters(i), known, Remarks)), Remarks)); worked.AddRange(more); return rest; })).ToList();
        // («تا تاریخ بازگشت»: read as a length of time, and the day itself in the plan)
        var entered0 = description;
        description = Step("Moments", description, t => Moments.Take(t));
        instructions = instructions?.Select(x => Step("Moments", x, i => Moments.Take(i, of: entered0))).ToList();
        description = Step("Whose", description, t => WhoseText.Rewrite(t, known));
        var each = false;
        description = Step("Forms", description, t => WhoseText.Marks(FormsText.Rewrite(t, known, Remarks, out each) ?? t));
        EachForm = each;
        var listed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Try("Stages", () => StagesText.Rewrite(description, known, Remarks, listed)) is { } stages) (description, Stages) = (stages, true);
        // (a list read only in part, out of time, names nothing)
        else if (Lost.Contains("Stages")) listed.Clear();
        foreach (var (written, own) in listed) if (_listed.TryAdd(ComposerText.Norm(written), own)) _quoted.Add(($"«{Raval.Core.Persian.PersianText.Clean(written)}»", $"«{own}»"));
        description = Step("Titled", description, t => PlainText.Titled(t, known));
        description = Step("YesNo", description, t => PlainText.OneUnit(PlainText.YesNo(t)));
        (string Text, bool Guessed)? plain = null;
        Step("Plain", () => plain = PlainText.Rewrite(description));
        var said = plain?.Text ?? description;
        string? me = null;
        // (a wish in speech is written out with whoever makes it: SpokenText)
        said = Step("Writer", said, t => SpokenText.Rewrite(t, known) is null ? WriterText.Rewrite(t, known, ref me) : null);
        instructions = instructions?.Select(x => me is null ? x : Step("Writer", x, i => WriterText.Rewrite(i, known, ref me))).ToList();
        // (what becomes of each kind first: «درخواست ضروری را … بررسی می‌کند و درخواست عادی را …» is of two of them, before any other way of saying takes the first)
        said = Step("Choice", said, t => bands.Restore(ChoiceText.Rewrite(t, known, bands.Kinds) ?? t));
        said = Step("Ways", said, t => WaysText.Rewrite(t, known, Remarks));
        said = Step("Choice", said, t => bands.Restore(ChoiceText.Rewrite(t, known, bands.Kinds) ?? t));
        Step("BandsLost", () => { if (bands.Lost(said) is { } lost) Unsure.Add(lost); });
        said = Step("Ladder", said, t => LadderText.Rewrite(t, known));
        var told = Try("Spoken", () => SpokenText.Rewrite(said, known));
        Told = told is not null || plain is { Guessed: true };
        said = told ?? said;
        said = Step("Notes", said, t => NotesText.Rewrite(t, known) is { } notes ? LadderText.Rewrite(notes, known) ?? notes : null);
        var later = instructions is { Count: > 0 } ? Try("Later", () => (IReadOnlyList<string>)[.. WaysText.Later(instructions, said, known, Remarks).Select(x => LadderText.Rewrite(x, known) ?? x)]) ?? instructions : instructions;
        Text = new ProcessText(said, later);
        // (what a later instruction says again and again is read as said once: Fold)
        foreach (var c in Text.Clauses.Where(c => c.Part > 0)) Fold(c);
        _who = new ActorReader(Text, known);
        Step(nameof(HowThingsAre), HowThingsAre);
        Step(nameof(Occasion), Occasion);
        Step(nameof(Rules), Rules);
        Step(nameof(ReadStage), () => { foreach (var stage in Text.Clauses.Where(c => c.Part == 0).GroupBy(c => c.Stage)) ReadStage([.. stage]); });
        foreach (var p in Passages.Where(p => p is { Together: false, Who.Count: > 1 } && p.Clauses.Any(c => c.Together))) p.Together = true;
        Step(nameof(Pairs), Pairs);
        Step(nameof(SeenToo), SeenToo);
        Step(nameof(Both), Both);
        Step(nameof(Reasons), Reasons);
        Step(nameof(Refusals), () => Refusals());
        Step(nameof(GoesOn), GoesOn);
        Step(nameof(Handed), Handed);
        Step(nameof(MadeThen), MadeThen);
        Step(nameof(Unless), Unless);
        Step(nameof(Wanted), Wanted);
        Step(nameof(Deadlines), Deadlines);
        Step(nameof(InFull), InFull);
        Step(nameof(Whichever), Whichever);
        Step(nameof(OfOneWay), OfOneWay);
        Step(nameof(Concerned), Concerned);
        Step(nameof(First), First);
        Step(nameof(ByRules), ByRules);
        Step(nameof(FromUnit), FromUnit);
        Step(nameof(ByChoice), ByChoice);
        Step(nameof(ByUnit), ByUnit);
        Step(nameof(Higher), Higher);
        Step(nameof(SomebodyElse), SomebodyElse);
        Step(nameof(Repeated), Repeated);
        Step(nameof(InTime), InTime);
        Step(nameof(Minded), Minded);
        Step(nameof(Complete), Complete);
        Step(nameof(Mends), Mends);
        Step(nameof(Once), Once);
        Step(nameof(Order), () => Order());
        Step(nameof(AtOnce), AtOnce);
        Step(nameof(Routed), Routed);
        Step(nameof(SentTo), SentTo);
        Step(nameof(EachWrites), EachWrites);
        Step(nameof(AlsoWrites), AlsoWrites);
        Step(nameof(ToTheirUnit), ToTheirUnit);
        Step(nameof(ChosenByUse), ChosenByUse);
        if (proposed is { Count: > 0 }) Step(nameof(Propose), () => Propose(proposed));
        Step(nameof(Instruct), Instruct);
        // (what of the later instructions a reading past its limit did not come to is named as not followed: ReadingTime)
        if (Lost.Contains(nameof(Instruct))) Unreached();
        Step(nameof(Refusals), () => Refusals(later: true));
        if (instructions is { Count: > 0 }) Step(nameof(ChosenByUse), ChosenByUse);
        Step(nameof(AskedOnly), AskedOnly);
        Step(nameof(AfterRefusal), AfterRefusal);
        Step(nameof(JustOver), JustOver);
        Step(nameof(OneMore), OneMore);
        Step(nameof(EachOfThem), EachOfThem);
        Step(nameof(Worked), () => Worked(worked));
        Step(nameof(HeldToTotals), HeldToTotals);
        Step(nameof(OtherCards), OtherCards);
        Step(nameof(StartDue), StartDue);
        for (var i = 0; i < Passages.Count; i++) Passages[i].Index = i;
    }

    /// <summary>The steps of the reading that ran out of time (<see cref="ReadingTime"/>): what each would have read of the text is not read.</summary>
    public List<string> Lost { get; } = [];

    /// <summary>A step that rewrites the text: what it gives, or the text as it was when it gives nothing or runs out of time.</summary>
    private string Step(string name, string text, Func<string, string?> step) => Try(name, () => step(text)) ?? text;

    /// <summary>A step of the reading: what it gives, or nothing when it runs out of time.</summary>
    private T? Try<T>(string name, Func<T?> step) where T : class
    {
        try
        {
            ReadingTime.Entering(name);
            return step();
        }
        catch (Exception e) when (ReadingTime.Out(e))
        {
            Lose(name);
            return null;
        }
    }

    private void Step(string name, Action step)
    {
        try
        {
            ReadingTime.Entering(name);
            step();
        }
        catch (Exception e) when (ReadingTime.Out(e))
        {
            Lose(name);
        }
    }

    private void Lose(string name)
    {
        if (!Lost.Contains(name)) Lost.Add(name);
        ReadingTime.Lose(name);
    }

    /// <summary>The reading is within its limit; past it, the step named is not taken any further (what it has not read yet is not read).</summary>
    private bool Timely(string name)
    {
        if (!ReadingTime.Over) return true;
        Lose(name);
        return false;
    }

    /// <summary>«کارمند گزارش مأموریت را حداکثر تا ۵ روز ثبت می‌کند»: no case is there yet to be late; the person is told.</summary>
    private void StartDue()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start) is not { Due: { } due } starts) return;
        starts.Due = null;
        // («… را ثبت می‌کند، حداکثر تا ۳ روز»)
        bool Its(SaidDuration d) => starts.Clauses.Any(c => c.At.Contains(d.From) || c.Sentence == Text.SentenceOf(d.From) && !Text.ClauseAt(d.From).HasVerb);
        var said = Text.Durations.Where(d => ProcessText.SameTime(d.Iso, due) && Text.PartOf(d.From) == 0).OrderBy(d => Its(d) ? 0 : 1).FirstOrDefault();
        // («تأیید با اوست و مهلتش دو روز است»: said of something else, and nobody knows of what)
        if (said is not null && !Its(said) && Text.ClauseAt(said.From) is var of && !Words(of.At).Any(w => Lexicon.Enter.Contains(w) || w is "درخواست" or "تقاضا" or "ارسال" or "تحویل" or "ارایه")) { Unplaced.Add(Text.Raw(of.At)); return; }
        Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw(said is null ? starts.Clauses[0].At : Text.ClauseAt(said.From).At), 100)}»؛ پرونده با همین ثبت شروع می‌شود، پس برای آن مهلتی گذاشته نشد. اگر دیر ثبت شدنش مهم است، تاریخ آن را هم در فرم بخواهید.");
    }

    /// <summary>The kind of a card's number that no bank gave: digits with no check of their own.</summary>
    internal const string OtherCard = "otherCard";
    private static readonly HashSet<string> Passes = Lexicon.Set("تردد پرسنلی شناسایی ورود خروج دسترسی پارکینگ عضویت سوخت گارانتی ضمانت مهمان میهمان حضور غذا تغذیه تخفیف ویزیت مترو کتابخانه بازدید");
    private static readonly HashSet<string> Identity = Lexicon.Set("ملی هوشمند خودرو بیمه دانشجویی معافیت پایان ماشین");

    /// <summary>«حراست کارت تردد صادر می‌کند و شماره کارت را ثبت می‌کند»: the number of that card, which is no bank's.</summary>
    private void OtherCards()
    {
        List<string> Of(IEnumerable<int> at) => [.. at.Where(i => i + 1 < Text.Tokens.Count && W(i) is "کارت" or "کارتها" or "کارتهای").Select(i => W(i) == "کارت" && W(i + 1) is "ها" or "های" && i + 2 < Text.Tokens.Count ? W(i + 2) : W(i + 1))];
        bool Bank(string w) => w is "بانک" or "بانکی" or "اعتباری" or "خودپرداز" or "هدیه" or "عابر" or "نقدی" or "شتاب" or "خرید" or "بدهی";
        List<string>? all = null;
        foreach (var p in Passages)
            for (var k = 0; k < p.Labels.Count; k++)
            {
                if (p.Labels[k] is not { Kind: null, Options.Count: 0, YesNo: false, Person: false, Paper: false, List: null } l || LabelTypes.Of(l.Label) != "card") continue;
                var its = ComposerText.Words(l.Label).Select(Lexicon.Read).SkipWhile(w => w != "کارت").Skip(1).ToList();
                var said = its.Count > 0 ? its : Of(p.Words) is { Count: > 0 } here && here.Any(w => Passes.Contains(w) || Bank(w)) ? here : all ??= Of(Enumerable.Range(0, Text.Tokens.Count));
                if (said.Any(w => Passes.Contains(w) || its.Count > 0 && Identity.Contains(w)) && !said.Any(Bank)) p.Labels[k] = l with { Kind = OtherCard };
            }
    }

    /// <summary>«زیاد به رئیس شعبه می‌رود و بقیه را معاون شعبه بررسی می‌کند. هر کدام که بررسی کرد نتیجه را می‌نویسد»: whichever way it went, it is written down.</summary>
    private void Whichever()
    {
        foreach (var p in Passages.Where(p => p.Person).ToList())
            foreach (var c in p.Clauses.Where(c => c.HasVerb && Words(c.At).SkipWhile(w => w is "و" or "سپس" or "بعد").ToList() is ["هر", "کدام" or "یک" or "کس" or "کسی" or "کی", ..] or ["هرکدام" or "هریک" or "هرکس" or "هرکی", ..]).ToList())
            {
                // «هر کدام باید ظرف ۴ ساعت مشکل را برطرف کنند و شرح اقدام را ثبت کنند»: all of its sentence, for each way the case may go
                var theirs = p.Clauses.Where(x => x.Sentence == c.Sentence && x.Index >= c.Index).ToList();
                var written = p.Labels.Where(l => theirs.Any(x => x.At.Contains(l.From))).ToList();
                var due = theirs.Any(x => x.At.Any(i => Text.Durations.Any(d => d.From == i && d.Kind == SaidDuration.Deadline))) ? p.Due : null;
                for (var k = Passages.IndexOf(p) - 1; k >= 0 && Passages[k] is { Person: true } other && Passages[k + 1].Clauses[0].Sentence - other.Clauses[0].Sentence <= 1
                    && (other.Conditional || p.Conditional && p.Clauses[0].Sentence - other.Clauses[0].Sentence <= 1); k--)
                {
                    other.Labels.AddRange(written.Where(l => !other.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                    if (!other.Conditional || !p.Conditional || other.Clauses.Any(x => x.Sentence == c.Sentence)) continue;
                    other.Due ??= due;
                    other.Clauses.AddRange(theirs.Where(x => !other.Clauses.Contains(x)));
                }
            }
    }

    /// <summary>«اگر قطعه خراب باشد شرکت پیمانکار می‌آید. … پیمانکار نام قطعه و هزینه‌اش را هم بنویسد»: more of what that one writes there, and no step for every case.</summary>
    private void OfOneWay()
    {
        for (var i = 2; i < Passages.Count; i++)
        {
            if (Passages[i] is not { Act: Act.Work, Conditional: false, Together: false, Who: [{ Actor: var who }], Labels.Count: > 0, Clauses: [{ HasVerb: true } c] } p || !c.At.Any(k => W(k) is "هم" or "نیز")
                || !(VerbNoun(c) is { } noun && Lexicon.Enter.Contains(noun) || W(c.At[^1]) is "بنویسد" or "بنویسه" or "نویسد" or "مینویسد" or "مینویسه" or "بنویسند" or "بنویسن")) continue;
            var ways = new List<Passage>();
            for (var k = i - 1; k >= 0 && Passages[k].Conditional; k--) if (Passages[k].Person) ways.Add(Passages[k]);
            var theirs = ways.Where(w => w.Who.Any(x => SameWho(x.Actor, who))).ToList();
            if (ways.Count < 2 || theirs.Count is 0 || theirs.Count == ways.Count) continue;
            foreach (var way in theirs)
            {
                way.Labels.AddRange(p.Labels.Where(l => !way.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                way.Due = p.Due ?? way.Due;
                way.Clauses.Add(c);
            }
            Passages.RemoveAt(i--);
        }
    }

    /// <summary>
    /// «اگر کمبود پول بود به واحد خزانه ارجاع شود و در بقیه موارد به پشتیبانی. واحد مربوطه باید ظرف ۳ ساعت مشکل را حل کند و اقدامات را بنویسد»: what the one it was sent to does,
    /// told once for all the ways it may have gone.
    /// </summary>
    private void Concerned()
    {
        foreach (var p in Passages.Where(p => p is { Person: true, Conditional: false, Who.Count: 1, Clauses.Count: > 0 }).ToList())
        {
            var i = Passages.IndexOf(p);
            if (p.Clauses[0].At.SkipWhile(x => Text.Starts(x, Lexicon.Leads) > 0).Take(2).Select(W).ToList() is not (["واحد" or "اداره" or "بخش" or "گروه" or "تیم" or "کارشناس" or "مسوول", "مربوطه" or "مربوط" or "ذیربط"] or ["ان" or "این" or "همان", "واحد" or "اداره" or "بخش" or "گروه" or "تیم"]
                // («تیکت‌های شبکه به گروه شبکه … . هر گروه ظرف یک روز پاسخ می‌دهد»)
                or ["هر", "واحد" or "اداره" or "بخش" or "گروه" or "تیم"])) continue;
            var ways = new List<Passage>();
            for (var k = i - 1; k >= 0 && Passages[k] is { Person: true, Conditional: true, Labels.Count: 0, Who: [{ Actor.Kind: ActorKinds.Unit or ActorKinds.Group or ActorKinds.Role }] } way && (ways.LastOrDefault() ?? p).Clauses[0].Sentence - way.Clauses[^1].Sentence <= 2; k--) ways.Add(way);
            // «… اداره اعتبارات بررسی می‌کند. … اداره حقوقی بررسی می‌کند. هر واحد باید ظرف یک روز پاسخ بدهد»: by when each of them does it
            if (ways.Count > 1 && p is { Due: not null, Clauses: [{ } answers] } && ways.All(w => w.Clauses.Any(x => x.HasVerb && !x.At.Any(j => Lexicon.Route.Contains(W(j)) || Lexicon.Sends.Contains(W(j)))))
                && (VerbNoun(answers) is not { } gives || gives is "انجام" or "اقدام" or "رسیدگی" || Answering.Contains(gives) || ways.All(w => SameVerb(w, p))) && p.Labels.All(l => Answering.Contains(ComposerText.Norm(l.Label))))
            {
                foreach (var way in ways) way.Due ??= p.Due;
                Left(answers);
                Passages.RemoveAt(i);
                continue;
            }
            // (sent there and nothing else said of what they do)
            if (ways.Count < 2 || ways.Any(w => !w.Clauses.Any(x => x.At.Any(j => Lexicon.Route.Contains(W(j)) || Lexicon.Sends.Contains(W(j)) || W(j) is "رود" or "میرود" or "برود" or "بره" or "میره")) && w.Clauses.Any(x => x.HasVerb))) continue;
            // («مدیر اداری ارجاع می‌دهد. … مدیرعامل می‌بیند و ارجاع می‌دهد. بعد واحد مربوط اقدام می‌کند»: whom they send it to, none of them)
            if (ways.Any(w => w.Who[0].Part == SaidActor.Subject && w.Clauses.Any(x => x.HasVerb && x.At.Any(j => Lexicon.Route.Contains(W(j)) || Lexicon.Sends.Contains(W(j)))))) continue;
            foreach (var way in ways)
            {
                way.Labels.AddRange(p.Labels);
                way.Due ??= p.Due;
                way.Clauses.AddRange(p.Clauses);
                if (p.Act == Act.Approve) way.Act = Act.Approve;
            }
            Passages.RemoveAt(i);
        }
    }

    private static readonly HashSet<string> Finishes = Lexicon.Set("پرداخت واریز خرید صدور تحویل انتقال حواله اجرا نصب");

    /// <summary>
    /// «… ۲- تأیید رئیس شعبه ۳- پرداخت توسط اداره مالی. اگر مبلغ وام بیشتر از ۵۰ میلیون تومان بود مدیر امور شعب هم تأیید می‌کند»: one more approval in some cases, told last of all, is given with
    /// the approvals before it, not once what it is of was paid or handed over; a note says so. What says when itself («بعد از پرداخت»، «سپس») stays where it is.
    /// </summary>
    private void OneMore()
    {
        for (var i = 2; i < Passages.Count; i++)
        {
            if (Passages[i] is not { Act: Act.Approve, When: { } only, Otherwise: false, Asides.Count: 0, Who.Count: > 0, Clauses: [{ Part: 0, HasVerb: true } said, ..] } more || !said.At.Any(k => W(k) is "هم" or "نیز")
                || Refused(only) || Approved(only)) continue;
            // («بعد از آن اگر تعداد روز بیشتر از ۳۰ بود …»)
            var opens = Math.Min(said.At[0], only.At[0]);
            while (opens > 0 && Text.SentenceOf(opens - 1) == Text.SentenceOf(opens)) opens--;
            if (Text.Starts(opens, Lexicon.Leads) > 0) continue;
            var given = Passages.FindLastIndex(i - 1, q => q.Act == Act.Approve && !q.Conditional);
            if (given < 0 || given == i - 1) continue;
            var done = Passages.GetRange(given + 1, i - given - 1);
            if (done.Any(q => q.Act is not (Act.Work or Act.Notify) || q.Conditional) || done.Find(q => q.Act == Act.Work && q.Clauses.Any(c => Finishes.Contains(VerbNoun(c) ?? ""))) is not { } finish) continue;
            // (what it is asked by is entered by then)
            if (Compared(only, [.. Passages.Take(given + 1).SelectMany(q => q.Labels)]) is null) continue;
            Passages.RemoveAt(i);
            Passages.Insert(given + 1, more);
            Remarks.Add($"شرح تأیید «{Core.Persian.PersianText.Clean(more.Who[0].Actor.Text)}» را بعد از «{Pipeline.PlanParser.Short(Text.Raw(finish.Clauses[0].At), 60)}» می‌گوید؛ با تأییدهای پیش از آن گذاشته شد تا پیش از انجام کار گرفته شود. اگر باید بعد از آن باشد، بگویید.");
        }
    }

    /// <summary>«زیاد آمده باشد معاون شعبه سند می‌زند و تمام. … آخرش نتیجه را به رئیس صندوق بگویید»: nothing more is done of that case, but it is told as all of them are.</summary>
    private void JustOver()
    {
        foreach (var p in Passages.Where(p => p is { Act: Act.End, When: { } on } && !SaidNo(on) && p.Clauses.Count > 0 && !Passages.Any(q => q.Act == Act.Notify && q.When == on)
            && p.Clauses.All(c => c.At.Any(i => W(i) is "تمام" or "تموم") && c.At.All(i => W(i) is "و" or "تمام" or "تموم" or "فرایند" or "کار" or "می" or "میشود" or "شود" or "میشه" or "است" or "ه"))).ToList())
            if (Passages.Skip(Passages.IndexOf(p) + 1).SkipWhile(q => q.Conditional).ToList() is { Count: > 0 } after && after.All(q => q.Act == Act.Notify)
                && after[0].Clauses is [var first, ..] && first.At.Take(3).Any(i => W(i) is "اخر" or "اخرش" or "پایان" or "نهایت" or "انتها" or "نهایتا")) Passages.Remove(p);
    }

    /// <summary>«هر رئیس شعبه باید ظرف یک هفته … اعلام کند»: one task that any of them does; that the text wants it of each is told.</summary>
    private void EachOfThem()
    {
        foreach (var w in Passages.Where(p => p.Person).SelectMany(p => p.Who))
        {
            var before = w.From > 1 && W(w.From - 1) == "ی" ? w.From - 2 : w.From - 1;
            if (before < 0 || w.Actor.Kind is not (ActorKinds.Role or ActorKinds.Group) || Text.SentenceOf(before) != Text.SentenceOf(w.From) || W(before) is not ("هر" or "همه" or "تمام" or "تمامی" or "کلیه")) continue;
            Remarks.Add($"شرح می‌گوید «{Text.Raw(before, w.To)}» این کار را بکند؛ یک کار به کارتابل همهٔ آن‌ها می‌رود و با انجام یکی از آن‌ها تمام می‌شود. برای این‌که هر یک جداگانه انجام دهد، در طراح فرایند آن مرحله را «چندنمونه‌ای» کنید.");
        }
    }

    /// <summary>Numbers nobody enters (<see cref="WorkedOut"/>): what the text says is worked out, and its totals.</summary>
    private void Worked(IReadOnlyList<WorkedOut.Said> said)
    {
        // «اگر مجموع امتیاز بالای ۷۰ باشد»: the words up to the comparison
        var compared = Text.Clauses.Where(c => c.IsCondition || c.Inline).Select(c =>
        {
            // («جمع قیمت قطعات»، «مبلغ کل»)
            var from = c.At.FindIndex(i => WorkedOut.Total(W(i)) || W(i + 1) == "کل" && WorkedOut.Total(W(i) + " کل"));
            if (from < 0) return null;
            var words = c.At.Skip(from).TakeWhile(i => !Text.Tokens[i].Number && Text.Starts(i, Lexicon.More) == 0 && Text.Starts(i, Lexicon.Less) == 0 && Text.Starts(i, Lexicon.AtLeast) == 0 && Text.Starts(i, Lexicon.AtMost) == 0 && W(i) is not ("از" or "تا" or "را" or "باشد" or "به" or "بین" or "برابر" or "حداقل" or "حداکثر")).ToList();
            return words.Count is > 1 and <= 8 || words is [var alone] && W(alone) is "میانگین" or "معدل" ? Text.Raw(words) : null;
        }).OfType<string>();
        WorkedOut.Apply(said, [.. Passages.Where(p => p.Act is Act.Start or Act.Work or Act.Approve).Select(p => p.Labels)], compared,
            (s, name, why, entered) => Remarks.Add($"شرح می‌گوید «{name}» حساب شود («{Pipeline.PlanParser.Short(s.Text, 90)}»)، ولی {why}؛ برای همین فرمولی برایش گذاشته نشد{(entered ? " و وارد می‌شود" : "")}. اگر بگویید از چه حساب می‌شود (مثلاً «تعداد × قیمت واحد»)، گذاشته می‌شود."),
            name => Remarks.Add($"شرح هم «{name}» را نام می‌برد و هم اجزای آن را؛ برای همین خودکار حساب می‌شود. اگر کسی باید آن را وارد کند، بگویید."));
    }

    /// <summary>Sentences that say how information is entered and nothing else, and what each says.</summary>
    private readonly List<(Clause Of, FieldRule.Sentence Said)> _rules = [];

    /// <summary>«همهٔ فیلدها اجباری‌اند»، «مدت نباید بیشتر از ۱۲ باشد»: nothing of them is done by anybody.</summary>
    private void Rules()
    {
        List<(int Of, string[] Words)>? labels = null;
        foreach (var c in Text.Clauses.Where(c => c is { Part: 0, IsCondition: false, IsTime: false, Headed: false, Under: null, Otherwise: false, Key: null } && c.At.Count > 1))
        {
            // («شعبه را از فهرست شعب انتخاب می‌کند»: it is entered here; a rule of it only where another sentence names it)
            var entered = c.At.Any(i => W(i) is "را" or "رو") && W(c.At[^1]) is not ("شود" or "شوند" or "میشود" or "بشود" or "شه" or "میشه" or "بشه" or "گردد" or "میگردد" or "باشد" or "باشند" or "باشه" or "است" or "هست" or "اند");
            // («کنترل می‌کند که از ۸۰ ساعت بیشتر نباشد»: what somebody looks at; «… را می‌نویسد که نباید بیشتر از ۱۲ باشد»: what was written)
            if (FieldRule.Said(Text, c.At, at => Known(at, entered ? c.Index : -1)) is { } said && !Late(said, c) && (said.All || said.Names.Count > 0 || Text.Clauses.LastOrDefault(x => x.Index < c.Index && !x.Headed) is { HasVerb: true } before && c.Sentence - before.Sentence <= 1 && LabelReader.Said(Text, before, _who.Performers(before)).Any())) { _rules.Add((c, said)); c.Headed = true; }
        }
        bool Known(IReadOnlyList<int> at, int but)
        {
            labels ??= [.. Text.Clauses.Where(c => c is { Part: 0, IsCondition: false } && c.At.Count > 1).SelectMany(c => (c.Key is not null ? LabelReader.Items(Text, c.At) : LabelReader.Said(Text, c, _who.Performers(c))).Select(l => (c.Index, ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray())))];
            return Named([.. labels.Where(l => l.Of != but).Select(l => l.Words).DistinctBy(w => string.Join(' ', w))], at) is not null;
        }
        // «شماره قرارداد را ثبت می‌کند، حداکثر تا ۲ روز»: by when, unless it is how long that was written («مدت … که حداکثر ۱۲ ماه باشد»)
        bool Late(FieldRule.Sentence said, Clause c) => said is { All: false, Names.Count: 0, Rule.Unit: { } unit } && Compile.TimeMeasure.Of(unit) is not null
            && !(Text.Clauses.LastOrDefault(x => x.Index < c.Index && !x.Headed) is { } before && LabelReader.Said(Text, before, _who.Performers(before)).LastOrDefault() is { } l
                // (a cost is counted too, but not in days: «هزینه را ثبت می‌کند، حداکثر تا ۳ روز»)
                && (l.Unit is { } its && Compile.TimeMeasure.Of(its) is not null || ComposerText.Words(l.Label).Select(Lexicon.Read).Any(w => w is "مدت" or "دوره" or "طول" or "فاصله" or "سابقه" or "عمر" or "اعتبار" or "زمان" or "مهلت" || Lexicon.Units.Contains(w))));
    }

    /// <summary>The information some words name: whole, else the only one that has them all («سامانه» of «سامانهٔ موردنظر»).</summary>
    private int? Named(IReadOnlyList<string[]> labels, IReadOnlyList<int> at)
    {
        var said = at.Select(W).Where(w => !Lexicon.Filler.Contains(w) || at.Count == 1).ToList();
        if (said.Count == 0) return null;
        bool Same(string[] label) => label.Where(w => !Lexicon.Filler.Contains(w) || label.Length == 1).ToList() is var l && l.Count == said.Count && l.Zip(said).All(x => ProcessText.SameWord(x.First, x.Second));
        for (var i = 0; i < labels.Count; i++) if (Same(labels[i])) return i;
        var having = Enumerable.Range(0, labels.Count).Where(i => said.All(w => labels[i].Any(x => ProcessText.SameWord(x, w)))).ToList();
        return having.Count == 1 ? having[0] : null;
    }

    /// <summary>What those sentences say, put on the information they name — or on what was entered last before them.</summary>
    private void ByRules()
    {
        foreach (var (of, said) in _rules)
        {
            var all = Passages.SelectMany(p => p.Labels.Select((_, i) => (In: p, At: i))).ToList();
            // («سقف مساعده ۵ میلیون تومان است»: of the amount, not of «مساعدهٔ تسویه‌نشده دارد»)
            if (said.Rule.Min is not null || said.Rule.Max is not null) all = [.. all.Where(x => x.In.Labels[x.At] is { YesNo: false, Person: false, Options.Count: 0 })];
            string? Check() => said.Rule.Against is { } held && Named([.. all.Select(x => ComposerText.Words(x.In.Labels[x.At].Label).Select(Lexicon.Read).ToArray())], held.Than) is { } other ? $"{held.Op} [{all[other].In.Labels[all[other].At].Label}]" : null;
            void Put((Passage In, int At) x) => x.In.Labels[x.At] = said.Rule.On(x.In.Labels[x.At]) is var l && Check() is { } check && !check.EndsWith($"[{l.Label}]", StringComparison.Ordinal) ? l with { Check = check } : l;
            if (said.All)
            {
                // («همهٔ فیلدها اجباری‌اند»: what is said to be left empty may be)
                foreach (var x in all.Where(x => said.Rule.Must != true || !x.In.Labels[x.At].Optional).Where(x => !said.Rest || !x.In.Labels[x.At].Must && !x.In.Labels[x.At].Optional)) Put(x);
                continue;
            }
            var words = all.Select(x => ComposerText.Words(x.In.Labels[x.At].Label).Select(Lexicon.Read).ToArray()).ToList();
            var put = new List<(Passage In, int At)>();
            foreach (var name in said.Names) if (Named(words, name) is { } i) put.Add(all[i]);
            // («… به ماه می‌نویسد که نباید بیشتر از ۱۲ باشد»، «می‌تواند چند گزینه را انتخاب کند»)
            if (said.Names.Count == 0 && all.LastOrDefault(x => x.In.Labels[x.At].To < of.At[0] && (said.Rule.Kind != "multiselect" || x.In.Labels[x.At].Options.Count > 0)) is { In: not null } last) put.Add(last);
            foreach (var x in put)
            {
                Put(x);
                // («نباید از جمع هزینه‌ها بیشتر باشد»: a total is made later)
                if (said.Rule.Against is { Than.Count: > 0 } open && x.In.Labels[x.At].Check is null) _open.Add((x.In.Labels[x.At].Label, open.Op, open.Than, Text.Raw(of.At)));
            }
        }
    }

    /// <summary>What was said to be held to information nobody enters: a total that is worked out.</summary>
    private readonly List<(string Label, string Op, IReadOnlyList<int> Than, string Said)> _open = [];

    /// <summary>Those once the totals are made; the person is told of what is still held to nothing.</summary>
    private void HeldToTotals()
    {
        foreach (var (label, op, than, said) in _open)
        {
            var all = Passages.SelectMany(p => p.Labels).DistinctBy(l => l.Label).ToList();
            // («جمع هزینه‌ها» is «جمع کل هزینه‌ها»)
            var words = than.Select(W).Where(w => w != "کل").ToList();
            var to = all.Where(l => l.Label != label && ComposerText.Words(l.Label).Select(Lexicon.Read).Where(w => w != "کل").ToList() is var its && its.Count == words.Count && its.Zip(words).All(x => ProcessText.SameWord(x.First, x.Second))).ToList();
            if (to is not [var one]) { Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(said, 90)}»، ولی «{Text.Raw([.. than])}» در فرم نیست؛ این سنجش گذاشته نشد."); continue; }
            foreach (var p in Passages)
                for (var i = 0; i < p.Labels.Count; i++)
                    if (p.Labels[i] is { Check: null } l && l.Label == label) p.Labels[i] = l with { Check = $"{op} [{one.Label}]" };
        }
    }

    /// <summary>
    /// «در شعبهٔ ما زیاد پیش می‌آید که مشتری پولی را اشتباهی واریز می‌کند. می‌خواهم کارش این‌طور پیش برود: متصدی باجه …»: how things are, before how
    /// they are wanted. Nothing of it is to be done.
    /// </summary>
    private void HowThingsAre()
    {
        var said = Text.Clauses.Where(c => c.Part == 0 && c.At.Count > 0).ToList();
        if (said.Count == 0 || Text.Structured) return;
        // the wish, and after its colon what is wanted
        var wanted = said.FirstOrDefault(c => c.Sentence > said[0].Sentence && Text.Tokens[c.At[0]].Colon && said.Where(x => x.Sentence == c.Sentence && x.Index < c.Index).SelectMany(x => x.At).Select(W).ToList() is { Count: > 1 } before
            && before.Any(w => w is "میخواهم" or "میخواهیم" or "خواهم" or "خواهیم" or "میخوام" or "میخوایم" or "خوام" or "خوایم" or "قرار" or "لازم" or "بهتر" or "دوست") && before.Any(w => w is "طور" or "طوری" or "جوری" or "جور" or "گونه" or "شکل" or "صورت" or "ترتیب" or "شرح" or "اینطور" or "اینطوری" or "اینجوری" or "اینجور" or "اینگونه" or "روال"));
        foreach (var sentence in said.GroupBy(c => c.Sentence))
        {
            var first = sentence.First();
            var words = sentence.SelectMany(c => c.At).Select(W).ToList();
            var happens = first.Sentence - said[0].Sentence <= 1 && Words(first.At) is var opens && Enumerable.Range(0, Math.Max(0, opens.Count - 1)).Any(k => opens[k] == "پیش" && (opens[k + 1] == "می" && k + 2 < opens.Count && opens[k + 2] is "اید" or "امد" or "اد" || opens[k + 1] is "میاید" or "میاد" or "امده"));
            happens |= first.Sentence == said[0].Sentence && said.Any(c => c.Sentence > first.Sentence) && (Words(first.At) is ["گاهی" or "گاه" or "اغلب", ..] or ["بعضی" or "برخی" or "خیلی" or "بیشتر", "وقتها" or "وقت" or "مواقع" or "اوقات" or "روزها", ..] or ["هر", "از", "گاهی" or "گاه" or "چند", ..]);
            happens |= first.Sentence == said[0].Sentence && words.FindIndex(w => w is "خواهد" or "خواد" or "میخواهد" or "میخواد" or "خواهند" or "میخواهند" or "میخوان" or "خوان") is > 0 and var wants && !words.Any(w => Lexicon.Enter.Contains(w) || w is "که" or "درخواست") && !words.Take(wants).Contains("را")
                && said.FirstOrDefault(c => c.Sentence > first.Sentence) is { } does && _who.Performers(does).Count > 0 && Words(does.At) is var enters && enters.Any(w => w is "را" or "رو" or "با") && does.HasVerb;
            if (!happens && !(wanted is not null && first.Sentence < wanted.Sentence)) continue;
            // («الان رئیس شعبه با دست امضا می‌کند»: the old way, whoever does it)
            if (sentence.Any(c => _who.All(c).Any(w => w.Actor.Kind is ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit ? _who.Holds(w.Actor.Name) : w.Actor.Kind != ActorKinds.Initiator)) && !words.Any(w => w is "الان" or "فعلا" or "تاکنون" or "همیشه" or "معمولا" or "گاهی" or "زیاد" or "اغلب" or "حاضر")) continue;
            foreach (var c in sentence) c.Headed = true;
        }
    }

    /// <summary>
    /// «در صورت بروز حادثه، مسئول ایمنی تاریخ و محل را ثبت می‌کند»، «اگر دستگاهی خراب شد، کارمند …»: what happens before anybody has entered anything is when a
    /// case is started, no question of it.
    /// </summary>
    private void Occasion()
    {
        var said = Text.Clauses.Where(c => c is { Part: 0, Headed: false } && c.At.Count > 0).ToList();
        if (said.Count < 2 || said[0] is not { IsCondition: true, Key: null, Negated: false, Decides: false, Inline: false } when) return;
        var words = Words(when.At);
        // (an amount, a yes or a no, or what something is, is asked: «اگر مشتری حقوقی باشد»)
        if (when.At.Any(i => Text.Tokens[i].Number || Text.Tokens[i].Quoted) || words.Any(w => Lexicon.Approve.Contains(w) || Lexicon.Refusal.Contains(w) || w is "بیشتر" or "کمتر" or "بالای" or "نوع") || SaidNo(when)
            || words[^1] is "است" or "هست" or "باشد" or "باشه" or "بود" or "نباشد" or "نبود" or "نیست" && !(words.Count > 1 && (words[^2] is "داشته" or "شده" or "آمده" or "امده" or "لازم" || Lexicon.Done.Contains(words[^2]))) && !words.Contains("نیاز")) return;
        if (said.FirstOrDefault(c => c.Sentence == when.Sentence && c.Index > when.Index && !c.IsCondition && !c.IsTime) is not { HasVerb: true, Otherwise: false } does || _who.Performers(does).Count == 0
            || !does.At.Any(i => Lexicon.Enter.Contains(W(i)) || W(i) is "اعلام" or "گزارش" or "درخواست" or "تکمیل" or "پر")) return;
        // («وگرنه …»، «اگر مشتری نخواست …»: two ways)
        if (said.FirstOrDefault(c => c.Index > does.Index) is { } next && (next.Otherwise || next.IsCondition && next.Sentence > when.Sentence && Words(next.At) is var other && words.Count(w => w.Length > 2 && !Lexicon.Finite.Contains(w) && !Lexicon.Leads.Any(l => l is [var one] && one == w) && w is not ("اگر" or "صورت" or "چنانچه" or "هرگاه") && other.Contains(w)) > 0)) return;
        (when.IsTime, when.IsCondition, when.Headed) = (true, false, true);
        foreach (var x in said.Where(x => x.Under == when)) x.Under = null;
    }

    /// <summary>«… تعداد نفرات و پذیرایی. … اگر پذیرایی خواسته شده باشد، …»: whether it is wanted is a yes or a no.</summary>
    private void Wanted()
    {
        foreach (var c in Text.Clauses.Where(c => c is { IsCondition: true, At.Count: >= 3 }))
        {
            var body = c.At.SkipWhile(i => W(i) is "اگر" or "چنانچه" or "که" or "در" or "صورتی" or "و").ToList();
            var end = body.FindIndex(i => W(i) is "خواسته" or "درخواست" or "لازم" or "نیاز" or "تقاضا" || W(i) == "مورد" && W(i + 1) == "نیاز");
            if (end is not (> 0 and <= 4) || body.Count - end > 4) continue;
            var said = ComposerText.Norm(Text.Raw([.. body.Take(end)]));
            foreach (var p in Passages.Where(p => p.Act == Act.Start || p.Person))
                for (var k = 0; k < p.Labels.Count; k++)
                    if (p.Labels[k] is { Options.Count: 0, YesNo: false, Person: false, Paper: false, List: null } l && ComposerText.Norm(l.Label) == said && LabelTypes.Of(l.Label) is null or "text") p.Labels[k] = l with { YesNo = true };
        }
    }

    /// <summary>«اگر میانگین کمتر از ۳ شد رئیس شعبه برنامه اصلاحی می‌فرستد. مدیر بازرسی برنامه را تأیید می‌کند»: what is made only then is approved only then.</summary>
    private void MadeThen()
    {
        for (var i = 1; i < Passages.Count; i++)
        {
            if (Passages[i] is not { Act: Act.Approve, When: null, Otherwise: false, Inline: false, Who.Count: 1, Clauses: [{ HasVerb: true, IsCondition: false } c, ..] } p || Passages[i - 1] is not { Person: true, When: { } on, Clauses.Count: > 0 } made || c.At.FindIndex(k => W(k) is "را" or "رو") is not (> 0 and var ra)) continue;
            var from = Math.Max(0, c.At.IndexOf(p.Who[0].To) + 1);
            if (from >= ra || ra - from > 3) continue;
            var thing = c.At.Skip(from).Take(ra - from).Where(k => W(k) is not ("این" or "ان" or "همین")).Select(W).ToList();
            if (thing.Count == 0 || thing[0] is "درخواست" or "پرونده" or "موضوع" or "نتیجه" or "نظر" or "گزارش" or "مبلغ" or "فرم" || !made.Labels.Any(l => l is { YesNo: false, Options.Count: 0 } && ComposerText.Words(l.Label).Select(Lexicon.Read).Take(thing.Count).SequenceEqual(thing))) continue;
            // (nobody spoke of it before)
            if (Enumerable.Range(0, made.Clauses[0].At[0]).Any(k => ProcessText.SameWord(W(k), thing[0]))) continue;
            (p.When, p.Otherwise) = (on, made.Otherwise);
        }
    }

    /// <summary>
    /// «کارشناس تسهیلات اطلاعات را بررسی و گواهی را صادر می‌کند. … اگر مشتری قسط معوق داشته باشد گواهی صادر نمی‌شود و …»: that is asked before it is
    /// done, of whoever looks at it: what becomes of such a case is said there, and the deed comes after it.
    /// </summary>
    private void Unless()
    {
        bool NotDone(Clause c) => c is { HasVerb: true, IsCondition: false, At.Count: > 2 } && (W(c.At[^1]) is "نمیشود" or "نمیگردد" or "نشود" or "نمیشه" or "نشه" || W(c.At[^2]) == "نمی" && W(c.At[^1]) is "شود" or "گردد" or "شه");
        foreach (var no in Passages.Where(p => p is { When: not null, Otherwise: false } && p.Clauses.Any(NotDone)).ToList())
        {
            var c = no.Clauses.First(NotDone);
            if (VerbNoun(c) is not { Length: > 2 } deed || c.At.FindIndex(i => W(i) == deed) is not (> 0 and var at0)) continue;
            var of = W(c.At[at0 - 1]);
            bool Does(Clause x) => x is { HasVerb: true, IsCondition: false } && VerbNoun(x) is { } does && Same(does, deed) && x.At.Any(i => ProcessText.SameWord(W(i), of));
            var from = Passages.IndexOf(no);
            while (from > 0 && Passages[from - 1].When == no.When) from--;
            var work = from < 1 ? -1 : Passages.FindLastIndex(from - 1, p => p is { Act: Act.Work, When: null, Otherwise: false, Person: true } && p.Clauses.Any(Does));
            if (work < 1 || Passages.Skip(work + 1).Take(from - work - 1).Any(p => p.Person)) continue;
            var block = Passages.Skip(from).TakeWhile(p => p.When == no.When).ToList();
            var done = Passages[work];
            foreach (var p in block) Passages.Remove(p);
            // («… را بررسی و گواهی را صادر می‌کند»: looked at, then done)
            var k = done.Clauses.FindIndex(Does);
            var it = done.Clauses[k];
            var looks = it.At.FindIndex(i => Lexicon.Review.Contains(W(i)));
            var and = looks < 0 ? -1 : it.At.FindIndex(looks, i => W(i) == "و");
            if (and == looks + 1 && and < it.At.FindIndex(i => W(i) == deed) || k > 0 && done.Clauses.Take(k).Any(x => x.At.Any(i => Lexicon.Review.Contains(W(i)))))
            {
                var after = Copy(done);
                after.Asides.Clear();
                after.Clauses.RemoveRange(0, k);
                done.Clauses.RemoveRange(k, done.Clauses.Count - k);
                if (and > 0)
                {
                    after.Clauses[0] = it.With([.. it.At.Skip(and + 1)]);
                    done.Clauses.Add(it.With([.. it.At.Take(and)]));
                }
                after.Labels.RemoveAll(l => !after.Clauses.Any(x => x.At.Contains(l.From)));
                done.Labels.RemoveAll(after.Labels.Contains);
                Passages.Insert(work + 1, after);
                work++;
            }
            Earlier.Add(no.When!);
            Passages.InsertRange(work, block);
        }
    }

    /// <summary>«… به یکی از کارشناسان بازرسی ارجاع می‌دهد. کارشناس … تحقیق می‌کند»: a title alone is whoever it was said of in full, when that is one.</summary>
    private void InFull()
    {
        // («مسئول رسیدگی به شکایات …، مسئول رسیدگی …»: more words of it, but not all)
        var titles = Passages.Where(p => p.Person).SelectMany(p => p.Who).Where(w => w.Actor is { Kind: ActorKinds.Role, Unit: null, Name: not null } && !_who.Holds(w.Actor.Name)).ToList();
        foreach (var p in Passages.Where(p => p.Person))
            for (var k = 0; k < p.Who.Count; k++)
                if (p.Who[k] is { Actor: { Kind: ActorKinds.Role, Unit: null, Name: { } part } } less && ComposerText.Words(part) is { Length: >= 2 } said && !_who.Holds(part)
                    && titles.Where(w => w.From < less.From && ComposerText.Words(w.Actor.Name) is var whole && whole.Length > said.Length && whole.Take(said.Length).SequenceEqual(said)).Select(w => w.Actor.Name!).Distinct(StringComparer.Ordinal).ToList() is [var longer])
                    p.Who[k] = less with { Actor = new PlanActor { Text = less.Actor.Text, Kind = ActorKinds.Role, Name = longer, Pick = less.Actor.Pick } };
        // («پرونده به کمیته بازنگری می‌رود. کمیته ظرف دو هفته …»)
        var groups = Passages.Where(p => p.Person).SelectMany(p => p.Who).Where(w => w.Actor is { Kind: ActorKinds.Group, Name: not null } && ComposerText.Words(w.Actor.Name).Length > 1).ToList();
        foreach (var p in Passages.Where(p => p.Person))
            for (var k = 0; k < p.Who.Count; k++)
                if (p.Who[k] is { Actor: { Kind: ActorKinds.Group, Name: { } alone } } w0 && ComposerText.Words(alone) is [var body] && Lexicon.Read(body) is "کمیته" or "کمیسیون" or "شورا" or "هیات" or "هییت" or "گروه" or "تیم"
                    && groups.Where(w => w.From < w0.From && Lexicon.Read(ComposerText.Words(w.Actor.Name)[0]) == Lexicon.Read(body)).Select(w => w.Actor.Name!).Distinct(StringComparer.Ordinal).ToList() is [var its])
                    p.Who[k] = w0 with { Actor = new PlanActor { Text = w0.Actor.Text, Kind = ActorKinds.Group, Name = its, Pick = w0.Actor.Pick } };
        // («دبیر کمیته پیشنهادها … بررسی می‌کند. … کمیته پاداش را تعیین می‌کند»: the committee their secretary is of)
        var bodies = Passages.Where(p => p.Person).SelectMany(p => p.Who).Select(w => ComposerText.Words(w.Actor.Name)).Where(w => w.Length > 2 && Lexicon.Read(w[1]) is "کمیته" or "کمیسیون" or "شورا" or "شورای" or "هیات").Select(w => string.Join(' ', w.Skip(1))).Distinct(StringComparer.Ordinal).ToList();
        if (bodies is [var theirs])
            foreach (var p in Passages.Where(p => p.Person))
                for (var k = 0; k < p.Who.Count; k++)
                    if (p.Who[k] is { Actor: { Kind: ActorKinds.Group, Name: { } bare } } w1 && ComposerText.Words(bare) is [var only1] && theirs.StartsWith(only1, StringComparison.Ordinal))
                        p.Who[k] = w1 with { Actor = new PlanActor { Text = w1.Actor.Text, Kind = ActorKinds.Group, Name = theirs, Pick = w1.Actor.Pick } };
        // (… it goes to them, and what they do is said next: one step)
        for (var i = Passages.Count - 1; i > 0; i--)
            if (Passages[i] is { Person: true, When: null, Otherwise: false, Inline: false, Who: [{ Actor: { Kind: ActorKinds.Group, Name: { } they } }] } does && Passages[i - 1] is { Person: true, Labels.Count: 0, Due: null, Who: [{ Actor: { Kind: ActorKinds.Group } to }], Clauses: [{ HasVerb: true } goes] } sent && to.Name == they && ComposerText.Norm(does.Who[0].Actor.Text) != ComposerText.Norm(to.Text)
                && (W(goes.At[^1]) is "رود" or "میرود" or "برود" or "بره" or "میره" or "رسد" or "میرسد" or "برسد" || goes.At.Any(k => W(k) is "ارجاع" or "ارسال" or "فرستاده" or "سپرده" or "محول" or "واگذار")))
            {
                (does.When, does.Otherwise) = (sent.When, sent.Otherwise);
                does.Clauses.Insert(0, goes);
                Passages.RemoveAt(i - 1);
                i--;
            }
        foreach (var p in Passages.Where(p => p.Person))
            for (var k = 0; k < p.Who.Count; k++)
            {
                if (p.Who[k] is not { Actor: { Kind: ActorKinds.Role, Unit: null, Name: { } name } } w || ComposerText.Words(name) is not [var head] || Lexicon.Read(head) is not ("کارشناس" or "بازرس" or "مسوول" or "متصدی" or "حسابدار" or "کاردان" or "پشتیبان" or "تکنسین" or "تحلیلگر" or "اپراتور" or "وکیل" or "مشاور" or "پزشک" or "مترجم" or "ارزیاب")) continue;
                var full = new List<(int At, string Name)>();
                for (var i = 0; i + 1 < Text.Tokens.Count; i++)
                    if (Text.PartOf(i) == 0 && ProcessText.SameWord(W(i), Lexicon.Read(head)) && W(i) != Lexicon.Read(head) + "ی" && !Text.Tokens[i + 1].Comma && !Text.Tokens[i + 1].Opens && Math.Max(Text.Starts(i + 1, Lexicon.Offices), Text.Starts(i + 1, Lexicon.OfficeWords)) is > 0 and var of && W(i + 1 + of) is not ("را" or "رو")) full.Add((i, name + " " + Text.Raw(i + 1, i + of)));
                // («متصدی امور بانکی … . بعد از چاپ، متصدی …»: whatever the title is made of)
                if (full.Count == 0 && titles.Where(t => t.From < w.From && ComposerText.Words(t.Actor.Name) is { Length: > 1 } whole && ProcessText.SameWord(Lexicon.Read(whole[0]), Lexicon.Read(head))).Select(t => t.Actor.Name!).Distinct(StringComparer.Ordinal).ToList() is [var only])
                {
                    p.Who[k] = w with { Actor = new PlanActor { Text = w.Actor.Text, Kind = ActorKinds.Role, Name = only, Pick = w.Actor.Pick } };
                    continue;
                }
                if (full.Where(x => x.At < w.From).ToList() is not { Count: > 0 } before || full.Select(x => ComposerText.Norm(x.Name)).Distinct().Count() > 1 && Text.SentenceOf(w.From) - Text.SentenceOf(before[^1].At) > 1) continue;
                p.Who[k] = w with { Actor = new PlanActor { Text = w.Actor.Text, Kind = ActorKinds.Role, Name = before[^1].Name, Pick = w.Actor.Pick } };
            }
    }

    private static bool Heads(string w) => w is "مدیر" or "رییس" or "سرپرست" or "معاون" or "مسوول";
    private static bool Office(string w) => w is "شعبه" or "واحد" or "اداره" or "بخش" or "دایره" or "قسمت" or "معاونت";

    /// <summary>«… شعبه (از فهرست شعب)، …. رئیس همان شعبه با مشتری تماس می‌گیرد»: the head of the unit chosen in the case, not of whoever started, and the field is one that picks a
    /// unit; «رئیس اداره مأمور» where «مأمور» is who started: of their own.</summary>
    private void ByUnit()
    {
        var units = new List<(Passage In, int At, string Word)>();
        var starter = Passages.FirstOrDefault(p => p.Act == Act.Start) is { Who: [{ } began, ..] } ? ComposerText.Words(began.Actor.Text).Select(Lexicon.Read).ToArray() : [];
        foreach (var p in Passages)
        {
            for (var k = 0; k < p.Who.Count; k++) if (Theirs(p.Who[k].Actor) is { } does) p.Who[k] = p.Who[k] with { Actor = does };
            if (p.Toward is { } to && Theirs(to) is { } told) p.Toward = told;
            for (var k = 0; k < p.Labels.Count; k++)
                if (ComposerText.Words(p.Labels[k].Label).Select(Lexicon.Read).ToArray() is var words && (words.Length == 1 ? words[0] : words is ["نام" or "اسم", var named] ? named : words is [var of, "مربوطه" or "مربوط" or "موردنظر"] ? of : null) is { } word && Office(word)) units.Add((p, k, word));
        }
        PlanActor? Theirs(PlanActor a)
        {
            var w = ComposerText.Words(a.Text).Select(Lexicon.Read).ToArray();
            if (w.Length < 3 || !Heads(w[0]) || a.Of is not null || a.Unit is not null) return null;
            if (starter.Length > 0 && a is { Kind: ActorKinds.Role, Unit: null } && Office(w[1]) && !_who.Holds(a.Name) && w[2..].SequenceEqual(starter)) return new PlanActor { Text = $"{w[0]} {w[1]}", Kind = ActorKinds.UnitManager, Pick = a.Pick };
            var unit = w[1] is "همان" or "ان" or "این" or "همین" ? w[2] : w[2] is "منتخب" or "انتخابی" or "انتخابشده" or "انتخاب" ? w[1] : null;
            if (unit is null || units.LastOrDefault(u => u.Word == unit) is not { In: { } where } chosen) return null;
            var label = where.Labels[chosen.At];
            where.Labels[chosen.At] = label with { Kind = "orgUnit", List = null, Options = [] };
            if (label.List is not null) Remarks.Add($"«{label.Label}» از واحدهای سازمان انتخاب می‌شود (نه از فهرست «{label.List}») تا کارِ «{a.Text}» به همان واحد برسد.");
            var called = $"{(w[0] == "رییس" ? "رئیس" : w[0] == "مسوول" ? "مسئول" : w[0])} {unit}";
            return _who.Holds(called) ? new PlanActor { Text = a.Text, Kind = ActorKinds.Role, Name = called, Of = label.Label, Pick = a.Pick } : new PlanActor { Text = a.Text, Kind = ActorKinds.UnitManager, Of = label.Label, Pick = a.Pick };
        }
    }

    /// <summary>«رئیس اداره کارشناس مسئول را تعیین می‌کند. کارشناس مسئول …»، «… نام راننده را ثبت می‌کند. راننده …»: the person chosen in the case does it, whoever
    /// that is, no role of the organisation; the field is one that picks a person.</summary>
    private void ByChoice()
    {
        static string Bare(string s) => new[] { "نام و نام خانوادگی ", "نام خانوادگی ", "نام ", "اسم " }.FirstOrDefault(x => s.StartsWith(x, StringComparison.Ordinal) && s.Length > x.Length) is { } name ? s[name.Length..] : s;
        static string[] Called(string? s) => [.. ComposerText.Words(s).Select(Lexicon.Read).Where(w => w is not ("نام" or "خانوادگی" or "اسم" or "مربوطه" or "مذکور" or "منتخب" or "شده" or "معرفی" or "انتخاب" or "تعیین" or "مشخص" or "یادشده" or "موردنظر" or "انتخابشده" or "تعیینشده" or "معرفیشده" or "مشخصشده" or "منصوب"))];
        var known = new List<(Passage In, SaidLabel Label, string[] Words)>();
        foreach (var p in Passages)
        {
            if (p.Act != Act.Start)
            {
                for (var k = 0; k < p.Who.Count; k++)
                    // «کارمند جایگزین تأیید می‌کند»، «مدرس دوره محتوا را بارگذاری می‌کند»: by all the words of the field
                    if (known.Where(x => x.Words.Length > p.Who[k].To - p.Who[k].From + 1 && Stands(x.Words, p.Who[k].From)).OrderByDescending(x => x.Words.Length).FirstOrDefault() is { Label: { } whole, Words: var words })
                    {
                        var to0 = p.Who[k].From + words.Length - 1;
                        for (var j = 0; j < p.Labels.Count; j++) if (p.Labels[j].From > p.Who[k].From && p.Labels[j].From <= to0 && p.Labels[j].To > to0) p.Labels[j] = p.Labels[j] with { From = to0 + 1, Label = Text.Raw(to0 + 1, p.Labels[j].To) };
                        p.Who[k] = p.Who[k] with { To = to0, Actor = Person(whole, p.Who[k].Actor) };
                    }
                    else if (Chosen(p.Who[k].Actor) is { } does) p.Who[k] = p.Who[k] with { Actor = does };
                if (p.Toward is { } to)
                    if (known.FirstOrDefault(x => x.Words.Length > ComposerText.Words(to.Text).Length && x.Words.Take(ComposerText.Words(to.Text).Length).SequenceEqual(ComposerText.Words(to.Text).Select(Lexicon.Read)) && p.Clauses.Any(c => c.At.Any(i => Stands(x.Words, i)))) is { Label: { } full }) p.Toward = Person(full, to);
                    else if (Chosen(to) is { } told) p.Toward = told;
            }
            foreach (var l in p.Labels.Where(l => l is { Options.Count: 0, YesNo: false, List: null }))
                if (Called(l.Label) is { Length: > 0 and <= 4 } words && !Lexicon.Outside.Contains(words[0]) && (l.Person || l.Kind == "user" || (Lexicon.TitleHeads.Contains(words[0]) || Lexicon.Calling(words[0]) || words[0] is "راننده" or "کارپرداز" or "گیرنده" || words.Length > 1 && Lexicon.Twofold(words[0], words[1]) == words.Length || words.Length > 1 && words[0] is "کارمند" or "همکار" or "شخص" or "فرد") && !_who.Holds(string.Join(' ', words)))) known.Add((p, l, words));
        }

        bool Stands(string[] words, int from) => from + words.Length <= Text.Tokens.Count && words.Select((w, x) => W(from + x) == w).All(same => same);
        PlanActor Person(SaidLabel label, PlanActor a)
        {
            foreach (var p in Passages) if (p.Labels.IndexOf(label) is >= 0 and var at && !label.Person) p.Labels[at] = label with { Person = true };
            return new PlanActor { Text = a.Text, Kind = ActorKinds.Role, Name = Bare(label.Label), Pick = a.Pick };
        }
        PlanActor? Chosen(PlanActor a)
        {
            // («… سمت و مدیر مستقیم را ثبت می‌کند. مدیر مستقیم …»: the one who was chosen there)
            if (a is { Kind: ActorKinds.InitiatorManager, Of: null } && Called(a.Text) is { Length: > 0 } boss && known.LastOrDefault(x => x.Words.SequenceEqual(boss)) is { Label: { } manager }) return Person(manager, a);
            if (a is not { Kind: ActorKinds.Role, Unit: null, Name: { } name } || Called(name) is not { Length: > 0 } words) return null;
            var same = known.Where(x => x.Words.SequenceEqual(words)).ToList();
            // («کارشناس مسئول را تعیین می‌کند. کارشناس …»)
            if (same.Count == 0 && words.Length == 1) same = [.. known.Where(x => x.Words[0] == words[0])];
            // («کارشناس را تعیین می‌کند. کارشناس مسئول …»)
            if (same.Count == 0 && words.Length == 2 && words[1] is "مسوول" or "پرونده" or "کار") same = [.. known.Where(x => x.Words is [var alone] && alone == words[0])];
            if (same.Count == 0) return null;
            return Person(same[^1].Label, a);
        }
    }

    /// <summary>«روابط عمومی نتایج را جمع‌بندی و گزارش را برای مدیرعامل می‌فرستد»: whom something is sent to and who does nothing after it is told, not lost.</summary>
    private void SentTo()
    {
        foreach (var p in Passages.Where(p => p is { Act: Act.Work or Act.Approve, Who.Count: > 0 }).ToList())
            foreach (var c in p.Clauses.Where(c => c is { Part: 0, HasVerb: true, IsCondition: false, IsTime: false }).ToList())
            {
                // («… و دوباره به رئیس شعبه می‌فرستد»: who sees it again is read there)
                if (p.When is { } no && SaidNo(no) || c.At.Any(i => W(i) is "دوباره" or "مجددا" or "مجدد")) continue;
                if (!(Lexicon.Sends.Contains(W(c.At[^1])) || VerbNoun(c) is "ارسال" or "ارایه" or "تحویل" or "ارجاع" && W(c.At[^1]) is "کند" or "میکند" or "بکند" or "کنند" or "میکنند" or "نماید" or "دهد" or "میدهد" or "بدهد" or "دهند" or "میدهند" or "کنه" or "میکنه" or "ده" or "میده" or "بده")) continue;
                if (_who.All(c).LastOrDefault(a => a is { Part: SaidActor.Toward, Actor.Kind: ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit or ActorKinds.UnitManager or ActorKinds.Person or ActorKinds.InitiatorManager }) is not { } to || p.Who.Any(w => ReadingPlanner.Alike(w.Actor, to.Actor))) continue;
                var at = Passages.IndexOf(p);
                if (Passages.Where((q, i) => i > at || q == p).Any(q => q != p && q.Who.Any(w => Known(w.Actor)) || q.Toward is { } told && Known(told))) continue;
                Passages.Insert(at + 1, new Passage { Act = Act.Notify, Toward = to.Actor, When = p.When, Otherwise = p.Otherwise, Channel = ChannelOf(Words(c.At)) });
                Passages[at + 1].Clauses.Add(c);

                bool Known(PlanActor a) => ReadingPlanner.Alike(a, to.Actor) || a.Kind == to.Actor.Kind && ComposerText.Words(a.Name ?? a.Text) is var x && ComposerText.Words(to.Actor.Name ?? to.Actor.Text) is var y && (x.All(w => y.Any(v => ProcessText.SameWord(w, v))) || y.All(w => x.Any(v => ProcessText.SameWord(w, v))));
            }
    }

    /// <summary>«شعبه مبدأ مبلغ و شعبه مقصد را اعلام می‌کند. رئیس شعبه مبدأ …»: that unit is the one of whoever starts, no unit a field names; «شعبه مقصد
    /// تحویل را تأیید می‌کند» is done by its head, and the person is told.</summary>
    private void FromUnit()
    {
        static bool Said(PlanActor a) => a is { Kind: ActorKinds.UnitManager, Name: { Length: > 0 } name } && ComposerText.Norm(a.Text) == ComposerText.Norm(name) && ComposerText.Words(name) is { Length: 2 } w && w.Length == 2 && Lexicon.WhichUnit.Contains(Lexicon.Read(w[1]));
        if (Passages.FirstOrDefault(p => p.Act == Act.Start) is { } start && start.Who.FindIndex(w => Said(w.Actor)) is >= 0 and var k)
        {
            var own = ComposerText.Norm(start.Who[k].Actor.Name);
            start.Who[k] = start.Who[k] with { Actor = new PlanActor { Text = start.Who[k].Actor.Text, Kind = ActorKinds.Initiator } };
            foreach (var a in Passages.SelectMany(p => p.Who.Select(w => w.Actor).Append(p.Toward)).OfType<PlanActor>().Where(a => ComposerText.Norm(a.Unit) == own))
                if (Said(a)) (a.Kind, a.Name, a.Unit) = (ActorKinds.Initiator, null, null); else (a.Unit, a.Name) = (null, a.Kind == ActorKinds.UnitManager ? null : a.Name);
        }
        foreach (var name in Passages.Where(p => p.Person).SelectMany(p => p.Who).Select(w => w.Actor).Where(Said).Select(a => a.Text).Distinct().ToList())
            Remarks.Add($"شرح انجام‌دهنده را «{name}» گفته است؛ رئیس یا مدیر واحدی که در «{name}» انتخاب می‌شود گذاشته شد.");
    }

    /// <summary>
    /// «مدیر هر واحد نمره‌ها را وارد می‌کند. کارمند آن‌ها را می‌بیند …»: the employee a case is about did not start it. Whoever starts chooses them in the start
    /// form, and what they do or are told goes to that person — and what their manager does, to the manager of that person, not of whoever
    /// started. A customer is no user of the system: whoever started does it for them.
    /// </summary>
    private void SomebodyElse()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start) is not { } start) return;
        // («وقتی کسی می‌خواهد …، نام همکار و دلیل را ثبت می‌کند»: whoever it is)
        var by = start.Who.Count == 0 ? new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator } : start.Who[0].Actor;
        if (by.Kind == ActorKinds.SameAs) return;
        var starter = ComposerText.Words(by.Text).Select(Lexicon.Read).ToList();
        // («ارباب رجوع … از کارمند شکایت می‌کند. … رأی به کارمند ابلاغ می‌شود»: nor is the employee the customer who started it)
        bool Named(string w) => start.Labels.Any(l => l is { Options.Count: 0, YesNo: false, List: null } && ComposerText.Words(l.Label).Select(Lexicon.Read).ToList() is { Count: <= 4 } its && its.Contains(w) && (its.Count == 1 || its.Contains("نام") || its.Contains("اسم")));
        // («وقتی کسی می‌خواهد همکارش را معرفی کند، نام همکار و دلیل را ثبت می‌کند. مدیر همکار …»: one of the staff for another)
        var one = by.Kind == ActorKinds.Initiator && !starter.Any(Lexicon.Outside.Contains);
        if (by.Kind == ActorKinds.Initiator && !new[] { "کارمند", "همکار" }.Any(w => !starter.Contains(w) && Named(w))) return;
        // («نیروی جدید»، «کارمند تازه‌وارد»: nobody the system knows yet)
        var fresh = Enumerable.Range(0, Text.Tokens.Count).TakeWhile(i => Text.PartOf(i) == 0 && Text.SentenceOf(i) <= start.Clauses[^1].Sentence).Any(i => Lexicon.Employee(W(i)) && i + 1 < Text.Tokens.Count && W(i + 1) is "جدید" or "تازه" or "استخدامی" or "جدیدالاستخدام" or "جدیدالورود");
        string? Employee(PlanActor? a) => a is { Kind: ActorKinds.Initiator } && !fresh ? ComposerText.Words(a.Text).FirstOrDefault(w => w is "کارمند" or "همکار" && (one ? !starter.Contains(w) && Named(w) : !starter.Contains("کارمند") && !starter.Contains("همکار"))) : null;
        SaidLabel Chosen(string word, int at)
        {
            var k = start.Labels.FindIndex(l => l is { Options.Count: 0, YesNo: false, List: null } && ComposerText.Words(l.Label).Select(Lexicon.Read).ToList() is { Count: <= 3 } w && w.Contains(word) && w.All(x => x == word || x is "نام" or "و" or "خانوادگی" or "اسم" or "مربوطه" or "موردنظر"));
            if (k >= 0) return start.Labels[k] = start.Labels[k] with { Person = true };
            var made = new SaidLabel(word, [], null, false, at, at, Person: true);
            start.Labels.Insert(0, made);
            Remarks.Add($"شرح کاری یا خبری را به «{word}» می‌دهد، ولی پرونده را «{by.Text}» شروع می‌کند؛ فیلد «{word}» (انتخاب شخص) به فرم شروع اضافه شد تا به همان شخص برسد.");
            return made;
        }
        foreach (var p in Passages.Where(p => p != start && p.Clauses.Count > 0))
        {
            for (var k = 0; k < p.Who.Count; k++)
                if (Employee(p.Who[k].Actor) is { } word) p.Who[k] = p.Who[k] with { Actor = new PlanActor { Text = p.Who[k].Actor.Text, Kind = ActorKinds.Role, Name = Chosen(word, p.Who[k].From).Label } };
            if (Employee(p.Toward) is { } told) p.Toward = new PlanActor { Text = p.Toward!.Text, Kind = ActorKinds.Role, Name = Chosen(told, p.Clauses[0].At[0]).Label };
            if (p.Person && p.Who.FirstOrDefault(w => w.Actor.Kind == ActorKinds.Initiator && ComposerText.Words(w.Actor.Text).Any(Lexicon.Outside.Contains)) is { } outside && !starter.Any(Lexicon.Outside.Contains))
                Remarks.Add($"«{outside.Actor.Text}» کاربر سامانه نیست؛ «{Pipeline.PlanParser.Short(Text.Raw(p.Clauses[0].At), 80)}» به آغازکننده («{by.Text}») سپرده شد تا آن را از طرف او انجام دهد.");
            else if (fresh && p.Person && p.Who.FirstOrDefault(w => w.Actor.Kind == ActorKinds.Initiator && ComposerText.Words(w.Actor.Text).Any(Lexicon.Employee)) is { } hired)
                Remarks.Add($"«{hired.Actor.Text}» تازه استخدام می‌شود و هنوز کاربر سامانه نیست؛ «{Pipeline.PlanParser.Short(Text.Raw(p.Clauses[0].At), 80)}» به آغازکننده («{by.Text}») سپرده شد تا آن را از طرف او انجام دهد.");
        }
        foreach (var p in Passages.Where(p => p != start && p.Clauses.Count > 0))
        {
            for (var k = 0; k < p.Who.Count; k++)
                if (Theirs(p, p.Who[k]) is { } manager) p.Who[k] = p.Who[k] with { Actor = manager };
            if (p.Toward is { } to && p.Clauses.SelectMany(c => _who.All(c)).FirstOrDefault(a => a.Actor.Kind == to.Kind && a.Actor.Text == to.Text) is { } said && Theirs(p, said) is { } theirs) p.Toward = theirs;
        }

        // «مدیر مستقیم کارمند»، «مدیر او»، «سرپرست حادثه‌دیده»: the manager of whom the case is about; null for the manager of whoever started
        PlanActor? Theirs(Passage p, SaidActor a)
        {
            if (a.Actor.Of is not null || a.Actor is not ({ Kind: ActorKinds.InitiatorManager or ActorKinds.Role } or { Kind: ActorKinds.UnitManager, Name: null or "", Unit: null or "" }) || !Lexicon.Manages.Contains(W(a.From))) return null;
            bool Within(int i) => i < Text.Tokens.Count && Text.SentenceOf(i) == Text.SentenceOf(a.From);
            var (j, own, above) = (a.From + 1, Text.Tokens[a.From].Owned, false);
            for (; Within(j) && W(j) is "مستقیم" or "بلافصل" or "بالادستی" or "بالادست" or "بالاتر" or "ارشد" or "واحد" or "اداره" or "بخش" or "دایره" or "شعبه"; j++)
            {
                own |= Text.Tokens[j].Owned;
                above |= W(j) is not ("مستقیم" or "بلافصل" or "واحد" or "اداره" or "بخش" or "دایره" or "شعبه");
            }
            while (!own && Within(j) && W(j) is "خود" or "همان" or "همین" or "این" or "ان") j++;
            int whose = -1;
            string? called = null;
            if (!own && Within(j) && !Text.Tokens[j].Comma)
            {
                whose = start.Labels.FindIndex(l => l is { Options.Count: 0, YesNo: false, List: null } && Core(l) is { Length: > 0 } core && (l.Person || Lexicon.Somebody(core)) && core.Select((w, i) => Within(j + i) && ProcessText.SameWord(W(j + i), w)).All(same => same));
                if (whose < 0 && !one && W(j) is "کارمند" or "همکار") called = W(j);
                own = W(j) is "او" or "وی" or "ایشان" or "خودش" or "انها";
                // («مدیر مستقیم متقاضی»: of whoever started)
                if (whose < 0 && called is null && !own && (a.Actor.Kind == ActorKinds.Role || Lexicon.Applicants.Any(x => x[0] == W(j)))) return null;
            }
            if ((one || a.Actor.Kind == ActorKinds.Role) && whose < 0 && called is null) return null;
            if (whose < 0 && called is null)
            {
                // («تحویل‌گیرنده رسید را تأیید می‌کند. مدیر او …»: of the one who was just chosen to do something)
                var about = own && Passages.Take(Passages.IndexOf(p)).LastOrDefault(q => q.Person) is { } before && before != start ? start.Labels.FindIndex(l => l.Person && before.Who.Any(w => w.Actor is { Kind: ActorKinds.Role, Name: { } name } && Core(l).SequenceEqual(ComposerText.Words(name).Select(Lexicon.Read).Where(w => w != "نام")))) : -1;
                // (whoever starts may be a manager who has one above them: «مدیر بالاتر او»)
                if (about < 0) about = start.Labels.FindIndex(l => l is { Options.Count: 0, YesNo: false, List: null } && Core(l) is { Length: > 0 } core && Lexicon.Employee(core[^1]));
                // («نام و نام خانوادگی، سمت و …» of somebody newly hired)
                if (about < 0 && !above && fresh && start.Labels.Any(l => Core(l).Length == 0)) return Above(a);
                if (about < 0 || above || starter.Any(Lexicon.Manages.Contains) && !Enumerable.Range(Math.Max(0, a.From - 6), Math.Min(6, a.From)).Any(i => Text.SentenceOf(i) == Text.SentenceOf(a.From) && Lexicon.Employee(W(i)))) return null;
                whose = about;
            }
            if (fresh) return Above(a);
            var label = whose >= 0 ? start.Labels[whose] = start.Labels[whose] with { Person = true } : Chosen(called!, a.From);
            return new PlanActor { Text = a.Actor.Text, Kind = ActorKinds.InitiatorManager, Of = label.Label };
        }

        // the manager of somebody who has no account yet: of the unit the form gives them, or whoever is chosen there
        PlanActor Above(SaidActor a)
        {
            if (a.Actor.Kind == ActorKinds.UnitManager && start.Labels.Find(l => Core(l) is ["واحد" or "اداره" or "شعبه" or "بخش"] or ["واحد", "سازمانی"] or ["محل", "خدمت"]) is { } unit) return new PlanActor { Text = a.Actor.Text, Kind = ActorKinds.UnitManager, Of = unit.Label };
            var k = start.Labels.FindIndex(l => Core(l) is ["مدیر" or "سرپرست"] or ["مدیر" or "سرپرست", "مستقیم"]);
            if (k < 0)
            {
                k = start.Labels.Count;
                start.Labels.Add(new SaidLabel("مدیر مستقیم", [], null, false, a.From, a.From, Person: true));
                Remarks.Add($"کسی که تازه استخدام می‌شود هنوز کاربر سامانه نیست و مدیرش از روی او پیدا نمی‌شود؛ فیلد «مدیر مستقیم» (انتخاب شخص) به فرم شروع اضافه شد تا کار به همان مدیر برسد.");
            }
            start.Labels[k] = start.Labels[k] with { Person = true };
            return new PlanActor { Text = a.Actor.Text, Kind = ActorKinds.Role, Name = start.Labels[k].Label };
        }

        // («نام و نام خانوادگی کارمند» names «کارمند»)
        static string[] Core(SaidLabel l) => [.. ComposerText.Words(l.Label).Select(Lexicon.Read).Where(w => w is not ("نام" or "و" or "خانوادگی" or "اسم" or "مشخصات" or "مربوطه" or "موردنظر" or "جدید" or "تازه" or "وارد" or "تازهوارد"))];
    }

    /// <summary>«مدیر نام کارمند و مبلغ را وارد می‌کند. مدیر بالاتر او تأیید می‌کند»: whoever starts is a manager, and the one above them is their own.</summary>
    private void Higher()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start)?.Who.FirstOrDefault()?.Actor is not { Kind: ActorKinds.Role or ActorKinds.UnitManager or ActorKinds.InitiatorManager } by || !ComposerText.Words(by.Text).Select(Lexicon.Read).Take(1).Any(w => Lexicon.Manages.Contains(w) || w == "معاون")) return;
        static PlanActor? Above(PlanActor? a) => a is { Kind: ActorKinds.ManagerChain, Levels: 2 } && ComposerText.Words(a.Text).Select(Lexicon.Read).ToList() is var w && w.Any(x => x is "بالاتر" or "ارشد" or "بالادستی" or "بالادست") && !w.Any(x => x is "دو" or "2" or "سطح" or "رده" or "مرتبه") ? new PlanActor { Text = a.Text, Kind = ActorKinds.InitiatorManager } : null;
        foreach (var p in Passages)
        {
            for (var k = 0; k < p.Who.Count; k++) if (Above(p.Who[k].Actor) is { } own) p.Who[k] = p.Who[k] with { Actor = own };
            if (Above(p.Toward) is { } told) p.Toward = told;
        }
    }

    /// <summary>«هر سه ماه یک بار کارشناس بازرسی چک‌لیست را پر می‌کند»: nothing starts a case by itself; the person is told.</summary>
    private void Repeated()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person) is not { Clauses: [{ Part: 0 } begins, ..] } first) return;
        // «کارشناس بیمه یک ماه قبل از انقضا نام ساختمان … را ثبت می‌کند»: when it is to be started
        if (first.Asides.FirstOrDefault(Ahead) is { } ahead)
        {
            Remarks.Add($"شرح می‌گوید این کار {Text.Raw(ahead.From - 2, ahead.To)} شروع می‌شود. سامانه پرونده را خودش شروع نمی‌کند؛ «{first.Who.FirstOrDefault()?.Actor.Text ?? "آغازکننده"}» باید در آن زمان آن را شروع کند.");
            return;
        }
        // («بازرس هر سه ماه از شعبه بازدید می‌کند و چک‌لیست را پر می‌کند»: said before what starts the case, in its own sentence)
        foreach (var c in Text.Clauses.Where(c => c.Part == 0 && c.Sentence == begins.Sentence && c.Index < begins.Index && c is { IsCondition: false }).Append(begins))
            for (var k = 0; k < c.At.Count; k++)
                if ((W(c.At[k]) == "تا" && k + 1 < c.At.Count && Text.Starts(c.At[k + 1], Lexicon.Days) is > 0 and var by0 ? by0 + 1 : Math.Max(Text.Starts(c.At[k], Lexicon.Often), Text.Starts(c.At[k], Lexicon.Days))) is > 0 and var n && (Text.OnlyLeads(c.At.Take(k).ToList()) || first.Who.Any(w => w.To == c.At[k] - 1 || w.Actor.After is { Length: > 0 } called && w.To + ComposerText.Words(called).Length == c.At[k] - 1)))
                {
                    Remarks.Add($"شرح می‌گوید این کار «{Text.Raw(c.At[k], c.At[k] + n - 1)}» انجام می‌شود. سامانه پرونده را خودش شروع نمی‌کند؛ هر بار باید {(first.Act == Act.Start && first.Who.FirstOrDefault()?.Actor.Text is { Length: > 0 } by ? $"«{by}»" : "آغازکننده")} آن را شروع کند.");
                    return;
                }
    }

    /// <summary>«مدیر منابع انسانی کنترل می‌کند که از ۸۰ ساعت بیشتر نباشد»: what somebody minds while they work is no rule of the form; the person is told.</summary>
    private void Minded()
    {
        foreach (var c in Text.Clauses.Where(c => c is { Part: 0, IsCondition: false, Index: > 0, At.Count: > 2 } && W(c.At[0]) == "که" && c.At.Any(i => Text.Tokens[i].Number) && c.At.Any(i => Math.Max(Text.Starts(i, Lexicon.Limits), Math.Max(Text.Starts(i, Lexicon.More), Text.Starts(i, Lexicon.Less))) > 0)))
            if (Text.Clauses[c.Index - 1] is { HasVerb: true, IsCondition: false } looks && looks.Sentence == c.Sentence && looks.At.Any(i => W(i) is "کنترل" or "بررسی" or "دقت" or "چک" or "نظارت" or "مراقب" or "مواظب" or "توجه" or "بازبینی" or "حواسش")
                && Passages.FirstOrDefault(p => p.Person && p.Who.Count > 0 && p.Clauses.Any(x => x.Index == looks.Index)) is { } by
                // (where the field itself has the limit, the form minds it)
                && !Passages.SelectMany(p => p.Labels).Any(l => l.Min is not null || l.Max is not null))
                Remarks.Add($"شرح می‌گوید «{by.Who[0].Actor.Name ?? by.Who[0].Actor.Text}» نگاه می‌کند که «{Text.Raw([.. c.At.Skip(1)])}»؛ این را هنگام انجام کار می‌سنجد و فرم جلوی آن را نمی‌گیرد. اگر فرم هم نباید بپذیرد، حد مجاز را در تنظیمات فیلد بگذارید.");
    }

    /// <summary>«آخر ماه مدیر پشتیبانی جمع هزینه را تأیید می‌کند»، «دو داور آن را داوری می‌کنند»: the case waits for no day of the calendar, and a step is done by
    /// one person; the person is told.</summary>
    private void InTime()
    {
        foreach (var p in Passages.Where(p => (p.Person || p.Act == Act.Notify) && p.Clauses is [{ Part: 0 }, ..]))
        {
            var c = p.Clauses[0];
            if (p != Passages.FirstOrDefault(q => q.Act == Act.Start || q.Person))
                for (var k = 0; k < c.At.Count && k < 6; k++)
                    if (Math.Max(Text.Starts(c.At[k], Lexicon.Often), Text.Starts(c.At[k], Lexicon.Days)) is > 0 and var n && (Text.OnlyLeads(c.At.Take(k).ToList()) || p.Who.Any(w => w.To == c.At[k] - 1)))
                    {
                        // («آخر ماه اول»)
                        if (k + n < c.At.Count && !Text.Tokens[c.At[k + n]].Comma && W(c.At[k + n]) is "اول" or "دوم" or "سوم" or "بعد" or "جاری" or "اینده") n++;
                        var (what, day) = (Pipeline.PlanParser.Short(Text.Raw([.. c.At.Where((_, j) => j < k || j >= k + n).SkipWhile(i => W(i) == "و")]), 80), Text.Raw([.. c.At.Skip(k).Take(n)]));
                        Remarks.Add(Text.Starts(c.At[k], Lexicon.Often) > 0
                            ? $"شرح می‌گوید «{what}» {day} انجام می‌شود؛ این مرحله در هر پرونده یک بار انجام می‌شود. برای تکرارش، در طراح فرایند بعد از آن یک زمان‌سنج بگذارید و مسیر را به همین مرحله برگردانید."
                            : $"شرح می‌گوید «{what}» {day} انجام شود؛ این مرحله وقتی نوبتش برسد انجام می‌شود. برای ماندن تا آن روز، در طراح فرایند پیش از آن یک زمان‌سنج بگذارید.");
                        break;
                    }
            foreach (var w in p.Who.Where(w => w.Actor.Kind is ActorKinds.Role && w.From > 0 && Text.Tokens[w.From].Before.Length == 0 && (W(w.From - 1) is "دو" or "سه" or "چهار" or "2" or "3" or "4" or "5") && c.At.Contains(w.From)))
                Remarks.Add($"شرح می‌گوید «{Text.Raw(w.From - 1, w.To)}»؛ مرحله را یک نفر («{w.Actor.Name ?? w.Actor.Text}») انجام می‌دهد. برای این‌که چند نفر نظر بدهند، در طراح فرایند «رأی‌گیری» آن مرحله را تنظیم کنید.");
        }
    }

    /// <summary>«مدیرش تأیید می‌کند؛ اگر بیشتر از ۲۰ ساعت بود مدیر منابع انسانی هم باید ببیند»: to see it as well, after an approval, is to approve it.</summary>
    private void SeenToo()
    {
        for (var i = 1; i < Passages.Count; i++)
            if (Passages[i] is { Act: Act.Work, Labels.Count: 0, Who.Count: 1, Clauses: [{ HasVerb: true } sees] } p && p.Who[0].Actor.Kind != ActorKinds.Initiator && Passages.Take(i).LastOrDefault(q => q.Person) is { Act: Act.Approve }
                && sees.At.Any(k => W(k) is "هم" or "نیز") && W(sees.At[^1]) is "ببیند" or "ببینه" or "بیند" or "ببینند" or "ببینن" or "میبینه" or "میبیند" && !sees.At.Any(k => Lexicon.Data.Contains(W(k)) || Lexicon.Work.Contains(W(k)))) p.Act = Act.Approve;
    }

    /// <summary>What whoever starts enters, where the description names nothing.</summary>
    private void Propose(IReadOnlyList<SaidLabel> fields)
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start) is not { } start)
        {
            Passages.Insert(0, start = new Passage { Act = Act.Start });
            start.Who.Add(new SaidActor(new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator }, 0, 0, SaidActor.Subject));
        }
        if (start.Labels.Count == 0) start.Labels.AddRange(fields);
    }

    /// <summary>«اداره حقوقی و اداره مالی هم‌زمان می‌خوانند؛ اداره حقوقی … و اداره مالی … را می‌نویسد»: said together, then each
    /// with their own: each is one piece of work.</summary>
    private void Pairs()
    {
        for (var i = 0; i < Passages.Count; i++)
        {
            var both = Passages[i];
            if (both is not { Person: true, Who.Count: >= 2, Labels.Count: 0 }) continue;
            var own = Passages.Skip(i + 1).Take(both.Who.Count).ToList();
            if (own.Count < both.Who.Count || !both.Who.Select((w, k) => own[k] is { Person: true, Who.Count: 1, Conditional: false } o && o.Who[0].Actor.Kind == w.Actor.Kind && o.Who[0].Actor.Name == w.Actor.Name).All(x => x)) continue;
            foreach (var o in own) { o.Together |= both.Together; o.Clauses.InsertRange(0, both.Clauses); o.When ??= both.When; }
            Passages.RemoveAt(i--);
        }
    }

    /// <summary>
    /// «هم‌زمان اداره حقوقی مدارک را بررسی می‌کند و اداره بازرسی سابقه را استعلام می‌کند. وقتی هر دو تأیید کردند، رئیس شعبه …. اگر یکی از آن دو رد کرد
    /// پرونده بسته شود»: those works are approvals, and what comes of a refusal of one is done before what waits for both.
    /// </summary>
    private void Both()
    {
        List<Passage>? those = null;
        foreach (var c in Text.Clauses.Where(c => c is { Part: 0, Otherwise: false } && (c.IsTime || c.IsCondition)))
        {
            var words = Words(c.At);
            var at = words.FindIndex(w => w is "هردو" or "دو" or "سه" or "چهار");
            if (at < 0 || words[at] != "هردو" && (at == 0 || words[at - 1] is not ("هر" or "ان" or "این"))) continue;
            var one = words.Take(at).Contains("یکی");
            if (one ? !SaidNo(c) : Refused(c) || !words.Any(w => Lexicon.Approve.Contains(w) || w is "موافق")) continue;
            if (!one || those is null)
            {
                var many = words[at] switch { "سه" => 3, "چهار" => 4, _ => 2 };
                var found = new List<Passage>();
                foreach (var p in Passages.Where(p => p.Person && p.Clauses.Count > 0 && p.Clauses[^1].Index < c.Index).Reverse())
                {
                    if (found.Sum(x => x.Who.Count) >= many || p.Who.Count == 0 || p.Who.Any(w => w.Actor.Kind == ActorKinds.Initiator)) break;
                    found.Insert(0, p);
                }
                those = found.Sum(x => x.Who.Count) == many && (found.Count == 1 || found.All(p => p.When == found[0].When && p.Otherwise == found[0].Otherwise)) ? found : null;
            }
            if (those is null) continue;
            foreach (var p in those) p.Act = Act.Approve;
            if (!one) continue;
            var then = Passages.Where(p => p.When == c).ToList();
            if (then.Count == 0 || Passages.IndexOf(then[0]) == Passages.IndexOf(those[^1]) + 1 || Passages.Skip(Passages.IndexOf(then[^1]) + 1).Take(1).Any(p => p.Otherwise)) continue;
            foreach (var p in then) Passages.Remove(p);
            Passages.InsertRange(Passages.IndexOf(those[^1]) + 1, then);
        }
    }

    /// <summary>
    /// «نامه به اداره حقوقی ارجاع می‌گردد. کارشناس حقوقی پاسخ را تهیه می‌کند»: what was sent to an office is what somebody of it does next. And what is
    /// told when the case ends is told before («اگر تکراری بود رد می‌شود و به کارمند اطلاع داده می‌شود»).
    /// </summary>
    private void Routed()
    {
        for (var i = 0; i + 1 < Passages.Count; i++)
        {
            if (Passages[i] is { Act: Act.Work, Labels.Count: 0, Due: null, Together: false, Who: [{ Part: SaidActor.Toward, Actor: { Kind: ActorKinds.Unit, Name: { } office } }] } sent && Passages[i + 1] is { Person: true, Who: [{ Actor: { Kind: ActorKinds.Role, Name: { } job } }] } does
                && sent.When == does.When && sent.Otherwise == does.Otherwise && !does.Together && sent.Clauses.All(c => c.HasVerb && VerbNoun(c) is { } noun && Lexicon.Route.Contains(noun)) && ComposerText.Words(office).Skip(1).Where(w => w is not ("و" or "امور")).ToList() is { Count: > 0 } its && its.All(w => ComposerText.Words(job).Contains(w) || ComposerText.Words(job) is [var alone] && Lexicon.Office(alone) == w))
            {
                foreach (var c in sent.Clauses) Left(c);
                Passages.RemoveAt(i--);
                continue;
            }
            // «اگر مثبت بود … درخواست به اداره چاپ ارسال می‌شود. اداره چاپ دسته چک را چاپ می‌کند»: they do it when it came to them
            if (Passages[i] is { Act: Act.Work, Labels.Count: 0, Due: null, Together: false, Who: [{ Part: SaidActor.Toward } whom] } referred && Passages[i + 1] is { Person: true, Together: false, Who: [var they], Inline: false } takes && takes.Act != Act.Notify && SameWho(whom.Actor, they.Actor) && whom.Actor.Unit == they.Actor.Unit
                && (takes.When is null && !takes.Otherwise || takes.When == referred.When && takes.Otherwise == referred.Otherwise) && referred.Clauses.Count > 0 && referred.Clauses.All(c => c.HasVerb && VerbNoun(c) is { } noun && Lexicon.Route.Contains(noun)))
            {
                (takes.When, takes.Otherwise) = (referred.When, referred.Otherwise);
                foreach (var c in referred.Clauses) Left(c);
                Passages.RemoveAt(i--);
                continue;
            }
            if (Passages[i] is { Act: Act.End } end && (end.When is not null || end.Otherwise) && Passages[i + 1] is { Act: Act.Notify } told && told.When == end.When && told.Otherwise == end.Otherwise) (Passages[i], Passages[i + 1]) = (told, end);
        }
    }

    /// <summary>«در صورت رد، علت آن را می‌نویسد»: whoever refuses writes why in every approval; it is no work of its own.</summary>
    private void Reasons()
    {
        foreach (var p in Passages.Where(p => p is { Act: Act.Work or Act.Approve, When: { } no } && SaidNo(no) && p.Clauses.Count > 0).ToList())
        {
            var approval = Passages.Take(Passages.IndexOf(p)).LastOrDefault(q => q.Act == Act.Approve && q.When != p.When);
            if (approval is null || p.Who.Any(w => !approval.Who.Any(a => SameWho(a.Actor, w.Actor)) && w.Actor.Kind != ActorKinds.SameAs) || p.Clauses.Any(c => !Why(c))) continue;
            foreach (var c in p.Clauses) Left(c);
            Passages.Remove(p);
            if (Passages.All(q => q.When != p.When)) { Left(p.When!); _nothing.Add(p.When!.Index); }
            if (!Remarks.Contains(ReasonAsked)) Remarks.Add(ReasonAsked);
        }
        bool Why(Clause c) => c.At.FindIndex(i => W(i) is "علت" or "دلیل" or "علتش" or "دلیلش" or "دلایل" or "علل") is >= 0 and var k && c.At.Skip(k + 1).All(i => W(i) is "رد" or "ان" or "را" or "خود" or "مخالفت" or "هم" or "نیز" or "باید" or "می" or "به" or "در" or "پرونده" or "سامانه" or "شدن" or "کردن" or "درخواست" or "متقاضی" or "ایشان"
            || Lexicon.Enter.Contains(W(i)) || Lexicon.Finite.Contains(W(i)) || W(i) is "توضیح" or "اضافه" or "درج" or "نویسد" or "کتبی" or "اطلاع") && !c.At.Any(i => W(i) is "پیامک" or "ایمیل" or "اطلاع");
    }

    internal const string ReasonAsked = "نوشتن علت هنگام رد در همهٔ تأییدها اجباری است و فیلد یا مرحلهٔ جدا نمی‌خواهد.";

    /// <summary>What was said to happen on a refusal besides where it sends the case, for the note: it cannot be told as well.</summary>
    public List<Passage> Untold { get; } = [];

    /// <summary>
    /// «در صورت مخالفت، موضوع به اطلاع رئیس شعبه می‌رسد و پرونده مختومه می‌شود»: what is done on a refusal is done before the case
    /// ends, so the end is a step of its own there; where the case goes back, whoever gets it back hears by that.
    /// </summary>
    /// <param name="later">Those of the later instructions.</param>
    private void Refusals(bool later = false)
    {
        foreach (var p in Passages.Where(p => p is { Act: Act.Reject, When: not null } && (p.Of is null || later) && later == p.When.Part > 0).ToList())
        {
            if (Passages.Take(Passages.IndexOf(p)).LastOrDefault(q => q.Person) is { Labels: [.., { YesNo: true } either] } looked && SaidNo(p.When!) && looked.Clauses.Count > 0 && looked.Clauses[^1].Index >= p.When!.Index - 2) { looked.Labels.Remove(either); looked.Act = Act.Approve; }
            var with = Passages.Where(q => q != p && q.When == p.When && q.Act is not (Act.Reject or Act.Escalate or Act.Exempt)).ToList();
            if (with.Count == 0) continue;
            if (p.Back == "end")
            {
                p.Act = Act.End;
                Passages.Remove(p);
                Passages.Insert(Passages.IndexOf(with[^1]) + 1, p);
            }
            else if (p.Back is "initiator" or "previous")
                foreach (var q in with.Where(q => q.Act == Act.Notify)) { Untold.Add(q); foreach (var c in q.Clauses) Left(c); Passages.Remove(q); }
        }
    }

    /// <summary>«اگر مدیر مالی رد کرد به متقاضی برمی‌گردد، در غیر این صورت مسئول تدارکات کالا را می‌خرد»: otherwise it was approved, and the case
    /// simply goes on.</summary>
    private void GoesOn()
    {
        foreach (var p in Passages.Where(p => p is { Otherwise: true, When: null, Clauses.Count: > 0, Act: not (Act.Reject or Act.Escalate or Act.Exempt) }))
            if (Text.Clauses.LastOrDefault(c => c is { IsCondition: true, Under: null } && c.Part == p.Clauses[0].Part && c.Index < p.Clauses[0].Index) is { } last && Passages.Any(q => q.Act == Act.Reject && q.When == last)) p.Otherwise = false;
    }

    /// <summary>«تا ۵۰ میلیون … رئیس شعبه تأیید می‌کند. در غیر این صورت به مدیر مالی ارجاع می‌شود»: it is handed over for the same, an approval.</summary>
    private void Handed()
    {
        for (var i = 1; i < Passages.Count; i++)
            if (Passages[i] is { Act: Act.Work, Otherwise: true, Who.Count: > 0, Labels.Count: 0 } p && p.Clauses.All(c => c.HasVerb && VerbNoun(c) is { } noun && Lexicon.Route.Contains(noun)) && p.Who.All(w => w.Part == SaidActor.Toward)
                && Passages.Take(i).LastOrDefault(q => q.Act is not (Act.Reject or Act.Escalate or Act.Exempt)) is { Act: Act.Approve, When: not null }) p.Act = Act.Approve;
        // «اگر رد کرد، به مدیر امور شعب ارجاع می‌شود»: a superior is asked to decide
        foreach (var p in Passages.Where(p => p is { Act: Act.Work, When: { } no, Who.Count: > 0, Labels.Count: 0 } && SaidNo(no) && p.Clauses.All(c => c.HasVerb && VerbNoun(c) is { } noun && Lexicon.Route.Contains(noun)) && p.Who.All(w => w.Part == SaidActor.Toward
            && (w.Actor.Kind is ActorKinds.InitiatorManager or ActorKinds.ManagerChain or ActorKinds.UnitManager or ActorKinds.PreviousManager || ComposerText.Words(w.Actor.Name ?? w.Actor.Text).FirstOrDefault() is "مدیر" or "رییس" or "معاون" or "کمیته" or "هیات" or "شورا" or "قایم" or "سرپرست")))) p.Act = Act.Approve;
    }

    /// <summary>«در هر صورت …»: whichever way it went.</summary>
    public bool EitherWay(Clause c) => Text.Opens(c, AnyWay);

    private static readonly string[][] AnyWay = Lexicon.Phrases("در هر صورت", "در هر حال", "در هر دو صورت", "در هر دو حالت", "در هر سه حالت", "به هر حال", "چه تایید شود چه رد");

    /// <summary>What is done for whoever asked once it is granted, by the noun of its verb.</summary>
    internal static readonly HashSet<string> Fulfils = Lexicon.Set("پرداخت واریز صادر صدور تحویل نصب خرید امضا اجرا فعال باز منتقل انتقال رزرو تسویه منعقد مستقر");

    /// <summary>
    /// «رئیس شعبه تأیید می‌کند و اداره مالی پول را پرداخت می‌کند. اگر رد شد به متقاضی پیامک بزن»: what a refusal leads to is done right after the
    /// approval it is of, and the case ends with it — what else the text says is of what was approved. Said right after one approval it is
    /// that one's; said later, or of «هر مرحله», every approval's that nothing else is said of.
    /// </summary>
    private void AfterRefusal()
    {
        foreach (var no in Passages.Where(p => p is { Act: Act.Notify or Act.End or Act.Work, When: { } w } && SaidNo(w)).Select(p => p.When!).Distinct().ToList())
        {
            var told = Passages.Where(p => p.When == no).ToList();
            var works = told.Any(p => p.Act == Act.Work);
            // («اگر رد کرد، مدیر امور شعب دوباره تأیید می‌کند»: the case goes on by that; and what somebody does then, with the way each goes said in full)
            if (told.Any(p => p.Act is not (Act.Notify or Act.End or Act.Work)) || works && (told[^1].Act == Act.End || told.Any(p => p.Together) || Text.Clauses.Any(c => c.Otherwise && c.Part == no.Part && c.Sentence is var s && s - no.Sentence is 0 or 1))) continue;
            // («اگر صلاحیت شرکت رد شده باشد» over «نتیجهٔ بررسی صلاحیت (تأیید شد، رد شد)»: a choice somebody entered)
            if (ConditionReader.Read(this, no, [.. Passages.SelectMany(p => p.Labels).Where(l => l.Options.Count >= 2)]) is not { OnOutcome: true }) continue;
            var first = Passages.IndexOf(told[0]);
            var approvals = Passages.Where((p, i) => (i < first || no.Part > 0) && !told.Contains(p) && (p.Act == Act.Approve || Looks(p) || p is { Act: Act.Work, Labels.Count: 0, Who.Count: > 0 } && p.Clauses.Any(c => VerbNoun(c) == "تصمیم"))).ToList();
            if (approvals.Count == 0) continue;
            var near = Passages.Take(first).LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt));
            var named = Named(no);
            // («کارشناس سوابق را بررسی می‌کند» beside approvals is work of its own and refuses nothing, unless this is said right after it or names whoever does it)
            if (approvals.Any(p => p.Act == Act.Approve)) approvals.RemoveAll(p => p.Act != Act.Approve && p != near && !p.Who.Any(x => named.Any(n => SameWho(n, x.Actor))));
            var ways = Ways(approvals);
            if (ways.LastOrDefault(w => w.Any(p => p.Who.Any(x => named.Any(n => SameWho(n, x.Actor))))) is { } theirs) ways = [theirs];
            else if (ways.Count > 1)
            {
                // (what another refusal was said of has its own)
                var free = ways.Where(w => !Passages.Any(q => q.Act == Act.Reject && (w.Contains(q.Of!) || q.Of is null && Passages.IndexOf(q) == Passages.IndexOf(w[^1]) + 1))).ToList();
                ways = !Words(no.At).Any(w => w is "هر" or "همه" or "کدام" or "یکی" or "یکیشان") && no.Part == 0 && near == approvals[^1] ? [ways[^1]] : free.Count > 0 ? free : ways;
            }
            // («مدیر مستقیم تأیید می‌کند. مدیر منابع انسانی هم …. در صورت رد به کارمند پیامک شود»: whichever of them it was, when nothing else is done between)
            if (ways is [var only] && named.Count == 0 && no.Part == 0 && told.All(p => p.Act == Act.Notify))
            {
                var all = Ways(approvals);
                for (var k = all.FindIndex(w => w == only || w.SequenceEqual(only)); k > 0; k--)
                {
                    var (from, to) = (Passages.IndexOf(all[k - 1][^1]), Passages.IndexOf(all[k][0]));
                    if (from < 0 || to < from || Passages.Skip(from + 1).Take(to - from - 1).Any(p => p.Act is not Act.Exempt) || all[k - 1].Any(p => p.Together)) break;
                    ways.Insert(0, all[k - 1]);
                }
            }
            Clause? granted = null;
            var goes = ways.Where(Goes).ToList();
            if (goes.Count == 0) continue;
            // (said last of the last approval, with nothing after it: it stays)
            var kept = !goes.Contains(ways[^1]);
            if (!kept) foreach (var p in told) Passages.Remove(p);
            foreach (var way in goes)
            {
                // «مدیر مستقیم و مدیر مالی تأیید می‌کنند»: one after the other, and either may say no
                foreach (var last in way is [{ Together: false, Who.Count: > 1 } several] ? Each(several) : [way[^1]])
                {
                    var here = kept ? [.. told.Select(Copy)] : told;
                    kept = true;
                    var at = Passages.IndexOf(last) + 1;
                    while (at < Passages.Count && Passages[at].Act is Act.Reject or Act.Escalate or Act.Exempt) at++;
                    Passages.InsertRange(at, here);
                    if (here.Any(p => p.Act == Act.End)) continue;
                    // «… مدارک را اصلاح می‌کند و دوباره به رئیس شعبه می‌فرستد»: they say again
                    if (works && here.SelectMany(p => p.Clauses).FirstOrDefault(c => Words(c.At) is var w && w.Any(x => x is "دوباره" or "مجددا" or "مجدد") && w.Any(x => Lexicon.Route.Contains(x) || x is "فرستد" or "فرستند" or "بفرستد" or "دهد" or "برد" or "گرداند" or "برگرداند")) is { } again && last.Who.Count > 0 && _who.All(again).Any(a => SameWho(a.Actor, last.Who[0].Actor)))
                    {
                        var second = new Passage { Act = Act.Approve, When = no };
                        second.Who.Add(last.Who[0]);
                        Passages.Insert(at + here.Count, second);
                        Left(again);
                        continue;
                    }
                    Passages.Insert(at + here.Count, new Passage { Act = Act.End, When = no });
                    // (what becomes of an objection the text does not say)
                    if (here.FirstOrDefault(p => p.Act == Act.Work && p.Words.Any(i => W(i) is "اعتراض" or "تجدیدنظر" or "تجدید")) is { } objects) Unplaced.Add(Text.Raw(objects.Clauses[0].At));
                    if (works) Remarks.Add($"شرح نمی‌گوید پس از رد و «{Pipeline.PlanParser.Short(Text.Raw(here.Last(p => p.Act == Act.Work).Clauses[0].At), 80)}» چه شود؛ پرونده همان‌جا پایان می‌یابد و به مرحله‌های بعد نمی‌رسد. اگر باید ادامه یابد، بگویید.");
                }
            }

            // («در صورت رد …. در صورت تأیید، کارشناس …»: what is of the approved is simply what comes next, once a refusal ends the case)
            if (granted is not null && Passages.Any(p => p.Act == Act.End && p.When == no)) foreach (var p in Passages.Where(p => p.When == granted)) { p.When = null; foreach (var c in Text.Clauses.Where(c => c == granted)) Left(c); }

            // something else is done after it, and the text does not go each way itself («در صورت تأیید …، در صورت رد …») — unless what then follows is
            // of what was approved alone («… سپس اداره مالی حقوق را اصلاح می‌کند»: work, no farewell to both), or the approval is not everybody's: whoever
            // needs none was not approved either, and goes on
            bool Goes(List<Passage> way)
            {
                var after = Passages.Skip(Passages.IndexOf(way[^1]) + 1).Where(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt) && p.When != no).ToList();
                if (way != ways[^1]) return true;
                if (after.Count > 0 && after[0].When is { } yes && Approved(yes))
                {
                    var next = after.SkipWhile(p => p.When == yes).FirstOrDefault();
                    if (next is { Person: true, When: null, Otherwise: false, Clauses.Count: > 0 } && (next.Clauses.Any(c => VerbNoun(c) is { } done && Fulfils.Contains(done)) || !Closing(next)) || way.Any(p => p.Conditional) || ways.Count > 1 || way is [{ Together: false, Who.Count: > 1 }]) { granted = yes; return !(next is { Clauses.Count: > 0 } && EitherWay(next.Clauses[0])); }
                    return false;
                }
                return after.Count > 0 && !(after[0].Clauses.Count > 0 && EitherWay(after[0].Clauses[0]));
            }

            // («در پایان پرونده بایگانی می‌شود»: of whatever became of it)
            // («در پایان دوره مدیر واحد نمره را وارد می‌کند»: of the course, not of the case)
            bool Closing(Passage p) => p.Clauses[0].At.Take(3).Any(i => W(i) is "پایان" or "نهایت" or "اخر" or "انتها" or "سرانجام" or "نهایتا" or "خاتمه" && W(i + 1) is not ("دوره" or "ماموریت" or "پروژه" or "قرارداد" or "جلسه" or "مراسم" or "سفر" or "کلاس" or "کاراموزی" or "اموزش" or "مدت" or "بازدید" or "نمایشگاه" or "همایش" or "ماه" or "هفته" or "سال" or "روز")) || p.Words.Any(i => W(i) is "بایگانی" or "نتیجه" or "پرونده" or "ارشیو");
        }

        // «تا ۵۰ میلیون … رئیس شعبه، در غیر این صورت کمیته»، «الف و ب هم‌زمان»: approvals of which each is another's way, or that are given together
        List<List<Passage>> Ways(List<Passage> approvals)
        {
            var ways = new List<List<Passage>>();
            foreach (var p in approvals)
            {
                // («کمیسیون که شماره صورت‌جلسه را هم می‌نویسد»: more of what they write, nobody on top)
                bool Way(Passage x) => (x.When is not null || x.Otherwise || x.Inline) && !x.Words.Any(i => W(i) is "هم" or "نیز" && W(i - 1) is not ("را" or "رو") || W(i) == "علاوه");
                if (ways.LastOrDefault()?[^1] is { } before && (before.Together && p.Together || Way(before) && Way(p)) && Passages.Skip(Passages.IndexOf(before) + 1).Take(Passages.IndexOf(p) - Passages.IndexOf(before) - 1).All(x => x.Act is Act.Reject or Act.Escalate or Act.Exempt)) ways[^1].Add(p);
                else ways.Add([p]);
            }
            return ways;
        }
        List<Passage> Each(Passage p)
        {
            var each = p.Who.Select(w => { var one = Copy(p); one.Who.Clear(); one.Who.Add(w); return one; }).ToList();
            Passages.InsertRange(Passages.IndexOf(p), each);
            Passages.Remove(p);
            return each;
        }
    }

    private static Passage Copy(Passage p)
    {
        var copy = new Passage
        {
            Act = p.Act, Title = p.Title, When = p.When, Otherwise = p.Otherwise, Loose = p.Loose, Inline = p.Inline, Together = p.Together, Toward = p.Toward, Channel = p.Channel, Due = p.Due, NoDue = p.NoDue, Pause = p.Pause,
            Message = p.Message, Back = p.Back, BackTo = p.BackTo, OwnForm = p.OwnForm, OfStage = p.OfStage, Included = p.Included, Of = p.Of, Everywhere = p.Everywhere, Since = p.Since, Nobody = p.Nobody,
        };
        copy.Clauses.AddRange(p.Clauses);
        copy.Who.AddRange(p.Who);
        copy.Labels.AddRange(p.Labels);
        copy.Dues.AddRange(p.Dues);
        copy.Asides.AddRange(p.Asides);
        return copy;
    }

    /// <summary>Somebody only looks at the case, and writes nothing of what they find: a yes or a no comes of it.</summary>
    private bool Looks(Passage p) => p is { Act: Act.Work, Labels.Count: 0, Who: [{ Actor.Kind: not ActorKinds.Initiator }, ..] } && p.Clauses.Any(c => c.HasVerb && VerbNoun(c) is { } noun && Lexicon.Review.Contains(noun));

    // ================================================================== work said twice, and the order of doing

    /// <summary>«موجودی خزانه شمارش می‌گردد. مسئولیت شمارش بر عهدهٔ خزانه‌دار است»: work said without anyone, and again with who does
    /// it, is one.</summary>
    private void Complete()
    {
        foreach (var p in Passages.Where(p => p is { Person: true, Who.Count: 0, Title: null, Nobody: false }).ToList())
        {
            var said = Passages.IndexOf(p);
            var telling = Telling(p.Words).ToList();
            if (telling.Count == 0) continue;
            // («بعد تأیید بشود، بعد شست‌وشو انجام بشود و آخرش هم خود درخواست‌دهنده تحویل کار را تأیید کند»: another approval, of something else)
            var bare = p.Act == Act.Approve && telling.All(Lexicon.Approve.Contains);
            bool Another(Passage q, int i) => bare && (q.Who.All(w => w.Actor.Kind == ActorKinds.Initiator) || i > said + 1 && q.Clauses.Any(c => c.HasVerb && c.At.FindIndex(x => W(x) == "را") is > 0 and var ra && Telling(c.At.Take(ra).Where(x => !q.Who.Any(w => x >= w.From && x <= w.To))).Any(w => w is not ("درخواست" or "پرونده" or "فرم" or "مورد"))));
            // («کارشناس خرید قیمت را استعلام می‌کند … خرید انجام می‌شود»: a work in the name of who does something else is no work of theirs)
            bool Does(Passage q, string w) => q.Words.Any(x => Same(W(x), w) && !((Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w)) && q.Who.Any(a => x >= a.From && x <= a.To)));
            var again = Passages.Where((q, i) => q != p && !Another(q, i) && q is { Person: true, Who.Count: > 0 } && (i == said + 1 && AboutThat(q) || telling.Count(w => Does(q, w)) >= Math.Max(1, telling.Count * 0.6)))
                .OrderBy(q => Math.Abs(Passages.IndexOf(q) - said)).FirstOrDefault();
            if (again is null) continue;
            again.Clauses.InsertRange(0, p.Clauses);
            again.Asides.InsertRange(0, p.Asides);
            foreach (var l in p.Labels) if (!again.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))) again.Labels.Add(l);
            again.When ??= p.When;
            again.Due ??= p.Due;
            // («اگر … مصاحبه می‌شود، وگرنه پرونده بسته می‌شود. مصاحبه را مدیر واحد انجام می‌دهد»: there, before what is done otherwise)
            if (p.When is not null && Passages.Skip(said + 1).FirstOrDefault(q => q.When != p.When) is { Otherwise: true, Clauses.Count: > 0 } other && other.Clauses[0].Sentence == p.When.Sentence && Passages.IndexOf(again) > said) { Passages.Remove(again); Passages.Insert(said, again); }
            Passages.Remove(p);
        }
    }

    /// <summary>«اگر مدارک کامل نبود مشتری آن‌ها را کامل می‌کند»: whoever entered it enters it again, so the step has it on its form.</summary>
    private void Mends()
    {
        for (var n = 0; n < Passages.Count; n++)
        {
            var p = Passages[n];
            if (p is not { Act: Act.Work, Labels.Count: 0, Who: [{ } who] } || p.Clauses.LastOrDefault(c => c.HasVerb && c.At.Any(i => Lexicon.Correct.Contains(W(i)) || W(i) is "کامل" or "عوض" or "جایگزین")) is not { } c || c.At.FindIndex(i => W(i) == "را") is not (> 0 and var ra)) continue;
            var theirs = Passages.Take(n).Where(q => q.Act == Act.Start ? who.Actor.Kind == ActorKinds.Initiator || q.Who.Any(w => SameWho(w.Actor, who.Actor)) : q.Person && q.Who.Any(w => SameWho(w.Actor, who.Actor))).SelectMany(q => q.Labels).Where(l => !l.YesNo).ToList();
            if (theirs.Count == 0) continue;
            var thing = c.At.Take(ra).Where(i => i > who.To || i < who.From).SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0).ToList();
            var words = thing.Select(W).Where(w => w is not ("خود" or "مربوطه" or "ناقص" or "کم" or "کسری" or "مذکور")).ToList();
            // («آن‌ها»: what the condition, or the sentence before, is about)
            if (words.Count == 0 || words.All(w => w is "ان" or "ها" or "این" or "انها" or "اینها" or "موارد" or "مورد")) words = p.When is { } when ? Words(when.At) : n > 0 && Passages[n - 1].Clauses.Count > 0 ? Words(Passages[n - 1].Clauses[^1].At) : [];
            else if (words.Count > 4) continue;
            var meant = theirs.Where(l => ComposerText.Words(l.Label).Select(Lexicon.Read).ToList() is { Count: > 0 } of && of.All(w => words.Any(x => Same(x, w)))).ToList();
            foreach (var l in meant.DistinctBy(l => ComposerText.Norm(l.Label))) p.Labels.Add(l with { From = thing.Count > 0 ? thing[0] : c.At[0], To = thing.Count > 0 ? thing[^1] : c.At[0] });
        }
    }

    /// <summary>The same thing is done in both («… را تأیید می‌کند»، «… را واریز می‌کند»).</summary>
    public bool SameVerb(Passage a, Passage b) => a.Clauses.Select(VerbNoun).OfType<string>().ToList() is { Count: > 0 } one && b.Clauses.Select(VerbNoun).OfType<string>().ToList() is { Count: > 0 } other && one.Any(x => other.Any(y => Same(x, y)));

    /// <summary>A piece of information named twice in one step (a stage «ثبت شماره کارت» with «فیلدها: شماره کارت، …») is entered once.</summary>
    private void Once()
    {
        // «متن قرارداد را تهیه و فایل قرارداد را پیوست می‌کند»: the file is that text
        foreach (var p in Passages)
        {
            static string[] Of(SaidLabel l) => [.. ComposerText.Words(l.Label).Select(Lexicon.Read)];
            var files = p.Labels.Where(l => Of(l) is ["فایل", _, ..]).Select(l => Of(l)[1..]).ToList();
            if (files.Count > 0) p.Labels.RemoveAll(l => l.Options.Count == 0 && !l.YesNo && Of(l) is var w && files.Any(f => f.SequenceEqual(w) || w is ["متن" or "پیشنویس" or "نسخه", ..] && f.SequenceEqual(w[1..]) || w is ["پیش", "نویس", ..] && f.SequenceEqual(w[2..])));
        }
        // «کارشناس خرید سه استعلام قیمت می‌گیرد و پیوست می‌کند»، «برآورد هزینه را بارگذاری می‌کند»: papers, and no amount of money («درآمد ماهانه را وارد و فیش حقوقی را پیوست می‌کند»: the slip alone)
        bool Uploaded(Passage p, SaidLabel l)
        {
            var its = p.Clauses.FindIndex(c => c.At.Contains(l.From));
            if (its < 0) return false;
            bool Puts(IEnumerable<int> at) => at.SkipWhile(i => W(i) is "و" or "هم" or "سپس" or "بعد").Select(W).FirstOrDefault() is "پیوست" or "ضمیمه" or "بارگذاری";
            var rest = p.Clauses[its].At.Where(i => i > l.To).ToList();
            return Puts(rest.Skip(rest.FindIndex(i => W(i) is "را" or "رو") + 1)) || its + 1 < p.Clauses.Count && p.Clauses[its + 1] is { HasVerb: true } then && !then.At.Any(i => W(i) is "را" or "رو") && Puts(then.At);
        }
        foreach (var p in Passages)
            for (var k = 0; k < p.Labels.Count; k++)
                if (p.Labels[k] is { Paper: false, Options.Count: 0, YesNo: false, Formula: null, List: null, Columns: null, From: >= 0 } l && LabelTypes.Of(l.Label) == "currency" && ComposerText.Words(l.Label) is [not ("مبلغ" or "قیمت" or "هزینه"), ..] && Uploaded(p, l)) p.Labels[k] = l with { Paper = true };
        // «تأیید: مدیر خرید»: whoever does it is no information they enter
        foreach (var p in Passages.Where(p => p.Person)) p.Labels.RemoveAll(l => l is { Options.Count: 0, YesNo: false, Person: false, Paper: false, List: null, Columns: null } && p.Who.Any(w => l.From >= w.From && l.To <= w.To));
        // «حسابداری سند را ثبت می‌کند و شماره سند را وارد می‌کند»: the paper is what the work is on, its number is what is entered
        foreach (var p in Passages)
            p.Labels.RemoveAll(l => l is { Options.Count: 0, YesNo: false, Person: false, Paper: false, Columns: null } && ComposerText.Words(l.Label) is [var paper] && paper is "سند" or "فاکتور" or "نامه" or "قرارداد" or "حواله" or "رسید" or "چک" or "حکم"
                && p.Labels.Any(x => x != l && ComposerText.Words(x.Label) is ["شماره" or "تاریخ" or "کد" or "تصویر" or "فایل" or "اسکن", var of] && of == paper));
        foreach (var p in Passages)
            for (var i = 0; i < p.Labels.Count; i++)
                for (var j = p.Labels.Count - 1; j > i; j--)
                {
                    var (a, b) = (p.Labels[i], p.Labels[j]);
                    if (ComposerText.Norm(a.Label) != ComposerText.Norm(b.Label)) continue;
                    p.Labels[i] = a with { Options = a.Options.Count > 0 ? a.Options : b.Options, Columns = a.Columns ?? b.Columns, List = a.List ?? b.List, Unit = a.Unit ?? b.Unit, Optional = a.Optional && b.Optional, YesNo = a.YesNo || b.YesNo };
                    p.Labels.RemoveAt(j);
                }
    }

    /// <summary>«اگر سطح اهمیت بحرانی بود در زمان ثبت به مدیرعامل هم اطلاع داده شود»، «همان ابتدا …», said after everything else: a message that goes out when the case is
    /// started goes out right after the start.</summary>
    private void AtOnce()
    {
        var start = Passages.FindIndex(p => p.Act == Act.Start || p.Person);
        if (start < 0 || Passages[start].Clauses.Count == 0) return;
        var first = Passages[start].Clauses.SelectMany(c => c.At).Select(W).ToHashSet(StringComparer.Ordinal);
        var to = start + 1;
        foreach (var p in Passages.Skip(start + 1).Where(p => p is { Act: Act.Notify, Otherwise: false } && p.Clauses.Any(c => c.Part == 0 && (Enumerable.Range(0, c.At.Count).Any(k => Then(p, c.At, k)) || p.Asides.Any(a => !a.Before && Then(p, [.. Enumerable.Range(a.From, a.To - a.From + 1)], 0))))).ToList())
        {
            var i = Passages.IndexOf(p);
            // (the other way of the same decision stays beside it; what is only known later is told later)
            if (i + 1 < Passages.Count && Passages[i + 1].Otherwise || p.When is { } when && !when.At.Any(x => W(x).Length > 2 && Lexicon.Data.Contains(W(x)) && first.Contains(W(x)))) continue;
            if (i > to) { Passages.RemoveAt(i); Passages.Insert(to, p); }
            to++;
        }

        bool Then(Passage p, List<int> at, int k)
        {
            string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
            if (Word(k) == "همان" && Word(k + 1) is "ابتدا" or "اول" && Word(k + 2) is not ("که" or "مرحله" or "روز")) return true;
            if (Word(k) == "همان" && Word(k + 1) is "لحظه" or "زمان" or "موقع") return Word(k + 2) is "ثبت" or "شروع" && Of(k + 3);
            return (Word(k) is "زمان" or "هنگام" or "موقع" or "لحظه" or "محض" && Word(k - 1) is "در" or "به" or "" or "هم" || Word(k) is "بعد" or "پس" or "قبل" && Word(k + 1) == "از" && Word(k) != "قبل" && k++ >= 0) && Word(k + 1) is "ثبت" or "شروع" or "ایجاد" && Of(k + 2);

            // («بعد از ثبت سند»: a document somebody else enters later; «… شماره را ثبت می‌کند. بعد از ثبت، به مدیر …»: what was just entered)
            bool Of(int j) => Word(j) is "درخواست" or "پرونده" or "فرم" || first.Contains(Word(j)) && Word(j) is not ("به" or "برای" or "هم")
                || (Word(j) is "" or "به" or "برای" or "ان" or "هم" or "نیز" || j < at.Count && Text.Tokens[at[j]].Comma)
                    && Passages.Where(x => x != p && x.Person && x.Clauses.Count > 0 && x.Clauses[^1].Index < p.Clauses[0].Index).MaxBy(x => x.Clauses[^1].Index) is var before && (before is null || !before.Clauses.Any(x => x.At.Any(i => W(i) is "ثبت" or "وارد")));
        }
    }

    /// <summary>«این کار را … انجام می‌دهد»، «مسئولیت آن با … است».</summary>
    private bool AboutThat(Passage p) => p.Clauses.Count > 0 && p.Clauses[0].At.Take(4).Select(W).ToList() is var w && w.Count > 1 && w[0] is "این" or "ان" or "مسوولیت" && w[1] is "کار" or "مرحله" or "اقدام" or "ان" or "این" or "وظیفه";

    /// <summary>Words that say which work it is: no particles, no verbs, nobody's name.</summary>
    private IEnumerable<string> Telling(IEnumerable<int> at) => at.Where(i => !Text.Tokens[i].InParens).Select(W)
        .Where(w => !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w) && !Lexicon.JoinedVerb(w) && !Lexicon.Done.Contains(w)
                    && w is not ("باید" or "پس" or "پیش" or "قبل" or "بعد" or "سپس" or "ادامه" or "نهایت" or "انتها" or "انجام" or "پایان" or "اتمام" or "جدید" or "همه" or "شخص" or "او" or "ایشان" or "دو" or "هر" or "درخواست" or "جز" or "انچه" or "گفته" or "بایست" or "بایستی" or "میبایست" or "لازم" or "موظف" or "مکلف")).Distinct();

    /// <summary>The same work, as a noun or the noun half of its verb («صدور» ↔ «صادر می‌کند»).</summary>
    private static bool Same(string a, string b) => ProcessText.SameWord(a, b) || Lexicon.SameWork(a, b);

    /// <summary>
    /// The order of doing where the text says another: «قبل از تأیید رئیس شعبه، کارشناس …»، «…، به شرط تأیید مدیر مالی»، «پس از صدور
    /// حکم …». Each passage goes right before (or after) what it is said to come before (or after); an approval named only
    /// there («به شرط تأیید مدیر مالی») is a step of its own. Everything else keeps the order it was said in.
    /// </summary>
    private void Order(IReadOnlyCollection<Passage>? only = null)
    {
        var said = Passages.ToList();
        var placed = new List<(Passage First, Passage Work)>();
        foreach (var p in Passages.Where(p => only is null || only.Contains(p)).ToList())
            foreach (var a in p.Asides)
                if (a.Who is { } who && Approval(a) && Targets(a, p, said).Count == 0 && who.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs))
                {
                    // («اگر میانگین زیر ۵ باشد … وارد لیست سیاه می‌شود، البته با تأیید مدیر بازرگانی»: only then)
                    var approval = new Passage { Act = Act.Approve, When = p.When, Otherwise = p.Otherwise };
                    approval.Who.Add(who);
                    approval.Clauses.Add(p.Clauses[0].With([.. Enumerable.Range(a.From, a.To - a.From + 1)]));
                    Passages.Insert(Passages.IndexOf(p) + (a.Before ? 1 : 0), approval);
                    if (!a.Before) placed.Add((approval, p));
                    said.Insert(said.IndexOf(p) + (a.Before ? 1 : 0), approval);
                }
        foreach (var p in said)
        {
            if (p.Asides.Count == 0 || p.Act == Act.Start || !Passages.Contains(p) || (only is not null && !only.Contains(p))) continue;
            // «یک روز قبل از نوبت به مشتری پیامک …»: a day of the calendar, no step before another
            foreach (var a in p.Asides.Where(a => Ahead(a) && only is null))
                Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw([.. p.Clauses[0].At.Where(i => i < a.From - 2 || i > a.To)]), 80)}» {Text.Raw(a.From - 2, a.To)} انجام شود؛ این مرحله وقتی نوبتش برسد انجام می‌شود. برای ماندن تا آن روز، در طراح فرایند پیش از آن یک زمان‌سنج بگذارید.");
            // «بعد از تاریخ پایان رئیس شعبه بازگشایی را تأیید می‌کند»: a day the case knows
            foreach (var a in p.Asides.Where(a => !a.Before && only is null && a.Event.Count >= 2 && W(a.Event[0]) == "تاریخ"))
                if (Passages.SelectMany(q => q.Labels).FirstOrDefault(l => ComposerText.Norm(l.Label) == ComposerText.Norm(Text.Raw([.. a.Event]))) is { } day)
                    Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw([.. p.Clauses[0].At.Where(i => i < a.From || i > a.To)]), 80)}» بعد از «{day.Label}» انجام شود؛ این مرحله وقتی نوبتش برسد شروع می‌شود. برای ماندن تا آن روز، در طراح فرایند پیش از آن یک زمان‌سنج با فیلد «{day.Label}» بگذارید.");
            var before = p.Asides.Where(a => a.Before && !Ahead(a)).SelectMany(a => Targets(a, p, said)).ToList();
            var after = p.Asides.Where(a => !a.Before).SelectMany(a => Targets(a, p, said)).ToList();
            // «اگر موجود نبود کارپرداز می‌خرد. کارپرداز بعد از خرید فاکتور را ثبت می‌کند»: only where something was bought
            // (what comes after a refusal, or after either way, is said there)
            if (only is null && p is { When: null, Otherwise: false, Act: Act.Work, Who.Count: > 0 } && after is [{ Act: Act.Work, Who.Count: > 0, When: { } only0 } bought] && !Approved(only0) && !Refused(only0) && p.Who.All(w => bought.Who.Any(x => SameWho(w.Actor, x.Actor))) && said.IndexOf(p) == said.IndexOf(bought) + 1)
                (p.When, p.Otherwise) = (bought.When, bought.Otherwise);
            foreach (var a in p.Asides.Where(a => a.Before && !Ahead(a) && a.From <= a.To && (a.Who is { Actor.Kind: not ActorKinds.Initiator } || Telling(a.Event).Any(w => w is not ("چیز" or "چیزی" or "همه" or "اقدامی" or "کاری"))) && Targets(a, p, said).Count == 0)) Unplaced.Add(Text.Raw(a.From, a.To));
            var at = Passages.IndexOf(p);
            var first = before.Count == 0 ? int.MaxValue : before.Min(Passages.IndexOf);
            var last = after.Count == 0 ? -1 : after.Max(End);
            int to;
            // «بعد از بررسی کارشناس اعتبارات …» of a later instruction: right there, not only somewhere after it
            if (only is not null && (before.Count > 0 || after.Count > 0)) to = before.Count > 0 ? first : last + 1;
            // «پس از تأیید رئیس شعبه به متقاضی پیامک زده شود», said when the text was already further on: told right then
            else if (p is { Act: Act.Notify, When: null, Otherwise: false } && before.Count == 0 && last >= 0 && at > last + 1 && p.Asides.All(a => a.Pause is null) && Passages.Skip(last + 1).Take(at - last - 1).Any(q => q.Person)) to = last + 1;
            else if (at > first) to = last >= first ? Math.Min(last + 1, at) : first;
            else if (at < last) to = last + 1;
            else continue;
            // what goes on in its sentence comes along («… و اگر مدارک کامل نبود، …»)
            var block = Passages.Skip(at).TakeWhile((q, i) => i == 0 || (q.Asides.Count == 0 && q.Clauses.Count > 0 && p.Clauses.Count > 0 && q.Clauses[0].Sentence == p.Clauses[0].Sentence)).ToList();
            var anchor = to < Passages.Count ? Passages[to] : null;
            if (anchor is not null && block.Contains(anchor)) continue;
            foreach (var q in block) Passages.Remove(q);
            Passages.InsertRange(anchor is null ? Passages.Count : Passages.IndexOf(anchor), block);
            if (to == first && before.Count > 0) placed.Add((p, before[0]));
        }
        // «چاپ با کارپردازان است، ولی قبل از چاپ باید طرح آماده شود. طرح را متقاضی تأیید می‌کند»، «پول را … می‌دهد، به شرط تأیید مدیر منابع انسانی. مدیر
        // مالی هم بعد از او تأیید کند»: said after the work, done before it
        if (only is null)
            // (not past another's approval: «قبل از رئیس شعبه کارشناس حقوقی باید تأیید کند» moves nobody who approves after that)
            foreach (var (x, work) in placed.Where(x => x.Work.Act != Act.Approve))
                foreach (var p in said.Where(p => p.Act == Act.Approve && p != x && p != work && said.IndexOf(p) > said.IndexOf(work) && Passages.Contains(p) && Passages.IndexOf(p) > Passages.IndexOf(work)).ToList())
                {
                    var of = Telling(p.Words.Where(i => !p.Who.Any(w => i >= w.From && i <= w.To))).Where(w => !Lexicon.Approve.Contains(w)).ToList();
                    var known = Telling(x.Words.Concat(work.Clauses.Take(1).SelectMany(c => c.At)).Where(i => !x.Who.Concat(work.Who).Any(w => i >= w.From && i <= w.To))).Where(w => !Lexicon.Approve.Contains(w)).ToList();
                    if (!p.Asides.Where(a => !a.Before).SelectMany(a => Targets(a, p, said)).Contains(x) && !of.Any(w => known.Any(k => Same(k, w)))) continue;
                    var block = Passages.Skip(Passages.IndexOf(p)).TakeWhile((q, i) => i == 0 || q.Act is Act.Reject or Act.Escalate or Act.Exempt).ToList();
                    foreach (var q in block) Passages.Remove(q);
                    Passages.InsertRange(Passages.IndexOf(work), block);
                }

        // the last of what goes with a passage: the steps under a condition said in its sentence
        int End(Passage q)
        {
            var i = Passages.IndexOf(q);
            while (i + 1 < Passages.Count && Passages[i + 1] is { Asides.Count: 0, When: not null } next && next.Clauses.Count > 0 && q.Clauses.Count > 0 && next.Clauses[0].Sentence == q.Clauses[0].Sentence) i++;
            return i;
        }
    }

    /// <summary>«یک روز قبل از نوبت»: so long before it, not a step before another.</summary>
    private bool Ahead(Aside a) => a.Before && a.From > 1 && Lexicon.Units.Contains(W(a.From - 1)) && (Text.Tokens[a.From - 2].Number || Compile.PersianAmount.TryParse(W(a.From - 2), out _) || W(a.From - 2) == "چند");

    private bool Approval(Aside a) => a.Needed || a.Event.Any(i => Lexicon.Approve.Contains(W(i)) || a.Who is not null && W(i) is "امضا" or "امضای");

    /// <summary>What an aside is about, among what was said.</summary>
    private List<Passage> Targets(Aside a, Passage p, List<Passage> said)
    {
        var at = said.IndexOf(p);
        var others = said.Where(q => q != p && q.Act is not (Act.Reject or Act.Escalate or Act.Exempt or Act.End)).ToList();
        var words = a.Event.Select(W).ToList();
        if (words.Any(Lexicon.Inform.Contains) && others.Where(q => q.Act == Act.Notify && (a.Who is not { } to || q.Toward is { } t && (t.Kind == to.Actor.Kind && (t.Name == to.Actor.Name || t.Kind == ActorKinds.Initiator)))).ToList() is { Count: > 0 } told) return [a.Before ? told[0] : told[^1]];
        List<Passage> One(IEnumerable<Passage> found) => found.OrderBy(q => said.IndexOf(q) < at ? at - said.IndexOf(q) : 1000 + said.IndexOf(q)).Take(1).ToList();
        if (a.Who is { } who && who.Actor.Kind != ActorKinds.SameAs)
        {
            var theirs = others.Where(q => q.Who.Any(w => w.Actor.Kind == who.Actor.Kind && w.Actor.Name == who.Actor.Name && w.Actor.Levels == who.Actor.Levels)).ToList();
            // «پس از تأیید مدیر، …» after «مدیر مستقیم او … را تأیید می‌کند»: whoever was called so in full
            if (theirs.Count == 0 && ComposerText.Words(who.Actor.Name ?? who.Actor.Text) is [var head] && head is "مدیر" or "رییس" or "معاون" or "کارشناس" or "مسوول" or "متصدی" or "کمیته" or "بازرس")
                theirs = [.. others.Where(q => q.Who.Any(w => ComposerText.Words(w.Actor.Name ?? w.Actor.Text).FirstOrDefault() == head || head == "مدیر" && w.Actor.Kind is ActorKinds.InitiatorManager or ActorKinds.UnitManager or ActorKinds.ManagerChain))];
            // «مدیر پروژه بررسی می‌کند. بعد از تأیید مدیر پروژه …»: what they look at they approve, and it is no step more
            if (Approval(a) && !a.Before && !theirs.Any(q => q.Act == Act.Approve) && theirs.LastOrDefault(q => q is { Act: Act.Work, Labels.Count: 0 } && said.IndexOf(q) < at && q.Clauses.Any(c => VerbNoun(c) is { } looks && Lexicon.Review.Contains(looks))) is { } looked && words.Any(Lexicon.Approve.Contains))
            {
                looked.Act = Act.Approve;
                return [looked];
            }
            // («… را برای امضا به مدیرعامل می‌فرستد. بعد از امضای مدیرعامل …»: he signed it there)
            if (Approval(a)) return One(theirs.Where(q => q.Act == Act.Approve) is var gave && gave.Any() ? gave : theirs.Where(q => words.Any(w => w is "امضا" or "امضای") && q.Words.Any(x => W(x) is "امضا" or "امضای")));
            var by = theirs.Where(q => words.Any(w => q.Words.Any(x => Same(W(x), w)))).ToList();
            return One(by.Count > 0 ? by : theirs);
        }
        // «بعد از این دو تأیید»
        if (words.Contains("دو") || words.Contains("هردو") || words.Contains("سه"))
            return [.. others.Where(q => said.IndexOf(q) < at && q.Person && (!Approval(a) || q.Act == Act.Approve)).TakeLast(words.Contains("سه") ? 3 : 2)];
        if (words.All(w => w is "ان" or "این" or "کار" or "مرحله" or "اقدام" or "او" or "وی") && !Approval(a)) return One(others.Where(q => said.IndexOf(q) < at));
        // «پس از تأیید موضوع ماده ۲ و پیش از ارزیابی موضوع ماده ۳»
        if (a.Event.Select(i => Text.StageAt(i)).FirstOrDefault(x => x is not null) is { } stage)
            return others.Where(q => q.Clauses.Any(c => c.Stage == stage.Stage)).ToList() is { Count: > 0 } there ? [a.Before ? there[0] : there[^1]] : [];
        // «پس از تأیید»: the approval just said (what somebody decided on is one, whatever verb said so); «پیش از تأیید»: one said later too
        if (Approval(a))
        {
            var given = others.Where(q => q.Act == Act.Approve && said.IndexOf(q) < at).TakeLast(1).ToList();
            if (given.Count > 0) return given;
            if (a.Before) return One(others.Where(q => q.Act == Act.Approve));
            return [.. others.Where(q => q.Person && said.IndexOf(q) < at).TakeLast(1)];
        }
        var telling = Telling(a.Event).ToList();
        if (telling.Count == 0) return [];
        // «کارشناس حقوقی پس از بررسی، شماره سند را ثبت می‌کند»: what they do themselves
        if (!a.Before && telling is ["بررسی" or "کنترل" or "مطالعه" or "ملاحظه" or "رسیدگی" or "تکمیل"]) return [];
        var scored = others.Select(q => (q, s: telling.Count(w => q.Words.Any(x => Same(W(x), w))) / (double)telling.Count + (telling.Any(w => q.Clauses.Any(c => VerbNoun(c) is { } n && Same(n, w))) ? 0.3 : 0))).Where(x => x.s >= 0.6).ToList();
        return scored.Count == 0 ? [] : One(scored.Where(x => x.s >= scored.Max(y => y.s) - 0.01).Select(x => x.q));
    }

    /// <summary>A passage nobody is named in that still says something is done («کلید را بهش تحویل بدن»).</summary>
    public bool Real(Passage p) => p.Nobody || p.Clauses.FirstOrDefault() is { Title: true, HasVerb: true } stage && Impersonal(stage) && !Introduces(stage) && VerbNoun(stage) is { Length: > 2 } deed && !States.Contains(deed) || p.Clauses.Any(c => c.HasVerb && Impersonal(c) && SaysWork(c) && !Introduces(c));

    /// <summary>Someone the organisation has no name for, by the same words as whoever starts («راننده … راننده»), or the first of them
    /// («متصدی باجه … متصدی»): the same person.</summary>
    public bool Again(PlanActor actor) => actor is { Kind: ActorKinds.UnitManager or ActorKinds.InitiatorManager } && Passages.FirstOrDefault(p => p.Act == Act.Start)?.Who.FirstOrDefault()?.Actor is { Kind: ActorKinds.UnitManager or ActorKinds.InitiatorManager or ActorKinds.Role } manager && ComposerText.Norm(manager.Text) == ComposerText.Norm(actor.Text) || actor is { Kind: ActorKinds.Role, Name: { } called } && !_who.Holds(called) && Passages.FirstOrDefault(p => p.Act == Act.Start)?.Who.FirstOrDefault()?.Actor is { Kind: ActorKinds.Role, Name: { } name }
        && (ComposerText.Norm(name) == ComposerText.Norm(called)
            || ComposerText.Words(called) is [var head] && ComposerText.Words(name)[0] == head && !Passages.SelectMany(p => p.Who.Select(w => w.Actor).Append(p.Toward)).Any(a => a is { Kind: ActorKinds.Role, Name: { } other } && ComposerText.Words(other) is { Length: > 1 } words && words[0] == head && ComposerText.Norm(other) != ComposerText.Norm(name)));

    /// <summary>Everyone a clause names.</summary>
    public List<PlanActor> Named(Clause c) => [.. _who.All(c).Select(a => a.Actor)];

    private string W(int i) => Text.Word(i);
    private List<string> Words(IEnumerable<int> at) => [.. at.Select(W)];

    // ================================================================== the passages of a stage

    private static readonly string[][] Own = Lexicon.Phrases("فرم جداگانه", "جداگانه", "فرم مجزا", "فرم دیگر", "فرم دیگری", "فرم مستقل", "صورتجلسه", "صورت جلسه", "فرم مخصوص");

    /// <summary>The clauses of one stage — or of a running text, which is one — in order.</summary>
    private void ReadStage(List<Clause> clauses)
    {
        var numbered = clauses[0].Stage > 0;
        var first = Passages.Count;
        _stageMain = null;
        _listing = false;
        foreach (var c in clauses.Where(c => c is { IsCondition: true, Key: null } && Provided(c) is not null))
            foreach (var x in clauses.Where(x => x.Under == c)) x.Under = null;
        foreach (var c in clauses)
        {
            // «هدف»، «سوابق»: and what is said under them
            if (c.Headed || c.Key == "letter") { Left(c); continue; }
            if (c is { IsCondition: true, Key: null } && Provided(c) is { } first0)
            {
                // what stands under it waits for that approval, and is no longer conditional
                foreach (var x in clauses.Where(x => x.Under == c)) x.Under = null;
                foreach (var p in Passages.Where(p => p.When == c)) p.When = null;
                var main = Passages.LastOrDefault(p => p.Person && p.Clauses.Any(x => x.Sentence == c.Sentence));
                if (main is not null) main.Asides.Add(first0); else _provided = first0;
                Left(c);
                continue;
            }
            if (c.IsTime || (c.IsCondition && c.Key is null)) continue;
            if (c.Key is not null) { Labelled(c); continue; }
            // the lines under «فرم:», and list lines of a stage: what is entered there
            if (_stageMain is not null && !c.HasVerb && c.Bullet && c.Under is null && IsLabel(c)) { _stageMain.Labels.AddRange(LabelReader.Line(Text, c.At)); _stageMain.Clauses.Add(c); continue; }
            _listing = false;
            // «برای هر نتیجهٔ دیگری.» after a stage's title: the stage is what happens otherwise
            if (c.Otherwise && _stageMain is { Title: not null, Who.Count: 0, When: null } else0 && Text.Starts(c.At[0], Lexicon.Else) == c.At.Count) { else0.Otherwise = true; Left(c); continue; }
            // «تأمین رول کاغذ برای شعبه»: the title over the stages, or alone on the first line
            if (c is { Index: 0, HasVerb: false, Stage: 0 } && (Text.Structured || c.At[^1] + 1 < Text.Tokens.Count && (Text.Tokens[c.At[^1] + 1].Line || Text.Tokens[c.At[^1] + 1].Colon) && _who.All(c).Count == 0
                // «درخواست اصلاح اطلاعات مشتری. کارمند باجه … را وارد می‌کند»: a sentence of its own that only names it
                || c.At.Count <= 9 && W(c.At[0]) is "درخواست" or "فرایند" or "روال" or "ثبت" or "فرم" or "گردش" or "رسیدگی" or "مدیریت" && !c.At.Any(i => W(i) is "توسط" || Text.Tokens[i].Number) && Text.Clauses.FirstOrDefault(x => x.Index == 1) is { HasVerb: true } then0 && then0.Sentence > c.Sentence
                    // («درخواست جابه‌جایی کارمند بین شعبه‌ها»: they are what it is about)
                    && _who.All(c).All(w => w.Actor.Kind == ActorKinds.Initiator || W(w.From - 1) is "بین" or "میان" or "در" or "از" or "به" or "برای" or "با" or "علیه"))) { Left(c); continue; }
            if (Tells(c, Passages.LastOrDefault())) continue;
            if (Topic(c)) { Left(c); continue; }
            // («۲. رئیس شعبه تأیید کند، مهلتش یک روز کاری»: a line that is a sentence has no title in it)
            if (c.Title && (!c.HasVerb && !clauses.Any(x => x is { HasVerb: true, IsCondition: false } && x.Sentence == c.Sentence && x.Index < c.Index) || c.At.Skip(1).Any(i => Text.Tokens[i].Dash))) { Title(c); continue; }
            if (Bracket(c, clauses)) continue;
            foreach (var part in Parts(c)) Read(part, first, numbered);
            if (_undone is { } undone && undone.After == c.Index) { Passages.Add(New(Act.End, undone.Of)); _undone = null; }
        }
        // «فرم تحویل کارت: فقط وقتی نتیجهٔ تماس «مراجعه می‌کند» است. …»: all of the stage, not only its title
        if (_stageMain is { Title: not null } title0 && (title0.When is { HasVerb: true } || title0.Otherwise))
            foreach (var p in Passages.Skip(first).Where(p => p != title0 && p.When is null && !p.Otherwise && p.Act is not (Act.Reject or Act.Escalate or Act.Exempt) && !p.Loose)) { p.When = title0.When; p.Otherwise = title0.Otherwise; }
        // «تصمیم بر اساس …»، «دو کار هم‌زمان»: a heading over steps of its own, nobody does it
        if (_stageMain is { Person: true, Who.Count: 0 } heading && Passages.Skip(first).FirstOrDefault(p => p != heading && p.Person && p.Who.Count > 0) is { } whose)
        {
            // what was said under the heading is of whoever does it
            foreach (var l in heading.Labels) if (!whose.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))) whose.Labels.Add(l);
            whose.Due ??= heading.Due;
            whose.OwnForm |= heading.OwnForm;
            whose.When ??= heading.When;
            Drop(heading);
        }
        else if (_stageMain is { Person: true, Who.Count: 0, Together: true, Labels.Count: 0 } together) Drop(together);
        // «اطلاع‌رسانی: …» over the notice itself
        else if (_stageMain is { Act: Act.Notify, Toward: null } bare && Passages.Skip(first).Any(p => p != bare && p.Act == Act.Notify)) Drop(bare);

        void Drop(Passage p)
        {
            foreach (var c in p.Clauses) Left(c);
            Passages.Remove(p);
        }
    }

    /// <summary>«شعبه‌ای که می‌خواد یه روز تعطیل باز باشه | معاون شعبه درخواست می‌زنه»: whose case it is; who does what is said after it.</summary>
    private bool Topic(Clause c)
    {
        if (c is not { HasVerb: true, Under: null, IsCondition: false, Part: 0, At.Count: >= 4 } || Text.Clauses.FirstOrDefault(x => x.Index == c.Index + 1) is not { HasVerb: true, IsCondition: false } next || next.Sentence != c.Sentence) return false;
        var that = c.At.Take(3).ToList().FindIndex(i => W(i) == "که");
        if (that is not (1 or 2) || !(W(c.At[that - 1]) is "ای" || W(c.At[that - 1]).EndsWith('ی')) || !c.At.Take(that).Any(i => Lexicon.Things.Contains(W(i).TrimEnd('ی')) || W(i).StartsWith("شعبه", StringComparison.Ordinal) || W(i) is "واحدی" or "ادارهای" or "شرکتی")) return false;
        if (W(next.At[0]) is "و" or "که" || _who.All(c).Any(w => w.Actor.Kind is ActorKinds.Person or ActorKinds.Group or ActorKinds.InitiatorManager || w.Actor.Kind == ActorKinds.Role && _who.Holds(w.Actor.Name))) return false;
        return _who.Performers(next) is [{ Part: SaidActor.Subject } first, ..] && first.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs) && first.From == next.At[0];
    }

    /// <summary>«که حساب فعال شده است»: what the notice before it says.</summary>
    private bool Tells(Clause c, Passage? last)
    {
        if (c.At.Count < 2 || last is not { Act: Act.Notify, Toward: not null, Clauses.Count: > 0 } told || c.Under != told.When) return false;
        if (W(c.At[0]) != "که" && !(c.Sentence == told.Clauses[^1].Sentence && !Text.Tokens[c.At[0]].Comma && W(c.At[0]) != "و" && Text.Starts(c.At[0], Lexicon.Leads) == 0 && (_who.Performers(c).Count == 0 || Lexicon.Finite.Contains(W(c.At[0]))))) return false;
        told.Message ??= Text.Raw(W(c.At[0]) == "که" ? [.. c.At.Skip(1)] : c.At);
        told.Clauses.Add(c);
        return true;
    }

    private Aside? _provided;
    /// <summary>What is not done, and the last clause of its way: the case ends there after it.</summary>
    private (Clause Of, int After)? _undone;
    private static readonly string[][] Providing = Lexicon.Phrases("به شرطی که", "به شرط ان که", "به شرط انکه", "به شرط این که", "به شرط اینکه", "مشروط به این که", "مشروط به ان که", "مشروط به اینکه", "منوط به این که");

    /// <summary>«به شرط آن‌که … تأیید کرده باشد»: an approval that must have been given, by whoever is named.</summary>
    private Aside? Provided(Clause c)
    {
        if (c.At.Count < 5 || Text.Starts(c.At[0], Providing) == 0 || !c.At.Any(i => Lexicon.Approve.Contains(W(i))) || Words(c.At).Any(Lexicon.Negative.Contains)) return null;
        var by = _who.All(c, labelled: true).FirstOrDefault(a => a.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs));
        return by is null ? null : new Aside(false, c.At[0], c.At[^1], [.. c.At.Where(i => Lexicon.Approve.Contains(W(i)))], by, true, null);
    }

    private bool IsLabel(Clause c) =>
        c.At.Count is > 0 && (_listing || _stageMain!.Labels.Count > 0 || Lexicon.Data.Contains(W(c.At[0])) || !Words(c.At).Any(w => Lexicon.Work.Contains(w) || Lexicon.Approve.Contains(w)))
        && !(Lexicon.Approve.Contains(W(c.At[0])) && c.At.Count <= 4) && Text.Starts(c.At[0], Lexicon.InCase) == 0;

    /// <summary>A stage's title: what happens in it, and maybe who does it («بررسی مدارک — توسط معاون شعبه، ظرف ۸ ساعت»).</summary>
    private void Title(Clause c)
    {
        var words = Words(c.At);
        var who = _who.Performers(c);
        var p = Notice(c, words, who) ?? Pause(c, words, who) ?? With(New(Approves(c, words) ? Act.Approve : Act.Work, c), who);
        // the title up to its dash or parenthesis
        var name = c.At.TakeWhile((i, k) => k == 0 || !(Text.Tokens[i].Dash || Text.Tokens[i].Opens || Text.Tokens[i].Colon)).ToList();
        p.Title = Text.Raw(name);
        Passages.Add(p);
        _stageMain = p;
        // «اطلاع به درخواست‌دهنده و مدیر مستقیمش»: one for each, by its own name
        if (p.Act == Act.Notify && p.Clauses.Count == 1)
            foreach (var other in _who.All(c).Where(a => a.Part == SaidActor.Toward).Skip(1))
            {
                p.Title = null;
                Passages.Add(new Passage { Act = Act.Notify, When = p.When, Otherwise = p.Otherwise, Loose = p.Loose, Together = p.Together, Toward = other.Actor, Channel = p.Channel, Message = p.Message });
                Passages[^1].Clauses.Add(c);
            }
    }

    /// <summary>«ماندهٔ بدهی بیش از ۶ میلیارد ریال: کمیته اعتباری و پس از آن مدیر مالی»: when, and who decides then; what they do is said
    /// over the lines («مرجع تصویب به شرح زیر است»).</summary>
    private bool Bracket(Clause c, List<Clause> stage)
    {
        if (c.HasVerb || c.Under is not null || c.At.FindIndex(1, i => Text.Tokens[i].Colon && !Text.Tokens[i].InParens) is not (> 1 and var colon)) return false;
        var when = c.At.Take(colon).ToList();
        if (!when.Any(i => Text.Tokens[i].Number || Text.Starts(i, Lexicon.More) > 0 || Text.Starts(i, Lexicon.Less) > 0) || when.Any(i => Lexicon.Work.Contains(W(i)))) return false;
        var who = _who.All(c.With([.. c.At.Skip(colon)]), labelled: true);
        if (who.Count == 0) return false;
        var condition = new Clause { Index = c.Index, Sentence = c.Sentence, Part = c.Part, Stage = c.Stage, At = when, IsCondition = true };
        var act = stage.TakeWhile(x => x != c).Any(x => Words(x.At).Any(w => Lexicon.Approve.Contains(w) || Lexicon.Decide.Contains(w))) ? Act.Approve : Act.Work;
        foreach (var w in who)
        {
            var p = New(act, c);
            p.When = condition;
            p.Inline = false;
            p.Who.Add(w with { Part = SaidActor.Subject });
            Passages.Add(p);
        }
        foreach (var x in stage.TakeWhile(x => x != c).Where(x => x.Title)) Left(x);
        return true;
    }

    private void Read(Clause whole, int first, bool numbered)
    {
        // «اگر تا دو روز تأیید نکرد به کارمند اطلاع داده شود | که منتظر بماند»: what the message would say
        if (Passages.LastOrDefault() is { Act: Act.Escalate, Channel: "notify" or "remind", Clauses.Count: > 0 } telling && telling.Clauses[^1].Index == whole.Index - 1 && telling.Clauses[^1].Sentence == whole.Sentence && whole is { IsCondition: false, At.Count: > 1 }
            && (W(whole.At[0]) == "که" || W(whole.At[0]) == "تا" && whole.At.Count <= 5 && !Text.Durations.Any(d => whole.At.Contains(d.From))))
        {
            // («هر روز به او یادآوری شود | تا تأیید کند»: as long as the step waits)
            if (W(whole.At[0]) == "که") Remarks.Add($"متن خبر دیرکرد را سامانه خودش می‌نویسد؛ «{Pipeline.PlanParser.Short(Text.Raw([.. whole.At.Skip(1)]), 80)}» در آن نمی‌آید.");
            Left(whole);
            return;
        }
        // «یک روز قبل از پایان مهلت به او یادآوری شود»: a message while the step waits, no step; «… و بعد از ۲ روز دیگر به معاون ارجاع شود»: what comes of it then
        if ((Reminder(whole, Words(whole.At)) ?? NextLevel(whole, Words(whole.At))) is { } waits) { if (waits.Channel is not null) Passages.Add(waits); return; }
        if (whole is { HasVerb: true, IsCondition: false } && whole.At.Count > 5 && W(whole.At[0]) == "در" && W(whole.At[1]) is "تاریخ" or "روز" && whole.At.Take(6).ToList().FindIndex(2, i => Text.Tokens[i].Comma) is > 2 and var day && Passages.SelectMany(p => p.Labels).FirstOrDefault(l => ComposerText.Norm(l.Label) == ComposerText.Norm(Text.Raw([.. whole.At.Skip(1).Take(day - 1)]))) is { } on)
        {
            Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw([.. whole.At.Skip(day)]), 80)}» در «{on.Label}» انجام شود؛ این مرحله وقتی نوبتش برسد شروع می‌شود. برای ماندن تا آن روز، در طراح فرایند پیش از آن یک زمان‌سنج با فیلد «{on.Label}» بگذارید.");
            whole = whole.With([.. whole.At.Skip(day)]);
        }
        var asides = _who.Asides(whole);
        if (_provided is { } given && whole.Under is null) { asides.Add(given); _provided = null; if (asides.Count == 1) { ReadBare(whole, first, numbered, asides); Passages.LastOrDefault(p => p.Person)?.Asides.Add(given); return; } }
        var c = asides.Count == 0 ? whole : whole.With([.. whole.At.Where(i => !asides.Any(a => i >= (Ahead(a) ? a.From - 2 : a.From) && i <= a.To))]);
        var before = whole.Part > 0 ? Went(whole) : Passages.LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt));
        // «…، البته به شرط تأیید مدیر مالی»: it only places what was said before
        if (c.At.Count == 0 || (asides.Count > 0 && Text.OnlyLeads(c.At))) { before?.Asides.AddRange(asides); if (before is not null) Left(whole); return; }
        var n = Passages.Count;
        // «انباردار کالا را تحویل می‌دهد. بعد از یک هفته نظرسنجی گرفته می‌شود»: another piece of work than the one before it, once the time is over
        Passage? paused = null;
        if (asides.FirstOrDefault(a => a is { Pause: not null, Before: false }) is { } time && c is { HasVerb: true, IsCondition: false, Under: null, Otherwise: false } && before is { Act: Act.Work or Act.Approve or Act.Start } && _who.Performers(c).Count == 0 && !Words(c.At).Any(Lexicon.Negative.Contains))
        {
            paused = New(Act.Wait, c);
            paused.Clauses.Clear();
            paused.Pause = time.Pause;
            Passages.Add(paused);
            n++;
        }
        ReadBare(c, first, numbered, asides);
        if (paused is not null && Passages.Count == n && Passages[^1] == paused) { Passages.Remove(paused); n--; }
        if (asides.Count == 0) return;
        if (Passages.Skip(n).FirstOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt)) is not { } main)
        {
            before?.Asides.AddRange(asides.Where(a => a.Before || a.Needed));
            if (before is not null && asides.Any(a => a.Needed)) Left(whole);
            return;
        }
        main.Asides.AddRange(asides);
        // «سی روز پس از نوشته شدن برنامه، همان کارشناس …»: the wait is a step before it (unless just said: «سی روز صبر کنیم … و بعد از سی روز …»)
        if (paused is null && asides.FirstOrDefault(a => a.Pause is not null) is { } pause && main.Act != Act.Wait
            && !(Passages.Take(Passages.IndexOf(main)).LastOrDefault(p => p.Act is Act.Wait || p.Person && p.Who.Count > 0) is { Act: Act.Wait } waited && ProcessText.SameTime(waited.Pause, pause.Pause)))
        {
            var p = New(Act.Wait, c);
            p.Clauses.Clear();
            p.Pause = pause.Pause;
            Passages.Insert(Passages.IndexOf(main), p);
        }
    }

    /// <summary>The clause's verb is one of coming back («برمی‌گردد»، «اعاده می‌گردد»، «برگردد»).</summary>
    private bool Comes(Clause c) => c.At.Any(i => W(i) is "برگردد" or "برمیگردد" or "برگرده" or "برمیگرده" or "بازگردد" or "عودت" or "اعاده" or "مرجوع" or "برگردانده" or "بازگردانده" || W(i) is "گردد" or "گرده" or "گردند" && W(i - 1) is "برمی" or "بازمی") || SendsBack(c.At);

    /// <summary>A verb nobody is the subject of («نامه ارسال می‌شود»، «بهش تحویل بدن»).</summary>
    private bool Impersonal(Clause c)
    {
        if (!c.HasVerb) return false;
        var last = W(c.At[^1]);
        // «در این فرایند ثبت نمی‌شوند»
        if (c.At.Count > 1 && W(c.At[^2]) == "نمی" || last.StartsWith("نمی", StringComparison.Ordinal) || Lexicon.Negative.Contains(last)) return false;
        return last is "شود" or "شوند" or "بشود" or "بشه" or "بشن" or "شه" or "گردد" or "گردند" or "میشود" or "میشه" or "میگردد" or "میشن" or "پذیرد" or "پذیرند" or "بدن" or "کنن" or "بدهند" || (last is "است" && c.At.Count > 1 && W(c.At[^2]) is "شده" or "لازم" or "ضروری")
            // «قبل از چاپ باید طرح آماده شده باشد»
            || (last is "باشد" or "باشند" or "باشه" && c.At.Count > 2 && W(c.At[^2]) == "شده" && c.At.Any(i => W(i) is "باید" or "بایست" or "بایستی"));
    }

    /// <summary>It tells of something to do: work by its noun, or whatever is ordered done («مطلب ویرایش شود»).</summary>
    private bool SaysWork(Clause c) => c.HasVerb && PaysBack(Words(c.At)) || c.HasVerb && W(c.At[^1]) is "شود" or "شوند" or "گردد" or "گردند" or "بشود" or "بشه" or "بشن" && c.At.Count > 2 && (!W(c.At[^2]).EndsWith("می", StringComparison.Ordinal) || Sequel(c)) && VerbNoun(c) is { Length: > 3 } done && !States.Contains(done) && !Lexicon.Data.Contains(done) || c.At.Any(i => (Lexicon.Work.Contains(W(i)) || Lexicon.WorkToo.Contains(W(i))) && !Text.Tokens[i].InParens && !Text.Tokens[i].Quoted && !(W(i + 1) == "شده" && c.At.Contains(i + 1) && i + 1 != c.At[^1] && !(i + 2 == c.At[^1] && Lexicon.Finite.Contains(W(i + 2)))));

    /// <summary>«مبلغ به حساب مشتری برگردانده می‌شود»: money given back, which is work — the case goes nowhere.</summary>
    private static bool PaysBack(List<string> words) => words.FindIndex(w => w is "مبلغ" or "وجه" or "پول" or "کارمزد" or "ودیعه" or "سپرده" or "وثیقه" or "مابهالتفاوت" || Returned.Contains(w)) is >= 0 and var money && !words.Take(money).Any(w => Lexicon.Things.Contains(w) || w is "کار" or "مدارک") && !words.Contains("پرونده")
        && words.FindIndex(money, w => w is "برگردانده" or "بازگردانده" or "مسترد" or "عودت" or "برگشت" or "مرجوع" or "برگرداند" or "برمیگرداند" or "بازگرداند" or "برگردد" or "برمیگردد") is > 0 and var back && !words.Skip(money).Take(back - money).Any(w => w is "که" or "تا");

    /// <summary>Things that are given back themselves («کالا مرجوع می‌شود»): work somebody does, not where the case goes.</summary>
    private static readonly HashSet<string> Returned = Lexicon.Set("کالا کالاها محصول محصولات جنس اجناس دستگاه قطعه قطعات خودرو وسیله وسایل تجهیزات لوازم ابزار اقلام کلید کلیدها کارت بسته مرسوله نمونه نمونه‌ها اموال امانت امانات لپتاپ کتاب چک سفته بار محموله");

    /// <summary>What a thing becomes by itself, not what is done to it («تمام شود»، «گم شود»).</summary>
    private static readonly HashSet<string> States = Lexicon.Set("تمام کامل اماده اضافه افزوده کم زیاد بیشتر کمتر گم خراب معلوم روشن لازم باعث موجب شامل دیر زود قطع وصل رد خارج برنده برداشته پاک خالی نهایی قطعی متوقف منتفی مختومه جور شلوغ خلوت پیدا متوجه مجبور نزدیک موفق سالم بزرگ حاضر راضی عوض");

    private static readonly string[][] Introducing = Lexicon.Phrases("این مسیر", "این روال", "ما این است", "کار این است", "از این قرار است", "از این قرار", "بدین شرح", "بدین ترتیب", "به ترتیب زیر", "به شرح زیر", "به شرح ذیل", "ترتیب زیر", "شرح زیر", "شرح ذیل", "به این صورت", "به این ترتیب", "این ترتیب", "به صورت زیر", "این مراحل", "مراحل زیر");

    /// <summary>A clause that asks for nothing: courtesy, a statement about the paper itself, how things used to be, a result that follows.</summary>
    private bool Says(Clause c, List<string> words, List<SaidActor> who)
    {
        if (words.Any(w => w is "نمیدانم" or "نمیدونم" or "نمیدانیم") || words.Zip(words.Skip(1)).Any(w => w is ("نمی", "دانم" or "دونم" or "دانیم")) || words.Contains("چه") && words.Any(w => w is "کسی" or "شخصی") && words[^1] is "بسپارم" or "بسپاریم" or "بدهم" or "بدهیم" or "کند" or "بکند" or "است" or "باشد") return true;
        if (c.Part > 0) return false;
        // «همین، چیز دیگری لازم ندارد»: that is all
        if (c.HasVerb && c.Under is null && who.Count == 0 && words.Count <= 9 && words.Contains("چیز") && words.Any(w => w is "دیگری" or "دیگر" or "دیگه" or "دیگهای" or "ای") && (words.Any(Lexicon.Negative.Contains) || words.Any(w => w.StartsWith("نمی", StringComparison.Ordinal)))) return true;
        // «مسئول هر کار را به ترتیب می‌گویم»
        if (c.HasVerb && c.Under is null && words[^1] is "گویم" or "میگویم" or "میگم" or "بگویم" or "بگم" or "نویسم" && !words.Contains("خود") && !words.Contains("من") && who.All(w => w.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.Person or ActorKinds.Unit or ActorKinds.Group)) && !words.Contains("باید") && !words.Contains("شماره")) return true;
        if (words.Zip(words.Skip(1)).Any(w => w is ("نشان", "داده") or ("نشان", "میدهد") or ("نشان", "می")) || words.Contains("بستگی")) return true;
        if (words.Any(Lexicon.Polite.Contains) && (!c.HasVerb || !SaysWork(c) || words.Any(w => w.StartsWith("سپاس", StringComparison.Ordinal)))) return true;
        // «نامه می‌زدیم»، «هر اداره به روش خودش عمل می‌کرد»
        if (c.HasVerb && c.Under is null && c.At.Count > 1 && Lexicon.UsedTo.Contains(words[^1]) && words[^2] is "می" or "نمی") return true;
        if (c.HasVerb && c.Under is null && words[^1] is "میکرد" or "میکردند" or "میزدیم" or "میشد" or "میشدند" or "میامد" or "میرفت" or "میداد" or "میدادند" or "میگرفت" or "میماند" or "میکشید" or "میموند" or "میگرفتند" or "میدادیم") return true;
        // «مسئولیت حسن اجرای این بخشنامه بر عهدهٔ مدیران است»، «نظر مدیریت دربارهٔ این توصیه … اعلام شود»: about the paper
        if (c.Under is null && Enumerable.Range(1, Math.Max(0, words.Count - 1)).Any(k => words[k - 1] == "این" && Papers.Contains(words[k]))
            && words.Any(w => w is "نظر" or "مسوولیت" or "نظارت" or "حسن" or "لغو" or "جایگزین" or "مفاد" or "رعایت" or "ملزم" or "نگهداری" or "بازنگری" or "ارتباطی")) return true;
        // «بخشنامه‌های پیشین در این موضوع لغو می‌شود»، «جلسهٔ بعد هفتهٔ آینده برگزار می‌شود»
        if (c.Under is null && (words.Any(w => w is "لغو" or "نسخ" or "ملغی") && words.Any(w => w.StartsWith("بخشنامه", StringComparison.Ordinal) || w.StartsWith("دستورالعمل", StringComparison.Ordinal) || w is "ضوابط" or "مقررات") || words.IndexOf("جلسه") is >= 0 and <= 2 and var next && next + 1 < words.Count && words[next + 1] is "بعد" or "بعدی" or "اینده" or "اتی")) return true;
        // «آقای موسوی گزارش داد که …»، «جلسه با ذکر صلوات پایان یافت»: what happened, not what is to be done
        if (Happened(c, words)) return true;
        if (who.Count > 0 && !words.Contains("همکاران")) return false;
        // «این بخشنامه جایگزین … است»، «نتایج مبنای پرداخت پاداش خواهد بود»
        if (c.HasVerb && c.Under is null && words.Count > 2 && words[0] == "این" && Lexicon.Papers.Contains(words[1]) && !words.Contains("باید")) return true;
        if (c.HasVerb && c.Under is null && words.Count > 3 && words[^2] == "خواهد" && words[^1] is "بود" or "شد") return true;
        // «همکاران گرامی، ارزشیابی … به شرح بندهای زیر انجام می‌پذیرد»
        return c.HasVerb && words.IndexOf("شرح") is >= 0 and var by && words.Skip(by + 1).Take(3).Any(w => w is "زیر" or "ذیل" or "اتی") && !words.Contains("ثبت");
    }

    /// <summary>How a whole process is wanted to be («مکانیزه»، «سیستمی»).</summary>
    private static readonly HashSet<string> Modern = Lexicon.Set("سیستمی اتوماتیک خودکار مکانیزه الکترونیکی الکترونیک دیجیتال دیجیتالی انلاین اینترنتی غیرحضوری یکپارچه هوشمند");

    /// <summary>«می‌خواهم فرایند پرداخت حق مأموریت اتوماتیک شود»، «این کار باید سیستمی شود»: it asks for the process, and nothing is done in it.</summary>
    private bool Wishes(Clause c, List<string> words) =>
        c is { HasVerb: true, Part: 0, Under: null, IsCondition: false } && words.Count >= 2 && words[^1] is "شود" or "بشود" or "بشه" or "شوند" or "گردد" or "باشد" or "باشه" or "بشن" or "میشود" or "میشه" && Modern.Contains(words[^2]) && !Passages.Any(p => p.Who.Count > 0 || p.Act == Act.Start)
        && !words.Contains("را") && (words.Any(w => w is "فرایند" or "روال" or "پروسه" or "گردش" or "کار" or "کارها" or "باید" or "میخواهیم" or "میخواهم" or "میخوایم" or "میخوام" or "خواهیم" or "خواهم" or "خوایم" or "خوام")
            || Text.Clauses.FirstOrDefault(x => x.Index == c.Index - 1) is { } wish && wish.Sentence == c.Sentence && W(wish.At[^1]) is "خواهم" or "خواهیم" or "میخواهم" or "میخواهیم" or "میخوام" or "میخوایم" or "خوام" or "خوایم" or "داریم" or "دارم" or "است");

    /// <summary>Papers a closing speaks of («این توصیه»).</summary>
    private static readonly HashSet<string> Papers = [.. Lexicon.Papers, .. Lexicon.Set("توصیه پیشنهاد گزارش طرح مصوبه ابلاغیه نامه روش دستور صورتجلسه آیین نظامنامه")];

    /// <summary>A sentence of its own in the past («قدردانی شد»): it tells what happened. What depends on something in the past («رد کرد،
    /// پرونده بسته است»، «تمام که شد …») does not end a sentence.</summary>
    private bool Happened(Clause c, List<string> words) =>
        c.HasVerb && c.Under is null && !c.Otherwise && words.Count > 3 && !words.Contains("باید") && !words.Contains("کاش")
        && words[^1] is "شد" or "شدند" or "کرد" or "کردند" or "داد" or "دادند" or "گرفت" or "گرفتند" or "یافت" or "یافتند" or "گفت" or "گفتند" or "رفت" or "بود" or "بودند" or "نمود" or "گردید" && !(words[^2] is "می" or "نمی" or "خواهد")
        && !(words[^1] is "بود" or "بودند" && c.At.Any(i => W(i) is "قرار")) && !c.At.Any(i => W(i) is "که" && i != c.At[0])
        && !Text.Clauses.Any(x => x.Sentence == c.Sentence && x.Index > c.Index && W(x.At.FirstOrDefault(-1)) != "که" && x.HasVerb && !Lexicon.UsedTo.Contains(W(x.At[^1])));

    /// <summary>«هر خبری باید این مسیر را برود:»، «یک روال می‌خواهم برای …»: it says that steps follow, not one of them.</summary>
    private bool Introduces(Clause c) =>
        c.Part == 0 && W(c.At[^1]) is "بساز" or "بسازید" or "بسازین" || c.Part == 0 && W(c.At[^1]) is "کن" or "کنید" or "بکنید" or "بده" or "بدهید" && c.At.Any(i => W(i) is "فرایند" or "روال" or "گردش" or "جریان") && c.At.Any(i => W(i) is "درست" or "طراحی" or "ایجاد" or "تعریف" or "اماده" or "پیاده" or "راه") ||
        c.At.Any(i => Text.Starts(i, Introducing) > 0) || W(c.At[^1]) is "میخواهم" or "داریم" or "میکنیم" or "کنیم" or "خواهیم" or "نداریم" or "خواهم" or "کنم" or "دارم";

    /// <summary>«کنترل مدارک باید ظرف چهار ساعت کاری انجام شود»، «… پنج روز کاری وقت دارد»: only how long, of work said elsewhere.</summary>
    private bool OnlyDeadline(Clause c, List<SaidActor> who)
    {
        // «… و تعیین محل تأمین بودجه دو روز کاری»
        if (!c.HasVerb && !c.Title && who.Count == 0 && Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Contains(d.From)) && c.At.Count - Text.Durations.Where(d => c.At.Contains(d.From)).Sum(d => d.To - d.From + 1) is >= 1 and <= 6) return true;
        if (!c.HasVerb || !Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Contains(d.From))) return false;
        var words = Words(c.At);
        // «نکته: بند ۲ باید ظرف ۴ ساعت کاری انجام شود»، «مهلت مقرر در ماده ۳ برای اداره بازرسی …»
        if (c.At.Any(i => Text.StageAt(i) is not null) && !SaysWork(c.With([.. c.At.Where(i => W(i) is not ("انجام" or "اقدام"))]))) return true;
        if (words.Any(w => w is "وقت" or "مهلت" or "فرصت" or "زمان") && words[^1] is "دارد" or "دارند" or "است" or "باشد" or "داره" or "دارن" or "داشته") return true;
        if (words[^1] is "برد" or "ببرد" or "میبرد" or "میبره" or "ببره" or "کشد" or "بکشد" or "میکشد" or "میکشه" or "بکشه" or "نکشد" or "نکشه" or "نبرد" or "نبره" && words.Any(w => w is "طول" or "زمان" or "وقت")) return true;
        // «همه باید ظرف سه روز پاسخ بدهند»، «هر دو باید ظرف دو روز نظر بدهند»: of those who were told of
        if (who.Count == 0 && OfThem(c) is not null && (VerbNoun(c) is not { } does || does is "انجام" or "اقدام" or "رسیدگی" || Answering.Contains(does))) return true;
        return who.Count == 0 && words[^1] is "باشد" or "است" or "شود" or "گردد" or "بکشد" or "انجامد" or "گیرد" or "بشه" or "بشود" && VerbNoun(c) is null or "انجام" or "صورت" or "طول" or "مدت" or "تمام";
    }

    /// <summary>How many of those told of before a sentence is about, when it begins with them («هر دو باید …»: 2; «همه باید …»: 0, all of them); null for anything else («همه مدارک باید …»).</summary>
    private int? OfThem(Clause c)
    {
        var at = c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0).ToList();
        if (at.Count < 3) return null;
        var (many, past) = W(at[0]) is "همه" or "همگی" or "تمامشان" ? (0, 1) : W(at[0]) == "هردو" ? (2, 1) : W(at[0]) == "هر" && W(at[1]) is "دو" or "سه" ? (W(at[1]) == "دو" ? 2 : 3, 2) : (-1, 0);
        while (many >= 0 && past < at.Count && W(at[past]) is "ی" or "شان" or "انها" or "اینها" or "هم" or "نیز") past++;
        return many >= 0 && past < at.Count && (W(at[past]) is "باید" or "بایستی" or "میبایست" or "بایست" or "ظرف" or "حداکثر" or "تا" or "طی" or "موظفند" or "مکلفند" || Text.Durations.Any(d => d.From == at[past])) ? many : null;
    }

    /// <summary>What whoever looks at something or approves it gives: no other work of theirs («مدیر مستقیم باید ظرف دو روز نظرش را اعلام کند»).</summary>
    private static readonly HashSet<string> Answering = Lexicon.Set("پاسخ پاسخش پاسخشان جواب جوابش جوابشان نظر نظرش نظرشان اظهارنظر اعلام");
    /// <summary>Words of such a sentence that say nothing of which work it is.</summary>
    private static readonly HashSet<string> AnyOfTheirs = Lexicon.Set("پرونده موضوع وظیفه وظایف کارش کارشان خودش همچنین البته ضمنا اقدام توسط سوی جانب طرف");

    /// <summary>Whose step each length of time of such a sentence is, by its first word.</summary>
    private readonly Dictionary<int, List<(Passage Of, PlanActor Who)>> _dueOf = [];

    /// <summary>
    /// «تأیید مدیر مستقیم باید ظرف دو روز انجام شود»، «مدیر مستقیم باید تا سه روز قبل از تاریخ شروع تأیید کند», told after that step: by when it is, and no second one. Where the same
    /// person did the same work twice it is the later one's, and doubted. What comes next in the telling («کارشناس قیمت می‌گیرد. مدیر مستقیم باید ظرف دو روز تأیید کند. مدیر مالی …»), is done
    /// again («دوباره»), is other work, or says more than the time is a step.
    /// </summary>
    private bool DueLater(Clause c, List<string> words, List<SaidActor> who)
    {
        if (who.Count == 0 || c is not { Part: 0, IsCondition: false, IsTime: false, Under: null, Otherwise: false, Inline: false }) return false;
        var times = Text.Durations.Where(d => c.At.Contains(d.From)).ToList();
        if (times.Count == 0 || times.Any(d => d.Kind != SaidDuration.Deadline || d.Scope != SaidDuration.Step)) return false;
        if (words.Any(w => w is "سپس" or "بعد" or "پس" or "انگاه" or "دوباره" or "مجددا" or "مجدد" or "باز" or "بازهم" or "نهایت" or "نهایتا" or "سرانجام" or "ابتدا")) return false;
        var before = Text.Clauses.ElementAtOrDefault(c.Index - 1) is { } b && b.Sentence == c.Sentence ? b : null;
        var follows = before is not null && _deadlines.Any(x => x.Clause.Index == before.Index);
        // («… تأیید کند و نظرش را بنویسد»)
        if (Text.Clauses.ElementAtOrDefault(c.Index + 1) is { HasVerb: true, IsCondition: false, IsTime: false } more && more.Sentence == c.Sentence && _who.Performers(more).Count == 0) return false;
        // «تأیید مدیر مستقیم باید … انجام شود»، «… و پرداخت مدیر مالی ظرف سه روز»: the work named, not told
        var noun = VerbNoun(c);
        var named = c.HasVerb ? noun is "صورت" || noun is "انجام" or "تمام" or "کامل" && Impersonal(c) : follows;
        if (!named && !(c.HasVerb && (before is null || follows) && words.Any(w => w is "باید" or "بایستی" or "میبایست" or "بایست" or "موظف" or "مکلف"))) return false;
        var found = new List<(int At, List<(Passage Of, PlanActor Who)> Of)>();
        var twice = false;
        for (var k = 0; k < times.Count; k++)
        {
            // («بررسی کارشناس باید ظرف دو روز و تأیید رئیس شعبه ظرف یک روز انجام شود»: each with the words before it)
            var at = c.At.Where(i => (k == 0 || i > times[k - 1].To) && (k == times.Count - 1 || i < times[k].From) && !(i >= times[k].From && i <= times[k].To)).ToList();
            var whose = who.Where(w => at.Contains(w.From)).ToList();
            if (whose.Count == 0) return false;
            var said = Telling(at.Where(i => !whose.Any(w => i >= w.From && i <= w.To))).Where(w => !HowLong.Contains(w) && !AnyOfTheirs.Contains(w) && w != "کامل").ToList();
            // («کالا را بخرد»: a verb of its own)
            var does = !named && (noun is null || !said.Any(w => Same(w, noun)) && noun != "انجام" && !Answering.Contains(noun)) ? Verb(W(c.At[^1])) : null;
            var its = new List<(Passage Of, PlanActor Who)>();
            foreach (var w in whose)
            {
                var did = Passages.Where(p => p is { Person: true, Clauses.Count: > 0 } && p.Clauses[^1].Index < c.Index && p.Who.Any(x => SameWho(x.Actor, w.Actor))
                    && said.All(x => p.Words.Any(i => Same(W(i), x)) || Answering.Contains(x) && (p.Act == Act.Approve || p.Words.Any(i => Lexicon.Review.Contains(W(i)))))
                    && (does is null || p.Clauses.Any(x => x.HasVerb && Verb(W(x.At[^1])) == does))).ToList();
                if (did.Count == 0) return false;
                // (told in the order things are done, it is the next of them)
                if (!named && Passages.SkipWhile(p => p != did[^1]).Skip(1).Any(p => p.Person) && LastTold() > c.Index) return false;
                // (whichever way the case goes)
                if (did.Count > 1 && !did.All(p => p.Conditional)) { twice = true; did = [did[^1]]; }
                its.AddRange(did.Select(p => (p, w.Actor)));
            }
            found.Add((times[k].From, its));
        }
        foreach (var (at, of) in found) _dueOf[at] = of;
        if (twice) Unplaced.Add(Text.Raw(c.At));
        return true;

        static string Verb(string w) => Lexicon.JoinedVerb(w) ? w[2..] : w.Length > 3 && w[0] == 'ب' && !w.StartsWith("بر", StringComparison.Ordinal) && !w.StartsWith("باز", StringComparison.Ordinal) ? w[1..] : w;
    }

    private int? _lastTold;

    /// <summary>The last clause of the description that tells what somebody does: not one that says by when somebody it told of before is to do it.</summary>
    private int LastTold()
    {
        if (_lastTold is { } known) return known;
        var (last, seen) = (-1, new List<PlanActor>());
        foreach (var c in Text.Clauses.Where(c => c is { Part: 0, HasVerb: true, IsCondition: false, IsTime: false }))
        {
            if (_who.Performers(c) is not { Count: > 0 } who) continue;
            var others = who.Where(w => !seen.Any(a => SameWho(a, w.Actor))).Select(w => w.Actor).ToList();
            if (others.Count > 0 || !Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Contains(d.From))) last = c.Index;
            seen.AddRange(others);
        }
        return (_lastTold = last).Value;
    }

    /// <summary>The passage whose questions are being read.</summary>
    private Passage? _answers;
    private readonly List<(Clause Clause, List<SaidActor> Who)> _deadlines = [];
    private Clause? _about;
    /// <summary>Clauses that say nothing to do here (background, an introduction, a deadline read elsewhere): read, and left out.</summary>
    private readonly HashSet<int> _left = [];
    private void Left(Clause c) => _left.Add(c.Index);
    /// <summary>Those of them that ask for nothing at all (thanks, the paper itself, how it used to be).</summary>
    private readonly HashSet<int> _nothing = [];

    // ------------------------------------------------------------------ the facts of the text, for TextEvidence

    /// <summary>Everyone of the organisation (or a manager) the text gives something to do or tells something, each once with a
    /// clause that names them; not those a later instruction took off, nor those of clauses left out. Past the reading's limit
    /// (<see cref="ReadingTime"/>) it stops at the clause it is at, as a step does: what the rest of the text names is not read.</summary>
    public IEnumerable<(PlanActor Actor, Clause Clause)> People()
    {
        // whoever starts the case is no step's
        var starts = Passages.FirstOrDefault(p => p.Act == Act.Start)?.Clauses.Select(c => c.Index).ToHashSet() ?? [];
        return Text.Clauses.TakeWhile(_ => Timely(nameof(People))).Where(c => !_left.Contains(c.Index) && !starts.Contains(c.Index) && !(c.Under is { } u && Refused(u) && Back(c.At) is not null)
                                       && !(c.Part > 0 && Changes.Any(x => x.Part == c.Part && x.Kind is SaidChange.Removed or SaidChange.Who or SaidChange.Nothing)))
            .SelectMany(c => _who.Performers(c).Concat(Words(c.At).Any(w => Lexicon.Inform.Contains(w) || Lexicon.Remind.Contains(w)) ? _who.All(c).Where(a => a.Part == SaidActor.Toward) : []).Select(a => (a.Actor, c)))
            .Where(x => x.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs or ActorKinds.System) && !_replaced.Any(r => SameWho(r, x.Actor)))
            .DistinctBy(x => (x.Actor.Kind, ComposerText.Norm(x.Actor.Name ?? x.Actor.Text)));
    }

    /// <summary>Someone a later instruction put another in the place of.</summary>
    private readonly List<PlanActor> _replaced = [];

    /// <summary>Deadlines and waits the text says, but those an instruction replaced.</summary>
    public IEnumerable<SaidDuration> Times()
    {
        var changed = Changes.Any(c => c.Kind is SaidChange.Due or SaidChange.Case);
        return Text.Durations.Where(d => d.Kind is SaidDuration.Deadline or SaidDuration.Wait && !_left0(d) && !(changed && !Passages.Any(p => ProcessText.SameTime(p.Due, d.Iso) || ProcessText.SameTime(p.Pause, d.Iso))));
        bool _left0(SaidDuration d) => _nothing.Contains(Text.ClauseAt(d.From).Index) || Text.PartOf(d.From) == 0 && Passages.Count > 0 && _gonePassages.Any(p => p.Clauses.Any(c => c.At.Contains(d.From)));
    }

    private readonly List<Passage> _gonePassages = [];

    /// <summary>Numbers the text's conditions compare with.</summary>
    public IEnumerable<(decimal Value, Clause Clause)> ComparedAmounts() =>
        Text.Clauses.Where(c => (c.IsCondition || c.Inline) && Text.StagesAt(c.At).Count == 0 && !_gonePassages.Any(p => p.When == c || p.Clauses.Contains(c)))
            .SelectMany(c => AmountsIn(c).Where(a => a.Value > 3).Select(a => (Amounts.FirstOrDefault(x => x.Old == a.Value) is { New: { } now } && PersianAmount.TryParse(now, out var v) ? v.Value : a.Value, c)))
            .DistinctBy(x => x.Item1);

    /// <summary>Information the passages say is entered.</summary>
    public IEnumerable<(string Label, Clause? Clause)> Entered() =>
        Passages.Where(p => p.Act is Act.Start or Act.Work or Act.Approve).SelectMany(p => p.Labels.Where(l => !l.YesNo).Select(l => (l.Label, p.Clauses.FirstOrDefault()))).DistinctBy(x => ComposerText.Norm(x.Label));

    /// <summary>«کمیته اعتباری به‌جای رئیس شعبه تأیید می‌کند»: in whose place somebody does it.</summary>
    public PlanActor? InPlaceOf(Passage p)
    {
        foreach (var c in p.Clauses)
            if (c.At.FindIndex(i => Text.Starts(i, InsteadOf) > 0) is >= 0 and var k && k + Text.Starts(c.At[k], InsteadOf) is var past && past < c.At.Count && _who.All(c).FirstOrDefault(a => a.From == c.At[past]) is { } old && !p.Who.Any(w => SameWho(w.Actor, old.Actor))) return old.Actor;
        return null;
    }

    // ------------------------------------------------------------------ for the second look

    /// <summary>Who does what a clause says, by its own words.</summary>
    public List<SaidActor> Who(Clause c) => _who.Performers(c);

    /// <summary>Everyone a clause names, whatever part they play in it.</summary>
    public List<SaidActor> Everyone(Clause c) => _who.All(c);
    /// <summary>Whose a work is that is told without a verb: «هماهنگی ارسال | با راننده شعبه».</summary>
    public SaidActor? WhoseWork(Clause c) => c.At.FindLastIndex(i => W(i) == "با") is > 0 and var with && with < c.At.Count - 1 && _who.NameAt(new Clause { At = [.. c.At.Skip(with + 1)] }, 0) is { } who && who.To == c.At[^1]
        && c.At.Take(with).SkipWhile(i => W(i) is "و" or "سپس" or "بعد" or "هم").Select(W).FirstOrDefault() is { } work && (Lexicon.Work.Contains(work) || Lexicon.WorkToo.Contains(work) || Lexicon.Approve.Contains(work) || Lexicon.Review.Contains(work)) ? who : null;

    /// <summary>A clause that asks for nothing (thanks, how it used to be), or of a step an instruction took away.</summary>
    public bool SaysNothing(Clause c) => _nothing.Contains(c.Index) || _lifted.Contains(c.Index) || _gonePassages.Any(p => p.When?.Index == c.Index || p.Clauses.Any(x => x.Index == c.Index));

    /// <summary>A later instruction changed what a clause of the description says: it stands in a step the instruction is about, or in one that
    /// is gone; or all that is done together, or all refusals, are said anew.</summary>
    public bool Changed(Clause c) => Changes.Count > 0 && (Changes.Any(x => x.About is { } p && (p.When?.Index == c.Index || p.Clauses.Any(y => y.Index == c.Index)) && x.Kind is not (SaidChange.Due or SaidChange.FieldAdded or SaidChange.FieldChanged or SaidChange.FieldRemoved or SaidChange.Pick or SaidChange.Nothing))
        || Changes.Any(x => x.Kind is SaidChange.Together or SaidChange.Moved) && c.At.Any(i => Text.Starts(i, Lexicon.Together) > 0) || Changes.Any(x => x.Kind is SaidChange.Reject) && SaidNo(c)
        || Changes.Any(x => x.Kind is SaidChange.When) && (c.IsCondition || c.Otherwise));

    /// <summary>Conditions a later instruction took off a step.</summary>
    private readonly HashSet<int> _lifted = [];

    /// <summary>What stands under «در غیر این صورت» after a refusal: the case goes on.</summary>
    public bool AfterNo(Clause c) => Text.Clauses.LastOrDefault(x => x is { IsCondition: true, Under: null } && x.Part == c.Part && x.Index < c.Index) is { } last && SaidNo(last);

    /// <summary>The words name somebody of the organisation, not a piece of information.</summary>
    public bool IsSomebody(string words) => _who.Holds(words);

    /// <summary>What was said to come before or after something the text does not say («قبل از …»).</summary>
    public List<string> Unplaced { get; } = [];

    /// <summary>Conditions the text says after what they keep from being done (<see cref="Unless"/>): whoever looks at the case before it says so.</summary>
    public List<Clause> Earlier { get; } = [];

    /// <summary>What the text says that no passage took: its clauses, but not the ones left out knowingly nor words too few to say
    /// anything.</summary>
    public List<Clause> Unread()
    {
        var used = new HashSet<int>(_left);
        void Use(Clause? c) { for (; c is not null; c = c.Under) used.Add(c.Index); }
        foreach (var p in Passages)
        {
            foreach (var c in p.Clauses) Use(c);
            Use(p.When);
        }
        // («بیمه‌نامه‌های بانک نباید حتی یک روز بی‌اعتبار بمانند. …»: said before anybody does anything, naming nobody, no time and no amount)
        var begins = Passages.Where(p => p.Person || p.Act == Act.Start).SelectMany(p => p.Clauses).Where(c => c.Part == 0).Select(c => c.Sentence).DefaultIfEmpty(0).Min();
        foreach (var c in Text.Clauses.Where(c => c.Part == 0 && c.Sentence < begins && _who.All(c).Count == 0 && AmountsIn(c).Count == 0 && !Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Contains(d.From)))) used.Add(c.Index);
        // a second condition joined to the first, and a time («وقتی …») of a clause that was read
        return [.. Text.Clauses.Where(c => c.Part == 0 && !used.Contains(c.Index) && !c.IsTime && !(c.IsCondition && c.Under is { } first && used.Contains(first.Index))
            && Telling(c.At).Count() >= 2)];
    }

    /// <summary>
    /// Sentences that went to a passage and changed nothing in it: no name, no information, no time, no condition — said in passing,
    /// or misread.
    /// </summary>
    public IEnumerable<Clause> Silent()
    {
        foreach (var p in Passages.Where(p => p.Act is Act.Work or Act.Approve or Act.Start))
            foreach (var c in p.Clauses.Skip(1).Where(c => c is { HasVerb: true, Part: 0, IsCondition: false, IsTime: false } && !_left.Contains(c.Index)))
            {
                if (p.Labels.Any(l => c.At.Contains(l.From) || c.At.Contains(l.To)) || p.Who.Any(w => c.At.Contains(w.From)) || Text.Durations.Any(d => c.At.Contains(d.From))) continue;
                var words = Words(c.At);
                // another verb of the same work («… را می‌خواند و تأیید می‌کند») says what kind of work it is
                if (Approves(c, words) || _who.PickOf(c) is not null || Telling(c.At).Count() < 2) continue;
                // what is not («پیشنهاد برنمی‌گردد»), why («چون …»), how it is («نوبت پرداخت است»), the form whose fields follow
                if (words.Any(w => w is "نمی" or "برنمی" or "نباید") || words[^1].StartsWith("نمی", StringComparison.Ordinal) || Lexicon.Negative.Contains(words[^1]) || words.Any(Lexicon.Negative.Contains) && words.Any(w => w is "لازم" or "نیازی" or "نیاز" or "مهلتی")) continue;
                if (words.SkipWhile(w => w is "و" or "هم").FirstOrDefault() is "که" or "تا" or "چون" or "یا" or "زیرا" or "بلکه" || words[^1] is "است" or "هست" or "باشد" or "باشه" or "باشند" || words.Contains("وقتی")) continue;
                if (words.Any(w => w is "فرم" or "فرمی") && (words.Any(w => w is "پر" or "تکمیل") && p.Labels.Count > 0 || words.Any(w => w is "جدا" or "جداست" or "جداگانه"))) continue;
                // «گزارش را تأیید می‌کند و پرونده را می‌بندد», with nothing after it: it is over then anyway
                if (words.Count <= 7 && words.Any(w => w is "پرونده" or "درخواست" or "کار" or "موضوع" or "فرایند") && words.Any(w => w is "بندد" or "ببندد" or "میبندد" or "بنده" or "ببنده" or "میبنده" or "مختومه" or "خاتمه" or "بسته") && p == Passages.LastOrDefault(x => x.Act is Act.Start or Act.Work or Act.Approve or Act.Notify or Act.Wait or Act.System)) continue;
                yield return c;
            }
    }

    /// <summary>Sentences said once the work has begun that are in no step and changed none («حواسمان به آبروی همکار هم باشد»): remarks, or
    /// words the rules let go by. The person is told; no model is asked for them.</summary>
    public List<string> Idle()
    {
        var idle = new List<string>();
        var begins = Passages.Where(p => p.Person || p.Act == Act.Start).SelectMany(p => p.Clauses).Where(c => c.Part == 0).Select(c => c.Sentence).DefaultIfEmpty(0).Min();
        var silent = Silent().Select(c => c.Sentence).ToHashSet();
        foreach (var sentence in Text.Clauses.Where(c => c.Part == 0 && c.Sentence > begins && !silent.Contains(c.Sentence)).GroupBy(c => c.Sentence))
        {
            var clauses = sentence.ToList();
            if (clauses.Any(c => _left.Contains(c.Index) || c.Headed || c.Key is not null || c.Title || c.IsCondition || c.IsTime)) continue;
            var said = clauses.SelectMany(c => c.At).Order().ToList();
            if (Telling(said).Count() < 3 || W(said[0]) is "فقط" or "تنها" || Text.Durations.Any(d => said.Contains(d.From)) || AmountsIn(clauses[0]).Count > 0) continue;
            bool Useful(Clause c) => Passages.Any(p => p.When?.Index == c.Index || p.Clauses.FirstOrDefault()?.Index == c.Index || p.Act is not (Act.Start or Act.Work or Act.Approve) && p.Clauses.Any(x => x.Index == c.Index)
                || p.Labels.Any(l => c.At.Contains(l.From) || c.At.Contains(l.To)) || p.Who.Any(w => c.At.Contains(w.From))) || Approves(c, Words(c.At)) || _who.PickOf(c) is not null;
            // (what no passage took at all is unread, and told as that)
            if (!clauses.Any(Useful) && clauses.Any(c => Passages.Any(p => p.Clauses.Any(x => x.Index == c.Index)))) idle.Add(Text.Raw(said));
        }
        return idle;
    }

    private void ReadBare(Clause c, int first, bool numbered, List<Aside> asides)
    {
        _who.Opening = c.Part == 0 && !Passages.Any(p => p.Act == Act.Start || (p.Person && p.Who.Count > 0));
        var words = Words(c.At);
        // «اگر تا ۵ روز نظر نداد، درخواست خودکار رد شود»، «… بدون او به مرحله بعد می‌رود»: what the case does by itself when the time is over
        if (c is { HasVerb: true, Under: { } timed0 } && !c.Decides && Overdue(timed0) && Passages.Any(p => p.Person || p.Act == Act.Start) && _who.Performers(c).Count == 0 && ByItself(c, words) is { } itself)
        {
            var over = New(Act.Escalate, c);
            over.Channel = itself;
            Timing(over, c);
            // («باید تا دو روز جواب بدهد، اگر نداد خودکار تأیید شود»: their answer is an approval)
            if (itself == "continue" && words.Any(Lexicon.Approve.Contains) && Passages.LastOrDefault(p => p.Person) is { Act: Act.Work, Labels.Count: 0, Clauses.Count: > 0 } answers && answers.Clauses[^1].At.Any(i => W(i) is "جواب" or "پاسخ" or "نظر" or "تصمیم" or "اعلام")) answers.Act = Act.Approve;
            // («باید تا سه روز پاسخ بدهد، اگر نداد درخواست رد شود»: so is this one, a yes or a no)
            if (itself == "end" && words.Contains("رد") && Passages.LastOrDefault(p => p.Person) is { Act: Act.Work, Clauses.Count: > 0 } replies && replies.Clauses[^1].At.Any(i => W(i) is "جواب" or "پاسخ") && replies.Labels.All(l => ComposerText.Norm(l.Label) is "پاسخ" or "جواب")) { replies.Act = Act.Approve; replies.Labels.Clear(); }
            Passages.Add(over);
            return;
        }
        // «اگر میزبان تا ۱۵ دقیقه تأیید نکرد نگهبان با میزبان تماس می‌گیرد»: told when it is late, to do that then; the same work is handed over to them
        if (c is { HasVerb: true, Under: { } timed2, Decides: false } && Overdue(timed2) && Passages.LastOrDefault(p => p.Person) is { Clauses.Count: > 0 } lateOne && !Impersonal(c)
            && !words.Any(w => Lexicon.Remind.Contains(w) || Lexicon.Inform.Contains(w)) && _who.Performers(c) is [{ Part: SaidActor.Subject or SaidActor.By, Actor.Kind: not ActorKinds.SameAs } whoDoes] && !lateOne.Who.Any(w => SameWho(w.Actor, whoDoes.Actor)))
        {
            var over = New(Act.Escalate, c);
            over.Toward = whoDoes.Actor;
            over.Channel = VerbNoun(c) is { } sameWork && lateOne.Words.Any(i => Same(W(i), sameWork)) || Approves(c, words) && lateOne.Act == Act.Approve ? "reassign" : "notify";
            Timing(over, c);
            Passages.Add(over);
            if (over.Channel == "notify") Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw([.. timed2.At, .. c.At]), 120)}»؛ در آن زمان به «{whoDoes.Actor.Text}» خبر داده می‌شود تا این کار را بکند، و مرحلهٔ دیرشده باز می‌ماند.");
            return;
        }
        // «رئیسش | اگه اجازه داد»: they decide
        if (c.Decides)
        {
            var decider = _who.All(c, labelled: true).FirstOrDefault();
            // «رئیس شعبه … ارجاع می‌شود؛ رئیس شعبه اگر رد کرد …»: they do already
            if (decider is not null && Passages.LastOrDefault(p => p.Person) is { } doing && doing.Who.Any(w => w.Actor.Kind == decider.Actor.Kind && w.Actor.Name == decider.Actor.Name)) { Left(c); return; }
            if (decider is not null) Passages.Add(With(New(Act.Approve, c), [decider with { Part = SaidActor.Subject }]));
            return;
        }
        var who = _who.Performers(c);
        // «… توسط ایشان درج می‌گردد»: the one just spoken of goes on
        if (who is [{ Actor: { Kind: ActorKinds.SameAs, Text: "وی" or "او" or "ایشان" } }]) who = [];
        var last = c.Part > 0 ? Went(c) : Passages.Skip(numbered ? first : 0).LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt));
        if (Exempt(c, words) is { } exempt) { Passages.Add(exempt); return; }
        // «… معلوم می‌کند | مشتری همراه‌بانک دارد یا نه»: what whoever it is finds, whoever it is about
        if (last is { Act: Act.Start or Act.Work or Act.Approve, Clauses.Count: > 0 } asked && asked.Clauses[^1].Index == c.Index - 1 && asked.Clauses[^1].Sentence == c.Sentence && words.Count is >= 3 and <= 12 && words[^1] is "نه" or "خیر" && words[^2] == "یا"
            && asked.Clauses[^1].At.TakeLast(4).Any(i => Asks.Contains(W(i)))
            && c.At.SkipLast(2).SkipWhile(i => W(i) is "که" or "ایا" or "ببیند" or "ببینه" or "ببینند" or "ببینن" or "بگوید" or "بگه" or "بگن" or "و" or "این" or "اینکه").ToList() is { Count: > 1 } question)
        {
            asked.Labels.Add(new SaidLabel(LabelReader.Question(Text, question), [], null, false, question[0], question[^1], YesNo: true));
            asked.Clauses.Add(c);
            return;
        }
        // «قرارداد را تنظیم می‌کند | و فایل آن را بارگذاری می‌کند | ، فقط اگر مبلغ …»: a condition said last is of all they do in the sentence
        if (c.Under is { } trailing && trailing.At.Count > 0 && c.At.Count > 0 && trailing.At[0] > c.At[^1] && who.Count == 0 && last is { When: null, Otherwise: false, Person: true, Clauses.Count: > 0 } && last.Clauses[^1].Index == c.Index - 1 && last.Clauses[^1].Sentence == c.Sentence && last.Act != Act.Start) last.When = trailing;
        // «درخواست بسته می‌شود | و به کارمند اطلاع داده می‌شود»: told too
        if (c.Under is not null && who.Count == 0 && Passages.LastOrDefault(p => c.Part == 0 || p.When == c.Under) is { Act: Act.Reject } closed && closed.When == c.Under && Notice(c, words, who) is { Toward: not null } also0) { Passages.Add(also0); return; }
        // «… به متقاضی برمی‌گردد | تا تاریخ را تغییر دهد | و دوباره بفرستد»: all of it is the return
        if (c.Under is not null && Passages.LastOrDefault(p => c.Part == 0 || p.When == c.Under) is { Act: Act.Reject } returned && returned.When == c.Under && who.Count == 0) { returned.Clauses.Add(c); if (returned.Back == "continue" && Back(c.At) is "initiator" or "previous") returned.Back = Back(c.At); return; }
        // «برگرده | کارشناس منابع انسانی درستش کنه»: back to whoever does that
        if (c.Under is not null && Passages.LastOrDefault() is { Act: Act.Reject, Back: "initiator" or "previous" } sentBack && sentBack.When == c.Under && who is [{ Part: SaidActor.Subject } fixer] && words.Any(w => Lexicon.Correct.Contains(w) || w is "درست" or "کامل"))
        {
            sentBack.Clauses.Add(c);
            if (fixer.Actor.Kind == ActorKinds.Initiator) sentBack.Back = "initiator";
            else if (Passages.Any(p => p.Person && p.Who.Any(w => SameWho(w.Actor, fixer.Actor)))) sentBack.Back = "previous";
            return;
        }
        // «کار همان‌جا تمام نشود؛ برود پیش خود نویسنده که اصلاحش کند»
        if (Passages.LastOrDefault(p => c.Part == 0 || p.Clauses.Count > 0 && p.Clauses[^1].Part == c.Part) is { Act: Act.Reject, Back: "continue", Clauses.Count: > 0 } soft && soft.Clauses[^1].Part == c.Part && c.Sentence - soft.Clauses[^1].Sentence is 0 or 1 && c.Under is null
            && (Back(c.At) is "initiator" or "previous" || words.Any(w => w is "برود" or "بره" or "رود" or "برگردد" or "میره") && words.Any(Lexicon.Correct.Contains)))
        {
            soft.Back = Back(c.At) ?? "initiator";
            soft.Clauses.Add(c);
            return;
        }
        // «با سلام و احترام»، «پیشاپیش سپاسگزارم»، «این بخشنامه جایگزین بخشنامهٔ سال گذشته است»، «نتایج مبنای پاداش خواهد بود»
        if (Says(c, words, who)) { Left(c); _nothing.Add(c.Index); return; }
        // «اگر وام فعال داشت درخواست رد شود»: it ends there, by what was found and nobody's word
        if (who.Count == 0 && c is { HasVerb: true, Part: 0 } && (c.Under is { IsCondition: true } found0 && !Refused(found0) && !Approved(found0) || c is { Under: null, Otherwise: true }) && c.At.Count <= 10 && (c.At.Count <= 3 && words[0] is "رد" or "مردود" || words.Any(w => w is "درخواست" or "پرونده" or "طرح" or "پروژه" or "پیشنهاد" or "تقاضا" or "شکایت" or "وام" or "موضوع"))
            && words.FindIndex(w => w is "رد" or "مردود") is >= 0 and var no1 && words.Skip(no1 + 1).All(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w)) && words[^1] is "شود" or "میشود" or "بشود" or "شه" or "میشه" or "بشه" or "است" or "گردد" or "میگردد") { Passages.Add(New(Act.End, c)); return; }
        // «… وگرنه فقط ثبت شود»: nothing is done with it
        if (who.Count == 0 && last is not null && c is { HasVerb: true, Part: 0 } && c.At.Count <= 6 && words.SkipWhile(w => w is "و" or "ولی" or "اما").FirstOrDefault() is "فقط" or "تنها" or "صرفا" && VerbNoun(c) is "ثبت" or "ذخیره" or "بایگانی" or "نگهداری" or "نگه" && !LabelReader.Said(Text, c, who).Any()) { Left(c); _nothing.Add(c.Index); return; }
        // «پاسخ برای مشتری پیامک شود و پرونده بسته شود»: it is over then anyway; what is filed away is the case itself, which stays where it is
        if (who.Count == 0 && last is not null && c is { HasVerb: true, Under: null, Otherwise: false, Part: 0, IsTime: false } && c.At.Count <= 9 && words.Any(w => w is "پرونده" or "درخواست" or "کار" or "موضوع" or "فرایند" or "روال" or "شکایت" or "قرارداد" or "گزارش" or "فرم" or "سند" or "مدارک") && Back(c.At) == "end"
            // («کار که تمام شد به کارمند خبر بده»: that is when; «مخالفت او به معنی پایان کار است»: what a refusal does)
            && !words.Any(w => Lexicon.Refusal.Contains(w) || w is "که" or "خبر" or "اطلاع" or "پیامک" or "ایمیل" or "پیام" or "اعلان" or "اعلام" or "مطلع" or "باخبر" or "یاداوری"))
        {
            if (words.Any(w => w is "بایگانی" or "آرشیو" or "ارشیو")) Remarks.Add($"برای «{Text.Raw(c.At).Trim(' ', 'و')}» مرحلهٔ جدایی گذاشته نشد: پرونده با همهٔ اطلاعات و مدارکش در سامانه می‌ماند. اگر بایگانی کارِ کسی است، بگویید چه کسی.");
            Left(c);
            _nothing.Add(c.Index);
            return;
        }
        // «صلاحیت پیمانکارها پیش‌تر تأیید شده است»، «شیوه‌نامه را اداره بازرسی نوشته است»: how things are, not what is done
        if (c.HasVerb && words.Count > 2 && words[^1] is "است" or "اند" or "بوده" && Lexicon.Done.Contains(words[^2]) && c.Under is null) { Left(c); return; }
        if (c.HasVerb && c.Under is null && words.Any(Lexicon.Background.Contains) && !words.Contains("باید")) { Left(c); return; }
        // «بقیه این را لازم ندارند»
        if (c.HasVerb && who.Count == 0 && words.SkipWhile(w => w is "و" or "ولی" or "اما").FirstOrDefault() is "بقیه" or "سایر" or "باقی" && words.Any(w => w is "لازم" or "نیاز" or "نیازی") && words.Any(Lexicon.Negative.Contains)) { Left(c); return; }
        // «این موارد به این فرایند ارتباطی ندارند»، «برای مرحله‌های دیگر فعلاً مهلتی نمی‌گذاریم»: what is not
        if (c.HasVerb && c.Under is null && who.Count == 0 && (Lexicon.Negative.Contains(words[^1]) || words.Count > 1 && words[^2] == "نمی" || words[^1].StartsWith("نمی", StringComparison.Ordinal))
            && (words.Zip(words.Skip(1)).Any(w => w is ("این", "فرایند" or "روال" or "کار")) || words.Any(w => w is "مهلتی" or "مهلت" or "ارتباطی" or "ربطی") || words.Any(w => w is "دیگر" or "دیگری") && words.Any(w => w is "مجوز" or "مجوزی" or "تایید" or "تاییدی"))
            && !Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Contains(d.From))) { Left(c); return; }
        // «کمیته سه‌شنبه‌ها جلسه دارد»
        if (c.HasVerb && words[^1] is "دارد" or "دارند" or "هست" or "هستند" && !words.Contains("چه") && !SaysWork(c) && !c.Decides && !Text.Durations.Any(d => c.At.Contains(d.From)) && c.Under is null && _who.PickOf(c) is null && !LabelReader.Said(Text, c, who).Any() && !words.Any(w => Lexicon.Approve.Contains(w) || Lexicon.Inform.Contains(w) || Lexicon.Waiting.Contains(w))) { Left(c); return; }
        // «می‌خواهم فرایند پرداخت حق مأموریت اتوماتیک شود»: what is wanted of the whole, before anybody does anything
        if (Wishes(c, words)) { Left(c); return; }
        // «ردیف‌های ۳ و ۴ هم‌زمان انجام می‌شوند»
        if (c.Together && Text.StagesAt(c.At) is { Count: >= 2 } rows && Passages.Where(p => p.Person && p.Clauses.Any(x => rows.Contains(x.Stage))).ToList() is { Count: >= 2 } those0)
        {
            foreach (var p in those0) p.Together = true;
            Left(c);
            return;
        }
        // «دو کار هم‌زمان پیش می‌رود. میز خدمت … و کارشناس …»: what the next sentence says
        if (c.Together && _who.All(c).Count == 0 && words.Any(w => w is "دو" or "سه" or "چند") && c.HasVerb)
        {
            Left(c);
            foreach (var p in Passages.Where(p => p.Together && p.Clauses.Count > 0 && p.Clauses[^1].Sentence == c.Sentence && !p.Clauses.Any(x => x.At.Any(i => Text.Starts(i, Lexicon.Together) > 0)))) p.Together = false;
            // «۳) این دو تا با هم جلو برود:» over «۳-۱)»، «۳-۲)»: its parts
            if (c.Title && Text.Clauses.FirstOrDefault(x => x.Stage == c.Stage + 1) is { Together: true }) return;
            // «این دو هم‌زمان کار می‌کنند»: what was just said
            if (Enumerable.Range(1, words.Count - 1).FirstOrDefault(k => words[k] is "دو" or "سه" && words[k - 1] is "این" or "هر" or "ان" && !(words[k - 1] == "ان" && k > 1 && words[k - 2] == "از") && !(k + 1 < words.Count && words[k + 1] is "حالت" or "صورت" or "مورد"), -1) is > 0 and var both)
            {
                foreach (var p in Passages.Where(p => p.Person).TakeLast(words[both] == "سه" ? 3 : 2)) p.Together = true;
                foreach (var x in Text.Clauses.Where(x => x.Sentence == c.Sentence && x.Index > c.Index)) x.Together = false;
                return;
            }
            if (!Text.Clauses.Any(x => x.Sentence == c.Sentence && x.Index > c.Index && _who.Performers(x).Count > 0))
            {
                var due = words.Contains("سه") ? 3 : words.Contains("چهار") ? 4 : 2;
                foreach (var next in Text.Clauses.Where(x => x.Index > c.Index && x.Sentence > c.Sentence && x.Sentence <= c.Sentence + 6 && x.Stage == c.Stage && x.Part == c.Part).GroupBy(x => x.Sentence))
                {
                    if (due <= 0) break;
                    due -= next.Where(x => !x.IsCondition && !x.IsTime).Sum(x => _who.Performers(x).Count);
                    foreach (var x in next) x.Together = true;
                }
            }
            return;
        }
        // «اگر صلاحیت شرکت رد شده باشد …» over «نتیجهٔ بررسی صلاحیت (تأیید شد، رد شد)»: a choice entered before, nobody's «no»
        if (c.Under is { } chosen && Refused(chosen) && !Late(chosen) && chosen.At.Count > 3 && ConditionReader.Read(this, chosen, [.. Passages.SelectMany(p => p.Labels).Where(l => l.Options.Count >= 2)]) is { OnOutcome: false, Fact: null })
        {
            if (who.Count == 0 && Back(c.At) == "end") { Passages.Add(New(Act.End, c)); return; }
            if (Notice(c, words, who) is { } told1) { Passages.Add(told1); return; }
        }
        // «… تطبیق می‌دهد و اگر مغایرتی دید آن را در شرح مغایرت می‌نویسد»: a place for it, filled when there is something to say
        if (c.Under is { } seen && who.Count == 0 && c.HasVerb && last is { Act: Act.Work or Act.Approve, Who.Count: > 0, Clauses.Count: > 0 } writes && writes.Clauses[^1].Sentence == c.Sentence && writes.When != seen
            && (Words(seen.At).Any(w => Lexicon.Findings.Contains(w) || w is "دید" or "بیند" or "ببیند" or "یافت" or "داشت") || writes.Labels.Any(l => l.YesNo) && Words(seen.At).All(w => w is "اگر" or "و" or "که" or "بود" or "باشد" or "باشه" or "هست" or "داره" or "دارد" or "داشت" or "شد")) && !seen.At.Any(i => Text.Tokens[i].Number) && Back(c.At) is null && LabelReader.Said(Text, c, who).ToList() is { Count: > 0 } noted)
        {
            writes.Labels.AddRange(noted.Select(l => l with { Optional = true }));
            writes.Clauses.Add(c);
            Left(seen);
            return;
        }
        // «اگر تا ۲ روز تأیید نکرد به رئیس شعبه اطلاع بده»: no refusal
        if (c.Under is { } waited && Late(waited) && Text.Durations.Any(d => waited.At.Contains(d.From)) && Remind(c) is { } unanswered) { Passages.Add(unanswered); return; }
        // «اگر رئیس درخواست را ناقص بداند، مشتری باید آن را اصلاح کند»: that is a return to them
        if (c.Under is { } wanting && Refused(wanting) && who.Any(w => w.Actor.Kind == ActorKinds.Initiator) && words.Any(Lexicon.Correct.Contains)) { var p = New(Act.Reject, c); p.Back = "initiator"; Passages.Add(p); return; }
        if (c.Under is { } refused && Refused(refused) && who.Count == 0 && (words.Any(Lexicon.Negative.Contains) || words.Contains("نمی")) && Back(c.At) is null) { Left(c); return; }
        // «گزارش‌دهنده تأیید می‌کند که سامانه وصل شده؛ اگر وصل نشده بود برگردد به میز خدمت»: that approval's «no»
        if (c.Under is { } u && (Refused(u) || (last?.Act == Act.Approve && Words(u.At).Any(Lexicon.Negative.Contains) || Words(u.At).Contains("نشده") && last?.Act == Act.Approve)) && Rejection(c, who) is { } reject) { Passages.Add(reject); return; }
        // «اگر اتاق در آن ساعت پر بود، درخواست برگردد به خود متقاضی»: coming back is a «no», whatever was found
        if (c.Under is { } found && Passages.LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt or Act.Notify)) is { Person: true } && c.HasVerb && Back(c.At) is "initiator" or "previous" && Comes(c) && Rejection(c, who) is { Back: "initiator" or "previous" } sent) { Passages.Add(sent); return; }
        // «در هر سه حالت، پیشنهادی که تصویب نشود برای اصلاح به پیشنهاددهنده برمی‌گردد»
        if (c.Under is null && c.HasVerb && Comes(c) && c.At.FindIndex(i => W(i) == "که") is > 0 and var those && words.Skip(those).Take(6).Any(w => Lexicon.Negative.Contains(w)) && words.Skip(those).Take(6).Any(w => Lexicon.Approve.Contains(w) || w is "پذیرفته"))
        {
            var p = New(Act.Reject, c);
            p.Back = Back(c.At) ?? "initiator";
            p.Everywhere = words.Any(w => w is "هر" or "همه" or "هردو");
            if (p.Everywhere) p.Since = words.Contains("سه") ? 3 : words.Any(w => w is "دو" or "هردو") ? 2 : null;
            Passages.Add(p);
            return;
        }
        // «اگر امتیاز کمتر از ۳ بود | قرارداد تمدید نمی‌شود»: what the case is for does not happen
        if (c is { HasVerb: true } && (c.Under is not null || c.Otherwise) && who.Count == 0 && words.Count is >= 2 and <= 7 && (words[^1] is "نمیشود" or "نشود" or "نمیگردد" or "نمیشه" or "نشه" || words[^2] == "نمی" && words[^1] is "شود" or "گردد" or "شه")
            // (a step that is left out is no end: «این مرحله انجام نمی‌شود»)
            && !words.Any(w => w is "مرحله" or "گام" or "بخش" or "کار" or "اقدام" or "فرم")
            && words.FirstOrDefault(w => Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w) || Lexicon.Approve.Contains(w) || w is "تمدید" or "انجام" or "پذیرفته") is { } none
            && (none is "انجام" or "پذیرفته" || Lexicon.Approve.Contains(none) || Text.Clauses.Any(x => x.Part == 0 && x.Sentence <= 2 && x.Index < c.Index && x.At.Any(i => ProcessText.SameWord(W(i), none))))) { Passages.Add(New(Act.End, c)); return; }
        // «تأیید نهایی می‌کند | یا برای اصلاح برمی‌گرداند»: that approval's «no»
        if (c is { HasVerb: true, Under: null, Otherwise: false } && who.All(w => w.Part is SaidActor.Toward) && W(c.At[0]) == "یا" && last is { Act: Act.Approve, Clauses.Count: > 0 } either && either.Clauses[^1].Sentence == c.Sentence && words.Any(w => w is "برمیگرداند" or "برگرداند" or "برمیگردد" or "برگردد" or "برمیگرده" or "برگرده" or "برمیگردونه" or "برگردونه" or "برمی" or "عودت" or "بازگرداند"))
        {
            var no0 = New(Act.Reject, c);
            no0.Back = Back(c.At) == "previous" ? "previous" : "initiator";
            Passages.Add(no0);
            return;
        }
        // «و با رد او پرونده بسته می‌شود»
        if (who.Count == 0 && words.Any(Lexicon.Refusal.Contains) && !words.Contains("تایید") && Back(c.At) is { } back) { var p = New(Act.Reject, c); p.Back = back; Passages.Add(p); return; }
        // «اگر انجام نشد، در پایان مهلت به … یادآوری می‌شود»
        if (c.Under is { } late && (Late(late) || words.Contains("مهلت")) && Remind(c) is { } escalate) { Passages.Add(escalate); return; }
        if (c.Under is null && c.At.FindIndex(i => Text.Starts(i, Passed) > 0) is > 0 and var after && W(c.At[after - 1]) is "انقضای" or "انقضا" or "پایان" or "اتمام" or "گذشت" or "گذشتن" && c.At.Take(after).Any(i => W(i) is "با" or "پس" or "بعد" or "در" or "صورت")
            && (last is not null || Passages.Any(p => p.Person)) && words.Any(w => Lexicon.Inform.Contains(w) || w is "ارجاع" or "یاداوری") && Remind(c) is { } gone) { Passages.Add(gone); return; }
        // «… به اداره بازرسی اطلاع داده شده و رسیدگی خاتمه می‌یابد»
        if ((c.Under is not null || c.Otherwise) && who.Count == 0 && Back(c.At) == "end")
        {
            // «فقط یه پیام بره براش که ظرفیت پره و تموم»: told, and over
            if (words.Any(Lexicon.Inform.Contains) && c.At.FindLastIndex(i => W(i) == "و") is > 2 and var over && over >= c.At.Count - 5 && c.With([.. c.At.Take(over)]) is var told0 && Notice(told0, Words(told0.At), who) is { Toward: not null } bye) Passages.Add(bye);
            Passages.Add(New(Act.End, c));
            return;
        }
        // «هر مرحله حداکثر ۲ روز کاری مهلت دارد»: read with the deadlines
        if (who.Count == 0 && Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && d.Scope != SaidDuration.Step && c.At.Contains(d.From))) { Left(c); return; }
        if (Notice(c, words, who) is { } notify)
        {
            // «دو روز بعد نتیجه به متقاضی ایمیل می‌شود»: the wait is a step before it
            if (last is not null && last.Act != Act.Wait && Text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Wait && c.At.Contains(d.From) && c.At.IndexOf(d.From) < 6 && Enumerable.Range(d.To + 1, 1).Any(i => W(i) is "بعد" or "پس")) is { } after1)
            {
                var wait1 = New(Act.Wait, c);
                wait1.Clauses.Clear();
                wait1.Pause = after1.Iso;
                Passages.Add(wait1);
            }
            Passages.Add(notify);
            // «هم به کارمند و هم به مدیر مستقیم او»: one for each
            foreach (var other in _who.All(c).Where(a => a.Part == SaidActor.Toward).Skip(1))
            {
                var also = New(Act.Notify, c);
                (also.Toward, also.Channel, also.Message) = (other.Actor, notify.Channel, notify.Message);
                Passages.Add(also);
            }
            return;
        }
        if (Pause(c, words, who) is { } wait)
        {
            Passages.Add(wait);
            // «دسترسی را باز می‌کند | و ۳۰ روز بعد دسترسی را می‌بندد»: what is done then is a step after it
            if (Then(c, words) is not { } then) return;
            wait.Clauses.Clear();
            ReadBare(then, first, numbered, asides);
            return;
        }
        // «این یکی فرم جدا نمی‌خواهد | و در همان فرم اول بیاید»: where a step's fields are anyway
        if (who.Count == 0 && c is { HasVerb: true, Under: null } && last is { Person: true } entered && words.IndexOf("فرم") is >= 0 and var formAt
            && (words.Skip(formAt).Any(w => w is "جدا" or "جداگانه" or "مجزا") && (words.Any(Lexicon.Negative.Contains) || words.Any(w => w is "نمی" || w.StartsWith("نمی", StringComparison.Ordinal)))
                || formAt > 0 && words[formAt - 1] is "همان" or "همین" && words[^1] is "بیاید" or "بیاد" or "باشد" or "باشه" or "بیایند" or "بماند" && !words.Any(Lexicon.Work.Contains)))
        {
            entered.OwnForm = false;
            Left(c);
            return;
        }
        if ((last is not null || c.At.Any(i => Text.StageAt(i) is not null)) && OnlyDeadline(c, who)) { _deadlines.Add((c, who)); Left(c); return; }
        if (asides.Count == 0 && DueLater(c, words, who)) { _deadlines.Add((c, who)); Left(c); return; }

        // «وگرنه این مرحله انجام نمی‌شود»: said already
        if (who.Count == 0 && (words.Any(Lexicon.Negative.Contains) || (words.Count > 2 && words[^2] == "نمی")) && words.Contains("انجام") && words.Contains("این")) { Left(c); return; }
        if (last is { Act: Act.Approve or Act.Work, Who.Count: > 0 } && who.Count == 0 && W(c.At[0]) is "که" or "یا" && c.HasVerb && last.Clauses.Count > 0 && last.Clauses[^1].Sentence == c.Sentence
            && last.Clauses.Any(x => Words(x.At).Any(Lexicon.Decide.Contains)) && (W(c.At[0]) == "یا" || Text.Clauses.Any(x => x.Index == c.Index + 1 && x.Sentence == c.Sentence && x.At.Count > 1 && W(x.At[0]) == "یا")))
        {
            if (last.Labels.FindIndex(l => l.Label.StartsWith("تصمیم", StringComparison.Ordinal)) is var made && made < 0)
            {
                last.Labels.Add(new SaidLabel("تصمیم " + Called(last.Who[0].Actor), [], null, false, c.At[0], c.At[^1]));
                made = last.Labels.Count - 1;
                last.Act = Act.Work;
            }
            var option = c.At.Skip(1).ToList();
            // (what is decided about is said once: «که وسیله | به خیریه داده شود»)
            if (W(c.At[0]) == "که" && option.FindIndex(i => W(i) is "به" or "در" or "از") is > 0 and <= 3 and var past) option = option.Skip(past).ToList();
            last.Labels[made] = last.Labels[made] with { Options = [.. last.Labels[made].Options, Text.Raw(option)] };
            last.Clauses.Add(c);
            return;
        }
        // «نتیجهٔ رسیدگی را ثبت می‌کند | که یکی از این سه حالت است: …»: the choices of what was just entered
        if (last is { Labels.Count: > 0 } && c.At.Any(i => W(i) is "حالت" or "حالات" or "گزینه" or "مورد" or "زیر") && words.Contains("یکی") && c.At.FindIndex(1, i => Text.Tokens[i].Colon) is > 0 and var list0 && LabelReader.Options(Text, [.. c.At.Skip(list0)]) is { Count: >= 2 } choices)
        {
            last.Labels[^1] = last.Labels[^1] with { Options = choices };
            last.Clauses.Add(c);
            return;
        }
        // «… و شدت نشتی رو بزنه | کم، متوسط یا زیاد»: the choices, said after the verb
        if (!c.HasVerb && who.Count == 0 && c.Under is null && words.Contains("یا") && last is { Labels: [.., { Options.Count: 0, YesNo: false } open], Clauses.Count: > 0 } && last.Clauses[^1].Index == c.Index - 1 && last.Clauses[^1].Sentence == c.Sentence && last.Clauses[^1].At.Contains(open.To)
            && LabelReader.Options(Text, c.At) is { Count: >= 2 } said2 && said2.All(o => ComposerText.Words(o) is { Length: <= 3 } x && !Lexicon.Data.Contains(x[0])))
        {
            last.Labels[^1] = open with { Options = said2 };
            last.Clauses.Add(c);
            return;
        }
        // «هر همکاری نشتی دید ثبت کنه، فقط محل نشتی و یه عکس کافیه»: what is entered
        if (who.Count == 0 && c.Under is null && last is { Act: Act.Work or Act.Start, Who: [{ Actor.Kind: ActorKinds.Initiator }, ..], Labels.Count: 0, Clauses.Count: > 0 } asks0 && c.Sentence - asks0.Clauses[^1].Sentence is 0 or 1 && c.HasVerb && (words[^1] is "کافیه" or "بسه" or "لازمه" || words.Count > 1 && words[^1] is "است" or "هست" && words[^2] is "کافی" or "لازم" or "بس")
            && LabelReader.List(Text, c.At.SkipWhile(i => W(i) is "فقط" or "تنها" or "همین").TakeWhile(i => W(i) is not ("کافیه" or "بسه" or "لازمه" or "کافی" or "لازم" or "بس")).ToList()) is { Count: > 0 } enough && enough.Any(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])))
        {
            asks0.Labels.AddRange(enough);
            asks0.Clauses.Add(c);
            return;
        }
        // «۱۵ روز صبر می‌کنیم | تا رزومه‌ها برسد»: what for
        if (last is { Act: Act.Wait or Act.Notify } && who.Count == 0 && W(c.At[0]) is "تا" or "که" or "شاید" or "بلکه"
            || last is { Act: Act.Wait, Clauses.Count: > 0 } && W(c.At[0]) == "تا" && last.Clauses[^1].Sentence == c.Sentence) { last!.Clauses.Add(c); return; }
        // «هیچ‌کدام منتظر دیگری نماند»، «معطل هم نمانند»
        if (words.Any(w => w is "منتظر" or "معطل") && (words.Any(Lexicon.Negative.Contains) || words.Contains("نمی") || words[^1] is "نمانند" or "نمونن" or "نباشند") && !Text.Durations.Any(d => c.At.Contains(d.From))) { Left(c); return; }
        // «تا هر دو تمام نشود | کار جلو نمی‌رود»: that is what together means
        if (who.Count == 0 && c.HasVerb && c.Under is null && !c.Otherwise && (W(c.At[0]) == "تا" && words.Any(w => w is "هر" or "هردو") && words.Any(Lexicon.Negative.Contains) || words.Contains("جلو") && words.Contains("نمی"))) { Left(c); return; }

        var approve = Approves(c, words);
        // («موافقت رئیس شعبه کافی است مگر …، که سرپرستی هم باید امضا کند»: after somebody's approval, a second one)
        approve |= last is { Act: Act.Approve } && c.HasVerb && words.Any(w => w is "هم" or "نیز") && words.Contains("امضا") && words[^1] is "کند" or "میکند" or "بکند" or "کنند" or "میکنند" or "نماید" or "کنه" or "میکنه" && !words.Contains("را");
        if (who.Count == 0 && c.HasVerb && c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0).Take(2).Select(W).ToList() is ["یکی", var after0] && !words.Contains("نمی") && after0 is not ("از" or "هم" or "این" or "ان" or "که" or "یکی") && !Lexicon.Negative.Contains(words[^1]))
        {
            var unknown = New(approve ? Act.Approve : Act.Work, c);
            unknown.Nobody = true;
            unknown.Labels.AddRange(LabelReader.Said(Text, c, who));
            Passages.Add(unknown);
            return;
        }
        // («اگر … بیشتر از ۱۰۰ میلیون تومان بود، دو ضامن لازم است»: whom whoever starts has to bring does nothing here)
        if (who.Count > 0 && who.All(w => Backing.Contains(W(w.From))) && Demanded(c, words)) return;
        if (who.Count == 0)
        {
            // «اگر حرفی هست | توی توضیحات می‌نویسد»: room for a remark
            if (last is { Act: Act.Work or Act.Approve or Act.Start, Clauses.Count: > 0 } remarks && c is { HasVerb: true, Under: { } any0 } && c.Sentence == remarks.Clauses[^1].Sentence && any0.At.Count <= 6 && any0.At.Any(i => W(i) is "حرفی" or "چیزی" or "نکته" or "نکتهای" or "توضیحی" or "موردی" or "حرف")
                && c.At.Any(i => W(i) is "توضیحات" or "ملاحظات" or "یادداشت") && (Lexicon.Enter.Contains(VerbNoun(c) ?? "") || c.At.Any(i => W(i) is "نویسد" or "بنویسد" or "مینویسد" or "بنویسه" or "مینویسه")))
            {
                var at0 = c.At.First(i => W(i) is "توضیحات" or "ملاحظات" or "یادداشت");
                if (!remarks.Labels.Any(l => ComposerText.Norm(l.Label) == W(at0))) remarks.Labels.Add(new SaidLabel(Text.Raw(at0, at0), [], null, true, at0, at0));
                remarks.Clauses.Add(c);
                Left(any0);
                return;
            }
            // «اگر علت سرقت بود، | تصویر گزارش پلیس هم الزامی باشد»، «برای سفر خارجی شماره پاسپورت هم لازم است»
            if (Demanded(c, words)) return;
            // «دو روز صبر کنیم | تراکنش‌های تو راه بشینه»: what it is waited for, nobody's work
            if (last is { Act: Act.Wait, Clauses.Count: > 0 } && last.Clauses[^1].Sentence == c.Sentence && c is { HasVerb: true, Under: null, Otherwise: false } && !words.Contains("را") && !Impersonal(c) && words[0] is not ("و" or "بعد" or "سپس" or "بعدش") && !(VerbNoun(c) is { } deed3 && (Lexicon.Work.Contains(deed3) || Lexicon.WorkToo.Contains(deed3) || Lexicon.Approve.Contains(deed3) || Lexicon.Enter.Contains(deed3))))
            {
                last.Clauses.Add(c);
                return;
            }
            // «دسترسی را باز می‌کند و ۳۰ روز بعد | دسترسی را می‌بندد»، «سه روز صبر می‌کند | و بعد نتیجه را ثبت می‌کند»: once the time is over, whoever did what was before it
            if (last is { Act: Act.Wait } && c is { HasVerb: true, Under: null, Otherwise: false, IsTime: false } && !words.Any(Lexicon.Negative.Contains) && !words.Contains("نمی") && c.At.Count(i => Text.Starts(i, Lexicon.Leads) == 0) >= 2
                && (Back(c.At) is null || words.Contains("را") && !words.Any(w => w is "پرونده" or "درخواست" or "کار" or "موضوع" or "فرایند" or "روال" or "تیکت" or "شکایت")))
            {
                var then3 = New(approve ? Act.Approve : Act.Work, c);
                if (!Impersonal(c) && Passages.LastOrDefault(p => (p.Person || p.Act == Act.Start) && p.Who.Count > 0) is { } did)
                    then3.Who.Add(new SaidActor(new PlanActor { Text = did.Who[^1].Actor.Text, Kind = did.Act == Act.Start || did.Who[^1].Actor.Kind == ActorKinds.Initiator ? ActorKinds.Initiator : ActorKinds.SameAs }, did.Who[^1].From, did.Who[^1].To, SaidActor.Subject));
                else then3.Nobody = true;
                then3.Labels.AddRange(LabelReader.Said(Text, c, who));
                Passages.Add(then3);
                return;
            }
            // «اگر مرخصی استعلاجی بود | گواهی پزشک را هم پیوست می‌کند»: more of what the request says, then only
            if (last is { Clauses.Count: > 0, Conditional: false } asks1 && Passages.FirstOrDefault(p => p.Person || p.Act == Act.Start) == asks1 && c is { HasVerb: true, Under: { } only1 } && !c.Otherwise && !Refused(only1) && !Approved(only1) && !Late(only1) && c.Sentence - asks1.Clauses[^1].Sentence is 0 or 1 && !Impersonal(c)
                && Lexicon.Enter.Contains(VerbNoun(c) ?? "") && words.Any(w => w is "هم" or "نیز" or "پیوست" or "ضمیمه" or "بارگذاری") && LabelReader.Said(Text, c, asks1.Who).ToList() is { Count: > 0 } then1)
            {
                asks1.Labels.AddRange(then1.Where(l => !asks1.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))).Select(l => l with { Optional = true }));
                asks1.Clauses.Add(c);
                Left(only1);
                foreach (var l in then1) _only.Add((asks1, l.Label, only1));
                return;
            }
            // «نتیجه (مناسب، نامناسب) را ثبت می‌کند و اگر نامناسب بود | دلیل آن را می‌نویسد»: more of the same form, then only
            if (last is { Act: Act.Start or Act.Work, Clauses.Count: > 0, Labels.Count: > 0 } same1 && c is { HasVerb: true, Otherwise: false, Under: { } when2 } && c.Sentence - same1.Clauses[^1].Sentence is 0 or 1 && !Impersonal(c)
                && (Lexicon.Enter.Contains(VerbNoun(c) ?? "") || c.At.Any(i => W(i) is "نویسد" or "بنویسد" or "مینویسد" or "نویسه" or "بنویسه" or "مینویسه")) && Compared(when2, same1.Labels) is not null && LabelReader.Said(Text, c, same1.Who).ToList() is { Count: > 0 } asked2
                // (what comes otherwise is another way of a decision)
                && !Text.Clauses.Any(x => x.Index > c.Index && x.Sentence - c.Sentence <= 1 && (x.Otherwise || x.IsCondition && Compared(x, same1.Labels)?.Field == Compared(when2, same1.Labels)?.Field)))
            {
                same1.Labels.AddRange(asked2.Where(l => !same1.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                same1.Clauses.Add(c);
                Left(when2);
                foreach (var l in asked2) _only.Add((same1, l.Label, when2));
                return;
            }
            // «… و بنویسه | کدوم رستوران بود | و چقدر شد»: what is asked is what is written
            if (last is { Act: Act.Work or Act.Approve or Act.Start, Clauses.Count: > 0 } answers && c.Sentence == answers.Clauses[^1].Sentence && (answers.Clauses.Where(x => x.Sentence == c.Sentence).Any(x => x.At.TakeLast(2).Any(i => Asks.Contains(W(i)))) || answers == _answers)
                && c.At.Any(i => W(i) is "چقدر" or "چقدره" or "چقد" or "کدام" or "چند" or "چیه" or "چیست" or "کجاست" or "کجاس" or "چنده" or "چندتا" or "چندتاست" or "چندتاس" || W(i) is "کی" && Lexicon.Data.Contains(W(c.At[0])) || W(i) == "چه" && c.At.Contains(i + 1) && W(i + 1) is "تاریخی" or "روزی" or "زمانی" or "ساعتی" or "کاری" or "منظوری") && SpokenText.Questions(Text, c.At[0], c.At[^1]) is { Count: > 0 } answered)
            {
                answers.Labels.AddRange(answered.Select(l => new SaidLabel(l, [], null, false, c.At[0], c.At[^1])));
                answers.Clauses.Add(c);
                _answers = answers;
                return;
            }
            if (last is { Act: Act.Start or Act.Work, Clauses.Count: > 0 } filled && filled.Clauses[^1] is var fills && fills.Index == c.Index - 1
                && (filled.Labels.Count == 0 && fills.HasVerb && VerbNoun(fills) is "پر" or "تکمیل" or "ثبت" or "وارد" && Text.Tokens[c.At[0]].Before.AsSpan().IndexOfAny("؛;:") >= 0
                    // «… که از فهرست شعب انتخاب می‌کند | ، تاریخ فیلم‌برداری و تعداد عوامل»: the list goes on
                    || filled.Labels.Count > 0 && !c.HasVerb && c.Sentence == fills.Sentence && Text.Tokens[c.At[0]].Comma && Lexicon.IsData(words)
                    // «معاون شعبه درخواست می‌زنه | تاریخ و ساعت شروع و ساعت پایان و دلیلش»
                    || filled.Labels.Count == 0 && fills.HasVerb && !c.HasVerb && c.Under is null && c.Sentence == fills.Sentence && Lexicon.Data.Contains(words[0]) && fills.At.Any(i => W(i) is "درخواست" or "فرم" or "تقاضا")
                        && LabelReader.List(Text, c.At) is { Count: >= 2 } told2 && told2.All(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])))
                && LabelReader.Items(Text, c.At) is { Count: > 0 } listed)
            {
                filled.Labels.AddRange(listed);
                filled.Clauses.Add(c);
                return;
            }
            if (Introduces(c)) { Left(c); return; }
            // «هر کسی … بنویسد | برای چه کاری می‌خواهد»: the answer to that is what is entered
            if (last is { Clauses.Count: > 0 } && c.Sentence == last.Clauses[^1].Sentence && Lexicon.Enter.Contains(Lexicon.Read(W(last.Clauses[^1].At[^1]))) && c.At.Take(3).Any(i => W(i) is "چه" or "چرا" or "کجا" or "چند" or "چقدر" or "کی"))
            {
                last.Labels.Add(new SaidLabel(Text.Raw(c.At), [], null, false, c.At[0], c.At[^1]));
                last.Clauses.Add(c);
                return;
            }
            // «برای چک و سفته به نامه نیازی نیست و معاون شعبه …»: what comes next is for those
            if (W(c.At[0]) is "برای" or "در" && words.Any(w => w is "نیازی" or "لازم" or "نیاز") && words.Any(Lexicon.Negative.Contains)) { _about = c; Left(c); return; }
            // «پیوست مستندات اختیاری است»
            if (last is not null && words.Count <= 7 && words.Any(w => w is "اختیاری" or "دلخواه") && words[^1] is "است" or "باشد" or "هست" or "باشه" or "میباشد")
            {
                var named = c.At.SkipWhile(i => W(i) is "پیوست" or "ارایه" or "بارگذاری" or "درج" or "ثبت" or "ضمیمه" or "تکمیل").TakeWhile(i => W(i) is not ("اختیاری" or "دلخواه")).ToList();
                // («… با موضوع و شماره تماس ثبت می‌کند. شماره تماس اختیاری است»: one said before)
                if (Entry([.. c.At.TakeWhile(i => W(i) is not ("اختیاری" or "دلخواه"))]) is { } known0) { known0.In.Labels[known0.At] = known0.In.Labels[known0.At] with { Optional = true }; known0.In.Clauses.Add(c); return; }
                last.Labels.AddRange(LabelReader.List(Text, named).Select(l => l with { Optional = true }));
                last.Clauses.Add(c);
                return;
            }
            // «نوع حساب جاری یا پس‌انداز است»، «نوع حساب می‌تواند جاری یا پس‌انداز باشد»: the choices of one said before
            if (last is not null && c.HasVerb && c.Under is null && words[^1] is "است" or "باشد" or "باشه" or "هست" && c.At.FindIndex(i => W(i) == "یا") is > 1 and var either0)
                for (var n0 = Math.Min(5, either0 - 1); n0 > 0; n0--)
                    if (Entry(c.At.Take(n0).ToList()) is { Whole: true } entry && entry.In.Labels[entry.At].Options.Count == 0 && LabelReader.Options(Text, [.. c.At.Skip(n0).SkipLast(1).Where(i => W(i) is not ("یکی" or "از" or "می" or "تواند" or "میتواند" or "باید" or "فقط"))]) is { Count: >= 2 } those1)
                    {
                        entry.In.Labels[entry.At] = entry.In.Labels[entry.At] with { Options = those1, YesNo = false };
                        entry.In.Clauses.Add(c);
                        return;
                    }
            // «کارمند درخواست را با مبلغ ثبت می‌کند. مبلغ و شماره حساب باید وارد شود»: more of what the request says
            if (last is { Clauses.Count: > 0, Conditional: false, Who: [{ Actor.Kind: ActorKinds.Initiator }, ..] } request && Passages.FirstOrDefault(p => p.Person || p.Act == Act.Start) == request && c.Under is null && asides.Count == 0 && Impersonal(c) && Lexicon.Enter.Contains(VerbNoun(c) ?? "") && words.Any(w => w is "باید" or "بایست" or "بایستی" or "لازم")
                && LabelReader.Said(Text, c, who).ToList() is { Count: > 0 } more && more.All(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])))
            {
                request.Labels.AddRange(more.Where(l => !request.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                request.Clauses.Add(c);
                return;
            }
            // «۱. کارشناس شعبه اطلاعات شرکت را ثبت می‌کند … ۲. مدارک شامل اساسنامه و آگهی تأسیس پیوست شود»: papers, before anybody else has done anything
            if (Passages.LastOrDefault() is { Clauses.Count: > 0, Conditional: false } opens1 && Passages.FirstOrDefault(p => p.Person || p.Act == Act.Start) == opens1 && opens1.Who.Count > 0 && c is { Under: null, Otherwise: false } && asides.Count == 0 && Impersonal(c) && Attaches(c)
                && LabelReader.Said(Text, c, who).ToList() is { Count: > 0 } papers0)
            {
                opens1.Labels.AddRange(papers0.Where(l => !opens1.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                opens1.Clauses.Add(c);
                return;
            }
            // («کارشناس استعلام را می‌گیرد و نتیجهٔ استعلام را وارد می‌کند»: whoever is doing it goes on)
            var going = last is { Person: true, Who.Count: > 0, Clauses.Count: > 0 } && last.Clauses[^1].Sentence == c.Sentence && !Impersonal(c) && !words.Any(w => w is "خودکار" or "اتوماتیک" or "سیستمی" or "سامانه" or "سیستم");
            // «اگر چک برگشتی دارد حساب بسته نمی‌شود»: what the case is for is not done, so it ends; the person is told
            if (who.Count == 0 && c is { HasVerb: true, Under: { IsCondition: true } no0 } && c.At.Count is >= 2 and <= 6 && (words[^1] is "نمیشود" or "نمیشه" or "نمیگردد" || words[^1] is "شود" or "گردد" or "شه" && words[^2] == "نمی") && VerbNoun(c) is { } undone && (Lexicon.Work.Contains(undone) || Lexicon.WorkToo.Contains(undone) || undone is "بسته" or "داده" or "اعطا") && !words.Any(w => Lexicon.Approve.Contains(w) || w is "دیگر" or "تایید" or "نیاز" or "انجام")
                && !SaidNo(no0) && !Refused(no0) && Text.Clauses.Where(x => x.Index > c.Index && x.Sentence == c.Sentence && x.Under == no0).ToList() is var rest0 && rest0.All(x => x.At.Any(i => Lexicon.Inform.Contains(W(i))) && Impersonal(x)))
            {
                // («قرارداد تمدید نمی‌شود و به کارمند اطلاع داده می‌شود»: once they are told)
                if (rest0.Count == 0) Passages.Add(New(Act.End, c)); else { _undone = (c, rest0[^1].Index); Left(c); }
                Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw([.. no0.At]), 60)}» «{Text.Raw([.. c.At])}»؛ پرونده در این حالت همان‌جا پایان می‌یابد. اگر باید ادامه یابد، بگویید.");
                return;
            }
            // «مسئول ایمنی فوراً مطلع می‌شود و ظرف ۴ ساعت از محل بازدید می‌کند»: whoever is told does it
            if (who.Count == 0 && c.Under is null && Passages.LastOrDefault() is { Act: Act.Notify, Toward: { Kind: not ActorKinds.SameAs } told, Clauses: [.., { } tells] } && tells.Index == c.Index - 1 && tells.Sentence == c.Sentence && c.HasVerb && !Impersonal(c) && Impersonal(tells) && !words.Any(Lexicon.Negative.Contains)
                && _who.All(tells).FirstOrDefault() is { Part: SaidActor.Subject } first0 && ReadingPlanner.Alike(first0.Actor, told) && (SaysWork(c) || Lexicon.Enter.Contains(VerbNoun(c) ?? "") || Lexicon.Review.Contains(VerbNoun(c) ?? "")))
            {
                var does0 = New(approve ? Act.Approve : Act.Work, c);
                does0.Who.Add(first0);
                does0.Labels.AddRange(LabelReader.Said(Text, c, who));
                Passages.Add(does0);
                return;
            }
            // «مسئول رسیدگی نتیجه را به مشتری اعلام می‌کند و مشخص می‌کند مشتری راضی است یا نه»: whoever tells them goes on
            if (who.Count == 0 && c.Under is null && Passages.LastOrDefault() is { Act: Act.Notify, When: null, Clauses: [.., { } informs1] } && informs1.Index == c.Index - 1 && informs1.Sentence == c.Sentence && c.HasVerb && !Impersonal(c) && !Impersonal(informs1) && !words.Any(Lexicon.Negative.Contains)
                && _who.All(informs1).FirstOrDefault(a => a.Part == SaidActor.Subject) is { } teller && (SaysWork(c) || Lexicon.Enter.Contains(VerbNoun(c) ?? "") || Lexicon.Review.Contains(VerbNoun(c) ?? "")))
            {
                var does1 = New(approve ? Act.Approve : Act.Work, c);
                does1.Who.Add(teller);
                does1.Labels.AddRange(LabelReader.Said(Text, c, who));
                Passages.Add(does1);
                return;
            }
            // «کارشناس بیمه … را ثبت می‌کند. از سه شرکت بیمه استعلام قیمت می‌گیرد و قیمت‌ها را وارد می‌کند»: the same person, but another piece of work
            if (who.Count == 0 && c.Under is null && last is { Act: Act.Work, Person: true, Who.Count: > 0, Labels.Count: > 0, Clauses.Count: > 0 } && last == Passages.FirstOrDefault(p => p.Person) && last == Passages.LastOrDefault() && c.Sentence == last.Clauses[^1].Sentence + 1 && c.HasVerb && !Impersonal(c)
                && words[^1] is "کند" or "گیرد" or "میگیرد" or "میکند" or "دهد" or "میدهد" or "بگیرد" or "بکند" && words.Any(w => w is "استعلام" or "تماس" or "پیشفاکتور" or "خرید" or "هماهنگ" or "هماهنگی" or "پیگیری") && !words.Any(w => w is "سامانه" or "سیستم" or "خودکار" or "سیستمی" || Lexicon.Negative.Contains(w)) && !LabelReader.Said(Text, c, who).Any())
            {
                var next0 = New(Act.Work, c);
                next0.Who.Add(new SaidActor(new PlanActor { Text = last.Who[^1].Actor.Text, Kind = ActorKinds.Initiator }, last.Who[^1].From, last.Who[^1].To, SaidActor.Subject));
                Passages.Add(next0);
                return;
            }
            if (!going && IsSystem(c, words)) { var system = New(Act.System, c); system.Labels.AddRange(LabelReader.Said(Text, c, who)); Passages.Add(system); return; }
            // «بعد خودش به صاحب حساب زنگ می‌زند»: the same person, but another piece of work
            if (last is { Act: Act.Start or Act.Work or Act.Approve, Who.Count: > 0 } && c.Under is null && !c.Otherwise && HimselfNext(c))
            {
                var again = new PlanActor { Text = last.Who[^1].Actor.Text, Kind = last.Act == Act.Start ? ActorKinds.Initiator : ActorKinds.SameAs };
                var next = New(approve ? Act.Approve : Act.Work, c);
                next.Who.Add(new SaidActor(again, last.Who[^1].From, last.Who[^1].To, SaidActor.Subject));
                next.Labels.AddRange(LabelReader.Said(Text, c, who));
                Passages.Add(next);
                return;
            }
            // «دو کار هم‌زمان جلو برود: یکی این‌که سقف جدید اعمال و تاریخ اعمال ثبت شود، …»
            if (Text.Starts(c.At[0], EachPiece) > 0 && c.HasVerb && Impersonal(c)) { Passages.Add(With(New(approve ? Act.Approve : Act.Work, c), who)); return; }
            // «پس از صدور حکم باید دسترسی‌های قبلی بسته شود»: work of its own, nobody named
            // («کلید تحویل داده می‌شود و وقتی برگشت تاریخش ثبت می‌شود»: later, so not the same)
            var later = c.Index > 0 && Text.Clauses[c.Index - 1] is { IsTime: true } when && when.Sentence == c.Sentence;
            if (last is not null && !(numbered && _stageMain is not null) && Impersonal(c) && SaysWork(c) && (later || !Lexicon.Route.Contains(VerbNoun(last.Clauses.LastOrDefault() ?? c) ?? ""))
                && (asides.Count > 0 || last.Act == Act.Start || later || Sequel(c) || Lexicon.Review.Contains(VerbNoun(c) ?? "") && Lexicon.Enter.Contains(VerbNoun(last.Clauses.LastOrDefault() ?? c) ?? "")
                    || last.Act == Act.Approve && !approve && Back(c.At) is null && VerbNoun(c) is { } deed0 && !Lexicon.Enter.Contains(deed0) && !Lexicon.Approve.Contains(deed0) && !Lexicon.Route.Contains(deed0) && !words.Contains("نتیجه") || (last == Passages.FirstOrDefault(p => p.Who.Count > 0) && last.Who.Any(w => w.Actor.Kind == ActorKinds.Initiator)) || last.Clauses.Count == 0 || c.Sentence != last.Clauses[^1].Sentence))
            {
                Passages.Add(With(New(approve ? Act.Approve : Act.Work, c), who));
                return;
            }
            // «یک روال می‌خواهم | برای تغییرات سامانه‌ها»
            if (!c.HasVerb && c.Index > 0 && _left.Contains(c.Index - 1) && Text.Clauses[c.Index - 1].Sentence == c.Sentence && last is null) { Left(c); return; }
            // «مدیرعامل نامه را می‌خواند و به اداره حقوقی ارجاع می‌دهد و دستور را می‌نویسد»: whoever hands it over goes on, not whoever gets it
            if (c is { HasVerb: true, Under: null, Otherwise: false } && !Impersonal(c) && last is { Labels.Count: 0, Who: [{ Part: SaidActor.Toward }], Clauses: [{ } passes] } && passes.Sentence == c.Sentence && passes.Index == c.Index - 1 && !Impersonal(passes) && passes.At.Any(i => Lexicon.Route.Contains(W(i)) || Lexicon.Sends.Contains(W(i)))
                && Passages.TakeWhile(p => p != last).LastOrDefault() is { Person: true, Who: [.., { Part: SaidActor.Subject }], Clauses.Count: > 0 } giver && giver.Clauses[^1].Sentence == c.Sentence && giver.When == last.When && !approve)
            {
                giver.Clauses.Add(c);
                giver.Labels.AddRange(LabelReader.Said(Text, c, giver.Who).Where(l => !giver.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                giver.OwnForm |= SaysOwn(c);
                return;
            }
            // it goes on about what came before («و نظر کارشناسی را ثبت می‌کند»), unless it stands under another condition
            if (last is { Act: Act.Start or Act.Work or Act.Approve } && (c.Under is null || c.Under == last.When) && (!c.Otherwise || last.Otherwise))
            {
                var said = LabelReader.Said(Text, c, who).ToList();
                if (said.Count == 0 && last.Clauses.Count > 0 && last.Clauses[^1] is { } looked && looked.Index == c.Index - 1 && looked.Sentence == c.Sentence && !words.Contains("را") && (Lexicon.Enter.Contains(VerbNoun(c) ?? "") || words[^1] is "نویسد" or "بنویسد" or "بنویسه" or "مینویسه" or "نویسند" or "بنویسند"))
                    said = LabelReader.Object(Text, looked, last.Who);
                // («هزینه طرح را حساب می‌کند و برآورد هزینه را وارد می‌کند»: what was reckoned is what is entered)
                if (said is [{ Options.Count: 0 } entered0] && last.Clauses.Count > 0 && last.Clauses[^1] is { } reckons && reckons.Index == c.Index - 1 && reckons.Sentence == c.Sentence && VerbNoun(reckons) is "حساب" or "محاسبه" or "براورد" && Lexicon.Enter.Contains(VerbNoun(c) ?? "")
                    && last.Labels.LastOrDefault() is { Options.Count: 0 } reckoned && reckons.At.Contains(reckoned.From) && ComposerText.Words(reckoned.Label).Intersect(ComposerText.Words(entered0.Label)).Any(w => Lexicon.Data.Contains(Lexicon.Read(w)))) last.Labels.Remove(reckoned);
                // «در حالت متوسط کارشناس مشکل را حل می‌کند. بعد از حل مشکل گزارش علت خرابی نوشته می‌شود»: whatever the case was, not in that one alone
                if (c.Under is null && !c.Otherwise && last is { When: { IsCondition: true }, Inline: false, Clauses.Count: > 0 } && c.Sentence != last.Clauses[^1].Sentence && Impersonal(c) && said.Count > 0 && Passages.Count(p => p.Person && p.When is not null && p.When != last.When) > 0)
                {
                    var then2 = New(Act.Work, c);
                    then2.Labels.AddRange(said);
                    then2.Nobody = true;
                    Passages.Add(then2);
                    return;
                }
                last.Clauses.Add(c);
                last.Labels.AddRange(said.Where(l => !last.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                if (approve && last.Act == Act.Work) last.Act = Act.Approve;
                last.OwnForm |= SaysOwn(c);
                // «… که کار کمتری در دست دارد»
                if (_who.PickOf(c) is { } pick) foreach (var w in last.Who) w.Actor.Pick ??= pick;
                return;
            }
            // «… مشخص می‌کند که قابل تعمیر است یا نه. اگر قابل تعمیر بود | تعمیر می‌کند و هزینه تعمیر را ثبت می‌کند»: whoever found it
            if (c.HasVerb && (c.Under is not null || c.Otherwise) && !Impersonal(c) && !words.Any(Lexicon.Negative.Contains) && (SaysWork(c) || Lexicon.Enter.Contains(VerbNoun(c) ?? "") || approve) && Passages.LastOrDefault(p => p.Person && p.Who.Count > 0 && p.Clauses.Count > 0) is { } finder && (c.Sentence - finder.Clauses[^1].Sentence is 0 or 1 && Passages.LastOrDefault() == finder
                    // «… که بودجه هست یا نه. اگر نبود رد می‌شود. اگر بود | آگهی منتشر می‌کند»
                    || c.Sentence - finder.Clauses[^1].Sentence is 1 or 2 && finder.Labels.Any(l => l.YesNo) && Passages.SkipWhile(p => p != finder).Skip(1).All(p => p.Act is Act.End or Act.Reject or Act.Notify && p.Conditional)
                    // «اگر موجود بود تحویل می‌دهد و تمام می‌شود. اگر موجود نبود | خرید می‌کند»: the other way of one decision, by the same person
                    || c.Sentence - finder.Clauses[^1].Sentence == 1 && finder.When is not null && c.Under is not null && Passages.SkipWhile(p => p != finder).Skip(1).ToList() is { Count: > 0 } ended && ended.All(p => p.Act == Act.End && p.When == finder.When)))
            {
                var goes = New(approve ? Act.Approve : Act.Work, c);
                goes.Who.Add(new SaidActor(new PlanActor { Text = finder.Who[^1].Actor.Text, Kind = finder.Who[^1].Actor.Kind == ActorKinds.Initiator ? ActorKinds.Initiator : ActorKinds.SameAs }, finder.Who[^1].From, finder.Who[^1].To, SaidActor.Subject));
                goes.Labels.AddRange(LabelReader.Said(Text, c, who));
                Passages.Add(goes);
                return;
            }
            if (c.HasVerb || approve) Passages.Add(With(New(approve ? Act.Approve : Act.Work, c), who));
            return;
        }

        // «هم رئیس شعبه باخبر شود، هم مدیر امور شعب»: told too
        if (!c.HasVerb && last is { Act: Act.Notify, Clauses.Count: > 0 } toldToo && toldToo.Clauses[^1].Sentence == c.Sentence && Text.OnlyLeads([.. c.At.Except(who.SelectMany(w => Enumerable.Range(w.From, w.To - w.From + 1))).Where(i => W(i) is not ("به" or "برای"))]))
        {
            foreach (var w in who)
            {
                var also = New(Act.Notify, c);
                (also.Toward, also.Channel, also.Message, also.When, also.Otherwise) = (w.Actor, toldToo.Channel, toldToo.Message, toldToo.When, toldToo.Otherwise);
                Passages.Add(also);
            }
            return;
        }
        // «سی روز بعد همان کارشناس …»: the wait is a step before it
        if (Text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Wait && c.At.Contains(d.From) && c.At.IndexOf(d.From) < 6) is { } pause)
        {
            var p = New(Act.Wait, c);
            p.Clauses.Clear();
            p.Pause = pause.Iso;
            Passages.Add(p);
        }
        // «… و سپس رئیس شعبه»، «بعد خانم رضایی»: only who, doing what was just said
        var elliptic = !c.HasVerb && last is { Person: true } && !words.Skip(words.LastIndexOf("را") + 1).Any(w => Lexicon.Work.Contains(w)) && c.At.Except(who.SelectMany(w => Enumerable.Range(w.From, w.To - w.From + 1))).ToList() is var others
            // («… اگر کاهش باشد | فقط رئیس شعبه»)
            && (Text.OnlyLeads(others) || others.All(i => W(i) is "فقط" or "تنها" or "همان" or "خود") || others.Count > 1 && W(others[^1]) == "را" && last.Clauses.Count > 0 && last.Clauses[^1].Sentence == c.Sentence);
        // «تا پنجاه میلیون را مدیر مالی تصویب می‌کند و بالاتر از آن را کمیته اعتباری که … هم انجام می‌دهد»: what is after «که» only says who that is
        elliptic |= c.HasVerb && last is { Act: Act.Approve, Clauses.Count: > 0 } said0 && said0.Clauses[^1].Sentence == c.Sentence && who.Count == 1 && c.Inline && W(who[0].To + 1) == "که" && c.At.IndexOf(who[0].From) is > 0 and var them && W(c.At[them - 1]) == "را";
        // «به کمیتهٔ خرید می‌رود»: a committee decides
        // («… تا نتیجهٔ بررسی را ثبت کند» says what it does there)
        approve |= !words.Any(w => w is "بررسی" or "کارشناسی" or "اظهارنظر" or "مطالعه" or "ارزیابی") && !(Text.Clauses.FirstOrDefault(x => x.Index == c.Index + 1 && x.Sentence == c.Sentence) is { HasVerb: true, IsCondition: false } does && _who.Performers(does).Count == 0 && !does.At.Any(i => Lexicon.Approve.Contains(W(i)) || Lexicon.Decide.Contains(W(i))) && LabelReader.Said(Text, does, who).Any()) && !LabelReader.Said(Text, c, who).Any(l => Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) && who.All(w => w.Part == SaidActor.Toward) && ComposerText.Words(who[0].Actor.Text + " " + who[0].Actor.Name).Any(w => w is "کمیته" or "کمیسیون" or "هیات" or "شورا");
        // «پرونده به کارشناس حقوقی ارجاع می‌شود و کارشناس حقوقی … را ثبت می‌کند»: handing it over is no work of its own
        if (c.HasVerb && who.Count == 1 && last is { Act: Act.Work or Act.Approve, Who.Count: 1, Labels.Count: 0, Clauses.Count: 1, Due: null } handed && !handed.Words.Any(i => Lexicon.Approve.Contains(W(i))) && (c.Under == handed.When || handed is { When: null, Otherwise: false } && c.Under is { } last0 && last0.Index > c.Index && last0.Sentence == c.Sentence) && c.Otherwise == handed.Otherwise && handed.Clauses[0] is { HasVerb: true } route && c.Sentence - route.Sentence is 0 or 1 && (c.Index == route.Index + 1 || Text.Clauses.Where(x => x.Index > route.Index && x.Index < c.Index).All(x => Passages.Any(p => p != handed && p.Clauses.Contains(x))))
            && who[0].Part == SaidActor.Subject && handed.Who[0].Part == SaidActor.Toward && SameWho(handed.Who[0].Actor, who[0].Actor) && route.At.Any(i => Lexicon.Route.Contains(W(i))) && !_who.Asides(c).Any())
        {
            handed.Clauses.Add(c);
            // (named again as whoever does it: what is after that is what is worked on)
            handed.Who[0] = who[0] with { Actor = handed.Who[0].Actor };
            handed.When ??= c.Under;
            handed.Act = approve ? Act.Approve : Act.Work;
            handed.Labels.AddRange(LabelReader.Said(Text, c, who));
            handed.OwnForm |= SaysOwn(c);
            return;
        }
        var about = _about is { } for0 && for0.Sentence == c.Sentence ? _about : null;
        _about = null;
        var passage = With(New(approve || (elliptic && last!.Act == Act.Approve) ? Act.Approve : Act.Work, c), who);
        if (about is not null) passage.Clauses.Insert(0, about);
        Passages.Add(passage);
        if (_stageMain is null && numbered) _stageMain = passage;
    }

    /// <summary>Verbs a question follows («معلوم می‌کند که …»، «نگاه می‌کند …»).</summary>
    private static readonly HashSet<string> Asks = Lexicon.Set("معلوم مشخص نگاه بررسی ثبت اعلام کنترل تعیین روشن چک بپرسد پرسد پرسه میپرسه بپرسه میپرسد ببیند ببینه ببینند ببینن بیند بگوید بگه بگن بگویند گوید گوید میگه میگن میگوید نویسد بنویسد بنویسه مینویسد مینویسه بنویسند نویسند");

    private static readonly string[][] EachPiece = Lexicon.Phrases("یکی این که", "یکی اینکه", "یکی هم این که", "یکی هم اینکه", "دیگری این که", "دیگری اینکه", "دیگر این که", "دیگر اینکه", "اول این که", "اول اینکه", "دوم این که", "دوم اینکه", "سوم این که", "سوم اینکه", "و دیگری این که", "و دیگری اینکه", "و دوم این که", "و دوم اینکه");

    /// <summary>«… و بعد کارت عضویت صادر شود»، «سپس نسخهٔ کاغذی به کارمند تحویل داده می‌شود»: what comes next, not more of the same; handing the case on
    /// is neither.</summary>
    private bool Sequel(Clause c) =>
        c.At.TakeWhile(i => Text.Starts(i, Lexicon.Leads) > 0 || W(i) is "بعد" or "سپس" or "اخر" or "پایان" or "نهایت").Any(i => W(i) is "بعد" or "سپس" or "اخر" or "پایان" or "نهایت" or "نهایتا" or "سرانجام")
        && (VerbNoun(c) is { } done && !Lexicon.Route.Contains(done) && !(done is "داده" or "گرفته") || c.At.Any(i => W(i) == "تحویل") && (_who.All(c).Any(a => a.Actor.Kind == ActorKinds.Initiator) || Impersonal(c) && c.At.Take(4).Any(i => W(i) is "اخر" or "پایان" or "نهایت" or "نهایتا" or "سرانجام")))
        && !c.At.Any(i => W(i) is "پرونده" or "درخواست" && c.At.IndexOf(i) <= 3);

    /// <summary>«مدارک پیوست شود»، «تصویر کارت ملی بارگذاری شود».</summary>
    private bool Attaches(Clause c) => VerbNoun(c) is "پیوست" or "بارگذاری" or "ضمیمه" or "اپلود" or "الصاق" or "اسکن";

    /// <summary>«بعد خودش …»، «سپس خود او …».</summary>
    private bool HimselfNext(Clause c)
    {
        var at = c.At.FindIndex(i => W(i) == "خود");
        return at is > 0 and <= 4 && c.At.Take(at).Any(i => W(i) is "بعد" or "سپس" or "پس") && Text.OnlyLeads(c.At.Take(at).ToList());
    }

    /// <summary>Someone in the words a label uses for them.</summary>
    private static string Called(PlanActor who) => who.Kind == ActorKinds.InitiatorManager ? "مدیر مستقیم" : who.Name ?? who.Text;

    private Passage New(Act act, Clause c)
    {
        var p = new Passage { Act = act, When = c.Under, Otherwise = c.Otherwise, Loose = c.Loose, Inline = c.Inline, Together = c.Together };
        p.Clauses.Add(c);
        return p;
    }

    private Passage With(Passage p, List<SaidActor> who)
    {
        p.Who.AddRange(who);
        foreach (var c in p.Clauses) { p.Labels.AddRange(LabelReader.Said(Text, c, who)); p.OwnForm |= SaysOwn(c); }
        return p;
    }

    private bool SaysOwn(Clause c) => c.At.Any(i => Text.Starts(i, Own) > 0);

    /// <summary>«اداره حقوقی نظر حقوقی و اداره مالی نظر مالی را می‌نویسد»: two people, each with their own.</summary>
    private IEnumerable<Clause> Parts(Clause c)
    {
        var all = _who.All(c);
        if (c.HasVerb && all.Count == 2 && all[0].Part == SaidActor.Subject && all[1].Part != SaidActor.Toward)
        {
            var and = c.At.IndexOf(all[1].From) - 1;
            var gap = c.At.IndexOf(all[0].To) + 1;
            var ra = c.At.FindLastIndex(i => W(i) == "را");
            if (and > gap && W(c.At[and]) == "و" && ra > c.At.IndexOf(all[1].To) && !c.At.Skip(gap).Take(and - gap).Any(i => W(i) is "را" or "به" or "از" || Lexicon.Work.Contains(W(i))))
            {
                yield return Copy([.. c.At.Take(and), .. c.At.Skip(ra)]);
                yield return Copy([.. c.At.Skip(and + 1)]);
                yield break;
            }
        }
        // «اداره مالی ارقام مالی را و اداره اعتبارات آمار تسهیلات را وارد می‌کند»
        if (c.HasVerb && all.Count == 2 && all.All(a => a.Part == SaidActor.Subject) && c.At.IndexOf(all[1].From) - 1 is > 1 and var join && W(c.At[join]) == "و" && W(c.At[join - 1]) == "را" && c.At.FindLastIndex(i => W(i) == "را") is var second && second > join)
        {
            yield return Copy([.. c.At.Take(join), .. c.At.Skip(second + 1)]);
            yield return Copy([.. c.At.Skip(join + 1)]);
            yield break;
        }
        if (c.HasVerb && all.Count >= 2 && all.All(a => a.Part == SaidActor.Subject && c.At.IndexOf(a.From) is > 0 and var x && W(c.At[x - 1]) == "را") && Enumerable.Range(1, all.Count - 1).All(n => Enumerable.Range(c.At.IndexOf(all[n - 1].To) + 1, Math.Max(0, c.At.IndexOf(all[n].From) - c.At.IndexOf(all[n - 1].To) - 1)).Any(k => W(c.At[k]) == "و" || Text.Tokens[c.At[k]].Comma)))
        {
            var from = 0;
            var tail = c.At.Skip(c.At.IndexOf(all[^1].To) + 1).ToList();
            foreach (var a in all)
            {
                var to = c.At.IndexOf(a.To);
                // («مدیر مستقیم | همان کارمند و …»: words that only say whose)
                var part = Copy([.. c.At.Skip(from).Take(to - from + 1).SkipWhile(i => W(i) is "و" or "،" or "همان" || Lexicon.Applicants.Any(p => p is [var one] && one == W(i))), .. a == all[^1] ? [] : tail]);
                if (a == all[^1]) part.At.AddRange(tail);
                part.Inline = true;
                yield return part;
                from = to + 1;
            }
            yield break;
        }
        // «برای اسناد مالی، مدیر مالی و برای اسناد حقوقی، مدیر اداره حقوقی نیز باید امحا را تأیید کند»
        if (c.HasVerb && all.Count == 2 && W(c.At[0]) is "برای" && Enumerable.Range(1, c.At.Count - 1).FirstOrDefault(k => W(c.At[k]) == "برای" && W(c.At[k - 1]) == "و" && c.At[k] > all[0].To && c.At[k] < all[1].From, -1) is > 0 and var two)
        {
            var rest = c.At.Skip(c.At.IndexOf(all[1].To) + 1).ToList();
            yield return Copy([.. c.At.Take(two - 1), .. rest]);
            yield return Copy([.. c.At.Skip(two)]);
            yield break;
        }
        // «تطبیق امضای نامه با کارشناس حقوقی و تأیید نهایی با مدیر مالی»
        if (!c.HasVerb && all.Count >= 2 && all.All(a => a.Part == SaidActor.With))
        {
            var from = 0;
            foreach (var a in all)
            {
                var to = c.At.IndexOf(a.To);
                yield return new Clause { Index = c.Index, Sentence = c.Sentence, Part = c.Part, Stage = c.Stage, At = [.. c.At.Skip(from).Take(to - from + 1).SkipWhile(i => W(i) is "و" or "،")], Under = c.Under, Otherwise = c.Otherwise, Loose = c.Loose, Together = c.Together };
                from = to + 1;
            }
            yield break;
        }
        // «… را کمیته تصویب می‌کند، محصول سپرده‌ای را مدیر مالی و محصول خدمات را مدیر اداره …»
        if (!c.HasVerb && all.Count >= 2 && all.All(a => a.Part == SaidActor.Subject) && all.All(a => c.At.IndexOf(a.From) is > 0 and var x && W(c.At[x - 1]) == "را"))
        {
            var from = 0;
            foreach (var a in all)
            {
                var to = c.At.IndexOf(a.To);
                yield return new Clause { Index = c.Index, Sentence = c.Sentence, Part = c.Part, Stage = c.Stage, At = [.. c.At.Skip(from).Take(to - from + 1).SkipWhile(i => W(i) is "و" or "،")], Under = c.Under, Otherwise = c.Otherwise, Loose = c.Loose, Together = c.Together };
                from = to + 1;
            }
            yield break;
        }
        yield return c;

        Clause Copy(List<int> at) => new()
        {
            Index = c.Index, Sentence = c.Sentence, Part = c.Part, Stage = c.Stage, At = at, HasVerb = true, Under = c.Under, Otherwise = c.Otherwise, Loose = c.Loose, Inline = c.Inline, Together = c.Together,
        };
    }

    // ------------------------------------------------------------------ labelled lines («مسئول: …»)

    private void Labelled(Clause c)
    {
        var owner = _stageMain ?? Passages.LastOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt) && p.Clauses.Any(x => x.Stage == c.Stage));
        if (owner is null && c.Key is "actor" or "fields" or "due" && c.Stage > 0) { owner = New(Act.Work, c); owner.Clauses.Clear(); Passages.Add(owner); _stageMain = owner; }
        _listing = false;
        // («عنوان فرایند: …» is the name)
        if (c.Key == "name") Left(c);
        switch (c.Key)
        {
            case "actor" when owner is not null && c.At.Count > 0:
                owner.Clauses.Add(c);
                var who = _who.All(c, labelled: true);
                if (who.Count > 0) { owner.Who.Clear(); owner.Who.AddRange(who.TakeWhile((w, k) => k == 0 || w.Part == who[0].Part)); }
                if (owner.Act is Act.Notify or Act.System) owner.Act = Act.Work;
                return;
            case "due" when owner is not null:
                owner.Clauses.Add(c);
                owner.Due ??= Text.Durations.FirstOrDefault(d => c.At.Contains(d.From) && d.Scope == SaidDuration.Step)?.Iso;
                return;
            case "fields" when owner is not null:
                owner.Clauses.Add(c);
                owner.Labels.AddRange(LabelReader.List(Text, c.At));
                owner.OwnForm |= c.At.Count > 0 && Enumerable.Range(Math.Max(0, c.At[0] - 9), Math.Min(9, c.At[0])).Any(i => Text.Starts(i, Own) > 0 && Text.Tokens[i].Start > (i > 0 ? 0 : -1) && SameLine(i, c.At[0]));
                _listing = c.At.Count == 0;
                return;
            case "reject":
                var p = New(Act.Reject, c);
                p.When = null;
                p.Back = Back(c.At) ?? "end";
                Passages.Add(p);
                return;
            case "when" when owner is not null:
                owner.When ??= c;
                return;
            case "notify":
                var notice = New(Act.Notify, c);
                notice.Toward = _who.All(c, labelled: true).FirstOrDefault()?.Actor ?? _who.After(c, "به");
                notice.Channel = ChannelOf(Words(c.At));
                Passages.Add(notice);
                return;
            case "escalation" when Remind(c) is { } e:
                Passages.Add(e);
                return;
        }
    }

    private bool SameLine(int from, int to) => !Enumerable.Range(from + 1, Math.Max(0, to - from)).Any(i => Text.Tokens[i].Line);

    // ================================================================== conditions, rejections, escalations

    /// <summary>«مجوز نداد»، «مجوز بدهد»: permission given or not.</summary>
    private static bool Permits(List<string> words) => words.IndexOf("مجوز") is >= 0 and var m && words.Skip(m + 1).Take(4).Any(w => w is "داد" or "نداد" or "بدهد" or "ندهد" or "دهد" or "بده" or "نده" or "میدهد" or "میده" or "نمیده");

    /// <summary>A condition that something was refused or found wanting («در صورت رد»، «اگر ایراد داشت»، «اگر تأیید نشد»).</summary>
    public bool Refused(Clause c)
    {
        var words = Words(c.At);
        var negative = words.Any(w => Lexicon.Negative.Contains(w) || w == "بدون");
        if (words.Contains("صلاح") && words.Any(Lexicon.Negative.Contains)) return true;
        // («کارشناس حقوقی نظر می‌دهد که خسارت قابل پرداخت است یا خیر. … اگر نظر منفی بود»: what was answered there, no approver's refusal)
        if (words.Contains("منفی") && words.Any(w => w is "نظر" or "پاسخ" or "جواب" or "نتیجه") && Text.Clauses.Any(x => x.Index < c.Index && x.At.Count > 2 && W(x.At[^1]) is "خیر" or "نه" && W(x.At[^2]) == "یا" && Words(x.At).Any(w => w is "است" or "هست" or "باشد" or "دارد"))) return false;
        if (words.Any(w => w is "نپذیرد" or "نپذیرفت" or "نپذیرند" or "نپذیره" or "نخوند" or "نخونه" or "نخواند")) return true;
        // «رد نشد»، «ایراد نداشت» say yes; «اگر نخوند رد» says no
        if (words.FindIndex(w => Lexicon.Refusal.Contains(w) || Lexicon.Findings.Contains(w)) is >= 0 and var no) return !(words.Skip(no + 1).Take(2).Any(Lexicon.Negative.Contains) || words.Contains("بدون"));
        return (words.Any(Lexicon.Approve.Contains) || Permits(words)) && (negative || words.Contains("عدم"));
    }

    /// <summary>A condition that somebody said no («در صورت رد»، «اگر تأیید نشد») — not that something was found wanting.</summary>
    public bool SaidNo(Clause c) => Refused(c) && !Words(c.At).Any(Lexicon.Findings.Contains);

    /// <summary>The condition is about somebody who approves nothing here («اگر تأمین‌کننده در تماس درخواست را تأیید نکرد»): a fact, not an
    /// approval's outcome.</summary>
    public bool Outsider(Clause c)
    {
        var at = c.At.SkipWhile(i => W(i) is "اگر" or "چنانچه" or "وقتی" or "که" or "در" or "صورتی" or "و").ToList();
        if (at.Count < 3 || !at.Skip(1).Any(i => Lexicon.Approve.Contains(W(i)) || Lexicon.Refusal.Contains(W(i)))) return false;
        var who = W(at[0]);
        if (who is "تاییدکننده" or "تصویبکننده" or "امضاکننده" || who is "تایید" or "تصویب" or "امضا" && W(at[1]) == "کننده") return false;
        if (!(Lexicon.Doer(who) || W(at[1]) is "کننده" or "دهنده" or "گیرنده" || Text.Starts(at[0], Lexicon.Applicants) > 0) || Lexicon.Jobs.Contains(who) && !Lexicon.Outside.Contains(who)) return false;
        // whoever starts may approve something themselves
        return !Passages.Any(p => p.Act == Act.Approve && p.Who.Any(w => ComposerText.Words(w.Actor.Text).Any(x => ProcessText.SameWord(x, who))));
    }

    /// <summary>A condition on an approval having been given («در صورت تأیید»، «اگر موافقت کرد»), not on information.</summary>
    public bool Approved(Clause c)
    {
        var words = Words(c.At);
        return (words.Any(Lexicon.Approve.Contains) || Permits(words)) && !Refused(c) && words.Count <= 6 && !c.At.Any(i => Text.Tokens[i].Number);
    }

    private static readonly string[][] ToPrevious = Lexicon.Phrases("مرحله قبل", "مرحله قبلی", "مرحله پیش", "مرحله پیشین", "گام قبل", "گام قبلی", "مرحله قبل از ان");
    private static readonly string[][] ToNext = Lexicon.Phrases("به مرحله بعد", "ادامه یابد", "ادامه پیدا", "ادامه می");
    private static readonly string[][] ToEnd = Lexicon.Phrases("تمومه", "تمامه", "پایان", "خاتمه", "بسته", "مختومه", "لغو", "منتفی", "تمام", "بایگانی", "متوقف", "قطعی", "می بندد", "بندد", "موکول", "به تعویق", "کنار گذاشته");
    private static readonly string[][] ForCorrection = Lexicon.Phrases("برای اصلاح", "جهت اصلاح", "برای تکمیل", "جهت تکمیل", "برای بازنگری", "برای رفع نقص", "جهت رفع نقص");

    /// <summary>«به متصدی برمی‌گرداند»: whoever it is sends the case back — not «تغییر را برمی‌گرداند»، «مبلغ را به حساب مشتری برمی‌گرداند», which is work.</summary>
    private bool SendsBack(IReadOnlyList<int> at)
    {
        if (!at.Any(i => W(i) is "برگرداند" or "برگردانند" or "بازگرداند" or "بازگردانند" or "برگردونه" or "برگردونن" or "برمیگردونه" or "برمیگردونن" or "برمیگرداند" or "برمیگردانند"
            || W(i) is "گرداند" or "گردانند" or "گردونه" or "گردونن" && W(i - 1) is "برمی" or "بازمی")) return false;
        var what = at.TakeWhile(i => W(i) != "را").ToList();
        return what.Count == at.Count || what.Count > 0 && W(what[^1]) is "ان" or "این" or "درخواست" or "پرونده" or "فرم" or "کار" or "شکایت" or "گزارش" or "مدارک" || what.TakeLast(3).Any(i => W(i) is "درخواست" or "پرونده" or "فرم");
    }

    /// <summary>Where a rejection sends the case: previous, initiator, end; null when the words send it nowhere.</summary>
    private string? Back(IReadOnlyList<int> at)
    {
        // «در پایان مهلت»: when, not where it goes
        // («ثبت‌نام را قطعی می‌کند» is work)
        // («تا آن موقع آسانسور بسته بماند»: how something stays, no end of the case)
        bool Ends(int i) => Text.Starts(i, ToEnd) > 0 && !(W(i) is "بسته" or "متوقف" && W(i + 1) is "بماند" or "بمونه" or "میماند" or "میمونه" or "ماند" or "نگه" or "می" && !(W(i + 1) == "می" && W(i + 2) is not ("ماند" or "مونه" or "مانند"))) && !(W(i) == "قطعی" && W(i - 1) == "را") && !(W(i) == "بسته" && !(W(i + 1).Length == 0 || Lexicon.Finite.Contains(W(i + 1)) || Lexicon.Continuous.Contains(W(i + 1)) || Lexicon.JoinedVerb(W(i + 1)) || W(i + 1) is "است" or "و" || W(i + 1) == "شدن" && at.Any(j => W(j) is "معنی" or "معنای" or "منزله" or "یعنی") || Text.Tokens[Math.Min(i + 1, Text.Tokens.Count - 1)].Before.Length > 0)) && !(W(i) == "پایان" && W(i - 1) is "در" or "از" or "با" or "تا");
        if (at.Any(i => Text.Starts(i, ToPrevious) > 0)) return "previous";
        var words = Words(at);
        // «پرونده متوقف نمی‌شود و به مرحله بعد می‌رود»
        if (at.Any(i => Ends(i) && at.Any(j => j > i && j <= i + 3 && (W(j) is "نمی" or "نمیشود" or "نمیشه" || Lexicon.Negative.Contains(W(j))))) || at.Any(i => Text.Starts(i, ToNext) > 0)) return "continue";
        var returns = words.Any(w => w is "برگردد" or "برمیگردد" or "برمیگرده" or "برگرده" or "بازگردد" or "عودت" or "اعاده" or "مرجوع" or "مسترد" or "برگشت" or "برگردانده" or "بازگردانده" or "بازگردان")
                      || at.Any(i => W(i) is "گردد" or "گردند" or "گرده" && W(i - 1) is "برمی" or "بازمی") || SendsBack(at);
        // («مبلغ به حساب مشتری برگردانده می‌شود»: the money goes back, not the case)
        returns &= !PaysBack(words);
        // «برگردد به همان مرحلهٔ قیمت‌گرفتن»: to a step, not to whoever started
        if (returns && words.FindIndex(w => w is "مرحله" or "گام") is >= 0 and var stage && !words.Skip(stage + 1).Take(3).Any(w => w is "ثبت" or "درخواست" or "اول" or "نخست" or "شروع" or "اغاز")) return "previous";
        // «برگرده به همون بررسی امنیتی»: to the work itself
        if (returns && WorkOf(at) is not null) return "previous";
        // «برگردد به همان نفر»، «به همان کسی که تعمیر کرده برگردد»: to whoever did the work before it — «… که درخواست داده» is whoever started
        if (returns && words.FindIndex(w => w == "همان") is >= 0 and var same && words.Skip(same + 1).FirstOrDefault() is "نفر" or "شخص" or "فرد" or "کس" or "کسی" or "واحد" or "بخش" or "تیم" or "گروه" && !words.Skip(same + 2).Any(w => w is "درخواست" or "ثبت" or "شروع" or "متقاضی" or "تقاضا")
            && Passages.LastOrDefault(p => p.Person && p.Act == Act.Work && p.Who.Count > 0) is { } worked && Passages.IndexOf(worked) > 0 && worked.Who.All(w => w.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs))) return "previous";
        if (returns || at.Any(i => Text.Starts(i, ForCorrection) > 0)) return "initiator";
        // «با رد او پیشنهاد حقوق دوباره انجام می‌شود»
        if (words.Any(w => w is "دوباره" or "مجددا" or "مجدد") && words.Contains("انجام")) return "previous";
        return at.Any(Ends) ? "end" : null;
    }

    /// <summary>The step a case goes back to by its work («به همان بررسی امنیتی برگردد»): the last one before whose words are these.</summary>
    private Passage? WorkOf(IReadOnlyList<int> at)
    {
        for (var k = 0; k + 1 < at.Count; k++)
        {
            if (W(at[k]) is not ("به" or "سر") || Text.Tokens[at[k]].InParens) continue;
            var from = k + 1;
            while (from < at.Count && W(at[from]) is "همان" or "ان" or "کار") from++;
            if (from >= at.Count || from + 1 < at.Count && W(at[from + 1]) is "کننده" or "دهنده" || !(Lexicon.Review.Contains(W(at[from])) || W(at[from]) is "استعلام" or "بازدید" or "تهیه" or "برآورد" or "براورد" or "کدگذاری" or "تنظیم")) continue;
            var telling = at.Skip(from).TakeWhile(i => !Lexicon.Finite.Contains(W(i)) && !Lexicon.Continuous.Contains(W(i)) && !Lexicon.JoinedVerb(W(i)) && !Lexicon.Correct.Contains(W(i)) && W(i) is not ("تا" or "که" or "و" or "برای" or "بازگردانده" or "برگردانده" or "عودت" or "برمی" or "بازمی")).Select(W).ToList();
            if (telling.Count is 0 or > 5) continue;
            bool Holds(Passage p, string w) => p.Words.Any(x => Same(W(x), w)) || p.Clauses.Any(c => c.Stage > 0 && Text.Clauses.Any(t => t.Stage == c.Stage && t.At.Any(x => Same(W(x), w))));
            if (Passages.LastOrDefault(p => p.Person && telling.All(w => Holds(p, w))) is { } theirs) return theirs;
            // («به بررسی فنی برگردد» after «نظر فنی را ثبت می‌کند»)
            if (telling.Count > 1 && Passages.LastOrDefault(p => p.Person && telling.Skip(1).All(w => Holds(p, w))) is { } alike) return alike;
        }
        return null;
    }

    private Passage? Rejection(Clause c, List<SaidActor> who)
    {
        // («اگر قبول نکرد (دوباره) می‌رود پیش احمدی که طرح را عوض کند»: to somebody who had it before)
        // («اگر رد شد فقط به رئیس واحد پیام برود»، «… اطلاع داده شود»: they are told, and get nothing back)
        var goes = Back(c.At) is null && c.Under is { } no && Refused(no) && !c.At.Any(i => Lexicon.Inform.Contains(W(i)) || W(i) is "پیام" or "پیامک" or "خبر" or "اطلاع" or "ایمیل" or "اعلان") && c.At.Any(i => W(i) is "رود" or "میرود" or "برود" or "میره" or "بره" or "ره" or "فرستاده" or "ارسال" or "ارجاع" or "داده" or "دهند" or "میفرستند") && c.At.Any(i => W(i) is "پیش" or "نزد" or "به" or "سراغ" or "دست")
            ? _who.All(c, labelled: true).FirstOrDefault(a => a.Part is SaidActor.Toward or SaidActor.Subject && a.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs) && Passages.Any(p => p.Person && p.Who.Any(w => SameWho(w.Actor, a.Actor)))) : null;
        if (goes is not null && Passages.LastOrDefault(p => p.Person && p.Who.Any(w => SameWho(w.Actor, goes.Actor))) is { } had && Passages.LastOrDefault(p => p.Person) != had
            && (had.Act != Act.Approve || !c.At.Any(i => i > goes.To && (W(i) is "تا" or "که") || Lexicon.Approve.Contains(W(i))) && !Text.Clauses.Any(x => x.Sentence == c.Sentence && x.Index > c.Index && !x.IsCondition)))
        {
            var returned = New(Act.Reject, c);
            (returned.Back, returned.BackTo) = ("previous", had);
            return returned;
        }
        if (Back(c.At) is not { } back) return null;
        // «پرونده به رئیس شعبه برمی‌گردد»: who it goes back to is nobody who does something now
        if (back == "initiator") who = [.. who.Where(w => w.Part is SaidActor.Subject or SaidActor.By)];
        if (back == "initiator" && _who.All(c).FirstOrDefault(a => a.Part == SaidActor.Toward) is { } to && to.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs)
            && Passages.FirstOrDefault(p => p.Who.Any(w => SameWho(w.Actor, to.Actor))) is { } earlier && earlier != (Passages.FirstOrDefault(p => p.Act == Act.Start) ?? Passages.FirstOrDefault(p => p.Who.Count > 0))) back = "previous";
        // «برگردد به همان کارشناس که گزارش را کامل کند»: whoever was called so and did something in between
        Passage? theirs = null;
        // «به داور برمی‌گردد» after «فرم دوم «داوری» است؛ سارا کریمی آن را پر می‌کند … نظر داور»: by what they did
        if (back == "initiator" && _who.All(c, labelled: true).FirstOrDefault(a => a.Part == SaidActor.Toward && a.Actor is { Kind: ActorKinds.Role, Unit: null } && !_who.Holds(a.Actor.Name)) is { } job && ComposerText.Words(job.Actor.Name) is [var calling]
            && !Passages.Any(p => p.Who.Any(w => SameWho(w.Actor, job.Actor))))
        {
            theirs = Passages.LastOrDefault(p => p.Person && (p.Words.Any(i => W(i) == calling || W(i) == calling + "ی") || p.Labels.Any(l => ComposerText.Words(l.Label).Any(w => w == calling || w == calling + "ی"))));
            if (theirs is not null) back = "previous"; else Unplaced.Add(Text.Raw(c.At));
        }
        if (back == "initiator" && _who.All(c).FirstOrDefault(a => a.Actor.Kind == ActorKinds.SameAs && a.Part == SaidActor.Toward) is { } him && ComposerText.Words(him.Actor.Text).Where(w => w is not ("همان" or "خود" or "ان" or "این")).ToList() is { Count: > 0 } called && !called.Any(w => w is "درخواست" or "ثبت" or "کسی" or "شخص" or "نفر" or "همکار" or "کارمند"))
        {
            theirs = Passages.LastOrDefault(p => p.Person && p.Who.Any(w => w.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs) && called.All(x => ComposerText.Words(w.Actor.Name ?? w.Actor.Text).Contains(x))));
            if (theirs is not null && theirs != (Passages.FirstOrDefault(p => p.Act == Act.Start) ?? Passages.FirstOrDefault(p => p.Who.Count > 0))) back = "previous"; else theirs = null;
        }
        // «اگر رد شد اداره حقوقی بررسی می‌کند»: someone works on it, that is a step
        if (back is "end" or "continue" && who.Count > 0) return null;
        var p = New(Act.Reject, c);
        p.Back = back;
        if (back == "previous") p.BackTo = theirs ?? GoesTo(c);
        // «در هر سه حالت، …»
        var sentence = Text.Clauses.Where(x => x.Sentence == c.Sentence).SelectMany(x => x.At).ToList();
        if (sentence.Count > 0 && Enumerable.Range(Math.Max(0, sentence[0] - 6), sentence[^1] - Math.Max(0, sentence[0] - 6) + 1).Any(i => W(i) == "هر" && W(i + 1) is "دو" or "سه" && W(i + 2) is "حالت" or "صورت" or "مورد"))
        {
            p.Everywhere = true;
            p.Since = sentence.Concat(Enumerable.Range(Math.Max(0, sentence[0] - 6), Math.Min(6, sentence[0]))).Any(i => W(i) == "هر" && W(i + 1) == "سه") ? 3 : 2;
        }
        return p;
    }

    /// <summary>The passage a refused case goes back to, when the words name one: whose step («به رئیس شعبه برمی‌گردد»), which stage («به مرحلهٔ ۲
    /// بازمی‌گردد») or which work («به مرحلهٔ بررسی مدارک»); null for the one right before.</summary>
    private Passage? GoesTo(Clause c)
    {
        var steps = Passages.Where(p => p.Person || p.Act == Act.Start).ToList();
        if (_who.All(c, labelled: true).Where(a => a.Part == SaidActor.Toward && a.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs)).Select(a => a.Actor).FirstOrDefault() is { } to)
            return steps.LastOrDefault(p => p.Who.Any(w => SameWho(w.Actor, to)));
        if (c.At.Where(i => W(i - 1) is "به" or "برگردد" or "برمیگردد" or "گردد" || W(i - 2) == "به").Select(i => Text.StageAt(i)).FirstOrDefault(x => x is not null) is { } stage)
            return Passages.LastOrDefault(p => (p.Person || p.Act == Act.Start) && p.Clauses.Any(x => x.Stage == stage.Stage));
        if (c.At.FindIndex(i => W(i) is "مرحله" or "گام") is >= 0 and var at && at + 1 < c.At.Count && W(c.At[at + 1]) is not ("قبل" or "قبلی" or "پیش" or "پیشین"))
        {
            var telling = Telling(c.At.Skip(at + 1).TakeWhile(i => !Comes(c.With([i])))).Where(w => w is not ("گردد" or "برگردد")).ToList();
            if (telling.Count > 0) return steps.LastOrDefault(p => telling.Count(w => p.Words.Any(x => Same(W(x), w))) >= Math.Max(1, telling.Count * 0.6));
        }
        return WorkOf(c.At);
    }

    private static readonly string[][] Passed = Lexicon.Phrases("مهلت", "موعد", "زمان مقرر", "وقت", "فرصت", "سررسید", "این مدت", "ان مدت", "این زمان", "ان زمان", "زمان تعیین شده", "زمان مشخص شده", "زمان گفته شده", "این بازه");
    private static readonly HashSet<string> Over = Lexicon.Set("گذشت گذشته بگذرد سپری تمام پایان منقضی تجاوز رسید تاخیر دیر رد");

    /// <summary>A condition that a deadline passed or something was not done in time.</summary>
    public bool Late(Clause c)
    {
        var words = Words(c.At);
        if (words.Any(w => w is "تاخیر" or "دیرکرد")) return true;
        // «چنانچه این مهلت به پایان نرسیده باشد»: there is time yet
        if (words.FindIndex(w => w is "پایان" or "اتمام" or "تمام" or "سر") is >= 0 and var ends && words.Skip(ends + 1).Take(2).Any(Lexicon.Negative.Contains) && c.At.Any(i => Text.Starts(i, Passed) > 0) && !Text.Durations.Any(d => c.At.Contains(d.From))) return false;
        if (c.At.Any(i => Text.Starts(i, Passed) > 0) && words.Any(w => Over.Contains(w) || Lexicon.Negative.Contains(w))) return true;
        // «مدیر واحد باید ظرف ۲ روز نظر بدهد. اگر جواب نداد …»
        if (words.Any(w => w is "جواب" or "پاسخ" or "پاسخی" or "جوابی" or "اقدام" or "اقدامی" or "نظر" or "نظری") && words[^1] is "نداد" or "ندهد" or "نده" or "نکرد" or "نکند" or "نکنه" && words.Count <= 7
            && Passages.LastOrDefault(p => p.Person && p.Clauses.Count > 0 && p.Clauses[0].Index < c.Index) is { } timed && (timed.Due is not null || Text.Durations.Any(d => d.Kind == SaidDuration.Deadline && (timed.Clauses.Any(x => x.At.Contains(d.From)) || Text.Clauses.Any(x => x.Index > timed.Clauses[0].Index && x.Index < c.Index && x.At.Contains(d.From)))))) return true;
        // «اگر دو روز گذشت | و تأیید نکرد»
        return Text.Durations.Any(d => c.At.Contains(d.From)) && (words.Any(Lexicon.Negative.Contains) || words.Count <= 5 && words.Any(w => w is "گذشت" or "بگذرد" or "گذشته" or "بگذره"));
    }

    /// <summary>Late by a time that is said there, not by how much some delay is («اگر مدت تأخیر بیشتر از ۱۰ روز بود»).</summary>
    private bool Overdue(Clause c) => Late(c) && (Text.Durations.Any(d => c.At.Contains(d.From)) || c.At.Any(i => Text.Starts(i, Passed) > 0))
        && !c.At.Any(i => Text.Starts(i, Lexicon.More) > 0 || Text.Starts(i, Lexicon.Less) > 0 || Text.Starts(i, Lexicon.AtLeast) > 0);

    /// <summary>What a case does when somebody is late, without anybody: «end» or «continue» (<see cref="PlanEscalation.Action"/>); null for anything somebody does.</summary>
    private string? ByItself(Clause c, List<string> words)
    {
        // («گزارش تأیید شده فرض می‌شود»: a paper; «… به مدیر گزارش شود»: telling)
        if (words.Where((w, k) => Lexicon.Inform.Contains(w) || Lexicon.Warn.Contains(w) || w is "ارجاع" or "واگذار" or "محول" or "سپرده" || w == "گزارش" && k + 1 < words.Count && words[k + 1] is "داده" or "می" or "شود" or "میشود" or "بشود" or "میشه" or "بشه" or "کنید" or "کن" or "دهید" or "بدهید" or "کند" or "میکند").Any() || words.Count > 12) return null;
        var ends = words[^1] is "شود" or "میشود" or "بشود" or "گردد" or "میگردد" or "شه" or "میشه" or "بشه" or "است" or "یابد" or "مییابد" or "رود" or "میرود" or "برود" or "بره" or "میره" or "کند" or "میکند" or "کنید" or "کن";
        if (!ends || words.Any(Lexicon.Negative.Contains) || words.Contains("نمی")) return null;
        if (c.At.Any(i => Text.Starts(i, ToNext) > 0) || words.Any(w => w is "تلقی" or "محسوب" or "منظور" or "فرض" or "خودکار" or "اتوماتیک") && words.Any(w => Lexicon.Approve.Contains(w) || w is "موافقت" or "موافق")
            // («قرارداد تمدید شده حساب می‌شود»: as if it had been done)
            || words.FindIndex(w => w is "تلقی" or "محسوب" or "منظور" or "فرض" or "حساب") is > 1 and var taken && words[taken - 1] == "شده" && !words.Any(w => w is "رد" or "لغو" or "منتفی" or "باطل" or "منقضی" or "مختومه" or "بسته")) return "continue";
        var it = words.Any(w => w is "درخواست" or "پرونده" or "تیکت" or "شکایت" or "تقاضا" or "فرایند" or "روال" or "پیشنهاد" or "کار" or "موضوع" or "سفارش" or "رزرو" or "نوبت" or "ثبتنام" or "خودکار" or "اتوماتیک") || words.Count <= 3;
        return it && (Back(c.At) == "end" || words.Any(w => w is "رد" or "لغو" or "منتفی" or "باطل" or "منقضی" or "حذف" or "ابطال" or "کنسل")) ? "end" : null;
    }

    private Passage? Remind(Clause c)
    {
        var words = Words(c.At);
        // («اگر جواب نداد به مدیر امور شعب گزارش داده شود»)
        var reports = words.IndexOf("به") is >= 0 and var to1 && (to1 <= 3 || Text.Durations.Any(d => c.At.IndexOf(d.To) is >= 0 and var over && over < to1 && to1 - over <= 3)) && words.IndexOf("گزارش") is > 1 and var tells1 && tells1 + 1 < words.Count && words[tells1 + 1] is "داده" or "می" or "شود" or "میشود" or "میشه" or "بشه" or "بدهید" or "بده" or "کنید" or "کن" or "بدین";
        // («اگر دیر شد موضوع به معاون فنی اعلام می‌شود»)
        reports |= words.IndexOf("به") is >= 0 and var to2 && words.IndexOf("اعلام") is var told2 && told2 > to2 + 1 && told2 >= words.Count - 4 && !words.Contains("را");
        // («اگر تا ۲ روز جواب نداد به مدیر بالاتر می‌رود»: handed over to them)
        var goes = c.Under is { } waits && Overdue(waits) && words.IndexOf("به") is >= 0 and <= 4 and var to0 && to0 < words.Count - 2 && !words.Contains("را") && words[^1] is "رود" or "میرود" or "برود" or "بره" or "میره" or "رسد" or "میرسد" or "برسد" or "برسه" or "میرسه" or "منتقل" || words.Contains("منتقل") && c.Under is not null;
        if (!reports && !goes && !words.Any(w => Lexicon.Remind.Contains(w) || Lexicon.Inform.Contains(w))) return null;
        var all = _who.All(c);
        // (a stage it goes on to is nobody)
        if (goes && !words.Any(w => Lexicon.Remind.Contains(w) || Lexicon.Inform.Contains(w)) && !all.Any(a => a.Part == SaidActor.Toward && a.Actor.Kind != ActorKinds.Initiator)) return null;
        var p = New(Act.Escalate, c);
        var first = all.FirstOrDefault(a => a.Part == SaidActor.Toward) ?? all.FirstOrDefault();
        p.Toward = first is { } to ? Beside(to, all) : null;
        p.TheirBoss = first is null ? words.Any(Above.Contains) : p.Toward!.Or is null && TheirBoss(first);
        p.Channel = words.Any(w => w is "ارجاع" or "واگذار" or "سپرده" or "محول") || goes && !words.Any(w => Lexicon.Inform.Contains(w) || Lexicon.Warn.Contains(w)) ? "reassign" : p.Toward is null && !p.TheirBoss ? "remind" : "notify";
        p.Everywhere = EachOne(c);
        Timing(p, c);
        return p;
    }

    /// <summary>«به مدیر مالی و معاون شعبه»: with those named right after them.</summary>
    private PlanActor Beside(SaidActor first, List<SaidActor> all)
    {
        var (last, with) = (first, first.Actor);
        foreach (var next in all.Where(a => a.From > first.To).OrderBy(a => a.From))
        {
            if (next.From <= last.To || next.From - last.To > 3 || SameWho(next.Actor, first.Actor) || !(Text.Tokens[next.From].Comma || Enumerable.Range(last.To + 1, next.From - last.To - 1) is var between && between.Any() && between.All(i => W(i) is "و" or "یا" or "به" or "هم" or "نیز"))) break;
            with = ActorReader.Either(with, next.Actor);
            last = next;
        }
        return with;
    }

    /// <summary>«درخواست‌هایی که مبلغ آن‌ها کمتر از … است نیازی به تأیید رئیس شعبه ندارند».</summary>
    private Passage? Exempt(Clause c, List<string> words)
    {
        // «وثایق تا ۳ میلیارد تومان مشمول بند ۲ نیستند»، «حمل وجه ریالی مشمول ماده ۳ نیست»
        if (c.At.FindIndex(i => W(i) is "مشمول" or "شامل" or "شمول" or "نیازی" or "نیاز" or "رعایت") is > 0 and var under && c.At.Skip(under + 1).Take(5).Select(i => Text.StageAt(i)).FirstOrDefault(x => x is not null) is { } stage)
        {
            var upto = W(c.At[under - 1]) == "از" ? under - 1 : under;
            var about = New(Act.Exempt, c.With([.. c.At.Take(upto)]));
            about.OfStage = stage.Stage;
            about.Included = !words.Any(Lexicon.Negative.Contains) && !words.Any(w => w is "مستثنا" or "مستثنی" or "معاف" or "خارج");
            return about;
        }
        var need = c.At.FindIndex(i => W(i) is "نیازی" or "نیاز");
        if (need < 0 || need + 2 >= c.At.Count || W(c.At[need + 1]) != "به" || !words.Any(Lexicon.Negative.Contains)) return null;
        if (!c.Inline && c.Under is null) return null;
        var p = New(Act.Exempt, c);
        p.Who.AddRange(_who.All(c).Where(a => a.From > c.At[need + 1]));
        return p;
    }

    // ================================================================== notifications, waits, systems, approvals

    private static string? ChannelOf(IEnumerable<string> words)
    {
        foreach (var w in words)
        {
            if (w is "پیامک" or "پیامکی" or "sms") return "sms";
            if (w is "ایمیل" or "ایمیلی" or "رایانامه" or "email") return "email";
        }
        return null;
    }

    private Passage? Notice(Clause c, List<string> words, List<SaidActor> who)
    {
        // «اداره بازرسی هم در جریان قرار بگیرد»، «رئیس شعبه باخبر شود»: whoever is said is told
        if (c.HasVerb && (words.IndexOf("جریان") is > 0 and var known && words[known - 1] == "در" && words.Skip(known).Any(w => w is "قرار" or "باشد" or "باشه" or "گذاشته" or "بگذارید" or "بگذارند" or "بگذار" or "بذارید" or "بذار" or "بذارن" or "گذارد" or "باشند" or "باشن")
                          || words.Any(w => w is "باخبر" or "خبردار" or "مطلع") && words[^1] is "کن" or "کنید" or "بکنید" or "کنند" or "کنن" or "کند" or "شود" or "شوند" or "بشود" or "بشه" or "بشن" or "باشد" or "گردد" or "گردند"))
        {
            var kept = New(Act.Notify, c);
            kept.Channel = ChannelOf(words);
            var all0 = _who.All(c, labelled: true);
            if (c.At.FindIndex(i => W(i) == "را") is > 0 and var ra && _who.All(c.With([.. c.At.Take(ra)]), labelled: true).LastOrDefault() is { } object0) { kept.Toward = object0.Actor; return kept; }
            kept.Toward = (all0.FirstOrDefault(a => a.Part == SaidActor.Subject) ?? all0.LastOrDefault(a => a.Part is not SaidActor.Aside))?.Actor;
            // «نگهبانی هم خبردار بشه»: somebody the organisation has no name for
            if (kept.Toward is null && c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0).TakeWhile(i => W(i) is not ("هم" or "نیز" or "باخبر" or "خبردار" or "مطلع" or "در" or "باید" or "از")).ToList() is { Count: >= 1 and <= 4 } named && !named.Any(i => Lexicon.Work.Contains(W(i)) || W(i) is "که" or "را" or "نتیجه"))
                kept.Toward = new PlanActor { Text = Text.Raw(named), Kind = ActorKinds.Role, Name = Text.Raw(named) };
            if (kept.Toward is not null) return kept;
        }
        var verb = VerbNoun(c);
        // («حساب کاربری و ایمیل می‌سازد»، «ایمیل سازمانی را فعال می‌کند»: the address itself — but «او را مطلع می‌سازد» tells)
        if (c.HasVerb && words.Contains("ایمیل") && (verb is "ایجاد" or "فعال" or "تعریف" or "ساخته" || verb == "ایمیل" && words[^1] is "سازد" or "میسازد" or "بسازد" or "سازند" or "میسازند" or "بسازند" or "سازه" or "میسازه" or "بسازه")) return null;
        // («نیاز به نیرو را با عنوان شغل، تعداد و … اعلام می‌کند»: what is declared, to nobody)
        var informs = words.Any(Lexicon.Inform.Contains) || c.HasVerb && words.Any(Lexicon.Warn.Contains) && _who.All(c).Any(a => a.Part == SaidActor.Toward) || (verb is "اعلام" or "ابلاغ" && c.At.Any(i => W(i) == "به" && W(i - 1) is not ("نیاز" or "نیازمند" or "احتیاج" or "مربوط" or "علاقه" or "تمایل" or "عضویت" or "دسترسی" or "ورود" or "اعتراض" or "نسبت" or "متعلق")))
            // «به کمیته حسابرسی گزارش داده می‌شود»
            || c.HasVerb && words.IndexOf("به") is >= 0 and <= 3 && words.IndexOf("گزارش") is > 1 and var tells0 && tells0 + 1 < words.Count && words[tells0 + 1] is "داده" or "می" or "شود" or "میشود" or "گردد" or "میدهد" or "میدهند" or "دهد" && !words.Contains("را") && _who.All(c).Any(a => a.Part == SaidActor.Toward);
        if (!informs) return null;
        // «ایمیل به کارمند که پرداخت شد»: a note without its own verb, and what it says
        var open = c.At.TakeWhile(i => Text.Starts(i, Lexicon.Leads) > 0).Count();
        if (c.HasVerb && open + 1 < c.At.Count && Lexicon.Inform.Contains(W(c.At[open])) && W(c.At[open + 1]) == "به" && c.At.FindIndex(open, i => W(i) == "که") is > 0 and var says && !c.At.Take(says).Any(i => Lexicon.Finite.Contains(W(i)) || Lexicon.Continuous.Contains(W(i))))
        {
            if (Notice(new Clause { Index = c.Index, Sentence = c.Sentence, Part = c.Part, Stage = c.Stage, At = [.. c.At.Take(says)], Under = c.Under, Otherwise = c.Otherwise, Loose = c.Loose }, [.. words.Take(says)], []) is not { } note) return null;
            note.Message = Text.Raw([.. c.At.Skip(says + 1)]);
            return note;
        }
        // «یک پیامک برای کارمند برود | که پولش واریز شد»، «یه پیام میره واسه خود طرف که بیاد …»: the message goes to somebody
        if ((c.HasVerb || c.At.Any(i => Lexicon.Leads2.Contains(W(i)))) && c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0 || W(i) is "یک" or "فقط" or "هم").ToList() is { Count: > 1 } sent && Lexicon.Inform.Contains(W(sent[0])) && W(sent[0]) is not ("اطلاع" or "خبر")
            && sent.Skip(1).Take(7).Any(i => Lexicon.Leads2.Contains(W(i)) || W(i) is "میره" or "میاد" or "زده" or "بزن" or "بزنید" or "بفرست" or "بفرستید") && sent.Skip(1).Take(8).ToList().FindIndex(i => W(i) is "برای" or "به") is >= 0 and var to0)
        {
            var that = sent.FindIndex(i => W(i) == "که");
            var body = that > 0 ? sent.Take(that).ToList() : sent;
            var told = New(Act.Notify, c);
            told.Channel = ChannelOf(words);
            var whom = _who.All(c.With(body), labelled: true).FirstOrDefault(a => a.From > sent[to0 + 1] - 1);
            told.Toward = whom?.Actor ?? (body.Any(i => W(i) is "طرف" or "خود") || Text.Tokens[sent[to0 + 1]].Owned ? new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator } : _who.After(c.With(body), W(sent[to0 + 1])));
            if (that > 0 && that + 1 < sent.Count) told.Message = Text.Raw([.. sent.Skip(that + 1)]);
            return told;
        }
        // a field named «ایمیل» or «پیام» in a list is no notification
        if (c.HasVerb && !(verb is not null && (Lexicon.Inform.Contains(verb) || verb is "گزارش" or "ارسال" or "فرستاده" or "زده" or "داده" or "اعلام" or "ابلاغ" or "رسانده" or "متقاضی" or "مشتری" or "رسد" or "بدن" or "دهید" or "دهند" or "دهیم"))
            && !(verb is not null && Lexicon.Warn.Contains(verb)) && !(c.At.Any(i => W(i) == "اطلاع" && W(i - 1) == "به"))) return null;
        if (!c.HasVerb && c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0 || W(i) == "اول").Take(2).All(i => !Lexicon.Inform.Contains(W(i)))) return null;
        var p = New(Act.Notify, c);
        var all = _who.All(c);
        // «به متقاضی پیامک …»، «به اطلاع متقاضی می‌رسد»، «اطلاع نتیجه به متقاضی»
        p.Toward = (all.FirstOrDefault(a => a.Part == SaidActor.Toward) ?? all.FirstOrDefault(a => a.Part == SaidActor.Of && W(a.From - 1) is "اطلاع")
            // «در کارتابل خود همکار اعلان بیاید»
            ?? all.FirstOrDefault(a => W(a.From - 1) is "کارتابل" or "صندوق" || W(a.From - 1) == "خود" && W(a.From - 2) == "کارتابل"))?.Actor ?? _who.After(c, "به");
        // «بهش خبر بدن»: whoever started
        if (p.Toward is null && c.HasVerb && W(c.At[^1]) is "است" or "هست") return null;
        if (p.Toward is null && c.At.Any(i => W(i) is "به" or "برای" && Text.Tokens[i].Owned || W(i) == "طرف")) p.Toward = new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator };
        // «به او پیامک زده شود»: whoever asked is waiting for the answer
        if (p.Toward is { } him && ComposerText.Norm(him.Text) is "او" or "وی" or "ایشان" or "انها" or "خودش" or "خود او") p.Toward = new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator };
        // («یک کد به شماره جدید پیامک می‌شود»: to whoever has it)
        if (p.Toward is { Kind: ActorKinds.Role, Name: { } number } && ComposerText.Words(number).Select(Lexicon.Read).FirstOrDefault() is "شماره" or "موبایل" or "تلفن" or "همراه" or "ایمیل" or "نشانی" or "گوشی") p.Toward = new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator };
        p.Channel = ChannelOf(words);
        p.Who.AddRange(who.Where(w => w.Part is SaidActor.Subject or SaidActor.By));
        return p;
    }

    /// <summary>The information some words name whole, where somebody is said to enter it.</summary>
    private (Passage In, int At, bool Whole)? Entry(IReadOnlyList<int> at)
    {
        var said = at.Where(i => Text.Starts(i, Lexicon.Leads) == 0).Select(W).Where(w => !Lexicon.Filler.Contains(w)).ToList();
        if (said.Count == 0) return null;
        foreach (var p in Passages.AsEnumerable().Reverse())
            for (var i = 0; i < p.Labels.Count; i++)
                if (ComposerText.Words(p.Labels[i].Label).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w)).ToList() is var label && label.Count == said.Count && label.Zip(said).All(x => ProcessText.SameWord(x.First, x.Second))) return (p, i, true);
        return null;
    }

    private Passage? Pause(Clause c, List<string> words, List<SaidActor> who)
    {
        var said = Text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Wait && c.At.Contains(d.From));
        // «هیچ‌کدام منتظر دیگری نمی‌ماند»
        if (words.Contains("نمی") || (said is null && !words.Contains("صبر"))) return null;
        if (who.Count > 0 || !(words.Any(Lexicon.Waiting.Contains) || (said is not null && !words.Any(w => Lexicon.Work.Contains(w))))) return null;
        var p = New(Act.Wait, c);
        p.Pause = said?.Iso ?? Text.Durations.FirstOrDefault(d => c.At.Contains(d.From))?.Iso;
        return p;
    }

    /// <summary>What is said to be done when the time is over, without the words of the time; null where the clause only waits.</summary>
    private Clause? Then(Clause c, List<string> words)
    {
        if (!c.HasVerb || c.IsCondition || words.Any(w => Lexicon.Waiting.Contains(w) || w is "گذشت" or "بگذرد" or "گذشته" or "بگذره" or "طول" or "میکشد" or "بکشد" or "کشد")) return null;
        if (Text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Wait && c.At.Contains(d.From)) is not { } time) return null;
        var (from, to) = (c.At.IndexOf(time.From), c.At.IndexOf(time.To));
        while (from > 0 && W(c.At[from - 1]) is "بعد" or "پس" or "از" or "گذشت" or "با") from--;
        while (to + 1 < c.At.Count && (W(c.At[to + 1]) is "بعد" or "دیگر" or "هم" or "بعدش" || W(c.At[to + 1]) == "پس" || W(c.At[to + 1]) == "از" && to + 2 < c.At.Count && W(c.At[to + 2]) is "ان" or "این" || W(c.At[to + 1]) is "ان" or "این" && W(c.At[to]) == "از")) to++;
        var rest = c.At.Where((_, k) => k < from || k > to).ToList();
        return rest.Count(i => Text.Starts(i, Lexicon.Leads) == 0) >= 2 && !Text.Durations.Any(d => rest.Contains(d.From)) ? c.With(rest) : null;
    }

    private static bool IsSystem(Clause c, List<string> words) =>
        c.HasVerb && (words.Any(w => w is "خودکار" or "اتوماتیک" or "سیستمی" || w == "استعلام" && !words.Any(x => x is "قیمت" or "قیمتها" or "بها" or "هزینه" or "پیشفاکتور" or "موجودی" or "فروشنده")) || (words.Contains("جدول") && words.Contains("تصمیم"))
            || (words.Where((w, i) => w is "سامانه" or "سیستم" && (i == 0 || words[i - 1] is "توسط" or "خود" or "،") && i < 6).Any() && words.Any(w => w is "انجام" or "محاسبه" or "صادر" or "ایجاد" or "ثبت") && !words.Contains("میخوام"))
            || (words.Contains("ثبت") && words.Any(w => w is "فهرست" or "لیست" or "دفتر" or "بانک") && !words.Contains("را")));

    /// <summary>The noun half of the clause's verb («تأیید می‌کند» → تأیید).</summary>
    public string? VerbNoun(Clause c)
    {
        // («… فرم را پر می‌کند: نظر، مبلغ موافقت‌شده»: what is listed after it is none of the verb)
        for (var k = Listed(c) - 1; k >= 0; k--)
        {
            var w = W(c.At[k]);
            if (Text.Tokens[c.At[k]].InParens || Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Done.Contains(w) && k > 0 && w is "شده" or "کرده" || w is "باید") continue;
            // («خبر می‌دیم»: whatever comes after «می»)
            if (k == Listed(c) - 1 && k > 0 && Lexicon.Continuous.Contains(W(c.At[k - 1])) && Text.Tokens[c.At[k]].Before.Length == 0) continue;
            return w;
        }
        return null;
    }

    /// <summary>Where a list after the clause's verb begins («… را پر می‌کند | : نام، مبلغ»), else its end.</summary>
    private int Listed(Clause c) => c.At.Count > 2 && c.At.FindIndex(1, i => Text.Tokens[i].Colon && !Text.Tokens[i].InParens) is > 1 and var list && (Lexicon.Finite.Contains(W(c.At[list - 1])) || Lexicon.JoinedVerb(W(c.At[list - 1]))) ? list : c.At.Count;

    private bool Approves(Clause c, List<string> words)
    {
        if (!c.HasVerb) return (words.Any(w => Lexicon.Approve.Contains(w) || w == "تصمیم") || words.Count > 0 && words[0] == "مجوز") && !words.Contains("اساس");
        if (Permits(words)) return true;
        // (not what is listed after the verb: «… را پر می‌کند: نظر، مبلغ موافقت‌شده»)
        if (Listed(c) is var listed && listed < c.At.Count) c = c.With([.. c.At.Take(listed)]);
        // «کمیته رأی نهایی می‌دهد»
        if (words.Contains("رای") && !words.Contains("را") && words[^1] is "دهد" or "دهند" or "بدهد" or "بدهند" or "میدهد" or "میده" or "میدن" or "بده" or "بدن") return true;
        // «اجازه شکستن قفل را می‌دهد»، «مجوز خروج کالا را می‌دهد»: whatever it is given for
        if (words[^1] is "دهد" or "دهند" or "بدهد" or "بدهند" or "میدهد" or "میدهند" or "میده" or "میدن" or "بده" or "بدن" && words.FindLastIndex(w => w is "را" or "رو") is > 0 and var ra0 && words.FindLastIndex(ra0 - 1, w => w is "اجازه" or "مجوز") is >= 0 and var leave && ra0 - leave <= 7
            && (leave == 0 || words[leave - 1] is not ("از" or "بدون" or "با" or "به" or "و" or "شماره" or "تصویر" or "فایل" or "تاریخ" or "متن" or "صدور")) && !words.Skip(ra0 + 1).Any(w => w is "به" or "تحویل" or "ارایه" or "نشان")) return true;
        var noun = VerbNoun(c);
        if (noun is null) return false;
        // («کد تأیید می‌فرستد»)
        var given = c.At.FindLastIndex(i => W(i) == noun);
        var code = given > 0 && Lexicon.CodeOf(W(c.At[given - 1]), noun, given + 1 < c.At.Count ? W(c.At[given + 1]) : "", given + 2 < c.At.Count ? W(c.At[given + 2]) : "");
        if (Lexicon.Approve.Contains(noun) && !code || Lexicon.Decide.Contains(noun)) return true;
        for (var k = 0; k < c.At.Count; k++)
        {
            if (!Lexicon.Approve.Contains(W(c.At[k])) || Text.Tokens[c.At[k]].InParens || Text.Tokens[c.At[k]].Quoted) continue;
            var before = k > 0 ? W(c.At[k - 1]) : "";
            if (Lexicon.CodeOf(before, W(c.At[k]), k + 1 < c.At.Count ? W(c.At[k + 1]) : "", k + 2 < c.At.Count ? W(c.At[k + 2]) : "")) continue;
            if (before is "از" or "بدون" || before is "بعد" or "پس" && !Text.OnlyLeads(c.At.Take(k).ToList()) || (before == "با" && Text.Tokens[c.At[k]].Before.Length == 0 && k < 3)) continue;
            // «به تأیید رئیس شعبه می‌رسد»، «جهت تأیید به … ارجاع می‌شود»، «تأیید نهایی می‌کند»، «تأیید یا رد می‌کند»، «تأیید … الزامی است»
            // «تأیید نهایی را انجام می‌دهد»، «تأیید درخواست با مدیر مالی است»
            // («(مهلت: ۴ ساعت کاری)» after it is no part of it)
            if (noun == "انجام" && c.At.FindIndex(k, i => W(i) == "را") is > 0 and var ra && ra - k <= 4 || Text.OnlyLeads(c.At.Take(k).ToList()) && W(c.At.LastOrDefault(i => !Text.Tokens[i].InParens, c.At[^1])) is "است" or "هست" or "باشد" or "باشه" && c.At.Skip(k + 1).Any(i => W(i) is "با" or "عهده" or "دست" or "کار" or "وظیفه")) return true;
            if (before is "به" or "باید" or "جهت" or "برای" or "مورد" || noun is "نهایی" or "لازم" or "الزامی" or "ضروری" or "ضرورت" or "کافی" or "رد" or "نیاز" or "گرفته" or "اقدام"
                || c.At.Skip(k + 1).Take(3).Any(i => Lexicon.Finite.Contains(W(i)) || Lexicon.Continuous.Contains(W(i)) || Lexicon.JoinedVerb(W(i)))) return true;
        }
        return false;
    }

    // ================================================================== deadlines, the start

    /// <summary>Words of a deadline that name no work («این مرحله نباید بیشتر از ۲ روز طول بکشد» is not about «برای مبلغ بیشتر از …»).</summary>
    private static readonly HashSet<string> HowLong = Lexicon.Set("کار ظرف حداکثر حداقل مدت وقت مهلت فرصت زمان کاری طول صورت بیشتر بیش کمتر بالای بالاتر نباید باید نهایتا روز ساعت هفته تمام پایان انجام");

    private void Deadlines()
    {
        // «پیمانکار ۲۴ ساعت وقت دارد، بقیه تا آخر همان روز»: all the others of those the cases went to
        var rest = new List<(List<Passage> Of, string Due)>();
        foreach (var d0 in Text.Durations.Where(d => d.Kind == SaidDuration.Deadline && Text.PartOf(d.From) == 0))
        {
            var d = d0;
            if (Enumerable.Range(Math.Max(0, d.From - 5), Math.Min(5, d.From)).Any(i => W(i) is "بقیه" or "سایرین" or "مابقی" or "دیگران" && Text.SentenceOf(i) == Text.SentenceOf(d.From) && Enumerable.Range(i + 1, d.From - i - 1).All(j => W(j) is "شان" or "انها" or "هم" or "تا" or "ظرف" or "حداکثر" or "فقط" or "همه" or "هرکدام" or "هر" or "کدام"))
                && Passages.Where(p => p.Person && p.Clauses.Any(c => c.At.Count > 0 && c.At[^1] < d.From)).Reverse()
                    // (what one of them writes besides may be told between)
                    .SkipWhile((p, n) => !p.Conditional && n < 2).TakeWhile(p => p.Conditional).ToList() is { Count: > 1 } others0)
            {
                rest.Add((others0, d.Iso));
                continue;
            }
            // «هر مرحله ۲ روز کاری، فقط پرداخت ۵ روز کاری»: the second is of that step
            if (d.Scope == SaidDuration.Each && Text.Durations.LastOrDefault(x => x.To < d0.From && x.Scope == SaidDuration.Each && Text.ClauseAt(x.From).Sentence == Text.ClauseAt(d0.From).Sentence) is { } common
                && Telling(Enumerable.Range(common.To + 1, d.From - common.To - 1)).Where(w => w is not ("فقط" or "تنها" or "جز" or "ولی")).ToList() is { Count: > 0 } alone0
                && Passages.LastOrDefault(p => p.Person && alone0.All(w => p.Words.Any(x => Same(W(x), w)) || (p.Title is { } t && ComposerText.ContainsWords(t, w)))) is { } that) { that.Due = d.Iso; continue; }
            if (d.Scope == SaidDuration.Case) { CaseDue ??= d.Iso; continue; }
            var clause = Text.ClauseAt(d.From);
            // («نظر مدیریت دربارهٔ این توصیه تا پانزده روز دیگر اعلام شود»: words that were left out)
            if (d.Scope == SaidDuration.Step && _left.Contains(clause.Index) && !_deadlines.Any(x => x.Clause.Index == clause.Index) && !Passages.Any(p => p.Clauses.Any(c => c.Index == clause.Index))) continue;
            // («تا پایان مهلت ارسال پیشنهاد صبر می‌کنیم»: how long the wait is, and nobody's deadline)
            if (Passages.Any(p => p.Act == Act.Wait && p.Pause is { } pause && ProcessText.SameTime(pause, d.Iso) && p.Clauses.Any(c => c.At.Contains(d.From)))) continue;
            var before = Passages.Where(p => p.Person && p.Clauses.Any(c => c.Index < clause.Index)).ToList();
            // («همه باید ظرف سه روز پاسخ بدهند»)
            var all = _deadlines.Any(x => x.Clause.Index == clause.Index && x.Who.Count == 0 && OfThem(x.Clause) == 0);
            if (d.Scope == SaidDuration.Each || all)
            {
                var said = Words(clause.At);
                // «هر کدام باید ظرف سه روز پاسخ بدهند» right after the ways of a decision: of those, whichever the case takes, and of whoever did the same before; not of whoever took the case down
                // («هر کس دو روز وقت دارد»: whoever does anything)
                if (!said.Any(w => w is "مرحله" or "مراحل" or "گام" or "گامها" or "کار" or "کس" or "هرکس") && WaysBefore(before, clause) is { Count: > 1 } ways)
                {
                    var alike = before.Where(p => !ways.Contains(p) && ways.Any(w => w.Act == p.Act && (p.Act == Act.Approve || SameVerb(p, w)))).ToList();
                    foreach (var p in ways.Concat(alike)) p.Due ??= d.Iso;
                    if (before.Skip(1).Any(p => !ways.Contains(p) && !alike.Contains(p) && p.Due is null)) Remarks.Add($"شرح می‌گوید «{Pipeline.PlanParser.Short(Text.Raw(clause.At), 80)}»؛ این مهلت برای همان کارهایی گذاشته شد که شرح درست پیش از آن می‌گوید، نه برای مرحله‌های قبلی. اگر مهلت همهٔ مرحله‌هاست، بگویید.");
                    continue;
                }
                // «هر کدام ۸ ساعت وقت دارند» right after work done together: of that work
                if ((all || said.Contains("کدام") || said.IndexOf("این") is > 0 and var these && said[these - 1] == "از") && before.LastOrDefault() is { Together: true } last)
                    foreach (var p in before.Where(p => p.Together && p.Clauses[0].Sentence >= last.Clauses[0].Sentence - 1)) p.Due ??= d.Iso;
                // «هر کدام از این سه نفر …»، «این دو نفر هر کدام …»: of the last so many
                else if (said.FindIndex(w => w is "این" or "ان") is >= 0 and var few && few + 1 < said.Count && said[few + 1] is "دو" or "سه" or "چهار" && before.Count > 0)
                    foreach (var p in before.TakeLast(said[few + 1] == "دو" ? 2 : said[few + 1] == "سه" ? 3 : 4)) p.Due ??= d.Iso;
                else EachDue ??= d.Iso;
                continue;
            }
            if (_dueOf.TryGetValue(d.From, out var told))
            {
                foreach (var (of, who) in told) if (of.Who.Count > 1) of.Dues.Add((who, d.Iso)); else of.Due ??= d.Iso;
                continue;
            }
            var owner = Passages.FirstOrDefault(p => p.Clauses.Any(c => c.Index == clause.Index && c.At.Contains(d.From)) && (p.Person || p.Act == Act.Start));
            if (_deadlines.FirstOrDefault(x => x.Clause.Index == clause.Index) is { Clause: not null } alone)
            {
                // «مهلت اقدام موضوع بند ۵ دو روز کاری است»، «… در ماده ۳ برای اداره بازرسی ۱۵ روز کاری»: of that stage, or of one who works in it
                if (alone.Clause.At.Select(i => Text.StageAt(i)).FirstOrDefault(x => x is not null) is { } stage)
                {
                    var there = Passages.Where(p => p.Person && p.Clauses.Any(c => c.Stage == stage.Stage)).ToList();
                    var whose = _who.All(alone.Clause, labelled: true).FirstOrDefault()?.Actor;
                    if (whose is not null && there.FirstOrDefault(p => p.Who.Any(w => w.Actor.Kind == whose.Kind && w.Actor.Name == whose.Name)) is { } theirs)
                    {
                        if (theirs.Who.Count > 1) theirs.Dues.Add((whose, d.Iso)); else theirs.Due = d.Iso;
                    }
                    else foreach (var p in there.Take(1)) p.Due = d.Iso;
                    if (there.Count > 0) continue;
                }
                // «مهلت هر دو، سه روز کاری است»
                if (alone.Clause.At.Any(i => W(i) == "هردو" || W(i) is "هر" or "این" && W(i + 1) is "دو" or "سه"))
                {
                    foreach (var p in before.TakeLast(alone.Clause.At.Any(i => W(i) is "هر" or "این" && W(i + 1) == "سه") ? 3 : 2)) p.Due ??= d.Iso;
                    continue;
                }
                // «تطبیق فهرست حداکثر ۲ روز کاری و امحای برگه‌ها حداکثر ۱۰ روز کاری زمان می‌برد»: each with the words before it
                var others = Text.Durations.Where(x => x != d0 && alone.Clause.At.Contains(x.From) && x.Kind == SaidDuration.Deadline).ToList();
                if (others.Count > 0)
                {
                    var since = others.Where(x => x.To < d.From).Select(x => x.To).DefaultIfEmpty(-1).Max();
                    var named = Telling(alone.Clause.At.Where(i => i > since && i < d.From)).Where(w => !HowLong.Contains(w)).ToList();
                    if (named.Count > 0 && before.Select((p, i) => (p, i, s: named.Count(w => p.Words.Any(x => Same(W(x), w))) / (double)named.Count)).Where(x => x.s >= 0.5).OrderByDescending(x => x.s).ThenByDescending(x => x.i).Select(x => x.p).FirstOrDefault() is { } of) { of.Due ??= d.Iso; continue; }
                }
                // of whoever it names, else of the work its words name, else of what was just said
                var telling = Telling(alone.Clause.At.Where(i => i < d.From || i > d.To)).Where(w => !HowLong.Contains(w)).ToList();
                // («مهلت مدیر مالی سه روز است» names whose it is)
                var whom = alone.Who.Count > 0 ? alone.Who : [.. _who.All(alone.Clause, labelled: true).Where(w => W(w.From - 1) is "مهلت" or "فرصت" or "برای" or "وقت")];
                owner = whom.Count > 0 && (before.LastOrDefault(p => p.Who.Any(w => SameWho(w.Actor, whom[0].Actor)))
                    // «مدیر مستقیم یک روز وقت دارد. مدیر مستقیم تأیید می‌کند»: what they do is said after it
                    ?? Passages.FirstOrDefault(p => p.Person && p.Due is null && p.Clauses.Count > 0 && p.Clauses[0].Index > clause.Index && p.Who.Any(w => SameWho(w.Actor, whom[0].Actor)))) is { } its ? its
                    : alone.Who.Count > 0 ? null : telling.Count == 0 ? null : before.Select((p, i) => (p, i, s: telling.Count(w => p.Words.Any(x => Same(W(x), w))) / (double)telling.Count)).Where(x => x.s >= 0.5).OrderByDescending(x => x.s).ThenByDescending(x => x.i).Select(x => x.p).FirstOrDefault();
                // («مدیر مستقیم و بعد مدیر مالی تأیید می‌کنند. مدیر مستقیم ۲۴ ساعت و مدیر مالی ۴۸ ساعت فرصت دارند»: each their own)
                if (owner is { Who.Count: > 1 } several && whom.Count == 1 && several.Who.FirstOrDefault(w => SameWho(w.Actor, whom[0].Actor)) is { } one1) { several.Dues.Add((one1.Actor, d.Iso)); continue; }
                // («معاون شعبه دو روز وقت دارد» and he does nothing anywhere: nobody else's deadline)
                if (owner is null && alone.Who.Count > 0 && alone.Who.All(w => (!w.Guess || w.Actor.Kind == ActorKinds.Group) && w.Actor.Kind is ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit or ActorKinds.Person or ActorKinds.UnitManager)
                    && !Passages.Any(p => p.Who.Any(x => alone.Who.Any(w => x.Actor.Kind is ActorKinds.InitiatorManager && w.Actor.Kind == ActorKinds.UnitManager || (ComposerText.Words(x.Actor.Name ?? x.Actor.Text), ComposerText.Words(w.Actor.Name ?? w.Actor.Text)) is var (a, b) && (a.All(b.Contains) || b.All(a.Contains))))))
                {
                    Unplaced.Add(Text.Raw(alone.Clause.At));
                    continue;
                }
            }
            // («واحدهای مرتبط یک هفته فرصت دارند …»: of somebody or something no step speaks of)
            if (owner is null && _deadlines.FirstOrDefault(x => x.Clause.Index == clause.Index) is { Clause: { } lone, Who.Count: 0 } && W(lone.At[^1]) is "دارد" or "دارند" or "داره" or "دارن"
                && Telling(lone.At.Where(i => i < d.From || i > d.To)).Where(w => !HowLong.Contains(w)).ToList() is { Count: > 0 } about && !about.Any(w => Passages.Any(p => p.Words.Any(x => Same(W(x), w)))))
                Unplaced.Add(Text.Raw(lone.At));
            owner ??= before.LastOrDefault();
            if (owner is null) continue;
            // «تا ۵۰ میلیون … رئیس شعبه، … در غیر این صورت کمیته. مهلت تأیید دو روز کاری است.»: whichever of them it is
            if (_deadlines.Any(x => x.Clause.Index == clause.Index && x.Who.Count == 0) && owner == before[^1] && _who.All(clause, labelled: true).Count == 0) foreach (var p in Cases(owner)) p.Due ??= d.Iso;
            owner.Due ??= d.Iso;
        }
        foreach (var (of, due) in rest) foreach (var p in of) p.Due ??= due;
    }

    /// <summary>The ways of the decision told right before a clause: work under one condition and then another, the last of it no further back than the sentence before.</summary>
    private static List<Passage> WaysBefore(List<Passage> before, Clause c)
    {
        var ways = before.AsEnumerable().Reverse().TakeWhile(p => p.Conditional).Reverse().ToList();
        return ways.Count > 1 && ways.Any(p => p.When != ways[0].When || p.Otherwise != ways[0].Otherwise) && c.Sentence - ways[^1].Clauses[^1].Sentence is 0 or 1 ? ways : [];
    }

    /// <summary>The cases of one choice a passage closes («تا ۵۰ میلیون … رئیس شعبه، … در غیر این صورت کمیته اعتباری»).</summary>
    private List<Passage> Cases(Passage last)
    {
        var all = Passages.Where(p => p.Person).ToList();
        var to = all.IndexOf(last);
        if (!last.Otherwise || to < 0) return [last];
        var from = to;
        while (from > 0 && all[from - 1] is { When: not null, Otherwise: false } before && before.Act == last.Act && !before.Words.Any(i => W(i) is "هم" or "نیز") && !(from < to && all[from].When == before.When)) from--;
        return all[from..(to + 1)];
    }

    /// <summary>«برای هر مرحله فرم جدا می‌خواهم».</summary>
    public bool EachForm { get; }

    /// <summary>The form a passage says is filled in, by the name the text gives it («فرم «استعلام قیمت» را پر می‌کند»: <see cref="FormsText"/>); null for none.</summary>
    public string? FormOf(Passage p) => p.Clauses.Select(FormOf).FirstOrDefault(name => name is not null);

    /// <summary>The form one clause names so.</summary>
    public string? FormOf(Clause c)
    {
        for (var k = 0; k + 1 < c.At.Count; k++)
            // («پایین همین فرم «واحد محل کارآموزی» را انتخاب می‌کند»: a field of it)
            if (W(c.At[k]) is "فرم" or "برگه" or "کاربرگ" or "پرسشنامه" && !(k > 0 && W(c.At[k - 1]) is "همین" or "این" or "همان") && !Text.Tokens[c.At[k]].Quoted && (W(c.At[k + 1]) == "جداگانه" ? k + 2 : k + 1) is var at && at < c.At.Count && Text.Tokens[c.At[at]].Quoted)
                return Core.Persian.PersianText.Clean(Text.Raw([.. c.At.Skip(at).TakeWhile(i => Text.Tokens[i].Quoted)])).Trim('«', '»', ' ') is { Length: > 0 } name ? name : null;
        return null;
    }

    /// <summary>What somebody outside asked for, told before whoever takes it down starts the case («درخواست گشایش اعتبار»).</summary>
    public string? RequestedThing { get; private set; }

    /// <summary>The first passage is the start when it enters the case's information: whoever does it starts the case.</summary>
    private void First()
    {
        // words that say nothing yet («هر خبری باید این مسیر را برود:») are no start
        // («درخواست ثبت می‌شود، بعد بررسی می‌شود، رئیس شعبه آن را تأیید می‌کند»: once it was asked for, somebody looks at it)
        var asked = false;
        while (Passages.Count > 1 && Passages[0] is { Person: true, Who.Count: 0, Labels.Count: 0, Title: null } && Passages.Skip(1).Any(p => p.Person)
            && !(asked && Passages[0].Clauses is [var looks, ..] && Impersonal(looks) && Lexicon.Review.Contains(VerbNoun(looks) ?? "")))
        {
            asked |= Passages[0].Clauses.Any(c => c.HasVerb && Lexicon.Enter.Contains(VerbNoun(c) ?? "") && c.At.Any(i => W(i) is "درخواست" or "تقاضا" or "فرم" or "شکایت" or "گزارش"));
            foreach (var c in Passages[0].Clauses) Left(c);
            Passages.RemoveAt(0);
        }
        // «همکارانی که به مأموریت می‌روند باید ارز سفرشان را از بانک بگیرند. … کارمند درخواست ارز را با … ثبت می‌کند»: what it is for, then the start
        while (Passages.Count > 2 && Passages[0] is { Act: Act.Work, Labels.Count: 0, Conditional: false, Title: null, Due: null, Who: [{ Actor.Kind: ActorKinds.Initiator }] } && Passages[1] is { Act: Act.Work, Conditional: false, Labels.Count: > 0, Who: [{ Actor.Kind: ActorKinds.Initiator }] } fills
            // («کارمند درخواست را ثبت می‌کند. کارمند مبلغ را وارد می‌کند.»: one thing alone, said right after it; «سپس کارمند فاکتور را پیوست می‌کند» is done after it)
            && (fills.Labels.Count > 1 || fills.Title is null && fills.Clauses is [{ HasVerb: true, Under: null } enters1] && enters1.Sentence - Passages[0].Clauses[^1].Sentence is 0 or 1 && Text.Starts(enters1.At[0], Lexicon.Leads) == 0 && VerbNoun(enters1) is { } deed1 && Lexicon.Enter.Contains(deed1)
                && Passages[0].Clauses.Any(c => VerbNoun(c) is "ثبت" or "ارسال" or "تکمیل" or "پر" or "ارایه")))
        {
            foreach (var c in Passages[0].Clauses) Left(c);
            Passages.RemoveAt(0);
        }
        // «هر شعبه می‌تواند درخواست تجهیزات بدهد. رئیس شعبه نام کالا و تعداد را ثبت می‌کند»: who may ask for it, then who does
        if (Passages.Count > 2 && Passages[0] is { Act: Act.Work or Act.Start, Labels.Count: 0, Conditional: false, Title: null, Due: null, Clauses: [{ HasVerb: true } may] } && may.At.Any(i => W(i) is "تواند" or "توانند" or "میتواند" or "میتوانند" or "میتونه" or "میتونن" or "تونه" or "تونن")
            && Passages[1] is { Act: Act.Work, Conditional: false, Labels.Count: > 0, Who.Count: > 0, Clauses: [{ } asks, ..] } && asks.Sentence - may.Sentence == 1)
        {
            Left(may);
            Passages.RemoveAt(0);
        }
        // «واحد آموزش کارکنان را به دوره معرفی می‌کند. نام کارمند، عنوان دوره و تاریخ ثبت می‌شود»: what is written down of it, by nobody else
        if (Passages.Count > 2 && Passages[0] is { Act: Act.Work, Conditional: false, Title: null, Due: null, Who: [{ Actor.Kind: not ActorKinds.SameAs }, ..], Clauses: [.., { HasVerb: true } begun], Labels.Count: <= 1 } opens
            && Passages[1] is { Act: Act.Work, Conditional: false, Title: null, Who.Count: 0, Labels.Count: > 0, Clauses: [{ } written, ..] } told && written.Sentence - begun.Sentence == 1 && told.Clauses.All(c => !c.HasVerb || Impersonal(c)))
        {
            // («کسری صندوق را گزارش می‌کند. مبلغ کسری و تاریخ … ثبت می‌شود»: the thing itself is none of its details)
            opens.Labels.RemoveAll(l => ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray() is var its && (!Lexicon.IsData(its) || told.Labels.Any(t => ComposerText.Words(t.Label).Select(Lexicon.Read).Any(its.Contains))));
            opens.Labels.AddRange(told.Labels);
            opens.Clauses.AddRange(told.Clauses);
            Passages.RemoveAt(1);
            opens.Act = Act.Start;
            return;
        }
        // «مشتری از طریق شعبه درخواست می‌دهد. متصدی باجه کد ملی، … را وارد می‌کند»، «وراث مدارک … را تحویل می‌دهند. کارمند شعبه آن‌ها را ثبت می‌کند»: whoever takes
        // it down starts, with what the other brought
        // («پرونده را با این اطلاعات تشکیل می‌دهد: …»: the case is opened then)
        var opened = Passages.Count > 2 && Passages[1].Clauses.Any(c => c.HasVerb && c.At.Any(i => W(i) == "پرونده") && VerbNoun(c) is "تشکیل" or "باز" or "ایجاد" or "پرونده");
        if (Passages.Count > 2 && Passages[0] is { Act: Act.Work, Conditional: false, Title: null, Who: [{ Actor: { Kind: ActorKinds.Initiator } outside }], Clauses: [{ HasVerb: true } brings] } brought && ComposerText.Words(outside.Text).Any(Lexicon.Outside.Contains)
            && (VerbNoun(brings) is "درخواست" or "تماس" or "تقاضا" or "مراجعه" or "تحویل" or "ارایه" or "اعلام" or "حساب" or "ها" or "مدارک"
                // («مشتری شکایتش را در شعبه می‌گوید و متصدی باجه …»)
                || W(brings.At[^1]) is "گوید" or "میگوید" or "گویند" or "میگویند" or "گه" or "میگه" or "اورد" or "میاورد" or "اورند" or "میاورند" or "اره" or "میاره" or "اید" or "میاید" or "ایند" or "میایند" or "اد" or "میاد" or "پرسد" or "میپرسد"
                // («مشتری درخواست گشایش اعتبار را در شعبه می‌دهد. کارشناس پرونده را تشکیل می‌دهد …»)
                || opened && brings.At.Any(i => W(i) is "درخواست" or "تقاضا") && W(brings.At[^1]) is "دهد" or "میدهد" or "بدهد" or "ده" or "میده" or "بده" or "داد" or "دارد" or "داره" or "داشت")
            && Passages[1] is { Act: Act.Work, Conditional: false, Title: null, Who: [{ Actor.Kind: not ActorKinds.SameAs }], Clauses.Count: > 0 } takes && takes.Clauses[0].Sentence - brings.Sentence is 0 or 1
            // («کارشناس پرونده را با این اطلاعات تشکیل می‌دهد: …»)
            && (takes.Clauses.Any(c => c.HasVerb && c.At.Any(i => W(i) is "ثبت" or "وارد" or "اسکن" or "تکمیل" or "پر")) || opened)
            && (brought.Labels.Count > 0 ? brought.Labels : takes.Labels.Count == 0 ? LabelReader.Brought(Text, brings, brought.Who) : []) is var papers
            && (papers.Count == 0 ? takes.Labels.Count > 0 : takes.Labels.Count == 0 && takes.Clauses[0].At.Any(i => W(i) is "ان" or "انها" or "این" or "اینها" or "مدارک" or "اطلاعات" or "درخواست")))
        {
            takes.Labels.AddRange(papers);
            foreach (var c in brought.Clauses) Left(c);
            Passages.RemoveAt(0);
            // («مشتری درخواست گشایش اعتبار را در شعبه می‌دهد»: what the case is for)
            if (brings.At.FindIndex(i => W(i) is "درخواست" or "تقاضا" or "شکایت") is >= 0 and var asks0 && brings.At.Skip(asks0).TakeWhile((i, k) => k == 0 || W(i) is not ("را" or "رو" or "به" or "در" or "از" or "با" or "برای" or "که" or "و" or "خود") && !Text.Tokens[i].Comma && !Text.Tokens[i].InParens && !Lexicon.Finite.Contains(W(i)) && !Lexicon.Continuous.Contains(W(i)) && !Lexicon.JoinedVerb(W(i))).ToList() is { Count: >= 2 and <= 7 } what)
                RequestedThing = Text.Raw(what);
        }
        // «هر کس وسیله‌ای پیدا کند به نگهبان تحویل می‌دهد. نگهبان نوع وسیله و … را ثبت می‌کند»: whoever finds it only hands it to the one who starts
        if (Passages.Count > 2 && Passages[0] is { Act: Act.Work, Conditional: false, Title: null, Labels.Count: 0, Who: [{ Actor: { Kind: ActorKinds.Initiator } anyone }], Clauses: [{ HasVerb: true } finds] }
            && ComposerText.Words(anyone.Text).Select(Lexicon.Read).ToList() is ["هر", "کس" or "کسی" or "کی", ..] or ["هرکس" or "هرکسی" or "هرکی", ..]
            && Passages[1] is { Act: Act.Work, Conditional: false, Title: null, Labels.Count: > 0, Who: [{ } keeper], Clauses: [{ HasVerb: true } handed, ..] } && handed.Sentence == finds.Sentence
            && VerbNoun(handed) is "تحویل" or "اطلاع" or "خبر" or "گزارش" or "اعلام" && _who.All(handed).Any(w => w.Part == SaidActor.Toward && ReadingPlanner.Alike(w.Actor, keeper.Actor)))
        {
            Left(finds);
            Passages.RemoveAt(0);
        }
        // «وقتی همکاری کسی تمام می‌شود باید وسایلش را پس بدهد. کارشناس منابع انسانی کار را شروع می‌کند و …»: nobody did what is before it
        if (Passages.Take(4).ToList().FindIndex(p => p is { Person: true, Who.Count: > 0, Conditional: false } && p.Clauses.Any(c => c.HasVerb && c.At.Any(i => W(i) is "شروع" or "اغاز") && c.At.Any(i => W(i) is "کار" or "فرایند" or "روال" or "درخواست" or "پرونده" or "گردش") && VerbNoun(c) is "شروع" or "اغاز")) is >= 0 and var begins
            && Passages.Take(begins).All(p => p.Who.Count == 0))
        {
            foreach (var p in Passages.Take(begins)) foreach (var c in p.Clauses) Left(c);
            Passages.RemoveRange(0, begins);
            Passages[0].Act = Act.Start;
            return;
        }
        var first = Passages.FirstOrDefault(p => p.Act is not (Act.Reject or Act.Escalate or Act.Exempt));
        if (first is not { Act: Act.Work } || first.Conditional || Passages.Count(p => p != first && p.Act is not (Act.Reject or Act.Escalate or Act.Exempt)) == 0) return;
        var words = Words(first.Words).ToHashSet(StringComparer.Ordinal);
        // («… را شروع می‌کند و کارمند را انتخاب می‌کند»)
        var enters = first.Labels.Count >= 2 || first.Labels.Count > 0 && words.Any(w => w is "شروع" or "اغاز") || words.Any(w => Lexicon.Enter.Contains(w) || w is "درخواست" or "ارسال" or "ارایه" or "تقاضا" or "اعلام" || w == "تحویل" && first.Labels.Count > 0 && first.Who.Any(x => x.Actor.Kind == ActorKinds.Initiator));
        var about = first.Labels.Count > 0 || words.Any(w => w is "فرم" or "درخواست" or "اطلاعات" or "پرونده" or "شکایت" or "گزارش" or "نامه" or "تقاضا" or "پیش" or "نیاز" or "نیازها" or "کمبود");
        // «گزارش تقلب را ثبت می‌کند و شماره حساب، … را می‌نویسد»: the thing itself is not one of its details
        // («فهرست ملزومات را با تعداد ثبت می‌کند»: the list is what they write, unless all that is told of it follows)
        // («پیش‌نویس تغییرات را با ذکر دلیل بارگذاری می‌کند»: the paper is uploaded)
        if (first.Labels.Count > 1 && !(first.Labels.Count == 2 && first.Clauses.Any(c => c.HasVerb && VerbNoun(c) is "بارگذاری" or "پیوست" or "ضمیمه"))) first.Labels.RemoveAll(l => ComposerText.Words(l.Label) is { Length: > 0 } w && Lexicon.Things.Contains(w[0]) && !(l.Paper && w[0] is not ("درخواست" or "فرم" or "پرونده" or "تقاضا")) && !(w.Length > 1 && w[0] is "فهرست" or "لیست" && (first.Labels.Count == 2 || first.Clauses.Any(c => c.HasVerb && VerbNoun(c) is "تهیه" or "تنظیم" or "بارگذاری" or "پیوست"))) && W(l.To + 1) == "را" && first.Clauses[0].At.Contains(l.To) && l != first.Labels[^1]);
        // («درخواست وام و مدت بازپرداخت و مبلغ را ثبت می‌کند»)
        if (first.Labels.Count > 1 && first.Labels[0] is { Options.Count: 0, YesNo: false, Paper: false } itself && ComposerText.Words(itself.Label) is ["درخواست" or "تقاضا" or "تقاضای", _, ..] && (W(itself.To + 1) == "و" || Text.Tokens[itself.To + 1].Comma) && first.Clauses[0].At.Contains(itself.To)) first.Labels.RemoveAt(0);
        // whoever it is that nobody named before («هر کسی … می‌نویسد») starts it
        // («معاون شعبه مشکل کولر را اعلام می‌کند، اداره پشتیبانی …»: what they say of it is the request)
        // («کارمند طرح را ثبت می‌کند»)
        if (!about && first.Clauses is [{ HasVerb: true } tells] && VerbNoun(tells) is "اعلام" or "گزارش" or "خبر" or "اطلاع" or "ثبت" or "وارد" or "بارگذاری" or "پیوست" or "ارسال" or "ارایه" or "انتخاب" && LabelReader.Object(Text, tells, first.Who, any: true, one: VerbNoun(tells) is not ("اعلام" or "گزارش" or "خبر" or "اطلاع") && first.Who.Any(w => w.Actor.Kind == ActorKinds.Initiator)) is [var matter]) { first.Labels.Add(matter); about = true; }
        if (enters && about || (first.Labels.Count > 0 && first.Who.Any(w => w.Actor.Kind == ActorKinds.Initiator))) first.Act = Act.Start;
        // «مشتری شکایت می‌کند»، «کارمند قرارداد را ثبت می‌کند»، «کارمند کالا را سفارش می‌دهد»: whoever asks begins the case with that; it is no step of theirs after it
        else if (first is { Labels.Count: 0, Title: null, Due: null, Who: [{ Actor.Kind: ActorKinds.Initiator }], Clauses: [{ HasVerb: true } begins1] } && Passages[0] == first && !Text.Clauses.Any(c => c.Part == 0 && c.Index < begins1.Index && c.HasVerb && !_left.Contains(c.Index))
            && (VerbNoun(begins1) is "ثبت" or "وارد" or "اعلام" or "گزارش" or "خبر" or "اطلاع" or "سفارش" or "درخواست" or "تقاضا" or "شکایت" or "پیشنهاد" or "اعتراض" or "رزرو" or "مراجعه" or "تماس" or "ارسال" or "ارایه" or "ثبتنام" or "معرفی"
                || Words(begins1.At) is [.., var last1] && last1 is "خواهد" or "میخواهد" or "میخواد" or "بخواهد"))
        {
            first.Act = Act.Start;
            // (what it is: «قرارداد»، «خرابی»)
            if (LabelReader.Object(Text, begins1, first.Who, any: true, one: true, things: true) is [var what1] && ComposerText.Norm(what1.Label) is not ("درخواست" or "فرم" or "پرونده" or "تقاضا" or "اطلاعات" or "کار" or "موضوع")) first.Labels.Add(what1);
        }
    }
}
