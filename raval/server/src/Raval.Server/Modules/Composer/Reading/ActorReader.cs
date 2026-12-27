using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Who a clause names, by the names of the directory the person may see (roles, groups, units, skills — never people) and
/// the words for managers, applicants and «the same person»: each with the part it plays, read from the word before it
/// («به …» it goes to, «توسط …» does it). A performer the organisation has no name for is given as written, for the
/// directory to ask about.
/// </summary>
internal sealed class ActorReader
{
    private readonly ProcessText _text;
    private readonly List<string[]> _aliases = [];
    private readonly List<(string Kind, string Name, string[] Words)> _names;

    public ActorReader(ProcessText text, IEnumerable<(string Kind, string Name)> names)
    {
        _text = text;
        _names = [];
        foreach (var (kind, name) in names)
        {
            if (kind is not ("role" or "group" or "unit" or "skill" or "person")) continue;
            var words = ComposerText.Words(name);
            if (words.Length == 0) continue;
            _names.Add((kind, name, words));
            // «گروه کارشناسان حقوقی» is also called «کارشناسان حقوقی»
            if (kind == "group" && words.Length > 1 && words[0] is "گروه" or "تیم") _names.Add((kind, name, words[1..]));
            // «منابع انسانی»، «واحد مالی»، «امور مالی» for «اداره منابع انسانی»، «اداره مالی»
            if (kind == "unit" && words.Length > 1 && UnitWords.Contains(words[0]))
            {
                if (words.Length > 2) _names.Add((kind, name, words[1..]));
                foreach (var other in UnitWords) if (other != words[0]) _names.Add((kind, name, [other, .. words[1..]]));
            }
        }
        // «احمد احمدی … دوباره می‌رود پیش احمدی»: by the surname alone, once named in full, when nobody else of the text has it
        var said = _names.Where(n => n.Kind == "person" && n.Words.Length > 1 && Enumerable.Range(0, Math.Max(0, text.Tokens.Count - n.Words.Length + 1)).Any(i => n.Words.Select((w, k) => ProcessText.SameWord(text.Word(i + k), w)).All(same => same))).ToList();
        foreach (var n in said)
            if (n.Words[1..] is var last && last.All(w => w.Length > 2) && said.Count(x => x.Words[1..].SequenceEqual(last)) == 1 && !Lexicon.Data.Contains(last[0]) && !Lexicon.Work.Contains(last[0])) { _names.Add((n.Kind, n.Name, last)); _since[last] = Enumerable.Range(0, text.Tokens.Count - n.Words.Length + 1).First(i => n.Words.Select((w, k) => ProcessText.SameWord(text.Word(i + k), w)).All(same => same)); }
        _names = [.. _names.OrderByDescending(n => n.Words.Length).ThenBy(n => n.Kind == "role" ? 0 : n.Kind == "group" ? 1 : 2)];
    }

    /// <summary>Surnames that stand for somebody of the text, and where the whole name is first said: only after it.</summary>
    private readonly Dictionary<string[], int> _since = new(ReferenceEqualityComparer.Instance);

    /// <summary>The organisation has this name.</summary>
    public bool Holds(string? name) => name is not null && _names.Any(n => ComposerText.Norm(n.Name) == ComposerText.Norm(name));

    /// <summary>What an organisation calls its units, said one for another.</summary>
    private static readonly HashSet<string> UnitWords = Lexicon.Set("اداره واحد بخش دایره مدیریت امور معاونت دفتر");

    /// <summary>Words for the people of a group or a unit («یکی از کارکنان اداره …»).</summary>
    private static readonly HashSet<string> People = Lexicon.Set("اعضای اعضا عضو عضوی کارکنان همکاران پرسنل افراد نفرات کارشناسان مسوولان مسوولین بچه بچه‌ها");

    /// <summary>Nobody was named yet: «هر کسی کلید لازم دارد …» is whoever starts.</summary>
    public bool Opening { get; set; } = true;

    /// <summary>The words read only name people («مسئول: مالی»).</summary>
    private bool _labelled;
    /// <summary>A short name is being looked for in what was said before it.</summary>
    private bool _shortened;

    private Token T(int i) => _text.Tokens[i];
    private string W(int i) => _text.Word(i);

    // ================================================================== where a clause places itself

