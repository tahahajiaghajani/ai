using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What is told of several together after each of them was told by themselves (docs/spec/COMPOSER.md §2.1): «مدیر مالی تأیید می‌کند. مدیر عامل تأیید می‌کند. هر دو شماره مصوبه را ثبت می‌کنند»: entered by each.
/// </summary>
internal sealed partial class ProcessReading
{
    /// <summary>What those who are counted are called: «هر دو نفر»، «هر دو مرجع».</summary>
    internal static readonly HashSet<string> Counted = Lexicon.Set("نفر نفرشان مرجع مراجع نهاد واحد اداره کمیته کمیسیون گروه بخش معاونت مدیر مسئول کارشناس تاییدکننده ارزیاب داور");

    /// <summary>Of how many the clause tells by «هر دو»، «هر سه»; a great many for «هر کدام»، «هر یک»; 0 for a clause that begins otherwise.</summary>
    private int ToldOf(Clause c)
    {
        var k = 0;
        while (k < c.At.Count && W(c.At[k]) is "و" or "ولی" or "اما" or "که" or "سپس" or "بعد" or "ضمنا") k++;
        if (k >= c.At.Count) return 0;
        return W(c.At[k]) switch
        {
            "هردو" => 2,
            "هرکدام" or "هریک" or "همگی" => int.MaxValue,
            "هر" when k + 1 < c.At.Count => W(c.At[k + 1]) switch { "دو" => 2, "سه" => 3, "چهار" => 4, "کدام" or "یک" => int.MaxValue, _ => 0 },
            _ => 0,
        };
    }

    private void EachWrites()
    {
        foreach (var p in Passages.Where(p => p is { Person: true, Labels.Count: > 0, Act: Act.Work or Act.Approve, Who.Count: > 0 }).ToList())
            foreach (var c in p.Clauses.Where(c => c is { HasVerb: true, Part: 0, At.Count: > 2 }).ToList())
            {
                var left = ToldOf(c);
                if (left <= p.Who.Count || _who.Performers(c).Count > 0 || p.Labels.Where(l => l.From >= 0 && c.At.Contains(l.From)).ToList() is not { Count: > 0 } said) continue;
                left -= p.Who.Count;
                // (those right before it who did the same: a refusal or a notice between them is of one of them)
                foreach (var q in Passages.Take(Passages.IndexOf(p)).Reverse().Where(q => q.Act is not (Act.Reject or Act.Notify or Act.Escalate or Act.Exempt or Act.Wait)).TakeWhile(q => q.Person && q.Act == p.Act).ToList())
                {
                    if (left <= 0) break;
                    if (q.Who.Count == 0 || q.Who.Any(w => p.Who.Any(x => SameWho(x.Actor, w.Actor)))) continue;
                    q.Labels.AddRange(said.Where(l => !q.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
                    left -= q.Who.Count;
                }
            }
    }

    /// <summary>«مدیر مالی تأیید می‌کند. مدیر عامل تأیید می‌کند. درصد تخفیف هم توسط مدیر مالی تعیین می‌شود»: what somebody writes besides is written where they decide, and is no step after the others.</summary>
    private void AlsoWrites()
    {
        foreach (var p in Passages.Where(p => p is { Act: Act.Work, Person: true, Who.Count: 1, When: null, Otherwise: false, Due: null, Title: null, Labels.Count: > 0, Clauses: [{ HasVerb: true, Part: 0 }] }).ToList())
        {
            var c = p.Clauses[0];
            if (!c.At.Any(i => W(i) is "هم" or "نیز") || VerbNoun(c) is not { } noun || !Lexicon.Enter.Contains(noun) || c.At.Take(3).Any(i => W(i) is "بعد" or "سپس" or "پس" or "انگاه" or "نهایتا")) continue;
            var at = Passages.IndexOf(p);
            // (only decisions stand between the two)
            if (Passages.Take(at).Reverse().TakeWhile(q => q.Act == Act.Approve).FirstOrDefault(q => q.Who.Count == 1 && SameWho(q.Who[0].Actor, p.Who[0].Actor)) is not { } decides) continue;
            decides.Labels.AddRange(p.Labels.Where(l => !decides.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))));
            decides.Clauses.Add(c);
            Passages.Remove(p);
        }
    }

    /// <summary>«کارشناس ارزی شعبه … را ثبت می‌کند. … نتیجه به شعبه اعلام می‌شود»: the branch is whoever began it there.</summary>
    private void ToTheirUnit()
    {
        if (Passages.FirstOrDefault(p => p.Act == Act.Start || p.Person && p.Who.Count > 0) is not { Who: [var by, ..] }) return;
        var of = ComposerText.Words(by.Actor.Text).Select(Lexicon.Read).ToHashSet(StringComparer.Ordinal);
        foreach (var p in Passages.Where(p => p is { Act: Act.Notify, Toward: { Kind: ActorKinds.Role or ActorKinds.Unit } }))
            if (ComposerText.Words(p.Toward!.Name ?? p.Toward.Text).Select(Lexicon.Read).ToArray() is ["شعبه" or "واحد" or "باجه" or "اداره" or "دفتر" or "سرپرستی"] unit && of.Contains(unit[0])) p.Toward = new PlanActor { Kind = ActorKinds.Initiator, Text = p.Toward.Text };
    }
}
