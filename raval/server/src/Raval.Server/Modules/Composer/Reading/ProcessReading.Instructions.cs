using Raval.Core.Persian;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>What a later instruction changed, for the person; <see cref="Unread"/> when the rules could not tell.</summary>
internal sealed record SaidChange(int Part, string Said, string Kind, Passage? About = null, string? Detail = null)
{
    public const string Unread = "unread", Removed = "removed", FieldRemoved = "fieldRemoved", FieldAdded = "fieldAdded", FieldChanged = "fieldChanged", Who = "who", Due = "due", Amount = "amount",
        When = "when", Reject = "reject", Pick = "pick", Moved = "moved", Added = "added", Named = "named", Together = "together", Notice = "notice", Case = "case", Nothing = "nothing";
}

/// <summary>
/// The person's later instructions («آن مرحله را بردار»، «بایگانی را مدیر امور شعب انجام بدهد»، «یک روز کاری وقت بده»، «نوع خودرو را هم
/// بپرس») applied to what the description says: each sentence is a change of a passage or a new one, put where it says. What a
/// sentence is about is found by the words and the names in it; one that is about nothing the text holds changes nothing and is
/// reported (<see cref="SaidChange.Unread"/>).
/// </summary>
internal sealed partial class ProcessReading
{
    /// <summary>What was done with each later instruction, in order.</summary>
    public List<SaidChange> Changes { get; } = [];
    /// <summary>Amounts of the description an instruction replaced («حد ۳۰۰ میلیون تومان را بکن ۵۰۰ میلیون»).</summary>
    public List<(decimal Old, string New)> Amounts { get; } = [];
    /// <summary>Choices a condition is for too («اون که برای یک هفته گفتم، برای یک روز هم همین‌طور باشه»): the information, the choice, the other.</summary>
    public List<(string Label, string Of, string Too)> Widened { get; } = [];
    /// <summary>The name an instruction gives the process.</summary>
    public string? GivenName { get; private set; }

    private static readonly string[][] Removing = Lexicon.Phrases("حذف", "بردار", "بردارید", "برداریم", "بردارین", "برداشته", "پاک", "کنار بگذار", "کنار بگذارید", "نمی خواهیم", "نمی خواهم", "نمیخوام", "نمیخوایم", "نمی خوام", "نمی خوایم",
        "نمی خواد", "نمیخواد", "لازم نیست", "لازم نداریم", "لازم نداره", "لازم ندارد", "نیازی نیست", "نیاز نیست", "نیازی نداریم", "نیاز نداریم", "احتیاجی نیست", "ضرورتی ندارد", "ضروری نیست", "اضافه است", "اضافی است", "اضافه ست", "اضافیه",
        "زاید است", "زایده", "زیادی است", "زیادیه", "نباشد", "نباشه", "نداشته باشد", "نداشته باشه", "حذفش", "نیازی به", "نیاز به", "نپرسید", "نپرس", "نپرسین", "نگیرید", "نگیر", "نپرسند", "نپرسه", "بی خیال", "بیخیال", "خط بزن", "خط بزنید", "کنار گذاشته", "صرف نظر", "منصرف");
    private static readonly string[][] InsteadOfIt = Lexicon.Phrases("به جایش", "بجایش", "جایش", "به جاش", "بجاش", "جاش", "به جای ان", "به جای این", "به جای ان مرحله", "به جای این مرحله", "عوضش", "به عوضش", "در عوض");
    private static readonly string[][] InsteadOf = Lexicon.Phrases("به جای", "بجای", "جای", "به عوض", "عوض");
    private static readonly string[][] AtStart = Lexicon.Phrases("همان اول", "همان ابتدا", "در ابتدا", "از ابتدا", "از اول", "ابتدا", "اول کار", "در شروع", "هنگام ثبت", "موقع ثبت", "در فرم درخواست", "فرم درخواست", "فرم اولیه", "در فرم شروع", "فرم شروع", "فرم اول", "در زمان ثبت", "هنگام شروع");
    /// <summary>Words of an instruction that say nothing about which step or field it means.</summary>
    private static readonly HashSet<string> Telltale = Lexicon.Set("""
        مرحله گام کار کارها فرایند روال فرم فیلد ستون انجام وقت مهلت فرصت مدت زمان حداکثر ظرف لطفا کلا اصلا دیگر دیگه فقط همیشه حتما هم نیز بعد قبل پیش پس اول اخر ابتدا انتها مسوول مسوولیت اضافه حذف تغییر عوض نداشته طول خیلی
        بردار بردارید بگذار بگذارید بده بدهید بپرس بپرسید بگیر بگیرید کن کنید بکن بکنید باشد باشه بشود بشه شود شه لازم نیاز نیازی الزامی اجباری اختیاری ضروری حد سقف مبلغ شرط کاری اداری روز ساعت هفته ماه یک دو سه
        بسپار بسپارید عهده برداشته پاک کنار جای جایش به‌جایش همان همانجا کم زیاد کوتاه بیشتر کمتر توسط داشته کافی کاملا فعلا بهتر است بین میان مرحله‌ی کردن شدن دادن گرفتن زدن
        """);
    private static readonly HashSet<string> Asking = Lexicon.Set("بپرس بپرسید بپرسه بپرسند پرسیده بگیر بگیرید بگیرند گرفته اضافه افزوده بخواه بخواهید بنویس بنویسید بنویسد وارد ثبت پر درج ذکر اعلام مشخص بگذار بگذارید باشد باشه بیاید داشته بیاور");
    private static readonly HashSet<string> Assigning = Lexicon.Set("بسپار بسپارید سپرده بده بدهید انجام بدهد بدهند کند کنند کنه بکند بکنه باشد باشه عهده واگذار محول بگذار بگذارید کن کنید");

    private Passage? _spoken;
    /// <summary>Two pieces of work an instruction spoke of together («آزمایش ژنراتور و هماهنگی تانکر …؛ هر دو …»).</summary>
    private List<Passage> _pair = [];
    /// <summary>«جای دو مرحلهٔ اول را عوض کن: …»: they changed places, and what follows says the new order again.</summary>
    private bool _swapped;
    /// <summary>«رشتهٔ ورزشی را تایپ نکنند، …»: the information an instruction speaks of.</summary>
    private (Passage In, int At)? _field;
    /// <summary>«پرداخت با مدیر مالی نیست؛ …»: the work, and whose it is no more.</summary>
    private (Passage Work, PlanActor Old)? _taken;
    /// <summary>«پنج روز زیاد است، …»: the time that is to change (a wait, or a deadline).</summary>
    private (Passage Work, bool Wait)? _timed;
    /// <summary>The deadline an instruction took off every step («… فقط برای اداره مالی بماند»).</summary>
    private string? _dropped;
    /// <summary>Where what an instruction took away was: «به‌جایش …» goes there.</summary>
    private (int At, Passage? In, int Label, Passage Like)? _gone;

    private void Instruct()
    {
        var parts = Text.Clauses.Where(c => c.Part > 0).GroupBy(c => c.Part).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        for (var i = 0; i < parts.Count; i++)
        {
            // «دستور قبلی را لغو کن»: as if it had not been said
            if (i + 1 < parts.Count && TakesBack(parts[i + 1])) { Changes.Add(new SaidChange(parts[i][0].Part, Said(parts[i]), SaidChange.Nothing)); Changes.Add(new SaidChange(parts[i + 1][0].Part, Said(parts[i + 1]), SaidChange.Nothing)); Reached(parts[i]); Reached(parts[i + 1]); i++; continue; }
            _spoken = null;
            _gone = null;
            _taken = null;
            _timed = null;
            _pair = [];
            _swapped = false;
            _field = null;
            _dropped = null;
            var from = Changes.Count;
            foreach (var sentence in parts[i].GroupBy(c => c.Sentence).Select(g => g.ToList()))
            {
                // (a reading past its limit leaves the rest, which is named as not followed: ReadingTime; each sentence is entered as a step is)
                ReadingTime.Entering(nameof(Instruct));
                var n = Changes.Count;
                var before = Passages.Count;
                if (Moved(sentence) || Meaning(sentence, i > 0 ? parts[i - 1] : []) || Reorder(sentence)) { Reached(sentence); continue; }
                foreach (var c in sentence.Where(c => !c.IsCondition && !c.IsTime)) Edit(c, sentence);
                // (words that went to a passage already there were heard too)
                if (Changes.Count == n && Passages.Count == before) Changes.Add(new SaidChange(sentence[0].Part, Said(sentence), Passages.Any(p => p.Clauses.Any(x => sentence.Any(c => c.Index == x.Index))) ? SaidChange.Nothing : SaidChange.Unread));
                Reached(sentence);
            }
            // «مصاحبه‌ها دردسر حقوقی دارند. بین ویرایش و انتشار، …»: why, before what is wanted
            for (var x = from; x < Changes.Count; x++)
                if (Changes[x].Kind == SaidChange.Unread && Explains(parts[i], Changes[x].Said) && Changes.Skip(from).Any(y => y.Kind is not (SaidChange.Unread or SaidChange.Nothing))) Changes[x] = Changes[x] with { Kind = SaidChange.Nothing };
        }
    }

    /// <summary>The sentences of the later instructions <see cref="Instruct"/> has read, by part and sentence: past the reading's limit the
    /// others are named as not followed (<see cref="Unreached"/>).</summary>
    private readonly HashSet<(int Part, int Sentence)> _instructed = [];

    private void Reached(List<Clause> clauses)
    {
        foreach (var c in clauses) _instructed.Add((c.Part, c.Sentence));
    }

    /// <summary>The sentences of the later instructions a reading past its limit did not come to (<see cref="ReadingTime"/>), the one it
    /// stopped in too: each is named as not followed (<see cref="SaidChange.Unread"/>), as one the rules could not read — the person is told,
    /// and a model reads them where there is one.</summary>
    private void Unreached()
    {
        foreach (var sentence in Text.Clauses.Where(c => c.Part > 0).GroupBy(c => (c.Part, c.Sentence)).OrderBy(g => g.Key.Part).Select(g => g.ToList()))
            if (!_instructed.Contains((sentence[0].Part, sentence[0].Sentence)) && Said(sentence) is { Length: > 0 } said) Changes.Add(new SaidChange(sentence[0].Part, said, SaidChange.Unread));
    }

    /// <summary>A sentence that only says how things are («مصاحبه‌ها دردسر حقوقی دارند»، «یک چیز یادم رفت»): it asks for nothing.</summary>
    private bool Explains(List<Clause> clauses, string said)
    {
        var of = clauses.GroupBy(c => c.Sentence).Select(g => g.ToList()).FirstOrDefault(s => Said(s) == said);
        if (of is null) return false;
        var words = Words(of.SelectMany(c => c.At));
        return words.Count <= 12 && !words.Any(w => w is "باید" or "لطفا" or "حتما" || Asking.Contains(w) && w is not ("باشد" or "باشه" or "داشته") || w is "کنید" or "کن" or "بکنید" or "شود" or "بشود" or "بشه" or "نشود" or "نشه" or "بدهید" or "بده" or "لازم" or "همیشه" or "فقط") && !AmountsIn(of[0]).Any() && !Text.Durations.Any(d => of.Any(c => c.At.Contains(d.From)))
            && words[^1] is "دارد" or "دارند" or "داره" or "دارن" or "است" or "هست" or "هستند" or "رفت" or "شد" or "بود" or "شده" or "شدند" or "کرد" or "کردم" or "کردیم" or "رفته" or "نیست" or "گفتم" or "گفتیم" or "ندارد" or "نداره" or "ندارند";
    }

    /// <summary>The passage an instruction's sentence just made or spoke of, which what follows in it goes on about.</summary>
    private Passage? Went(Clause c) => _spoken is { Clauses.Count: > 0 } s && s.Clauses[^1].Part == c.Part && s.Clauses[^1].Sentence == c.Sentence && Passages.Contains(s) ? s : null;

    private string Said(List<Clause> clauses) => Text.Raw([.. clauses.SelectMany(c => c.At).Order()]);

    /// <summary>Words that only join what is around them, and say nothing of their own.</summary>
    private static readonly HashSet<string> Joining = Lexicon.Set("و یا که هم سپس نیز اول");

    /// <summary>«و و و … مدیر تأیید کند»: in a clause of a later instruction, a run of more than three words that only join («و»، «یا»، «که»،
    /// «هم»…), of one word again and again, or of two or three words again and again in turn («و تا و تا …»، «و ضمنا و ضمنا …»), is read
    /// as its first three — no sentence says more with the rest, and what reading an instruction costs is then what its words say
    /// (docs/spec/COMPOSER.md §2.1). The first and the last word of the clause stay, so what the person said is quoted as they wrote it.</summary>
    private void Fold(Clause c)
    {
        var kept = new List<int>(c.At.Count);
        var (joined, again) = (0, 0);
        // (turns[p]: the words in a row each the same as the one p words before it)
        var turns = new int[4];
        for (var j = 0; j < c.At.Count; j++)
        {
            var w = W(c.At[j]);
            joined = Joining.Contains(w) ? joined + 1 : 0;
            again = j > 0 && w == W(c.At[j - 1]) ? again + 1 : 1;
            var turned = false;
            for (var p = 2; p < turns.Length; p++)
            {
                turns[p] = j >= p && w == W(c.At[j - p]) ? turns[p] + 1 : 0;
                turned |= turns[p] > 2 * p;
            }
            if (joined <= 3 && again <= 3 && !turned || j == c.At.Count - 1) kept.Add(c.At[j]);
        }
        if (kept.Count == c.At.Count) return;
        c.At.Clear();
        c.At.AddRange(kept);
    }

    private bool TakesBack(List<Clause> clauses)
    {
        var words = Words(clauses.SelectMany(c => c.At));
        return words.Count <= 9 && words.Any(w => w is "دستور" or "تغییر" or "حالت" or "اصلاحیه" or "درخواست") && words.Any(w => w is "قبلی" or "قبل" or "اخر" or "اخری" or "پیشین") && words.Any(w => w is "لغو" or "برگردان" or "بازگردان" or "بیخیال" or "خیال" or "پس" or "نادیده" or "حذف" or "برگرد");
    }