    /// <summary>
    /// The phrases of a clause that only place it against something else: «قبل از تأیید رئیس شعبه»، «پس از صدور حکم»، «به شرط تأیید
    /// مدیر مالی»، «سی روز پس از …». Whoever such a phrase names does not do what the clause says.
    /// </summary>
    public List<Aside> Asides(Clause c)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        var found = new List<Aside>();
        for (var k = 0; k < at.Count; k++)
        {
            if (T(at[k]).InParens || T(at[k]).Quoted) continue;
            // «بین شمارش موجودی و تأیید رئیس شعبه، کارشناس حقوقی هم …»: after the one, before the other
            if (Word(k) is "بین" or "میان" && (k == 0 || OnlyLeads(c, 0, k - 1)) && Between(c, k) is { } both)
            {
                found.AddRange(both.Asides);
                k = both.Next - 1;
                continue;
            }
            // «تأیید که شد هم‌زمان منابع انسانی …»، «پرداخت که انجام شد …»: after that
            if ((Lexicon.Approve.Contains(Word(k)) || Lexicon.Work.Contains(Word(k)) || Lexicon.Review.Contains(Word(k))) && (k == 0 || OnlyLeads(c, 0, k - 1)) && Enumerable.Range(k + 1, 2).FirstOrDefault(j => Word(j) == "که", -1) is > 0 and var that
                && Enumerable.Range(that + 1, 2).FirstOrDefault(j => Word(j) is "شد" or "شدند" or "گرفت" or "رسید", -1) is > 0 and var past && past + 2 < at.Count && !Lexicon.Finite.Contains(Word(past + 1)))
            {
                found.Add(new Aside(false, at[k], at[past], [.. at.Skip(k).Take(that - k)], null, false, null));
                k = past;
                continue;
            }
            var before = _text.Starts(at[k], Lexicon.BeforeThat);
            var after = before > 0 ? 0 : _text.Starts(at[k], Lexicon.AfterThat);
            var given = _text.Starts(at[k], Lexicon.Given);
            if (given > 0 && !(k + given < at.Count && (Lexicon.Approve.Contains(Word(k + given)) || Word(k + given) is "امضا" or "امضای" && Read(c, k + given + 1) is not null) && !(Word(k) == "با" && k > 0 && Lexicon.Data.Contains(Word(k - 1))))) given = 0;
            var n = Math.Max(before, Math.Max(after, given));
            // («خدمات پس از فروش»: what it is called)
            if (n == 0 || after > 0 && k > 0 && Word(k - 1) == "خدمات" && Word(k + after) == "فروش") continue;
            var start = k + n;
            var from = k;
            // «سی روز پس از …»، «۳ روز بعد از …»
            string? pause = null;
            if (_text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Wait && k > 0 && d.To == at[k - 1]) is { } length && at.IndexOf(length.From) is >= 0 and var first) { from = first; pause = length.Iso; }
            // «پس از ۱۰ روز»، «پس از گذشت سه روز»
            var gone = Word(start) is "گذشت" or "سپری" or "انقضای" ? 1 : 0;
            if (pause is null && start + gone < at.Count && _text.Durations.FirstOrDefault(d => d.From == at[start + gone]) is { Kind: SaidDuration.Wait } span)
            {
                var last = at.IndexOf(span.To);
                found.Add(new Aside(false, at[from], at[last], [], null, false, span.Iso));
                k = last;
                continue;
            }
            // «پس از آن» goes on; «پیش از آن» does not
            var e = start;
            SaidActor? who = null;
            var events = new List<int>();
            if (Word(e) is "اینکه" or "انکه" || (Word(e) is "این" or "ان" && Word(e + 1) == "که"))
            {
                e += Word(e) is "این" or "ان" ? 2 : 1;
                while (e < at.Count && !(Lexicon.Finite.Contains(Word(e)) || Lexicon.JoinedVerb(Word(e)))) { events.Add(at[e]); e++; }
                while (e < at.Count && (Lexicon.Finite.Contains(Word(e)) || Lexicon.JoinedVerb(Word(e)))) e++;
            }
            else
            {
                var comma = Enumerable.Range(start + 1, Math.Max(0, Math.Min(at.Count, start + 14) - start - 1)).FirstOrDefault(j => T(at[j]).Comma && !T(at[j]).InParens, -1);
                if (comma > 0 && Enumerable.Range(start, comma - start).Any(j => Word(j) == "را" || Lexicon.Continuous.Contains(Word(j)))) comma = -1;
                // «پس از آن قرارداد …»، «پیش از این مرحله»
                // («پس از این دو تأیید» speaks of them; «پس از آن دو کار هم‌زمان انجام می‌شود» of two to come)
                if (Word(e) is "ان" or "این" or "انها" or "اینها" or "او" or "وی" && !(e + 1 < at.Count && Word(e + 1) is "دو" or "سه" && !(Word(e + 2) is "کار" or "اقدام" or "مرحله" && Word(e + 3) is "هم" or "همزمان" or "باهم" or "با" or "به" or "انجام" or "باید" or "جلو" or "پیش")))
                {
                    events.Add(at[e]);
                    e++;
                    if (Word(e) is "مرحله" or "کار" or "اقدام") { events.Add(at[e]); e++; }
                    else if (Lexicon.Work.Contains(Word(e)) && (T(at[e]).Before.Length == 0) && (e + 1 >= at.Count || T(at[e + 1]).Comma)) { events[^1] = at[e]; e++; }
                    // «پس از این ده روز»: the wait just said
                    // («پس از آن ۳۰ روز صبر می‌کنیم»: a new one)
                    else if (_text.Durations.FirstOrDefault(d => e < at.Count && d.From == at[e]) is { } waited && at.IndexOf(waited.To) is >= 0 and var over && !(over + 1 < at.Count && Lexicon.Waiting.Contains(Word(over + 1))))
                    {
                        found.Add(new Aside(false, at[from], at[over], [], null, false, null));
                        k = over;
                        continue;
                    }
                }
                else while (e < at.Count && e < start + 13)
                {
                    if (e == comma) break;
                    var w = Word(e);
                    if (e > start && w == "و" && Math.Max(_text.Starts(at[e + 1 < at.Count ? e + 1 : e], Lexicon.BeforeThat), _text.Starts(at[e + 1 < at.Count ? e + 1 : e], Lexicon.AfterThat)) > 0) break;
                    if (Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w)) break;
                    // «بعد از حل مشکل | گزارش علت خرابی نوشته می‌شود»: what is written then
                    if (comma < 0 && (e > start + 1 || e == start + 1 && !Lexicon.Work.Contains(Word(start)) && !Lexicon.WorkToo.Contains(Word(start)) && !Lexicon.Approve.Contains(Word(start)) && !Lexicon.Review.Contains(Word(start)) && !Lexicon.Enter.Contains(Word(start)) && Word(start) is not ("دریافت" or "وصول" or "اخذ" or "ان" or "این")) && (w is "گزارش" or "نتیجه" or "شماره" or "تاریخ" or "صورتجلسه" or "فایل" or "رسید" || w == "صورت" && Word(e + 1) is "جلسه" or "وضعیت") && W(at[^1]) is "شود" or "گردد" or "میشود" or "میگردد" or "بشود" or "بشه" or "میشه"
                        && Enumerable.Range(e + 1, at.Count - e - 1).Any(j => Word(j) is "نوشته" or "تهیه" or "تنظیم" || Lexicon.Enter.Contains(Word(j)))) break;
                    if (comma < 0 && e > start && (w is "باید" or "را" or "هم" or "نیز" or "لازم" or "الزامی" or "ضروری" or "به" or "که" || (w is "و" && who is not null) || _text.Durations.Any(d => d.From == at[e]))) break;
                    if (who is null && Read(c, e) is { } hit)
                    {
                        // «پس از مدیر مستقیم»، «پس از تأیید مدیر واحد»: theirs; «پس از پایان دوره کارمند …»: whoever does the clause
                        var theirs = e == start || (Lexicon.Approve.Contains(Word(e - 1)) || Lexicon.Decide.Contains(Word(e - 1)) || Lexicon.Review.Contains(Word(e - 1)) || Word(e - 1) is "نهایی" or "اولیه" or "کتبی" or "توسط" or "امضا" or "امضای" or "دستور" or "نظر");
                        if (!theirs && comma < 0) break;
                        // («بعد از پایان نظرسنجی کارشناس تحلیل، تعداد پاسخ‌ها و … را ثبت می‌کند»: nobody else does it)
                        if (!theirs && hit.Next == comma && c.HasVerb && events.Count > 1 && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "میشوند" or "گردد" or "میگردد" or "بشود" or "میشه" or "بشه") && !Enumerable.Range(comma, at.Count - comma).Any(j => Read(c, j) is not null)) break;
                        // («بعد از تصویب | مشتری کارمزد را پرداخت و فیش را بارگذاری می‌کند»: nobody else does the clause)
                        if (comma < 0 && e > start && after > 0 && hit.Actor.Kind == ActorKinds.Initiator && c.HasVerb && hit.Next < at.Count && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "میشوند" or "گردد" or "میگردد" or "بشود" or "میشه" or "بشه")
                            && Enumerable.Range(hit.Next, at.Count - hit.Next).FirstOrDefault(j => Word(j) is "را" or "رو" && !T(at[j]).InParens, -1) is > 0 and var works && !Enumerable.Range(hit.Next, works - hit.Next).Any(j => Read(c, j) is not null)) break;
                        who = new SaidActor(hit.Actor, at[e], at[hit.Next - 1], SaidActor.Aside);
                        e = hit.Next;
                        if (comma < 0) break;
                        continue;
                    }
                    events.Add(at[e]);
                    e++;
                }
            }
            // «حسابداری بعد از پرداخت | شماره سند را وارد می‌کند»: what stands before «را» is what the clause works on
            // («کارشناس بیمه یک ماه قبل از انقضا | نام ساختمان، شماره بیمه‌نامه و … را»: a list that begins there)
            if (who is null && events.Count > 1 && e == start + events.Count && e < at.Count && (Word(e) is "را" or "رو" && !T(at[e]).InParens || T(at[e]).Comma && k > 0 && !OnlyLeads(c, 0, k - 1) && Read(c, e) is null && !events.Any(i => W(i) is "در" or "به" or "از") && Enumerable.Range(e + 1, at.Count - e - 1).FirstOrDefault(j => Word(j) is "را" or "رو" && !T(at[j]).InParens, -1) is > 0 and var listed && Enumerable.Range(e + 1, listed - e - 1).Any(j => Word(j) == "و" || T(at[j]).Comma) && events.Skip(1).Any(i => Lexicon.Data.Contains(W(i)))) && WorkedOn(events) is > 0 and var own) { e = start + own; events.RemoveRange(own, events.Count - own); }
            // «متن مصاحبه را … بعد از انجام آن | بارگذاری می‌کند»: the noun half of the clause's verb is the verb's
            if (e == at.Count - (Lexicon.Continuous.Contains(Word(at.Count - 2)) ? 2 : 1) && events.Count > 1 && e > start + 1 && who is null && Lexicon.Work.Contains(Word(e - 1)) && events[^1] == at[e - 1] && e < at.Count && (Lexicon.Continuous.Contains(Word(e)) || Lexicon.Finite.Contains(Word(e)) || Lexicon.JoinedVerb(Word(e)))) { e--; events.RemoveAt(events.Count - 1); }
            if (e == start) continue;
            // «پس از آن،»، «بعد از این،» say nothing more than «سپس»
            if (before == 0 && given == 0 && who is null && events.Count == 1 && _text.Word(events[0]) is "ان" or "این" or "انها" or "اینها") { k = e - 1; continue; }
            found.Add(new Aside(before > 0, at[from], at[e - 1], events, who, given > 0, pause));
            k = e - 1;
        }
        return found;
    }

    /// <summary>Of the words after «بعد از», up to «را»: where what happens ends and what is worked on begins («دریافت مدارک | شماره پرونده»).</summary>
    private int WorkedOn(List<int> words)
    {
        bool Compound(int j) => W(words[j - 1]) is "شماره" or "تاریخ" or "نوع" or "کد" or "مبلغ" or "نام" or "تصویر" or "فایل" or "متن" or "عنوان" or "فهرست" or "لیست" or "تعداد" or "محل" or "علت" or "شرح";
        var data = Enumerable.Range(1, words.Count - 1).Where(j => Lexicon.Data.Contains(W(words[j])) && !Compound(j)).ToList();
        // («دریافت مدارک»، «ثبت نتیجه»: information may be what it was done to)
        if (data.Count > 1 && data[0] == 1 && W(words[0]) is "دریافت" or "ثبت" or "تکمیل" or "بارگذاری" or "وصول" or "ارسال" or "تهیه" or "صدور" or "تنظیم" or "بررسی" or "کنترل" or "تایید" or "اخذ" or "ورود" or "اعلام" or "محاسبه" or "تعیین" or "استعلام") return data[1];
        if (data.Count > 0) return data[0];
        // («بعد از دوره | گواهی پایان دوره را …» — but «بعد از دریافت گواهی | …»)
        var does = Lexicon.Work.Contains(W(words[0])) || Lexicon.WorkToo.Contains(W(words[0])) || Lexicon.Approve.Contains(W(words[0])) || Lexicon.Review.Contains(W(words[0])) || Lexicon.Enter.Contains(W(words[0])) || W(words[0]) is "دریافت" or "وصول" or "تهیه" or "صدور" or "اخذ";
        if (Enumerable.Range(1, words.Count - 1).FirstOrDefault(j => Lexicon.Paper(W(words[j]), j + 1 < words.Count ? W(words[j + 1]) : "") && !(does && j == 1), -1) is > 0 and var paper) return paper;
        var thing = Enumerable.Range(2, Math.Max(0, words.Count - 2)).FirstOrDefault(j => Lexicon.Goods.Contains(W(words[j])) || Lexicon.Things.Contains(W(words[j])), -1);
        return thing > 0 ? thing : Lexicon.Work.Contains(W(words[0])) || Lexicon.Approve.Contains(W(words[0])) || Lexicon.Review.Contains(W(words[0])) ? words.Count - 1 : 0;
    }

    /// <summary>«بین … و …،»: both named by what happens in them.</summary>
    private (List<Aside> Asides, int Next)? Between(Clause c, int k)
    {
        var at = c.At;
        var comma = Enumerable.Range(k + 2, Math.Max(0, Math.Min(at.Count, k + 16) - k - 2)).FirstOrDefault(j => T(at[j]).Comma, -1);
        if (comma < 0) return null;
        // («بین ویرایش و انتشار، …»: a few words that name nobody are what happens too)
        bool Event(List<int> part) => part.Count <= 3 && part.All(i => W(i).Length > 1 && !T(i).Number && !Lexicon.Units.Contains(W(i)) && !Lexicon.Jobs.Contains(W(i)) && !People.Contains(W(i)) && Read(c, at.IndexOf(i)) is null) || part.Any(i => Lexicon.Work.Contains(W(i)) || Lexicon.Review.Contains(W(i)) || Lexicon.Approve.Contains(W(i)) || Lexicon.WorkToo.Contains(W(i)));
        // («اداره پشتیبانی و تدارکات» has an «و» of its own)
        foreach (var and in Enumerable.Range(k + 2, comma - k - 2).Where(j => W(at[j]) == "و"))
        {
            var first = at.Skip(k + 1).Take(and - k - 1).ToList();
            var second = at.Skip(and + 1).Take(comma - and - 1).ToList();
            if (second.Count == 0 || !Event(first) || !Event(second)) continue;
            return ([Of(first, false), Of(second, true)], comma);
        }
        return null;

        Aside Of(List<int> part, bool before)
        {
            var from = at.IndexOf(part[0]);
            SaidActor? who = null;
            for (var j = from; j < from + part.Count && who is null; j++)
                if (Read(c, j) is { } hit && hit.Next <= from + part.Count) who = new SaidActor(hit.Actor, at[j], at[hit.Next - 1], SaidActor.Aside);
            return new Aside(before, before ? part[0] : at[k], part[^1], [.. part.Where(i => who is null || i < who.From || i > who.To)], who, false, null);
        }
    }

    // ================================================================== a clause's people

    /// <summary>Everyone a clause names, in order. <paramref name="labelled"/>: the value of «مسئول: …», which only names people.</summary>
    public List<SaidActor> All(Clause c, bool labelled = false)
    {
        _labelled = labelled;
        var found = new List<SaidActor>();
        var pick = PickOf(c);
        for (var k = 0; k < c.At.Count; k++)
        {
            if (Read(c, k) is not { } hit) continue;
            // («اعضای خانواده (نام، نسبت، تاریخ تولد) را ثبت می‌کند»: a table)
            if (hit.Next < c.At.Count && T(c.At[hit.Next]).Opens && LabelReader.Tabled(_text, c.At, k, hit.Next)) { k = hit.Next - 1; continue; }
            // «پیمانکار را انتخاب می‌کند»، «شعبه را از فهرست …»: what is worked on
            // («کارمند خودش را در شعبه جدید معرفی می‌کند»: they do, to themselves)
            var self = hit.Next < c.At.Count && hit.Next - k >= 2 && W(c.At[hit.Next]) is "را" or "رو" && W(c.At[hit.Next - 1]) is "خود" or "خودش" or "خودشان";
            if (hit.Next < c.At.Count && W(c.At[hit.Next]) == "را" && !T(c.At[hit.Next]).Comma && !self && hit.Actor.Kind is not (ActorKinds.SameAs or ActorKinds.Skill)) { k = hit.Next - 1; continue; }
            // («صدور کارت نقدی را متصدی انجام می‌دهد», where there is a unit «صدور کارت»: what is done, and not who does it)
            if (hit.Next < c.At.Count && (Lexicon.Work.Contains(W(c.At[k])) || Lexicon.WorkToo.Contains(W(c.At[k])) || W(c.At[k]) is "صدور" or "وصول") && c.At.FindIndex(hit.Next, i => W(i) is "را" or "رو") is > 0 and var done && done - hit.Next <= 3 && done + 1 < c.At.Count
                && !Enumerable.Range(hit.Next, done - hit.Next).Any(j => T(c.At[j]).Comma || Lexicon.Finite.Contains(W(c.At[j])) || W(c.At[j]) is "و" or "یا" or "به" or "از" or "با" or "در" or "برای" or "که") && (W(c.At[done + 1]) == "انجام" || Read(c, done + 1) is not null)) { k = done - 1; continue; }
            // («… و فروشنده پیشنهادی را مشخص می‌کند»: whom they settle on)
            if (hit.Next == k + 1 && hit.Next + 1 < c.At.Count && W(c.At[hit.Next + 1]) is "را" or "رو" && Lexicon.Suppliers.Contains(W(c.At[k])) && W(c.At[hit.Next]) is "پیشنهادی" or "منتخب" or "برگزیده" or "نهایی" or "برنده" or "مناسب" or "اصلی" or "جدید" or "موردنظر" or "انتخابی") { k = hit.Next; continue; }
            // («… تاریخ، شیفت و همکار جایگزین را وارد می‌کند»: somebody written down)
            if (hit.Next == k + 1 && k > 1 && hit.Next + 1 < c.At.Count && W(c.At[hit.Next + 1]) is "را" or "رو" && W(c.At[k]) is "همکار" or "کارمند" or "شخص" or "فرد" or "نفر" && W(c.At[hit.Next]) is "جایگزین" or "جانشین" or "پیشنهادی" or "منتخب" or "موردنظر" or "انتخابی" or "دیگر" or "معرفیشده" && (W(c.At[k - 1]) == "و" || T(c.At[k]).Comma)) { k = hit.Next; continue; }
            // («مشتری‌های بزرگ را باید مدیر امور شعب هم ببیند»)
            if (hit.Actor.Kind == ActorKinds.Initiator && hit.Next < c.At.Count && W(c.At[hit.Next]) is "ها" or "های" or "هایی" && c.At.FindIndex(hit.Next, i => W(i) == "را") is > 0 and var ra && ra - hit.Next <= 4
                && !Enumerable.Range(hit.Next, ra - hit.Next).Any(j => Lexicon.Finite.Contains(W(c.At[j])) || W(c.At[j]) == "که" || T(c.At[j]).Comma)) { k = ra - 1; continue; }
            // («… و کارمند و تاریخ خروج را انتخاب می‌کند»: both are chosen)
            if (hit.Actor.Kind == ActorKinds.Initiator && hit.Next + 1 < c.At.Count && W(c.At[hit.Next]) == "و" && !T(c.At[hit.Next]).Comma && Lexicon.Data.Contains(W(c.At[hit.Next + 1])) && c.HasVerb && W(c.At[^1]) is "کند" or "میکند" or "بکند" or "نماید" or "کنه" or "میکنه" or "نویسد" or "مینویسد"
                && c.At.FindIndex(hit.Next, i => W(i) is "را" or "رو") > 0) { k = hit.Next - 1; continue; }
            hit.Actor.Pick ??= hit.Actor.Kind is ActorKinds.Group or ActorKinds.Unit or ActorKinds.Role ? pick : null;
            // («برای ترفیع کارکنان، مدیر مالی …»: whose it is, nobody who does anything)
            if (k > 1 && hit.Next < c.At.Count && T(c.At[hit.Next]).Comma && W(c.At[k]) is "کارکنان" or "همکاران" or "پرسنل" or "کارمندان" && W(c.At[k - 1]) is not ("به" or "برای" or "توسط" or "از" or "با" or "و") && !T(c.At[k]).Comma && found.Count == 0) { k = hit.Next - 1; continue; }
            // («نیاز به نیرو را اعلام می‌کند»: what is needed)
            if (hit.Guess && k > 1 && W(c.At[k - 1]) == "به" && W(c.At[k - 2]) is "نیاز" or "نیازمند" or "احتیاج" or "علاقه") { k = hit.Next - 1; continue; }
            // («حکم کارگزینی را هم می‌گذارد»، «گواهی حسابداری را پیوست می‌کند»: what the paper is called)
            if (k > 0 && hit.Next < c.At.Count && W(c.At[hit.Next]) is "را" or "رو" && !T(c.At[k]).Comma && hit.Actor.Kind is ActorKinds.Role or ActorKinds.Unit && Lexicon.Handed(W(c.At[k - 1]), "")) { k = hit.Next - 1; continue; }
            var part = PartOf(c, k, found);
            // («آن را چاپ و به شعبه ارسال می‌کند»: a place, not somebody)
            if (part == SaidActor.Toward && hit.Actor is { Kind: ActorKinds.Role or ActorKinds.Unit, Unit: null } && !_labelled && ComposerText.Norm(hit.Actor.Name ?? hit.Actor.Text) is "شعبه" or "واحد" or "بخش" or "اداره" or "دفتر" or "باجه" or "محل") { k = hit.Next - 1; continue; }
            // a word for a job the organisation has no name for is someone only where someone is named
            // («تأیید با هیئت‌مدیره است»، «… و بیش از آن با معاون منابع انسانی»: whose it is)
            if (hit.Guess && part == SaidActor.With && !(hit.Next >= c.At.Count - 1 && W(c.At[^1]) is "است" or "هست" or "باشد" or "باشه" || labelled && c.At.Skip(hit.Next).All(i => W(i) is "و" or "یا") && hit.Actor.Name is { Length: > 0 } called && (ComposerText.Words(called).Length > 1 || Lexicon.Calling(ComposerText.Words(called)[0])))) { if (hit.Next > k + 1) k = hit.Next - 1; continue; }
            if (hit.Guess && part == SaidActor.Subject && c.HasVerb && W(c.At[^1]) is "شوند" or "میشوند" or "میشن" or "بشن" && !Lexicon.Jobs.Contains(W(c.At[k]))) continue;
            if (hit.Guess && part == SaidActor.Of && !labelled && !(k > 0 && Lexicon.Work.Contains(W(c.At[k - 1])))) continue;
            // («کمیته اعتباری شعبه تصویب می‌کند»: which committee it is, not two of them)
            if (hit.Next == k + 1 && W(c.At[k]) is "شعبه" or "ستاد" or "بانک" or "منطقه" && found.Count > 0 && k > 0 && found[^1] is { Actor.Kind: ActorKinds.Group or ActorKinds.Unit } its && its.To == c.At[k - 1] && !T(c.At[k]).Comma) { found[^1] = its with { To = c.At[k] }; continue; }
            // «مدیر منابع انسانی، خانم رضایی»: the title and the name of one person
            if (hit.Actor.Kind == ActorKinds.Person && found.Count > 0 && found[^1] is { Actor: { Kind: ActorKinds.Role, After: { } after } } titled && ComposerText.ContainsWords(after, hit.Actor.Name)
                && c.At.IndexOf(titled.To) >= k - 3 && !(T(c.At[k]).Comma && c.At.IndexOf(titled.From) is > 0 and var stands && W(c.At[stands - 1]) is "جای" or "عوض" or "بجای")) { found[^1] = titled with { To = c.At[hit.Next - 1] }; k = hit.Next - 1; continue; }
            // «علی محمدی، رئیس شعبه ونک، نسخه امضاشده را …»: the name, and what they are between two commas
            if (hit.Actor.Kind is ActorKinds.Role or ActorKinds.UnitManager && found.Count > 0 && found[^1] is { Actor.Kind: ActorKinds.Person } named0 && k > 0 && named0.To == c.At[k - 1] && T(c.At[k]).Comma && hit.Next < c.At.Count && T(c.At[hit.Next]).Comma
                && Read(c, hit.Next) is null && !(c.HasVerb && W(c.At[^1]) is "کنند" or "میکنند" or "دهند" or "میدهند" or "شوند" or "میشوند" or "نمایند" or "بکنند" or "بدهند" or "کنن" or "میکنن")) { found[^1] = named0 with { To = c.At[hit.Next - 1] }; k = hit.Next - 1; continue; }
            // («آقای توکلی هم که مسئول کاروان است | فهرست … را می‌گذارد»: what they are, said of them)
            var next = hit.Next;
            if (hit.Actor.Kind == ActorKinds.Person && Enumerable.Range(next, 2).FirstOrDefault(j => j < c.At.Count && W(c.At[j]) == "که" && (j == next || W(c.At[next]) is "هم" or "نیز"), -1) is > 0 and var that
                && Enumerable.Range(that + 1, Math.Max(0, Math.Min(c.At.Count - 1, that + 8) - that - 1)).FirstOrDefault(j => W(c.At[j]) is "است" or "هست" or "باشد" or "باشه", -1) is > 0 and var being && !Enumerable.Range(that + 1, being - that - 1).Any(j => Lexicon.Finite.Contains(W(c.At[j])) || W(c.At[j]) == "را")) next = being + 1;
            found.Add(new SaidActor(hit.Actor, c.At[k], c.At[next - 1], part, hit.Guess));
            k = next - 1;
        }
        // «کارشناس حقوقی با مهارت حقوق قراردادها در سطح ۳»: the skill is what the person must have
        if (found.FindIndex(f => f.Actor.Kind == ActorKinds.Skill) is >= 0 and var s && found.Any(f => f.Actor.Kind is ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group))
        {
            var skill = found[s];
            found.RemoveAt(s);
            var at = found.FindLastIndex(f => f.From < skill.From && f.Actor.Kind is ActorKinds.Role or ActorKinds.Unit or ActorKinds.Group);
            if (at < 0) at = 0;
            var who = found[at];
            found[at] = who with { Actor = new PlanActor { Text = who.Actor.Text + " با مهارت " + skill.Actor.Name, Kind = ActorKinds.Skill, Name = skill.Actor.Name, Levels = skill.Actor.Levels, Pick = who.Actor.Pick }, To = Math.Max(who.To, skill.To) };
        }
        // «رئیس شعبه یا معاون شعبه»، «الف، ب یا ج»: whoever of them
        for (var i = found.Count - 1; i > 0; i--)
        {
            var (first, other) = (found[i - 1], found[i]);
            var between = c.At.Where(x => x > first.To && x < other.From).Select(W).ToList();
            if (first.Part != other.Part || !(between is ["یا"] or ["و", "یا"] || between.Count == 0 && other.Actor.Or is not null && T(other.From).Comma)) continue;
            found[i - 1] = first with { Actor = Either(first.Actor, other.Actor), To = other.To };
            found.RemoveAt(i);
        }
        return found;
    }

    /// <summary>One of them or the other, whoever takes it.</summary>
    public static PlanActor Either(PlanActor one, PlanActor other)
    {
        PlanActor Alone(PlanActor a) => new() { Text = a.Text, Kind = a.Kind, Name = a.Name, Unit = a.Unit, Levels = a.Levels, Of = a.Of, Pick = a.Pick, Step = a.Step, After = a.After };
        var both = Alone(one);
        both.Or = [.. one.Or ?? [], Alone(other), .. other.Or ?? []];
        return both;
    }

    /// <summary>Whoever is named from this word of a clause on, whatever part they play there.</summary>
    public SaidActor? NameAt(Clause c, int k)
    {
        _labelled = true;
        return k < c.At.Count && Read(c, k) is { } hit ? new SaidActor(hit.Actor, c.At[k], c.At[hit.Next - 1], SaidActor.Subject) : null;
    }

    /// <summary>Who does what the clause says: its subject, «توسط …», and — when it is handed on («به کمیته می‌رود»،
    /// «بین اعضای گروه تقسیم می‌شود») — whom it goes to.</summary>
    public List<SaidActor> Performers(Clause c)
    {
        var all = All(c);
        // («… این‌ها را پر می‌کند: نوع شیشه، محل شکستگی و شماره تماس شعبه»: what is filled in names nobody who does it)
        if (all.Count > 0 && c.At.FindIndex(1, i => T(i).Colon && !T(i).InParens) is > 1 and var list && (Lexicon.Finite.Contains(W(c.At[list - 1])) || Lexicon.JoinedVerb(W(c.At[list - 1])))) all = [.. all.Where(a => a.From < c.At[list])];
        var by = all.Where(a => a.Part == SaidActor.By).ToList();
        if (by.Count > 0) return by;
        var subject = all.Where(a => a.Part == SaidActor.Subject).ToList();
        // («مشتری اعتبارسنجی می‌شود»، «کارمند به پزشک معرفی می‌شود»: done to them, by nobody it names)
        if (subject.Count > 0 && subject.All(a => a.Actor.Kind == ActorKinds.Initiator) && DoneToThem(c, subject[^1])) return [];
        if (subject.Count > 0) return subject;
        // «جمع‌بندی با مدیر اداره بازرسی است»
        var with = all.Where(a => a.Part == SaidActor.With).ToList();
        // («با متقاضی مصاحبه می‌شود»: neither does he)
        if (with.Count > 0 && with.All(a => a.Actor.Kind == ActorKinds.Initiator) && c.HasVerb && W(c.At[^1]) is not ("است" or "هست" or "باشد" or "میباشد" or "بود") && c.At.Any(i => i > with[0].To && W(i) is "مصاحبه" or "مشاوره" or "ملاقات" or "گفتگو" or "تسویه" or "قرارداد" or "بازدید" or "مذاکره")) return [];
        // («با پذیرنده صحبت می‌کند» names nobody who does it)
        if (with.Count > 0 && !(c.HasVerb && c.At.Any(i => i > with[0].To && W(i) is "صحبت" or "تماس" or "مذاکره" or "هماهنگ" or "هماهنگی" or "مشورت" or "مکاتبه" or "گفتگو" or "حرف" or "زنگ" or "جلسه" or "دیدار"))) return with;
        var words = c.At.Select(i => W(i)).ToList();
        if (words.Any(Lexicon.Inform.Contains)) return [];
        if (words.Any(Lexicon.Route.Contains) || !c.HasVerb)
        {
            var toward = all.Where(a => a.Part is SaidActor.Toward or SaidActor.Among && a.Actor.Kind != ActorKinds.Initiator).ToList();
            if (toward.Count > 0) return toward;
        }
        // «تأیید رئیس شعبه لازم است»، «به تأیید مدیر عامل می‌رسد»، a title «بررسی کارشناس اعتبارات»
        // («تحویل متقاضی بدهند» gives it to them)
        var of = all.FindIndex(a => a.Part == SaidActor.Of && a.From > 0 && !(W(a.From - 1) == "تحویل" && c.HasVerb && W(c.At[^1]) is "دهد" or "دهند" or "بدهد" or "بدهند" or "بده" or "بدن" or "میده" or "میدن" or "میدهد" or "داد") && (Lexicon.Work.Contains(W(a.From - 1)) || W(a.From - 1) is "نهایی" or "اخر"));
        if (of >= 0) return [all[of], .. all.Skip(of + 1).TakeWhile(a => a.Part == SaidActor.Of)];
        return all.Count == 0 && Stranger(c) is { } stranger ? [stranger] : [];
    }

    /// <summary>Works done to whoever asks, not by them, where the verb is one of being done.</summary>
    private static readonly HashSet<string> OfThem = Lexicon.Set("اعتبارسنجی هویت ارزیابی ارزشیابی صلاحیت‌سنجی رتبه‌بندی بررسی مصاحبه معرفی استخدام جذب گزینش معاینه شناسایی تأیید تایید انتخاب منصوب دعوت اعزام منتقل بیمه پذیرفته پذیرش آموزش راهنمایی احضار مأمور ثبت‌نام غربالگری تعیین‌صلاحیت");

    /// <summary>«مشتری احراز هویت می‌شود»، «متقاضی مورد ارزیابی قرار می‌گیرد».</summary>
    private bool DoneToThem(Clause c, SaidActor who)
    {
        if (!c.HasVerb) return false;
        var last = c.At.Count - 1;
        var held = W(c.At[last]) is "گیرد" or "میگیرد" or "بگیرد" && c.At.Any(i => W(i) == "مورد");
        if (!held && W(c.At[last]) is not ("شود" or "شوند" or "میشود" or "میشوند" or "بشود" or "بشوند" or "گردد" or "گردند" or "میگردد" or "میشه" or "میشن" or "بشه" or "بشن")) return false;
        while (last > 0 && (W(c.At[last]) is "می" or "داده" or "قرار" or "خواهد" || Lexicon.Finite.Contains(W(c.At[last])) || Lexicon.Continuous.Contains(W(c.At[last])))) last--;
        return c.At[last] > who.To && (OfThem.Contains(W(c.At[last])) || W(c.At[last]) == "نام" && last > 0 && W(c.At[last - 1]) == "ثبت" && c.At[last - 1] > who.To);
    }

    /// <summary>«امام جماعت باید برنامه را تأیید کند»: whoever the words before «باید» name, when what must be done is the work of a person
    /// and the organisation has no name for them.</summary>
    private SaidActor? Stranger(Clause c)
    {
        var must = c.At.FindIndex(i => W(i) is "باید" or "بایستی" or "میبایست");
        if (must < 1 || !c.HasVerb || c.IsCondition || c.IsTime) return null;
        var from = 0;
        while (from < must && _text.Starts(c.At[from], Lexicon.Leads) is > 0 and var n) from += n;
        while (must - 1 > from && W(c.At[must - 1]) is "هم" or "نیز" or "حتما") must--;
        if (must - from is < 1 or > 4) return null;
        var name = c.At.GetRange(from, must - from);
        // (somebody, named by plain words: no information, no work, nothing that points or is counted)
        if (name.Any(i => T(i).Number || T(i).Quoted || T(i).InParens || T(i).Comma && i != name[0] || W(i).Length < 2 || Lexicon.Data.Contains(W(i)) || Lexicon.Things.Contains(W(i)) || Lexicon.Work.Contains(W(i)) || Lexicon.Approve.Contains(W(i)) || Lexicon.Review.Contains(W(i)) || Lexicon.Finite.Contains(W(i)) || Lexicon.Continuous.Contains(W(i)) || Lexicon.JoinedVerb(W(i)) || Lexicon.Units.Contains(W(i))
            || W(i) is "را" or "به" or "از" or "در" or "با" or "برای" or "که" or "و" or "تا" or "یا" or "این" or "ان" or "همین" or "همان" or "هر" or "همه" or "هیچ" or "کار" or "مرحله" or "خود" or "ما" or "شما" or "سامانه" or "سیستم" or "نامه" or "حتما" or "قبل" or "بعد" or "پیش" or "پس" or "هم" or "نیز" or "ها" or "های" or "انها" or "اینها" or "اصل" or "کپی" or "مبالغ" or "اول" or "ابتدا" or "اینجا" or "انجا" or "دیگر" or "فقط" or "کلا" or "همیشه")) return null;
        // («… را تأیید کند»، «… را امضا کند»: not «باید تأیید شود», nor «باید کم باشد»)
        var ra = c.At.FindIndex(must + 1, i => W(i) == "را" && !T(i).InParens);
        if (ra < 0 || W(c.At[^1]) is not ("کند" or "کنند" or "نماید" or "نمایند" or "بکند" or "بکنند" or "کنه" or "کنن" or "بکنه" or "بکنن" or "دهد" or "دهند" or "بدهد" or "بدهند" or "بده" or "بدن" or "بنویسد" or "بنویسند" or "بنویسه" or "بنویسن" or "ببیند" or "ببینه" or "بخواند" or "بخونه")) return null;
        if (W(c.At[^1]) is not ("بنویسد" or "بنویسند" or "بنویسه" or "بنویسن" or "ببیند" or "ببینه" or "بخواند" or "بخونه") && !c.At.Skip(ra + 1).Any(i => Lexicon.Approve.Contains(W(i)) || Lexicon.Work.Contains(W(i)) || Lexicon.Review.Contains(W(i)) || Lexicon.Enter.Contains(W(i)))) return null;
        var text = _text.Raw(name);
        return new SaidActor(new PlanActor { Text = text, Kind = ActorKinds.Role, Name = text }, name[0], name[^1], SaidActor.Subject);
    }

    /// <summary>The words after «به» as someone the directory may know (or not: «به صادرکننده»).</summary>
    public PlanActor? After(Clause c, string preposition)
    {
        for (var k = 0; k + 1 < c.At.Count; k++)
        {
            if (W(c.At[k]) != preposition) continue;
            var words = new List<int>();
            for (var j = k + 1; j < c.At.Count && words.Count < 5; j++)
            {
                var w = W(c.At[j]);
                if (Boundary(w) || Lexicon.Inform.Contains(w) || (j > k + 1 && T(c.At[j]).Comma) || w is "نتیجه" or "صورت") break;
                words.Add(c.At[j]);
            }
            if (words.Count == 0 || Lexicon.Work.Contains(W(words[0]))) continue;
            var text = _text.Raw(words);
            return new PlanActor { Text = text, Kind = ActorKinds.Role, Name = text };
        }
        return null;
    }

    // ================================================================== one name

    private sealed record Hit(PlanActor Actor, int Next, bool Guess = false);

    /// <summary>Someone named at this place of the clause, and the place after the name.</summary>
    private Hit? Read(Clause c, int k)
    {
        // «معاون فناوری | مدیر پروژه را مشخص می‌کند»: who is chosen there does nothing in it
        if (LabelReader.Appointed(_text, c) is not { } post) return Theirs(c, Whole(c, k, ReadAt(c, k)));
        var (from, past) = (c.At.IndexOf(post.From), c.At.IndexOf(post.To) + 1);
        if (from > 0 && W(c.At[from - 1]) == "یک") from--;
        else if (from > 1 && W(c.At[from - 1]) == "از" && W(c.At[from - 2]) == "یکی") from -= 2;
        if (past < c.At.Count && W(c.At[past]) is "را" or "رو") past++;
        if (k >= from && k < past) return null;
        var hit = ReadAt(c.With([.. c.At.Take(from), .. c.At.Skip(past)]), k < from ? k : k - (past - from));
        return hit is null || k < from && hit.Next <= from ? hit : hit with { Next = hit.Next + past - from };
    }

    /// <summary>«جانشینش»: whose they are is no part of what they are called.</summary>
    private Hit? Theirs(Clause c, Hit? hit)
    {
        if (hit is not { Actor: { Kind: ActorKinds.Role, Name: { Length: > 3 } name } actor } || actor.Name != actor.Text || hit.Next < 1 || T(c.At[hit.Next - 1]).Ending is not { } ending || !name.EndsWith(ending, StringComparison.Ordinal)) return hit;
        return hit with { Actor = new PlanActor { Text = actor.Text, Kind = actor.Kind, Name = name[..^ending.Length].TrimEnd('\u200c'), Unit = actor.Unit, Pick = actor.Pick } };
    }

    /// <summary>«متصدی ضمانت‌نامه آن‌ها را …»، «کارشناس بیمه | بیمه‌نامه جدید را …»: a word written as one is part of a title or not, never half of it.</summary>
    private Hit? Whole(Clause c, int k, Hit? hit)
    {
        var at = c.At;
        // («تیم فنی | بیمه‌نامه را …»: also a group or an office the directory has no such name of)
        if (hit is not { Next: var next, Actor: { Kind: ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit, Unit: null } actor } || !hit.Guess && (actor.Kind == ActorKinds.Role || _names.Any(n => n.Name == actor.Name)) || next <= k + 1 || next >= at.Count || actor.Name != actor.Text || !Joined(next) || W(at[next]) is not ("نامه" or "نامهها" or "برگ" or "خانه" or "حساب" or "جلسه")) return hit;
        var end = next + 1;
        while (end < at.Count && Joined(end)) end++;
        var start = next - 1;
        while (start > k && Joined(start)) start--;
        var to = start == k + 1 && !(end < at.Count && W(at[end]) is "را" or "رو") ? end : start;
        if (to <= k) return hit;
        var name = _text.Raw(at.Skip(k).Take(to - k).ToList());
        return hit with { Next = to, Actor = new PlanActor { Text = name, Kind = actor.Kind, Name = name, Pick = actor.Pick } };

        bool Joined(int j) => j > 0 && at[j] == at[j - 1] + 1 && T(at[j - 1]).End is var ends && ends < _text.Source.Length && _text.Source[ends] == '\u200c';
    }

    private Hit? ReadAt(Clause c, int k)
    {
        // («فرم دوم «ارزیابی کارمند» است»: what a form is called names nobody who does it)
        if (T(c.At[k]).Quoted && Titled(c, k)) return null;
        var at = c.At;
        string Word(int j) => j < at.Count ? W(at[j]) : "";
        string Raw(int from, int next) => _text.Raw(at.Skip(from).Take(next - from).ToList());
        // («پاسخ را منشی | ثبت می‌کند»، «کالا را انباردار | می‌فرستد» — but «او را وادار | می‌کند»)
        bool Does(int j) => j + 1 < at.Count && (Lexicon.Approve.Contains(Word(j)) || Lexicon.Work.Contains(Word(j)) || Lexicon.WorkToo.Contains(Word(j)) || Lexicon.Enter.Contains(Word(j)) || Lexicon.Review.Contains(Word(j)) || Lexicon.Correct.Contains(Word(j)) || Word(j) is "به" or "باید"
            || Lexicon.Continuous.Contains(Word(j)) && Word(j + 1) is not ("کند" or "کنند" or "کنه" or "کنن" or "نماید" or "شود" or "شوند" or "سازد" or "گردد"));

        // («کارمند | شعبه و شرح کار را ثبت می‌کند»: a unit that is written down)
        if (k > 0 && Word(k) is "شعبه" or "واحد" && Word(k + 1) == "و" && !T(at[k]).Comma && Lexicon.Data.Contains(Word(k + 2)) && c.HasVerb && Enumerable.Range(Math.Max(0, k - 3), Math.Min(3, k)).Any(j => Applicant(c, j) == k - j) && at.FindIndex(k + 2, i => W(i) is "را" or "رو") > 0) return null;
        // («کارمند | شعبه مقصد، دلیل و تاریخ را ثبت می‌کند»: a unit that is written down)
        if (k > 0 && Word(k) is "شعبه" or "واحد" or "اداره" or "بخش" && Lexicon.WhichUnit.Contains(Word(k + 1)) && k + 2 < at.Count && (T(at[k + 2]).Comma || Word(k + 2) is "و" or "را") && Enumerable.Range(k + 2, at.Count - k - 2).FirstOrDefault(j => Word(j) == "را", -1) is > 0 and var written0 && Enumerable.Range(written0 + 1, Math.Min(3, at.Count - written0 - 1)).Any(j => Lexicon.Enter.Contains(Word(j)))) return null;
        // («اصالت نامه را کنترل می‌کند و | شعبه مقصد را انتخاب می‌کند»: a unit that is chosen)
        if (Chosen(c, k)) return null;
        // «خود شعبه‌ای که درخواست داده»: whoever asked
        if (Word(k) == "خود" && Enumerable.Range(k + 2, 2).FirstOrDefault(j => Word(j) == "که", -1) is > 0 and var asked0 && Enumerable.Range(asked0 + 1, 3).Any(j => Word(j) == "درخواست") && Past(c, asked0 + 1) is { } since0)
            return new Hit(new PlanActor { Text = Raw(k, asked0), Kind = ActorKinds.Initiator }, since0);

        // «کارشناسی که خبر را ثبت کرده بود»: whoever did an earlier step, «همان» or not
        if (Word(k) != "همان" && Word(k + 1) == "که" && (Lexicon.Jobs.Contains(Strip(Word(k))) && Word(k).EndsWith('ی') && !T(at[k]).Owned || Word(k) is "کسی" or "شخصی" or "فردی" or "نفری" || Word(k).EndsWith('ی') && Lexicon.Applicants.Any(a => a is [var app1] && app1 == Strip(Word(k)))) && Past(c, k + 2) is { } done)
            return Opening ? new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Initiator }, done) : new Hit(new PlanActor { Text = Raw(k, done), Kind = ActorKinds.SameAs }, done);

        // «کسی انجام می‌دهد که عضو میز خدمت فناوری اطلاعات است»، «کارشناسی که مهارت … دارد» (the skill is read in its place)
        if (Word(k) is "کسی" or "شخصی" or "فردی" or "یکی" && Enumerable.Range(k + 1, Math.Max(0, Math.Min(at.Count, k + 7) - k - 1)).FirstOrDefault(j => Word(j) == "که", -1) is > 0 and var which)
            for (var j = which + 1; j < Math.Min(at.Count, which + 5); j++)
                if (People.Contains(Word(j)) || Word(j) is "کارمند" or "کارشناس")
                {
                    var j2 = j + 1;
                    if (Named(c, j2, "group") is { } g) return new Hit(new PlanActor { Text = Raw(j, j2 + g.Length), Kind = ActorKinds.Group, Name = g.Name }, j2 + g.Length);
                    if (Named(c, j2, "unit") is { } u) return new Hit(new PlanActor { Text = Raw(j, j2 + u.Length), Kind = ActorKinds.Unit, Name = u.Name }, j2 + u.Length);
                }

        // «تهیه‌کننده متن نهایی را بارگذاری می‌کند»، «کارشناس تهیه‌کننده فرم … را تکمیل می‌کند»: whoever did that work, or starts with it
        if (c.HasVerb && (k == 0 || OnlyLeads(c, 0, k - 1) || T(at[k]).Comma) && (Word(k) is "کارشناس" or "کارمند" or "همکار" or "متصدی" or "مسوول" ? k + 1 : k) is var work && Word(work + 1) is "کننده" or "دهنده" && Applicant(c, work) == 0 && Lexicon.Work.Contains(Word(work)) && Word(work) is not ("تایید" or "تصویب" or "پرداخت" or "تامین")
            && work + 1 < at.Count && T(at[work]).End < _text.Source.Length && _text.Source[T(at[work]).End] == '\u200c' && Word(work + 2) is not ("را" or "رو" or "به" or "") && (Opening || Enumerable.Range(0, at[k]).Any(i => W(i) == Word(work))))
        {
            // («تنظیم‌کننده قرارداد | عنوان قرارداد را ثبت می‌کند»: of what)
            var past0 = work + 3 < at.Count && Word(work + 2).Length > 2 && !Lexicon.Data.Contains(Word(work + 2)) && !Boundary(Word(work + 2)) && !T(at[work + 2]).Comma && !T(at[work + 3]).Comma && Lexicon.Data.Contains(Word(work + 3)) ? work + 3 : work + 2;
            return new Hit(new PlanActor { Text = Raw(k, past0), Kind = Opening ? ActorKinds.Initiator : ActorKinds.SameAs }, past0);
        }
        // («کارشناس اداره اطلاعات اعتباری | تعداد چک را …»: the name of an office, though information is called so too)
        if (Lexicon.TitleHeads.Contains(Word(k)) && Word(k + 1) is "اداره" or "واحد" or "بخش" or "دایره" or "مدیریت" or "معاونت" or "مرکز" && Word(k + 2) is "اطلاعات" or "امار" or "گزارش" or "گزارشات" && k + 3 < at.Count && Word(k + 3) is { Length: > 3 } kindOf && kindOf[^1] == 'ی' && !T(at[k + 2]).Comma && !T(at[k + 3]).Comma && !Boundary(kindOf) && Named(c, k, "role") is null)
            return new Hit(new PlanActor { Text = Raw(k, k + 4), Kind = ActorKinds.Role, Name = Raw(k, k + 4) }, k + 4, Guess: true);
        // («کارشناس حقوق | مبلغ و تاریخ واریز را ثبت می‌کند»: whose office it is, where information of its own comes right after it)
        if (Lexicon.TitleHeads.Contains(Word(k)) && Word(k + 1) == "حقوق" && k + 3 < at.Count && !T(at[k + 1]).Comma && !T(at[k + 2]).Comma && Word(k + 2) is "مبلغ" or "شماره" or "تاریخ" or "نام" or "کد" or "تعداد" or "علت" or "نتیجه" or "نظر" or "نوع" or "فایل" or "توضیحات" or "ساعت" or "عنوان" && Named(c, k, "role") is null)
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Role, Name = Raw(k, k + 2) }, k + 2, Guess: true);
        // «شرکت‌کننده فرم را پر می‌کند»، «توسط مصاحبه‌کننده»: somebody by what they do there, whom the person is asked about
        if (c.HasVerb && (k == 0 || OnlyLeads(c, 0, k - 1) || Opened(c, k - 1) || Word(k - 1) is "توسط") && k + 2 < at.Count && Word(k + 1) is "کننده" or "کنندگان" or "گیرنده" or "گیرندگان" or "دهنده" or "دهندگان" && _text.Joined(at[k + 1]) && Applicant(c, k) == 0 && !T(at[k]).Quoted && !T(at[k]).InParens
            && Word(k) is not ("تامین" or "تعیین" or "قانع" or "نگران" or "خسته" or "تایید" or "تصویب" or "شروع" or "اغاز" or "ایجاد" or "ثبت" or "تکمیل" or "انجام" or "امضا" or "بررسی" or "پیگیری") && Word(k + 2) is not ("را" or "رو" or "و" or "یا")
            // («پرداخت‌کننده خزانه است»: that says who it is)
            && !Enumerable.Range(k + 2, Math.Min(5, at.Count - k - 2)).Any(i => Word(i) is "است" or "هست" or "هستند" or "باشد" or "میباشد"))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Role, Name = Raw(k, k + 2) }, Word(k + 2) is "ها" && _text.Joined(at[k + 2]) ? k + 3 : k + 2, Guess: true);

        // «برق‌کار رسیدگی می‌کند»، «قفل‌ساز طرف قرارداد قفل را عوض می‌کند»: a craftsman, by a calling of two halves
        if (c.HasVerb && k + 2 < at.Count && _text.Joined(at[k + 1]) && !_text.Joined(at[k + 2]) && Word(k + 1) is "کار" or "کش" or "ساز" or "شور" or "دوز" or "بند" or "تراش" or "یاب" or "زن" or "چین" && Word(k) is { Length: >= 2 } && !Lexicon.Data.Contains(Word(k)) && !Lexicon.Work.Contains(Word(k)) && !Lexicon.Approve.Contains(Word(k))
            && (k == 0 || OnlyLeads(c, 0, k - 1) || Opened(c, k - 1) || Word(k - 1) is "را" or "رو" or "توسط" or "به") && Word(k + 2) is not ("را" or "رو" or "و" or "یا" or "معرفی" or "انتخاب" or "پیدا" or "خبر" or "صدا" or "تعیین") && !T(at[k]).Quoted && !T(at[k]).InParens
            && W(at[^1]) is not ("شود" or "میشود" or "بشود" or "گردد" or "میگردد" or "است" or "باشد"))
        {
            var past = Word(k + 2) == "طرف" && Word(k + 3) == "قرارداد" ? k + 4 : k + 2;
            if (past < at.Count) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Role, Name = Raw(k, past) }, past, Guess: true);
        }

        // «تنخواه‌گردان تاریخ، شرح و مبلغ هر هزینه را وارد می‌کند»: whoever starts, by a calling no list has
        if (Opening && k == 0 && c.HasVerb && at.Count > 4 && _text.Joined(at[1]) && Lexicon.Makes.Contains(Word(1)) && !_text.Joined(at[2]) && Word(2) is not ("را" or "رو" or "به" or "") && !Lexicon.Data.Contains(Word(0)) && at.Any(i => W(i) == "را"))
            return new Hit(new PlanActor { Text = Raw(0, 2), Kind = ActorKinds.Initiator }, 2);

        // «پاسخ کارمند توسط وی ثبت می‌شود»
        if (Word(k) is "وی" or "او" or "ایشان" && k > 0 && Word(k - 1) == "توسط")
            return new Hit(Enumerable.Range(0, k).Any(j => Applicant(c, j) > 0) ? new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator } : new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.SameAs }, k + 1);

        // «و او ظرف ۸ ساعت کاری … تعیین می‌کند»: whoever was just named
        if (Word(k) is "او" or "وی" or "ایشان" && Word(k + 1) is not ("را" or "") && (k == 0 || OnlyLeads(c, 0, k - 1)))
            return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.SameAs }, k + 1);

        // «همان مدیری که تأیید کرده بود»، «همان کارشناس»
        if (Word(k) == "همان" && Word(k + 1).Length > 0)
        {
            // «همان همکاری که درخواست داده بود»: whoever that was
            if (Word(k + 2) == "که" && Applicant(c, k + 1) == 0 && Lexicon.Applicants.Any(a => a is [var one] && one == Strip(Word(k + 1))) && Past(c, k + 3) is { } since)
                return new Hit(new PlanActor { Text = Raw(k, since), Kind = ActorKinds.SameAs }, since);
            if (Applicant(c, k + 1) is > 0 and var app)
            {
                // «همان همکار پیشنهاددهنده»
                var also = k + 1 + app;
                while (also < at.Count && (Applicant(c, also) > 0 || Lexicon.Doer(Word(also)))) also += Math.Max(1, Applicant(c, also));
                if (also < at.Count && Word(also) is "اولی" or "اول" or "قبلی" or "ابتدایی" && !T(at[also]).Comma) also++;
                // «همان همکار دبیرخانه»
                if (also < at.Count && !T(at[also]).Comma) also += Named(c, also, "unit")?.Length ?? (Word(also) is "دبیرخانه" or "شعبه" or "باجه" or "صندوق" or "انبار" or "بایگانی" && Word(also + 1) != "را" ? 1 : 0);
                return new Hit(new PlanActor { Text = Raw(k, also), Kind = ActorKinds.Initiator }, also);
            }
            var end = k + 1;
            var relative = Enumerable.Range(k + 1, Math.Max(0, Math.Min(at.Count, k + 5) - k - 1)).FirstOrDefault(j => Word(j) == "که", -1);
            if (relative > 0) end = Past(c, relative + 1) ?? relative;
            // «همان کارشناس فناوری اطلاعات»، «همان میز خدمت …»: by the whole of the name
            // («همان خانم رضایی»)
            else if (Lexicon.Courtesy.Contains(Word(k + 1)) && Read(c, k + 1) is { Actor.Kind: ActorKinds.Person } person0) return new Hit(new PlanActor { Text = Raw(k, person0.Next), Kind = ActorKinds.SameAs }, person0.Next);
            else if ((Named(c, k + 1, "role") ?? Named(c, k + 1, "group") ?? Named(c, k + 1, "unit")) is { } whole) return new Hit(new PlanActor { Text = Raw(k, k + 1 + whole.Length), Kind = ActorKinds.SameAs }, k + 1 + whole.Length);
            // «همان نفر کارت را صادر می‌کند»: the word says it all
            else if (Word(k + 1) is "شخص" or "فرد" or "نفر" or "کسی") { end = k + 2; end += (Named(c, end, "group") ?? Named(c, end, "unit") ?? Named(c, end, "role"))?.Length ?? ShortAt(c, end)?.Length ?? 0; }
            else
            {
                while (end < at.Count && end < k + 4 && !Boundary(Word(end)) && !(end > k + 1 && (Lexicon.Things.Contains(Word(end)) || Lexicon.Data.Contains(Word(end)) || Scaled(c, end)))) end++;
            }
            if (end == k + 1 || !(Lexicon.Jobs.Contains(Strip(Word(k + 1))) || Word(k + 1) is "شخص" or "فرد" or "نفر" or "کسی" or "شخصی" or "فردی" or "نفری" or "واحد" || Named(c, k + 1, "role") is not null)) return null;
            return new Hit(new PlanActor { Text = Raw(k, end), Kind = ActorKinds.SameAs }, end);
        }

        // «خود کارشناس»: the one already named
        if (Word(k) == "خود" && Lexicon.Jobs.Contains(Word(k + 1)) && Applicant(c, k + 1) == 0)
        {
            // («به خود رئیس اداره اعتبارات»: by the unit he heads)
            if (Word(k + 1) is "رییس" or "مدیر" or "معاون" or "سرپرست" && Manager(c, k + 1) is { Actor: { Kind: ActorKinds.UnitManager, Unit: not null } } whole) return whole;
            // («خود مسئول تدارکات»: by the whole of their name)
            var end = k + 1 + Math.Max(1, Named(c, k + 1, "role")?.Length ?? 1);
            return new Hit(new PlanActor { Text = Raw(k, end), Kind = ActorKinds.SameAs }, end);
        }

        // «بعد من تأیید می‌کنم»: whoever writes it (WriterText)
        // («من توی منابع انسانی بانکم و هر روز چند نفر می‌پرسن …»: a verb of others)
        if (Word(k) == "من" && !(k > 0 && Word(k - 1) is "نظر" or "قول" or "گفته") && !(c.HasVerb && W(at[^1]) is { Length: > 2 } many && (many.EndsWith("نند", StringComparison.Ordinal) || many is "پرسند" or "دهند" or "گیرند" or "شوند" or "روند" or "ایند" or "گویند" or "خواهند" or "نویسند" || many[^1] == 'ن' && (Lexicon.JoinedVerb(many) || at.Count > 1 && Lexicon.Continuous.Contains(W(at[^2]))))) && !at.Any(i => WriterText.First(W(i)))) return new Hit(new PlanActor { Text = WriterText.Writer, Kind = ActorKinds.Person, Name = WriterText.Writer }, k + 1);

        // «آقای محمدی از اداره مالی»
        if (Lexicon.Courtesy.Contains(Word(k)) && !(Word(k) is "دکتر" or "مهندس" && Lexicon.Fields.Contains(Word(k + 1))))
        {
            var j = k;
            while (Lexicon.Courtesy.Contains(Word(j))) j++;
            if (Named(c, j, "person") is { } full)
            {
                var whole = new PlanActor { Text = Raw(k, j + full.Length), Kind = ActorKinds.Person, Name = full.Name };
                if (Word(j + full.Length) is "از" or "در" && Named(c, j + full.Length + 1, "unit") is { } theirs1) { whole.Unit = theirs1.Name; whole.Text = Raw(k, j + full.Length + 1 + theirs1.Length); return new Hit(whole, j + full.Length + 1 + theirs1.Length); }
                return new Hit(whole, j + full.Length);
            }
            var name = j;
            // («پس از آقای احمدی | میز خدمت فناوری اطلاعات هم …»، «پس از خانم رضایی | خانم کریمی …»)
            // («خانم رضایی | نیاز …»: a family name the directory holds ends it, unless another part of one follows: «رضایی نژاد»)
            // («خانم کریمی | توافق‌نامه را می‌نویسد»)
            while (j < at.Count && j < name + 3 && !Boundary(Word(j)) && !(j > name && j + 1 < at.Count && Word(j + 1) is "نامه" or "جلسه" or "نویس" && _text.Joined(at[j + 1])) && !(j > name && Family(Word(j - 1)) && !Lexicon.Surname(Word(j)) && Word(j) is not ("نژاد" or "زاده" or "پور" or "فر" or "نیا" or "راد" or "اصل" or "تبار" or "مقدم" or "فرد" or "حقوقی" or "مالی" or "اعتبارات" or "بازرسی" or "حسابداری" or "تدارکات" or "پشتیبانی" or "حراست" or "خزانه")) && (j == name || !Lexicon.Courtesy.Contains(Word(j)) && (Named(c, j, "group") ?? Named(c, j, "unit") ?? Named(c, j, "role") ?? Named(c, j, "person")) is null) && (j == name || (!T(at[j]).Comma && !T(at[j]).Opens && !Lexicon.Data.Contains(Word(j)) && !Lexicon.Things.Contains(Word(j)) && !Lexicon.Jobs.Contains(Word(j)) && Word(j + 1) != "را"))) j++;
            if (j == name) return null;
            // («آقای فرهاد نوروزی پیک می‌گیرد»: the third word is what the verb is about)
            if (j == name + 3 && (Lexicon.Finite.Contains(Word(j)) || Lexicon.Continuous.Contains(Word(j)) || Lexicon.JoinedVerb(Word(j)))) j--;
            // «خانم کریمی حقوقی»: she of the legal office
            var office = j - name >= 2 && Word(j - 1) is "حقوقی" or "مالی" or "اعتبارات" or "بازرسی" or "حسابداری" or "تدارکات" or "پشتیبانی" or "حراست" or "خزانه" ? 1 : 0;
            if (office > 0) return new Hit(new PlanActor { Text = Raw(k, j), Kind = ActorKinds.Person, Name = Raw(name, j - 1), Unit = ShortUnit(c, j - 1, whose: true)?.Name }, j);
            // «آقای صادقیه» in speech is «آقای صادقی است»
            var called = Raw(name, j);
            if (called.EndsWith("یه", StringComparison.Ordinal) && j == at.Count) called = called[..^1];
            var actor = new PlanActor { Text = Raw(k, j), Kind = ActorKinds.Person, Name = called };
            if (Word(j) is "از" or "در" && Named(c, j + 1, "unit") is { } from) { actor.Unit = from.Name; actor.Text = Raw(k, j + 1 + from.Length); return new Hit(actor, j + 1 + from.Length); }
            return new Hit(actor, j);
        }

        // «هر کسی کلید لازم دارد …»، «هر همکاری که متوجه قطعی شود …»، «همکارمان …»: nobody was named yet, so whoever starts
        if (Opening && StartsAt(c, k, Lexicon.Anyone) is > 0 and var any && !(T(at[k + any - 1]).Owned && k > 0))
        {
            var j = k + any;
            if (Word(j) == "که") while (++j < at.Count && j < k + 14) if (Wishes(c, j) || Lexicon.Finite.Contains(Word(j)) || Lexicon.JoinedVerb(Word(j)) || (Lexicon.Continuous.Contains(Word(j - 1)) && !Lexicon.Modal.Contains(Word(j)))) { j++; break; }
            return new Hit(new PlanActor { Text = Raw(k, k + any), Kind = ActorKinds.Initiator }, j);
        }

        // («درخواستی که از این مرحله‌ها گذشت …»: a case, nobody)
        if (Opening && k == 0 && Word(1) == "که" && Word(0).Length > 3 && Word(0).EndsWith('ی') && !Lexicon.Data.Contains(Word(0)[..^1]) && !Lexicon.Things.Contains(Lexicon.Singular(Word(0)[..^1])) && !Lexicon.Work.Contains(Word(0)[..^1]) && Named(c, 0, "role") is null)
        {
            var one = Lexicon.Singular(Word(0)[..^1]);
            if (_aliases.All(a => a is not [var x] || x != one)) _aliases.Add([one]);
            var j = 2;
            // up to the verb of those words about them («کارمندی که گرفتاری پیدا کرده | از صندوق …»)
            j = AboutThem(c, j);
            if (j < at.Count) return new Hit(new PlanActor { Text = Raw(0, 1), Kind = ActorKinds.Initiator }, j);
        }

        if (Named(c, k, "person") is { } person)
        {
            var past = k + person.Length;
            var there = Word(past) is "از" or "در" ? Named(c, past + 1, "unit") ?? ShortUnit(c, past + 1, whose: true) : null;
            return there is { } at0 ? new Hit(new PlanActor { Text = Raw(k, past + 1 + at0.Length), Kind = ActorKinds.Person, Name = person.Name, Unit = at0.Name }, past + 1 + at0.Length)
                : new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Person, Name = person.Name }, past);
        }

        // «کیومرث شریفی پاداش را واریز می‌کند»: a full name nobody of the organisation has
        if (Lexicon.FirstNames.Contains(Word(k)) && Lexicon.Surname(Word(k + 1)) && !T(at[Math.Min(k + 1, at.Count - 1)]).Comma && (k == 0 || W(at[k - 1]) is not ("نام" or "شهید" or "خیابان" or "بیمارستان" or "امام")))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Person, Name = Raw(k, k + 2) }, k + 2);

        if (Manager(c, k) is { } manager) return manager;

        // a skill: «مهارت حقوق قراردادها در سطح ۳ یا بالاتر»
        if (Word(k) is "مهارت" or "تخصص" or "دارای" or "دارندگان" or "دارنده" or "صاحبان" or "واجدین")
        {
            var j = Word(k) is not ("مهارت" or "تخصص") && Word(k + 1) is "مهارت" or "تخصص" ? k + 2 : k + 1;
            if (Named(c, j, "skill") is { } skill)
            {
                var next = j + skill.Length;
                var level = Level(c, next);
                return new Hit(new PlanActor { Text = Raw(k, next), Kind = ActorKinds.Skill, Name = skill.Name, Levels = level ?? 1 }, next);
            }
        }

        // («کارشناس | کامل بودن مدارک را کنترل می‌کند»: a state is no part of a title)
        if (Word(k) is "کارشناس" or "متصدی" or "مسوول" or "حسابدار" or "انباردار" && Lexicon.State(Word(k + 1)) && Word(k + 2) == "بودن") return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Role, Name = Raw(k, k + 1) }, k + 1, Guess: true);

        // names of the organisation: the longest
        if (Named(c, k, "role") is { } role && !(Named(c, k, "unit") is { } longer && longer.Length > role.Length) && !(Named(c, k, "group") is { } wider && wider.Length > role.Length))
        {
            var next = k + role.Length;
            var actor = new PlanActor { Text = Raw(k, next), Kind = ActorKinds.Role, Name = role.Name };
            // («پیش از معاون شعبه | اداره بازرسی هم …»: one of a branch is not of an office)
            var unit = UnitAfter(c, next) is { } after && !(ComposerText.Words(role.Name)[^1] == "شعبه" && !ComposerText.Words(after.Name).Contains("شعبه")) && !Placed(c, k, next) ? after : ((string Name, int Next)?)null;
            if (unit is { } u) { actor.Unit = u.Name; actor.Text = Raw(k, u.Next); next = u.Next; }
            // («معاون شعبهٔ درخواست‌دهنده»: of whoever asked — who may be them)
            else if (Applicant(c, next) is > 0 and var asked && !T(at[next]).Comma && Word(next) is not ("کارمند" or "مشتری" or "همکار" or "همکاران" or "کارکنان")) { next += asked; actor.Text = Raw(k, next); return new Hit(actor, next); }
            // «مدیر مالی حسین موسوی»: a person named in full after a title is who it is; other words that may be a name go
            // with it, for the directory to recognise
            // («بعد از مدیر مالی، حسین موسوی …»، «به‌جای مدیر مالی، حسین موسوی …»: two people)
            if (next < at.Count && Named(c, next, "person") is { } named && !Placed(c, k, next) && !(T(at[next]).Comma && !(next + named.Length < at.Count && T(at[next + named.Length]).Comma && k == 0))) return new Hit(new PlanActor { Text = Raw(k, next + named.Length), Kind = ActorKinds.Person, Name = named.Name }, next + named.Length);
            actor.After = NameAfter(c, next);
            return new Hit(actor, next);
        }
        // «یکی از کارکنان آن‌جا»: whoever it was handed to
        if (People.Contains(Word(k)) && (Word(k + 1) is "انجا" or "ان" or "همان" or "همانجا" or "اینجا" || T(at[k]).Owned)) return null;
        // («برای ترفیع کارکنان، | مدیر مالی …»: past a comma they are others)
        if (People.Contains(Word(k)) && !(k + 1 < at.Count && T(at[k + 1]).Comma))
        {
            var j = Word(k + 1) is "گروه" or "تیم" or "واحد" && Named(c, k + 1, "unit") is null && Named(c, k + 1, "group") is null ? k + 2 : k + 1;
            if (Named(c, j, "group") is { } of) return new Hit(new PlanActor { Text = Raw(k, j + of.Length), Kind = ActorKinds.Group, Name = of.Name }, j + of.Length);
            if (Named(c, j, "unit") is { } staff) return new Hit(new PlanActor { Text = Raw(k, j + staff.Length), Kind = ActorKinds.Unit, Name = staff.Name }, j + staff.Length);
            if (ShortAt(c, j) is { } some) return new Hit(new PlanActor { Text = Raw(k, j + some.Length), Kind = some.Kind == "group" ? ActorKinds.Group : some.Kind == "unit" ? ActorKinds.Unit : ActorKinds.Role, Name = some.Name }, j + some.Length);
        }
        // «شعبه مقصد تحویل را تأیید می‌کند»: the unit the case names, by whoever heads it
        // («شعبه جدید می‌خواهیم افتتاح کنیم»: a wish)
        // («واحد مسئول پاسخ را ثبت می‌کند»: anybody of it)
        if (Word(k) is "شعبه" or "واحد" or "اداره" or "بخش" && Lexicon.WhichUnit.Contains(Word(k + 1)) && Word(k + 1) is not ("مسوول" or "متولی") && c.HasVerb && !(W(at[^1]) is "میخواهیم" or "خواهیم" or "داریم" or "کنیم" or "میخواهم" or "خواهم" or "میخوایم" or "خوایم") && k + 2 < at.Count && Word(k + 2) is not ("را" or "رو" or "و" or "یا") && !T(at[k + 1]).Comma && !T(at[k + 2]).Comma && !T(at[k]).InParens && (k == 0 || OnlyLeads(c, 0, k - 1) || Word(k - 1) is "توسط"
            // («پرونده به شعبه مقصد می‌رود»، «… ارجاع می‌شود»)
            || Word(k - 1) is "به" or "نزد" && Enumerable.Range(k + 2, Math.Min(3, at.Count - k - 2)).Any(j => Word(j) is "میرود" or "میره" or "برود" or "بره" or "رود" or "ارجاع" or "ارسال" or "فرستاده" or "میفرستد" or "میفرسته" or "بفرستد" or "محول" or "سپرده" or "واگذار")))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.UnitManager, Name = Raw(k, k + 2), Unit = Raw(k, k + 2) }, k + 2);
        if (Named(c, k, "group") is { } group) return new Hit(new PlanActor { Text = Raw(k, k + group.Length), Kind = ActorKinds.Group, Name = group.Name }, k + group.Length);
        if (Word(k) is "گروه" or "تیم" && Named(c, k + 1, "group") is { } g2) return new Hit(new PlanActor { Text = Raw(k, k + 1 + g2.Length), Kind = ActorKinds.Group, Name = g2.Name }, k + 1 + g2.Length);
        if (Named(c, k, "unit") is { } unitName)
        {
            var next = k + unitName.Length;
            return new Hit(new PlanActor { Text = Raw(k, next), Kind = ActorKinds.Unit, Name = unitName.Name }, next);
        }

        // «برگردد به میز خدمت» for «میز خدمت فناوری اطلاعات»
        if (!Lexicon.Jobs.Contains(Word(k)) && !Lexicon.Work.Contains(Word(k)) && ShortAt(c, k) is { Kind: "group" or "unit" } part) return new Hit(new PlanActor { Text = Raw(k, k + part.Length), Kind = part.Kind == "group" ? ActorKinds.Group : ActorKinds.Unit, Name = part.Name }, k + part.Length);

        if (Word(k) is "واحد" or "شعبه" or "شخص" or "شرکت" or "موسسه" or "سازمان" && Applicant(c, k + 1) is > 0 and var own) return new Hit(new PlanActor { Text = Raw(k, k + 1 + own), Kind = ActorKinds.Initiator }, k + 1 + own);
        if (_aliases.FirstOrDefault(a => a.Length <= at.Count - k && a.Select((w, x) => Word(k + x) == w).All(same => same)) is { } alias)
            return new Hit(new PlanActor { Text = Raw(k, k + alias.Length), Kind = ActorKinds.Initiator }, k + alias.Length);
        if (Applicant(c, k) is > 0 and var n)
        {
            // «کارمند انبار کالا را تحویل می‌گیرد» after «کارمند … ثبت می‌کند»: somebody of that office
            if (!Opening && n == 1 && Word(k) is "کارمند" or "همکار" && Word(k + 1) is "انبار" or "تدارکات" or "پشتیبانی" or "اعتبارات" or "حسابداری" or "خزانه" or "حراست" or "بایگانی" or "دبیرخانه" or "صندوق" or "مالی" or "حقوقی" && Word(k + 2) is not ("را" or "") && !T(at[k + 1]).Comma)
                return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Role, Name = Raw(k, k + 2) }, k + 2, Guess: true);
            // «متقاضی (کارمند گزارش‌دهنده)»: another word for the same person
            if (k + n < at.Count && T(at[k + n]).Opens)
            {
                var inside = at.Skip(k + n).TakeWhile(i => T(i).InParens).ToList();
                // «ثبت درخواست توسط کارمند (شرح تجهیزات، تعداد، علت نیاز)»: what they enter
                if (inside.Any(i => T(i).Comma) || Lexicon.Data.Contains(W(inside[0]))) return new Hit(new PlanActor { Text = Raw(k, k + n), Kind = ActorKinds.Initiator }, k + n);
                var other = inside.Select(W).SkipWhile(w => w is "کارمند" or "مشتری" or "همان" or "یا").ToArray();
                if (other.Length is >= 1 and <= 3 && !other.Any(w => Lexicon.Finite.Contains(w) || w is "که" or "شعبه")) _aliases.Add(other);
                return new Hit(new PlanActor { Text = Raw(k, k + n), Kind = ActorKinds.Initiator }, k + n + inside.Count);
            }
            // «کارمند شعبه» is still whoever started it; «مدیر متقاضی» was read above
            var next = k + n;
            // («کارمند | شعبه مقصد، دلیل و تاریخ را …»)
            while (next < at.Count && !(Word(next) is "شعبه" or "واحد" && Lexicon.WhichUnit.Contains(Word(next + 1)) && (next + 2 < at.Count && T(at[next + 2]).Comma || Word(next + 2) is "و" or "را")) && (Word(next) is "شعبه" or "واحد" or "بانک" or "شرکت" or "باجه" or "صندوق" || Applicant(c, next) > 0) && !T(at[next]).Comma && Word(next + 1) != "را"
                // («کارمند | شعبه و شرح کار را ثبت می‌کند»: both are entered)
                && !(Word(next) is "شعبه" or "واحد" && Word(next + 1) == "و" && next + 2 < at.Count && Lexicon.Data.Contains(Word(next + 2)) && c.HasVerb && at.FindIndex(next + 2, i => W(i) is "را" or "رو") > 0)) next += Math.Max(1, Applicant(c, next));
            // («مشتری حقوقی | مدارک شرکت، مبلغ و مدت را …»: what kind of customer)
            if (next == k + 1 && (Word(k) is "مشتری" or "مشتریان" && Word(next) is "حقوقی" or "حقیقی" or "ویژه" or "جدید" or "شرکتی" or "خارجی" or "خرد" or "عمده" or "قدیمی" || Word(k) is "کارمند" or "همکار" or "کاربر" or "پرسنل" or "متقاضی" && Word(next) is "جدید" or "تازه" or "قراردادی" or "رسمی" or "پیمانی" or "شاغل" or "بازنشسته") && !T(at[next]).Comma && Word(next + 1) is not ("را" or "رو")) next++;
            // «کارمند مرکز تماس | کد ملی، …»
            if (next == k + n && Word(next) == "مرکز" && Word(next + 1) is "تماس" or "پاسخگویی" or "پایش" && !T(at[next]).Comma) next += 2;
            // «همکار شعبه که با مدرسه حرف زده | نام مدرسه، …»
            if (Word(next) == "که" && next + 2 < at.Count && AboutThem(c, next + 1) is var told && told > next + 1 && told < at.Count) next = told;
            return new Hit(new PlanActor { Text = Raw(k, k + n), Kind = ActorKinds.Initiator }, next);
        }

        // («دبیر هیئت‌مدیره … را ثبت می‌کند. دبیر نظرها را …»: the one the text named in full before)
        if (!_shortened && Word(k) is "رییس" or "معاون" or "بازرس" or "دبیر" or "سرپرست" && Boundary(Word(k + 1)) && Word(k + 1) is not ("بین") && Enumerable.Range(0, at[k]).LastOrDefault(i => W(i) == Word(k) && !Boundary(W(i + 1)) && !T(i + 1).Comma && _text.SentenceOf(i + 1) == _text.SentenceOf(i), -1) is >= 0 and var full0)
        {
            (_shortened, var asLabel) = (true, _labelled);
            var named0 = NameAt(new Clause { At = [.. Enumerable.Range(full0, 12).Where(i => i < _text.Tokens.Count && _text.SentenceOf(i) == _text.SentenceOf(full0))] }, 0);
            (_shortened, _labelled) = (false, asLabel);
            if (named0 is { Actor: { Kind: ActorKinds.Role or ActorKinds.UnitManager or ActorKinds.Unit } whole0 } && ComposerText.Words(whole0.Text).Length > 1)
                return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = whole0.Kind, Name = whole0.Name, Unit = whole0.Unit }, k + 1);
        }
        // «رئیس تأیید می‌کند»، «معاون نگاه می‌کند»: the only role of that name
        if (Word(k) is "رییس" or "معاون" or "بازرس" or "دبیر" or "خزانه" && Boundary(Word(k + 1)) && !(Word(k + 1) == "بین" && Word(k + 2) == "الملل") && _names.Where(n => n.Kind == "role" && n.Words[0] == Word(k)).Select(n => n.Name).Distinct().ToList() is [var head])
            return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Role, Name = head }, k + 1);

        // «بعدش مالی … واریز می‌کند»، «به حقوقی ارجاع می‌شود»: a unit by the one word that tells it apart
        // («پشتیبانی فناوری اطلاعات»: of that unit, not two of them)
        // («پشتیبانی فنی»، «خدمات فنی»، «پشتیبانی نرم‌افزار»: an office by both words)
        if (Word(k) is "پشتیبانی" or "خدمات" && k + 1 < at.Count && !T(at[k + 1]).Comma && Word(k + 1) is "فنی" or "نرمافزار" or "سختافزار" or "شبکه" or "سیستم" or "سامانه" or "کاربران" or "فروش" or "نرم" or "سخت" && (k == 0 || Opened(c, k - 1) || W(at[k - 1]) is "به" or "توسط" or "واحد" or "بخش" or "از"))
        {
            var past = Word(k + 1) is "نرم" or "سخت" ? k + 3 : Word(k + 1) is "سیستم" or "سامانه" && Word(k + 2) is "ها" or "های" ? k + 3 : k + 2;
            if (past <= at.Count) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Unit, Name = Raw(k, past) }, past, Guess: true);
        }
        if (ShortUnit(c, k) is { Length: 1 } help && Word(k) is "پشتیبانی" or "پشتیبان" or "خدمات" && k + 1 < at.Count && !T(at[k + 1]).Comma && (ShortUnit(c, k + 1, whose: true) ?? Named(c, k + 1, "unit")) is { } supported && supported.Name != help.Name)
            return new Hit(new PlanActor { Text = Raw(k, k + 1 + supported.Length), Kind = ActorKinds.Unit, Name = supported.Name }, k + 1 + supported.Length);
        if (ShortUnit(c, k) is { } shortUnit) return new Hit(new PlanActor { Text = Raw(k, k + shortUnit.Length), Kind = ActorKinds.Unit, Name = shortUnit.Name }, k + shortUnit.Length);

        // «احمدی تأیید می‌کند»: a family name alone, before what they do
        if (k == 0 || OnlyLeads(c, 0, k - 1))
        {
            var verb = k + 1 < at.Count && Word(k + 1) is "هم" or "نیز" or "باید" ? k + 2 : k + 1;
            if (c.HasVerb && Lexicon.Surname(Word(k)) && !Lexicon.Data.Contains(Word(k)) && !Lexicon.Jobs.Contains(Word(k)) && !Lexicon.Polite.Contains(Word(k)) && !Lexicon.Doer(Word(k)) && !Lexicon.Filler.Contains(Word(k)) && !Word(k).EndsWith("هایی", StringComparison.Ordinal)
                && (Lexicon.Approve.Contains(Word(verb)) || Lexicon.Review.Contains(Word(verb)) || Word(verb) is "امضا" or "پرداخت") && verb + 1 < at.Count && (Lexicon.Finite.Contains(Word(verb + 1)) || Lexicon.Continuous.Contains(Word(verb + 1)) || Lexicon.JoinedVerb(Word(verb + 1))))
                return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Person, Name = Raw(k, k + 1) }, k + 1);
        }

        // «بعد از امضا، صندوق وام را پرداخت می‌کند»، «انبار کالا را تحویل می‌دهد»: an office by its one word, that does something to another thing
        // («امنیت اطلاعات بررسی می‌کند»: an office by its whole name, right before what it does)
        if (_text.Starts(at[k], Lexicon.Offices, at[^1] + 1) is > 1 and var itsName && c.HasVerb && (k == 0 || Opened(c, k - 1)) && !T(at[k]).Quoted && k + itsName < at.Count && !Enumerable.Range(k + 1, itsName - 1).Any(x => T(at[x]).Comma)
            && (Lexicon.Review.Contains(Word(k + itsName)) || Lexicon.Approve.Contains(Word(k + itsName)) || Word(k + itsName) is "باید" || Active.Contains(W(at[^1])) && Begun(c, k + itsName) || Enumerable.Range(k + itsName + 1, 5).Any(x => Word(x) == "را") && Word(k + itsName) is not ("و" or "را" or "به" or "از" or "در")))
            return new Hit(new PlanActor { Text = Raw(k, k + itsName), Kind = ActorKinds.Unit, Name = Raw(k, k + itsName) }, k + itsName, Guess: true);
        // («آموزش برنامه کلاس‌ها، مدرس و تاریخ را مشخص می‌کند»)
        if (Word(k) is "اموزش" or "فروش" or "بازاریابی" or "ترابری" or "کارگزینی" or "رفاه" && c.HasVerb && (k == 0 || Opened(c, k - 1)) && !T(at[k]).Quoted && Word(k + 1) is { Length: > 2 } what && what is not ("را" or "رو") && !T(at[Math.Min(k + 1, at.Count - 1)]).Comma && Enumerable.Range(k + 2, 12).FirstOrDefault(x => Word(x) == "را", -1) is > 0 and var does1
            && does1 + 1 < at.Count && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "گردد" or "بشود") && Enumerable.Range(k + 1, does1 - k - 1).Any(x => Lexicon.Data.Contains(Word(x)))) return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Unit, Name = Raw(k, k + 1) }, k + 1, Guess: true);
        // («درخواست توسط فناوری اطلاعات تأیید می‌شود»، «تأیید تدارکات لازم است»، «پرونده به انبار ارجاع می‌شود»)
        if (_text.Starts(at[k], Lexicon.Offices, at[^1] + 1) is > 0 and var given && (given > 1 || OneWords.Contains(Word(k))) && !T(at[k]).Quoted && !T(at[k]).InParens && !Enumerable.Range(k + 1, given - 1).Any(x => T(at[x]).Comma) && !(k + given < at.Count && _text.Joined(at[k + given])) && GivenTo(c, k, k + given))
            return new Hit(new PlanActor { Text = Raw(k, k + given), Kind = ActorKinds.Unit, Name = Raw(k, k + given) }, k + given, Guess: true);
        if (OneWord(c, k) is { } office0) return office0;
        // («بیمه مبلغ خسارت را اعلام می‌کند», not «بیمه کارکنان را تمدید می‌کند»)
        if (Word(k) == "بیمه" && c.HasVerb && (k == 0 || Opened(c, k - 1)) && Lexicon.Data.Contains(Word(k + 1)) && Enumerable.Range(k + 2, 5).Any(x => Word(x) is "را" or "رو")) return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Role, Name = Raw(k, k + 1) }, k + 1, Guess: true);
        // («شعبه کارت را صادر می‌کند»، «کارت را شعبه صادر می‌کند»)
        if (Word(k) is "صندوق" or "انبار" or "بازرگانی" or "اعتبارات" or "تدارکات" or "باجه" or "شعبه" && !Lexicon.WhichUnit.Contains(Word(k + 1)) && c.HasVerb && (k == 0 || Opened(c, k - 1) || Word(k - 1) is "را" or "رو") && !T(at[k]).Quoted && Word(k + 1) is not ("را" or "رو" or "امانات" or "و" or "") && !T(at[Math.Min(k + 1, at.Count - 1)]).Comma
            && (Enumerable.Range(k + 2, 5).Any(x => Word(x) == "را") || k > 0 && Word(k - 1) is "را" or "رو" && (Lexicon.Work.Contains(Word(k + 1)) || Lexicon.WorkToo.Contains(Word(k + 1)) || Lexicon.Approve.Contains(Word(k + 1)) || Lexicon.Finite.Contains(Word(k + 1)) || Lexicon.Continuous.Contains(Word(k + 1)) || Lexicon.JoinedVerb(Word(k + 1)) || Word(k + 1) is "همان" or "باید" or "هم")))
            return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Unit, Name = Raw(k, k + 1) }, k + 1, Guess: true);

        // someone the organisation has no name for: a job word and what follows it, up to the work
        // («گروه خونی»، «گروه کالا»: what something is of, nobody)
        if (Word(k) == "گروه" && Lexicon.Grouped.Contains(Word(k + 1))) return null;
        // «واحدهای مرتبط نظر می‌دهند»، «شعبه‌ها گزارش را می‌فرستند»: several no name is said of; the person is asked
        if ((Word(k) is "واحد" or "بخش" or "اداره" or "شعبه" or "معاونت" && Word(k + 1) is "ها" or "های" || Word(k) is "واحدها" or "واحدهای" or "بخشها" or "بخشهای" or "شعبهها" or "شعبههای" or "ادارات" or "شعب") && (c.HasVerb || _labelled) && (k == 0 || Opened(c, k - 1) || Word(k - 1) == "توسط"))
        {
            var one = Word(k + 1) is "ها" or "های" ? 1 : 0;
            var past = k + 1 + one;
            while ((Word(k + one).EndsWith("های", StringComparison.Ordinal) || Word(k + one) is "ادارات" or "شعب") && past < at.Count && past < k + 5 && (Word(past) is "مرتبط" or "مربوط" or "مربوطه" or "ذی" or "نفع" or "ذینفع" or "ذیربط" or "ربط" or "مختلف" or "دیگر" or "ستادی" or "تابعه" or "سازمان" or "بانک" or "استان" or "ستاد" or "درگیر" or "استفاده" or "کننده")) past++;
            if (past < at.Count && Word(past) is not ("را" or "رو") && (past > k + 1 + one || (Word(k + one).EndsWith("ها", StringComparison.Ordinal) || Word(k + one) is "ادارات" or "شعب"))) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Group, Name = Raw(k, past) }, past, Guess: true);
        }
        // «مسئول هر آیین‌نامه پیش‌نویس تغییرات را …»: whoever is in charge of it
        if (Word(k) is "مسوول" or "متصدی" or "کارشناس" or "مدیر" && Word(k + 1) == "هر" && c.HasVerb && k + 3 < at.Count && Word(k + 2) is not ("واحد" or "بخش" or "شعبه" or "اداره" or "کدام" or "یک" or "دو" or "روز" or "هفته" or "ماه" or "سال") && !T(at[k + 2]).Comma && (k == 0 || Opened(c, k - 1)))
        {
            var past = k + 3;
            while (past < at.Count && T(at[past - 1]).End is var ends && ends < _text.Source.Length && _text.Source[ends] == '\u200c') past++;
            if (past < at.Count && Word(past) is not ("را" or "رو" or "و")) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Role, Name = Raw(k, k + 1) + " " + Raw(k + 2, past) }, past, Guess: true);
        }
        // «شرکت نام ذی‌نفع، مبلغ و تاریخ را ثبت می‌کند»: a customer that is a company
        if (Word(k) == "شرکت" && c.HasVerb && (k == 0 || T(at[k]).Colon || Opened(c, k - 1)) && k + 2 < at.Count && Lexicon.Data.Contains(Word(k + 1)) && !T(at[k + 1]).Comma && at.Any(i => Lexicon.Enter.Contains(W(i)) || W(i) is "پیوست" or "ضمیمه"))
            return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.Initiator }, k + 1);
        // («شرکت سازنده تعمیر می‌کند»: nobody of the organisation; the person is asked who sees to it)
        if (Word(k) == "شرکت" && c.HasVerb && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "بشود" or "گردد" or "میگردد" or "شده" or "است" or "باشد") && (k == 0 || Opened(c, k - 1)) && k + 2 < at.Count && Word(k + 1) is "سازنده" or "بیمه" or "پیمانکار" or "مجری" or "فروشنده" or "خدماتی" or "سرویس" or "تعمیرات" or "خدمات" or "تامین" or "مشاور" or "پشتیبان" or "پشتیبانی" or "حمل" or "طرف" or "نصاب" or "پیک")
        {
            var past = Word(k + 1) == "طرف" && Word(k + 2) == "قرارداد" ? k + 3 : Word(k + 1) == "حمل" && Word(k + 2) == "و" ? k + 4 : k + 2;
            if (past < at.Count && Word(past) is not ("را" or "رو")) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Role, Name = Raw(k, past) }, past, Guess: true);
        }
        // («اعتراض به شرکت پشتیبان پایانه‌ها می‌رود»، «توسط شرکت بیمه بررسی می‌شود»: theirs to do as well)
        if (Word(k) is "شرکت" or "موسسه" or "سازمان" or "نمایندگی" && c.HasVerb && k > 0 && Word(k - 1) is "به" or "نزد" or "پیش" or "توسط" && !T(at[k]).Quoted && !T(at[k]).InParens)
        {
            var past = k + 1;
            while (past < at.Count && past - k <= 4 && !T(at[past]).Comma && !Boundary(Word(past)) && Word(past) is not ("را" or "رو" or "و" or "تا" or "که" or "ارسال" or "فرستاده" or "سپرده" or "داده" or "تحویل") && !Lexicon.Route.Contains(Word(past)) && !Lexicon.Work.Contains(Word(past)) && !Lexicon.Approve.Contains(Word(past)) && !Lexicon.Review.Contains(Word(past)) && !Lexicon.Continuous.Contains(Word(past)) && !Lexicon.Finite.Contains(Word(past)) && !Lexicon.JoinedVerb(Word(past))) past++;
            if (past > k + 1 && past < at.Count && GivenTo(c, k, past)) return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Role, Name = Raw(k, past) }, past, Guess: true);
        }
        // («مرکز عملیات متمرکز | دستور را اجرا می‌کند»، «به مرکز تماس ارجاع می‌شود»: an office, not «مرکز هزینه» or «مرکز شهر»)
        if (Word(k) == "مرکز" && Named(c, k, "unit") is null && k + 1 < at.Count && Word(k + 1) is not ("هزینه" or "شهر" or "استان" or "کشور" or "خرید" or "را" or "رو" or "و" or "یا" or "به" or "از" or "با" or "در" or "می") && !T(at[k + 1]).Comma && !T(at[k]).Quoted && !T(at[k]).InParens && (c.HasVerb || _labelled)
            && (k == 0 || Opened(c, k - 1) || Word(k - 1) is "به" or "نزد" or "پیش" or "توسط" or "با" or "را" or "رو" or "همان"))
        {
            var past = k + 2;
            // (the word right before «را» is what is worked on)
            while (past < at.Count && past < k + 4 && !T(at[past]).Comma && !T(at[past]).Opens && !T(at[past]).Number && !Boundary(Word(past)) && Word(past + 1) is not ("را" or "رو") && !Lexicon.Data.Contains(Word(past)) && !Lexicon.Things.Contains(Word(past)) && !Lexicon.Goods.Contains(Word(past))
                && !Lexicon.Work.Contains(Word(past)) && !Lexicon.WorkToo.Contains(Word(past)) && !Lexicon.Finite.Contains(Word(past)) && !Lexicon.Continuous.Contains(Word(past)) && !Lexicon.JoinedVerb(Word(past)) && !_text.Durations.Any(d => d.From == at[past] || d.From == at[past] + 1) && Word(past) is not ("ظرف" or "حداکثر" or "هم" or "نیز" or "باید" or "فقط" or "همان" or "را" or "رو" or "است" or "ارجاع")) past++;
            return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Unit, Name = Raw(k, past) }, past);
        }
        // «به تأمین‌کننده ایمیل می‌شود»، «تأمین‌کننده کالا را تحویل می‌دهد»
        if (Word(k) == "تامین" && Word(k + 1) == "کننده" && _text.Joined(at[k + 1]) && c.HasVerb && (k == 0 || Opened(c, k - 1) || Word(k - 1) is "به" or "توسط" or "برای") && Word(k + 2) is not ("را" or "رو" or "و" or "یا" or "") && !T(at[k + 1]).Comma)
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Role, Name = Raw(k, k + 2) }, k + 2, Guess: true);
        // «مسئول اقدام | کار را انجام می‌دهد»: whoever is to do it, by what they are called on such a form
        if (Word(k) == "مسوول" && Word(k + 1) is "اقدام" or "پیگیری" or "اجرا" or "رسیدگی" or "بازدید" or "ارزیابی" or "کارشناسی" or "بازرسی" or "ممیزی" or "تعمیر" or "نصب" && k + 2 < at.Count && !T(at[k + 1]).Comma && !T(at[k + 2]).Comma && Word(k + 2) is not ("را" or "رو" or "به" or "و" or "ان" or "این") && !Lexicon.Continuous.Contains(Word(k + 2)) && !Lexicon.Finite.Contains(Word(k + 2)) && !Lexicon.JoinedVerb(Word(k + 2)))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.Role, Name = Raw(k, k + 2) }, k + 2, Guess: true);
        // «قائم‌مقام مدیرعامل»، «آتش‌نشان»: a calling of two words
        if (Lexicon.Twofold(Word(k), Word(k + 1)) is > 0 and var twofold && !T(at[k + 1]).Comma)
        {
            var past = Whose(c, k + twofold) is > 0 and var boss0 ? boss0 : k + twofold;
            return new Hit(new PlanActor { Text = Raw(k, past), Kind = ActorKinds.Role, Name = Raw(k, past) }, past, Guess: true);
        }
        if (((Lexicon.Jobs.Contains(Word(k)) || Lexicon.Chiefs.Contains(Word(k))) && Word(k + 1) is not ("انجا" or "همانجا")
             // «پرونده را بایگانی می‌کند»: the work, not the office
             && !(Lexicon.Work.Contains(Word(k)) && k > 0 && (Word(k + 1).Length == 0 || Lexicon.Finite.Contains(Word(k + 1)) || Lexicon.Continuous.Contains(Word(k + 1)) || Lexicon.JoinedVerb(Word(k + 1))))) || ((Lexicon.Doer(Word(k)) || Word(k) is "دکتر" or "مهندس" && Lexicon.Fields.Contains(Word(k + 1))) && (k == 0 || Opened(c, k - 1) || W(at[k - 1]) is "توسط" or "به" || W(at[k - 1]) == "برای" && Sent(c, k + 1) || W(at[k - 1]) == "با" && Word(Lexicon.Seconds.Contains(Word(k)) && Whose(c, k + 1) is > 0 and var theirBoss ? theirBoss : k + 1) is "است" or "هست" or "باشد" or "میباشد" || Lexicon.Approve.Contains(W(at[k - 1])) || W(at[k - 1]) == "امضای" || W(at[k - 1]) is "برای" or "نزد" && Lexicon.Calling(Word(k)) && at.Any(i => Lexicon.Inform.Contains(W(i)) || Lexicon.Route.Contains(W(i)) || Lexicon.Sends.Contains(W(i)))
                 // («مدیر مالی و مدیرعامل تأیید می‌کنند»، «دو داور آن را …»)
                 || Lexicon.Seconds.Contains(Word(k)) && k > 1 && W(at[k - 1]) is "را" or "رو" && c.HasVerb && Whose(c, k + 1) is > 0 and var ofWhom && Does(ofWhom)
                 || (Lexicon.Calling(Word(k)) || Lexicon.Doer(Word(k))) && k > 1 && W(at[k - 1]) is "را" or "رو" && c.HasVerb && Word(k + 1) is not ("معرفی" or "انتخاب" or "تعیین" or "منصوب" or "خود") && Does(k + 1)
                 || Lexicon.Calling(Word(k)) && (Led(c, k) || W(at[k - 1]) is "و" or "یا" && k > 1 && !T(at[k - 1]).Comma && c.HasVerb || T(at[k - 1]).Number && (k == 1 || Opened(c, k - 2)) || W(at[k - 1]) is "دو" or "سه" && (k == 1 || Opened(c, k - 2))))))
        {
            // a short form of a name the text says in full («دبیر کمیته» for «دبیر کمیته اعتباری»)
            if (Short(c, k) is { } full) return new Hit(new PlanActor { Text = Raw(k, k + full.Length), Kind = full.Kind == "role" ? ActorKinds.Role : full.Kind == "group" ? ActorKinds.Group : ActorKinds.Unit, Name = full.Name }, k + full.Length);
            var j = k + 1;
            // «کمیته خرید»، «امور پرداخت»: the word after such a head is its name, whatever it means alone
            // («کمیته | تأیید می‌کند»)
            if (Word(k) is "کمیته" or "کمیسیون" or "هیات" or "شورا" or "شورای" or "کارگروه" or "گروه" or "تیم" or "امور" or "اداره" or "واحد" or "بخش" or "دایره" or "دفتر" && j < at.Count && !(j + 1 < at.Count && !Goes(c, j + 1) && (Lexicon.Continuous.Contains(Word(j + 1)) || Lexicon.Finite.Contains(Word(j + 1)) || Lexicon.JoinedVerb(Word(j + 1)))) && (Lexicon.Work.Contains(Word(j)) && !(Word(j) == "تصمیم" && j + 1 < at.Count && T(at[j + 1]).Opens) || Lexicon.Data.Contains(Word(j)) && (Word(k) is "کمیته" or "کمیسیون" or "شورا" or "شورای" or "کارگروه" || Word(j) == "بودجه") && Word(j + 1) is not ("را" or "رو")
                // («کمیته | مبلغ پاداش را تعیین می‌کند»)
                && !(Word(j) is "مبلغ" or "تاریخ" or "زمان" or "نتیجه" or "نظر" or "رای" or "سقف" or "امتیاز" or "تعداد" or "میزان" or "مدت" or "درصد" or "دلیل" or "علت" or "پاسخ" or "تصمیم" or "شماره" or "شرح" or "وضعیت" && Enumerable.Range(j + 1, 6).Any(x => Word(x) is "را" or "رو"))) && !T(at[j]).Comma)
            {
                j++;
                // («کمیته پیشنهادها»)
                if (j < at.Count && Word(j) == "ها" && !T(at[j]).Comma && Word(j + 1) is not ("را" or "رو")) j++;
            }
            // «کارشناس رسیدگی به شکایات»، «اداره مبارزه با پولشویی»
            if (Word(k + 1) is "رسیدگی" or "مبارزه" or "ارتباط" or "پاسخگویی" or "نظارت" or "صیانت" && Word(k + 2) is "به" or "با" or "بر" && k + 3 < at.Count && !T(at[k + 1]).Comma && !Boundary(Word(k + 3)) && Word(k + 4) is not ("را" or "انجام")) j = k + 4;
            // «واحد حقوق و دستمزد»، «دایره روابط عمومی»
            else if (Word(k) is "اداره" or "واحد" or "بخش" or "دایره" or "دفتر" or "تیم" or "گروه" && k + 1 < at.Count && _text.Starts(at[k + 1], Lexicon.Offices) is > 1 and var office && k + 1 + office <= at.Count && Word(k + 1 + office) is not ("را" or "رو")) j = k + 1 + office;
            // «رئیس اداره ارتباط با مشتریان»، «کارشناس واحد حقوق و دستمزد»: an office of several words, by whoever is of it
            var ofOffice = Word(k + 1) is "اداره" or "واحد" or "بخش" or "دایره" or "دفتر" or "گروه" && k + 2 < at.Count && !T(at[k + 1]).Comma && !T(at[k + 2]).Comma && _text.Starts(at[k + 2], Lexicon.Offices) is > 1 and var whole0 && k + 2 + whole0 <= at.Count && Word(k + 2 + whole0) is not ("را" or "رو") ? k + 2 + whole0 : 0;
            var titled = j;
            (string Name, int Length)? where = null;
            var whoStarted = false;
            var post = Post(c, k);
            if (titled > k + 2 && Word(k) is "اداره" or "واحد" or "بخش" or "دایره" or "دفتر" or "تیم" or "گروه" && _text.Starts(at[k + 1], Lexicon.Offices) > 1) post = titled;
            if (post == 0) post = Office(c, k);
            if (ofOffice > 0 && Named(c, k + 1, "unit") is null) post = ofOffice;
            // («نگهبانی | کارت مهمان را تحویل می‌دهد»: a calling is whole by itself, but for where)
            // («حسابداری | کسر از حقوق را فعال می‌کند»)
            if (post == 0 && (!Lexicon.Jobs.Contains(Word(k)) || Word(k) is "حسابداری" or "دبیرخانه" or "بایگانی" or "کارگزینی" or "حراست" or "نگهبانی") && !Lexicon.TitleHeads.Contains(Word(k)) && k + 1 < at.Count && !Lexicon.Fields.Contains(Word(k + 1)) && _text.Starts(at[k + 1], Lexicon.Offices) == 0 && Applicant(c, k + 1) == 0 && Named(c, k + 1, "unit") is null && Word(k + 1) is not ("گرافیک" or "صنعتی" or "داخلی" or "ارشد" or "اصلی")) post = k + 1;
            // («بعد از امضای مدیرعامل | دبیرخانه شماره قرارداد را ثبت می‌کند»: he is who he is without more)
            if (post == 0 && Lexicon.Chiefs.Contains(Word(k)) && k + 1 < at.Count && Word(k + 1) is not ("بانک" or "شرکت" or "سازمان" or "موسسه" or "گروه" or "هلدینگ") && !Lexicon.Fields.Contains(Word(k + 1))) post = k + 1;
            // «منشی مدیرعامل»
            if (Lexicon.Seconds.Contains(Word(k)) && Whose(c, k + 1) is > 0 and var boss) post = boss;
            if (post > 0)
            {
                j = post;
                if (j < at.Count && !T(at[j]).Comma && Named(c, j, "unit") is { } its && Word(j + its.Length) is not ("را" or "رو")) { where = its; j += its.Length; }
            }
            while (post == 0 && j < at.Count && j < k + 5 && !Tabled(c, j) && LabelReader.Papers(_text, at.GetRange(j, at.Count - j)) is null && !(Word(j) is "دو" or "سه" or "چهار" or "چند" && Lexicon.Calling(Word(j + 1)))
                // («واحد آموزش | خودش ثبت‌نام می‌کند»)
                && Word(j) is not ("خود" or "خودش" or "خودشان" or "خودشون") && !T(at[j]).Comma && !T(at[j]).Opens && !T(at[j]).Colon && !T(at[j]).Number && !_text.Durations.Any(d => d.From == at[j]) && (Applicant(c, j) > 0 || Word(j - 1) == "مرکز" && Word(j) is "تماس" or "پایش" or "پاسخگویی" or "کنترل" || (!Boundary(Word(j)) && !Lexicon.Data.Contains(Word(j)) && !Lexicon.Paired(Word(j), Word(j + 1))))
                // («دبیر | جمع‌بندی را می‌نویسد»: what is worked on, one word in two)
                && !(_text.Joined(at[j]) == false && j + 2 < at.Count && _text.Joined(at[j + 1]) && Word(j + 2) is "را" or "رو" && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                // («حسابرس داخلی | صندوق شعبه را بازرسی می‌کند»: a word that ends a title)
                && !(j == k + 2 && Word(j - 1) is "داخلی" or "ارشد" or "مستقل" or "مقیم" && Enumerable.Range(j + 1, 4).Any(x => Word(x) is "را" or "رو") && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                // («متصدی | احراز هویت می‌کند»: a piece of work of two words)
                && !(Word(j) is "احراز" or "اعتبار" or "صحت" or "ثبت" or "نامه" && Word(j + 1) is "هویت" or "سنجی" or "نام" or "نگاری" && (Lexicon.Continuous.Contains(Word(j + 2)) || Lexicon.Finite.Contains(Word(j + 2)) || Lexicon.JoinedVerb(Word(j + 2))))
                // («تکنسین | تعمیر می‌کند»: the work)
                && !(j == k + 1 && !Goes(c, j + 1) && (Lexicon.Work.Contains(Word(j)) || Lexicon.WorkToo.Contains(Word(j))) && (Lexicon.Continuous.Contains(Word(j + 1)) || Word(j + 1) is "کند" or "کنند" or "کنه" or "کنن" or "نماید" or "میکند" or "میکنند" or "میکنه"))
                // («کارشناس | دقت می‌کند که …»: what is before «کردن» is its noun)
                && !(j == k + 1 && _text.Starts(at[j], Lexicon.Offices) == 0 && _text.Starts(at[j], Lexicon.OfficeWords) == 0 && !Lexicon.Fields.Contains(Word(j)) && (Word(j + 1) == "می" ? Word(j + 2) : Word(j + 1)) is "کند" or "کنند" or "کنه" or "کنن" or "نماید" or "نمایند" or "میکند" or "میکنند" or "میکنه" or "میکنن" && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                && !(j > k + 1 && (Lexicon.Qualities.Contains(Word(j)) || Word(j) is "جلسه" or "نشست"))
                // («بایگان | آمار ماهانه را ثبت می‌کند»، «بازرس | صلاحیت شرکت را …»: whole by one word, but «حسابرس داخلی …»، «ارزیاب املاک …»)
                && !(j == k + 1 && c.HasVerb && (Lexicon.Professions.Contains(Word(k)) || Word(k) is "بازرس" or "تکنسین") && !(Word(j).EndsWith('ی') && !Named0.Contains(Word(j))) && _text.Starts(at[j], Lexicon.Offices) == 0 && _text.Starts(at[j], Lexicon.OfficeWords) == 0 && !Lexicon.Fields.Contains(Word(j))
                    && Word(j) is not ("شعبه" or "ستاد" or "ارشد" or "کل" or "بانک" or "معتمد" or "اول" or "دوم" or "سوم" or "شیفت" or "مستقل" or "ویژه" or "جدید" or "مقیم") && Enumerable.Range(j + 1, 5).Any(x => Word(x) is "را" or "رو") && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                // («بازرس | تطبیق مدارک با اصل را انجام می‌دهد»: the work)
                && !(j == k + 1 && Word(k) is "بازرس" or "تکنسین" && Doing(c, j) == j)
                // («اداره حقوقی | مجوز صادر می‌کند»، «امور شعب | بلیت تهیه می‌کند»)
                && !(j > k + 1 && Word(j + 1) is "صادر" or "تهیه" or "برگزار" or "تنظیم" or "دریافت" && (Lexicon.Continuous.Contains(Word(j + 2)) || Lexicon.Finite.Contains(Word(j + 2)) || Lexicon.JoinedVerb(Word(j + 2))) && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                // («بایگان | نسخه تهیه می‌کند»، «بازرس | جلسه برگزار می‌کند»: what is made, said without «را»)
                && !(j == k + 1 && (Lexicon.Professions.Contains(Word(k)) || Word(k) is "بازرس" or "تکنسین" || !Lexicon.Jobs.Contains(Word(k)) && Lexicon.Doer(Word(k))) && (Lexicon.Goods.Contains(Word(j)) || Lexicon.Data.Contains(Word(j)) || Lexicon.Things.Contains(Word(j)) || Word(j) is "جلسه" or "نشست" or "مناقصه" or "مزایده" or "دوره" or "نسخه" or "مجوز" or "نامه" or "تاییدیه" or "قبض" or "بلیت" or "بلیط") && (Lexicon.Work.Contains(Word(j + 1)) || Lexicon.WorkToo.Contains(Word(j + 1)) || Word(j + 1) is "برگزار" or "صادر") && (Lexicon.Continuous.Contains(Word(j + 2)) || Lexicon.Finite.Contains(Word(j + 2)) || Lexicon.JoinedVerb(Word(j + 2))))
                // («کارشناس املاک | اسکن قرارداد امضاشده را بارگذاری می‌کند»: a copy of a paper)
                && !(j > k + 1 && Word(j) is "اسکن" or "کپی" or "رونوشت" or "فتوکپی" && Enumerable.Range(j + 1, 6).Any(x => Word(x) is "را" or "رو"))
                // («تحویلدار | اصالت چک را …»، «مسئول رستوران | کیفیت غذا را …»، «خزانه‌دار | اسکناس‌های فرسوده را …»: what is worked on)
                && !(Lexicon.Aspects.Contains(Word(j)) && j > k + 1 && j + 1 < at.Count && T(at[j + 1]).Comma)
                && !((Lexicon.Aspects.Contains(Word(j)) && Word(j + 1) is not ("را" or "رو") || Word(j + 1) == "های" && (j > k + 1 || Lexicon.Calling(Word(k)) || Lexicon.Doer(Word(k)))) && Enumerable.Range(j + 1, 6).Any(x => Word(x) is "را" or "رو") && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو"))
                // («در کمیته پیشنهادها | مطرح می‌شود»)
                && !(j > k + 1 && Word(j) is "مطرح" or "طرح" && (Lexicon.Continuous.Contains(Word(j + 1)) || Lexicon.Finite.Contains(Word(j + 1)) || Lexicon.JoinedVerb(Word(j + 1))))
                // («اعضا | حضور خود را اعلام می‌کنند»: theirs)
                && !(Word(j + 1) is "خود" or "خودش" or "خودشان" or "خویش" && Word(j + 2) is "را" or "رو" or "به" or "در")
                // («تحویلدار | رفع خرابی را تأیید می‌کند»: what is approved is work)
                && !(c.HasVerb && Lexicon.WorkToo.Contains(Word(j)) && Word(k) is not ("اداره" or "واحد" or "بخش" or "دایره" or "کمیته" or "کمیسیون" or "گروه" or "تیم" or "امور" or "دفتر" or "مرکز") && _text.Starts(at[j], Lexicon.OfficeWords) == 0 && Enumerable.Range(j + 1, j == k + 1 ? 6 : 3).Any(x => Word(x) is "را" or "رو"))
                // («کارشناس فلان | غربال می‌کند»: the noun of the verb)
                // («پرونده به اداره عملیات ارزی | می‌رود»: that verb has none)
                && !(j > k + 1 && (Lexicon.Continuous.Contains(Word(j + 1)) && !Goes(c, j + 1) && Word(j + 2) is not ("رود" or "روند" or "رسد" or "رسند" or "اید") || Word(j + 1) is "کند" or "کنند" or "کنه" or "کنن" or "نماید" or "نمایند" or "میکند" or "میکنند" or "میکنه")))
            {
                if (Applicant(c, j) is > 0 and var said)
                {
                    // («پزشک بانک | سلامت کارمند را»: whose health it is)
                    // («اداره کارگزینی | دسترسی کاربر را فعال می‌کند»)
                    if (j > k + 1 && Word(j + said) == "را") { j = Math.Max(k + 1, j - 2 > k && Word(j - 1).EndsWith('ی') && !Named0.Contains(Word(j - 1)) ? j - 2 : j - 1); break; }
                    j += said;
                    whoStarted = true;
                    break;
                }
                // «کارشناس اداره بازرسی یافتهٔ …»: the unit ends who it is
                if (Named(c, j, "unit") is { } unitHere) { where = unitHere; j += unitHere.Length; break; }
                // «کم‌کارترین کارشناس گروه کارشناسان حقوقی»: one of the group
                if (Word(j) is "گروه" or "تیم" && (Named(c, j, "group") is { } theirs ? (theirs.Name, Next: j + theirs.Length) : Named(c, j + 1, "group") is { } those ? (those.Name, Next: j + 1 + those.Length) : ((string Name, int Next)?)null) is { } members)
                    return new Hit(new PlanActor { Text = Raw(k, members.Next), Kind = ActorKinds.Group, Name = members.Name }, members.Next);
                // («کارشناس | گواهی پزشک و دلیل غیبت را پیوست می‌کند»)
                if (c.HasVerb && Lexicon.Paper(Word(j), Word(j + 1)) && Enumerable.Range(j + 1, Math.Max(0, at.Count - j - 1)).Any(x => Word(x) is "را" or "رو")) break;
                // «کارشناس شعبه اطلاعات چک …» — but «کارشناس فناوری اطلاعات»
                if (Lexicon.Inform.Contains(Word(j))) break;
                // («دبیر کمیته | تکراری بودن پیشنهاد را بررسی می‌کند»)
                if (j > k + 1 && Word(j + 1) is "بودن" or "نبودن") break;
                if (Word(j) == "صورت" && Word(j + 1) is "جلسه" or "حساب" or "وضعیت" or "مجلس" or "مغایرت") break;
                if (Lexicon.Things.Any(t => ProcessText.SameWord(t, Word(j))) && Word(j - 1) is not ("فناوری" or "امنیت" or "امور" or "بانک" or "مرکز") && !(Word(j - 1) is "کمیته" or "کمیسیون" or "شورا" or "شورای" or "هیات" && Word(j + 1) is not ("را" or "رو"))) break;
                j++;
            }
            // «متصدی شعبه کارت را …»: the word right before «را» is what is worked on; «اداره حراست صلاحیت شرکت را …»: an office's
            // name is the word after its head
            if (post > 0) { }
            // «کمیسیون معاملات | پاکت‌ها را باز می‌کند»: what is worked on
            else if (Word(j) is "را" or "رو" && Word(j - 1) is "ها" or "های" or "هایی" && j - k >= 3) j -= 2;
            else if (Word(k) is "اداره" or "واحد" or "بخش" or "دایره" && j - k >= 3 && Word(k + 1) is not ("روابط" or "امور") && Enumerable.Range(j, Math.Max(0, Math.Min(at.Count, j + 3) - j)).Any(x => Word(x) == "را")) j = titled == k + 4 ? titled
                // («اداره عملیات ارزی | مدارک را …»: of what kind it is)
                : k + 3 < j + 1 && Word(k + 2).EndsWith('ی') && _text.Starts(at[k + 2], Lexicon.Offices) == 1 ? k + 3 : k + 2;
            // («کارشناس | کارت اعتباری را صادر می‌کند»)
            // («مسئول سالن | تداخل زمانی را بررسی می‌کند»: a quality is of the thing before it)
            else if (j - k >= 3 && Word(j) is "را" or "رو") j = Word(k) == "کارشناس" && _text.Starts(at[k + 1], Lexicon.OfficeWords) > 0 ? k + 1 : j - k >= 4 && Word(j - 1) is "زمانی" or "مالی" or "فنی" or "اولیه" or "نهایی" or "اصلی" or "قبلی" or "فعلی" or "جدید" or "کلی" or "احتمالی" or "ظاهری" or "ایمنی" or "روزانه" or "ماهانه" ? j - 2 : j - 1;
            // («گرافیست | طرح‌ها را بارگذاری می‌کند»)
            else if (j - k == 3 && Word(j) is "را" or "رو" && Word(k + 2) is "ها" or "های" && c.HasVerb && (Lexicon.Professions.Contains(Word(k)) || !Lexicon.Jobs.Contains(Word(k)) && Lexicon.Doer(Word(k)))) j = k + 1;
            // «انباردار | کالا را تحویل می‌گیرد»، «کارشناس | کالا را …»: he is who he is without it
            else if (j - k == 2 && Word(j) is "را" or "رو" && c.HasVerb && (!Lexicon.Jobs.Contains(Word(k)) && Lexicon.Doer(Word(k)) || Word(k) is "کارشناس" || Lexicon.Professions.Contains(Word(k)) || Word(k) is "متصدی" or "بازرس" or "تکنسین" or "مسوول" && (k == 0 || Opened(c, k - 1)) && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "گردد" or "بشود" or "میشه"))
                // («ارزیاب ساختمان را بازدید می‌کند»: nobody else does it)
                && (!Lexicon.Fields.Contains(Word(k + 1)) || Word(k + 1) is "ساختمان" or "پروژه" or "شبکه" or "کارگاه" or "سالن" or "سایت" or "انبار" or "دوره" or "کلاس" or "درس" && (k == 0 || Opened(c, k - 1)) && Active.Contains(Word(at.Count - 1))) && _text.Starts(at[k + 1], Lexicon.Offices) == 0 && !c.At.Any(i => W(i) is "مطلع" or "خبر" or "باخبر" or "خبردار" or "جریان")) j--;
            // «کمیته | وام را تأیید می‌کند»، «کمیسیون | برنده را انتخاب می‌کند»: nobody else does it
            else if (j - k == 2 && Word(j) is "را" or "رو" && c.HasVerb && Word(k) is "کمیته" or "کمیسیون" or "هیات" or "هییت" or "شورا" or "کارگروه" && (k == 0 || Opened(c, k - 1)) && !Lexicon.Fields.Contains(Word(k + 1)) && Word(k + 1) is not ("مدیره" or "عامل" or "امنا" or "علمی")
                && W(at[^1]) is not ("شود" or "شوند" or "میشود" or "گردد" or "بشود" or "میشه" or "بشه") && !at.Skip(j + 1).Any(i => W(i) is "تشکیل" or "منحل" or "معرفی" or "برگزار")) j = k + 1;
            // «شعبه | کارت جدید صادر می‌کند»: what it makes
            else if (Word(k) == "شعبه" && j - k >= 2 && (Lexicon.Goods.Contains(Word(k + 1)) || Lexicon.Things.Contains(Word(k + 1)))) j = k + 1;
            // «کارشناس تدارکات | بلیت و هتل را رزرو می‌کند»
            else if (j - k >= 3 && Word(j) == "و" && Enumerable.Range(j + 1, 4).FirstOrDefault(x => Word(x) == "را", -1) is > 0 and var object0 && !Enumerable.Range(j + 1, object0 - j - 1).Any(x => Lexicon.Jobs.Contains(Word(x)) || Lexicon.Finite.Contains(Word(x)) || Word(x) == "و" && x != j)) j--;
            // «کمیته خرید (گروه کارپردازان)»: the name in parentheses is who it is
            if (j < at.Count && T(at[j]).Opens)
                for (var p = j; p < at.Count && T(at[p]).InParens; p++)
                    if (Named(c, p, "group") is { } inside) return new Hit(new PlanActor { Text = Raw(k, j), Kind = ActorKinds.Group, Name = inside.Name }, p + inside.Length);
            // «پشتیبان سطح یک»، «کارشناس رده ۲»: one title, not a level of something
            if (j + 1 < at.Count && Word(j) is "سطح" or "رده" or "لایه" && !T(at[j]).Comma && (T(at[j + 1]).Number || Word(j + 1) is "یک" or "دو" or "سه" or "اول" or "دوم" or "سوم") && Word(j + 2) is not ("را" or "رو" or "تا" or "و" or "یا" or "سطح")) j += 2;
            // («نگهبان همان طبقه | شماره آسانسور را ثبت می‌کند»: whose they are)
            var beside = j + 2 < at.Count && Word(j) is "همان" or "ان" or "این" && !T(at[j]).Comma && Word(j + 1) is "طبقه" or "شعبه" or "واحد" or "بخش" or "اداره" or "ساختمان" or "منطقه" or "پروژه" or "محل" && Word(j + 2) is not ("را" or "رو") ? j + 2 : j;
            var text = Raw(k, j);
            var words = ComposerText.Words(text).Select(Lexicon.Read).ToArray();
            var actor = new PlanActor { Text = text, Kind = words[0] is "اعضا" or "اعضای" or "گروه" or "تیم" or "کمیته" or "کمیسیون" or "هیات" or "هییت" or "شورا" or "شورای" or "کارگروه" ? ActorKinds.Group : words[0] is "اداره" or "واحد" or "بخش" or "دایره" or "امور" or "دفتر" or "مدیریت" or "سرپرستی" or "دبیرخانه" or "روابط" or "حراست" or "کارگزینی" or "حسابداری" or "بایگانی" or "پشتیبانی" or "انبار" or "انفورماتیک" || (words[0] == "خزانه" && !(words.Length > 1 && words[1] == "دار")) ? ActorKinds.Unit : ActorKinds.Role, Name = text };
            // («مدیر | سفر کارمند را تأیید می‌کند»)
            if (words is ["مدیر"] && actor.Kind == ActorKinds.Role && !whoStarted) return new Hit(new PlanActor { Text = text, Kind = ActorKinds.InitiatorManager }, j);
            // «کارشناس درخواست‌کننده»: whoever started, by their job
            if (whoStarted) { actor.Kind = ActorKinds.Initiator; actor.Name = null; return new Hit(actor, j); }
            if (where is { } w0 && actor.Kind == ActorKinds.Role) { actor.Unit = w0.Name; actor.Name = Raw(k, j - w0.Length); }
            // «متصدی شعبه»: of the branch the case is in
            else if (actor.Kind == ActorKinds.Role && words.Length >= 2 && words[^1] == "شعبه" && j - k >= 2) { actor.Unit = "شعبه"; actor.Name = Raw(k, j - 1); }
            return new Hit(actor, beside, Guess: true);
        }
        return null;
    }

    /// <summary>Where the title of whoever somebody works for ends («قائم‌مقام | مدیرعامل»، «منشی | مدیر مالی»), or 0. What «را» follows is no part of it.</summary>
    private int Whose(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        if (k >= at.Count || T(at[k]).Comma || T(at[k]).Opens || T(at[k]).Colon) return 0;
        var next = Word(k) is "بانک" or "شرکت" or "سازمان" ? k + 1
            : (Lexicon.TitleHeads.Contains(Word(k)) || Lexicon.Chiefs.Contains(Word(k)) || Word(k) is "هیات" or "هییت") && ReadAt(c, k) is { } boss ? boss.Next : 0;
        // («مرحله دوم: تأیید منشی مدیرعامل»)
        if (next == at.Count && !c.HasVerb) return next;
        return next == 0 || next >= at.Count || Word(next) is "را" or "رو" ? 0 : next;
    }

    /// <summary>What is measured begins at this word («رضایت مشتری (۱ تا ۵) را …»).</summary>
    private bool Scaled(Clause c, int j)
    {
        if (j >= c.At.Count || W(c.At[j]) is not ("رضایت" or "امتیاز" or "نمره" or "کیفیت" or "میزان" or "سطح" or "درجه" or "عملکرد" or "شدت" or "رتبه")) return false;
        for (var opens = j + 1; opens < c.At.Count && opens <= j + 3; opens++)
            if (T(c.At[opens]).Opens) return c.At.Skip(opens).TakeWhile(i => T(i).InParens).ToList() is { Count: 3 } scale && W(scale[1]) == "تا" && T(scale[0]).Number && T(scale[2]).Number;
            else if (T(c.At[opens]).Comma || W(c.At[opens]) is "و" or "را" or "رو" or "به" or "از") return false;
        return false;
    }

    private static bool ListHead(string w) => w is "فهرست" or "لیست" or "ریز" or "جدول" or "اقلام";

    /// <summary>A table that is filled in begins at this word of the clause («جدول هزینه‌ها (تاریخ، شرح، مبلغ) را …»).</summary>
    private bool Tabled(Clause c, int j)
    {
        var at = c.At;
        if (j >= at.Count || T(at[j]).Opens) return false;
        for (var opens = j + 1; opens < at.Count && opens <= j + 5; opens++)
            // («امین | اموال فهرست وسایل (…) را …»: the list begins with its own word)
            if (T(at[opens]).Opens) return (ListHead(W(at[j])) || !Enumerable.Range(j + 1, opens - j - 1).Any(i => ListHead(W(at[i])))) && LabelReader.Tabled(_text, at, j, opens);
            else if (T(at[opens]).Comma || W(at[opens]) is "و" or "را" or "رو" or "به" or "از") return false;
        return false;
    }

    /// <summary>
    /// Where a title the directory does not know ends, by the office it is of («کارشناس خرید»، «مسئول پرداخت»، «مدیر روابط عمومی»), or 0. A word that
    /// is work or a thing as well («خرید»، «کارت») is the office after a head that is nothing without one («مسئول …»), and after «کارشناس» where
    /// something else is worked on («کارشناس خرید | سه پیش‌فاکتور می‌گیرد»).
    /// </summary>
    private int Post(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        // («کارشناس | اقلام (نام کالا، تعداد، قیمت) را …»)
        if (Tabled(c, k + 1)) return 0;
        // («بازرس | تطبیق مدارک با اصل را انجام می‌دهد»)
        if (Word(k) is "بازرس" or "تکنسین" or "کارشناس" or "ناظر" or "مامور" && Doing(c, k + 1) == k + 1) return k + 1;
        // («کارشناس | رضایت (۱ تا ۵) را ثبت می‌کند»: what is measured there is no office)
        if (Lexicon.TitleHeads.Contains(Word(k)) && Scaled(c, k + 1)) return k + 1;
        // («متصدی | خرابی دستگاه را ثبت می‌کند»: what is wrong is no office)
        if (Word(k + 1) is "خرابی" or "مشکل" or "مشکلات" or "ایراد" or "ایرادات" or "نقص" or "حادثه" or "مغایرت" or "اختلال" or "کمبود" && Lexicon.TitleHeads.Contains(Word(k)) && k + 2 < at.Count && !_text.Joined(at[k + 2]) && Enumerable.Range(k + 2, 4).Any(j => Word(j) is "را" or "رو")) return k + 1;
        // («بازرس | آمار ماهانه را ثبت می‌کند»)
        if (Word(k) is "بازرس" or "تکنسین" or "ناظر" or "مامور" && Word(k + 2) is "روزانه" or "هفتگی" or "ماهانه" or "فصلی" or "سالانه" && Word(k + 3) is "را" or "رو") return k + 1;
        if (!Lexicon.TitleHeads.Contains(Word(k)) || k + 1 >= at.Count || T(at[k + 1]).Comma || T(at[k + 1]).Opens || T(at[k + 1]).Colon) return 0;
        // («متصدی حساب | مدارک را اسکن می‌کند»)
        if (Word(k) == "متصدی" && Word(k + 1) is "حساب" or "حسابها" && k + 2 < at.Count && !T(at[k + 2]).Comma && Word(k + 2) is not ("را" or "رو" or "مشتری" or "مشتریان" or "های" or "ها") && !Lexicon.Continuous.Contains(Word(k + 2)) && !Lexicon.Finite.Contains(Word(k + 2))) return k + 2;
        // («کارشناس کارت | کارت را مسدود می‌کند»)
        if (k + 2 < at.Count && Word(k + 1) == Word(k + 2) && !T(at[k + 1]).Comma && _text.Starts(at[k + 1], Lexicon.OfficeWords) == 1) return k + 2;
        // («متصدی | کارت ملی را اسکن می‌کند»)
        if (c.HasVerb && Lexicon.Paper(Word(k + 1), Word(k + 2)) && Enumerable.Range(k + 2, Math.Max(0, at.Count - k - 2)).Any(x => Word(x) is "را" or "رو")) return 0;
        var sure = _text.Starts(at[k + 1], Lexicon.Offices);
        var next = k + 1 + (sure > 0 ? sure : _text.Starts(at[k + 1], Lexicon.OfficeWords));
        if (next == k + 1 && k + 2 < at.Count && Word(k + 2) is "ظرف" or "باید" or "موظف" or "حداکثر" && Word(k + 1).Length > 2 && !Boundary(Word(k + 1)) && !Lexicon.Data.Contains(Word(k + 1)) && !Lexicon.Things.Contains(Word(k + 1)) && !Lexicon.Goods.Contains(Word(k + 1)) && Word(k) is not ("مدیر" or "سرپرست" or "معاون" or "رییس")) return k + 2;
        if (next == k + 1 || next > at.Count) return 0;
        // «مدیر فنی منطقه»، «کارشناس ارزی ستاد»
        while (Word(next) is "شعبه" or "ستاد" or "ستادی" or "منطقه" or "مرکزی" or "کل" or "استان" or "ارشد" or "بانک" && !T(at[next]).Comma && Word(next + 1) is not ("را" or "رو")) next++;
        if (next >= at.Count || T(at[next]).Comma) return next;
        // («کارشناس خرید را انجام می‌دهد»، «کارشناس خرید می‌کند»: what he does)
        if (Word(next) is "را" or "رو") return 0;
        // («کارشناس خرید | رسید پیوست می‌کند»: the paper, no verb)
        if (Word(next) == "رسید" && (Lexicon.Enter.Contains(Word(next + 1)) || Lexicon.Data.Contains(Word(next + 1)) || Word(next + 1) is "پرداخت" or "انبار" or "تحویل" or "واریز" or "و")) return next;
        // («به کارتابل کارشناس خرید می‌رود»، «به امضای مدیر ریسک می‌رسد»: the case does; «کارشناس خرید: بررسی مدارک»)
        if (Goes(c, next) || T(at[next]).Colon) return next;
        if ((Lexicon.Continuous.Contains(Word(next)) || Lexicon.Finite.Contains(Word(next)) || Lexicon.JoinedVerb(Word(next))) && Word(next) is not ("است" or "هست" or "باشد" or "باشه" or "بود")) return sure > 0 && !Lexicon.Work.Contains(Word(next - 1)) ? next : 0;
        if (sure > 0) return next;
        // (what is after it is another thing, or says how: the title is over)
        // («متصدی شعبه | کارکرد دستگاه را …»)
        if (Lexicon.Qualities.Contains(Word(next))) return next;
        bool Over(int j) => Lexicon.Data.Contains(Word(j)) || Lexicon.Things.Contains(Word(j)) || T(at[j]).Number || PersianAmount.TryParse(Word(j), out _) || _text.Durations.Any(d => d.From == at[j])
            || Word(j) is "موظف" or "مکلف" or "ملزم" or "وظیفه" or "مجاز" or "براساس" or "طبق" or "مطابق" || Word(j) == "بر" && Word(j + 1) is "اساس" or "مبنای" or "حسب" or "طبق"
            || Word(j) is "ظرف" or "حداکثر" or "حداقل" or "تا" or "باید" or "هم" or "نیز" or "به" or "از" or "با" or "در" or "برای" or "که" or "و" or "یا" or "ان" or "این" or "انها" or "طی" or "سپس" or "ابتدا"
            // («کارشناس آموزش | واحد مناسب را انتخاب می‌کند»: which one)
            || Word(j) is "واحد" or "شعبه" or "اداره" or "بخش" && (Lexicon.WhichUnit.Contains(Word(j + 1)) || Word(j + 1) is "مناسب" or "مربوطه" or "مربوط" or "متناظر")
            // («کارشناس خرید | اقلام (نام کالا، تعداد، قیمت) را …»)
            || Tabled(c, j)
            // («کارشناس املاک | اسکن قرارداد امضاشده را …»: a copy of a paper)
            || Word(j) is "اسکن" or "کپی" or "رونوشت" or "فتوکپی" && Enumerable.Range(j + 1, 6).Any(x => Word(x) is "را" or "رو");
        // «مسئول صندوق همیاری | مانده بدهی را …»
        // («به کارشناس قراردادها | یادآوری شود»: the noun of the verb)
        if (next + 1 < at.Count && (Lexicon.Finite.Contains(Word(next + 1)) || Lexicon.Continuous.Contains(Word(next + 1)) || Lexicon.JoinedVerb(Word(next + 1))) && (Lexicon.Remind.Contains(Word(next)) || Lexicon.Inform.Contains(Word(next)) || Lexicon.Work.Contains(Word(next)) || Lexicon.WorkToo.Contains(Word(next)) || Lexicon.Approve.Contains(Word(next)) || Lexicon.Review.Contains(Word(next))
                // («مدیر وصول | اخطاریه می‌فرستد»: what is sent — but «پول را مسئول صندوق همیاری می‌دهد»)
                || !(k > 0 && Word(k - 1) is "به" or "نزد" or "پیش" or "برای" or "توسط") && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو") && (Word(next + 1) == "می" ? Word(next + 2) : Word(next + 1)) is "فرستد" or "فرستند" or "میفرستد" or "بفرستد" or "فرسته" or "نویسد" or "مینویسد" or "بنویسد" or "نویسه" or "گیرد" or "میگیرد" or "بگیرد" or "گیره" or "زند" or "میزند" or "بزند" or "زنه" or "دهد" or "میدهد" or "بدهد" or "ده" or "سازد" or "میسازد" or "بسازد" or "خرد" or "میخرد" or "بخرد")
            && !Lexicon.Data.Contains(Word(next + 1)) && Word(next + 1) is not ("است" or "هست" or "باشد" or "باشه" or "بود")) return next;
        // («مدیر خرید | مناقصه برگزار می‌کند»، «کارشناس فروش | بیمه‌نامه صادر می‌کند»: what is made, said without «را»)
        if (next + 2 < at.Count && (Word(next + 1) is "برگزار" or "صادر" or "تهیه" or "تنظیم" or "آماده" or "اماده" or "ارسال" or "دریافت") && (Lexicon.Continuous.Contains(Word(next + 2)) || Lexicon.Finite.Contains(Word(next + 2)) || Lexicon.JoinedVerb(Word(next + 2))) && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو" or "به")) return next;
        // («کارشناس خرید | تأیید نهایی می‌کند»، «کارشناس خرید | بررسی و تأیید می‌کند»، «تأیید کارشناس خرید | لازم است»)
        if ((Lexicon.Approve.Contains(Word(next)) || Lexicon.Review.Contains(Word(next))) && Word(next + 1) is "نهایی" or "اولیه" or "و" or "یا" or "مجدد" or "دوباره" or "کارشناسی" && !Enumerable.Range(next, at.Count - next).Any(x => Word(x) is "را" or "رو") || Word(next) is "لازم" or "ضروری" or "الزامی" or "نیاز") return next;
        // («مسئول رستوران | کیفیت غذا را …»)
        if (Lexicon.Aspects.Contains(Word(next)) && (next + 1 < at.Count && T(at[next + 1]).Comma || Enumerable.Range(next + 1, 6).Any(x => Word(x) is "را" or "رو")) && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو")) return next;
        // («کارشناس کارت | تراکنش‌های ۲۴ ساعت اخیر را بررسی می‌کند»: several things worked on)
        if (Word(next + 1) == "های" && Enumerable.Range(next + 2, Math.Max(0, at.Count - next - 2)).FirstOrDefault(x => Word(x) is "را" or "رو", -1) is > 0 and var worked && !Enumerable.Range(next + 2, worked - next - 2).Any(x => Lexicon.Data.Contains(Word(x)) && Word(x) is not ("ساعت" or "ماه" or "زمان") || Lexicon.Things.Contains(Word(x))) && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو")) return next;
        if (!Over(next) && next + 1 < at.Count && !T(at[next + 1]).Opens && (Over(next + 1) || Boundary(Word(next + 1)) && Word(next + 1) is not ("را" or "رو")) && !Boundary(Word(next))) return next + 1;
        // («کارشناس خرید | سفارش را ثبت می‌کند»: what he works on is a word of its own — but «کارشناس | خرید کالا را انجام می‌دهد»، «کارشناس | خرید خارجی را …»)
        if (next == k + 2 && Word(k + 1) is "خرید" or "فروش" or "آموزش" or "اموزش" or "بیمه" or "تولید" or "توسعه" or "طراحی" or "تبلیغات" or "حسابرسی" or "بازرسی" or "ارزیابی" && (Word(next + 1) is "را" or "رو" || Enumerable.Range(next + 2, 2).Any(x => Word(x) is "را" or "رو") && !T(at[next + 1]).Comma) && Word(next).Length > 2 && (!Word(next).EndsWith('ی') || Named0.Contains(Word(next)) || Lexicon.Goods.Contains(Word(next)) || Lexicon.Data.Contains(Word(next)) || Lexicon.Things.Contains(Word(next))) && Applicant(c, next) == 0
            && !(Lexicon.Goods.Contains(Word(next)) && at.Skip(next + 2).Any(i => W(i) is "انجام" or "تایید" or "تصویب")) && !Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو")) return next;
        // («کارشناس خرید | تطبیق مدارک با اصل را انجام می‌دهد»)
        if (Doing(c, k + 1) == next) return next;
        // («به کارشناس خرید اطلاع داده شود»)
        // («کارشناس خرید | کیفیت (۱ تا ۵)، … را»)
        return Word(k) is not ("کارشناس" or "کارشناسان" or "نماینده") || Over(next) || next + 1 < at.Count && T(at[next + 1]).Opens || k > 0 && Word(k - 1) is "به" or "توسط" or "نزد" or "پیش" or "برای" ? next : 0;
    }

    /// <summary>Things whose names end like an adjective («کارشناس خرید | مرخصی را ثبت می‌کند», but «کارشناس | خرید خارجی را …»).</summary>
    private static readonly HashSet<string> Named0 = Lexicon.Set("مرخصی موجودی بدهی گواهی عیدی نشانی خرابی کسری دارایی اگهی نقدینگی ورودی خروجی دسترسی بررسی پیگیری ماموریتی استعلامی صورتجلسه‌ی بارگیری بازدیدی قراردادی گزارشی نامهای درخواستی");

    /// <summary>
    /// Where the name of a unit or a group the directory does not know ends when its office is named whole and what it works on comes right
    /// after («گروه رفاه | سوابق وام را بررسی می‌کند»، «واحد تدارکات | بلیت تهیه می‌کند»، «واحد حراست | خودرو و نام دو مأمور را تعیین می‌کند»), or 0.
    /// </summary>
    private int Office(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        if (!c.HasVerb && !at.Any(i => Lexicon.Finite.Contains(W(i)) || Lexicon.Continuous.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) || Word(k) is not ("اداره" or "واحد" or "بخش" or "دایره" or "دفتر" or "تیم" or "گروه" or "معاونت") || k + 2 >= at.Count || T(at[k + 1]).Comma || Enumerable.Range(0, k).Any(x => Word(x) is "را" or "رو")) return 0;
        var next = k + 1 + _text.Starts(at[k + 1], Lexicon.Offices);
        // («واحد قراردادها | اسناد مناقصه را …»: several of a thing name an office)
        if (next == k + 1 && _text.Starts(at[k + 1], Lexicon.OfficeWords) is > 0 and var things && (Lexicon.Plural(Word(k + 1)) || Word(k + 2) is "ها" or "های" && things > 1) && Word(k + 1 + things) is not ("را" or "رو" or "")) return k + 1 + things;
        if (next == k + 1 || next >= at.Count || T(at[next]).Comma || T(at[next]).InParens) return 0;
        // («واحد مالی شعبه | فاکتور را …»)
        while (Word(next) is "شعبه" or "ستاد" or "ستادی" or "منطقه" or "مرکزی" or "کل" or "استان" or "بانک" or "شرکت" or "سازمان" && !T(at[next]).Comma && Word(next + 1) is not ("را" or "رو")) next++;
        if (next >= at.Count || Boundary(Word(next)) || Lexicon.Jobs.Contains(Word(next))) return 0;
        var held = Enumerable.Range(next + 1, 9).FirstOrDefault(x => Word(x) is "را" or "رو", -1);
        if (LabelReader.Papers(_text, at.GetRange(next, at.Count - next)) is not null) return next;
        // («واحد خرید | سفارش می‌دهد»: the noun of the verb)
        if (Lexicon.Continuous.Contains(Word(next + 1)) || Lexicon.Finite.Contains(Word(next + 1)) || Lexicon.JoinedVerb(Word(next + 1))) return next;
        var worked = Lexicon.Goods.Contains(Word(next)) || Lexicon.Data.Contains(Word(next)) || Lexicon.Things.Contains(Word(next)) || Lexicon.Plural(Word(next)) || Word(next + 1) is "ها" or "های";
        // (what is worked on is what «را» follows, or stands before the noun of the verb: «بلیت تهیه می‌کند»)
        // («خودرو و نام دو [مأمور همراه را] تعیین می‌کند»: whom it appoints is taken out where names are read)
        bool Does(int j) => Lexicon.Work.Contains(Word(j)) || Lexicon.WorkToo.Contains(Word(j)) || Lexicon.Enter.Contains(Word(j));
        return worked && (held > 0 || Does(next + 1) || Word(next + 1) == "و" && Enumerable.Range(next + 2, 4).Any(Does)) ? next : 0;
    }

    /// <summary>How many words the name of a unit has at most, where another stands before it.</summary>
    private const int LongestUnit = 12;

    /// <summary>A unit said without what it is («مالی»، «تدارکات»، «منابع انسانی»): only as who acts or whom it goes to.</summary>
    private (string Name, int Length)? ShortUnit(Clause c, int k, bool whose = false)
    {
        // right at the beginning, or after a word that asks for somebody (or «احمد احمدی توی اعتبارات»)
        var opens = whose || k == 0 || OnlyLeads(c, 0, k - 1);
        // «حقوقی و بازرسی با هم …»
        if (!opens && k == 2 && W(c.At[1]) is "و" or "،" && ShortUnit(c, 0) is { Length: 1 }) opens = true;
        // («فناوری اطلاعات و تدارکات هم‌زمان …»)
        if (!opens && k > 2 && W(c.At[k - 1]) == "و" && c.HasVerb && Math.Max(0, k - 1 - LongestUnit) is var least && least < k - 2 && Enumerable.Range(least, k - 2 - least).Any(s => (s == 0 || OnlyLeads(c, 0, s - 1)) && (ShortUnit(c, s)?.Length ?? Named(c, s, "unit")?.Length ?? 0) == k - 1 - s)) opens = true;
        if (!opens && !(W(c.At[k - 1]) is "توسط" or "به" or "سوی" or "طرف" or "حضور" or "هماهنگی" or "همکاری") && !Lexicon.People(W(c.At[k - 1]))) return null;
        if (!c.HasVerb && !c.Decides && !_labelled) return null;
        foreach (var (kind, name, words) in _names)
        {
            if (kind != "unit" || words.Length < 2 || !UnitWords.Contains(words[0])) continue;
            var rest = words[1..];
            // «پشتیبانی و تدارکات»: either word tells it
            foreach (var part in new[] { rest }.Concat(rest.Contains("و") ? [[.. rest.TakeWhile(w => w != "و")], [.. rest.SkipWhile(w => w != "و").Skip(1)]] : Array.Empty<string[]>()))
            {
                if (part.Length == 0 || k + part.Length > c.At.Count) continue;
                if (part.Select((w, i) => W(c.At[k + i]) == w).All(x => x) && (k + part.Length == c.At.Count || !(W(c.At[k + part.Length]) is "و") || true)) return (name, part.Length);
            }
        }
        return null;
    }

    /// <summary>Offices whose one word means nothing else.</summary>
    private static readonly HashSet<string> OneWords = Lexicon.Set("انبار صندوق خزانه تدارکات بازرگانی اعتبارات حراست حسابداری کارگزینی دبیرخانه ترابری نقلیه انفورماتیک کارپردازی");

    /// <summary>Verbs of whoever does something, not of what is done.</summary>
    /// <summary>A word that is an office by itself («انبار»، «صندوق»، «حراست»).</summary>
    public static bool Office(string word) => OneWords.Contains(word);

    private static readonly HashSet<string> Active = Lexicon.Set("کند کنند بکند بکنند میکند میکنند کنه کنن بکنه بکنن میکنه میکنن نماید نمایند مینماید مینمایند بنماید دهد دهند بدهد بدهند میدهد میدهند ده بده بدن میده میدن گیرد گیرند بگیرد بگیرند میگیرد میگیرند گیره بگیره میگیره نویسد نویسند بنویسد بنویسند مینویسد مینویسند نویسه بنویسه مینویسه فرستد فرستند بفرستد بفرستند میفرستد میفرستند فرسته بفرسته میفرسته خرد خرند بخرد بخرند میخرد میخرند سازد بسازد میسازد زند بزند میزند زنه بزنه میزنه خواهد بخواهد میخواهد خواهند بخواهند میخواهند");

    /// <summary>A verb no noun of work goes with, so the word before it is of the name («به کارتابل مدیر خرید | می‌رود»، «کمیته ریسک | می‌تواند … را رد کند»).</summary>
    private bool Goes(Clause c, int k)
    {
        string Word(int j) => j >= 0 && j < c.At.Count ? W(c.At[j]) : "";
        return (Word(k) == "می" ? Word(k + 1) : Word(k)) is "رود" or "میرود" or "برود" or "بره" or "میره" or "رسد" or "میرسد" or "برسد" or "برسه" or "میرسه" or "افتد" or "میافتد" or "بیفتد"
            or "است" or "هست" or "باشد" or "میباشد" or "تواند" or "توانند" or "میتواند" or "میتوانند" or "بتواند" or "تونه" or "میتونه" or "خواهد" or "میخواهد" or "خواهند" or "میخواهند" or "داند" or "میداند" or "بیند" or "میبیند";
    }

    /// <summary>The word is the noun of a verb of two words («نگاه | می‌کند»، «قول | می‌دهد»), never of a name.</summary>
    private bool Verbal(Clause c, int k)
    {
        string Word(int j) => j >= 0 && j < c.At.Count ? W(c.At[j]) : "";
        return (Lexicon.Continuous.Contains(Word(k + 1)) ? Word(k + 2) : Word(k + 1)) is "کند" or "کنند" or "کنه" or "کنن" or "بکند" or "بکنند" or "بکنه" or "بکنن" or "میکند" or "میکنند" or "میکنه" or "میکنن" or "کرد" or "کردند" or "نماید" or "نمایند"
            or "دهد" or "دهند" or "بدهد" or "بدهند" or "میدهد" or "میدهند" or "میده" or "میدن" or "بده" or "بدن" or "داد" or "دادند" or "زند" or "زنند" or "بزند" or "بزنند" or "میزند" or "میزنه" or "بزنه";
    }

    /// <summary>Where the work begins in «… را انجام می‌دهد»: its last noun of work at or after this place, or -1.</summary>
    private int Doing(Clause c, int k)
    {
        string Word(int j) => j >= 0 && j < c.At.Count ? W(c.At[j]) : "";
        var held = Enumerable.Range(k, Math.Max(0, c.At.Count - k)).FirstOrDefault(j => Word(j) is "را" or "رو", -1);
        if (held < 0 || Word(held + 1) != "انجام") return -1;
        return Enumerable.Range(k, held - k).LastOrDefault(j => Lexicon.Work.Contains(Word(j)) || Lexicon.WorkToo.Contains(Word(j)) || Lexicon.Review.Contains(Word(j)) || Word(j) is "تطبیق" or "خرید" or "فروش" or "پرداخت" or "ثبت" or "تحویل", -1);
    }

    /// <summary>A word between the marks of what a form, a field or a choice is called.</summary>
    private bool Titled(Clause c, int k)
    {
        while (k > 0 && T(c.At[k - 1]).Quoted && !T(c.At[k]).Comma) k--;
        return k > 0 && W(c.At[k - 1]) is "فرم" or "فرمی" or "فرمها" or "اول" or "دوم" or "سوم" or "چهارم" or "پنجم" or "عنوان" or "نام" or "اسم" or "فیلد" or "گزینه" or "جدول" or "وضعیت";
    }

    /// <summary>What somebody does begins at this place («… | از شعبه بازدید می‌کند»، «… | ظرف ۲ روز تأیید می‌کند»، «… | سه پیش‌فاکتور پیوست می‌کند»).</summary>
    private bool Begun(Clause c, int k)
    {
        string Word(int j) => j >= 0 && j < c.At.Count ? W(c.At[j]) : "";
        while (Word(k) is "هم" or "نیز" or "باید" or "ابتدا" or "سپس" or "فورا" or "خود" or "خودش") k++;
        return k + 1 < c.At.Count && (Lexicon.Approve.Contains(Word(k)) || Lexicon.Work.Contains(Word(k)) || Lexicon.WorkToo.Contains(Word(k)) || Lexicon.Enter.Contains(Word(k)) || Lexicon.Review.Contains(Word(k))
            || Word(k) is "به" or "در" or "از" or "با" or "برای" or "ظرف" or "حداکثر" or "طی" or "اعلام" or "اطلاع" or "امتیاز" or "نمره" or "نظر" or "جلسه" or "نشست" or "تصمیم" or "موظف" or "نسبت" or "توضیح" or "توضیحات" || Word(k + 1) is "صادر" or "تهیه" or "برگزار" or "تنظیم" || Word(k + 2) is "صادر" or "تهیه" or "برگزار" or "تنظیم" || T(c.At[k]).Number || PersianAmount.TryParse(Word(k), out _));
    }

    /// <summary>A case, not goods, is sent on right after this place («درخواست برای … | ارسال می‌شود»).</summary>
    private bool Sent(Clause c, int k) => Enumerable.Range(k, Math.Max(0, Math.Min(3, c.At.Count - k))).Any(j => W(c.At[j]) is "ارسال" or "ارجاع" or "فرستاده" or "ابلاغ" or "منعکس" or "رود" or "میرود" or "برود" or "بره" or "میره" or "پیامک" or "ایمیل" or "اطلاع")
        && !c.At.Take(k).Any(i => W(i) is "کالا" or "جنس" or "اجناس" or "قطعه" or "قطعات" or "اقلام" or "پول" or "وجه" or "کارت" or "بسته" or "مرسوله");

    /// <summary>Whether what stands from <paramref name="k"/> to <paramref name="past"/> is given the work: «توسط …»، «به … ارجاع می‌شود»، «تأیید … لازم است».</summary>
    private bool GivenTo(Clause c, int k, int past)
    {
        string Word(int j) => j >= 0 && j < c.At.Count ? W(c.At[j]) : "";
        // (a name looked for by itself begins its clause: what stands before it is the sentence's)
        var before = k > 0 ? Word(k - 1) : c.At[0] > 0 && _text.SentenceOf(c.At[0] - 1) == _text.SentenceOf(c.At[0]) && !T(c.At[0]).Comma ? W(c.At[0] - 1) : "";
        // («به اداره منابع انسانی برای حضور و غیاب اطلاع داده شود»: what for)
        return before == "توسط" || before is "به" or "برای" or "نزد" or "پیش" && Sent(c, past) && !(before == "برای" && c.At.Take(Math.Max(0, k - 1)).Any(i => W(i) == "به"))
            // («بررسی با انبار است»، «مبلغ را انبار وارد می‌کند»، «نظر انبار گرفته می‌شود»)
            || before == "با" && Word(past) is "است" or "هست" or "باشد" or "میباشد" or "خواهد" || before is "را" or "رو" && Begun(c, past) || before == "نظر" && Word(past) is "گرفته" or "اخذ" or "خواسته" or "پرسیده" or "دریافت"
            || (Lexicon.Approve.Contains(before) || before is "امضا" or "امضای" or "کارتابل") && Word(past) is "لازم" or "ضروری" or "الزامی" or "نیاز" or "گرفته" or "اخذ" or "رسد" or "میرسد" or "برسد" or "می" or "رود" or "میرود" or "برود" or "ارسال" or "ارجاع" or "فرستاده" or ""
            // («مرحله ۲: انبار …»، «انبار: بررسی مدارک»)
            || k > 0 && T(c.At[k]).Colon || (k == 0 || Opened(c, k - 1)) && past < c.At.Count && T(c.At[past]).Colon && !T(c.At[past]).InParens;
    }

    /// <summary>
    /// An office by its one word, right before what it does («انبار تأیید می‌کند که …»، «صندوق پرداخت می‌کند»); one whose word means something else too («آموزش»، «خرید»،
    /// «کیفیت») only when the text named it in full before («واحد آموزش … و آموزش گواهی صادر می‌کند»).
    /// </summary>
    private Hit? OneWord(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        // («مدیر خرید و | انبار کالا را تحویل می‌گیرند»: both of them)
        if (k > 1 && c.HasVerb && OneWords.Contains(Word(k)) && !T(at[k]).Quoted && !T(at[k]).InParens && Besides(c, k)) return Called(at[k], at[k]);
        if (!c.HasVerb || !(k == 0 || Opened(c, k - 1)) || k + 2 >= at.Count || T(at[k]).Quoted || T(at[k]).InParens || T(at[k + 1]).Comma || T(at[k + 1]).Opens || !Active.Contains(Word(at.Count - 1))
            || Word(k + 1) is "را" or "رو" or "و" or "یا" or "ها" or "های" or "امانات" || Lexicon.Continuous.Contains(Word(k + 1)) || Lexicon.Finite.Contains(Word(k + 1)) || Lexicon.JoinedVerb(Word(k + 1))) return null;
        // («خزانه‌دار»: another word)
        if (_text.Joined(at[k + 1])) return null;
        if (OneWords.Contains(Word(k)))
        {
            // («انبار مرکزی کالا را …»: more of its name; what is worked on comes with «را» and is read below)
            var does = k + 1;
            while (Word(does) is "هم" or "نیز" or "باید" or "ابتدا" or "سپس" or "فورا" or "خود" or "خودش") does++;
            if (Begun(c, does) || Lexicon.Paper(Word(does), Word(does + 1))) return Called(at[k], at[k]);
            // («دبیرخانه پیشنهادها | شماره پیشنهاد و دسته‌بندی را مشخص می‌کند»: its name goes on to where information begins)
            if (Word(k + 2) is "شماره" or "تاریخ" or "مبلغ" or "نام" or "کد" or "تعداد" or "علت" or "نتیجه" or "نوع" or "عنوان" && !T(at[k + 2]).Comma && does == k + 1 && Word(k + 1).Length > 2 && !Lexicon.Data.Contains(Word(k + 1)) && !Boundary(Word(k + 1)) && Enumerable.Range(k + 3, Math.Max(0, at.Count - k - 3)).Any(j => Word(j) is "را" or "رو"))
                return new(new PlanActor { Text = _text.Raw(at[k], at[k + 1]), Kind = ActorKinds.Unit, Name = _text.Raw(at[k], at[k + 1]) }, k + 2, Guess: true);
            // («خزانه وام را پرداخت می‌کند»: whatever it is; «انبار شعبه را …»: more of its name)
            if (Word(does + 1) is "را" or "رو" && Word(does) is not ("شعبه" or "شعب" or "بانک" or "مرکزی" or "ستاد" or "ستادی" or "شرکت" or "سازمان" or "اصلی" or "استان" or "شهر" or "شهرستان" or "منطقه" or "مرکز" or "محل" or "ان" or "این" or "خود")) return Called(at[k], at[k]);
        }
        // («آموزش می‌دهد» is what somebody does, «خرید انجام می‌دهد» too)
        if (Word(k + 1) is "انجام" or "صورت" or "به" or "ضمن" || _text.Starts(at[k], Lexicon.OfficeWords) != 1 && _text.Starts(at[k], Lexicon.Offices) != 1) return null;
        for (var i = at[0] - 1; i > 0; i--)
            if (_text.Word(i) == Word(k) && _text.PartOf(i) == _text.PartOf(at[k]))
            {
                if (_text.Word(i - 1) is "واحد" or "اداره" or "بخش" or "دایره" or "معاونت" or "مدیریت" or "دفتر" or "امور") return Called(i - 1, i);
                // («کارشناس آموزش … بررسی می‌کند. … و آموزش گواهی صادر می‌کند»)
                if (_text.Word(i - 1) is "کارشناس" or "مدیر" or "مسوول" or "معاون" or "سرپرست" or "رییس" && _text.Word(i + 1) is not ("و" or "های" or "ها")) return Called(at[k], at[k]);
            }
        return null;

        Hit Called(int from, int to) => new(new PlanActor { Text = _text.Raw(from, to), Kind = ActorKinds.Unit, Name = _text.Raw(from, to) }, k + 1, Guess: true);
    }

    /// <summary>One of several who do it together, the rest named by one word: «مدیر مالی، انبار و حراست کالا را تحویل می‌گیرند».</summary>
    private bool Besides(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        if (!(W(at[^1]).EndsWith("ند", StringComparison.Ordinal) || W(at[^1]) is "کنن" or "میکنن" or "بدن" or "میدن" or "بگیرن" or "میگیرن")) return false;
        bool Joins(int j) => Word(j) == "و" || T(at[j]).Comma;
        var from = k;
        while (from > 1 && (Word(from - 1) == "و" && OneWords.Contains(Word(from - 2)) || T(at[from]).Comma && OneWords.Contains(Word(from - 1)))) from -= Word(from - 1) == "و" ? 2 : 1;
        var to = k;
        while (to + 1 < at.Count && Joins(to + 1) && OneWords.Contains(Word(Word(to + 1) == "و" ? to + 2 : to + 1))) to += Word(to + 1) == "و" ? 2 : 1;
        if (!Joins(Word(from - 1) == "و" ? from - 1 : from)) return false;
        var first = Word(from - 1) == "و" ? from - 1 : from;
        return (Enumerable.Range(to + 2, 4).Any(j => Word(j) is "را" or "رو") || Lexicon.Work.Contains(Word(to + 1)) || Lexicon.WorkToo.Contains(Word(to + 1)) || Lexicon.Review.Contains(Word(to + 1))) && !Enumerable.Range(0, to + 2).Any(j => Word(j) is "را" or "رو") && Enumerable.Range(0, first).Any(s => (s == 0 || OnlyLeads(c, 0, s - 1)) && ReadAt(c, s)?.Next == first);
    }

    /// <summary>A unit named by part of its name («پشتیبانی» of «اداره پشتیبانی و تدارکات»).</summary>
    private (string Name, int Length)? UnitPart(Clause c, int k)
    {
        foreach (var (kind, name, words) in _names)
        {
            if (kind != "unit" || words.Length < 2 || !UnitWords.Contains(words[0])) continue;
            var rest = words[1..];
            foreach (var part in rest.Contains("و") ? new[] { rest.TakeWhile(w => w != "و").ToArray(), rest.SkipWhile(w => w != "و").Skip(1).ToArray() } : [rest])
                if (part.Length > 0 && k + part.Length <= c.At.Count && part.Select((w, i) => W(c.At[k + i]) == w).All(x => x)) return (name, part.Length);
        }
        return null;
    }

    /// <summary>The unit named last before a word of the text.</summary>
    private string? LastUnit(int token)
    {
        var words = _names.Where(n => n.Kind == "unit" && UnitWords.Contains(n.Words[0])).ToList();
        for (var i = token - 1; i >= 0 && i > token - 60; i--)
            if (words.FirstOrDefault(n => n.Words.Length > 1 && i + n.Words.Length <= token && n.Words.Select((w, j) => W(i + j) == w).All(x => x)) is { Name: { } name }) return name;
        return null;
    }

    /// <summary>The place after the words about somebody («که خطا را پیدا می‌کند |»، «که با مدرسه حرف زده |»): past their first verb, else
    /// up to a comma.</summary>
    private int AboutThem(Clause c, int from)
    {
        string Word(int j) => j < c.At.Count ? W(c.At[j]) : "";
        for (var j = from; j < c.At.Count && j < from + 14; j++)
        {
            var w = Word(j);
            if (T(c.At[j]).InParens) continue;
            var verb = Wishes(c, j) || Lexicon.JoinedVerb(w) && !Lexicon.Modal.Contains(w.Length > 2 ? w[2..] : w) || j > from && Lexicon.Continuous.Contains(Word(j - 1)) && !Lexicon.Modal.Contains(w)
                || Lexicon.Finite.Contains(w) && !(Lexicon.NounVerbs.Contains(w) && j > from && Lexicon.Data.Contains(Word(j - 1)))
                || Lexicon.Done.Contains(w) && Word(j + 1) is not ("و" or "را");
            if (verb)
            {
                while (Lexicon.Finite.Contains(Word(j + 1)) || Lexicon.Done.Contains(Word(j + 1)) && !T(c.At[j + 1]).Comma) j++;
                return j + 1;
            }
            if (T(c.At[j]).Comma && j > from) return j;
        }
        return from;
    }

    /// <summary>«… که مرخصی می‌خواهد | نوع مرخصی را ثبت می‌کند»: what is wanted is a thing, the next verb is of what they do; «… که می‌خواهد به سفر برود» goes on.</summary>
    private bool Wishes(Clause c, int j)
    {
        string Word(int k) => k >= 0 && k < c.At.Count ? W(c.At[k]) : "";
        var w = Word(j);
        if (!(Lexicon.Continuous.Contains(Word(j - 1)) && w is "خواهد" or "خواد" or "خوان" or "خواهند" || w is "میخواهد" or "میخواد" or "میخوان" or "میخواهند") || j + 2 >= c.At.Count) return false;
        for (var k = j + 1; k < c.At.Count; k++)
            if (Lexicon.Finite.Contains(Word(k)) || Lexicon.JoinedVerb(Word(k))) return k > j + 2 && (Lexicon.Continuous.Contains(Word(k - 1)) || Word(k).StartsWith("می", StringComparison.Ordinal));
        return false;
    }

    /// <summary>The place after a relative clause about the past («… که پرونده را ثبت کرده بود |»); null when it says no past deed.</summary>
    private int? Past(Clause c, int k)
    {
        for (var j = k; j < c.At.Count && j < k + 9; j++)
        {
            var w = W(c.At[j]);
            if (!Lexicon.Done.Contains(w) && w is not ("کرد" or "داد" or "نوشت" or "زد" or "گرفت")) continue;
            j++;
            while (j < c.At.Count && W(c.At[j]) is "بود" or "است" or "بودند" or "اند") j++;
            return j;
        }
        return null;
    }

    private static string Strip(string w) => w.Length > 4 && w.EndsWith('ی') && !Lexicon.Jobs.Contains(w) ? w[..^1] : w;

    /// <summary>«مدیر مستقیم»، «مدیر واحد»، «مدیر اداره حقوقی»، «مدیر بالاتر (دو سطح بالاتر)».</summary>
    private Hit? Manager(Clause c, int k)
    {
        var at = c.At;
        string Word(int j) => j < at.Count ? W(at[j]) : "";
        string Raw(int from, int next) => _text.Raw(at.Skip(from).Take(next - from).ToList());
        if (Word(k) is "مافوق") return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.InitiatorManager }, k + 1);
        if (Word(k) is "مدیرش") return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.InitiatorManager }, k + 1);
        if (Word(k) is not ("مدیر" or "مدیران" or "رییس" or "سرپرست" or "مسوول")) return null;
        // «مدیرش»، «رئیسشون»
        if (T(at[k]).Owned) return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.InitiatorManager }, k + 1);
        // («مدیر خرید تأیید می‌کند»، «مدیر واحد خرید باید …»: of that office; «مدیر خرید را تأیید می‌کند» approves it) — how many words the office has there
        int OfWork(int j)
        {
            if (j >= at.Count || T(at[j]).Comma || _text.Starts(at[j], Lexicon.OfficeWords) is not (> 0 and var of)) return 0;
            if (Word(j + of) is { Length: > 0 } then
                && (Lexicon.Approve.Contains(then) || Lexicon.Review.Contains(then) || Lexicon.Aspects.Contains(then) || Lexicon.Data.Contains(then) || then is "باید" or "ان" or "هم" or "نیز" or "ظرف" or "حداکثر" or "نظر" or "یا" or "و" or "امضا" || k > 0 && Word(k - 1) is "به" or "برای" && (Lexicon.Inform.Contains(then) || Lexicon.Route.Contains(then) || then is "گزارش" or "یاداوری" or "ابلاغ" or "منعکس" or "تحویل" or "داده")) && !(then is "و" or "یا" && at.Skip(j + of).Any(i => W(i) == "را"))) return of;
            // («فرم توسط مدیر واحد خرید تکمیل می‌شود»)
            if (j > k + 1 && k > 0 && Word(k - 1) == "توسط" && Word(j + of) is not ("را" or "رو" or "و" or "یا")) return of;
            return (Word(j) == "خرید" || j > k + 1 && Word(j) is "فروش" or "آموزش" or "اموزش" or "پذیرش" or "بازرسی" or "حسابرسی" or "بیمه" or "تبلیغات" or "تولید" or "بایگانی" or "صندوق" or "تعمیرات" or "وصول" or "املاک") && Buying(c, j, k) ? 1 : 0;
        }
        Hit Headed(int end) => new(new PlanActor { Text = Raw(k, end), Kind = ActorKinds.UnitManager, Name = Raw(k + 1, end), Unit = Raw(k + 1, end) }, end);
        // a role of that whole name comes first («مدیر امور شعب»، «رئیس شعبه»)
        if (Named(c, k, "role") is not null) return null;
        var next = Word(k + 1);
        // («مدیر مستقیم او | آن را تأیید می‌کند»)
        // («مدیر مستقیم | یک روز وقت دارد»)
        int Own(int j) { while (Applicant(c, j) is > 0 and var n || Lexicon.Self.Contains(Word(j)) && !(Word(j) is "ان" or "این" && Word(j + 1) is "را" or "درخواست" or "پرونده" or "فرم" or "مدارک") && !(Word(j) == "یک" && Lexicon.Units.Contains(Word(j + 1))) || Word(j) is "او" or "وی" or "انها" or "ایشان" or "مربوطه") j += Applicant(c, j) is > 0 and var m ? m : 1; return j; }
        if (next is "مستقیم" or "بلافصل") { var j = Own(k + 2); return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.InitiatorManager }, j); }
        if (next is "بالادستی" or "بالادست" && LevelsUp(c, k + 2) is null && !_text.Tokens.Any(t => t.Word is "مستقیم" or "بلافصل"))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.InitiatorManager }, Own(k + 2));
        if (next is "بالاتر" or "ارشد" or "بالادستی" or "بالادست" || (next is "مدیر" && (Word(k + 2) is "مستقیم" or "او" or "وی" or "" || Applicant(c, k + 2) > 0)) || LevelsUp(c, k + 1) is not null)
        {
            var levels = 2;
            var j = k + 2;
            if (LevelsUp(c, k + 1) is { } direct) { levels = direct.Levels; j = direct.Next; }
            else if (LevelsUp(c, k + 2) is { } said) { levels = said.Levels; j = said.Next; }
            else if (next == "مدیر") j = Own(Applicant(c, k + 2) > 0 ? k + 2 : k + 3);
            var words = Raw(k, Math.Min(j, at.Count));
            return new Hit(new PlanActor { Text = words.IndexOf('(') is > 0 and var open ? words[..open].Trim() : words, Kind = ActorKinds.ManagerChain, Levels = levels }, Math.Min(j, at.Count));
        }
        // «مدیر هر واحد …»، «مسئول هر بخش …»: each of them, of their own
        if (next == "هر" && Word(k + 2) is "واحد" or "بخش" or "شعبه" or "اداره" or "دایره" && c.HasVerb && Word(k + 3) is not ("را" or "رو")) return new Hit(new PlanActor { Text = Raw(k, k + 3), Kind = ActorKinds.UnitManager }, k + 3);
        // «به مدیر همان اداره اطلاع داده می‌شود»: the unit just named
        if (Word(k) is "مدیر" or "رییس" or "سرپرست" && next is "همان" or "ان" or "این" && Word(k + 2) is "اداره" or "واحد" or "بخش" or "دایره" && LastUnit(at[k]) is { } same)
            return new Hit(new PlanActor { Text = Raw(k, k + 3), Kind = ActorKinds.UnitManager, Name = same, Unit = same }, k + 3);
        // («واحد مربوطه را مشخص می‌کند و به مدیر آن واحد …»: a unit by what it was called)
        if (Word(k) is "مدیر" or "رییس" or "سرپرست" && next is "همان" or "ان" or "این" && Word(k + 2) is "اداره" or "واحد" or "بخش" or "دایره" or "شعبه")
        {
            var there = Enumerable.Range(Math.Max(0, at[k] - 40), Math.Min(40, at[k])).LastOrDefault(i => _text.Word(i) == Word(k + 2) && _text.Word(i + 1) is "مربوط" or "مربوطه" or "مقصد" or "مبدا" or "موردنظر" or "پذیرنده" or "میزبان" or "مناسب" or "مسوول" or "متولی", -1);
            var called = there < 0 ? null : _text.Raw(there, there + 1);
            // («نام شعبه، تاریخ بازدید و …»: of the branch written there)
            if (there < 0 && Enumerable.Range(Math.Max(1, at[k] - 80), Math.Min(80, Math.Max(0, at[k] - 1))).LastOrDefault(i => _text.Word(i) == Word(k + 2) && _text.Word(i - 1) == "نام", -1) is > 0 and var written) called = _text.Raw(written - 1, written);
            return new Hit(new PlanActor { Text = Raw(k, k + 3), Kind = ActorKinds.UnitManager, Name = called, Unit = called }, k + 3);
        }
        // «مدیر پشتیبانی» for «مدیر اداره پشتیبانی و تدارکات»
        if (Word(k) == "مدیر" && UnitPart(c, k + 1) is { } part && !_names.Any(n => n.Kind == "role" && n.Words.Length > 1 && n.Words[0] == "مدیر" && ProcessText.SameWord(n.Words[1], next)))
            return new Hit(new PlanActor { Text = Raw(k, k + 1 + part.Length), Kind = ActorKinds.UnitManager, Name = part.Name, Unit = part.Name }, k + 1 + part.Length);
        if (Word(k) != "مسوول" && Named(c, k + 1, "unit") is { } unit)
            return new Hit(new PlanActor { Text = Raw(k, k + 1 + unit.Length), Kind = ActorKinds.UnitManager, Name = unit.Name, Unit = unit.Name }, k + 1 + unit.Length);
        // «رئیس اداره متقاضی»، «مدیر بخش او»: of the unit whoever started works in
        // («مسئول واحد خودش»، «مدیر قسمت خودش»: said to be theirs)
        if (next is "اداره" or "بخش" or "دایره" or "شعبه" or "معاونت" or "مدیریت" or "قسمت" or "واحد" && (Word(k) != "مسوول" || next == "واحد") && Own(k + 2) is var whose && whose > k + 2 && (next != "واحد" || Word(k + 2) is "خود" or "خودش" or "خودشان" or "او" or "وی"))
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.UnitManager }, whose);
        // («مدیر بخش خرید تأیید می‌کند»، «رئیس اداره خرید باید …»)
        if (Word(k) != "مسوول" && next is "اداره" or "بخش" or "دایره" or "قسمت" or "دفتر" && OfWork(k + 2) is > 0 and var part2) return Headed(k + 2 + part2);
        if (Word(k) != "مسوول" && next == "واحد")
        {
            // («… واحد مربوطه را مشخص می‌کند. مدیر واحد مربوطه …»: the one that was chosen, not whoever started's)
            if (Word(k + 2) is "مربوطه" or "مربوط" or "مسوول" or "متولی" && Enumerable.Range(1, Math.Max(0, at[k] - 1)).Any(i => _text.Word(i - 1) == "واحد" && (_text.Word(i) is "مربوطه" or "مربوط" && Word(k + 2) is "مربوطه" or "مربوط" || _text.Word(i) == Word(k + 2)) && (Enumerable.Range(i + 1, 8).Any(x => _text.Word(x) is "مشخص" or "تعیین" or "انتخاب") && _text.SentenceOf(Math.Min(i + 8, _text.Tokens.Count - 1)) <= _text.SentenceOf(at[k])
                // («… : عنوان یافته، شرح، واحد مربوطه، سطح اهمیت»: written down among the rest)
                || i > 1 && i + 1 < at[k] && (_text.Tokens[i - 1].Comma || _text.Word(i - 2) == "و") && (_text.Tokens[i + 1].Comma || _text.Word(i + 1) is "و" or "را" or "رو"))))
            {
                var chosen = Raw(k + 1, k + 3);
                return new Hit(new PlanActor { Text = Raw(k, k + 3), Kind = ActorKinds.UnitManager, Name = chosen, Unit = chosen }, k + 3);
            }
            var j = Own(k + 2);
            if (j == k + 2)
            {
                // «مدیر واحد خرید تأیید می‌کند»: the unit of that work, never the requester's own
                if (OfWork(k + 2) is > 0 and var work) return Headed(k + 2 + work);
                // «مدیر واحد مبدأ»: the unit the words name
                var end = k + 2;
                // («مدیر واحد | ۵ روز برای ارزیابی وقت دارد»: how long is no name)
                while (end < at.Count && end < k + 5 && !Boundary(Word(end)) && !T(at[end]).Comma && !T(at[end]).Number && !_text.Durations.Any(d => d.From == at[end]) && _text.Starts(at[end], Lexicon.Often) == 0 && _text.Starts(at[end], Lexicon.Days) == 0 && (!Lexicon.Data.Contains(Word(end)) || Word(end) is "مبدا" or "مقصد" or "محل") && !Lexicon.Things.Contains(Word(end)) && !Lexicon.Heads.Contains(Word(end)) && Word(end) is not ("کارشناس" or "معاون" or "متصدی" or "دبیر")
                    // («مدیر واحد | ارتباط دوره با شغل را تأیید می‌کند»)
                    && !(Lexicon.Aspects.Contains(Word(end)) && Enumerable.Range(end + 1, 6).Any(x => Word(x) is "را" or "رو"))) end++;
                // («سرپرست واحد | نگاه می‌کند»، «مدیر واحد | مخالفت می‌کند»)
                if (end > k + 2 && Verbal(c, end - 1)) end--;
                // («مدیر واحد مربوط | اجرای آن را تأیید می‌کند»)
                if (Word(k + 2) is "مربوط" && Word(k + 3) != "به") end = k + 3;
                // («مدیر واحد | ضرورت دوره را تأیید می‌کند»: what is approved)
                if (Word(end) is "را" or "رو") end = Lexicon.WhichUnit.Contains(Word(k + 2)) ? k + 3 : k + 2;
                if (end > k + 2) { var name = Raw(k + 1, end); return new Hit(new PlanActor { Text = Raw(k, end), Kind = ActorKinds.UnitManager, Name = name, Unit = name }, end); }
                // («مدیر واحد مربوط برنامه را می‌نویسد. … در صورت رد به مدیر واحد برمی‌گردد»: the one unit that was named so)
                if (Enumerable.Range(Math.Max(1, at[k] - 160), Math.Min(160, Math.Max(0, at[k] - 1))).Where(i => _text.Word(i) == "واحد" && _text.Word(i + 1) is "مربوط" or "مربوطه" or "مناسب").ToList() is { Count: > 0 } those && !_text.Tokens.Any(t => t.Word is "مبدا" or "مقصد"))
                {
                    var called = _text.Raw(those[0], those[0] + 1);
                    return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.UnitManager, Name = called, Unit = called }, k + 2);
                }
            }
            return new Hit(new PlanActor { Text = Raw(k, k + 2), Kind = ActorKinds.UnitManager }, j);
        }
        if (Word(k) != "مسوول" && (Applicant(c, k + 1) > 0 || next is "او" or "وی" or "خود" or "خودش" or "مربوطه"))
            return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.InitiatorManager }, Own(k + 1));
        if (Word(k) is "مدیر" or "سرپرست" && OfWork(k + 1) > 0) return null;
        // «مدیر تأیید می‌کند»، «مدیر | گزارش را تأیید می‌کند»
        if (Word(k) is "مدیر" or "سرپرست" && (Boundary(next) || c.HasVerb && k + 1 < at.Count && !T(at[k + 1]).Comma && (Lexicon.Things.Contains(next) || Lexicon.Data.Contains(next) || Word(k + 2) is "را" or "رو") && _text.Starts(at[k + 1], Lexicon.Offices) == 0 && (_text.Starts(at[k + 1], Lexicon.OfficeWords) == 0 || Word(k + 2) is "را" or "رو")
            && Enumerable.Range(k + 2, 5).Any(x => Word(x) is "را" or "رو"))) return new Hit(new PlanActor { Text = Raw(k, k + 1), Kind = ActorKinds.InitiatorManager }, k + 1);
        return null;
    }

    /// <summary>
    /// «مدیر خرید سفارش را ثبت می‌کند»، «مدیر خرید و مدیر مالی …»، «مدیر خرید به پیشنهاد رسیدگی می‌کند»: of that office — unless what the manager approves is the buying
    /// itself («مدیر | خرید کالا را تأیید می‌کند»، «مدیر | خرید و فروش را تأیید می‌کند»).
    /// </summary>
    private bool Buying(Clause c, int k, int head)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        var then = Word(k + 1);
        // («مرحله دوم: تأیید مدیر خرید»)
        if (then.Length == 0) return head > 0 && (Lexicon.Approve.Contains(Word(head - 1)) || Word(head - 1) is "توسط" or "به" or "برای" or "نزد" or "با" || T(at[head]).Colon);
        // («به کارتابل مدیر خرید می‌رود»)
        if (Goes(c, k + 1)) return true;
        if (then is "را" or "رو" || Lexicon.Continuous.Contains(then) || Lexicon.Finite.Contains(then) || Lexicon.JoinedVerb(then)) return false;
        var held = Enumerable.Range(k + 1, at.Count - k - 1).FirstOrDefault(j => Word(j) is "را" or "رو", -1);
        if (held < 0) return true;
        if (then is "و" or "یا") return !(held <= k + 3 && !(Lexicon.TitleHeads.Contains(Word(k + 2)) || Lexicon.Jobs.Contains(Word(k + 2))));
        // (approved, or looked at, is what was bought)
        return !(at.Skip(held + 1).Any(i => Lexicon.Approve.Contains(W(i))) && (Lexicon.Goods.Contains(then) || then is "این" or "ان" or "از" or "مورد"));
    }

    /// <summary>«دو سطح بالاتر»، «یک رده بالاتر».</summary>
    private (int Levels, int Next)? LevelsUp(Clause c, int k)
    {
        string Word(int j) => j < c.At.Count ? W(c.At[j]) : "";
        if (Word(k + 1) is not ("سطح" or "رده" or "مرتبه" or "پله")) return null;
        if (!PersianAmount.TryParse(Word(k), out var n) || n.Value is < 1 or > 5) return null;
        return ((int)n.Value, Word(k + 2) is "بالاتر" or "بالا" ? k + 3 : k + 2);
    }

    /// <summary>«در سطح ۳ یا بالاتر» after a skill.</summary>
    private int? Level(Clause c, int k)
    {
        for (var j = k; j < Math.Min(c.At.Count, k + 4); j++)
            if (W(c.At[j]) == "سطح" && j + 1 < c.At.Count && PersianAmount.TryParse(W(c.At[j + 1]), out var n) && n.Value is >= 1 and <= 5) return (int)n.Value;
        return null;
    }

    private int Applicant(Clause c, int k) => StartsAt(c, k, Lexicon.Applicants);

    private int StartsAt(Clause c, int k, string[][] phrases)
    {
        if (k >= c.At.Count) return 0;
        foreach (var p in phrases)
        {
            var ok = k + p.Length <= c.At.Count;
            for (var j = 0; ok && j < p.Length; j++) ok = W(c.At[k + j]) == p[j];
            // («مشتری | شعبه (از فهرست شعب) و … را ثبت می‌کند»: what they enter)
            if (ok && p.Length > 1 && k + p.Length < c.At.Count && T(c.At[k + p.Length]).Opens && p[^1] is "شعبه" or "واحد" or "بخش" or "بانک" && FieldRule.Of(_text, [.. c.At.Skip(k + p.Length).TakeWhile((i, n) => T(i).InParens && (n == 0 || !T(i).Opens))]) is not null) continue;
            if (ok) return p.Length;
        }
        return 0;
    }

    /// <summary>A name of the organisation at this place (endings aside), and how many of the clause's words it takes.</summary>
    private (string Name, int Length)? Named(Clause c, int k, string kind)
    {
        if (k >= c.At.Count) return null;
        foreach (var (nameKind, name, words) in _names)
        {
            if (nameKind != kind || _since.TryGetValue(words, out var since) && c.At[k] <= since) continue;
            var j = k;
            var w = 0;
            var near = 0;
            while (w < words.Length && j < c.At.Count)
            {
                // («به معاون فناوری | اطلاع داده می‌شود»، «دبیر کمیته | اعتبار را تأمین می‌کند»: words of what is done)
                // («معاون شعب» looks after all the branches, «معاون شعبه» after one; «رؤسای شعب» are the heads of each)
                if (ProcessText.SameWord(W(c.At[j]), words[w]) && !(w > 0 && W(c.At[k]) == words[0] && W(c.At[j]) != words[w] && W(c.At[j]) is "شعب" or "شعبه" && words[w] is "شعب" or "شعبه") && !(W(c.At[j]) == "حقوق" && words[w] == "حقوقی") && !(W(c.At[j]) == "اطلاع" && words[w] == "اطلاعات") && !(w == words.Length - 1 && w > 0 && W(c.At[j]) + "ی" == words[w] && j + 1 < c.At.Count && W(c.At[j + 1]) is "را" or "رو")) { w++; j++; continue; }
                // «معاون شبعه»: one word of the name misspelt
                if (words.Length > 1 && near == 0 && Misspelt(W(c.At[j]), words[w])) { near++; w++; j++; continue; }
                if (w > 0 && W(c.At[j]) is "ی" or "ها" or "های") { j++; continue; }
                break;
            }
            // «بازرسی» is the office, not the role «بازرس»
            if (w == words.Length && !(words.Length == 1 && kind == "role" && W(c.At[k]) == words[0] + "ی")) return (name, j - k);
        }
        return null;
    }

    /// <summary>The same letters but one, or two of them the other way round — and no word the reading knows.</summary>
    private static bool Misspelt(string said, string word)
    {
        if (said.Length < 4 || word.Length < 4 || Math.Abs(said.Length - word.Length) > 1 || said[0] != word[0] || Lexicon.Work.Contains(said) || Lexicon.Data.Contains(said) || Lexicon.Jobs.Contains(said)) return false;
        if (said.Length == word.Length)
        {
            var off = Enumerable.Range(0, said.Length).Where(i => said[i] != word[i]).ToList();
            return off.Count == 1 && said.Length > 4 || (off.Count == 2 && off[1] == off[0] + 1 && said[off[0]] == word[off[1]] && said[off[1]] == word[off[0]]);
        }
        var (longer, shorter) = said.Length > word.Length ? (said, word) : (word, said);
        return shorter.Length > 4 && Enumerable.Range(1, longer.Length - 1).Any(i => longer.Remove(i, 1) == shorter) && !ProcessText.SameWord(said, word);
    }

    /// <summary>The first words (two at least) of a name the text also says in full.</summary>
    private (string Kind, string Name, int Length)? Short(Clause c, int k) => ShortAt(c, k);

    private (string Kind, string Name, int Length)? ShortAt(Clause c, int k)
    {
        foreach (var (kind, name, words) in _names)
        {
            if (words.Length < 3 || kind == "skill") continue;
            var n = 0;
            while (n < words.Length && k + n < c.At.Count && ProcessText.SameWord(W(c.At[k + n]), words[n])) n++;
            if (n >= 2 && n < words.Length && (_text.Says(name) || Boundary(k + n < c.At.Count ? W(c.At[k + n]) : "") is var ends && !_names.Any(o => o.Name != name && o.Words.Length >= n && o.Words.Take(n).SequenceEqual(words.Take(n))) && words[n - 1] != "و" && kind is "group" or "unit")) return (kind, name, n);
        }
        return null;
    }

    /// <summary>«پیش از کارشناس منابع انسانی | حسین موسوی هم باید تأیید کند»: whoever comes next is who the clause is about, for it names
    /// nobody else, and the one before only places it.</summary>
    private bool Placed(Clause c, int k, int next)
    {
        if (next >= c.At.Count || !c.HasVerb || W(c.At[^1]) is "شود" or "شوند" or "شد" or "شه" or "بشود" or "بشه" or "بشوند" or "میشود" or "میشوند" or "میشه" or "میشن" or "گردد" or "گردند" or "میگردد" or "میگردند" or "است") return false;
        var lead = k - 1;
        while (lead > 0 && (Lexicon.Approve.Contains(W(c.At[lead])) || Lexicon.Decide.Contains(W(c.At[lead])) || Lexicon.Review.Contains(W(c.At[lead])) || W(c.At[lead]) is "نهایی" or "اولیه" or "کتبی")) lead--;
        if (lead < 1 || !Enumerable.Range(Math.Max(0, lead - 3), Math.Min(4, lead + 1)).Any(j => Math.Max(_text.Starts(c.At[j], Lexicon.BeforeThat), _text.Starts(c.At[j], Lexicon.AfterThat)) is > 0 and var n && j + n == lead + 1)) return false;
        for (var j = next; j < c.At.Count; j++)
        {
            if (Read(c, j) is not { Guess: false } other) continue;
            // (the first is the one that would be joined)
            if (j == next) { j = other.Next - 1; continue; }
            if (W(c.At[j - 1]) is "به" or "از" or "با" or "برای") { j = other.Next - 1; continue; }
            return false;
        }
        return Read(c, next) is { Guess: false };
    }

    /// <summary>«شعبه مقصد را انتخاب می‌کند»، «شعبه نگهدارنده را مشخص می‌کند»: which unit it is, is what somebody says here.</summary>
    private bool Chosen(Clause c, int k)
    {
        string W(int j) => j < c.At.Count ? _text.Word(c.At[j]) : "";
        if (W(k) is not ("شعبه" or "واحد" or "اداره" or "بخش" or "باجه" or "انبار") || !Lexicon.WhichUnit.Contains(W(k + 1))) return false;
        // («شعبه نگهدارنده و نوع دستور را مشخص می‌کند»: with others)
        var till = W(k + 2) is "را" or "رو" ? k + 2 : W(k + 2) == "و" || k + 2 < c.At.Count && _text.Tokens[c.At[k + 2]].Comma ? c.At.FindIndex(k + 2, i => _text.Word(i) is "را" or "رو" && !_text.Tokens[i].InParens) : -1;
        return till > 0 && Enumerable.Range(till + 1, 3).Any(j => W(j) is "انتخاب" or "مشخص" or "تعیین" or "معین" or "معلوم" or "وارد" or "ثبت" or "معرفی" or "برمیگزیند");
    }

    /// <summary>A unit or a kind of unit right after a role («کارشناس اعتبارات شعبه»، «کارشناس حقوقی اداره حقوقی»).</summary>
    private (string Name, int Next)? UnitAfter(Clause c, int k)
    {
        if (k >= c.At.Count || T(c.At[k]).Comma) return null;
        // (its last word is the unit's first: «رئیس شعبه | ونک»)
        if (k > 0 && W(c.At[k - 1]) is "شعبه" or "اداره" or "واحد" && Named(c, k - 1, "unit") is { Length: > 1 } its) return (its.Name, k - 1 + its.Length);
        // («رئیس شعبه | مقصد»: of the unit the case names)
        if (k > 0 && W(c.At[k - 1]) is "شعبه" or "اداره" or "واحد" or "بخش" && Lexicon.WhichUnit.Contains(W(c.At[k]))) return (W(c.At[k - 1]) + " " + W(c.At[k]), k + 1);
        // («کارشناس حقوقی | شعبه نگهدارنده را مشخص می‌کند»: the unit is what they choose)
        if (Chosen(c, k)) return null;
        var j = W(c.At[k]) is "در" or "از" ? k + 1 : k;
        if (Named(c, j, "unit") is { } unit) return (unit.Name, j + unit.Length);
        // («کارشناس حقوقی ستاد | متن را بررسی می‌کند»: the one of the head office; «… ستاد را …» is worked on)
        if (W(c.At[j]) == "ستاد" && !(j + 1 < c.At.Count && W(c.At[j + 1]) is "را" or "رو"))
            return (_names.Where(n => n.Kind == "unit" && n.Words[0] == "ستاد").Select(n => n.Name).FirstOrDefault() ?? "ستاد", j + 1);
        if (j < c.At.Count && W(c.At[j]) is "شعبه" or "اداره" or "منطقه" or "استان" or "سرپرستی" && (j + 1 >= c.At.Count || Boundary(W(c.At[j + 1])) || Applicant(c, j + 1) > 0 || !Lexicon.Jobs.Contains(W(c.At[j + 1]))))
        {
            var next = j + 1;
            while (Applicant(c, next) is > 0 and var n) next += n;
            // («کارشناس حقوقی | از شعبه بازدید می‌کند»: where the work is done)
            if (j > k && next + 1 < c.At.Count && (Lexicon.Work.Contains(W(c.At[next])) || Lexicon.WorkToo.Contains(W(c.At[next])) || W(c.At[next]) is "بازدید" or "بازرسی" or "استعلام" or "تحویل" or "دریافت" or "درخواست") && (Lexicon.Continuous.Contains(W(c.At[next + 1])) || Lexicon.Finite.Contains(W(c.At[next + 1])) || Lexicon.JoinedVerb(W(c.At[next + 1])))) return null;
            // «معاون شعبه مدارک را …»: the next word is what is worked on, not a unit's name
            return (W(c.At[j]), next);
        }
        return null;
    }

    private string? NameAfter(Clause c, int k)
    {
        var words = new List<int>();
        for (var j = k; j < c.At.Count && words.Count < 5; j++)
        {
            var w = W(c.At[j]);
            if (Lexicon.Courtesy.Contains(w) || (!Boundary(w) && !T(c.At[j]).Comma) || (words.Count == 0 && T(c.At[j]).Opens && !Boundary(w))) { words.Add(c.At[j]); continue; }
            break;
        }
        return words.Count == 0 ? null : _text.Raw(words);
    }

    // ================================================================== its part in the clause

    /// <summary>A word that ends a name: the work, a particle, a preposition, a verb.</summary>
    private static bool Boundary(string w) =>
        // («دبیر | نظرها را …»؛ «به رئیس واحد | پیام برود»؛ «کارشناس | وجود رایانه را …»)
        w is "وجود" or "عدم" or "پیام" or "پیامی" or "پیامک" or "پیامکی" or "خبر" or "خبری" or "اطلاع" or "ایمیل" or "ایمیلی" or "اعلان" or "نظرها" or "نظرات" or "نتایج" or "مدارکش" or "پروندهها" or "درخواستها" or "فرمها" ||
        w.Length == 0 || w is "ترین" || w.Length > 5 && w.EndsWith("ترین", StringComparison.Ordinal) || w is "بهترین" || w is "بین" or "میان" or "اخرین" or "اولین" or "نفر" or "نفری" or "کسی" or "فورا" or "سریعا" or "بلافاصله" or "مستقیما" or "شخصا" or "راسا" or "همزمان" or "حضوری" or "تلفنی" or "برایش" or "برایشان" or "براش" or "بهش" or "بهشان" or "بهشون" || Lexicon.Return.Contains(w) || Lexicon.Warn.Contains(w) || Lexicon.Work.Contains(w) || Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w)
        || w is "را" or "به" or "از" or "برای" or "در" or "با" or "که" or "و" or "تا" or "باید" or "نباید" or "بایستی" or "نیز" or "هم" or "جهت" or "طبق" or "یا" or "توسط" or "پس" or "سپس" or "ظرف" or "حداکثر" or "حداقل" or "فرم" or "درخواست" or "مدارک" or "پرونده" or "نظر" or "نتیجه" or "ان" or "این" or "بر" or "روی" or "طی" or "است" or "ابتدا" or "نهایی" or "لازم" or "کار" or "مبلغ" or "هزینه" or "حساب" or "دارای" or "قرار" or "نیازی" or "یک" or "درباره" or "راجع" or "نسبت" or "حق" or "موظف" or "مکلف" or "ملزم" or "می" or "بایست" or "خبر" or "پیش" or "فقط" or "همیشه" or "نهایتا" or "حتما" or "الان" or "تا" or "باخبر" or "خبردار" or "مطلع" or "کافی" or "نیست" or "اطلاع" or "پیامک" or "ایمیل" or "کنار" or "همراه" or "اگر" or "وقتی" or "چون"
            or "مهلت" or "موعد" or "تصاویر" or "نیاز" or "کمبود" or "احتیاج" or "تقاضا" or "تصمیم"
            or "هفته" or "هر" or "هرگونه" or "همه" or "تمام" or "تمامی" or "دوباره" or "مجددا" or "هفتگی" or "روزانه" or "ماهانه" or "سالانه" or "همان" or "همین" or "بدون" or "ضمن" or "قبل" or "بعد" or "امروز" or "فردا" or "صبح" or "عصر" or "هنوز";

    /// <summary>The family name of somebody in the directory.</summary>
    private bool Family(string word) => _names.Any(n => n.Kind == "person" && n.Words.Length > 1 && n.Words[^1] == word);

    private string PartOf(Clause c, int k, List<SaidActor> found)
    {
        var part = PartIn(c, k, found);
        // «کارشناس جدید می‌خواهیم»، «شعبه جدید افتتاح می‌کنیم»: «ما» does it, to them
        return part == SaidActor.Subject && c.HasVerb && Lexicon.Ours.Contains(W(c.At[^1])) && !c.At.Any(i => W(i) is "که" or "ما" or "من" or "همگی") && c.At.Count(i => Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) <= 1 ? SaidActor.Of : part;
    }

    private string PartIn(Clause c, int k, List<SaidActor> found)
    {
        var at = c.At;
        string Word(int j) => j >= 0 && j < at.Count ? W(at[j]) : "";
        // «یکی از کارکنان …»، «یک کارشناس …»، «اعضای …»: the words before that say how many of them
        if (k == 0 || OnlyLeads(c, 0, k - 1) || (Word(k - 1) is "باز" or "نوبت" && (k == 1 || OnlyLeads(c, 0, k - 2)))) return SaidActor.Subject;
        // («درخواست ضمانت‌نامه: شرکت نام ذی‌نفع … را ثبت می‌کند»: after the title)
        if (Word(k) == "شرکت" && T(at[k]).Colon) return SaidActor.Subject;
        var b = k - 1;
        // («برای ترفیع کارکنان، | مدیر واحد …»: past a comma they are others)
        while (b >= 0 && !(b == k - 1 && T(at[k]).Comma && Word(b) is "کارکنان" or "همکاران" or "کارشناسان" or "پرسنل") && (Word(b) is "یک" or "دو" or "سه" or "یکی" or "اعضای" or "اعضا" or "عضو" or "عضوی" or "کارکنان" or "همکاران" or "کارشناسان" or "خود" or "شخص" or "گروه" or "تیم" or "هر" or "همه" or "ان" or "نفر" or "فرد"
                          or "کم" or "کارترین" or "کمکارترین" or "خلوتترین" or "ترین" or "خلوت" or "اولین" or "نفری" or "بچه" or "پرسنل" or "فقط" or "تنها" || (Word(b) == "های" && Word(b - 1) == "بچه") || (Word(b) == "از" && Word(b - 1) is "یکی" or "نفر" or "هریک") || Lexicon.Manner.Contains(Word(b))) && !(b < k - 1 && OnlyLeads(c, 0, b))) b--;
        // «پس از آن یکی از اعضای میز خدمت …»: all before them only opens
        if (b >= 0 && b < k - 1 && OnlyLeads(c, 0, b)) return SaidActor.Subject;
        if (b < 0) return SaidActor.Subject;
        // «نظام پیشنهادات: هر همکاری پیشنهاد خود را … ثبت می‌کند»: after a title
        if (c.HasVerb && b <= 6 && T(at[b + 1]).Colon && !T(at[b + 1]).InParens && !Enumerable.Range(0, b + 1).Any(j => Lexicon.Finite.Contains(Word(j)) || Lexicon.JoinedVerb(Word(j)))) return SaidActor.Subject;
        var w = Word(b);
        if (w is "دست" && Word(at.Count - 1) is "است" or "هست" or "باشد" or "باشه") return SaidActor.By;
        if (w is "دست" or "سراغ" && Word(b - 1) is not ("به" or "از")) return SaidActor.Toward;
        if (w is "توسط" or "بوسیله" || (w is "وسیله" && Word(b - 1) == "به") || (w is "سوی" or "طرف" or "جانب" && Word(b - 1) == "از") || (w is "عهده" && Word(b - 1) is "بر" or "به") || (w is "دست" && Word(b - 1) == "به") || (w is "مسوول" or "مسوولیت")) return SaidActor.By;
        if (w is "بین" or "میان") return SaidActor.Among;
        // «تغییرات بالای ۳۰ نفر روز را مدیر اداره فناوری اطلاعات تأیید می‌کند»: the object said first
        if (w == "را" || Enumerable.Range(0, b + 1).LastOrDefault(j => Word(j) == "را", -1) is >= 0 and var ra && (OnlyLeads(c, ra + 1, k - 1) || Word(k - 1) == "خود" && (ra + 1 == k - 1 || OnlyLeads(c, ra + 1, k - 2)))) return SaidActor.Subject;
        // «پیشنهادهایی که … باشد بعدش مدیر مدیر کارمند تأیید کند»
        if (w is "بعد" or "سپس" && b > 0 && (Lexicon.Finite.Contains(Word(b - 1)) || Lexicon.JoinedVerb(Word(b - 1)))) return SaidActor.Subject;
        // «هر دو که تمام شد رئیس شعبه …»: right after the verb of what came before
        if (Lexicon.Finite.Contains(w) || Lexicon.Done.Contains(w)) return SaidActor.Subject;
        // «تأیید که شد هم‌زمان منابع انسانی …»
        if (b is >= 3 and <= 6 && Enumerable.Range(1, b - 1).FirstOrDefault(j => Word(j) == "که", -1) is > 0 and <= 2 and var that0 && Enumerable.Range(that0 + 1, 2).FirstOrDefault(j => j < b && Lexicon.Finite.Contains(Word(j)) && !Lexicon.Finite.Contains(Word(j + 1)), -1) is > 0 and var over0 && OnlyLeads(c, over0 + 1, b)) return SaidActor.Subject;
        if (Lexicon.Goes.Contains(w)) return SaidActor.Toward;
        if (w is "به" or "برای" or "نزد" or "سمت" or "پیش") return SaidActor.Toward;
        if (w == "که" && Word(b - 1) is "نفر" or "کسی" or "فردی" or "شخصی" or "همکاری" or "کارشناسی" or "نفری") return SaidActor.Subject;
        if (w is "کار" or "وظیفه" or "مسوولیت" && b == k - 1 && Word(at.Count - 1) is "است" or "هست" or "باشد" or "باشه") return SaidActor.By;
        if (w is "از" or "طبق" or "مطابق" or "در" or "بر" or "کنار" or "همراه" or "نزدیک" or "کمک") return SaidActor.Of;
        if (w is "با") return SaidActor.With;
        // «الف و ب»، «الف و سپس ب»
        if (found.Count > 0 && c.At.IndexOf(found[^1].To) is >= 0 and var last && last < b + 1 && b - last <= 3 && OnlyLeads(c, last + 1, b)) return found[^1].Part;
        // «الف، ب و ج»
        if (T(at[k]).Comma && found.Count > 0 && c.At.IndexOf(found[^1].To) == b) return found[^1].Part;
        // after an opening («سپس»، «پس از بازگشت، …»)
        if (Opened(c, b)) return SaidActor.Subject;
        // a title («تأیید مدیر مستقیم»، «بررسی کارشناس»), or the object's owner («حساب مشتری»)
        return SaidActor.Of;
    }

    /// <summary>«ابتدا اداره حقوقی، سپس معاون برنامه‌ریزی و در نهایت | مدیرعامل»: words that only lead on, after «و» or a comma, stand right before it.</summary>
    private bool Led(Clause c, int k)
    {
        for (var s = Math.Max(1, k - 4); s < k; s++)
            if (_text.Starts(c.At[s], Lexicon.Leads) == k - s && W(c.At[s]) is not ("و" or "که" or "تا" or "یا" or "باید") && (T(c.At[s]).Comma || W(c.At[s - 1]) == "و") && c.HasVerb) return true;
        return false;
    }

    /// <summary>Everything up to this word only opens the clause: «و سپس»، or «پس از تأیید حقوقی،».</summary>
    private bool Opened(Clause c, int to)
    {
        var k = 0;
        // («مرحله ۲: انباردار …»)
        if (to is > 0 and <= 3 && to + 1 < c.At.Count && T(c.At[to + 1]).Colon && W(c.At[0]) is "مرحله" or "گام" or "قدم") return true;
        for (var leads = 0; k <= to; leads++)
        {
            if (leads == ProcessText.MaxLeads) return false;
            // (a lead may stand right before words that were taken out: «و | بعد از تأیید …»)
            var n = _text.Starts(c.At[k], Lexicon.Leads, Run(c, k, to));
            if (n > 0 && k + n - 1 <= to) { k += n; continue; }
            // «ده روز بعد همان کارمند …»: how much later
            if (_text.Durations.FirstOrDefault(d => d.From == c.At[k]) is { } later && c.At.IndexOf(later.To) is >= 0 and var until && until < to && W(c.At[until + 1]) is "بعد" or "پس" or "قبل") { k = until + 1; continue; }
            if (W(c.At[k]) is "فقط" or "تنها" && k < to) { k++; continue; }
            // «ظرف ۵ روز کاری مدیر مالی تأیید کند»، «تا سه روز رئیس شعبه …»: how long it may take, said first
            var time = k;
            while (time < to && W(c.At[time]) is "ظرف" or "حداکثر" or "تا" or "طی" or "در" or "مدت" or "عرض" or "نهایتا") time++;
            if ((time > k || k > 0 && W(c.At[k - 1]) == "تا") && _text.Durations.FirstOrDefault(d => d.From == c.At[time]) is { } within && c.At.IndexOf(within.To) is >= 0 and var over && over <= to) { k = over + 1; continue; }
            // «پس از …،» / «سه روز بعد» up to the comma (or the last word before the name)
            // «برای فروش اموال اسقاط، انباردار …»
            // (up to its first comma: «برای خرید کتاب، کارمند عنوان، نویسنده و قیمت را …»)
            if (W(c.At[k]) is "برای" or "جهت" && to + 1 < c.At.Count && Enumerable.Range(k + 1, to + 1 - k).FirstOrDefault(j => _text.Tokens[c.At[j]].Comma, -1) is > 0 and var over1 && (over1 == to + 1 || OnlyLeads(c, over1, to))) return true;
            // «در پایان هر قرارداد، واحد خرید …»، «هنگام تحویل کالا، انباردار …»: when, up to the comma
            if ((k > 0 && W(c.At[k - 1]) is "پایان" or "ابتدای" or "اخر" or "شروع" or "اغاز" or "زمان" or "هنگام" or "موقع" || W(c.At[k]) is "هنگام" or "موقع" or "زمان") && to + 1 < c.At.Count
                && Enumerable.Range(k + 1, Math.Max(0, Math.Min(6, to + 1 - k))).FirstOrDefault(j => _text.Tokens[c.At[j]].Comma, -1) is > 0 and var over2 && (over2 == to + 1 || OnlyLeads(c, over2, to))) return true;
            // «برای حقوق‌های بالای ۴۰ میلیون تومان مدیر مالی …»: what it is about, then who
            if (W(c.At[k]) is "برای" or "در" && c.Inline && Enumerable.Range(k, to - k + 1).Any(j => _text.Starts(c.At[j], Lexicon.More) > 0 || _text.Starts(c.At[j], Lexicon.Less) > 0 || _text.Starts(c.At[j], Lexicon.Limits) > 0) && W(c.At[to]) is not ("از" or "به" or "بالای" or "زیر")) return true;
            if (W(c.At[k]) is "پس" or "بعد" or "قبل" or "پیش" or "با" or "در" or "طی" or "به" or "هنگام" or "ظرف" or "حداکثر" or "روز" or "شب" or "صبح" or "موقع" or "زمان" || _text.Tokens[c.At[k]].Number || PersianAmount.TryParse(W(c.At[k]), out _))
            {
                if (to + 1 >= c.At.Count) return false;
                var comma = Enumerable.Range(k + 1, to + 1 - k).LastOrDefault(j => _text.Tokens[c.At[j]].Comma, -1);
                // «پس از تأیید حقوقی، مدیر …»: right after the comma
                if (comma > 0) return comma == to + 1 || OnlyLeads(c, comma, to);
                // «پس از تأیید مدیر واحد، به …»: still in the opening, someone else follows
                if (Enumerable.Range(to + 2, Math.Max(0, c.At.Count - to - 2)).Any(j => _text.Tokens[c.At[j]].Comma && !_text.Tokens[c.At[j]].InParens)) return false;
                // without one: «پس از پایان دوره کارمند …», no preposition between
                return W(c.At[k]) is "پس" or "بعد" or "قبل" or "پیش" or "روز" or "شب" or "صبح" or "موقع" or "زمان" or "هنگام" && to - k <= 5 && !Enumerable.Range(k + 2, Math.Max(0, to - k - 1)).Any(j => W(c.At[j]) is "در" or "به" or "را" or "از");
            }
            return false;
        }
        return true;
    }

    private bool OnlyLeads(Clause c, int from, int to)
    {
        var k = from;
        for (var leads = 0; k <= to; leads++)
        {
            if (leads == ProcessText.MaxLeads) return false;
            var n = _text.Starts(c.At[k], Lexicon.Leads, Run(c, k, to));
            if (n == 0 || k + n - 1 > to) return false;
            k += n;
        }
        return true;
    }

    /// <summary>The end of the unbroken words of a clause from one of them on, up to another.</summary>
    private static int Run(Clause c, int k, int to)
    {
        for (var last = k + ProcessText.MaxPhrase; k < Math.Min(to, last) && c.At[k + 1] == c.At[k] + 1;) k++;
        return c.At[k] + 1;
    }

    /// <summary>«به نوبت» → roundRobin, «کم‌کارترین» → leastLoaded.</summary>
    public string? PickOf(Clause c)
    {
        var words = c.At.Select(W).ToList();
        for (var k = 0; k < words.Count; k++)
        {
            if ((words[k] == "نوبت" && k > 0 && words[k - 1] is "به" or "نوبت") || words[k] is "نوبتی" or "چرخشی" or "گردشی") return "roundRobin";
            if (words[k] is "کارترین" or "خلوت" or "خلوتترین" or "کمکارترین" or "سرخلوت" or "کارتر" || (words[k] == "کمترین" && words.Contains("کار")) || (words[k] == "کار" && k + 1 < words.Count && words[k + 1] is "کمتری" or "کمتر")) return "leastLoaded";
        }
        return null;
    }
}
