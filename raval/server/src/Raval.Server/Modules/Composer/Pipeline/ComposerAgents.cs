using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Ai;
using Raval.Core.Persian;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>
/// The composer's agents (docs/spec/COMPOSER.md §2, §4): the process agent (steps and who does them), the form agent
/// (forms and fields) and the critic — each a Persian prompt and a small, flat JSON schema a 4B model can follow (no
/// <c>$ref</c>: llama.cpp turns the schema into a grammar). Every prompt is built to fit <see cref="Budget"/>, the
/// brownout context, so critical memory pressure never cuts it: the catalog's hints go first (least relevant line
/// first), an optional description next, and a description too long for one call reaches the process and form agents in
/// parts, one call per run of the job, never cut. Only the description, the person's instructions and names from the
/// catalog reach a model; the critic reads the composition with the description's own words where the directory named
/// a person.
/// </summary>
public sealed class ComposerAgents(IAiGateway ai)
{
    /// <summary>Most a plan's answer may take (the slot's context shrinks it further when the prompt is long).</summary>
    public const int PlanAnswerTokens = 2500;
    public const int ReviewAnswerTokens = 1000;
    /// <summary>Characters of hints the gather stage keeps per agent (about 800 tokens of Persian names).</summary>
    public const int HintChars = 2000;
    /// <summary>Room kept in a part's prompt for the steps the earlier parts made.</summary>
    private const int EarlierTokens = 400;
    /// <summary>Room kept for the words around the sections (titles, the part's number).</summary>
    private const int FramingTokens = 120;
    /// <summary>A part smaller than this is not worth a call: the prompt does not fit, the stage builds without the model.</summary>
    private const int MinPartTokens = 200;

    /// <summary>What a proposal of a name and a few fields may take.</summary>
    public const int MissingAnswerTokens = 400;
    /// <summary>The form agent asked only for what the text leaves open (<see cref="Missing"/>).</summary>
    public const string MissingAgent = "missing";

    /// <summary>What every prompt must fit: the brownout context (<see cref="AiSettings.BrownoutContextTokens"/>), at most
    /// 3000 tokens so that a small slot still has room for the answer.</summary>
    public static int Budget(AiSettings s) => Math.Clamp(s.BrownoutContextTokens, 1000, 3000);

    /// <summary>Asks an agent for its JSON. The features are literal, one per agent and one for repairs, so the AI settings
    /// can switch each and the usage page tells them apart.</summary>
    public Task<JsonNode> Ask(string agent, bool repair, Guid ownerId, List<ChatMessage> messages, CancellationToken ct)
    {
        var caller = agent switch
        {
            ComposerStages.Review => new AiCaller(ownerId, "process.compose.review", AiPriority.Interactive),
            _ when repair => new AiCaller(ownerId, "process.compose.repair", AiPriority.Interactive),
            ComposerStages.Forms or MissingAgent => new AiCaller(ownerId, "process.compose.forms", AiPriority.Interactive),
            _ => new AiCaller(ownerId, "process.compose.structure", AiPriority.Interactive),
        };
        var schema = agent switch
        {
            ComposerStages.Review => ReviewSchema,
            ComposerStages.Forms => FormsSchema,
            MissingAgent => MissingSchema,
            _ => StructureSchema,
        };
        var tokens = agent switch { ComposerStages.Review => ReviewAnswerTokens, MissingAgent => MissingAnswerTokens, _ => PlanAnswerTokens };
        return ai.ChatJson(messages, schema, caller, tokens, ct: ct);
    }

    // ================================================================== prompts

