using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// A way of saying something, as a pattern over the words of a text (<see cref="WaysText"/>). Its parts, with spaces between them:
/// «اگر/چنانچه» one of these words (<c>_</c> joins the words of a phrase: «به_جای»), a <c>?</c> after a part makes it optional; <c>&lt;do&gt;</c> a class of
/// verbs (<see cref="Verbs"/>); <c>{who}</c> someone the text names, <c>{app}</c> whoever starts, <c>{num}</c> an amount, <c>{dur}</c> a duration, <c>{w}</c> a word of
/// work, <c>{ok}</c> one of approving, <c>{opt}</c> a choice of some information, <c>{things}</c> a plural («خریدهای»), any other name a few words, and with
/// <c>$</c> (<c>{rest$}</c>) all that is left of the sentence; <c>^</c> the sentence begins here (after «و»، «سپس» …), <c>$</c> it ends, <c>.</c> the next one begins, <c>،</c> a
/// pause. A name may end in a digit («{who2}»).
/// </summary>
internal sealed class WayPattern
{
    private enum Kind { Words, Who, Applicant, Number, Duration, Work, Approve, Option, Things, Any, Rest, Start, End, Next, Pause }

    private sealed record Part(Kind Kind, string? Name, string[][] Words, bool Optional);

    /// <summary>Classes of verbs, each the forms a sentence ends or joins with.</summary>
    private static readonly Dictionary<string, string[][]> Verbs = new()
    {
        ["do"] = Forms("می کند|می کنند|میکند|میکنند|کند|کنند|می نماید|می نمایند|نماید|نمایند|می کنه|می کنن|میکنه|میکنن|کنه|کنن|بکند|بکنند|بکنه|بکنن|می دهد|می دهند|میدهد|میدهند|بدهد|بدهند|دهد|دهند"),
        ["did"] = Forms("کرده باشد|کرده باشند|کرده بود|کرده بودند|کرده است|کرد|کردند|کند|کنند|کرده|نمود|نماید|نمایند|بکند|بکنند|کنه|کنن|بکنه|داد|دادند|دهد|دهند|بدهد|بدهند|بده|بدن|بود|باشد"),
        ["didnt"] = Forms("نکرده باشد|نکرده باشند|نکرده است|نکرده بود|نکرد|نکردند|نکند|نکنند|نکرده|نکنه|نکنن|نمی کند|نمی کنند|نمیکند|نداد|ندادند|ندهد|ندهند|نداده|نده|ننماید|ننمایند"),
        ["done"] = Forms("می شود|می شوند|میشود|میشوند|شود|شوند|می گردد|می گردند|میگردد|گردد|گردند|بشود|بشوند|میشه|می شه|بشه|بشن|شه|می گیرد|میگیرد|گیرد|بگیرد|می پذیرد|پذیرد"),
        ["is"] = Forms("می باشد|می باشند|میباشد|باشد|باشند|باشه|است|هست|هستند|بود|بودند|خواهد بود"),
        ["isnt"] = Forms("نمی باشد|نباشد|نباشند|نباشه|نیست|نیستند|نبود|نبودند|نشود|نشد|نشده باشد"),
        ["has"] = Forms("داشته باشد|داشته باشند|داشته باشه|داشته باشن|دارد|دارند|داره|دارن"),
        ["hasnt"] = Forms("ندارد|ندارند|نداره|ندارن|نداشته باشد|نداشته باشند|نیست"),
        ["over"] = Forms("بیشتر از|بیش از|بالای|بالاتر از|فراتر از|مازاد بر"),
        ["under"] = Forms("کمتر از|پایین تر از|پایینتر از|زیر"),
        ["upto"] = Forms("تا سقف|تا مبلغ|تا حد|حداکثر|تا"),
        ["when"] = Forms("در صورتی که|در صورتیکه|در صورت این که|به شرطی که|هنگامی که|زمانی که|وقتی که|وقتی|هر وقت|هر وقت که|هرگاه|بعد از این که|بعد از اینکه|بعد از ان که|بعد از انکه|پس از این که|پس از اینکه|پس از ان که|پس از انکه|بعد این که|بعد اینکه|همین که|به محض این که|به محض اینکه|به محض ان که|چنانچه|اگر"),
        ["if"] = Forms("در صورتی که|در صورتیکه|چنانچه|چنان چه|هرگاه|اگر"),
        ["else"] = Forms("در غیر این صورت|در غیر اینصورت|درغیراینصورت|در غیر ان صورت|وگرنه|و گرنه|والا|در بقیه موارد|در سایر موارد|در باقی موارد|در موارد دیگر|در بقیه حالت ها|در سایر حالت ها"),
        ["rest"] = Forms("بقیه موارد|سایر موارد|موارد دیگر|بقیه مبالغ|سایر مبالغ|بقیه|سایرین|سایر|مابقی|باقی"),
        ["at"] = Forms("هم زمان|همزمان|به طور هم زمان|بطور همزمان"),
    };

    private static string[][] Forms(string forms) => [.. forms.Split('|').Select(ComposerText.Words).OrderByDescending(w => w.Length)];

    private readonly Part[] _parts;
    /// <summary>For each part that must be there, the first words it may begin with: a quick look before matching.</summary>
    private readonly HashSet<string>[] _needs;
    public bool Anchored { get; }