    /// <summary>One clause of an instruction: what it changes.</summary>
    private void Edit(Clause c, List<Clause> sentence)
    {
        ReadingTime.Check();
        if (c.At.Count == 0 || c.Index == _asked) return;
        var words = Words(c.At);
        void Did(string kind, Passage? about = null, string? detail = null) { Changes.Add(new SaidChange(c.Part, Text.Raw(c.At), kind, about, detail)); if (about is not null) _spoken = about; }

        // «…، نه اداره بازرسی»: read with what it follows
        if (words[0] is "نه" or "نباید" && !c.HasVerb && sentence.Any(x => x != c)) return;
        // «۴ ساعت کم است»، «نصب بنر دو روزه نمی‌شود»: which time is to change
        if ((words[^1] is "است" or "هست" or "باشد" or "نیست" or "کمه" or "زیاده" && words.Any(w => w is "کم" or "زیاد" or "کافی" or "کوتاه" or "طولانی" or "کمه" or "زیاده") || words[^1] is "نمیشود" or "نمیشه" or "نمیرسد" or "نمیرسه" || words.Count > 1 && words[^1] is "شود" or "شه" or "رسد" or "رسه" && words[^2] == "نمی")
            && words.Count <= 12 && Text.Durations.FirstOrDefault(d => c.At.Contains(d.From)) is { } now)
        {
            var theirs = Passages.Where(p => ProcessText.SameTime(p.Due, now.Iso) || p.Act == Act.Wait && ProcessText.SameTime(p.Pause, now.Iso)).ToList();
            // («هر کدام دو روز کاری فرصت دارد»: everybody's)
            if (theirs.Count == 0 && ProcessText.SameTime(EachDue, now.Iso)) theirs = [.. Passages.Where(p => p.Person && p.Due is null)];
            if (words.Any(Lexicon.Waiting.Contains) && theirs.Any(p => p.Act == Act.Wait)) theirs = [.. theirs.Where(p => p.Act == Act.Wait)];
            var rest0 = c.At.Where(i => i < now.From || i > now.To).ToList();
            if ((theirs.Count > 1 ? Meant(rest0, Whom(c), theirs.Contains, 0.3) ?? theirs[^1] : theirs.FirstOrDefault()) is { } whose) { _timed = (whose, whose.Act == Act.Wait); _spoken = whose; }
            Did(SaidChange.Nothing);
            return;
        }
        // «آزمایش ژنراتور و هماهنگی تانکر معطل هم نمانند»: done together
        if (words.IndexOf("معطل") is > 1 and var waits && (words.Any(Lexicon.Negative.Contains) || words[^1] is "نمانند" or "نمونن" or "نباشند") && Two(c.At.Take(waits).ToList()) is { Count: 2 } both0) { _pair = both0; Along(both0); Did(SaidChange.Together, both0[0]); return; }
        if (_pair.Count == 2 && words.Any(w => w is "دو" or "هردو") && c.Together) { Did(SaidChange.Nothing, _pair[0]); return; }
        if (_pair.Count == 2 && words.Any(w => w is "سراغ" or "بعدی") && words[0] is "برویم" or "بریم" or "برو" or "بروند") { Did(SaidChange.Nothing, _pair[0]); return; }
        // «یکی معطل آن یکی نماند»، «اگر دلش خواست چیزی بنویسد»: said already
        if (words.Contains("معطل") && words.Any(Lexicon.Negative.Contains) || c.Under is { } wish && Words(wish.At).Any(w => w is "دل" or "دلش" or "خواست" or "بخواهد") && words.Any(w => w is "چیزی" or "بنویسد" or "پر")) { Did(SaidChange.Nothing); return; }
        // «حقوقی هم خیلی طولش ندهد، حداکثر دو روز کاری»: whose time it is
        if (words.Contains("طول") && words.Any(Lexicon.Negative.Contains) && !Text.Durations.Any(d => c.At.Contains(d.From)) && Meant([], Whom(c), p => p.Person, 0.4) is { } slow) { Did(SaidChange.Nothing, slow); return; }
        // «برای اداره حقوقی هم مهلت بگذارید: …»: whose time follows
        if (words.Any(w => w is "مهلت" or "وقت" or "زمان" or "فرصت") && words[^1] is "بگذارید" or "بگذار" or "بذارید" or "بذار" or "کنید" or "کن" or "بدهید" or "بده" && !Text.Durations.Any(d => c.At.Contains(d.From)) && Text.Clauses.Any(x => x.Part == c.Part && x.Index > c.Index && Text.Durations.Any(d => x.At.Contains(d.From)))
            && Meant([], Whom(c), p => p.Person, 0.4) is { } owed) { Did(SaidChange.Nothing, owed); return; }
        // «برای بقیه لازم نیست چیزی آماده کنند»: the other way round of what was said
        if (c.Otherwise && words.Any(Lexicon.Negative.Contains) && words.Any(w => w is "لازم" or "نیازی" or "نیاز") && Changes.LastOrDefault()?.Part == c.Part) { Did(SaidChange.Nothing); return; }
        // «مهلت سه‌روزه را از همه‌جا بردارید، | فقط برای اداره مالی بماند»
        if (words.Contains("مهلت") && c.Under is null && c.At.Any(i => Text.Starts(i, Removing) > 0) && words.Any(w => w is "همه" or "همهجا" or "تمام" or "کل") && EachDue is { } each0)
        {
            foreach (var p in Passages.Where(p => p.Person && (p.Due is null || ProcessText.SameTime(p.Due, each0)))) p.Due = null;
            (EachDue, _dropped) = (null, each0);
            Did(SaidChange.Due);
            return;
        }
        if (_dropped is { } kept && c.Under is null && words[^1] is "بماند" or "بمونه" or "بماند" or "باشد" or "باشه" or "بگذارید" or "بذارید" or "نگه" or "دارید" && Meant([], Whom(c), p => p.Person, 0.6) is { } only) { only.Due = kept; Did(SaidChange.Due, only, kept); return; }
        // «مهلت بقیه همان بماند»، «برای تک‌تک مراحل مهلت نمی‌خواهم»: as it is
        if (words[^1] is "بماند" or "بمونه" or "بمانند" or "بمونن" or "نکند" or "نکنه" or "نکنید" && words.Any(w => w is "همان" or "قبلی" or "سرجایش" or "جای" or "تغییر" or "بقیه")) { Did(SaidChange.Nothing); return; }
        if (words.Contains("مهلت") && !Text.Durations.Any(d => c.At.Contains(d.From)) && (words.Any(Lexicon.Negative.Contains) || words.Contains("نمی") || words[^1].StartsWith("نمی", StringComparison.Ordinal)) && words.Any(w => w is "مراحل" or "مرحلهها" or "همه" or "تک" or "کدام" or "هیچ") && Whom(c).Count == 0)
        {
            if (EachDue is not null && words.Any(w => w is "بردار" or "بردارید" or "نمیخواهم" or "خواهم" or "خواهیم" or "نمیخوام" or "خوام" or "حذف")) { foreach (var p in Passages.Where(p => p.Person && ProcessText.SameTime(p.Due, EachDue))) p.Due = null; EachDue = null; Did(SaidChange.Due); return; }
            Did(SaidChange.Nothing);
            return;
        }
        // «برای واریز اجاره‌بها مهلت نگذار»: of that step alone
        if (words.Any(w => w is "مهلت" or "مهلتی" or "فرصت") && !Text.Durations.Any(d => c.At.Contains(d.From)) && c.Under is null && (words.Any(Lexicon.Negative.Contains) || words.Contains("نمی") || words[^1].StartsWith("نمی", StringComparison.Ordinal))
            && Meant(c.At, Whom(c), p => p.Person, 0.5) is { } free) { free.Due = null; free.NoDue = true; Did(SaidChange.Due, free); return; }
        // «تأیید رئیس شعبه تنها کافی نیست»: who else follows
        if (words.Contains("کافی") && words.Any(Lexicon.Negative.Contains) && Meant([.. c.At.Where(i => W(i) is not ("تنها" or "کافی"))], Whom(c), p => p.Person, 0.5) is { } alone) { Did(SaidChange.Nothing, alone); return; }
        // «همون که معاون ببینه کافیه»: nothing more
        if (words[^1] is "کافیه" or "بسه" || words.Count > 1 && words[^2] == "کافی" && words[^1] is "است" or "باشد") { Did(SaidChange.Nothing); return; }
        // «جای دو مرحلهٔ اول را عوض کن: اول مدیر واحد تأیید کند، …»: the new order said in full
        if (_swapped && c.Under is null && Meant(c.At, Whom(c), _pair.Contains, 0.4) is { } again) { Did(SaidChange.Nothing, again); return; }
        // «…؛ همکار باید اول نتیجه را بداند، بعد جایزه برسد»: why
        if (_swapped && c.Under is null && (words.Any(w => w is "اول" or "بعد" or "قبل") || words[^1] is "بداند" or "بدونه" or "برسد" or "برسه") && !words.Any(w => Lexicon.Work.Contains(w) || Lexicon.Approve.Contains(w))) { Did(SaidChange.Nothing); return; }
        if (words.Any(w => w is "اجباری" or "الزامی" or "ضروری" or "اختیاری" or "دلخواه") && Ask(c, words, Did)) return;
        if (Too(c, words, Did)) return;
        if (Swap(c, words, Did)) return;
        if (BothOf(c, words, Did)) return;
        if (Rename(c, words, Did)) return;
        if (Another(c, words, sentence, Did)) return;
        if (Tells(c, Went(c))) return;
        if (Naming(c) is { } name) { GivenName = name; Did(SaidChange.Named, detail: name); return; }
        if (Always(c, words, Did)) return;
        // «به رئیس شعبه خبر ندهید»: that notice goes
        if (words.Any(Lexicon.Inform.Contains) && c.Under is null && (Lexicon.Negative.Contains(words[^1]) || words.Contains("نمی")) && Whom(c) is var told
            && Passages.LastOrDefault(p => p.Act == Act.Notify && (told.Count == 0 || p.Toward is { } to && told.Any(a => SameWho(a.Actor, to) || a.Actor.Kind == ActorKinds.Initiator && to.Kind == ActorKinds.Initiator))) is { } notice0) { Take(notice0, Did, c); return; }
        if (Chosen(c, words, Did)) return;
        if (Remove(c, words, Did)) return;
        if (Replace(c, words, Did)) return;
        if (Side(c, words, Did)) return;
        if (Move(c, words, Did)) return;
        if (Hand(c, words, sentence, Did)) return;
        if (Time(c, words, Did)) return;
        if (Ask(c, words, Did)) return;
        if (Only(c, words, Did)) return;
        Add(c, sentence, Did);
    }

    // ================================================================== small changes said shortly