    public const string StructurePrompt = """
        تو طراح فرایندهای بانکی هستی. از شرح فارسی یک فرایند، مراحل آن را به ترتیب انجام به صورت JSON بنویس.
        - هر مرحله id لاتین یکتا (s1، s2، …)، name فارسی کوتاه با فعل و kind دارد: task کار، approval تأیید یا رد، notify اطلاع‌رسانی، wait انتظار، decision شاخه‌های شرطی، parallel کارهای هم‌زمان، operation کار سامانه، end پایان.
        - actor انجام‌دهنده است: text همان عبارت شرح؛ kind یکی از person شخص، group گروه، role سمت (مثل رئیس شعبه)، unit واحد، unitManager مدیر واحد، initiator متقاضی، initiatorManager مدیر مستقیم متقاضی، managerChain مدیران بالاتر با levels، previousManager مدیر انجام‌دهندهٔ مرحلهٔ قبل، sameAs همان انجام‌دهندهٔ مرحلهٔ step، skill مهارت، system سامانه؛ name نام سمت، گروه، واحد یا شخص؛ unit واحد یا نوع واحد (مثل شعبه).
        - کسی را که در شرح نیامده نساز. مرحلهٔ پرکردن فرم درخواست به دست متقاضی، آغاز فرایند است و مرحله نیست.
        - fills برچسب فارسی اطلاعاتی است که مرحله وارد می‌کند.
        - onlyIf شرط مرحله‌ای است که فقط گاهی انجام می‌شود: field برچسب فارسی، op یکی از gt، gte، lt، lte، eq، neq، in، empty، notEmpty، isTrue، isFalse، contains، و value همان‌طور که در شرح آمده؛ برای نتیجهٔ یک تأیید step و outcome (approve یا reject).
        - onReject برای approval: end پایان، initiator بازگشت به متقاضی برای اصلاح، previous مرحلهٔ قبل، continue ادامه.
        - decision و parallel شاخه دارند (branches با name، when، otherwise و steps)؛ شاخه درون شاخه نگذار.
        - مهلت‌ها (due، caseDue، wait) به ISO 8601: P2D دو روز، PT4H چهار ساعت؛ یا روزی که در فرم وارد شده، با برچسبش: «[تاریخ تحویل]»، سه روز پیش از آن «[تاریخ تحویل] - P3D».
        - escalation برای وقتی است که کار در مهلتش انجام نشود: after چقدر پس از مهلت (خالی: همان پایان مهلت)؛ action یکی از remind یادآوری، notify خبر به to، reassign سپردن به to، end پایان پرونده، continue ادامه بدون او.
        """;

    public static readonly string FormsPrompt = $"""
        تو طراح فرم‌های بانکی هستی. برای فرایندی که شرح و مراحلش آمده، فرم‌ها و فیلدها را به صورت JSON بنویس.
        - یک فرم پرونده با ref «case» و role «case» همهٔ اطلاعات پرونده را دارد. فرم مرحله (role «step» و step شناسهٔ مرحله) فقط برای اطلاعاتی است که تنها همان مرحله دارد، مثل صورت‌جلسهٔ کمیته.
        - هر فیلد label فارسی و type یکی از این‌ها دارد: {string.Join("، ", PlanParser.FieldTypes)}؛ required، options برای گزینه‌ها، و step: «start» اگر متقاضی در آغاز وارد می‌کند، یا شناسهٔ مرحله‌ای که آن را وارد می‌کند.
        - برای اطلاعاتی که هر مرحله وارد می‌کند و هر فیلدی که شرط‌ها مقایسه می‌کنند فیلدی با همان برچسب بساز.
        - اگر فیلد یا فرم موجودی به کار می‌آید، existing را برچسب یا کلید آن بگذار؛ برای انتخاب از فهرستی موجود type را lookup و lookup را عنوان فهرست بگذار.
        - فیلد تکراری و مقدار نمونه ننویس.
        """;

    public const string ReviewPrompt = """
        تو بازبین فرایندهای بانکی هستی. فرایند ساخته‌شده را با شرح آن مقایسه کن و ایرادها را به صورت JSON بنویس.
        - severity «high» فقط برای ایرادی است که فرایند را نادرست می‌کند: مرحله‌ای از شرح نیامده، انجام‌دهنده یا شرطی نادرست است، یا اطلاعاتی که مرحله‌ای لازم دارد در فرم نیست.
        - severity «low» برای پیشنهاد است (مهلت، نام بهتر، اطلاع‌رسانی).
        - about یکی از step، actor، form، field، condition، general؛ message فارسی و کوتاه؛ fix کاری که باید کرد.
        - اگر ایرادی نیست، issues خالی باشد؛ حداکثر ۸ ایراد بنویس.
        """;