    public WayPattern(string pattern)
    {
        _parts = [.. pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Read)];
        Anchored = _parts[0].Kind == Kind.Start;
        _needs = [.. _parts.Where(p => p is { Kind: Kind.Words, Optional: false }).Select(p => p.Words.Select(w => w[0]).ToHashSet(StringComparer.Ordinal))];
    }

    private static Part Read(string part)
    {
        if (part == "^") return new(Kind.Start, null, [], false);
        if (part == "$") return new(Kind.End, null, [], false);
        if (part == ".") return new(Kind.Next, null, [], false);
        if (part == "،") return new(Kind.Pause, null, [], false);
        var optional = part.EndsWith('?');
        if (optional) part = part[..^1];
        if (part.StartsWith('<')) return new(Kind.Words, null, Verbs[part[1..^1]], optional);
        if (!part.StartsWith('{')) return new(Kind.Words, null, [.. part.Split('/').Select(w => ComposerText.Words(w.Replace('_', ' '))).Where(w => w.Length > 0).OrderByDescending(w => w.Length)], optional);
        var name = part[1..^1];
        if (name.Contains('}') || name.Contains('/')) throw new ArgumentException("not a part of a way: " + part);
        if (name.EndsWith('$')) return new(Kind.Rest, name[..^1], [], optional);
        var kind = name.TrimEnd('2', '3', '4') switch
        {
            "who" => Kind.Who, "app" => Kind.Applicant, "num" => Kind.Number, "dur" => Kind.Duration, "w" => Kind.Work, "ok" => Kind.Approve, "opt" => Kind.Option, "things" => Kind.Things, _ => Kind.Any,
        };
        return new(kind, name, [], optional);
    }

    /// <summary>Could these words hold it at all?</summary>
    public bool May(HashSet<string> words) => _needs.All(n => n.Overlaps(words));

    /// <summary>Every place it fits, from a word of a sentence on: where it ends, and what its names stand for.</summary>
    public IEnumerable<(int End, Dictionary<string, (int From, int To)> Of)> Match(IWayWords text, int start)
    {
        var of = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var end in Go(text, 0, start, text.SentenceEnd(start), of)) yield return (end, of);
    }

    /// <summary>Most words of a part named freely.</summary>
    private const int MaxFree = 16;

    private IEnumerable<int> Go(IWayWords t, int p, int i, int limit, Dictionary<string, (int, int)> of)
    {
        if (p == _parts.Length) { yield return i; yield break; }
        var part = _parts[p];
        IEnumerable<int> As(int to)
        {
            if (part.Name is { } name) of[name] = (i, to);
            foreach (var end in Go(t, p + 1, to, limit, of)) yield return end;
            if (part.Name is { } was) of.Remove(was);
        }
        switch (part.Kind)
        {
            case Kind.Start:
                if (t.Begins(i)) foreach (var e in Go(t, p + 1, i, limit, of)) yield return e;
                yield break;
            case Kind.End:
                if (i == limit) foreach (var e in Go(t, p + 1, i, limit, of)) yield return e;
                yield break;
            case Kind.Next:
                // («هم‌زمان با آن …»: what opens it may be what the way is about)
                if (i == limit && i < t.Count) foreach (var at in t.After(i) is var after && after == i ? new[] { i } : [i, after]) foreach (var e in Go(t, p + 1, at, t.SentenceEnd(i), of)) yield return e;
                yield break;
            case Kind.Pause:
                if (i < limit && t.Pause(i)) foreach (var e in Go(t, p + 1, i, limit, of)) yield return e;
                yield break;
            case Kind.Rest:
                if (i < limit || part.Optional) foreach (var e in As(limit)) yield return e;
                yield break;
            case Kind.Any:
                if (part.Optional) foreach (var e in Go(t, p + 1, i, limit, of)) yield return e;
                for (var to = i + 1; to <= Math.Min(limit, i + MaxFree); to++) foreach (var e in As(to)) yield return e;
                yield break;
            case Kind.Words:
                if (i < limit)
                    foreach (var words in part.Words)
                        if (i + words.Length <= limit && Enumerable.Range(0, words.Length).All(k => t.Word(i + k) == words[k]))
                            foreach (var e in As(i + words.Length)) yield return e;
                break;
            default:
                if (i < limit)
                    foreach (var to in part.Kind switch
                    {
                        Kind.Who => t.WhoAt(i, limit), Kind.Applicant => t.ApplicantAt(i, limit), Kind.Number => t.NumberAt(i, limit), Kind.Duration => t.DurationAt(i, limit), Kind.Work => t.WorkAt(i),
                        Kind.Approve => t.ApproveAt(i), Kind.Option => t.OptionAt(i, limit), _ => t.ThingsAt(i, limit),
                    })
                        if (to <= limit) foreach (var e in As(to)) yield return e;
                break;
        }
        if (part.Optional) foreach (var e in Go(t, p + 1, i, limit, of)) yield return e;
    }
}

/// <summary>What a <see cref="WayPattern"/> asks of the text it is matched against: places are its words, ends stand after the last.</summary>
internal interface IWayWords
{
    int Count { get; }
    string Word(int i);
    int SentenceEnd(int i);
    /// <summary>The first word of a sentence, or the first after what only opens it («و»، «سپس»).</summary>
    bool Begins(int i);
    /// <summary>The place after what only opens the sentence that begins here.</summary>
    int After(int i);
    bool Pause(int i);
    IEnumerable<int> WhoAt(int i, int limit);
    IEnumerable<int> ApplicantAt(int i, int limit);
    IEnumerable<int> NumberAt(int i, int limit);
    IEnumerable<int> DurationAt(int i, int limit);
    IEnumerable<int> WorkAt(int i);
    IEnumerable<int> ApproveAt(int i);
    IEnumerable<int> OptionAt(int i, int limit);
    IEnumerable<int> ThingsAt(int i, int limit);
}