    /// <summary>«آن که برای یک هفته گفتم، برای یک روز هم همین‌طور باشد»: the condition of a step holds for another choice too; «فقط نصف روز لازم
    /// ندارد» after it says the same again.</summary>
    private bool Too(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null) return false;
        List<(string Label, string Option, int At)> Named() => [.. Passages.SelectMany(p => p.Labels).Where(l => l.Options.Count >= 2)
            .SelectMany(l => l.Options.SelectMany(o => Text.Find(o).Where(f => c.At.Contains(f.From) && c.At.Contains(f.To)).Select(f => (l.Label, o, f.From)))).OrderBy(x => x.From)];
        if (Widened.Count > 0 && Changes.LastOrDefault() is { Kind: SaidChange.When } wide && wide.Part == c.Part && words.Contains("لازم") && words.Any(Lexicon.Negative.Contains) && Named().Count == 1) { did(SaidChange.Nothing, null, null); return true; }
        if (!(words.Contains("هم") || words.Contains("نیز")) || !words.Any(w => w is "همینطور" or "همین") || !words.Any(w => w is "باشد" or "باشه" or "است" or "بشود" or "شود")) return false;
        if (Named() is not [var of, var too] || of.Label != too.Label || of.Option == too.Option || W(of.At - 1) != "برای" || W(too.At - 1) != "برای") return false;
        Widened.Add((of.Label, of.Option, too.Option));
        did(SaidChange.When, null, too.Option);
        return true;
    }

    /// <summary>«پرداخت با مدیر مالی نیست؛ بدهیدش به رضا محمدی»، «تأیید هزینه با مدیر مالی نه، با مدیر امور شعب باشد»، «همراهی گروه کار رئیس شعبه نیست».</summary>
    private bool Another(Clause c, List<string> words, List<Clause> sentence, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null) return false;
        var all = Whom(c);
        // «بدهیدش به رضا محمدی»، «بسپاریدش | به خانم شریفی»
        if (_taken is { } taken)
        {
            var given = all.FirstOrDefault(a => !SameWho(a.Actor, taken.Old));
            if (given is null) { if (words.Any(Assigning.Contains) && words.Count <= 3) { did(SaidChange.Nothing, taken.Work, null); return true; } return false; }
            // («خود شعبه نصب کند»: the same work, said again)
            if (About(c.At, all).Where(w => !Has(taken.Work).Any(x => Same(x, w))).Count() > 1) return false;
            Give(taken.Work, given, taken.Old);
            did(SaidChange.Who, taken.Work, Text.Raw(given.From, given.To));
            _taken = null;
            return true;
        }
        var no = c.At.FindIndex(i => W(i) is "نه");
        if (no < 0 && words[^1] is "نیست" or "نباشد" or "نباشه" or "نیس") no = words.Count - 1;
        // «نصب را کارپردازان انجام ندهند، …»
        var undone = no < 0 && c.HasVerb && Lexicon.Negative.Contains(words[^1]) && c.At.FindIndex(i => W(i) == "را") is > 0 and var worked && all.Any(a => a.From == c.At[Math.Min(worked + 1, c.At.Count - 1)]);
        if (undone) no = words.Count - 1;
        if (no < 1) return false;
        var old = all.LastOrDefault(a => a.To < c.At[no]);
        if (old is null || !undone && !(W(old.From - 1) is "با" or "کار" or "وظیفه" or "به" or "عهده" or "دست")) return false;
        var work = c.At.TakeWhile(i => i < old.From).Where(i => W(i) is not ("با" or "کار" or "وظیفه" or "به" or "عهده" or "بر" or "دست" or "را")).ToList();
        var theirs = Passages.Where(p => p.Person && p.Who.Any(w => SameWho(w.Actor, old.Actor))).ToList();
        if (theirs.Count == 0) return false;
        var target = About(work).Count == 0 ? theirs[^1] : Meant(work, [old], theirs.Contains, 0.3) ?? (theirs.Count == 1 ? theirs[0] : null);
        if (target is null) return false;
        if (all.FirstOrDefault(a => a.From > c.At[no]) is { } next)
        {
            Give(target, next, old.Actor);
            did(SaidChange.Who, target, Text.Raw(next.From, next.To));
            return true;
        }
        // whose it is follows, in this sentence or the next
        if (!Text.Clauses.Any(x => x.Part == c.Part && x.Index > c.Index && x.Sentence <= c.Sentence + 1 && Whom(x).Count > 0)) return false;
        _taken = (target, old.Actor);
        did(SaidChange.Nothing, target, null);
        return true;
    }

    /// <summary>«عنوان «ارزش برآوردی» به «ارزش بیمه‌ای» اصلاح گردد»، «اسم فیلد علت را بگذارید دلیل درخواست»: another name for a piece of information.</summary>
    private bool Rename(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null) return false;
        List<int> old, now;
        var runs = new List<List<int>>();
        foreach (var i in c.At) if (Text.Tokens[i].Quoted) { if (runs.Count > 0 && runs[^1][^1] == i - 1 && !Text.Tokens[i].Before.Contains('«')) runs[^1].Add(i); else runs.Add([i]); }
        // («به‌جای «علت» بنویس | «دلیل درخواست»»)
        if (runs.Count == 1 && c.At[^1] > runs[0][^1] && Text.Clauses.FirstOrDefault(x => x.Index == c.Index + 1 && x.Sentence == c.Sentence && x.Part == c.Part) is { HasVerb: false } rest && rest.At.Count > 0 && rest.At.All(i => Text.Tokens[i].Quoted) && words.Contains("جای")) { runs.Add([.. rest.At]); Left(rest); _asked = rest.Index; }
        if (runs.Count == 2 && (words.Contains("به") || words.Contains("جای") || words.Contains("بجای")) && words.Any(w => w is "اصلاح" or "تغییر" or "تبدیل" or "عوض" or "بنویسید" or "بنویس" or "بگذارید" or "بگذار" or "شود" or "کنید" or "کن" or "باشد"))
            // «به‌جای «علت» بنویسید «دلیل»»، «به‌جای … «دلیل»، «علت»» name the old one first too
            (old, now) = (runs[0], runs[1]);
        else if (c.At.FindIndex(i => W(i) is "نام" or "اسم" or "عنوان") is >= 0 and <= 4 and var called && c.At.FindIndex(called + 1, i => W(i) == "را") is > 0 and var ra && words.Any(w => w is "بگذار" or "بگذارید" or "بذار" or "بذارید" or "کن" or "کنید" or "بکن" or "بکنید" or "تغییر" or "عوض"))
        {
            old = [.. c.At.Skip(called + 1).Take(ra - called - 1).Where(i => W(i) is not ("فیلد" or "ستون"))];
            now = [.. c.At.Skip(ra + 1).Where(i => W(i) is not ("به" or "هم" or "نیز" or "بگذار" or "بگذارید" or "بذار" or "بذارید" or "کن" or "کنید" or "بکن" or "بکنید" or "تغییر" or "عوض" or "بده" or "بدهید"))];
            // («… را هم بگذار | «مستندات پیشنهاد»»: the name after its verb)
            if (now.Count == 0 && Text.Clauses.FirstOrDefault(x => x.Index == c.Index + 1 && x.Sentence == c.Sentence && x.Part == c.Part) is { HasVerb: false, At.Count: <= 7 } after) { now = [.. after.At]; Left(after); _asked = after.Index; }
        }
        else return false;
        if (old.Count == 0 || now.Count is 0 or > 7 || Field(old) is not { Score: >= 0.8 } field) return false;
        var label = field.In.Labels[field.At];
        var name = Text.Raw(now).Trim('«', '»', ' ');
        // (conditions of the text still say it by its old name)
        field.In.Labels[field.At] = label with { Label = name, Was = label.Was ?? label.Label };
        did(SaidChange.FieldChanged, null, name);
        return true;
    }

    /// <summary>«مهلت برای مسئول تدارکات بود نه رئیس شعبه»: a time limit given to the wrong one goes to the other.</summary>
    private bool Moved(List<Clause> sentence)
    {
        var at = sentence.SelectMany(c => c.At).Order().ToList();
        if (at.Count is < 4 or > 20 || sentence.Any(c => c.IsCondition) || !at.Any(i => W(i) is "مهلت" or "فرصت" or "زمان" or "وقت") || at.FindIndex(i => W(i) == "نه") is not (> 1 and var not) || Text.Durations.Any(d => at.Contains(d.From))) return false;
        var who = _who.All(new Clause { At = at }, labelled: true);
        if (who.LastOrDefault(w => w.To < at[not]) is not { } right || who.FirstOrDefault(w => w.From > at[not]) is not { } wrong) return false;
        if (Passages.LastOrDefault(p => p.Person && p.Due is not null && p.Who.Any(w => SameWho(w.Actor, wrong.Actor))) is not { } had || Passages.LastOrDefault(p => p.Person && p.Who.Any(w => SameWho(w.Actor, right.Actor))) is not { } gets || had == gets) return false;
        (gets.Due, had.Due) = (had.Due, null);
        Changes.Add(new SaidChange(sentence[0].Part, Said(sentence), SaidChange.Amount, gets, gets.Due));
        _spoken = gets;
        return true;
    }

    /// <summary>«ببخشید اشتباه گفتم، منظورم ۶ ماه بود نه ۳ ماه»: another measure in the place of one said before — of a deadline, of a wait or
    /// in a condition.</summary>
    private bool Meaning(List<Clause> sentence, List<Clause> prior)
    {
        var at = sentence.SelectMany(c => c.At).Order().ToList();
        if (at.Count is 0 or > 16) return false;
        var words = Words(at);
        if (!words.Any(w => w is "منظورم" or "اشتباه" or "ببخشید") || sentence.Any(c => c.IsCondition)) return false;
        void Done(string? detail) => Changes.Add(new SaidChange(sentence[0].Part, Said(sentence), SaidChange.Amount, null, detail));
        var times = Text.Durations.Where(d => at.Contains(d.From)).ToList();
        if (times.Count is 1 or 2)
        {
            var old = times.FirstOrDefault(d => W(d.From - 1) is "نه" or "بجای" or "جای") ?? (times.Count == 1 ? Text.Durations.LastOrDefault(d => prior.Any(c => c.At.Contains(d.From))) : null);
            var now = times.LastOrDefault(d => d != old && !(W(d.From - 1) is "نه"));
            if (old is null || now is null) return false;
            var any = false;
            foreach (var p in Passages)
            {
                if (ProcessText.SameTime(p.Due, old.Iso)) { p.Due = now.Iso; any = true; }
                if (ProcessText.SameTime(p.Pause, old.Iso)) { p.Pause = now.Iso; any = true; }
            }
            if (ProcessText.SameTime(EachDue, old.Iso)) { EachDue = now.Iso; any = true; }
            if (ProcessText.SameTime(CaseDue, old.Iso)) { CaseDue = now.Iso; any = true; }
            // «بیشتر از ۳ ماه»: what a condition compares
            if (!any && PersianAmount.TryParse(Text.Raw(old.From, old.From), out var was)) { Amounts.Add((was.Value, Text.Raw(now.From, now.To))); any = true; }
            if (any) Done(now.Iso);
            return any;
        }
        var amounts = sentence.SelectMany(AmountsIn).ToList();
        if (amounts.Count is not (1 or 2)) return false;
        var before = amounts.FirstOrDefault(a => W(a.At - 1) is "نه" or "بجای" or "جای") ?? (amounts.Count == 1 ? prior.SelectMany(AmountsIn).LastOrDefault() : null);
        var next = amounts.LastOrDefault(a => a != before && W(a.At - 1) != "نه");
        if (before is null || next is null) return false;
        Amounts.Add((before.Value, WithUnit(next, before)));
        Done(WithUnit(next, before));
        return true;
    }

    /// <summary>«جای دو مرحلهٔ اول را عوض کن»، «ترتیب تأیید مالی و تأیید حقوقی را جابه‌جا کنید»: two steps, each where the other was.</summary>
    private bool Swap(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        var place = words.FindIndex(w => w is "جای" or "جا" or "ترتیب");
        if (c.Under is not null || place < 0 || place > 0 && words[place - 1] is "به" or "در" || !words.Any(w => w is "عوض" or "جابجا" or "جابه" or "برعکس" or "تعویض" or "وارونه")) return false;
        var steps = Passages.Where(p => p.Act is Act.Work or Act.Approve or Act.Notify or Act.Wait or Act.System).ToList();
        List<Passage> two = [];
        var numbered = c.At.Select(i => Array.IndexOf(Order_, W(i)) is >= 0 and var o ? o + 1 : Text.Tokens[i].Number && int.TryParse(W(i), out var n) ? n : 0).Where(n => n > 0 && n <= steps.Count).Distinct().ToList();
        if (words.Any(w => w is "مرحله" or "گام" or "کار") && words.Any(w => w is "دو" or "دوتا") && numbered is [] or [1]) two = words.Any(w => w is "اخر" or "اخری" or "پایانی") ? [.. steps.TakeLast(2)] : numbered.Count == 1 || words.Any(w => w is "نخست" or "اولی") ? [.. steps.Take(2)] : [];
        else if (words.Any(w => w is "مرحله" or "گام") && numbered.Count == 2) two = [steps[numbered[0] - 1], steps[numbered[1] - 1]];
        else
        {
            var named = c.At.Skip(place + 1).TakeWhile(i => W(i) is not ("را" or "عوض" or "جابجا" or "جابه" or "برعکس")).ToList();
            foreach (var and in Enumerable.Range(1, Math.Max(0, named.Count - 2)).Where(k => W(named[k]) is "و" or "با"))
            {
                List<int> left = [.. named.Take(and)], right = [.. named.Skip(and + 1)];
                bool Step(Passage p) => p.Person || p.Act == Act.Notify;
                if (Meant(left, Whom(c.With(left)), Step, 0.5) is { } one && Meant(right, Whom(c.With(right)), p => Step(p) && p != one, 0.5) is { } other) { two = [one, other]; break; }
            }
        }
        if (two.Count != 2 || two[0] == two[1]) return false;
        two = [.. two.OrderBy(Passages.IndexOf)];
        List<Passage> first = With(two[0]), second = With(two[1]);
        List<Passage> all = [.. Passages.Where(p => p == two[0] || p == two[1] || !first.Contains(p) && !second.Contains(p)).SelectMany(p => p == two[0] ? second : p == two[1] ? first : [p])];
        Passages.Clear();
        Passages.AddRange(all);
        _pair = two;
        _swapped = true;
        did(SaidChange.Moved, two[1], null);
        return true;

        // (what is said about a step goes with it)
        List<Passage> With(Passage p) => [p, .. Passages.Skip(Passages.IndexOf(p) + 1).TakeWhile(q => q.Act is Act.Reject or Act.Escalate or Act.Exempt)];
    }

    /// <summary>«اول فناوری اطلاعات میز را معلوم کند، بعد مدیر منابع انسانی تأیید کند»: steps said before, in this order.</summary>
    private bool Reorder(List<Clause> sentence)
    {
        if (_swapped || sentence.Count is < 2 or > 5 || W(sentence[0].At[0]) is not ("اول" or "ابتدا" or "نخست")) return false;
        var steps = new List<Passage>();
        foreach (var c in sentence)
        {
            if (c.IsCondition || c.IsTime || c.Under is not null || c.Otherwise || !c.HasVerb || c != sentence[0] && Text.Starts(c.At[0], Lexicon.Next) == 0 || Text.Durations.Any(d => c.At.Contains(d.From)) || Words(c.At).Any(w => w is "هم" or "نیز" or "اضافه")) return false;
            var who = Whom(c);
            if (who.Count == 0 || Meant([.. c.At.Skip(1)], who, p => p.Person && !steps.Contains(p) && p.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor))), 0.55) is not { } step) return false;
            steps.Add(step);
        }
        List<Passage> With(Passage p) => [p, .. Passages.Skip(Passages.IndexOf(p) + 1).TakeWhile(q => q.Act is Act.Reject or Act.Escalate or Act.Exempt)];
        var groups = steps.Select(With).ToList();
        // each into the next of the places they had
        var next = 0;
        List<Passage> all = [.. Passages.Where(p => steps.Contains(p) || !groups.Any(g => g.Contains(p))).SelectMany(p => steps.Contains(p) ? groups[next++] : [p])];
        Passages.Clear();
        Passages.AddRange(all);
        foreach (var c in sentence) Left(c);
        _pair = steps;
        _spoken = steps[^1];
        Changes.Add(new SaidChange(sentence[0].Part, Said(sentence), SaidChange.Moved, steps[^1]));
        return true;
    }

    /// <summary>«هم رئیس شعبه باید تأیید کند هم کارشناس حقوقی»: whoever of them does not do it yet does the same, right after.</summary>
    private bool BothOf(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null || words.Count(w => w == "هم") < 2 || !c.HasVerb || words.Any(Lexicon.Inform.Contains)) return false;
        var all = Whom(c);
        if (all.Count(a => W(a.From - 1) == "هم" || W(a.From - 1) is "به" or "برای" && W(a.From - 2) == "هم") < 2) return false;
        var rest = c.At.Where(i => !all.Any(a => i >= a.From && i <= a.To)).ToList();
        var known = all.Where(a => Passages.Any(p => p.Person && p.Who.Any(w => SameWho(w.Actor, a.Actor)))).ToList();
        if (known.Count == 0 || Meant(rest, known, p => p.Person && p.Who.Any(w => known.Any(a => SameWho(w.Actor, a.Actor))), 0.4) is not { } step) return false;
        var at = Passages.IndexOf(step) + 1;
        while (at < Passages.Count && Passages[at].Act is Act.Reject or Act.Escalate or Act.Exempt) at++;
        Passage? made = null;
        foreach (var a in all.Where(a => !step.Who.Any(w => SameWho(w.Actor, a.Actor))))
        {
            made = New(step.Act, c.With([.. rest.Concat(Enumerable.Range(a.From, a.To - a.From + 1)).Order()]));
            (made.When, made.Otherwise, made.Together, made.Inline) = (step.When, step.Otherwise, step.Together, false);
            made.Who.Add(a with { Part = SaidActor.Subject });
            Passages.Insert(at++, made);
        }
        if (made is null) return false;
        did(SaidChange.Added, made, null);
        return true;
    }

    /// <summary>Puts someone in the place of whoever did a piece of work (or was told).</summary>
    private void Give(Passage p, SaidActor to, PlanActor? from)
    {
        _replaced.AddRange(from is not null ? [from] : p.Who.Select(w => w.Actor));
        if (p.Act is Act.Notify or Act.Escalate && p.Toward is not null) { p.Toward = to.Actor; return; }
        var one = from is null ? -1 : p.Who.FindIndex(w => SameWho(w.Actor, from));
        // (it stands where the one before stood: the words around it are still about the work)
        var was = one >= 0 ? p.Who[one] : p.Who.FirstOrDefault();
        var said = was is null ? to with { Part = SaidActor.Subject } : new SaidActor(to.Actor, was.From, was.To, was.Part);
        if (one >= 0) p.Who[one] = said;
        else { p.Who.Clear(); p.Who.Add(said); }
    }

    /// <summary>«تأیید مدیر مالی همیشه لازم است»، «شرط مبلغ را بردارید»: no condition any more.</summary>
    private bool Always(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        var removes = words.Contains("شرط") && c.At.Any(i => Text.Starts(i, Removing) > 0);
        if (!removes && !(words.Any(w => w is "همیشه" or "همواره") && words.Any(w => w is "لازم" or "الزامی" or "باشد" or "باشه" or "کند" or "کنه" or "بکند" or "شود" or "ضروری"))) return false;
        bool Kept(Passage p) => (p.When is not null || p.Inline || p.Otherwise || Passages.Any(x => x.Act == Act.Exempt && x.Of == p)) && (p.Person || p.Act == Act.Notify);
        var rest = c.At.Where(i => W(i) is not ("شرط" or "همیشه" or "همواره" or "را" or "لازم" or "الزامی")).ToList();
        var who = Whom(c);
        var target = who.Count > 0 || About(rest).Count > 0 ? Meant(rest, who, Kept, 0.5) : null;
        target ??= _spoken is { } s && Kept(s) ? s : null;
        // «شرط مبلغ»: of the only one, or the one that compares it
        if (target is null && removes) target = Passages.Where(Kept).ToList() is [var one] ? one : Passages.LastOrDefault(p => p.When is { } w && About(rest).Any(x => w.At.Any(i => Same(W(i), x))));
        if (target is null)
        {
            if (!removes || _spoken is null || Changes.LastOrDefault() is not { Kind: SaidChange.When } last || last.Part != c.Part) return false;
            did(SaidChange.Nothing, _spoken, null);
            return true;
        }
        if (target.When is { } on) { Left(on); _lifted.Add(on.Index); }
        target.When = null;
        target.Otherwise = target.Inline = false;
        Passages.RemoveAll(x => x.Act == Act.Exempt && x.Of == target);
        did(SaidChange.When, target, null);
        return true;
    }

    /// <summary>«نوع مهر: ژلاتینی، برجسته، تاریخ‌دار»، «گزینه‌هایش ابتدایی، متوسطه اول و … باشد»: the choices of a field.</summary>
    private bool Chosen(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        List<int> at;
        (Passage In, int At)? field = null;
        // «رشته ورزشی را تایپ نکنند، …»: what it is about; «همین‌ها را گزینه کن»: said already
        if (words.Any(w => w is "تایپ" or "دستی") && (words.Any(Lexicon.Negative.Contains) || words.Contains("نمی")) && Field([.. c.At.TakeWhile(i => W(i) is not ("را" or "تایپ" or "دستی"))]) is { } typed) { _field = (typed.In, typed.At); did(SaidChange.Nothing, null, typed.In.Labels[typed.At].Label); return true; }
        if (words[0] is "همین" or "همینها" or "اینها" or "این" && words.Any(w => w is "گزینه" or "گزینهها" or "انتخاب" or "گزینهای") && words.Count <= 7 && Changes.LastOrDefault() is { Kind: SaidChange.FieldChanged } listed && listed.Part == c.Part) { did(SaidChange.Nothing, null, listed.Detail); return true; }
        // «از بین بدنسازی، شنا، والیبال و یوگا یکی را انتخاب کنند»
        if (c.At.FindIndex(i => W(i) is "بین" or "میان") is >= 0 and var among && words.Skip(among).Any(w => w is "انتخاب" or "برگزیند" or "یکی" or "گزینه"))
        {
            var list = c.At.Skip(among + 1).TakeWhile(i => W(i) is not ("یکی" or "انتخاب" or "فقط" or "تنها" or "را")).ToList();
            var of1 = among > 1 && Field([.. c.At.Take(among).Where(i => W(i) is not ("از" or "در" or "را"))]) is { } named1 ? (named1.In, named1.At) : _field;
            if (of1 is { } target1 && LabelReader.Options(Text, list) is { Count: >= 2 } picked)
            {
                target1.In.Labels[target1.At] = target1.In.Labels[target1.At] with { Options = picked, YesNo = false };
                did(SaidChange.FieldChanged, null, target1.In.Labels[target1.At].Label);
                return true;
            }
        }
        // «وضعیت تجهیزات سه حالت بیشتر ندارد: سالم، معیوب، مفقود»
        if (c.At.FindIndex(1, i => Text.Tokens[i].Colon) is > 1 and var states && c.At.Take(states).ToList().FindIndex(i => W(i) is "حالت" or "گزینه" or "مقدار" or "انتخاب") is > 1 and var counted
            && Field([.. c.At.Take(counted).Where(i => W(i) is not ("دو" or "سه" or "چهار" or "پنج" or "شش" or "فقط" or "تنها" or "چند") && !Text.Tokens[i].Number)]) is { } stated && LabelReader.Options(Text, [.. c.At.Skip(states)]) is { Count: >= 2 } those)
        {
            stated.In.Labels[stated.At] = stated.In.Labels[stated.At] with { Options = those, YesNo = false };
            did(SaidChange.FieldChanged, null, stated.In.Labels[stated.At].Label);
            return true;
        }
        if (words[0] is not ("گزینه" or "گزینهها" or "انتخابها" or "مقادیر" or "حالتها" or "گزینههایش") && c.At.FindIndex(i => W(i) is "گزینه" or "گزینهها" or "انتخابها" or "حالتها") is > 0 and var choices
            && Field([.. c.At.Take(choices).Where(i => W(i) is not ("برای" or "این" or "هم" or "فیلد"))]) is { } about)
        {
            // the choices are after a colon, here or in what follows in the sentence
            var with = Text.Clauses.Where(x => x.Part == c.Part && x.Sentence >= c.Sentence && x.Sentence <= c.Sentence + 1 && x.Index >= c.Index).FirstOrDefault(x => x.At.FindIndex(1, i => Text.Tokens[i].Colon) > 0 || x.Index > c.Index && Text.Tokens[x.At[0]].Colon);
            if (with is null) return false;
            var after = with.At.FindIndex(i => Text.Tokens[i].Colon);
            if (LabelReader.Options(Text, [.. with.At.Skip(after)]) is not { Count: >= 2 } said) return false;
            about.In.Labels[about.At] = about.In.Labels[about.At] with { Options = said, YesNo = false };
            if (with != c) { Left(with); _asked = with.Index; }
            did(SaidChange.FieldChanged, null, about.In.Labels[about.At].Label);
            return true;
        }
        if (words[0] is "گزینه" or "گزینهها" or "انتخابها" or "مقادیر" or "حالتها" or "گزینههایش")
        {
            var start = c.At.FindIndex(1, i => W(i) is not ("ها" or "های" or "هایش" or "هاش" or "اش" or "ش" or "ان" or "این" or "فیلد" or "را" or "ی"));
            if (start < 0) return false;
            // («گزینه‌های مقطع تحصیلی …»: that field; else the one just spoken of)
            var last = Changes.LastOrDefault(x => x.Kind is SaidChange.FieldAdded or SaidChange.FieldChanged && x.Part == c.Part)?.Detail;
            foreach (var p in Passages) if (last is not null && p.Labels.FindIndex(l => l.Label == last) is >= 0 and var i) field = (p, i);
            var colon = c.At.FindIndex(1, i => Text.Tokens[i].Colon);
            at = c.At.Skip(colon > 0 ? colon : start).TakeWhile(i => !(Lexicon.Finite.Contains(W(i)) && W(i + 1).Length >= 0 && i >= c.At[^1])).ToList();
            if (field is null && colon > 0 && (Field(c.At.Take(colon).ToList()) ?? (colon > start ? Field(c.At.Skip(start).Take(colon - start).ToList()) : null)) is { } of) field = (of.In, of.At);
        }
        else
        {
            var colon = c.At.FindIndex(1, i => Text.Tokens[i].Colon && !Text.Tokens[i].InParens);
            if (colon < 1 || c.HasVerb && !(words[^1] is "باشد" or "باشه") || Field(c.At.Take(colon).ToList()) is not { } known) return false;
            field = (known.In, known.At);
            at = c.At.Skip(colon).Where(i => !(i == c.At[^1] && Lexicon.Finite.Contains(W(i)))).ToList();
        }
        if (field is not { } f || LabelReader.Options(Text, at) is not { Count: >= 2 } options) return false;
        f.In.Labels[f.At] = f.In.Labels[f.At] with { Options = options, YesNo = false };
        did(SaidChange.FieldChanged, null, f.In.Labels[f.At].Label);
        return true;
    }

    /// <summary>«امحا قبل از تحویل مهر نو باشد»: a step said before, in another place.</summary>
    private bool Move(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null || words.Any(w => w is "هم" or "نیز" or "اضافه")) return false;
        var asides = _who.Asides(c).Where(a => a.Event.Count > 0 || a.Who is not null).ToList();
        if (asides.Count == 0) return false;
        var bare = c.At.Where(i => !asides.Any(a => i >= a.From && i <= a.To)).ToList();
        if (bare.Count is 0 or > 8 || W(bare[^1]) is not ("باشد" or "باشه" or "شود" or "بشود" or "بشه" or "بیاید" or "بیاد" or "برود" or "بره" or "گیرد" or "بگیرد" or "بیفتد")) return false;
        var who = Whom(c.With(bare));
        if (About(bare, who).Count == 0 && who.Count == 0) return false;
        // it must be one said before («نظر حقوقی بعد از آن گرفته شود» may be new)
        if (Meant(bare, who, p => p.Person || p.Act is Act.Notify or Act.Wait, 0.6) is not { } step || step.Clauses.Count > 0 && step.Clauses[0].Part == c.Part) return false;
        step.Asides.Clear();
        step.Asides.AddRange(asides);
        Order([step]);
        // «پرداخت سه روز بعد از تأیید انجام شود»: the wait comes before it
        if (asides.FirstOrDefault(a => a.Pause is not null) is { } later && Passages.ElementAtOrDefault(Passages.IndexOf(step) - 1) is not { Act: Act.Wait })
        {
            var wait = New(Act.Wait, c);
            wait.Clauses.Clear();
            wait.Pause = later.Pause;
            Passages.Insert(Passages.IndexOf(step), wait);
        }
        did(SaidChange.Moved, step, null);
        return true;
    }

    // ================================================================== what a sentence is about

    /// <summary>Everyone an instruction names; a short name («تدارکات») is whoever of the text it can only mean («مسئول تدارکات»).</summary>
    private List<SaidActor> Whom(Clause c)
    {
        var all = _who.All(c, labelled: true);
        for (var i = 0; i < all.Count; i++) if (Meaning(all[i].Actor) is { } meant) all[i] = all[i] with { Actor = meant };
        return all;
    }

    private PlanActor? Meaning(PlanActor who)
    {
        if (who.Kind != ActorKinds.Unit || ComposerText.Words(who.Text) is not { Length: > 0 } said || Lexicon.Jobs.Contains(said[0]) || Passages.Any(p => p.Who.Any(w => SameWho(w.Actor, who)) || p.Toward is { } to && SameWho(to, who))) return null;
        return Passages.SelectMany(p => p.Who).Where(w => w.Actor is { Kind: ActorKinds.Role or ActorKinds.Group, Name: { } name } && said.All(ComposerText.Words(name).Contains)).Select(w => w.Actor).DistinctBy(a => ComposerText.Norm(a.Name)).ToList() is [var one] ? one : null;
    }

    /// <summary>The same someone, by whatever part of the name each says («خانم کریمی» ↔ «سارا کریمی»).</summary>
    private static bool SameWho(PlanActor a, PlanActor b)
    {
        // («رئیس شعبه یا معاون شعبه»: either of them)
        if (a.Or is { Count: > 0 } or && or.Any(x => SameWho(x, b)) || b.Or is { Count: > 0 } others && others.Any(x => SameWho(a, x))) return true;
        if (a.Kind != b.Kind) return false;
        if (a.Kind is ActorKinds.SameAs) return false;
        if (string.IsNullOrEmpty(a.Name) && string.IsNullOrEmpty(b.Name)) return a.Levels == b.Levels;
        var x = ComposerText.Words(a.Name);
        var y = ComposerText.Words(b.Name);
        return x.Length > 0 && y.Length > 0 && (x.All(y.Contains) || y.All(x.Contains));
    }

    /// <summary>The telling words of an instruction: which work, which information — without the names in it.</summary>
    private List<string> About(IEnumerable<int> at, IReadOnlyList<SaidActor>? without = null) =>
        [.. Telling(at.Where(i => without is null || !without.Any(w => i >= w.From && i <= w.To))).Where(w => !Telltale.Contains(w) && !Text.Tokens.Any(t => t.Number && t.Word == w) && !Lexicon.Units.Contains(w))];

    /// <summary>The passage some words mean, by who does it and what is done in it; null when none is meant well enough.</summary>
    private Passage? Meant(IReadOnlyList<int> at, IReadOnlyList<SaidActor> who, Func<Passage, bool>? of = null, double least = 0.5)
    {
        var bare = About(at, who);
        var whole = About(at);
        // «مرحلهٔ سوم»، «مرحلهٔ آخر»
        if (bare.Count == 0 && who.Count == 0 && Numbered(at) is { } n) return n;
        (Passage P, double S, int I)? best = null;
        for (var i = 0; i < Passages.Count; i++)
        {
            var p = Passages[i];
            if (p.Act is Act.Reject or Act.Escalate or Act.Exempt or Act.End || (of is not null && !of(p))) continue;
            var have = Has(p);
            double Share(List<string> telling) => telling.Count == 0 ? 0 : (double)telling.Count(w => have.Any(x => Same(x, w))) / telling.Count;
            var named = who.Count > 0 && (p.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor))) || (p.Toward is { } to && who.Any(x => SameWho(x.Actor, to) || (x.Actor.Kind == ActorKinds.Initiator && to.Kind == ActorKinds.Initiator))));
            var share = Share(bare);
            var s = named ? 0.6 + (bare.Count == 0 ? 0.4 : share) : Math.Max(who.Count == 0 ? share : share * 0.6, Share(whole) - 0.1);
            // the work itself («تأیید …») rather than something said in passing
            if (bare.Any(w => p.Clauses.Any(c => VerbNoun(c) is { } v && Same(v, w)))) s += 0.05;
            // («اداره مالی» itself before «مدیر اداره مالی»)
            if (named && p.Who.Any(w => who.Any(x => x.Actor.Kind == w.Actor.Kind && ComposerText.Norm(x.Actor.Name) == ComposerText.Norm(w.Actor.Name)))) s += 0.03;
            // («تأیید اداره مالی را بردار»: the office's own approval, not its head's)
            if (who.Count == 0 && p.Who.Any(w => ComposerText.Words(w.Actor.Text) is { Length: > 0 } theirs && theirs.Select(Lexicon.Read).All(x => at.Any(i => Same(W(i), x))))) s += 0.03;
            // («ثبت نظر کارشناسی»: whose field that is, not the «کارشناس …»'s)
            if (share > 0 && p.Labels.Any(l => ComposerText.Words(l.Label).Select(Lexicon.Read).ToList() is { Count: > 0 } label && label.All(w => at.Any(i => Same(W(i), w))))) s += 0.1;
            if (named && bare.Count > 0 && share == 0) s = 0.4;
            if (best is null || s > best.Value.S + 0.001 || (Math.Abs(s - best.Value.S) <= 0.001 && p != _spoken && best.Value.P != _spoken)) best = (p, s, i);
        }
        return best is { } b && b.S >= least ? b.P : null;
    }

    /// <summary>The words a passage is known by: said in it, its title, who does it, and the noun of what it is.</summary>
    private List<string> Has(Passage p)
    {
        var have = p.Words.Select(W).Concat(ComposerText.Words(p.Title).Select(Lexicon.Read)).Concat(p.Who.SelectMany(w => ComposerText.Words(w.Actor.Name ?? w.Actor.Text))).ToList();
        if (p.Act == Act.Approve) have.AddRange(["تایید", "تصویب", "موافقت"]);
        if (p.Act == Act.Notify) have.AddRange(p.Channel switch { "sms" => ["پیامک", "اطلاع", "رسانی", "پیام", "خبر"], "email" => ["ایمیل", "اطلاع", "رسانی", "پیام", "خبر"], _ => ["اطلاع", "رسانی", "پیام", "خبر", "اعلان"] });
        if (p.Act == Act.Wait) have.AddRange(["انتظار", "صبر", "مکث"]);
        if (p.Act == Act.Start) have.AddRange(["ثبت", "درخواست", "شروع"]);
        return have;
    }

    /// <summary>«مرحلهٔ سوم»، «مرحله ۲»، «مرحلهٔ آخر»: by its place among the steps.</summary>
    private Passage? Numbered(IReadOnlyList<int> at)
    {
        var k = at.ToList().FindIndex(i => W(i) is "مرحله" or "گام");
        if (k < 0) return null;
        var steps = Passages.Where(p => p.Act is Act.Work or Act.Approve or Act.Notify or Act.Wait or Act.System).ToList();
        if (steps.Count == 0) return null;
        foreach (var j in new[] { k + 1, k - 1 })
        {
            if (j < 0 || j >= at.Count) continue;
            var w = W(at[j]);
            if (w is "اخر" or "پایانی" or "نهایی" or "اخرین") return steps[^1];
            var n = Array.IndexOf(Order_, w) is >= 0 and var o ? o + 1 : Text.Tokens[at[j]].Number && int.TryParse(w, out var said) ? said : PersianAmount.TryParse(w, out var r) && r.Value is > 0 and < 30 ? (int)r.Value : 0;
            if (n > 0 && n <= steps.Count) return steps[n - 1];
        }
        return null;
    }

    private static readonly string[] Order_ = [.. "اول دوم سوم چهارم پنجم ششم هفتم هشتم نهم دهم".Split(' ').Select(ComposerText.Norm)];

    /// <summary>A piece of information the words mean, and the passage it is entered in.</summary>
    private (Passage In, int At, double Score)? Field(IReadOnlyList<int> at)
    {
        // («ساعت»، «مبلغ»، «مدت» name information here)
        var heard = at.Select(W).ToList();
        var said = Telling(at).Where(w => !Telltale.Contains(w) && w is not ("پر" or "نوشتن" or "ورود") || Lexicon.Data.Contains(w)).ToList();
        if (said.Count == 0 && heard.Count < 2) return null;
        (Passage, int, double)? best = null;
        foreach (var p in Passages)
            for (var i = 0; i < p.Labels.Count; i++)
            {
                var label = ComposerText.Words(p.Labels[i].Label).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w)).ToList();
                // («روز مورد نظر»: by the whole of its name, whatever words it is of)
                if (string.Join(' ', heard.Where(w => w is not ("را" or "هم" or "فیلد"))) == string.Join(' ', ComposerText.Words(p.Labels[i].Label).Select(Lexicon.Read))) return (p, i, 1);
                if (label.Count == 0) continue;
                // («علت تغییر»: a word instructions are full of may be in a name)
                var of = (double)label.Count(w => heard.Any(x => Same(x, w))) / label.Count;
                if (said.Count == 0) continue;
                var back = (double)said.Count(w => label.Any(x => Same(x, w))) / said.Count;
                var score = of * 0.6 + back * 0.4;
                if (score >= 0.7 && (best is null || score > best.Value.Item3)) best = (p, i, score);
            }
        return best;
    }

    // ================================================================== taking away

    /// <summary>«آن مرحله را بردار»، «ساعت حرکت را هم نمی‌خواهیم»، «پیامک به گزارش‌دهنده را حذف کن»، «تأیید … اضافه است».</summary>
    private bool Remove(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        var k = c.At.FindIndex(i => Text.Starts(i, Removing) > 0);
        if (k < 0) return false;
        var length = Text.Starts(c.At[k], Removing);
        // «یک روز کاری هم بیشتر وقت نداشته باشد»: a deadline
        if (words.Contains("بیشتر") && Text.Durations.Any(d => c.At.Contains(d.From))) return false;
        // «اضافه کن» adds; «نیازی به تأیید … نیست» under a condition is an exemption; «فقط … لازم است» keeps
        var negates = words.Any(Lexicon.Negative.Contains) || words.Contains("نمی") || words.Any(w => w.StartsWith("نمیخوا", StringComparison.Ordinal));
        if (W(c.At[k]) is "نیازی" or "نیاز" && !negates) return false;
        if (c.Under is not null || c.Inline || words[0] is "برای" or "در") return false;
        var rest = c.At.Where((_, j) => j < k || j >= k + length).ToList();
        var who = Whom(c.With(rest)).Where(w => !w.Actor.Text.StartsWith("ان ", StringComparison.Ordinal)).ToList();
        var telling = About(rest);
        // («مبلغ درخواست را نپرس»: a name of words instructions are full of)
        var called = telling.Count == 0 && who.Count == 0 && rest.Count > 0 && Field(rest) is { Score: >= 0.99 };
        // «آن مرحله را بردار»، «حذفش کن»
        if (telling.Count == 0 && who.Count == 0 && !called && Numbered(rest) is null)
        {
            if (_spoken is not { } it)
            {
                if (Changes.LastOrDefault() is not { Kind: SaidChange.Removed or SaidChange.FieldRemoved } done || done.Part != c.Part) return false;
                did(SaidChange.Nothing, null, null);
                return true;
            }
            if (Passages.Contains(it)) Take(it, did, c);
            return true;
        }
        // «مهلت تأیید رئیس شعبه را بردار»
        if (words.Contains("مهلت") && Meant(rest, who, p => p.Person) is { } timed) { timed.Due = null; did(SaidChange.Due, timed, null); return true; }
        var step = words.Any(w => w is "مرحله" or "گام");
        var meant = Meant(rest, who);
        // «محل نگهداری و کد پرسنلی را حذف کن»: each
        var fields = LabelReader.List(Text, [.. rest.Where(i => W(i) is not ("را" or "فیلد" or "ستون" or "هم" or "دیگر" or "لطفا")).TakeWhile(i => W(i) is not ("از" or "در"))])
            .Select(l => Field([.. Enumerable.Range(l.From, l.To - l.From + 1)])).ToList();
        if (fields.Count < 2 || fields.Any(f => f is null)) fields = [Field(rest)];
        if (!step && fields.All(f => f is not null) && (meant is null || who.Count == 0 && (words.Any(w => w is "فیلد" or "ستون" or "فرم") || Score(meant, telling) <= fields[0]!.Value.Score)))
        {
            foreach (var f in fields.Select(f => f!.Value).OrderByDescending(f => f.At).ToList())
            {
                var label = f.In.Labels[f.At];
                f.In.Labels.RemoveAt(f.At);
                // (the words that said only that say nothing any more)
                if (label.From >= 0 && label.From < Text.Tokens.Count && Text.ClauseAt(label.From) is { } where && !f.In.Labels.Any(l => where.At.Contains(l.From))) Left(where);
                _gone = (Passages.IndexOf(f.In), f.In, f.At, f.In);
                did(SaidChange.FieldRemoved, null, label.Label);
            }
            return true;
        }
        if (meant is null || meant.Act == Act.Start) return false;
        // «تأیید … اضافه است؛ آن مرحله را بردار»: one of several who do it
        if (meant.Who.Count > 1 && who.Count == 1 && meant.Who.FindIndex(w => SameWho(w.Actor, who[0].Actor)) is >= 0 and var one) { meant.Who.RemoveAt(one); did(SaidChange.Removed, null, Text.Raw(who[0].From, who[0].To)); return true; }
        Take(meant, did, c);
        return true;
    }

    private double Score(Passage p, List<string> telling) { var have = Has(p); return telling.Count == 0 ? 0 : (double)telling.Count(w => have.Any(x => Same(x, w))) / telling.Count * 0.9; }

    private void Take(Passage p, Action<string, Passage?, string?> did, Clause c)
    {
        var at = Passages.IndexOf(p);
        foreach (var said in p.Clauses) Left(said);
        if (p.When is { } on) Left(on);
        _gonePassages.Add(p);
        Passages.Remove(p);
        // what was said about it goes with it
        Passages.RemoveAll(q => q.Act is Act.Escalate or Act.Reject && q.Clauses.Count > 0 && p.Clauses.Count > 0 && q.Clauses[0].Part == p.Clauses[^1].Part && q.Clauses[0].Sentence == p.Clauses[^1].Sentence && Passages.IndexOf(q) == at);
        _gone = (at, null, 0, p);
        did(SaidChange.Removed, null, p.Title ?? Text.Raw(p.Clauses.Count > 0 ? p.Clauses[0].At : c.At));
        _spoken = null;
    }

    // ================================================================== who

    /// <summary>«بایگانی را مدیر امور شعب انجام بدهد، نه اداره بازرسی»، «تأیید حقوقی را به‌جای خانم کریمی به گروه کارشناسان حقوقی بسپار»، «مسئول
    /// تخصیص خودرو کارشناس تدارکات باشد».</summary>
    private bool Hand(Clause c, List<string> words, List<Clause> sentence, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null || _who.Asides(c).Count > 0) return false;
        var all = Whom(c);
        SaidActor? old = null;
        // «به‌جای خانم کریمی …»
        if (c.At.FindIndex(i => Text.Starts(i, InsteadOf) > 0) is >= 0 and var k && k + Text.Starts(c.At[k], InsteadOf) is var past && past < c.At.Count) old = all.FirstOrDefault(a => a.From == c.At[past]);
        // «…، نه اداره بازرسی»
        if (sentence.FirstOrDefault(x => x != c && x.At.Count > 1 && !x.HasVerb && W(x.At[0]) == "نه") is { } not) old ??= Whom(not.With([.. not.At.Skip(1)])).FirstOrDefault();
        // («به‌جای آقای محمدی، آقای رضا محمدی»: by his whole name, another)
        var now = all.Where(a => old is null || a.From != old.From && (!SameWho(a.Actor, old.Actor) || a.Actor.Kind == ActorKinds.Person && old.Actor.Kind == ActorKinds.Person && ComposerText.Words(a.Actor.Name).Length > ComposerText.Words(old.Actor.Name).Length)).ToList();
        if (now.Count == 0 || now.All(n => n.Actor.Kind == ActorKinds.SameAs)) return false;
        var next = now.FirstOrDefault(a => a.Part is SaidActor.By or SaidActor.Toward or SaidActor.With) ?? now[^1];
        var rest = c.At.Where(i => !all.Any(a => i >= a.From && i <= a.To)).ToList();
        // «مجوز انتشار را هم آقای صادقی از اداره حقوقی صادر می‌کند»: work nobody was named for
        if (old is null && c.HasVerb && c.At.Any(i => W(i) == "را") && !Text.Durations.Any(d => c.At.Contains(d.From)) && About(rest).Count > 0 && Meant(rest, [], p => p.Person && p.Who.Count == 0, 0.6) is { } nobodys)
        {
            Give(nobodys, next, null);
            did(SaidChange.Who, nobodys, Text.Raw(next.From, next.To));
            return true;
        }
        if (old is not null)
        {
            // whoever did it: a step of theirs, told apart by the words of the work
            var theirs = Passages.Where(p => p.Who.Any(w => SameWho(w.Actor, old.Actor)) || (p.Toward is { } t && SameWho(t, old.Actor))).ToList();
            var target = About(rest).Count == 0 ? theirs.LastOrDefault() : Meant(rest, [old], p => theirs.Contains(p), 0.3) ?? (theirs.Count == 1 ? theirs[0] : null);
            target ??= Meant(rest, []);
            if (target is null) return false;
            // «معاون شعبه هم بتواند به‌جای رئیس شعبه تأیید کند»: either of them
            if (words.Any(w => w is "هم" or "نیز" or "بتواند" or "تواند" or "بتونه" or "میتواند" or "میتونه") && target.Who.FindIndex(w => SameWho(w.Actor, old.Actor)) is >= 0 and var beside)
            {
                target.Who[beside] = target.Who[beside] with { Actor = ActorReader.Either(target.Who[beside].Actor, next.Actor) };
                did(SaidChange.Who, target, ReadingPlanner.Called(target.Who[beside].Actor));
                return true;
            }
            Give(target, next, old.Actor);
            did(SaidChange.Who, target, Text.Raw(next.From, next.To));
            return true;
        }
        if (words.Any(w => w is "هم" or "نیز" or "علاوه") || !words.Any(Assigning.Contains) || About(rest).Count == 0) return false;
        // no other work is said than handing it over: «X را Y انجام بدهد»
        var ra = c.At.FindIndex(i => W(i) == "را");
        var generic = VerbNoun(c) is null or "انجام" or "عهده" or "واگذار" or "سپرده" or "محول" or "باشد" || words[^1] is "باشد" or "باشه" or "است" or "بسپار" or "بسپارید" or "بده" or "بدهید" or "کن" or "کنید" or "بگذار" or "بگذارید" || W(c.At[0]) is "مسوول" or "مسوولیت";
        if (!generic || (ra < 0 && !(W(c.At[0]) is "مسوول" or "مسوولیت") && !words.Contains("عهده"))) return false;
        // «خرید را مسئول تدارکات و کارشناس حقوقی انجام بدهند»: all of them
        if (now.Count > 1 && now.Zip(now.Skip(1)).All(x => x.Second.From - x.First.To <= 2 && (Text.Tokens[x.Second.From].Comma || W(x.Second.From - 1) == "و")) && now[^1].Actor.Kind != ActorKinds.SameAs && Meant(rest, [], p => p.Person, 0.6) is { } both && !Text.Durations.Any(d => c.At.Contains(d.From)))
        {
            _replaced.AddRange(both.Who.Select(w => w.Actor).Where(a => !now.Any(n => SameWho(n.Actor, a))));
            var stood = both.Who.FirstOrDefault();
            both.Who.Clear();
            both.Who.AddRange(now.Select(n => stood is null ? n with { Part = SaidActor.Subject } : new SaidActor(n.Actor, stood.From, stood.To, stood.Part)));
            both.Nobody = false;
            did(SaidChange.Who, both, string.Join(" و ", now.Select(n => Text.Raw(n.From, n.To))));
            return true;
        }
        if (Meant(rest, [], p => p.Person, 0.6) is not { } work || work.Who.Any(w => SameWho(w.Actor, next.Actor)) || Text.Durations.Any(d => c.At.Contains(d.From))) return false;
        Give(work, next, null);
        did(SaidChange.Who, work, Text.Raw(next.From, next.To));
        return true;
    }

    /// <summary>«گزارش‌ها به نوبت بین اعضای میز خدمت تقسیم شود»، «… هم‌زمان انجام شوند»، «به‌جای پیامک ایمیل بزن».</summary>
    private bool Side(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (_who.PickOf(c) is { } pick)
        {
            var who = Whom(c).Where(w => w.Actor.Kind is ActorKinds.Group or ActorKinds.Unit or ActorKinds.Role).ToList();
            var target = who.Count > 0 ? Passages.LastOrDefault(p => p.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor))) && (p.Clauses.Count == 0 || p.Clauses[0].Part < c.Part)) : Meant(c.At, [], p => p.Person) ?? _spoken;
            if (target is not null && target.Who.Count > 0)
            {
                foreach (var w in target.Who) if (w.Actor.Kind is ActorKinds.Group or ActorKinds.Unit or ActorKinds.Role) w.Actor.Pick = pick;
                did(SaidChange.Pick, target, pick);
                return true;
            }
        }
        // «این دو تأیید هم‌زمان انجام شوند»، «تأیید حقوقی و تأیید مالی هم‌زمان باشند»
        // («مدیر مستقیم و مدیر مالی هم‌زمان تأیید کنند»: said of two who do it already)
        if (c.Together && words.All(w => w != "را") && (words[^1] is "باشند" or "باشد" or "شوند" or "شود" or "بشن" or "بشه" or "باشن" or "برود" or "بروند" || words[^1] is "کنند" or "بکنند" or "کنن" or "بکنن" or "بدهند" or "دهند" or "بدن"
            && Whom(c) is { Count: >= 2 } two && two.All(x => Passages.Any(p => p.Person && p.Who.Any(w => SameWho(w.Actor, x.Actor))))))
        {
            var who = Whom(c);
            var both = who.Count >= 2 ? Passages.Where(p => p.Person && p.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor)))).ToList()
                : words.Any(w => w is "دو" or "هردو") ? Passages.Where(p => p.Person).TakeLast(2).ToList() : Both(c);
            if (both.Count >= 2)
            {
                Along(both);
                did(SaidChange.Together, both[0], null);
                return true;
            }
        }
        // «پیدا کردن مترجم و آماده کردن تعهدنامه با هم جلو بروند»
        List<Passage> Both(Clause of) => Two(of.At.TakeWhile(i => Text.Starts(i, Lexicon.Together) == 0).ToList());
        // «یادآوری را هم به همان ایمیل بفرستید»: that notice, this way
        if (words.Contains("ایمیل") != words.Contains("پیامک") && words.Contains("را") && words.Any(w => w is "یاداوری" or "خبر" or "پیام" or "اطلاع" or "اعلان") && words[^1] is "بفرستید" or "بفرست" or "بزنید" or "بزن" or "برود" or "بره" or "شود" or "بشه" or "کنید" or "کن" or "بدهید" or "بده"
            && Whom(c).All(w => w.Actor.Text.StartsWith("همان", StringComparison.Ordinal)) && Passages.LastOrDefault(p => p.Act == Act.Notify) is { } told0)
        {
            told0.Channel = words.Contains("ایمیل") ? "email" : "sms";
            did(SaidChange.Notice, told0, told0.Channel);
            return true;
        }
        // «به‌جای پیامک ایمیل بزن»
        if (words.Contains("پیامک") && words.Contains("ایمیل") && c.At.Any(i => Text.Starts(i, InsteadOf) > 0) && _who.All(c).Count == 0)
        {
            var from = c.At.First(i => Text.Starts(i, InsteadOf) > 0);
            var old = c.At.FirstOrDefault(i => i > from && W(i) is "پیامک" or "ایمیل");
            var (was, now) = W(old) == "پیامک" ? ("sms", "email") : ("email", "sms");
            var told = Passages.Where(p => p.Act == Act.Notify && p.Channel == was).ToList();
            foreach (var p in told) p.Channel = now;
            if (told.Count > 0) { did(SaidChange.Notice, told[^1], now); return true; }
        }
        return false;
    }

    /// <summary>Two pieces of work some words name («آزمایش ژنراتور و هماهنگی تانکر»), in their order.</summary>
    private List<Passage> Two(List<int> at)
    {
        foreach (var and in Enumerable.Range(1, Math.Max(0, at.Count - 2)).Where(k => W(at[k]) == "و"))
            if (Meant(at.Take(and).ToList(), [], p => p.Person, 0.5) is { } one && Meant(at.Skip(and + 1).ToList(), [], p => p.Person && p != one, 0.5) is { } two) return [.. new[] { one, two }.OrderBy(Passages.IndexOf)];
        return [];
    }

    /// <summary>Puts pieces of work next to each other, done together.</summary>
    private void Along(List<Passage> both)
    {
        var at = Passages.IndexOf(both[0]);
        foreach (var p in both) { p.Together = true; Passages.Remove(p); }
        Passages.InsertRange(Math.Min(at, Passages.Count), both);
    }

    // ================================================================== time and amounts

    /// <summary>«یک روز کاری وقت بده»، «حداکثر ۶ ساعت کاری مهلت داشته باشد»، «مهلت تأیید را ۲ روز کن».</summary>
    private bool Time(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        var said = Text.Durations.Where(d => c.At.Contains(d.From)).ToList();
        // «پنج روز … زیاد است، بکنیدش سه روز»
        if (_timed is { } timed && said.Count == 1 && c.Under is null && About(c.At.Where(i => i < said[0].From || i > said[0].To)).All(w => timed.Wait && (Lexicon.Waiting.Contains(w) || Lexicon.Inform.Contains(w) || Lexicon.Remind.Contains(w) || Passages.ElementAtOrDefault(Passages.IndexOf(timed.Work) + 1) is { } then && Has(then).Any(x => Same(x, w))) || w is "یکی" or "همین"))
        {
            if (timed.Wait) timed.Work.Pause = said[0].Iso; else timed.Work.Due = said[0].Iso;
            _timed = null;
            did(SaidChange.Due, timed.Work, said[0].Iso);
            return true;
        }
        if (said.Count == 0 || words.Any(Lexicon.Waiting.Contains)) return false;
        var limit = words.Any(w => w is "وقت" or "مهلت" or "فرصت" or "ظرف" or "حداکثر" or "زمان" or "طی" or "تا") || said.Any(d => d.Kind == SaidDuration.Deadline);
        if (!limit || c.Under is not null) return false;
        // «از ۲ روز به ۳ روز»: the last said is the new one
        var due = said.Count > 1 && W(said[0].From - 1) is "از" or "جای" ? said[^1] : said.Count > 1 && words.Contains("جای") ? said.FirstOrDefault(d => W(d.From - 1) != "جای") ?? said[^1] : said[0];
        // «یک روز بیشتر کن»، «یک روز از مهلت … کم کن»، «دو روز تمدید کنید»: of what it is now («بیشتر از دو روز نشود» says how long it is)
        var change = 0;
        // («یک روز کاری بیشتر وقت نداشته باشد»: no more than a day)
        if (said.Count == 1 && !words.Any(w => Lexicon.Negative.Contains(w) || w is "نداشته" or "نمی" or "نبرد"))
        {
            var then = c.At.Where(i => i > due.To).Select(W).SkipWhile(w => w is "هم" or "نیز" or "دیگر" or "دیگه" or "کاری" or "اداری").ToList();
            var ends = words[^1] is "کن" or "کنید" or "بکن" or "بکنید" or "کنیم" or "شود" or "بشود" or "بشه" or "بده" or "بدهید" or "بگذار" or "بگذارید" ? words.SkipLast(1).LastOrDefault() : words[^1];
            if (then is ["بیشتر", not "از", ..] or ["بیشتر"] or ["اضافه", ..] or ["افزایش", ..] or ["تمدید", ..] || ends is "تمدید" or "افزایش" || ends is "اضافه" && (W(due.From - 1) != "مهلت" || words.Contains("به"))) change = 1;
            else if (then is ["کمتر", not "از", ..] or ["کمتر"] or ["کم", ..] or ["کاهش", ..] || ends is "کم" or "کاهش" or "کسر") change = -1;
        }
        string? Changed(string? now) => now is null || !Bpm.Calendar.IsoDuration.TryParse(now, out var x) || !Bpm.Calendar.IsoDuration.TryParse(due.Iso, out var y) ? null
            : change > 0 ? new Bpm.Calendar.IsoDuration(x.Years + y.Years, x.Months + y.Months, x.Weeks + y.Weeks, x.Days + y.Days, x.Hours + y.Hours, x.Minutes + y.Minutes, 0).ToString()
            // (a day from two weeks, an hour from three days: how long a working day is is not said here)
            : new Bpm.Calendar.IsoDuration(x.Years - y.Years, x.Months - y.Months, x.Weeks - y.Weeks, x.Days - y.Days, x.Hours - y.Hours, x.Minutes - y.Minutes, 0) is var left && left is { Years: >= 0, Months: >= 0, Weeks: >= 0, Days: >= 0, Hours: >= 0, Minutes: >= 0, IsZero: false } ? left.ToString() : null;
        if (due.Scope == SaidDuration.Case)
        {
            if ((change == 0 ? due.Iso : Changed(CaseDue)) is not { } whole) { did(SaidChange.Unread, null, null); return true; }
            CaseDue = whole;
            did(SaidChange.Case, null, whole);
            return true;
        }
        if (_pair.Count == 2 && words.Any(w => w is "نفری" or "کدام" or "هرکدام" or "کدوم" or "هرکدوم" or "هریک" or "دو" or "هردو" or "جفت"))
        {
            foreach (var p in _pair) p.Due = change == 0 ? due.Iso : Changed(p.Due ?? EachDue) ?? p.Due;
            did(SaidChange.Due, _pair[^1], _pair[^1].Due);
            return true;
        }
        // «برای هر کدام از دو تأیید حداکثر سه روز کاری مهلت بگذارید»، «مهلت هر دو تأیید سه روز کاری باشد»: of the approvals alone
        if (c.At.Where(i => i < due.From || i > due.To).Select(W).ToList() is var around && around.Any(w => w is "تایید" or "تاییدها" or "تاییدهای") && around.Any(w => w is "هر" or "هردو" or "هرکدام" or "هریک" or "دو" or "همه" or "تمام") && !around.Any(w => w is "مرحله" or "مراحل" or "کارها")
            && _who.All(c, labelled: true).Count == 0 && Passages.Where(p => p.Act == Act.Approve).ToList() is { Count: > 1 } approvals)
        {
            var these = around.Contains("سه") ? approvals.TakeLast(3).ToList() : around.Contains("دو") || around.Contains("هردو") ? approvals.TakeLast(2).ToList() : approvals;
            if (these.Any(p => (change == 0 ? due.Iso : Changed(p.Due ?? EachDue)) is null)) { did(SaidChange.Unread, null, null); return true; }
            foreach (var p in these) p.Due = change == 0 ? due.Iso : Changed(p.Due ?? EachDue);
            did(SaidChange.Due, these[^1], these[^1].Due);
            return true;
        }
        if (due.Scope == SaidDuration.Each || (words.Contains("مراحل") && words.Any(w => w is "همه" or "تمام" or "تمامی" or "کلیه")))
        {
            if (change != 0)
            {
                var longer = Passages.Where(p => p.Person && (p.Due ?? EachDue) is not null).ToList();
                if (longer.Count == 0 || longer.Any(p => Changed(p.Due ?? EachDue) is null)) { did(SaidChange.Unread, null, null); return true; }
                foreach (var p in longer) p.Due = Changed(p.Due ?? EachDue);
                EachDue = Changed(EachDue);
                did(SaidChange.Due, null, longer[^1].Due);
                return true;
            }
            EachDue = due.Iso;
            foreach (var p in Passages.Where(p => p.Person)) p.Due = due.Iso;
            did(SaidChange.Due, null, due.Iso);
            return true;
        }
        var asides = _who.Asides(c).Where(a => a.Event.Count > 0 || a.Who is not null).ToList();
        var rest = c.At.Where(i => !said.Any(d => i >= d.From && i <= d.To) && !asides.Any(a => i >= a.From && i <= a.To)).ToList();
        var who = Whom(c.With(rest));
        var target = About(rest, who).Count == 0 && who.Count == 0 ? Numbered(rest) ?? _spoken ?? Passages.LastOrDefault(p => p.Person) : Meant(rest, who, p => p.Person || p.Act == Act.Start);
        if (target is null) return false;
        // «بعد از آن مدیر مالی ظرف دو روز پرداخت را انجام دهد»: new work, with its deadline
        if (who.Count > 0 && !target.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor)))) return false;
        if (asides.Count > 0 && Score(target, About(rest, who)) < 0.6) return false;
        if ((change == 0 ? due.Iso : Changed(target.Due ?? EachDue)) is not { } until) { did(SaidChange.Unread, null, null); return true; }
        target.Due = until;
        did(SaidChange.Due, target, until);
        return true;
    }

    /// <summary>«حد ۳۰۰ میلیون تومان را بکن ۵۰۰ میلیون»، «به‌جای ۳۰۰ میلیون، ۵۰۰ میلیون باشد»، «سقف تأیید مدیر مالی را ۵۰۰ میلیون کن».</summary>
    private bool Replace(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        var said = AmountsIn(c);
        if (said.Count == 0 || c.Under is not null) return false;
        var known = Text.Clauses.Where(x => x.Part < c.Part).SelectMany(AmountsIn).Select(a => a.Value).ToHashSet();
        // «از ۲۰۰ به ۵۰۰ میلیون تومان»: the first in the scale of the second
        if (said.Count == 2 && !known.Contains(said[0].Value) && W(said[0].At - 1) == "از" && new[] { 1_000m, 1_000_000m, 1_000_000_000m }.Where(x => said[1].Value >= x && known.Contains(said[0].Value * x)).ToList() is [var scale])
            said[0] = said[0] with { Value = said[0].Value * scale, Unit = said[1].Unit, Text = said[0].Text + (said[1].Unit ? " تومان" : "") };
        if (said.Count == 2 && said.FirstOrDefault(a => known.Contains(a.Value)) is { Text: not null } old && said.FirstOrDefault(a => a.At != old.At) is { Text: not null } now && !(known.Contains(now.Value) && now.At < old.At))
        {
            Amounts.Add((old.Value, WithUnit(now, old)));
            did(SaidChange.Amount, null, WithUnit(now, old));
            return true;
        }
        // one amount: of the only condition, or of the step it names («سقف تأیید مدیر مالی را ۵۰۰ میلیون کن»)
        if (said.Count == 1 && words.Any(w => w is "حد" or "سقف" or "مبلغ" or "استانه" or "کف" or "حداقل" or "مرز") && words.Any(w => w is "کن" or "کنید" or "بکن" or "بکنید" or "باشد" or "باشه" or "بشود" or "بشه" or "شود" or "بگذار" or "بگذارید" or "تغییر") && !known.Contains(said[0].Value))
        {
            var who = Whom(c);
            var rest = c.At.Where(i => i < said[0].At || i > said[0].To).ToList();
            var target = About(rest, who).Count == 0 && who.Count == 0 ? null : Meant(rest, who, p => p.Person);
            var of = (target is null ? Text.Clauses.Where(x => x.Part < c.Part && (x.IsCondition || x.Inline)) : target.Clauses.Where(x => x.Inline).Concat(target.When is { } w0 ? [w0] : [])).SelectMany(AmountsIn).DistinctBy(a => a.Value).ToList();
            if (of.Count != 1) return false;
            Amounts.Add((of[0].Value, WithUnit(said[0], of[0])));
            did(SaidChange.Amount, target, WithUnit(said[0], of[0]));
            return true;
        }
        return false;
    }

    private sealed record SaidAmount(decimal Value, string Text, int At, int To, bool Unit);

    /// <summary>The amounts and counts a clause says (no durations), each with the place it is said.</summary>
    private List<SaidAmount> AmountsIn(Clause c)
    {
        var found = new List<SaidAmount>();
        for (var k = 0; k < c.At.Count; k++)
        {
            var w = W(c.At[k]);
            // («یک»، «دو» alone count things; «دو میلیارد» is an amount)
            if (!Text.Tokens[c.At[k]].Number && !(PersianAmount.TryParse(w, out _) && (w is not ("یک" or "و" or "نه" or "دو" or "سه") || k + 1 < c.At.Count && W(c.At[k + 1]) is "هزار" or "میلیون" or "میلیارد" or "درصد"))
                || Text.Durations.Any(d => c.At[k] >= d.From && c.At[k] <= d.To)) continue;
            PersianAmount.Result? best = null;
            var to = k;
            for (var j = k; j < c.At.Count && j < k + 9; j++)
            {
                if (j > k && Text.Tokens[c.At[j]].Comma) break;
                if (!PersianAmount.TryParse(string.Join(' ', c.At.Skip(k).Take(j - k + 1).Select(W)), out var r)) { if (W(c.At[j]) != "و") break; continue; }
                best = r;
                to = j;
            }
            if (best is not { } b) continue;
            var unit = Enumerable.Range(k, to - k + 1).Any(j => W(c.At[j]) is "تومان" or "ریال");
            found.Add(new SaidAmount(b.Value, Text.Raw(c.At[k], c.At[to]), c.At[k], c.At[to], unit));
            k = to;
        }
        return found;
    }

    /// <summary>A limit said again without its unit is in the unit of the one it replaces.</summary>
    private static string WithUnit(SaidAmount now, SaidAmount old)
    {
        if (now.Unit || !old.Unit) return now.Text;
        return now.Text + (ComposerText.Words(old.Text).Contains("ریال") ? " ریال" : " تومان");
    }

    // ================================================================== information

    /// <summary>«نوع خودرو را بپرس: سواری یا ون»، «شماره همراه را هم همان اول بگیرید»، «کد ملی اختیاری باشد».</summary>
    private bool Ask(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        if (c.Under is not null) return false;
        // «کد ملی اجباری نباشد»، «پیوست را اختیاری کن»
        if (words.FindIndex(w => w is "اختیاری" or "اجباری" or "الزامی" or "دلخواه") is >= 0 and var o && Field([.. c.At.Take(o)]) is { } known)
        {
            var optional = (words[o] is "اختیاری" or "دلخواه") != words.Skip(o + 1).Any(Lexicon.Negative.Contains);
            known.In.Labels[known.At] = known.In.Labels[known.At] with { Optional = optional };
            did(SaidChange.FieldChanged, null, known.In.Labels[known.At].Label);
            return true;
        }
        // «برای کارشناس منابع انسانی یک جای «توضیحات کارشناس» هم بگذارید»
        if (c.At.FindIndex(1, i => W(i) is "جای" or "جا" or "فیلد" or "خانه" or "قسمت" or "بخش" or "ستون" or "کادر") is > 0 and var room && words.Any(w => w is "بگذار" or "بگذارید" or "بذار" or "بذارید" or "اضافه" or "باشد" or "باشه" or "افزوده" or "کنید")
            && Whom(c.With([.. c.At.Take(room)])).FirstOrDefault() is { } whose && Passages.LastOrDefault(p => p.Person && p.Who.Any(w => SameWho(w.Actor, whose.Actor))) is { } theirs)
        {
            var after = c.At.Skip(room + 1).ToList();
            var named = after.Any(i => Text.Tokens[i].Quoted) ? [.. after.SkipWhile(i => !Text.Tokens[i].Quoted).TakeWhile(i => Text.Tokens[i].Quoted)]
                : after.SkipWhile(i => W(i) is "برای" or "به" or "نام").TakeWhile(i => W(i) is not ("هم" or "نیز" or "را") && !Asking.Contains(W(i)) && !Lexicon.Finite.Contains(W(i))).ToList();
            if (named.Count is > 0 and <= 7)
            {
                var wish0 = Text.Clauses.Any(x => x.Sentence == c.Sentence && x.IsCondition && Words(x.At).Any(w => w is "خواست" or "دل" or "دلش" or "بخواهد" or "لازم")) || words.Any(w => w is "اختیاری" or "دلخواه");
                theirs.Labels.Add(new SaidLabel(Text.Raw(named).Trim('«', '»', ' '), [], null, wish0, named[0], named[^1]));
                did(SaidChange.FieldAdded, theirs, theirs.Labels[^1].Label);
                return true;
            }
        }
        var asides = _who.Asides(c);
        // «هنگام تحویل، نام تحویل‌گیرنده هم ثبت شود»: in that step; «همان اول» at the start
        var start = c.At.Any(i => Text.Starts(i, AtStart) > 0);
        var body = c.At.Where(i => !asides.Any(a => i >= a.From && i <= a.To)).ToList();
        for (var j = 0; j < body.Count; j++)
            if (Math.Max(Text.Starts(body[j], AtStart), Instead(body[j])) is > 0 and var n) { body.RemoveRange(j, Math.Min(n, body.Count - j)); j--; }
        var replaced = c.At.Any(i => Instead(i) > 0);
        // «عوضش بپرسید | مدت فیلم‌برداری چند ساعت است»: what is asked follows
        if (body.Count is 1 or 2 && Asking.Contains(W(body[^1])) && Text.Clauses.FirstOrDefault(x => x.Index == c.Index + 1 && x.Sentence == c.Sentence) is { } asked
            && asked.At.TakeWhile(i => W(i) is not ("چند" or "چه" or "کدام" or "چقدر" or "کجا" or "کی" or "چیست" or "کجاست" or "را") && !Lexicon.Finite.Contains(W(i))).ToList() is { Count: >= 1 and <= 6 } about0) { body = [.. about0, body[^1]]; Left(asked); _asked = asked.Index; }
        var asks = body.FindIndex(i => Asking.Contains(W(i)) || W(i) is "بگیرید" or "بپرسید");
        if (asks < 0) return false;
        var who = _who.Performers(c.With(body));
        // «کارشناس حقوقی هم پرونده را ببیند و نظر حقوقی را ثبت کند»: that is work of somebody new, not a field alone
        var doer = who.Count > 0 ? Passages.LastOrDefault(p => p.Who.Any(w => who.Any(x => SameWho(x.Actor, w.Actor)))) : null;
        if (who.Count > 0 && doer is null) return false;
        var labels = Labels(c, body, who);
        if (labels.Count == 0) return false;
        // «مدیر مالی حتماً علت رد را بنویسد»: whoever refuses writes why, in every approval
        if (labels.All(l => ComposerText.Words(l.Label) is ["علت" or "دلیل", "رد" or "مخالفت" or "عدم", ..]) && (doer ?? Passages.LastOrDefault(p => p.Act == Act.Approve)) is { Act: Act.Approve } refuses)
        {
            if (!Remarks.Contains(ReasonAsked)) Remarks.Add(ReasonAsked);
            did(SaidChange.Nothing, refuses, null);
            return true;
        }
        var adds = words.Any(w => w is "اضافه" or "افزوده" or "بپرس" or "بپرسید" or "بپرسه" or "پرسیده" or "بگیر" or "بگیرید" or "بگیرند" or "گرفته");
        // «تأیید مدیر مالی را هم اضافه کن»: a step; «بررسی حقوقی اضافه شود»
        if (labels.All(l => !Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)])) && (Lexicon.Work.Contains(W(labels[0].From)) || Lexicon.Review.Contains(W(labels[0].From)))) return false;
        if (!adds && !start && !replaced && labels.All(l => !Lexicon.IsData([.. ComposerText.Words(l.Label).Select(Lexicon.Read)]))) return false;
        Passage? into = null;
        var at = -1;
        if (start) into = Passages.FirstOrDefault(p => p.Act == Act.Start);
        else if (replaced && _gone is { In: { } where } g) { into = where; at = g.Label; }
        else if (doer is not null) into = doer;
        else if (body.FindIndex(i => W(i) is "مرحله" or "هنگام" or "موقع" or "زمان" or "گام") is >= 0 and var place && Meant([.. body.Skip(place + 1).TakeWhile(i => !Text.Tokens[i].Comma || i == body[place + 1])], [], p => p.Person, 0.6) is { } there) into = there;
        else if (asides.Count == 0 && _spoken is { Act: Act.Work or Act.Approve or Act.Start } spoken && Changes.LastOrDefault() is { Part: var part } && part == c.Part) into = spoken;
        else if (asides.Count > 0) return false;
        into ??= Passages.FirstOrDefault(p => p.Act == Act.Start);
        if (into is null)
        {
            // nobody was said to start it: whoever starts gives these
            into = new Passage { Act = Act.Start };
            into.Who.Add(new SaidActor(new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator }, 0, 0, SaidActor.Subject));
            Passages.Insert(0, into);
        }
        foreach (var l in labels)
        {
            // said again with choices: the same information
            if (into.Labels.FindIndex(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label)) is >= 0 and var same) { if (l.Options.Count > 0) into.Labels[same] = into.Labels[same] with { Options = l.Options }; did(SaidChange.FieldChanged, null, l.Label); continue; }
            if (at >= 0 && at <= into.Labels.Count) into.Labels.Insert(at++, l);
            else into.Labels.Add(l);
            did(SaidChange.FieldAdded, null, l.Label);
        }
        return true;
    }

    /// <summary>The labels an instruction asks for: the words before «را» or its verb, with the choices after a colon.</summary>
    private List<SaidLabel> Labels(Clause c, List<int> body, List<SaidActor> who)
    {
        var colon = body.FindIndex(1, i => Text.Tokens[i].Colon && !Text.Tokens[i].InParens);
        var head = colon > 0 ? body.Take(colon).ToList() : body;
        var verb = head.FindIndex(1, i => W(i) is "را" || Asking.Contains(W(i)) && W(i) is not ("ثبت" or "درج") || Lexicon.Finite.Contains(W(i)));
        var words = head.Take(verb < 0 ? head.Count : verb).Where(i => !who.Any(w => i >= w.From && i <= w.To)).ToList();
        while (words.Count > 0 && (Text.Starts(words[0], Lexicon.Leads) > 0 || W(words[0]) is "فیلد" or "فیلدهای" or "فیلدها" or "ستون" or "ستونهای" or "لطفا" or "یک" or "هم" or "نیز" or "باید" or "حتما" || words.Count > 1 && W(words[0]) is "های" or "ها" && W(words[0] - 1) is "فیلد" or "ستون")) words.RemoveAt(0);
        // «در مرحلهٔ تحویل، نام تحویل‌گیرنده»، «به فرم، شماره شبا»، «کنار نام مترجم، شماره همراه …»: past where it goes
        if (words.Count > 0 && W(words[0]) is "در" or "به" or "هنگام" or "موقع" or "زمان" or "برای" or "کنار" or "زیر" or "علاوه" or "بعد" or "پس" && words.FindIndex(1, i => Text.Tokens[i].Comma) is > 0 and var past) words = words.Skip(past).ToList();
        else if (words.Count > 2 && W(words[0]) is "در" or "به" && W(words[1]) == "فرم") words = words.Skip(2).ToList();
        // «… را به فرم اضافه کن»
        if (words.FindIndex(1 > words.Count ? 0 : 1, i => W(i) is "به" or "در" && W(i + 1) is "فرم" or "درخواست") is > 0 and var tail) words = words.Take(tail).ToList();
        while (words.Count > 1 && W(words[^1]) is "هم" or "نیز" or "ثبت" or "درج" or "باید") words.RemoveAt(words.Count - 1);
        if (words.Count == 0) return [];
        var labels = LabelReader.List(Text, words);
        if (labels.Count == 1 && colon > 0 && LabelReader.Line(Text, [.. words, .. body.Skip(colon)]) is [var one]) labels = [one];
        return labels;
    }

    // ================================================================== only when

    /// <summary>«نامهٔ فک رهن فقط وقتی لازم است که وثیقه ملک باشد»، «تأیید مدیر مالی فقط برای مبالغ بالای … باشد»، «برای سفته و سپرده از این مرحله بگذرید».</summary>
    private bool Only(Clause c, List<string> words, Action<string, Passage?, string?> did)
    {
        // «ولی فقط مصاحبه‌ها، نه چیز دیگر»: of the step just spoken of
        if (!c.HasVerb && c.Under is null && _spoken is { } just && (just.Person || just.Act == Act.Notify) && Changes.LastOrDefault()?.Part == c.Part && c.At.SkipWhile(i => Text.Starts(i, Lexicon.Leads) > 0).Select(W).FirstOrDefault() is "فقط" or "تنها")
        {
            just.Clauses.Add(c);
            did(SaidChange.When, just, null);
            return true;
        }
        // «… از این مرحله بگذرید»، «برای مبالغ کمتر از … تأیید مدیر مالی لازم نیست»
        var skips = words.Any(w => w is "بگذرید" or "بگذرد" or "بگذریم" or "بگذر" or "گذشته") && words.Contains("از") || (words.Any(w => w is "رد" or "صرف" or "عبور") && words.Contains("از"))
            || (words.Any(w => w is "لازم" or "نیازی" or "نیاز" or "ضروری") && words.Any(Lexicon.Negative.Contains)) || (words.Contains("انجام") && words.Any(w => Lexicon.Negative.Contains(w) || w == "نمی"));
        var who = Whom(c);
        if (skips && (c.Under is not null || c.Inline || words[0] is "برای" or "در" or "فقط"))
        {
            var rest = c.Under is not null ? c.At : [.. c.At.SkipWhile(i => (W(i) is not ("از" or "نیازی" or "نیاز" or "مرحله" or "تایید" or "بررسی") || W(i) == "از" && W(i - 1) is "کمتر" or "بیشتر" or "بیش" or "بالاتر" or "پایینتر" or "تر") && !who.Any(w => w.From == i))];
            var target = About(rest, who).Count == 0 && who.Count == 0 ? _spoken : Meant(rest, who, p => p.Person || p.Act == Act.Notify);
            if (target is null) return false;
            // the same thing said the other way («فقط وقتی … ملک باشد؛ برای سفته و سپرده بگذرید»)
            if (target.When is { } already && already.Part == c.Part) { did(SaidChange.Nothing, target, null); return true; }
            var exempt = New(Act.Exempt, c.Under is not null ? c : c.With([.. c.At.TakeWhile(i => !rest.Contains(i))]));
            exempt.Of = target;
            Passages.Insert(Passages.IndexOf(target) + 1, exempt);
            did(SaidChange.When, target, null);
            return true;
        }
        if (_who.Asides(c).Count > 0 || Back(c.At) is not null) return false;
        var on = c.Under is { } when && !Refused(when) && !Late(when) ? when : null;
        if (on is null && !(c.Inline && words.Any(w => w is "فقط" or "تنها")) && !(words.Any(w => w is "فقط" or "تنها") && words.Contains("برای"))) return false;
        if (words.Any(w => w is "هم" or "نیز") && !words.Any(w => w is "فقط" or "تنها")) return false;
        var part = c.At.TakeWhile(i => W(i) is not ("فقط" or "تنها" or "برای")).ToList();
        if (part.Count == 0) part = c.At;
        var named = Whom(c.With(part));
        if (About(part, named).Count == 0 && named.Count == 0) return false;
        if (Meant(part, named, p => p.Person || p.Act == Act.Notify, 0.6) is not { } step || (named.Count > 0 && step.Who.Count > 0 && !step.Who.Any(w => named.Any(x => SameWho(x.Actor, w.Actor))))) return false;
        if (on is not null) step.When = on;
        else { step.Clauses.Add(c); step.Inline = c.Inline; }
        step.Otherwise = false;
        did(SaidChange.When, step, null);
        return true;
    }

    // ================================================================== adding, moving

    /// <summary>Anything else is read as the description is: what it says happens is new, or more about a step already there; it goes
    /// where it says, else where what it replaces was, else at the end.</summary>
    private void Add(Clause c, List<Clause> sentence, Action<string, Passage?, string?> did)
    {
        var n = Passages.Count;
        var body = c.At.ToList();
        var instead = false;
        for (var j = 0; j < body.Count; j++)
            if (Instead(body[j]) is > 0 and var length) { body.RemoveRange(j, Math.Min(length, body.Count - j)); instead = true; j--; }
        if (body.Count == 0) return;
        // «نیازی نیست کارمند …»، «مدیر … نباید …»، «… بتواند پس بگیرد»: what need not or may be done is no new work
        if (c.Under is null && !instead && Permits(Words(c.At), c)) { did(SaidChange.Unread, null, null); return; }
        var said = c.With(body);
        // «تأیید مدیر مالی را هم اضافه کن»، «یک مرحله بررسی حقوقی قبل از تأیید رئیس شعبه اضافه کن»: the step is named by its object
        var adds = body.FindIndex(i => W(i) is "اضافه" or "افزوده" or "بگذار" or "بگذارید" or "قرار" && W(i - 1) != "جریان");
        if (adds > 0) said = Titled(said, adds);
        foreach (var part in Parts(said)) Read(part, n, false);
        var made = Passages.Skip(n).ToList();
        if (made.Count == 0)
        {
            // it went on about the passage just made («… و نظر حقوقی را ثبت کند»), or placed it
            if (_spoken is { } last && last.Clauses.Any(x => x.Index == c.Index)) did(SaidChange.Added, last, null);
            return;
        }
        foreach (var p in made) Passages.Remove(p);
        // «اگر او رد کرد …»: about whoever was just spoken of; without a name, about every approval
        foreach (var p in made.Where(p => p.Act is Act.Reject))
        {
            var named = (p.When is { } w ? Whom(w) : []).Where(a => a.Actor.Kind != ActorKinds.SameAs).ToList();
            var he = p.When?.At.Any(i => W(i) is "او" or "وی" or "ایشان") ?? false;
            p.Of = named.Count > 0 ? Passages.LastOrDefault(q => q.Act == Act.Approve && q.Who.Any(x => named.Any(y => SameWho(y.Actor, x.Actor)))) ?? Passages.LastOrDefault(q => q.Person && q.Who.Any(x => named.Any(y => SameWho(y.Actor, x.Actor))))
                : he || (_spoken is { Person: true } && Changes.LastOrDefault()?.Part == c.Part) ? _spoken : null;
            if (p.Of is null && p.When is { } on && Meant(on.At, named, q => q.Act == Act.Approve, 0.75) is { } about) p.Of = about;
            p.Everywhere = p.Of is null;
            // back to someone who does an earlier step right before it, not to whoever started
            var to = Passages.LastOrDefault(q => q.Act == Act.Approve);
            // (what the description said of others before this step was there stays theirs)
            if (p.Of is { } same) Passages.RemoveAll(q => q.Act == Act.Reject && (same.Clauses.Count == 0 || q.Clauses.Count == 0 || q.Clauses[0].Part >= same.Clauses[0].Part) && (q.Of == same || q.Of is null && !q.Everywhere && Passages.IndexOf(q) > Passages.IndexOf(same) && !Passages.Skip(Passages.IndexOf(same) + 1).Take(Passages.IndexOf(q) - Passages.IndexOf(same) - 1).Any(x => x.Person)));
            Passages.Insert(p.Of is { } of ? Passages.IndexOf(of) + 1 : to is null ? Passages.Count : Passages.IndexOf(to) + 1, p);
            did(SaidChange.Reject, p.Of, p.Back);
        }
        foreach (var p in made.Where(p => p.Act is Act.Escalate))
        {
            var theirs1 = p.When is { } on1 ? Whom(on1).Where(a => p.Toward is null || !SameWho(a.Actor, p.Toward)).ToList() : [];
            var target = Passages.LastOrDefault(q => q.Person && theirs1.Count > 0 && q.Who.Any(w => theirs1.Any(a => SameWho(a.Actor, w.Actor))))
                ?? Passages.LastOrDefault(q => q.Person && q.Due is not null && (p.When is null || About(p.When.At).Any(w => Has(q).Any(x => Same(x, w))))) ?? (_spoken is { Person: true } ? _spoken : null);
            // «اگر دیر شد به رئیس شعبه خبر بده»: whichever of them is late
            if (target is null && Passages.Where(q => q.Person && (q.Due is not null || EachDue is not null && !q.NoDue)).ToList() is { Count: > 1 } timed0)
            {
                foreach (var q in timed0.Skip(1)) Passages.Insert(Passages.IndexOf(q) + 1, Copy(p));
                target = timed0[0];
            }
            target ??= Passages.LastOrDefault(q => q.Person && q.Due is not null);
            Passages.Insert(target is null ? Passages.Count : Passages.IndexOf(target) + 1, p);
            did(SaidChange.When, target, null);
        }
        var fresh = made.Where(p => p.Act is not (Act.Reject or Act.Escalate)).ToList();
        foreach (var p in fresh.ToList())
        {
            foreach (var d in Text.Durations.Where(d => d.Kind == SaidDuration.Deadline && d.Scope == SaidDuration.Step && c.At.Contains(d.From))) if (p.Person) p.Due ??= d.Iso;
            // nobody and nothing: no step
            if (p.Person && p.Who.Count == 0 && !Real(p) && p.Title is null) { fresh.Remove(p); continue; }
            if (Known(p, c) is not { } same) continue;
            More(same, p);
            fresh.Remove(p);
            // «مبلغ‌های بالای ۵۰ میلیون را رئیس شعبه تأیید کند و بقیه را مدیر مستقیم»: what they did for all is theirs for the rest
            if (p is { Otherwise: true, When: null } && _spoken is { } other0 && other0 != same && other0.Clauses.Count > 0 && other0.Clauses[0].Part == c.Part && Passages.Contains(other0) && (other0.When is not null || other0.Inline))
            {
                (same.Otherwise, same.When, same.Inline) = (true, null, false);
                Passages.Remove(same);
                Passages.Insert(Passages.IndexOf(other0) + 1, same);
            }
            did(p.Asides.Count > 0 ? SaidChange.Moved : SaidChange.Added, same, null);
        }
        if (fresh.Count == 0) return;
        // «پیامک لازم نیست، ایمیل بفرستید»: the same notice another way
        if (fresh is [{ Act: Act.Notify, Toward: null } other] && _gone is { Like: { Act: Act.Notify } same0 } taken0)
        {
            same0.Channel = other.Channel ?? same0.Channel;
            _gonePassages.Remove(same0);
            foreach (var x in same0.Clauses) _left.Remove(x.Index);
            Passages.Insert(Math.Min(taken0.At, Passages.Count), same0);
            Changes.RemoveAll(x => x.Part == c.Part && x.Kind == SaidChange.Removed);
            did(SaidChange.Notice, same0, same0.Channel);
            return;
        }
        // «هر وقت پرونده به اداره حقوقی رسید، …»، «وقتی اداره مالی پرداخت کرد، …»: by their step, as conditional as it is
        if (sentence.FirstOrDefault(x => x.IsTime && x.Index < c.Index) is { } moment && fresh.All(p => p.Asides.Count == 0) && Whom(moment).ToList() is { Count: > 0 } theirs
            && Meant([.. moment.At.Where(i => !(W(i) is "پرونده" or "درخواست" or "کار" or "نوبت" or "رسید" or "رسیده"))], theirs, p => p.Person, 0.5) is { } step)
        {
            var reaches = moment.At.Any(i => W(i) is "رسید" or "رسیده" or "رفت" or "امد" or "ارجاع" or "فرستاده") && theirs[0].Part == SaidActor.Toward;
            foreach (var p in fresh) { p.When ??= step.When; p.Otherwise |= step.Otherwise; }
            Passages.InsertRange(reaches ? Passages.IndexOf(step) : After(step), fresh);
            did(SaidChange.Added, fresh[^1], null);
            return;
        }
        // right after what this sentence just added; where what went was; else before the last notices, for all are told at the end
        var at = _spoken is { } prior && prior.Clauses.Count > 0 && prior.Clauses[0].Part == c.Part && (prior.Clauses[0].Sentence == c.Sentence || fresh[0].Asides.Count == 0) && Passages.Contains(prior) ? After(prior)
            : (instead || fresh[0].Act == Act.Notify && _gone is { Like.Act: Act.Notify }) && _gone is { } g ? Math.Min(g.At, Passages.Count) : fresh[0] is { Act: Act.Approve } && Passages.FindLastIndex(p => p.Act == Act.Approve) is >= 0 and var approved ? After(Passages[approved]) : fresh[0].Person ? BeforeNotices() : Passages.Count;
        if (instead && _gone is { } gone) foreach (var p in fresh) { p.When ??= gone.Like.When; p.Otherwise |= gone.Like.Otherwise; }
        Passages.InsertRange(at, fresh);
        if (fresh.Any(p => p.Asides.Count > 0)) Order([.. fresh.Where(p => p.Asides.Count > 0)]);
        // (a wait said with it comes right before it)
        did(SaidChange.Added, fresh.LastOrDefault(p => p.Act != Act.Wait) ?? fresh[^1], null);

        int After(Passage p)
        {
            var i = Passages.IndexOf(p) + 1;
            while (i < Passages.Count && Passages[i].Act is Act.Reject or Act.Escalate or Act.Exempt) i++;
            return i;
        }
        int BeforeNotices()
        {
            var i = Passages.Count;
            while (i > 0 && Passages[i - 1].Act is Act.Notify or Act.End) i--;
            return i;
        }
    }

    /// <summary>It says what somebody need not do, must not do or may do: a rule, no work of the process.</summary>
    private static bool Permits(List<string> words, Clause c) => !c.IsCondition && (words.Any(w => w is "نباید" or "بتواند" or "بتوانند" or "بتونه" or "بتونن" or "مجاز" or "اجازه")
        || words.Any(w => w is "لازم" or "نیازی" or "نیاز" or "ضروری" or "احتیاجی" or "حق" or "ضرورتی") && words.Any(w => Lexicon.Negative.Contains(w) || w == "نمی"));

    /// <summary>A clause read already as what the one before it asks for.</summary>
    private int _asked = -1;

    /// <summary>«به‌جایش»، «عوضش»: how many words say «in its place».</summary>
    private int Instead(int i)
    {
        if (Text.Starts(i, InsteadOfIt) is > 0 and var n) return n;
        if (W(i) is "عوض" or "جای" or "جا" && Text.Tokens[i].Owned) return 1;
        return W(i) is "به" or "در" && W(i + 1) is "عوض" or "جای" or "جا" && i + 1 < Text.Tokens.Count && Text.Tokens[i + 1].Owned ? 2 : 0;
    }

    /// <summary>«یک مرحله … اضافه کن»: only the words that name the step, as a title.</summary>
    private Clause Titled(Clause c, int adds)
    {
        var words = c.At.Take(adds).Where(i => W(i) is not ("را" or "هم" or "نیز" or "یک" or "مرحله" or "گام" or "لطفا" or "مرحله‌ای")).ToList();
        return words.Count == 0 ? c : new Clause { Index = c.Index, Sentence = c.Sentence, Part = c.Part, At = words, Under = c.Under, Otherwise = c.Otherwise, Loose = c.Loose, Inline = c.Inline, Together = c.Together };
    }

    /// <summary>The step an instruction speaks of again: the same someone doing the same («رئیس شعبه قبل از مالی تأیید کند»).</summary>
    private Passage? Known(Passage p, Clause c)
    {
        if (!p.Person || p.Who.Count == 0) return null;
        var words = Words(c.At);
        if (words.Any(w => w is "هم" or "نیز" or "دوباره" or "مجددا" or "اضافه")) return null;
        var telling = About(p.Clauses.Where(x => x.Part == c.Part).SelectMany(x => x.At), p.Who);
        return Passages.LastOrDefault(q => q.Person && q.Act == p.Act && (q.Clauses.Count == 0 || q.Clauses[0].Part < c.Part) && q.Who.Any(w => p.Who.Any(x => SameWho(x.Actor, w.Actor))) && (telling.Count == 0 || Score(q, telling) >= 0.45));
    }

    /// <summary>More about a step: what the instruction says of it stands.</summary>
    private void More(Passage step, Passage said)
    {
        foreach (var l in said.Labels) if (!step.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))) step.Labels.Add(l);
        step.Due = said.Due ?? step.Due;
        if (said.When is not null) step.When = said.When;
        if (said.Inline) { step.Inline = true; step.Clauses.AddRange(said.Clauses.Where(c => c.Inline)); }
        if (said.Asides.Count == 0) return;
        step.Asides.Clear();
        step.Asides.AddRange(said.Asides);
        Order([step]);
    }

    /// <summary>«اسم فرایند را بگذار …».</summary>
    private string? Naming(Clause c)
    {
        var k = c.At.FindIndex(i => W(i) is "نام" or "اسم" or "عنوان");
        if (k is < 0 or > 2 || k + 2 >= c.At.Count || W(c.At[k + 1]) is not ("فرایند" or "روال" or "فرآیند" or "کار" or "این")) return null;
        var quoted = c.At.Where(i => Text.Tokens[i].Quoted).ToList();
        if (quoted.Count > 0) return Text.Raw(quoted);
        var rest = c.At.Skip(k + 2).Where(i => W(i) is not ("فرایند" or "روال" or "را" or "به" or "بگذار" or "بگذارید" or "کن" or "کنید" or "تغییر" or "بده" or "بدهید" or "باشد" or "باشه" or "بشود" or "شود")).ToList();
        return rest.Count is >= 1 and <= 10 ? Text.Raw(rest) : null;
    }
}