    public static readonly string MissingPrompt = $"""
        تو طراح فرایندهای بانکی هستی. فرایندی از روی شرح کاربر ساخته شده و فقط چند چیز کم دارد؛ همان‌ها را به صورت JSON بنویس.
        - name: نام کوتاه فرایند (دو تا شش کلمه) با واژه‌های خود شرح، بدون نام اشخاص.
        - fields: اطلاعاتی که آغازکننده باید در فرم شروع وارد کند، حداکثر ۶ مورد و فقط آنچه این کار بدون آن پیش نمی‌رود؛ هر کدام label فارسی کوتاه، type یکی از این‌ها: {string.Join("، ", PlanParser.FieldTypes.Where(t => t != "lookup"))}، و برای انتخابی‌ها options.
        - چیزی را که مراحل وارد می‌کنند تکرار نکن. اگر چیزی خواسته نشده، ننویس.
        """;

    private const string HintsTitle = "نام‌های موجود در سامانه (فقط اگر به شرح مربوط است به کار ببر):";

    // ================================================================== the process agent

    /// <summary>One part of a description the process agent reads in parts: its place, and the steps the earlier parts made.</summary>
    public sealed record PartOf(int Index, int Count, IReadOnlyList<PlanStep> Earlier);

    /// <summary>
    /// The process agent from the description (or one part of it): the person's instructions come with the whole
    /// description or its last part, the hints while they fit. Null when it does not fit even without hints.
    /// </summary>
    public static List<ChatMessage>? Structure(string text, IReadOnlyList<string> instructions, PartOf? part, string? hints, int budget)
    {
        var sections = new List<string>
        {
            (part is { Count: > 1 } p ? $"شرح فرایند، بخش {Fa(p.Index + 1)} از {Fa(p.Count)}:" : "شرح فرایند:") + "\n" + text.Trim(),
        };
        if (part is { Index: > 0 } later && Earlier(later.Earlier) is { Length: > 0 } earlier)
            sections.Add("مراحلی که از بخش‌های پیشین ساخته شده‌اند:\n" + earlier
                + "\nفقط مراحلی را بنویس که این بخش می‌گوید، با شناسه‌هایی جز این‌ها؛ شرط‌ها و sameAs می‌توانند به این مراحل اشاره کنند.");
        if ((part is null || part.Index == part.Count - 1) && instructions.Count > 0)
            sections.Add("خواسته‌های بعدی کاربر:\n" + Lines(instructions));
        return Fit(StructurePrompt, sections, [], hints, budget);
    }

    /// <summary>The token room a part of the description has in the process agent's prompt.</summary>
    public static int StructurePartTokens(IReadOnlyList<string> instructions, int budget) =>
        budget - Tokens(StructurePrompt) - FramingTokens - EarlierTokens - (instructions.Count > 0 ? TokenEstimator.Estimate(Lines(instructions)) : 0);

    /// <summary>
    /// The process agent asked again with its earlier answer: the person's new instructions to apply to it («مرحلهٔ حقوقی را
    /// هم اضافه کن»), keeping the ids of the steps that stay (so answers to questions about them keep). The description
    /// comes when it fits. Null when the answer and the instructions do not fit.
    /// </summary>
    public static List<ChatMessage>? StructureRevision(JsonObject earlier, string description, IReadOnlyList<string> instructions, string? hints, int budget) =>
        Fit(StructurePrompt,
            [
                "پاسخ پیشین تو:\n" + Json(earlier),
                "خواسته‌های تازهٔ کاربر؛ همهٔ JSON را با این تغییرها دوباره بنویس و شناسهٔ مراحلی را که می‌مانند تغییر نده:\n" + Lines(instructions),
            ],
            ["شرح فرایند:\n" + description.Trim()], hints, budget);

    // ================================================================== the form agent

