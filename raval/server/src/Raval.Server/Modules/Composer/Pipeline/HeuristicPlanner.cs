using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>
/// The plan without a model (docs/spec/COMPOSER.md §2, «No model, or the setting is off»): one step per sentence or clause
/// of the description, as <c>ProcessAi</c>'s rule-based draft splits it — approval words make an approval, «اطلاع /
/// پیامک / ایمیل» a notification —, who does it read from the words (a role of the catalog by name, «مدیر» → the
/// initiator's manager, «متقاضی» → the initiator, else the words before the verb, which the directory resolves or asks
/// about), «اگر … بیش از …» an amount condition the step is kept to, «در صورت تأیید / رد» a condition on the last
/// approval's outcome; and the fields from the description's lists, as <c>FormAi.FromRules</c> builds them. Nothing
/// here is guessed beyond the words: what it cannot read stays in the step's name for the person to see.
/// </summary>
public static partial class HeuristicPlanner
{
    /// <summary>The note the page shows when the plan was built this way.</summary>
    public const string Note = "هوش مصنوعی در دسترس نبود؛ پیش‌نویس ساده‌ای از جمله‌های شرح ساخته شد.";

    private const int MaxParts = 15;
    private const int NameLength = 60;

    [GeneratedRegex(@"\n+|(?:^|\s)(?:[0-9۰-۹]+[\.\)\-])\s+|\s(?:سپس|بعد از آن|پس از آن|و بعد|در نهایت|و در پایان|و سپس)\s|[.؛;]\s*", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex StepSplit();

    [GeneratedRegex(@"^\s*(?:و\s+)?(?:اگر|در\s+صورتی\s*که|درصورتی[\u200c ]?که|چنانچه|هرگاه|در\s+صورت|در\s+غیر\s+این\s+صورت)(?=\s|$)", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex ConditionLead();

    // (the field is words — up to twelve — between runs of space, so a run is read once: a field of any letters, spaces
    // included, had the text tried every way of cutting a run of spaces in three, minutes for one long run after «اگر»)
    [GeneratedRegex(@"(?:^|\s)(?:اگر|در\s+صورتی\s*که|درصورتی[\u200c ]?که|چنانچه|هرگاه)\s+(?<field>[^\s،,]+(?:\s+[^\s،,]+){0,11}?)\s+(?<op>بیش\s+از|بیشتر\s+از|بالاتر\s+از|بالای|فراتر\s+از|کم[\u200c ]?تر\s+از|پایین[\u200c ]?تر\s+از|زیر|حداقل|دست[\u200c ]?کم|حداکثر|برابر\s+با|برابر|مساوی\s+با|مساوی)\s+(?<value>[0-9۰-۹][0-9۰-۹٬,\.]*(?:\s*(?:هزار|میلیون|میلیارد))*(?:\s*(?:ریال|تومان|روز|ماه|سال|درصد))?)(?:\s+(?:بود|باشد|شد|است|بشود|گردد|باشند))?", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex AmountCondition();

    [GeneratedRegex(@"^\s*(?:و\s+)?(?:در\s+صورت\s+(?:تأیید|تایید|موافقت)|اگر\s+(?:تأیید|تایید|موافقت)\s+(?:شد|کرد|کند|شود))(?=\s|$|،|,)", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex OnApproval();

    [GeneratedRegex(@"^\s*(?:و\s+)?(?:در\s+صورت\s+(?:رد|عدم\s+(?:تأیید|تایید|موافقت))|اگر\s+رد\s+(?:شد|کرد|کند|شود)|در\s+غیر\s+این\s+صورت)(?=\s|$|،|,)", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex OnRejection();

    [GeneratedRegex(@"\((?<l>[^()]{2,300})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Parenthesised();

    [GeneratedRegex(@"(?:شامل|با\s+فیلدهای|با\s+موارد|دارای|با\s+اطلاعات|اطلاعاتی\s+(?:مانند|مثل|چون)|مانند|مثل)\s*[:：]?\s*(?<l>[^.؛;\n()]+)", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Introduced();

    private static readonly HashSet<string> Verbs =
    [
        "کند", "کنند", "شود", "شوند", "دهد", "دهند", "گیرد", "گیرند", "نماید", "نمایند", "گردد", "گردند", "رود", "یابد", "است", "بود", "باشد",
        "شد", "کرد", "داد", "کنید", "دارد", "میکند", "میشود", "میدهد",
    ];

    /// <summary>Words that end the performer's name at the start of a clause: the work itself, objects and particles.</summary>
    private static readonly HashSet<string> SubjectEnds =
    [
        "را", "به", "از", "برای", "در", "با", "که", "و", "تا", "بررسی", "تایید", "ثبت", "ارسال", "اعلام", "امضا", "پر", "تکمیل", "صدور", "صادر",
        "پرداخت", "واریز", "اطلاع", "تحویل", "دریافت", "کنترل", "محاسبه", "انجام", "رسیدگی", "موافقت", "تصویب", "ارجاع", "ثبت", "مشاهده", "تهیه",
        "اقدام", "پیگیری", "مطالعه", "درج", "وارد", "نظر", "اظهار", "می",
    ];

    // ================================================================== steps

    /// <summary>The steps (and a name) from the description and the person's later instructions, which are read as more
    /// sentences.</summary>
    public static ComposerPlan Plan(string description, IReadOnlyList<string> instructions, CatalogSnapshot? catalog, string? name, CancellationToken ct = default)
    {
        // (what says nothing is folded first, as for the rules; a text that takes a pattern past its time gives no steps, and the person
        // writes it again: nothing is thrown at them)
        try { return Sentences(Reading.PlainText.Fold(description), [.. instructions.Select(Reading.PlainText.Fold)], catalog, name, ct); }
        catch (RegexMatchTimeoutException) { return new ComposerPlan { Name = Clean(name) ?? "فرایند پیشنهادی" }; }
    }

    private static ComposerPlan Sentences(string description, IReadOnlyList<string> instructions, CatalogSnapshot? catalog, string? name, CancellationToken ct)
    {
        var (title, body) = Title(description);
        var text = string.Join("\n", new[] { body }.Concat(instructions));
        var parts = Parts(text);
        var roles = (catalog?.Roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r.Name)).OrderByDescending(r => r.Name.Length).ToList();
        var plan = new ComposerPlan { Name = Clean(name) ?? title ?? "فرایند پیشنهادی" };
        var n = 0;
        PlanStep? lastApproval = null;
        for (var i = 0; i < parts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var part = parts[i];
            PlanCondition? onlyIf = null;
            var rest = part;
            if (OnApproval().Match(rest) is { Success: true } yes && lastApproval is not null)
            {
                onlyIf = new PlanCondition { Text = yes.Value.Trim(' ', '،', ','), Step = lastApproval.Id, Outcome = "approve" };
                rest = rest[(yes.Index + yes.Length)..];
            }
            else if (OnRejection().Match(rest) is { Success: true } no && lastApproval is not null)
            {
                onlyIf = new PlanCondition { Text = no.Value.Trim(' ', '،', ','), Step = lastApproval.Id, Outcome = "reject" };
                // the case goes on after a rejection, to the steps kept to it
                lastApproval.OnReject = "continue";
                rest = rest[(no.Index + no.Length)..];
            }
            else if (AmountCondition().Match(rest) is { Success: true } amount)
            {
                onlyIf = Read(amount);
                rest = rest.Remove(amount.Index, amount.Length);
            }
            rest = rest.Trim(' ', '،', ',', '-', '•', ':');
            if (rest.Length < 3) continue;
            var words = ComposerText.Norm(rest);
            var kind = Has(words, "تایید", "موافقت", "تصویب") ? StepKinds.Approval
                : Has(words, "اطلاع", "پیامک", "ایمیل", "رایانامه", "اعلام") ? StepKinds.Notify
                : StepKinds.Task;
            var actor = Actor(rest, words, roles);
            // the first sentence of a longer description in which the initiator fills the request is the start, not a step
            if (i == 0 && parts.Count > 1 && onlyIf is null && actor?.Kind == ActorKinds.Initiator && kind == StepKinds.Task
                && Has(words, "فرم", "درخواست", "ثبت", "پر", "تکمیل", "ارسال", "وارد"))
                continue;
            var step = new PlanStep { Id = "s" + ++n, Name = Short(rest), Kind = kind, OnlyIf = onlyIf };
            if (kind == StepKinds.Notify)
                step.Notice = new PlanNotice
                {
                    To = actor,
                    Message = Short(rest),
                    Channel = Has(words, "پیامک") ? "sms" : Has(words, "ایمیل", "رایانامه") ? "email" : "inbox",
                };
            else
            {
                step.Actor = actor ?? new PlanActor { Text = Short(rest), Kind = ActorKinds.Role };
                step.Due = "P2D";
            }
            if (kind == StepKinds.Approval)
            {
                step.OnReject = "end";
                lastApproval = step;
            }
            plan.Steps.Add(step);
        }
        if (plan.Steps.Count == 0)
        {
            // a single sentence that only says the initiator fills the request: it is the one step
            var only = Short(parts.FirstOrDefault() ?? description);
            plan.Steps.Add(new PlanStep
            {
                Id = "s1", Name = only, Kind = StepKinds.Task, Due = "P2D",
                Actor = Actor(only, ComposerText.Norm(only), roles) ?? new PlanActor { Text = only, Kind = ActorKinds.Role },
            });
        }
        return plan;
    }

    /// <summary>«درخواست وام: …» → the name «درخواست وام» and the rest; no name when the text does not start with one.</summary>
    private static (string? Title, string Body) Title(string description)
    {
        var colon = description.IndexOfAny([':', '：']);
        if (colon is > 0 and < 80)
        {
            var head = description[..colon].Trim();
            if (head.Length > 0 && head.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 8 && !head.Contains('\n'))
                return (Clean(head), description[(colon + 1)..]);
        }
        return (null, description);
    }

    /// <summary>The description's sentences, then their clauses: «،» separates two steps when both sides say what someone
    /// does (a verb); a clause without one is a list and stays with the clause before it; a bare condition joins the
    /// clause after it.</summary>
    private static List<string> Parts(string text)
    {
        var parts = new List<string>();
        foreach (var sentence in StepSplit().Split(text).Select(p => p.Trim(' ', '،', ',', '-', '•')).Where(p => p.Length >= 4))
        {
            var merged = new List<string>();
            string? pending = null;
            foreach (var raw in sentence.Split(['،', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var clause = pending is null ? raw : pending + "، " + raw;
                pending = null;
                if (ConditionLead().IsMatch(clause) && !HasAction(clause)) { pending = clause; continue; }
                if (merged.Count > 0 && !HasVerb(clause)) merged[^1] += "، " + clause;
                else merged.Add(clause);
            }
            if (pending is not null)
            {
                if (merged.Count > 0) merged[^1] += "، " + pending;
                else merged.Add(pending);
            }
            parts.AddRange(merged.Where(p => p.Length >= 4));
            if (parts.Count >= MaxParts) break;
        }
        return parts.Take(MaxParts).ToList();
    }

    private static bool HasVerb(string clause)
    {
        var tokens = ComposerText.Norm(clause).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t == "می" || Verbs.Contains(t));
    }

    /// <summary>A clause that holds a condition and also says what happens («اگر … بود رئیس شعبه تأیید می‌کند»).</summary>
    private static bool HasAction(string clause)
    {
        var rest = clause;
        if (AmountCondition().Match(rest) is { Success: true } m) rest = rest.Remove(m.Index, m.Length);
        else if (OnApproval().Match(rest) is { Success: true } a) rest = rest[(a.Index + a.Length)..];
        else if (OnRejection().Match(rest) is { Success: true } r) rest = rest[(r.Index + r.Length)..];
        else return HasVerb(ConditionLead().Replace(rest, "")) && ComposerText.Words(rest).Length > 6;
        return HasVerb(rest);
    }

    private static bool Has(string normalized, params string[] words) => words.Any(w => ComposerText.ContainsWords(normalized, w));

    /// <summary>Who does a clause: a role of the catalog it names, the initiator's manager, the initiator, else the words
    /// before the verb as a role's name for the directory to resolve (or ask about).</summary>
    private static PlanActor? Actor(string clause, string words, List<CatalogRole> roles)
    {
        foreach (var r in roles)
            if (ComposerText.ContainsWords(words, r.Name)) return new PlanActor { Text = r.Name, Kind = ActorKinds.Role, Name = r.Name };
        if (Has(words, "مدیر واحد")) return new PlanActor { Text = "مدیر واحد", Kind = ActorKinds.UnitManager };
        if (Has(words, "مدیر مستقیم") || Subject(clause) is { } s && ComposerText.Norm(s) is "مدیر" or "مدیر متقاضی")
            return new PlanActor { Text = "مدیر مستقیم", Kind = ActorKinds.InitiatorManager };
        if (Has(words, "متقاضی") || Has(words, "اغازگر") || Has(words, "درخواست دهنده"))
            return new PlanActor { Text = "متقاضی", Kind = ActorKinds.Initiator };
        if (Subject(clause) is not { } subject) return null;
        var tokens = subject.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // «کارشناس اعتبارات شعبه»: the role, in the initiator's unit of that kind
        if (tokens.Length >= 3 && ComposerText.Norm(tokens[^1]) is "شعبه" or "اداره" or "واحد")
            return new PlanActor { Text = subject, Kind = ActorKinds.Role, Name = string.Join(' ', tokens[..^1]), Unit = tokens[^1] };
        return new PlanActor { Text = subject, Kind = ActorKinds.Role, Name = subject };
    }

    /// <summary>The words at the start of a clause, before the work it names (one to four words), or null.</summary>
    private static string? Subject(string clause)
    {
        var tokens = clause.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var taken = new List<string>();
        foreach (var t in tokens)
        {
            var n = ComposerText.Norm(t);
            if (n.Length == 0) continue;
            var first = n.Split(' ')[0];
            if (SubjectEnds.Contains(first) || Verbs.Contains(first) || first.StartsWith("می", StringComparison.Ordinal) && n.Contains(' ')) break;
            taken.Add(t.Trim('،', ',', ':', '«', '»'));
            if (taken.Count > 4) return null;
        }
        return taken.Count is >= 1 and <= 4 ? string.Join(' ', taken) : null;
    }

    // ================================================================== conditions

    /// <summary>An amount condition in words («اگر مبلغ بیش از ۵۰۰ میلیون ریال بود») → field, operator and the value as
    /// written (the compiler reads Persian amounts); null when the sentence holds none.</summary>
    public static PlanCondition? Condition(string sentence) =>
        AmountCondition().Match(sentence) is { Success: true } m ? Read(m) : null;

    private static PlanCondition Read(Match m)
    {
        var op = ComposerText.Norm(m.Groups["op"].Value).Replace(" ", "") switch
        {
            "بیشاز" or "بیشتراز" or "بالاتراز" or "بالای" or "فراتراز" => ConditionOps.Gt,
            "کمتراز" or "پایینتراز" or "زیر" => ConditionOps.Lt,
            "حداقل" or "دستکم" => ConditionOps.Gte,
            "حداکثر" => ConditionOps.Lte,
            _ => ConditionOps.Eq,
        };
        var field = m.Groups["field"].Value.Trim();
        return new PlanCondition { Text = m.Value.Trim(), Field = field, Op = op, Value = m.Groups["value"].Value.Trim() };
    }

    // ================================================================== fields

    /// <summary>
    /// The forms without a model: the fields the description lists («شامل …», «با اطلاعات …», a list in parentheses), each
    /// built as <c>FormAi.FromRules</c> builds a field (type and sensitivity from its label) and entered by the step whose
    /// sentence lists it (the start when it is the first sentence or the initiator's); then what the steps enter and the
    /// conditions compare (<see cref="PlanParser.EnsureForms"/>).
    /// </summary>
    public static List<PlanForm> Forms(ComposerPlan plan, string description, IReadOnlyList<string> instructions)
    {
        var caseForm = new PlanForm { Ref = "case", Title = string.IsNullOrWhiteSpace(plan.Name) ? "فرم درخواست" : "فرم " + plan.Name, Role = FormRoles.Case };
        var section = new PlanSection { Title = "اطلاعات درخواست" };
        var steps = PlanParser.Flatten(plan.Steps).ToList();
        var (_, body) = Title(description);
        var sentences = Parts(string.Join("\n", new[] { body }.Concat(instructions)));
        for (var i = 0; i < sentences.Count; i++)
        {
            var items = ListItems(sentences[i]);
            if (items.Count == 0) continue;
            var words = ComposerText.Norm(sentences[i]);
            var owner = i == 0 || Has(words, "متقاضی") ? null : steps.FirstOrDefault(s => words.Contains(ComposerText.Norm(s.Name.TrimEnd('…')), StringComparison.Ordinal));
            var (_, schema) = FormAi.FromRules(string.Join("\n", items));
            foreach (var c in (schema["components"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var label = PlanParser.Short(PlanParser.Str(c["label"]), 80);
                if (label is null || section.Fields.Any(f => PlanParser.SameLabel(f.Label, label))) continue;
                section.Fields.Add(new PlanField
                {
                    Label = label,
                    Type = PlanParser.Str(c["type"]) ?? "text",
                    Options = (c["options"] as JsonArray ?? []).OfType<JsonObject>().Select(o => PlanParser.Str(o["label"])).OfType<string>().ToList(),
                    Step = owner?.Id ?? "start",
                });
            }
        }
        if (section.Fields.Count > 0) caseForm.Sections.Add(section);
        return [caseForm];
    }

    /// <summary>The items of the lists a sentence holds: up to five words each, no verbs, the last «و» of a list splitting
    /// its last two items («نام، کد ملی و مبلغ وام»).</summary>
    private static List<string> ListItems(string sentence)
    {
        var lists = new List<string>();
        foreach (Match m in Parenthesised().Matches(sentence)) lists.Add(m.Groups["l"].Value);
        foreach (Match m in Introduced().Matches(sentence)) lists.Add(m.Groups["l"].Value);
        var items = new List<string>();
        foreach (var list in lists)
        {
            var parts = list.Split(['،', ',', '؛'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count == 0) continue;
            // the list ends where the sentence goes on («… و مبلغ وام را وارد می‌کند»)
            parts[^1] = UntilVerb(parts[^1]);
            var last = parts[^1];
            var and = last.LastIndexOf(" و ", StringComparison.Ordinal);
            if (and > 0 && ComposerText.Norm(last) != "نام و نام خانوادگی")
            {
                parts[^1] = last[..and].Trim();
                parts.Add(last[(and + 3)..].Trim());
            }
            if (parts.Count < 2 && lists.Count == 1 && !list.Contains('،') && !list.Contains(',')) continue;
            foreach (var p in parts.Select(UntilVerb))
            {
                var words = p.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length is 0 or > 5 || HasVerb(p)) continue;
                if (!items.Any(x => PlanParser.SameLabel(x, p))) items.Add(p);
            }
        }
        return items;
    }

    /// <summary>The words before the first verb or object marker.</summary>
    private static string UntilVerb(string s)
    {
        var tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (var t in tokens)
        {
            var n = ComposerText.Norm(t).Split(' ')[0];
            if (n is "را" or "می" || Verbs.Contains(n) || n.StartsWith("می", StringComparison.Ordinal) && ComposerText.Norm(t).Contains(' ')) break;
            kept.Add(t);
        }
        return string.Join(' ', kept).Trim(' ', '.', '-');
    }

    private static string? Clean(string? s) => PlanParser.Short(s, 120);

    /// <summary>A step's name from its clause: cleaned, cut at a word before <see cref="NameLength"/> characters.</summary>
    private static string Short(string clause)
    {
        var c = PersianText.Clean(clause).Trim(' ', '،', ',', '.', '-');
        if (c.Length <= NameLength) return c;
        var cut = c.LastIndexOf(' ', NameLength);
        return (cut > 20 ? c[..cut] : c[..NameLength]).TrimEnd('،', ',', ' ') + "…";
    }
}