    /// <summary>The form agent from the description (or one part of it) and the plan's steps; null when it does not fit.</summary>
    public static List<ChatMessage>? Forms(string text, PartOf? part, string steps, IReadOnlyList<string> instructions, string? hints, int budget)
    {
        var sections = new List<string>
        {
            (part is { Count: > 1 } p ? $"شرح فرایند، بخش {Fa(p.Index + 1)} از {Fa(p.Count)} (فقط فیلدهایی را بنویس که این بخش می‌گوید):" : "شرح فرایند:") + "\n" + text.Trim(),
            "مراحل فرایند:\n" + steps,
        };
        if ((part is null || part.Index == part.Count - 1) && instructions.Count > 0)
            sections.Add("خواسته‌های بعدی کاربر:\n" + Lines(instructions));
        return Fit(FormsPrompt, sections, [], hints, budget);
    }

    /// <summary>The token room a part of the description has in the form agent's prompt (the steps take theirs first).</summary>
    public static int FormsPartTokens(string steps, IReadOnlyList<string> instructions, int budget) =>
        budget - Tokens(FormsPrompt) - FramingTokens - TokenEstimator.Estimate(steps) - (instructions.Count > 0 ? TokenEstimator.Estimate(Lines(instructions)) : 0);

    /// <summary>The form agent asked again with its earlier forms and the person's new instructions; null when they do not fit.</summary>
    public static List<ChatMessage>? FormsRevision(JsonObject earlier, string steps, string description, IReadOnlyList<string> instructions, string? hints, int budget) =>
        Fit(FormsPrompt,
            [
                "پاسخ پیشین تو:\n" + Json(earlier),
                "مراحل فرایند:\n" + steps,
                "خواسته‌های تازهٔ کاربر؛ همهٔ JSON را با این تغییرها دوباره بنویس:\n" + Lines(instructions),
            ],
            ["شرح فرایند:\n" + description.Trim()], hints, budget);

    /// <summary>What the text leaves open in a plan the rules read: a name, and what whoever starts enters. Null when it does not
    /// fit, or nothing is open.</summary>
    public static List<ChatMessage>? Missing(string description, string steps, bool name, bool fields, string? hints, int budget)
    {
        if (!name && !fields) return null;
        var asked = name && fields ? "name و fields را بنویس." : name ? "فقط name را بنویس." : "فقط fields را بنویس.";
        return Fit(MissingPrompt, ["شرح فرایند:\n" + description.Trim(), "مراحل فرایند:\n" + steps, asked], [], fields ? hints : null, budget);
    }

    // ================================================================== repair

    /// <summary>
    /// A repair (§2 step 5, and the review's extra round): the agent's earlier JSON and the Persian issues to settle, the
    /// steps for the form agent, the description when it fits. Null when the JSON and the issues alone do not fit: the
    /// plan is then too large to repair in one call and the issues stay for the person.
    /// </summary>
    public static List<ChatMessage>? Repair(string agent, JsonObject earlier, IReadOnlyList<string> issues, string? steps, string description,
        string? hints, int budget)
    {
        var sections = new List<string> { "پاسخ پیشین تو:\n" + Json(earlier) };
        if (agent == ComposerStages.Forms && !string.IsNullOrWhiteSpace(steps)) sections.Add("مراحل فرایند:\n" + steps);
        sections.Add("این ایرادها را برطرف کن و همهٔ JSON را دوباره بنویس" + (agent == ComposerStages.Structure ? " (شناسهٔ مراحل را نگه دار)" : "") + ":\n" + Lines(issues));
        return Fit(agent == ComposerStages.Forms ? FormsPrompt : StructurePrompt, sections, ["شرح فرایند:\n" + description.Trim()], hints, budget);
    }

    // ================================================================== review

    /// <summary>The critic: the description and the composition's summary; null when they do not fit together.</summary>
    public static List<ChatMessage>? Review(string description, string summary, int budget) =>
        Fit(ReviewPrompt, ["شرح فرایند:\n" + description.Trim(), "فرایند ساخته‌شده:\n" + summary], [], null, budget);

    /// <summary>
    /// The composition in compact Persian for the critic: each step with its kind, who does it, what it enters, its deadline
    /// and condition, then the forms with their fields' labels and types. A step the directory gave to a person, and whoever
    /// a notice is for, read with the description's own words: no other name of the directory reaches the model.
    /// </summary>
    public static string Summary(Composition c, ComposerPlan plan)
    {
        var words = PlanParser.Flatten(plan.Steps).GroupBy(s => s.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First() is { Kind: StepKinds.Notify } n ? Receiver(n.Notice?.To) : PlanParser.Said(g.First().Actor), StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append("نام: ").AppendLine(c.Name);
        sb.AppendLine("مراحل:");
        foreach (var s in c.Steps)
        {
            var parts = new List<string>();
            // (a composed notice has no rule that would tell a person from a role)
            var who = s.Kind == StepKinds.Notify || NamesPerson(s.Assignment) ? words.GetValueOrDefault(s.Id) : s.Actor;
            if (!string.IsNullOrWhiteSpace(who)) parts.Add("انجام‌دهنده: " + who);
            var enters = s.Required.Concat(s.Editable).Distinct().ToList();
            if (enters.Count > 0) parts.Add("وارد می‌کند: " + string.Join("، ", enters));
            if (!string.IsNullOrWhiteSpace(s.Due)) parts.Add("مهلت: " + s.Due);
            parts.AddRange(s.Late);
            if (!string.IsNullOrWhiteSpace(s.Condition)) parts.Add("فقط اگر: " + s.Condition);
            sb.Append(s.ParentId is null ? "- " : "  - ");
            if (s.ParentId is not null && !string.IsNullOrWhiteSpace(s.Branch)) sb.Append('[').Append(s.Branch).Append("] ");
            sb.Append('«').Append(s.Name).Append("» (").Append(string.IsNullOrWhiteSpace(s.KindLabel) ? s.Kind : s.KindLabel).Append(')');
            if (parts.Count > 0) sb.Append(" — ").Append(string.Join("؛ ", parts));
            sb.AppendLine();
        }
        sb.AppendLine("فرم‌ها:");
        foreach (var f in c.Forms)
        {
            sb.Append("- «").Append(f.Title).Append('»').Append(f.Status == "existing" ? " (موجود)" : "").Append(": ");
            sb.AppendLine(string.Join("، ", f.Fields.Select(x => x.Label + " (" + (string.IsNullOrWhiteSpace(x.TypeLabel) ? x.Type : x.TypeLabel) + (x.Required ? "، الزامی" : "") + ")")));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Whom a notice is for, in the plan's words: one with nobody named goes to whoever started.</summary>
    private static string? Receiver(PlanActor? to) => to is null || to.Kind is ActorKinds.Initiator or ActorKinds.System ? "آغازکنندهٔ درخواست" : PlanParser.Said(to);

    /// <summary>An assignment rule that names people of the directory (a user rule, or candidates that are users).</summary>
    private static bool NamesPerson(JsonObject? assignment) =>
        assignment is not null && (PlanParser.Str(assignment["rule"]) == "user"
            || (assignment["principals"] as JsonArray ?? []).OfType<JsonObject>().Any(p => PlanParser.Str(p["type"]) == "user"));

    // ================================================================== the plan as the form agent reads it

    /// <summary>The plan's steps, one per line (id, name, kind, what it enters, its condition), then the fields the conditions
    /// compare — what the form agent must give a field.</summary>
    public static string StepList(ComposerPlan plan)
    {
        var sb = new StringBuilder();
        var compared = new List<string>();
        foreach (var s in PlanParser.Flatten(plan.Steps))
        {
            sb.Append(s.Id).Append(" «").Append(s.Name).Append("» (").Append(KindLabel(s.Kind)).Append(')');
            if (s.Fills.Count > 0) sb.Append(" — وارد می‌کند: ").Append(string.Join("، ", s.Fills));
            if (s.OnlyIf is { } c) sb.Append("؛ فقط اگر: ").Append(ConditionText(c));
            sb.AppendLine();
            foreach (var x in s.Branches.Select(b => b.When).Append(s.OnlyIf).OfType<PlanCondition>().SelectMany(x => x.All.Concat(x.Any).Append(x)))
                if (x.Field is { Length: > 0 } f && !compared.Any(y => PlanParser.SameLabel(y, f))) compared.Add(f);
        }
        if (compared.Count > 0) sb.Append("فیلدهایی که شرط‌ها مقایسه می‌کنند: ").AppendLine(string.Join("، ", compared));
        return sb.ToString().TrimEnd();
    }

    public static string KindLabel(string kind) => kind switch
    {
        StepKinds.Approval => "تأیید",
        StepKinds.Notify => "اطلاع‌رسانی",
        StepKinds.Wait => "انتظار",
        StepKinds.Decision => "تصمیم",
        StepKinds.Parallel => "هم‌زمان",
        StepKinds.Operation => "کار سامانه",
        StepKinds.End => "پایان",
        _ => "کار",
    };

    /// <summary>A condition in words: its own text, else field, operator and value, else the outcome it waits for.</summary>
    public static string ConditionText(PlanCondition c)
    {
        if (!string.IsNullOrWhiteSpace(c.Text)) return c.Text!;
        if (c.All.Count > 0) return string.Join(" و ", c.All.Select(ConditionText));
        if (c.Any.Count > 0) return string.Join(" یا ", c.Any.Select(ConditionText));
        if (c.Step is { } step) return $"نتیجهٔ {step} {(c.Outcome == "reject" ? "رد" : c.Outcome == "approve" ? "تأیید" : c.Outcome)} باشد";
        var op = c.Op switch
        {
            ConditionOps.Gt => "بیش از", ConditionOps.Gte => "دست‌کم", ConditionOps.Lt => "کمتر از", ConditionOps.Lte => "حداکثر",
            ConditionOps.Neq => "نه", ConditionOps.In => "یکی از", ConditionOps.Empty => "خالی", ConditionOps.NotEmpty => "پر",
            ConditionOps.IsTrue => "بله", ConditionOps.IsFalse => "خیر", ConditionOps.Contains => "شامل", _ => "برابر",
        };
        var value = c.Value ?? (c.Values.Count > 0 ? string.Join("، ", c.Values) : "");
        return $"{c.Field} {op} {value}".Trim();
    }

    // ================================================================== the description in parts

    /// <summary>
    /// The text in parts of at most <paramref name="maxTokens"/> tokens each, at sentence ends (a longer sentence at
    /// word boundaries), in order and whole: nothing is left out. One part when it fits.
    /// </summary>
    public static List<string> Parts(string text, int maxTokens)
    {
        var t = text.Trim();
        if (TokenEstimator.Estimate(t) <= maxTokens) return [t];
        var parts = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in Sentences(t))
        {
            IEnumerable<string> pieces = TokenEstimator.Estimate(sentence) <= maxTokens ? [sentence] : Words(sentence, maxTokens);
            foreach (var piece in pieces)
            {
                if (current.Length > 0 && TokenEstimator.Estimate(current + " " + piece) > maxTokens)
                {
                    parts.Add(current.ToString().Trim());
                    current.Clear();
                }
                if (current.Length > 0) current.Append(' ');
                current.Append(piece);
            }
        }
        if (current.Length > 0) parts.Add(current.ToString().Trim());
        return parts.Where(p => p.Length > 0).ToList();
    }

    /// <summary>Sentences with their ending mark; line breaks end a sentence too.</summary>
    private static IEnumerable<string> Sentences(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text)
        {
            if (ch == '\n')
            {
                if (sb.ToString().Trim() is { Length: > 0 } line) yield return line;
                sb.Clear();
                continue;
            }
            sb.Append(ch);
            if (ch is '.' or '!' or '?' or '؟' or '؛' or ';')
            {
                if (sb.ToString().Trim() is { Length: > 0 } s) yield return s;
                sb.Clear();
            }
        }
        if (sb.ToString().Trim() is { Length: > 0 } rest) yield return rest;
    }

    /// <summary>A sentence longer than a part, at word boundaries.</summary>
    private static IEnumerable<string> Words(string sentence, int maxTokens)
    {
        var sb = new StringBuilder();
        foreach (var w in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (sb.Length > 0 && TokenEstimator.Estimate(sb + " " + w) > maxTokens)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(w);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>Whether a part of <paramref name="tokens"/> is worth a call.</summary>
    public static bool Roomy(int tokens) => tokens >= MinPartTokens;

    /// <summary>The steps of earlier parts for a later part's prompt, within <see cref="EarlierTokens"/>: the latest steps,
    /// and the range of the ids before them.</summary>
    private static string Earlier(IReadOnlyList<PlanStep> steps)
    {
        var all = PlanParser.Flatten(steps).ToList();
        var lines = new List<string>();
        var used = 0;
        for (var i = all.Count - 1; i >= 0; i--)
        {
            var line = $"{all[i].Id} «{PlanParser.Short(all[i].Name, 40)}» ({KindLabel(all[i].Kind)})";
            var t = TokenEstimator.Estimate(line) + 1;
            if (used + t > EarlierTokens - 30)
            {
                lines.Insert(0, $"و {Fa(i + 1)} مرحلهٔ دیگر پیش از این‌ها: {string.Join("، ", all.Take(i + 1).Select(s => s.Id))}");
                break;
            }
            lines.Insert(0, line);
            used += t;
        }
        var text = string.Join("\n", lines);
        // the id list of a very long plan: its ends only
        return TokenEstimator.Estimate(text) <= EarlierTokens ? text : string.Join("\n", lines.Skip(1));
    }

    // ================================================================== fitting

    /// <summary>
    /// The system prompt and one user message of the required sections; then each optional section that fits; then as
    /// many hint lines as fit (the first are the most relevant). Null when the required sections do not fit.
    /// </summary>
    private static List<ChatMessage>? Fit(string system, IReadOnlyList<string> required, IReadOnlyList<string> optional, string? hints, int budget)
    {
        var sections = required.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (Tokens(system, sections) > budget) return null;
        foreach (var o in optional.Where(s => !string.IsNullOrWhiteSpace(s)))
            if (Tokens(system, [.. sections, o]) <= budget) sections.Add(o);
        var lines = (hints ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        if (lines.Count > 0)
        {
            var room = budget - Tokens(system, sections) - TokenEstimator.Estimate(HintsTitle) - 2;
            var kept = new List<string>();
            var used = 0;
            foreach (var line in lines)
            {
                var t = TokenEstimator.Estimate(line) + 1;
                if (used + t > room) break;
                kept.Add(line);
                used += t;
            }
            // the estimate of the whole is checked too: the lines' rounding may differ from the joined text's
            while (kept.Count > 0 && Tokens(system, [.. sections, HintsTitle + "\n" + string.Join("\n", kept)]) > budget) kept.RemoveAt(kept.Count - 1);
            if (kept.Count > 0) sections.Add(HintsTitle + "\n" + string.Join("\n", kept));
        }
        return [ChatMessage.System(system), ChatMessage.User(string.Join("\n\n", sections))];
    }

    private static int Tokens(string system, IReadOnlyList<string> sections) =>
        TokenEstimator.Estimate([ChatMessage.System(system), ChatMessage.User(string.Join("\n\n", sections))]);

    private static int Tokens(string text) => TokenEstimator.Estimate(text);

    /// <summary>The tokens a prompt of these messages takes, as the gateway counts them.</summary>
    public static int Tokens(IEnumerable<ChatMessage> messages) => TokenEstimator.Estimate(messages);

    private static string Lines(IEnumerable<string> items) => string.Join("\n", items.Select(i => "- " + i.Trim()));

    /// <summary>JSON for a prompt: compact, Persian unescaped (an escaped letter costs several tokens).</summary>
    private static string Json(JsonNode node) => node.ToJsonString(ComposerJson.Options);

    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    // ================================================================== schemas (§4; inline, flat, no $ref)

    public static readonly JsonObject StructureSchema = BuildStructureSchema();
    public static readonly JsonObject FormsSchema = BuildFormsSchema();
    public static readonly JsonObject ReviewSchema = BuildReviewSchema();
    public static readonly JsonObject MissingSchema = Obj(new JsonObject
    {
        ["name"] = Str(),
        ["fields"] = Arr(Obj(new JsonObject { ["label"] = Str(), ["type"] = OneOf(PlanParser.FieldTypes.Where(t => t != "lookup")), ["options"] = Arr(Str()) }, "label", "type")),
    });

    private static JsonObject BuildStructureSchema()
    {
        static JsonObject Actor(bool full)
        {
            var p = new JsonObject { ["text"] = Str(), ["kind"] = OneOf(ActorKinds.All), ["name"] = Str() };
            if (full)
            {
                p["unit"] = Str();
                p["levels"] = new JsonObject { ["type"] = "integer" };
                p["pick"] = OneOf(PlanParser.Picks);
                p["step"] = Str();
            }
            return Obj(p, "text", "kind");
        }
        static JsonObject Plain() => new()
        {
            ["text"] = Str(), ["field"] = Str(), ["op"] = OneOf(ConditionOps.All), ["value"] = Str(), ["values"] = Arr(Str()),
            ["step"] = Str(), ["outcome"] = Str(),
        };
        static JsonObject Condition()
        {
            var p = Plain();
            p["all"] = Arr(Obj(Plain()));
            p["any"] = Arr(Obj(Plain()));
            return Obj(p);
        }
        static JsonObject Step(bool branches)
        {
            var p = new JsonObject
            {
                ["id"] = Str(), ["name"] = Str(), ["kind"] = OneOf(StepKinds.All), ["actor"] = Actor(full: true), ["fills"] = Arr(Str()),
                ["due"] = Str(), ["onReject"] = OneOf(PlanParser.RejectActions), ["onlyIf"] = Condition(), ["outcomes"] = Arr(Str()),
                ["notice"] = Obj(new JsonObject { ["to"] = Actor(full: false), ["message"] = Str(), ["channel"] = OneOf(PlanParser.Channels) }),
                ["wait"] = Str(),
                ["operation"] = Obj(new JsonObject { ["type"] = OneOf(PlanParser.OperationTypes), ["name"] = Str() }, "type", "name"),
                ["escalation"] = Obj(new JsonObject { ["after"] = Str(), ["action"] = OneOf(PlanParser.EscalationActions), ["to"] = Actor(full: false) }, "after"),
            };
            if (branches)
                p["branches"] = Arr(Obj(new JsonObject
                {
                    ["name"] = Str(), ["when"] = Condition(), ["otherwise"] = new JsonObject { ["type"] = "boolean" }, ["steps"] = Arr(Step(branches: false)),
                }, "steps"));
            return Obj(p, "id", "name", "kind");
        }
        return Obj(new JsonObject { ["name"] = Str(), ["summary"] = Str(), ["caseDue"] = Str(), ["steps"] = Arr(Step(branches: true)) }, "name", "steps");
    }

    private static JsonObject BuildFormsSchema()
    {
        var field = Obj(new JsonObject
        {
            ["label"] = Str(), ["type"] = OneOf(PlanParser.FieldTypes), ["required"] = new JsonObject { ["type"] = "boolean" }, ["options"] = Arr(Str()),
            ["help"] = Str(), ["step"] = Str(), ["existing"] = Str(), ["lookup"] = Str(),
            ["min"] = new JsonObject { ["type"] = "number" }, ["max"] = new JsonObject { ["type"] = "number" },
        }, "label", "type");
        var section = Obj(new JsonObject { ["title"] = Str(), ["fields"] = Arr(field) }, "fields");
        var form = Obj(new JsonObject
        {
            ["ref"] = Str(), ["title"] = Str(), ["role"] = OneOf([FormRoles.Case, FormRoles.Step]), ["step"] = Str(), ["existing"] = Str(),
            ["sections"] = Arr(section),
        }, "ref", "title", "role", "sections");
        return Obj(new JsonObject { ["forms"] = Arr(form) }, "forms");
    }

    private static JsonObject BuildReviewSchema() =>
        Obj(new JsonObject
        {
            ["issues"] = Arr(Obj(new JsonObject
            {
                ["severity"] = OneOf(["high", "low"]), ["about"] = OneOf(PlanParser.ReviewAbout), ["message"] = Str(), ["fix"] = Str(),
            }, "severity", "about", "message")),
        }, "issues");

    private static JsonObject Str() => new() { ["type"] = "string" };

    private static JsonObject OneOf(IEnumerable<string> values) =>
        new() { ["type"] = "string", ["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)).ToArray()) };

    private static JsonObject Arr(JsonNode items) => new() { ["type"] = "array", ["items"] = items };

    private static JsonObject Obj(JsonObject properties, params string[] required)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Length > 0) o["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)).ToArray());
        return o;
    }
}
