using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>
/// The agents' JSON → the plan (docs/spec/COMPOSER.md §2, §4). A small model answers partly, renames things and nests
/// where it should not, so nothing is trusted and little is refused: ids are made Latin and unique (references follow),
/// unknown kinds are mapped to the nearest known one, lists are clamped, branches inside branches are lifted to one level,
/// conditions keep one level of all/any, missing names are made from what the step does, and the plan always has a case
/// form. What the parser cannot settle — an unknown field, a step that does not exist, a duration it cannot read — is
/// left as the model wrote it, so the compiler reports it and the repair round can send it back.
/// </summary>
public static partial class PlanParser
{
    public const int MaxSteps = 40;
    public const int MaxBranches = 6;
    public const int MaxBranchSteps = 15;
    public const int MaxFills = 30;
    public const int MaxOutcomes = 6;
    public const int MaxForms = 8;
    public const int MaxSections = 12;
    public const int MaxFieldsPerForm = 80;
    public const int MaxFields = 150;
    public const int MaxOptions = 30;
    private const int NameLength = 120;
    private const int LabelLength = 80;
    private const int TextLength = 400;

    /// <summary>The field types the form agent may use: <c>FormAi</c>'s generated types (kept equal to its list by
    /// <c>ComposerPlanParserTests</c>) and «lookup».</summary>
    public static readonly string[] FieldTypes =
    [
        "text", "textarea", "number", "currency", "percent", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card",
        "postalCode", "date", "datetime", "time", "select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating",
        "user", "orgUnit", "file", "files", "image", "signature", "lookup",
    ];

    public static readonly string[] RejectActions = ["end", "initiator", "previous", "continue"];
    public static readonly string[] Picks = ["claim", "roundRobin", "leastLoaded"];
    public static readonly string[] Channels = ["inbox", "email", "sms"];
    public static readonly string[] OperationTypes = ["record", "decision", "inquiry"];
    public static readonly string[] EscalationActions = ["remind", "reassign", "notify", "end", "continue"];

    // ================================================================== structure

    /// <summary>What the process agent's answer gave: the process's name, summary and deadline and its steps.</summary>
    public sealed class StructureResult
    {
        public string? Name { get; set; }
        public string? Summary { get; set; }
        public string? CaseDue { get; set; }
        public List<PlanStep> Steps { get; } = [];
        /// <summary>Persian notes about what the parser had to change (for the page).</summary>
        public List<string> Notes { get; } = [];
    }

    public static StructureResult Structure(JsonNode? json)
    {
        var result = new StructureResult();
        JsonArray? steps = null;
        if (json is JsonObject root)
        {
            result.Name = Short(Str(root["name"]) ?? Str(root["title"]), NameLength);
            result.Summary = Short(Str(root["summary"]) ?? Str(root["description"]), TextLength);
            result.CaseDue = When(Str(root["caseDue"]) ?? Str(root["due"]));
            steps = root["steps"] as JsonArray ?? root["nodes"] as JsonArray ?? root["tasks"] as JsonArray;
        }
        else if (json is JsonArray list) steps = list;
        var ctx = new Context();
        foreach (var node in steps ?? [])
        {
            if (ctx.Count >= MaxSteps) { ctx.Clamped = true; break; }
            if (AsStep(node) is not { } o) continue;
            result.Steps.Add(MainStep(o, ctx));
        }
        Remap(result.Steps, ctx.Ids);
        LoneBranches(result);
        Reachable(result.Steps);
        StartStep(result);
        Outcomes(result.Steps);
        if (ctx.Flattened) result.Notes.Add("شاخه‌های تودرتوی پاسخ هوش مصنوعی در یک سطح چیده شدند؛ شرط مراحل آن‌ها را بازبینی کنید.");
        if (ctx.Clamped) result.Notes.Add($"فقط {PersianText.ToPersianDigits(MaxSteps.ToString(CultureInfo.InvariantCulture))} مرحلهٔ نخست پاسخ هوش مصنوعی نگه داشته شد.");
        return result;
    }

    /// <summary>
    /// The initiator filling the request is the start, not a step: a first task the initiator does unconditionally is
    /// taken out (its information goes on the start form), and «the same person as that step» is the initiator.
    /// </summary>
    private static void StartStep(StructureResult result)
    {
        if (result.Steps is not [{ Kind: StepKinds.Task, Actor.Kind: ActorKinds.Initiator, OnlyIf: null, Branches.Count: 0 } first, _, ..]) return;
        result.Steps.RemoveAt(0);
        foreach (var s in Flatten(result.Steps))
            foreach (var a in s.Everybody())
                if (a is { Kind: ActorKinds.SameAs } && string.Equals(a.Step, first.Id, StringComparison.OrdinalIgnoreCase))
                {
                    a.Kind = ActorKinds.Initiator;
                    a.Step = null;
                }
        result.Notes.Add($"«{first.Name}» کار آغازکننده بود و در فرم آغاز پرونده آمد، نه به‌صورت مرحله.");
    }

    /// <summary>
    /// A decision of one branch (its condition often written on the decision instead of the branch) is no choice: its steps
    /// take its place, each happening only when that condition holds.
    /// </summary>
    private static void LoneBranches(StructureResult result)
    {
        for (var i = 0; i < result.Steps.Count; i++)
        {
            var d = result.Steps[i];
            if (d.Kind != StepKinds.Decision || d.Branches.Count != 1 || d.Branches[0].Otherwise) continue;
            var when = d.Branches[0].When ?? d.OnlyIf;
            if (when is null || d.Branches[0].Steps.Count == 0) continue;
            if (d.Branches[0].When is not null && d.OnlyIf is not null) when = new PlanCondition { All = [Plain(d.OnlyIf), Plain(d.Branches[0].When!)] };
            foreach (var step in d.Branches[0].Steps)
                step.OnlyIf = step.OnlyIf is null ? Copy(when) : new PlanCondition { All = [Plain(when), Plain(step.OnlyIf)] };
            result.Steps.RemoveAt(i);
            result.Steps.InsertRange(i, d.Branches[0].Steps);
            i += d.Branches[0].Steps.Count - 1;
            result.Notes.Add($"تصمیم «{d.Name}» یک مسیر داشت؛ مرحله‌های آن با همان شرط در مسیر اصلی آمدند.");
        }
    }

    /// <summary>
    /// A decision goes the first way that holds, so a way behind one that lets through all it would («بیشتر از ۵۰» before «بیشتر از ۲۰۰»)
    /// is never gone: the narrower is asked first. The same condition twice is one way.
    /// </summary>
    private static void Reachable(List<PlanStep> steps)
    {
        foreach (var branches in steps.Where(s => s.Kind == StepKinds.Decision).Select(s => s.Branches))
            for (var j = 1; j < branches.Count; j++)
            {
                var way = branches[j];
                if (way.When is not { } when || way.Otherwise) continue;
                var i = branches.FindIndex(0, j, b => !b.Otherwise && b.When is { } before && ConditionRanges.Of(when, before) is ConditionRelation.Narrower or ConditionRelation.Same);
                if (i < 0) continue;
                branches.RemoveAt(j);
                if (ConditionRanges.Of(when, branches[i].When!) == ConditionRelation.Same) { branches[i].Steps.AddRange(way.Steps); j--; }
                else branches.Insert(i, way);
            }
    }

    /// <summary>
    /// «تومان» the model left out: an amount in a condition written without a currency that the description says in
    /// tomans («بیشتر از ۲۰۰ میلیون تومان» → «200000000») gets it back, so an amount field compares rials.
    /// </summary>
    public static void Currency(List<PlanStep> steps, string description)
    {
        var tomans = TomanAmounts(description);
        if (tomans.Count == 0) return;
        void Fix(PlanCondition? c)
        {
            if (c is null) return;
            foreach (var x in c.All.Concat(c.Any)) Fix(x);
            if (string.IsNullOrWhiteSpace(c.Value) || ComposerText.Words(c.Value).Any(w => w is "ریال" or "تومان" or "تومن")) return;
            if (Compile.PersianAmount.TryParse(c.Value, out var v) && !v.Toman && tomans.Contains(v.Value)) c.Value = c.Value.Trim() + " تومان";
        }
        foreach (var s in Flatten(steps))
        {
            Fix(s.OnlyIf);
            foreach (var b in s.Branches) Fix(b.When);
        }
    }

    /// <summary>The amounts the text says in tomans: the longest run of number words before each «تومان».</summary>
    internal static HashSet<decimal> TomanAmounts(string text)
    {
        var words = ComposerText.Words(PersianText.ToLatinDigits(text.Replace('\u200C', ' ')));
        var found = new HashSet<decimal>();
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i] is not ("تومان" or "تومن")) continue;
            decimal? best = null;
            for (var j = i - 1; j >= Math.Max(0, i - 8); j--)
                if (Compile.PersianAmount.TryParse(string.Join(' ', words[j..i]), out var r)) best = r.Value;
                else if (best is not null) break;
            if (best is { } b) found.Add(b);
        }
        return found;
    }

    /// <summary>A condition on «outcome» or «نتیجه» as if it were information: the outcome of the nearest approval before it
    /// (or of the step it names).</summary>
    private static void Outcomes(List<PlanStep> steps)
    {
        string? lastApproval = null, lastPerson = null;
        void Fix(PlanCondition? c)
        {
            if (c is null) return;
            foreach (var x in c.All.Concat(c.Any)) Fix(x);
            if (c.Field is null || !IsOutcomeWord(c.Field)) return;
            var outcome = OutcomeKey(c.Value) ?? (c.Op == ConditionOps.IsTrue ? "approve" : c.Op == ConditionOps.IsFalse ? "reject" : null);
            var step = c.Step ?? lastApproval ?? lastPerson;
            if (outcome is null || step is null) return;
            if (c.Op == ConditionOps.Neq) outcome = outcome == "approve" ? "reject" : outcome == "reject" ? "approve" : outcome;
            c.Field = null;
            c.Value = null;
            c.Op = null;
            c.Step = step;
            c.Outcome = outcome;
        }
        void Walk(List<PlanStep> list)
        {
            foreach (var s in list)
            {
                Fix(s.OnlyIf);
                foreach (var b in s.Branches)
                {
                    Fix(b.When);
                    Walk(b.Steps);
                }
                if (s.Kind == StepKinds.Approval) lastApproval = s.Id;
                if (s.Kind is StepKinds.Approval or StepKinds.Task) lastPerson = s.Id;
            }
        }
        Walk(steps);
    }

    private static bool IsOutcomeWord(string field) =>
        ComposerText.Norm(field).Replace(" ", "") is "outcome" or "result" or "status" or "نتیجه" or "نتیجهتایید" or "نتیجهبررسی" or "نتیجهدرخواست" or "وضعیتتایید";

    private sealed class Context
    {
        public Ids Ids { get; } = new();
        public int Count { get; set; }
        public bool Flattened { get; set; }
        public bool Clamped { get; set; }
    }

    /// <summary>A step object; a bare string is a step of that name.</summary>
    private static JsonObject? AsStep(JsonNode? node) => node switch
    {
        JsonObject o => o,
        JsonValue v when Str(v) is { Length: > 0 } name => new JsonObject { ["name"] = name },
        _ => null,
    };

    private static PlanStep MainStep(JsonObject o, Context ctx)
    {
        var step = Leaf(o, ctx);
        if (step.Kind is not (StepKinds.Decision or StepKinds.Parallel)) return step;
        foreach (var b in (o["branches"] as JsonArray ?? o["paths"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (step.Branches.Count >= MaxBranches) { ctx.Clamped = true; break; }
            var branch = new PlanBranch
            {
                Name = Short(Str(b["name"]) ?? Str(b["title"]), NameLength),
                When = step.Kind == StepKinds.Decision ? Condition(b["when"] ?? b["condition"], nested: false) : null,
                Otherwise = Bool(b["otherwise"]) || Bool(b["default"]),
            };
            foreach (var n in b["steps"] as JsonArray ?? [])
            {
                if (branch.Steps.Count >= MaxBranchSteps || ctx.Count >= MaxSteps) { ctx.Clamped = true; break; }
                if (AsStep(n) is not { } so) continue;
                branch.Steps.AddRange(BranchSteps(so, ctx));
            }
            step.Branches.Add(branch);
        }
        return step;
    }

    /// <summary>A step on a branch. Branches hold no branches: a decision or parallel step there is replaced by the
    /// steps of its own branches, one after another, each kept to its branch's condition (the «otherwise» branch to the
    /// opposite of the other one's, when there is exactly one other and it can be turned around).</summary>
    private static IEnumerable<PlanStep> BranchSteps(JsonObject o, Context ctx)
    {
        var leaf = Leaf(o, ctx);
        var nested = (o["branches"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (nested.Count == 0 || leaf.Kind is not (StepKinds.Decision or StepKinds.Parallel))
        {
            if (leaf.Kind is StepKinds.Decision or StepKinds.Parallel) leaf.Kind = StepKinds.Task;
            yield return leaf;
            yield break;
        }
        ctx.Flattened = true;
        // the container step is gone: its own id is the first lifted step's, so references to it still land somewhere
        ctx.Ids.Release(leaf.Id);
        var conditions = nested.Select(b => leaf.Kind == StepKinds.Decision ? Condition(b["when"] ?? b["condition"], nested: false) : null).ToList();
        for (var i = 0; i < nested.Count; i++)
        {
            var b = nested[i];
            var when = conditions[i];
            if (leaf.Kind == StepKinds.Decision && (Bool(b["otherwise"]) || Bool(b["default"])) && when is null)
                when = conditions.Where((c, j) => j != i).ToList() is [{ } only] ? Opposite(only) : null;
            foreach (var n in b["steps"] as JsonArray ?? [])
            {
                if (ctx.Count >= MaxSteps) { ctx.Clamped = true; yield break; }
                if (AsStep(n) is not { } so) continue;
                var s = Leaf(so, ctx);
                if (s.Kind is StepKinds.Decision or StepKinds.Parallel) s.Kind = StepKinds.Task;
                if (when is not null) s.OnlyIf = s.OnlyIf is null ? Copy(when) : new PlanCondition { All = [Plain(s.OnlyIf), Plain(Copy(when))] };
                yield return s;
            }
        }
    }

    /// <summary>A step without its branches: every property checked.</summary>
    private static PlanStep Leaf(JsonObject o, Context ctx)
    {
        ctx.Count++;
        var kind = Kind(Str(o["kind"]) ?? Str(o["type"]), o);
        var step = new PlanStep
        {
            Id = ctx.Ids.Assign(Str(o["id"])),
            Kind = kind,
            Actor = Actor(o["actor"] ?? o["assignee"] ?? o["who"]),
            Fills = Labels(o["fills"] ?? o["fields"] ?? o["inputs"], MaxFills),
            Hides = Labels(o["hides"], MaxFills),
            Due = When(Str(o["due"]) ?? Str(o["deadline"])),
            OnReject = Pick(Str(o["onReject"]), RejectActions),
            OnlyIf = Condition(o["onlyIf"] ?? o["condition"], nested: false),
            Outcomes = Labels(o["outcomes"], MaxOutcomes).Where(x => OutcomeKey(x) is null).ToList(),
            Wait = When(Str(o["wait"]) ?? Str(o["duration"])),
            WaitWorking = Bool(o["waitWorking"]),
        };
        var notice = o["notice"] as JsonObject;
        if (notice is not null || kind == StepKinds.Notify)
        {
            notice ??= [];
            step.Notice = new PlanNotice
            {
                To = Actor(notice["to"] ?? notice["recipient"]),
                Message = Short(Str(notice["message"]) ?? Str(notice["text"]), TextLength),
                Channel = Pick(Str(notice["channel"]), Channels) ?? ChannelOf(Str(notice["channel"])),
            };
            // a model that names the recipient as the step's actor: a notification has no performer
            if (kind == StepKinds.Notify && step.Notice.To is null && step.Actor is not null)
            {
                step.Notice.To = step.Actor;
                step.Actor = null;
            }
        }
        if (o["operation"] is JsonObject op)
            step.Operation = new PlanOperation { Type = Pick(Str(op["type"]), OperationTypes) ?? "record", Name = Short(Str(op["name"]), NameLength) ?? "" };
        // «operation» for what a person does (a review, a check): a task; a record, a decision table or an inquiry stays one
        if (kind == StepKinds.Operation && step.Operation is null && step.Actor is { } doer && doer.Kind != ActorKinds.System)
            step.Kind = kind = StepKinds.Task;
        // (without a time of its own it is for when the deadline passes)
        if (o["escalation"] is JsonObject esc)
        {
            var (after, act) = (When(Str(esc["after"])), Pick(Str(esc["action"]), EscalationActions));
            if (after is not null || act is not null && step.Due is not null) step.Escalation = new PlanEscalation { After = after ?? "", Action = act ?? "remind", To = Actor(esc["to"]) };
        }
        step.Name = Short(Str(o["name"]) ?? Str(o["title"]), NameLength) ?? DefaultName(step, ctx.Count);
        return step;
    }

    private static string DefaultName(PlanStep s, int n) => s.Kind switch
    {
        StepKinds.Approval => Join("تأیید", s.Actor?.Text),
        StepKinds.Notify => Join("اطلاع‌رسانی به", s.Notice?.To?.Text),
        StepKinds.Wait => "انتظار",
        StepKinds.Decision => "تصمیم",
        StepKinds.Parallel => "کارهای هم‌زمان",
        StepKinds.Operation => Join("عملیات", s.Operation?.Name),
        StepKinds.End => "پایان",
        _ => s.Actor?.Text is { Length: > 0 } a ? "کار " + a : "مرحلهٔ " + PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture)),
    };

    private static string Join(string a, string? b) => string.IsNullOrWhiteSpace(b) ? a : a + " " + b.Trim();

    /// <summary>The kind a model meant: the known kinds, their usual English and Persian names, else what the step holds.</summary>
    public static string Kind(string? raw, JsonObject? o = null)
    {
        var k = (raw ?? "").Trim();
        foreach (var known in StepKinds.All)
            if (string.Equals(k, known, StringComparison.OrdinalIgnoreCase)) return known;
        var mapped = ComposerText.Norm(k).Replace(" ", "") switch
        {
            "usertask" or "user" or "human" or "manual" or "manualtask" or "review" or "form" or "work" or "activity" or "کار" or "بررسی" or "ثبت" => StepKinds.Task,
            "approve" or "approved" or "confirm" or "confirmation" or "تایید" or "تصویب" or "موافقت" => StepKinds.Approval,
            "notification" or "notice" or "notifications" or "sms" or "email" or "message" or "send" or "sendtask" or "اطلاع" or "اطلاعرسانی" or "پیامک" => StepKinds.Notify,
            "timer" or "delay" or "pause" or "sleep" or "انتظار" or "توقف" => StepKinds.Wait,
            "gateway" or "exclusive" or "exclusivegateway" or "condition" or "conditional" or "choice" or "if" or "switch" or "branch" or "تصمیم" or "شرط" => StepKinds.Decision,
            "parallelgateway" or "fork" or "concurrent" or "and" or "همزمان" or "موازی" => StepKinds.Parallel,
            "service" or "servicetask" or "system" or "script" or "scripttask" or "record" or "inquiry" or "businessrule" or "businessruletask" or "api" or "سامانه" or "سیستم" or "استعلام" => StepKinds.Operation,
            "stop" or "finish" or "terminate" or "endevent" or "پایان" => StepKinds.End,
            _ => null,
        };
        if (mapped is not null) return mapped;
        if (o is null) return StepKinds.Task;
        if (o["branches"] is JsonArray { Count: > 0 }) return StepKinds.Decision;
        if (o["notice"] is JsonObject) return StepKinds.Notify;
        if (o["wait"] is not null) return StepKinds.Wait;
        if (o["operation"] is JsonObject) return StepKinds.Operation;
        return StepKinds.Task;
    }

    // ------------------------------------------------------------------ actors

    /// <summary>Who does a step: an object as §4.1 has it, or the person's words alone (the kind then read from them).</summary>
    public static PlanActor? Actor(JsonNode? node)
    {
        if (node is JsonValue v && Str(v) is { Length: > 0 } words)
            return new PlanActor { Text = Short(words, NameLength)!, Kind = ActorKindOf(null, words), Name = Short(words, NameLength) };
        if (node is not JsonObject o) return null;
        var text = Short(Str(o["text"]), NameLength);
        var name = Short(Str(o["name"]), NameLength);
        if (text is null && name is null && Str(o["kind"]) is null) return null;
        var kind = ActorKindOf(Str(o["kind"]) ?? Str(o["type"]), text ?? name);
        var actor = new PlanActor
        {
            Text = text ?? name ?? "",
            Kind = kind,
            Name = name ?? (kind is ActorKinds.Person or ActorKinds.Group or ActorKinds.Role or ActorKinds.Unit or ActorKinds.Skill ? text : null),
            Unit = Short(Str(o["unit"]), NameLength),
            Pick = Pick(Str(o["pick"]), Picks),
            Step = Short(Str(o["step"]), 40),
        };
        if (kind is ActorKinds.ManagerChain or ActorKinds.Skill)
            actor.Levels = Math.Clamp(Int(o["levels"]) ?? Int(o["level"]) ?? 1, 1, 5);
        // «مدیر واحد» (of the initiator, or of a unit it names) given as a role
        if (kind is ActorKinds.Person or ActorKinds.Role && UnitHead(name ?? text) is { } unitName)
        {
            actor.Kind = ActorKinds.UnitManager;
            actor.Name = unitName.Length > 0 ? unitName : null;
        }
        // «مدیر مستقیم» or «مدیر دو سطح بالاتر» given as a role: the initiator's managers
        if (actor.Kind is ActorKinds.Person or ActorKinds.Role && (Managers(name) ?? Managers(text)) is { } chain)
        {
            actor.Kind = chain == 1 ? ActorKinds.InitiatorManager : ActorKinds.ManagerChain;
            actor.Levels = chain == 1 ? null : chain;
            actor.Name = null;
            actor.Unit = null;
        }
        // «متقاضی» given as a person or a role is whoever started the case
        if (actor.Kind is ActorKinds.Person or ActorKinds.Role or ActorKinds.Group or ActorKinds.Unit && (IsApplicant(name) || IsApplicant(text)))
        {
            actor.Kind = ActorKinds.Initiator;
            actor.Name = null;
            actor.Unit = null;
        }
        return actor;
    }

    /// <summary>«مدیر واحد» / «رئیس واحد …»: the unit's name after it («» for the initiator's own unit); null otherwise.</summary>
    public static string? UnitHead(string? words)
    {
        var w = ComposerText.Words(words);
        if (w.Length < 2 || !(w[0] == ComposerText.Norm("مدیر") || w[0] == ComposerText.Norm("رئیس")) || w[1] != ComposerText.Norm("واحد")) return null;
        var rest = w.Skip(2).Where(x => !Applicant.Contains(x) && x is not ("او" or "خود" or "مربوط" or "مربوطه")).ToList();
        return string.Join(' ', rest);
    }

    /// <summary>How many levels above the initiator words like «مدیر مستقیم کارمند» (1) or «مدیر بالاتر (دو سطح بالاتر)» (2)
    /// name; null for anything else («مدیر مالی» is a role).</summary>
    public static int? Managers(string? words)
    {
        var w = ComposerText.Words(words).Where(x => !Applicant.Contains(x) && x is not ("او" or "خود" or "وی" or "همان")).ToList();
        if (w.Count == 0 || w[0] != ComposerText.Norm("مدیر")) return null;
        var rest = string.Join(' ', w.Skip(1));
        if (rest.Length == 0 || rest == ComposerText.Norm("مستقیم")) return 1;
        if (!rest.Contains(ComposerText.Norm("بالاتر"), StringComparison.Ordinal) && !rest.Contains(ComposerText.Norm("ارشد"), StringComparison.Ordinal)
            && !rest.StartsWith(ComposerText.Norm("مدیر"), StringComparison.Ordinal)) return null;
        var numbers = new Dictionary<string, int> { ["یک"] = 1, ["دو"] = 2, ["سه"] = 3, ["چهار"] = 4, ["پنج"] = 5, ["1"] = 1, ["2"] = 2, ["3"] = 3, ["4"] = 4, ["5"] = 5 };
        foreach (var x in ComposerText.Words(PersianText.ToLatinDigits(rest)))
            if (numbers.TryGetValue(x, out var n)) return n;
        return 2;
    }

    /// <summary>Words that name whoever starts the case, alone («متقاضی», «خود کارمند», «همان مشتری»).</summary>
    private static readonly HashSet<string> Applicant =
    [
        .. new[] { "متقاضی", "درخواست کننده", "درخواست‌کننده", "درخواستکننده", "درخواست دهنده", "آغازکننده", "آغاز کننده", "آغازگر", "کارمند",
            "مشتری", "کاربر", "ثبت کننده", "ثبت‌کننده", "initiator", "applicant", "requester" }.Select(ComposerText.Norm),
    ];

    public static bool IsApplicant(string? words)
    {
        var w = ComposerText.Words(words).SkipWhile(x => x is "خود" or "همان" or "شخص" || x == ComposerText.Norm("واحد")).ToArray();
        return w.Length > 0 && Applicant.Contains(string.Join(' ', w));
    }

    /// <summary>The actor kind a model meant, else the one its words point to («مدیر مستقیم» → initiatorManager).</summary>
    public static string ActorKindOf(string? raw, string? words)
    {
        var k = (raw ?? "").Trim();
        foreach (var known in ActorKinds.All)
            if (string.Equals(k, known, StringComparison.OrdinalIgnoreCase)) return known;
        var mapped = ComposerText.Norm(k).Replace(" ", "") switch
        {
            "user" or "employee" or "individual" or "people" or "شخص" or "فرد" => ActorKinds.Person,
            "team" or "گروه" => ActorKinds.Group,
            "position" or "title" or "job" or "post" or "سمت" or "نقش" => ActorKinds.Role,
            "department" or "orgunit" or "org_unit" or "branch" or "office" or "واحد" or "اداره" => ActorKinds.Unit,
            "manager" or "directmanager" or "linemanager" or "supervisor" or "مدیر" => ActorKinds.InitiatorManager,
            "unithead" or "headofunit" or "departmentmanager" => ActorKinds.UnitManager,
            "requester" or "applicant" or "creator" or "starter" or "submitter" or "متقاضی" or "اغازگر" => ActorKinds.Initiator,
            "chain" or "managers" or "managementchain" => ActorKinds.ManagerChain,
            "previous" or "previousassigneemanager" or "previousmanager" => ActorKinds.PreviousManager,
            "same" or "sameas" or "same_as" or "samestep" => ActorKinds.SameAs,
            "expertise" or "competency" or "مهارت" => ActorKinds.Skill,
            "auto" or "bot" or "service" or "سیستم" or "سامانه" => ActorKinds.System,
            _ => null,
        };
        if (mapped is not null) return mapped;
        var w = ComposerText.Norm(words);
        if (w.Length == 0) return ActorKinds.Role;
        if (ComposerText.ContainsWords(w, "مدیر مستقیم") || w == "مدیر" || w == "مدیر متقاضی" || w == "مدیر مستقیم متقاضی") return ActorKinds.InitiatorManager;
        if (ComposerText.ContainsWords(w, "متقاضی") || ComposerText.ContainsWords(w, "اغازگر") || ComposerText.ContainsWords(w, "درخواست دهنده"))
            return ActorKinds.Initiator;
        if (w.StartsWith("مدیر واحد", StringComparison.Ordinal) || w.StartsWith("رئیس واحد", StringComparison.Ordinal)) return ActorKinds.UnitManager;
        if (w is "سیستم" or "سامانه") return ActorKinds.System;
        if (w.StartsWith("گروه ", StringComparison.Ordinal)) return ActorKinds.Group;
        return ActorKinds.Role;
    }

    // ------------------------------------------------------------------ conditions

    /// <summary>A condition: §4.1's COND, an operator written as a symbol or a word, or a sentence («اگر مبلغ بیش از …») read
    /// as <see cref="HeuristicPlanner.Condition"/> reads one. <paramref name="nested"/>: inside all/any, where no further
    /// level is kept.</summary>
    private static PlanCondition? Condition(JsonNode? node, bool nested)
    {
        if (node is JsonValue v)
            return Str(v) is { Length: > 0 } sentence ? HeuristicPlanner.Condition(sentence) ?? new PlanCondition { Text = Short(sentence, TextLength) } : null;
        if (node is not JsonObject o) return null;
        var c = new PlanCondition
        {
            Text = Short(Str(o["text"]), TextLength),
            Field = Short(Str(o["field"]), LabelLength),
            Op = Op(Str(o["op"]) ?? Str(o["operator"])),
            Value = Short(Str(o["value"]), LabelLength),
            Values = Labels(o["values"], MaxOptions),
            Step = Short(Str(o["step"]), 40),
            Outcome = Str(o["outcome"]) is { Length: > 0 } outcome ? OutcomeKey(outcome) ?? Short(outcome, LabelLength) : null,
        };
        if (c.Op is null && c.Field is not null && (c.Value is not null || c.Values.Count > 0)) c.Op = c.Values.Count > 0 && c.Value is null ? ConditionOps.In : ConditionOps.Eq;
        if (!nested)
        {
            foreach (var (key, into) in new[] { ("all", c.All), ("any", c.Any) })
                foreach (var inner in (o[key] as JsonArray ?? []).OfType<JsonNode>())
                {
                    if (into.Count >= MaxOptions) break;
                    if (Condition(inner, nested: true) is not { } p) continue;
                    // one level: an inner list of the same kind is lifted into this one, of the other kind it is dropped
                    if (inner is JsonObject io && io[key] is JsonArray same)
                        into.AddRange(same.Select(x => Condition(x, nested: true)).OfType<PlanCondition>().Where(Meaningful));
                    if (Meaningful(p)) into.Add(p);
                }
        }
        if (c.Text is null && c.Field is null && c.Step is null && c.All.Count == 0 && c.Any.Count == 0) return null;
        // a sentence alone: read it as the no-AI path does
        if (c.Field is null && c.Step is null && c.All.Count == 0 && c.Any.Count == 0 && c.Text is { } text && HeuristicPlanner.Condition(text) is { } read)
            return read;
        return c;
    }

    /// <summary>A plain condition (no all/any) that says something.</summary>
    private static bool Meaningful(PlanCondition c) => c.Field is not null || c.Step is not null || c.Text is not null;

    private static PlanCondition Plain(PlanCondition c) =>
        c.All.Count == 0 && c.Any.Count == 0 ? c : new PlanCondition { Text = c.Text, Field = c.Field, Op = c.Op, Value = c.Value, Values = c.Values, Step = c.Step, Outcome = c.Outcome };

    private static PlanCondition Copy(PlanCondition c) => ComposerJson.FromNode<PlanCondition>(ComposerJson.ToNode(c))!;

    /// <summary>The opposite of a plain comparison (the «otherwise» of a two-way decision); null when it has none.</summary>
    public static PlanCondition? Opposite(PlanCondition c)
    {
        if (c.All.Count > 0 || c.Any.Count > 0) return null;
        var op = c.Op switch
        {
            ConditionOps.Gt => ConditionOps.Lte,
            ConditionOps.Gte => ConditionOps.Lt,
            ConditionOps.Lt => ConditionOps.Gte,
            ConditionOps.Lte => ConditionOps.Gt,
            ConditionOps.Eq => ConditionOps.Neq,
            ConditionOps.Neq => ConditionOps.Eq,
            ConditionOps.Empty => ConditionOps.NotEmpty,
            ConditionOps.NotEmpty => ConditionOps.Empty,
            ConditionOps.IsTrue => ConditionOps.IsFalse,
            ConditionOps.IsFalse => ConditionOps.IsTrue,
            _ => null,
        };
        if (c.Field is not null && op is not null)
            return new PlanCondition { Text = c.Text is null ? null : "جز این: " + c.Text, Field = c.Field, Op = op, Value = c.Value };
        if (c.Step is not null && c.Outcome is "approve" or "reject")
            return new PlanCondition { Text = c.Text is null ? null : "جز این: " + c.Text, Step = c.Step, Outcome = c.Outcome == "approve" ? "reject" : "approve" };
        return null;
    }

    /// <summary>An operator as §4.1 names it, from its name, a symbol or a Persian word.</summary>
    public static string? Op(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var k = raw.Trim();
        foreach (var known in ConditionOps.All)
            if (string.Equals(k, known, StringComparison.OrdinalIgnoreCase)) return known;
        return ComposerText.Norm(k).Replace(" ", "") switch
        {
            ">" or "greater" or "greaterthan" or "more" or "morethan" or "above" or "over" or "بیشاز" or "بیشتراز" or "بالای" or "بیشتر" => ConditionOps.Gt,
            ">=" or "≥" or "atleast" or "min" or "حداقل" or "دستکم" => ConditionOps.Gte,
            "<" or "less" or "lessthan" or "below" or "under" or "کمتراز" or "زیر" or "کمتر" => ConditionOps.Lt,
            "<=" or "≤" or "atmost" or "max" or "حداکثر" => ConditionOps.Lte,
            "=" or "==" or "===" or "equals" or "equal" or "is" or "برابر" or "مساوی" => ConditionOps.Eq,
            "!=" or "<>" or "!==" or "not" or "notequals" or "notequal" or "نابرابر" or "مخالف" => ConditionOps.Neq,
            "oneof" or "یکیاز" => ConditionOps.In,
            "isempty" or "blank" or "null" or "خالی" => ConditionOps.Empty,
            "notblank" or "filled" or "notnull" or "exists" or "پر" => ConditionOps.NotEmpty,
            "true" or "yes" or "checked" or "بله" => ConditionOps.IsTrue,
            "false" or "no" or "unchecked" or "خیر" => ConditionOps.IsFalse,
            "includes" or "شامل" => ConditionOps.Contains,
            _ => null,
        };
    }

    /// <summary>approve | reject for the usual words of an approval's outcome; null for any other outcome.</summary>
    public static string? OutcomeKey(string? raw) => ComposerText.Norm(raw).Replace(" ", "") switch
    {
        "approve" or "approved" or "accept" or "accepted" or "yes" or "تایید" or "تاییدشد" or "موافقت" or "قبول" => "approve",
        "reject" or "rejected" or "deny" or "denied" or "no" or "رد" or "ردشد" or "مخالفت" => "reject",
        _ => null,
    };

    // ------------------------------------------------------------------ ids

    /// <summary>Latin, unique step ids: the model's own when it is one, else s1, s2 … The model's ids map to the ids given, so
    /// its references (sameAs, a condition on an outcome) follow.</summary>
    private sealed class Ids
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Original, string Id)> _released = [];
        private int _n;

        public string Assign(string? original)
        {
            var clean = CleanId(original);
            string id;
            if (clean is not null && !_used.Contains(clean)) id = clean;
            else
            {
                do id = "s" + ++_n; while (_used.Contains(id));
            }
            _used.Add(id);
            var key = original?.Trim();
            if (!string.IsNullOrEmpty(key) && !_map.ContainsKey(key)) _map[key] = id;
            // a lifted container's references go to the first step assigned after it
            foreach (var (o, _) in _released.ToList())
            {
                _map[o] = id;
                _released.RemoveAll(r => r.Original == o);
            }
            return id;
        }

        /// <summary>A container step that was lifted away: its id is free and references to it go to the next step.</summary>
        public void Release(string id)
        {
            _used.Remove(id);
            foreach (var (k, v) in _map.Where(kv => kv.Value == id).ToList()) { _map.Remove(k); _released.Add((k, v)); }
        }

        public string? Resolve(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference)) return null;
            var key = reference.Trim();
            if (_map.TryGetValue(key, out var id)) return id;
            return CleanId(key) is { } c && _used.Contains(c) ? c : key;
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,23}$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IdPattern();

    /// <summary>The model's id as a step id (lower-case Latin, digits, _), or null when it cannot be one.</summary>
    public static string? CleanId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = new string(PersianText.ToLatinDigits(raw.Trim()).ToLowerInvariant().Select(ch => ch is '-' or ' ' or '.' ? '_' : ch).ToArray());
        return IdPattern().IsMatch(s) ? s : null;
    }

    /// <summary>References to steps (sameAs, conditions on an outcome) by the ids the steps were given.</summary>
    private static void Remap(List<PlanStep> steps, Ids ids)
    {
        foreach (var s in Flatten(steps))
        {
            foreach (var a in s.Everybody()) Remap(a, ids);
            Remap(s.OnlyIf, ids);
            foreach (var b in s.Branches) Remap(b.When, ids);
        }
    }

    private static void Remap(PlanActor? a, Ids ids)
    {
        if (a?.Step is { } step) a.Step = ids.Resolve(step);
    }

    private static void Remap(PlanCondition? c, Ids ids)
    {
        if (c is null) return;
        if (c.Step is { } step) c.Step = ids.Resolve(step);
        foreach (var x in c.All.Concat(c.Any)) Remap(x, ids);
    }

    /// <summary>
    /// The steps of a later part of a long description (one call per part, §2) after the plan's: an id the part repeats
    /// gets a new one, and the part's own references to it follow (inside a part a model means its own step); references
    /// to steps of earlier parts stay. The name, summary and deadline of the first part that gives them are kept.
    /// </summary>
    public static void AppendSteps(ComposerPlan plan, StructureResult part)
    {
        var taken = Flatten(plan.Steps).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = Flatten(part.Steps).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var n = taken.Count + own.Count;
        foreach (var s in Flatten(part.Steps))
        {
            if (taken.Add(s.Id)) continue;
            string id;
            do id = "s" + ++n; while (taken.Contains(id) || own.Contains(id));
            renamed.TryAdd(s.Id, id);
            s.Id = id;
            taken.Add(id);
        }
        if (renamed.Count > 0)
        {
            string? To(string? id) => id is not null && renamed.TryGetValue(id, out var to) ? to : id;
            void Condition(PlanCondition? c)
            {
                if (c is null) return;
                c.Step = To(c.Step);
                foreach (var x in c.All.Concat(c.Any)) Condition(x);
            }
            foreach (var s in Flatten(part.Steps))
            {
                foreach (var a in s.Everybody()) a.Step = To(a.Step);
                s.RejectTo = To(s.RejectTo);
                Condition(s.OnlyIf);
                foreach (var b in s.Branches) Condition(b.When);
            }
        }
        plan.Steps.AddRange(part.Steps);
        if (string.IsNullOrWhiteSpace(plan.Name) && part.Name is { } name) plan.Name = name;
        plan.Summary ??= part.Summary;
        plan.CaseDue ??= part.CaseDue;
    }

    /// <summary>What the agents' JSON has no place for, kept in a plan a model revised: others who may do a step instead, whose manager does it,
    /// who is reminded while it waits, and the named step a refusal goes back to — of the steps it left as they were.</summary>
    public static void Keep(IEnumerable<PlanStep> before, IReadOnlyList<PlanStep> now)
    {
        var steps = Flatten(now).GroupBy(s => s.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var was in Flatten(before))
        {
            if (!steps.TryGetValue(was.Id, out var step) || step.Kind != was.Kind) continue;
            foreach (var (old, one) in new[] { (was.Actor, step.Actor), (was.Notice?.To, step.Notice?.To), (was.Escalation?.To, step.Escalation?.To) })
            {
                if (old?.Of is { } whose && one is { Of: null } && one.Kind == old.Kind) one.Of = whose;
                if (old?.Or is { Count: > 0 } or && one is { Or: null } && one.Kind == old.Kind && ComposerText.Norm(one.Name ?? one.Text) == ComposerText.Norm(old.Name ?? old.Text)) one.Or = or;
            }
            if (was.RejectTo is { } back && step is { OnReject: "previous", RejectTo: null } && steps.ContainsKey(back)) step.RejectTo = back;
            if (step.Reminders.Count == 0) step.Reminders = was.Reminders;
        }
    }

    [GeneratedRegex(@"\[([^\[\]]{1,200})\]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InBrackets();

    /// <summary>
    /// What is said of a piece of information beside its name — from where to where, how long, what stands there at first, how it is worked out, what it
    /// is held to — kept where a model wrote its forms anew and left it out. The case it is asked in (<see cref="PlanField.When"/>) is the text's: it hides the field from everybody
    /// else, so a model's own stands only where the text (<paramref name="text"/>) says it and nothing was read of it before.
    /// </summary>
    /// <returns>The information a model wrote another case for than the text says.</returns>
    internal static List<string> KeepSettings(IEnumerable<PlanForm> before, IEnumerable<PlanForm> now, Reading.ProcessText? text = null)
    {
        var unsaid = new List<string>();
        var told = before.SelectMany(f => f.Sections).SelectMany(s => s.Fields).ToList();
        KeepTables(told, [.. now]);
        var here = now.SelectMany(f => f.Sections).SelectMany(s => s.Fields).ToList();
        // (over the labels these forms have; what names another is not kept)
        string? Over(string? said)
        {
            if (said is null) return null;
            var whole = true;
            var over = InBrackets().Replace(said, m =>
            {
                if (here.Find(x => SameLabel(x.Label, m.Groups[1].Value)) is { } x) return $"[{x.Label}]";
                // («[جدول هزینه‌ها › مبلغ]»: a column of a table; and the day)
                if (m.Groups[1].Value.Split(PlanField.OfTable) is [var table, var column] && here.Find(x => SameLabel(x.Label, table)) is { } t && t.Columns.Find(c => SameLabel(c.Label, column)) is { } of) return $"[{t.Label} {PlanField.OfTable} {of.Label}]";
                if (SameLabel(m.Groups[1].Value, Reading.FieldRule.Today)) return m.Value;
                whole = false;
                return m.Value;
            });
            return whole ? over : null;
        }
        foreach (var f in here)
        {
            var was = told.Find(x => SameLabel(x.Label, f.Label));
            if (ReferenceEquals(was, f)) continue;
            if (f.When is { } only)
            {
                f.When = Over(was?.When) ?? (text is not null && SaysCase(text, f.Label, only) ? only : null);
                if (!ComposerText.Words(only).ToHashSet().SetEquals(ComposerText.Words(f.When))) unsaid.Add(f.Label);
            }
            if (was is null) continue;
            // (limits go together: one of them alone may be past the other)
            if (f.Min is null && f.Max is null) (f.Min, f.Max) = (was.Min, was.Max);
            if (f.MinLength is null && f.MaxLength is null) (f.MinLength, f.MaxLength) = (was.MinLength, was.MaxLength);
            f.Default ??= was.Default;
            f.Check ??= Over(was.Check);
            f.When ??= Over(was.When);
            if (f.Formula is not null || Over(was.Formula) is not { } formula) continue;
            f.Formula = formula;
            f.Required = false;
        }
        return unsaid;
    }

    /// <summary>What opens the case something is asked in.</summary>
    private static readonly string[][] Cases = [.. Reading.Lexicon.If, .. Reading.Lexicon.When, .. Reading.Lexicon.InCase, .. Reading.Lexicon.Phrases("برای", "ویژه", "مخصوص", "در مورد")];

    /// <summary>Whether the text asks for this information in this case: the sentences that name it and open a case say what is compared («اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست
    /// می‌کند» of «گواهی پزشک» for «[نوع مرخصی] = استعلاجی»).</summary>
    private static bool SaysCase(Reading.ProcessText text, string label, string when)
    {
        var naming = text.Find(label).Select(at => text.SentenceOf(at.From)).Distinct().Where(n => text.Says(n, Cases)).ToHashSet();
        var words = Enumerable.Range(0, text.Tokens.Count).Where(i => naming.Contains(text.SentenceOf(i))).ToList();
        bool Names(string of) => text.Covers(of, words) >= 0.5;
        var parts = PlanField.WhenPart().Matches(when).ToList();
        return words.Count > 0 && parts.Count > 0 && parts.All(m =>
        {
            var (of, value) = (m.Groups["l"].Value, m.Groups["v"].Value);
            // (another piece of information; an amount; yes or no; a choice, or several)
            if (value.StartsWith('[')) return Names(of) && Names(value.Trim('[', ']'));
            if (PersianAmount.TryParse(value, out var n)) return Names(of) && text.SaysNumber(n.Value);
            if (ComposerText.Norm(value) is "بله" or "خیر" or "بلی" or "نه" or "دارد" or "ندارد") return Names(of);
            return value.Split(" یا ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).All(x => text.Covers(x, words) >= 1);
        });
    }

    /// <summary>
    /// The tables the text has («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»), where a model wrote the forms anew: one it wrote as a line or a list is a table again, one it left out is put back,
    /// and what it made of a table's columns beside it — which the text names nowhere else — goes.
    /// </summary>
    private static void KeepTables(List<PlanField> told, List<PlanForm> now)
    {
        foreach (var was in told.Where(f => f.Columns.Count > 0))
        {
            var sections = now.SelectMany(f => f.Sections).ToList();
            if (sections.Count == 0) return;
            if (sections.SelectMany(s => s.Fields).FirstOrDefault(f => SameLabel(f.Label, was.Label)) is not { } here)
            {
                var into = sections.MaxBy(s => s.Fields.Count(f => (f.Step ?? "start") == (was.Step ?? "start")))!;
                into.Fields.Add(was);
            }
            else if (!ReferenceEquals(here, was) && here.Columns.Count == 0) (here.Type, here.Columns, here.Options, here.Lookup) = ("grid", was.Columns, [], null);
            foreach (var s in sections)
                s.Fields.RemoveAll(f => f.Columns.Count == 0 && was.Columns.Any(c => SameLabel(c.Label, f.Label)) && !told.Any(t => SameLabel(t.Label, f.Label)));
        }
    }

    /// <summary>The words for who does a step, whoever else may included («رئیس شعبه یا معاون شعبه»).</summary>
    public static string? Said(PlanActor? who) => who?.Or is { Count: > 0 } or ? string.Join(" یا ", or.Prepend(who).Select(a => a.Text)) : who?.Text;

    /// <summary>Every step of the plan, branch steps after the step that holds them.</summary>
    public static IEnumerable<PlanStep> Flatten(IEnumerable<PlanStep> steps)
    {
        foreach (var s in steps)
        {
            yield return s;
            foreach (var b in s.Branches)
                foreach (var x in Flatten(b.Steps)) yield return x;
        }
    }

    // ================================================================== forms

    /// <summary>The form agent's answer → the plan's forms (the plan's steps tell which step ids exist).</summary>
    public static List<PlanForm> Forms(JsonNode? json, ComposerPlan plan)
    {
        JsonArray list = json switch
        {
            JsonObject o when o["forms"] is JsonArray a => a,
            JsonObject o when o["sections"] is JsonArray || o["fields"] is JsonArray => new JsonArray(o.DeepClone()),
            JsonArray a => a,
            _ => [],
        };
        var steps = StepIds(plan);
        var forms = new List<PlanForm>();
        var total = 0;
        foreach (var f in list.OfType<JsonObject>())
        {
            if (forms.Count >= MaxForms) break;
            var stepRef = StepRef(Str(f["step"]), steps);
            var role = Str(f["role"]) is { } r && r.Trim().Equals(FormRoles.Step, StringComparison.OrdinalIgnoreCase) ? FormRoles.Step
                : Str(f["role"]) is { } r2 && r2.Trim().Equals(FormRoles.Case, StringComparison.OrdinalIgnoreCase) ? FormRoles.Case
                : stepRef is not null && stepRef != "start" ? FormRoles.Step : FormRoles.Case;
            var form = new PlanForm
            {
                Ref = Short(Str(f["ref"]) ?? Str(f["id"]) ?? Str(f["key"]), 40) ?? "",
                Title = Short(Str(f["title"]) ?? Str(f["name"]), NameLength) ?? "",
                Role = role,
                Step = role == FormRoles.Step && stepRef is not null && stepRef != "start" ? stepRef : null,
                Existing = Short(Str(f["existing"]), 80),
            };
            var sections = f["sections"] as JsonArray ?? (f["fields"] is JsonArray direct ? new JsonArray(new JsonObject { ["fields"] = direct.DeepClone() }) : []);
            foreach (var s in sections.OfType<JsonObject>())
            {
                if (form.Sections.Count >= MaxSections) break;
                var section = new PlanSection { Title = Short(Str(s["title"]) ?? Str(s["name"]), NameLength) };
                foreach (var fo in (s["fields"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (total >= MaxFields || form.Sections.Sum(x => x.Fields.Count) + section.Fields.Count >= MaxFieldsPerForm) break;
                    if (Field(fo, steps) is not { } field) continue;
                    if (form.Sections.Any(x => x.Fields.Any(y => SameLabel(y.Label, field.Label))) || section.Fields.Any(y => SameLabel(y.Label, field.Label))) continue;
                    section.Fields.Add(field);
                    total++;
                }
                if (section.Fields.Count > 0) form.Sections.Add(section);
            }
            if (form.Sections.Count > 0 || form.Existing is not null) forms.Add(form);
        }
        NobodysFields(forms, plan);
        return forms;
    }

    /// <summary>A field said to be entered by a step no person does (a notification, a timer, an operation): entered by
    /// the person step before it, else at the start, and not required (nobody was meant to enter it there).</summary>
    private static void NobodysFields(List<PlanForm> forms, ComposerPlan plan)
    {
        var order = Flatten(plan.Steps).ToList();
        foreach (var field in forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields))
        {
            if (field.Step is null or "start") continue;
            var at = order.FindIndex(s => string.Equals(s.Id, field.Step, StringComparison.OrdinalIgnoreCase));
            if (at < 0 || order[at].Kind is StepKinds.Task or StepKinds.Approval) continue;
            field.Step = order.Take(at).LastOrDefault(s => s.Kind is StepKinds.Task or StepKinds.Approval)?.Id ?? "start";
            field.Required = false;
        }
    }

    private static PlanField? Field(JsonObject o, HashSet<string> steps, bool nested = false)
    {
        var label = Short(Str(o["label"]) ?? Str(o["title"]) ?? Str(o["name"]), LabelLength);
        if (label is null) return null;
        var field = new PlanField
        {
            Label = label,
            Type = FieldType(Str(o["type"]), label),
            Required = Bool(o["required"]),
            Options = Labels(o["options"] ?? o["choices"], MaxOptions),
            Help = Short(Str(o["help"]) ?? Str(o["description"]), TextLength),
            Step = StepRef(Str(o["step"]), steps),
            Existing = Short(Str(o["existing"]), LabelLength),
            Lookup = Short(Str(o["lookup"]) ?? Str(o["list"]), NameLength),
            Min = Num(o["min"]),
            Max = Num(o["max"]),
            MinLength = Letters(o["minLength"]),
            MaxLength = Letters(o["maxLength"]),
            Default = Short(Str(o["default"]), LabelLength),
            Formula = Short(Str(o["formula"]) ?? Str(o["calc"]), TextLength),
            Check = Short(Str(o["check"]), TextLength),
            When = nested ? null : Short(Str(o["when"]), TextLength),
        };
        if (field.Type == "lookup" && field.Lookup is null) field.Type = field.Options.Count > 0 ? "select" : "text";
        // (a table and what each of its rows holds; a row holds no table)
        if ((o["columns"] ?? o["components"]) is JsonArray columns && !nested)
            field.Columns = [.. columns.OfType<JsonObject>().Select(c => Field(c, steps, nested: true)).OfType<PlanField>().DistinctBy(c => ComposerText.Norm(c.Label)).Take(MaxColumns)];
        if (field.Columns.Count > 0) (field.Type, field.Options, field.Lookup) = ("grid", [], null);
        else if (Str(o["type"]) is { } wanted && wanted.Trim().ToLowerInvariant() is "grid" or "table" or "repeater" or "list of rows") field.Type = "textarea";
        return field;
    }

    /// <summary>The most columns of a table.</summary>
    private const int MaxColumns = 15;

    private static int? Letters(JsonNode? of) => Num(of) is >= 0 and <= 100_000 and var n ? (int)n : null;

    private static readonly Dictionary<string, string> TypeSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["string"] = "text", ["str"] = "text", ["shorttext"] = "text", ["input"] = "text", ["textbox"] = "text",
        ["longtext"] = "textarea", ["paragraph"] = "textarea", ["memo"] = "textarea", ["multiline"] = "textarea", ["note"] = "textarea",
        ["int"] = "number", ["integer"] = "number", ["float"] = "number", ["decimal"] = "number", ["numeric"] = "number", ["double"] = "number",
        ["money"] = "currency", ["amount"] = "currency", ["price"] = "currency", ["rial"] = "currency",
        ["percentage"] = "percent", ["tel"] = "phone", ["telephone"] = "phone", ["cell"] = "mobile", ["cellphone"] = "mobile",
        ["national_code"] = "nationalCode", ["nationalid"] = "nationalCode", ["iban"] = "sheba", ["cardnumber"] = "card",
        ["postal"] = "postalCode", ["zip"] = "postalCode", ["timestamp"] = "datetime", ["datetime-local"] = "datetime",
        ["dropdown"] = "select", ["choice"] = "select", ["enum"] = "select", ["list"] = "select", ["combo"] = "select",
        ["multi"] = "multiselect", ["multichoice"] = "multiselect", ["tags"] = "multiselect", ["radiogroup"] = "radio",
        ["bool"] = "checkbox", ["boolean"] = "checkbox", ["yesno"] = "switch", ["toggle"] = "switch", ["stars"] = "rating",
        ["person"] = "user", ["employee"] = "user", ["unit"] = "orgUnit", ["department"] = "orgUnit", ["branch"] = "orgUnit",
        ["attachment"] = "file", ["upload"] = "file", ["document"] = "file", ["attachments"] = "files", ["photo"] = "image",
        ["picture"] = "image", ["sign"] = "signature", ["reference"] = "lookup", ["relation"] = "lookup",
    };

    /// <summary>One of <see cref="FieldTypes"/>: the model's type, its usual synonyms, else what the label suggests.</summary>
    public static string FieldType(string? raw, string label)
    {
        var t = (raw ?? "").Trim();
        foreach (var known in FieldTypes)
            if (string.Equals(t, known, StringComparison.OrdinalIgnoreCase)) return known;
        if (TypeSynonyms.TryGetValue(t, out var mapped)) return mapped;
        return FormAi.Suggest(label).Type ?? "text";
    }

    /// <summary>"start", a step's id, or null: who enters a field, or which step a step form belongs to.</summary>
    private static string? StepRef(string? raw, HashSet<string> steps)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        var n = ComposerText.Norm(s);
        if (n is "start" or "شروع" or "اغاز" or "متقاضی" or "initiator" or "begin") return "start";
        return CleanId(s) is { } id && steps.Contains(id) ? id : null;
    }

    private static HashSet<string> StepIds(ComposerPlan plan) => Flatten(plan.Steps).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ the plan's forms, made whole

    /// <summary>
    /// Puts the plan's forms in the shape the compiler expects, whatever produced them: one case form, first (other case
    /// forms and step forms whose step is gone are merged into it), unique Latin refs, each step form's step pointing at
    /// it, fields' steps that exist. With <paramref name="fillGaps"/> — the path without a model, where no repair round
    /// follows — it also adds the information the steps enter and the conditions compare when no form has it, and a
    /// description field to an empty case form.
    /// </summary>
    public static void EnsureForms(ComposerPlan plan, bool fillGaps)
    {
        var steps = Flatten(plan.Steps).ToList();
        var ids = steps.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var caseForm = plan.Forms.FirstOrDefault(f => f.Role == FormRoles.Case)
                       ?? plan.Forms.FirstOrDefault(f => f.Step is null || !ids.Contains(f.Step));
        if (caseForm is null)
        {
            caseForm = new PlanForm { Ref = "case", Title = CaseTitle(plan) };
            plan.Forms.Insert(0, caseForm);
        }
        caseForm.Role = FormRoles.Case;
        caseForm.Step = null;
        foreach (var f in plan.Forms.ToList())
        {
            if (ReferenceEquals(f, caseForm)) continue;
            if (f.Role == FormRoles.Case || f.Step is null || !ids.Contains(f.Step))
            {
                Merge(caseForm, f);
                plan.Forms.Remove(f);
            }
            else f.Role = FormRoles.Step;
        }
        plan.Forms.Remove(caseForm);
        plan.Forms.Insert(0, caseForm);
        if (string.IsNullOrWhiteSpace(caseForm.Title)) caseForm.Title = CaseTitle(plan);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var n = 1;
        foreach (var f in plan.Forms)
        {
            var r = ReferenceEquals(f, caseForm) ? CleanId(f.Ref) ?? "case" : CleanId(f.Ref);
            while (r is null || !refs.Add(r)) r = "f" + ++n;
            f.Ref = r;
            if (string.IsNullOrWhiteSpace(f.Title))
                f.Title = "فرم " + (steps.FirstOrDefault(s => s.Id == f.Step)?.Name ?? plan.Name);
        }
        foreach (var s in steps) s.Form = null;
        foreach (var f in plan.Forms.Skip(1))
            if (steps.FirstOrDefault(s => s.Id == f.Step) is { } owner && owner.Form is null) owner.Form = f.Ref;
        foreach (var field in plan.Forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields))
            if (field.Step is { } st && st != "start" && !ids.Contains(st)) field.Step = null;
        if (!fillGaps) return;

        // what the steps enter, under the labels the forms have
        foreach (var s in steps)
            for (var i = 0; i < s.Fills.Count; i++)
            {
                if (FindField(plan, s.Fills[i]) is { } found) { s.Fills[i] = found.Label; continue; }
                var form = plan.Forms.FirstOrDefault(f => f.Ref == s.Form) ?? caseForm;
                Add(form, "اطلاعات مراحل", new PlanField { Label = s.Fills[i], Type = FieldType(null, s.Fills[i]), Step = s.Id });
            }
        // what the conditions compare, entered at the start unless a step enters it
        foreach (var c in steps.SelectMany(s => s.Branches.Select(b => b.When).Append(s.OnlyIf)).OfType<PlanCondition>()
                     .SelectMany(c => c.All.Concat(c.Any).Append(c)))
            foreach (var label in new[] { c.Field, c.Against }.OfType<string>())
                if (HasPersian(label) && FindField(plan, label) is null)
                    Add(caseForm, "اطلاعات درخواست", new PlanField { Label = label, Type = ComparedType(c, label), Required = true, Step = "start" });
        if (!caseForm.Sections.Any(x => x.Fields.Count > 0) && caseForm.Existing is null)
            Add(caseForm, "اطلاعات درخواست", new PlanField { Label = "شرح درخواست", Type = "textarea", Required = true, Step = "start" });
    }

    /// <summary>The type of a field only a condition names: its label's, but what is compared by size is a number («میانگین نمره کمتر از ۳»), or money.</summary>
    private static string ComparedType(PlanCondition c, string label)
    {
        var type = FieldType(null, label);
        if (type != "text" || c.Op is not (ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte) || !PersianAmount.TryParse(c.Value ?? "", out _)) return type;
        return ComposerText.Words(c.Value).Any(w => w is "تومان" or "تومن" or "ریال" or "میلیون" or "میلیارد") ? "currency" : "number";
    }

    /// <summary>The forms of a later part of a long description into the plan's: the case form into the case form, a step
    /// form into the form of the same step (else the same ref), fields whose label is already there left out.</summary>
    public static void MergeForms(List<PlanForm> into, List<PlanForm> part)
    {
        foreach (var f in part)
        {
            var same = f.Role == FormRoles.Case
                ? into.FirstOrDefault(x => x.Role == FormRoles.Case)
                : into.FirstOrDefault(x => x.Role == FormRoles.Step && x.Step is not null && x.Step == f.Step)
                  ?? (f.Ref.Length > 0 ? into.FirstOrDefault(x => string.Equals(x.Ref, f.Ref, StringComparison.OrdinalIgnoreCase)) : null);
            if (same is null)
            {
                into.Add(f);
                continue;
            }
            Merge(same, f);
            same.Existing ??= f.Existing;
        }
    }

    /// <summary>The case form's title, after the process.</summary>
    public static string CaseTitle(ComposerPlan plan) => string.IsNullOrWhiteSpace(plan.Name) ? "فرم درخواست" : "فرم " + plan.Name.Trim();

    /// <summary>The fields of <paramref name="from"/> that <paramref name="into"/> lacks, each into its section of the same
    /// title (a new section otherwise).</summary>
    private static void Merge(PlanForm into, PlanForm from)
    {
        foreach (var section in from.Sections)
        {
            var fields = section.Fields.Where(f => !into.Sections.SelectMany(x => x.Fields).Any(x => SameLabel(x.Label, f.Label))).ToList();
            if (fields.Count == 0) continue;
            var title = section.Title ?? from.Title;
            if (into.Sections.FirstOrDefault(x => x.Title == title || SameLabel(x.Title, title)) is { } same) same.Fields.AddRange(fields);
            else into.Sections.Add(new PlanSection { Title = title, Fields = fields });
        }
    }

    private static void Add(PlanForm form, string sectionTitle, PlanField field)
    {
        var section = form.Sections.FirstOrDefault(s => s.Title == sectionTitle);
        if (section is null) form.Sections.Add(section = new PlanSection { Title = sectionTitle });
        section.Fields.Add(field);
    }

    /// <summary>The field of the plan's forms a label names: the same search form, else the only field whose label is close.</summary>
    public static PlanField? FindField(ComposerPlan plan, string label)
    {
        var fields = plan.Forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields).ToList();
        var same = fields.FirstOrDefault(f => SameLabel(f.Label, label) || f.Existing is { } e && SameLabel(e, label));
        if (same is not null) return same;
        var close = fields.Where(f => ComposerText.Similarity(f.Label, label) >= 0.8).ToList();
        return close.Count == 1 ? close[0] : null;
    }

    public static bool SameLabel(string? a, string? b) => ComposerText.Norm(a) is { Length: > 0 } x && x == ComposerText.Norm(b);

    private static bool HasPersian(string s) => s.Any(ch => ch is >= '\u0600' and <= '\u06FF');

    // ================================================================== the plan back as the agents' JSON

    /// <summary>The plan's steps as the process agent writes them (§4.1), for a repair or a new instruction.</summary>
    public static JsonObject StructureJson(ComposerPlan plan)
    {
        var o = new JsonObject { ["name"] = plan.Name };
        if (!string.IsNullOrWhiteSpace(plan.Summary)) o["summary"] = plan.Summary;
        if (!string.IsNullOrWhiteSpace(plan.CaseDue)) o["caseDue"] = plan.CaseDue;
        var steps = new JsonArray();
        foreach (var s in plan.Steps)
        {
            var node = (JsonObject)ComposerJson.ToNode(s)!;
            node.Remove("form");
            node.Remove("reminders");
            Private(node);
            foreach (var b in node["branches"] as JsonArray ?? [])
                foreach (var bs in (b?["steps"] as JsonArray ?? []).OfType<JsonObject>()) { bs.Remove("form"); bs.Remove("branches"); bs.Remove("reminders"); }
            steps.Add(Prune(node));
        }
        o["steps"] = steps;
        return o;
    }

    /// <summary>Takes out what only the directory reads: the words after an actor (<see cref="PlanActor.After"/>).</summary>
    private static void Private(JsonNode? node)
    {
        if (node is JsonArray list) foreach (var x in list) Private(x);
        if (node is not JsonObject o) return;
        foreach (var key in new[] { "actor", "to" })
            if (o[key] is JsonObject who)
                foreach (var one in (who["or"] as JsonArray ?? []).OfType<JsonObject>().Append(who)) one.Remove("after");
        foreach (var (_, value) in o.ToList()) Private(value);
    }

    /// <summary>The plan's forms as the form agent writes them (§4.2).</summary>
    public static JsonObject FormsJson(ComposerPlan plan) =>
        new() { ["forms"] = Prune(ComposerJson.ToNode(plan.Forms.Select(Told)) ?? new JsonArray()) };

    /// <summary>A form as a model may read it: what a sensitive field may hold is not told, nor that it is one.</summary>
    private static PlanForm Told(PlanForm f) => f.Sections.All(s => s.Fields.All(x => !x.Sensitive)) ? f : new PlanForm
    {
        Ref = f.Ref, Title = f.Title, Role = f.Role, Step = f.Step, Existing = f.Existing,
        Sections = [.. f.Sections.Select(s => new PlanSection { Title = s.Title, Fields = [.. s.Fields.Select(x => !x.Sensitive ? x : new PlanField
        {
            Label = x.Label, Type = x.Type, Required = x.Required, Help = x.Help, Step = x.Step, Existing = x.Existing, Lookup = x.Lookup,
        })] })],
    };

    /// <summary>Drops what says nothing (null, "", false, [], {}) so a plan sent back to a model costs few tokens.</summary>
    private static JsonNode? Prune(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, value) in o.ToList())
                {
                    var p = Prune(value);
                    if (Empty(p)) o.Remove(key);
                }
                return o;
            case JsonArray a:
                for (var i = a.Count - 1; i >= 0; i--)
                    if (Empty(Prune(a[i]))) a.RemoveAt(i);
                return a;
            default:
                return node;
        }

        static bool Empty(JsonNode? p) => p switch
        {
            null => true,
            JsonArray { Count: 0 } or JsonObject { Count: 0 } => true,
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length == 0,
            JsonValue v when v.GetValueKind() == JsonValueKind.False => true,
            _ => false,
        };
    }

    // ================================================================== what the text leaves open

    /// <summary>Most fields the model may propose for the start form.</summary>
    public const int MaxProposed = 6;

    /// <summary>A name the model proposes for the process: short, and in the text's own words; null otherwise.</summary>
    public static string? ProposedName(JsonNode? json, string description)
    {
        if (json is not JsonObject o || Short(Str(o["name"]), 80)?.Trim(' ', '.', '،', '«', '»') is not { Length: > 2 } name) return null;
        var words = ComposerText.Words(name).Where(w => w is not ("فرایند" or "روال" or "فرم" or "و" or "به" or "از" or "برای" or "در" or "کار")).ToList();
        var said = ComposerText.Words(description).ToHashSet(StringComparer.Ordinal);
        return words.Count is >= 1 and <= 7 && words.Count(w => said.Contains(w) || said.Any(x => x.Length > 3 && w.Length > 3 && (x.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(x, StringComparison.Ordinal)))) * 2 >= words.Count ? name : null;
    }

    /// <summary>Fields the model proposes for the start form: a few, each new, with a type its label allows and choices where it
    /// is a choice.</summary>
    public static List<PlanField> ProposedFields(JsonNode? json, ComposerPlan plan)
    {
        var found = new List<PlanField>();
        foreach (var o in ((json as JsonObject)?["fields"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (found.Count >= MaxProposed) break;
            if (Field(o, []) is not { } f || ComposerText.Words(f.Label).Length is 0 or > 6 || FindField(plan, f.Label) is not null || found.Any(x => SameLabel(x.Label, f.Label))) continue;
            f.Type = Reading.LabelTypes.Settle(f.Label, f.Type, f.Options.Count);
            if (f.Type is not ("select" or "radio" or "multiselect" or "checkboxes")) f.Options.Clear();
            found.Add(new PlanField { Label = f.Label, Type = f.Type, Options = f.Options, Step = "start" });
        }
        return found;
    }

    /// <summary>The one field of a start nobody said anything of.</summary>
    public const string Subject = "شرح درخواست";

    /// <summary>What whoever starts enters when the text does not say: the proposed fields, none of them required, and
    /// «شرح درخواست», which is. Returned as they stand on the form.</summary>
    public static List<PlanField> StartFields(ComposerPlan plan, List<PlanField> proposed)
    {
        var added = new List<PlanField>();
        var form = plan.Forms.FirstOrDefault(f => f.Role == FormRoles.Case);
        if (form is null) plan.Forms.Insert(0, form = new PlanForm { Ref = "case", Title = CaseTitle(plan) });
        var section = form.Sections.FirstOrDefault(s => s.Title == Reading.ReadingForms.StartSection);
        if (section is null) form.Sections.Insert(0, section = new PlanSection { Title = Reading.ReadingForms.StartSection });
        foreach (var f in proposed.Append(new PlanField { Label = Subject, Type = "textarea", Required = true, Step = "start" }))
            if (FindField(plan, f.Label) is not { } there) { section.Fields.Add(f); added.Add(f); }
            else if (f.Label == Subject) added.Add(there);
        // (as they stand on the form)
        return [.. form.Sections.SelectMany(s => s.Fields).Where(added.Contains)];
    }

    // ================================================================== review

    /// <summary>One of the critic's issues (§4.3).</summary>
    public sealed record ReviewIssue(string Severity, string About, string Message, string? Fix);

    public static readonly string[] ReviewAbout = ["step", "actor", "form", "field", "condition", "general"];

    public static List<ReviewIssue> Review(JsonNode? json)
    {
        JsonArray list = json switch
        {
            JsonObject o => o["issues"] as JsonArray ?? [],
            JsonArray a => a,
            _ => [],
        };
        var issues = new List<ReviewIssue>();
        foreach (var o in list.OfType<JsonObject>())
        {
            if (issues.Count >= 12) break;
            var message = Short(Str(o["message"]) ?? Str(o["text"]), TextLength);
            if (message is null) continue;
            var severity = ComposerText.Norm(Str(o["severity"])) is "high" or "critical" or "error" or "major" or "زیاد" or "مهم" ? "high" : "low";
            issues.Add(new ReviewIssue(severity, Pick(Str(o["about"]), ReviewAbout) ?? "general", message, Short(Str(o["fix"]), TextLength)));
        }
        return issues;
    }

    // ================================================================== durations

    [GeneratedRegex(@"(?<n>(?<!\d)\d+(?:[.,]\d+)?|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|سی)\s*(?<u>روز|ساعت|هفته|ماه|دقیقه|سال|days?|hours?|weeks?|months?|minutes?|years?)",
        RegexOptions.IgnoreCase, ReadingTime.PatternMs)]
    private static partial Regex DurationWords();

    /// <summary>
    /// A deadline, or what is waited for: a length of time (<see cref="Duration"/>), or a day the case knows as the plan writes it (<see cref="PlanMoment"/>: «[تاریخ سفر] - P3D»،
    /// also with the length in words).
    /// </summary>
    public static string? When(string? text)
    {
        if (PlanMoment.Of(text) is { } day) return (day.Shift is null || !IsoDuration.TryParse(day.Shift, out var by) || !by.IsZero ? day : day with { Shift = null, Before = false }).ToString();
        return text is not null && text.Contains('[') && Shifted().Match(PersianText.ToLatinDigits(text)) is { Success: true } m && Duration(m.Groups["d"].Value) is { } length && IsoDuration.TryParse(length, out _)
            ? new PlanMoment(m.Groups["l"].Value.Trim(), length, m.Groups["s"].Value != "+").ToString() : Duration(text);
    }

    [GeneratedRegex(@"^\s*\[(?<l>[^\[\]]{1,200})\]\s*(?<s>[+\-−–])\s*(?<d>[^\[\]]{1,60})$", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Shifted();

    /// <summary>
    /// A duration as ISO 8601 (P2D, PT4H): an ISO duration as written, or Persian/English words («۲ روز کاری», «سه
    /// ساعت», «1 week»). Anything else is returned as written, for the compiler to report.
    /// </summary>
    public static string? Duration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = PersianText.ToLatinDigits(text.Trim());
        if (IsoDuration.TryParse(s, out _)) return s.ToUpperInvariant();
        // the designator without its P («2D», «4H»)
        if (ShortIso().Match(s.ToUpperInvariant()) is { Success: true } bare)
            return bare.Groups["u"].Value == "H" ? "PT" + bare.Groups["n"].Value + "H" : "P" + bare.Groups["n"].Value + bare.Groups["u"].Value;
        int y = 0, mo = 0, w = 0, d = 0, h = 0, mi = 0;
        var any = false;
        foreach (Match m in DurationWords().Matches(PersianText.Clean(s)))
        {
            var n = Number(m.Groups["n"].Value);
            if (n is null) continue;
            var v = (int)Math.Round(n.Value);
            var u = m.Groups["u"].Value.ToLowerInvariant();
            if (u.StartsWith("روز", StringComparison.Ordinal) || u.StartsWith("day", StringComparison.Ordinal)) d += v;
            else if (u.StartsWith("ساعت", StringComparison.Ordinal) || u.StartsWith("hour", StringComparison.Ordinal)) h += v;
            else if (u.StartsWith("هفته", StringComparison.Ordinal) || u.StartsWith("week", StringComparison.Ordinal)) w += v;
            else if (u.StartsWith("ماه", StringComparison.Ordinal) || u.StartsWith("month", StringComparison.Ordinal)) mo += v;
            else if (u.StartsWith("دقیقه", StringComparison.Ordinal) || u.StartsWith("minute", StringComparison.Ordinal)) mi += v;
            else y += v;
            any = true;
        }
        if (!any || y + mo + w + d + h + mi == 0) return text.Trim();
        var iso = "P" + (y > 0 ? y + "Y" : "") + (mo > 0 ? mo + "M" : "") + (w > 0 ? w + "W" : "") + (d > 0 ? d + "D" : "");
        if (h > 0 || mi > 0) iso += "T" + (h > 0 ? h + "H" : "") + (mi > 0 ? mi + "M" : "");
        return iso;
    }

    [GeneratedRegex(@"^(?<n>\d+)(?<u>[DWYH])$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ShortIso();

    private static double? Number(string s) => s switch
    {
        "یک" => 1, "دو" => 2, "سه" => 3, "چهار" => 4, "پنج" => 5, "شش" => 6, "هفت" => 7, "هشت" => 8, "نه" => 9, "ده" => 10,
        "بیست" => 20, "سی" => 30,
        _ => double.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null,
    };

    // ================================================================== reading JSON leniently

    /// <summary>A string from a JSON value: strings as they are, numbers and booleans as written; null otherwise.</summary>
    public static string? Str(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s : null,
            JsonValueKind.Number => v.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static bool Bool(JsonNode? n) => n is JsonValue v && v.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => ComposerText.Norm(v.GetValue<string>()) is "true" or "yes" or "1" or "بله" or "اری",
        JsonValueKind.Number => v.ToJsonString() != "0",
        _ => false,
    };

    private static int? Int(JsonNode? n) =>
        Str(n) is { } s && double.TryParse(PersianText.ToLatinDigits(s), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)Math.Round(d) : null;

    private static decimal? Num(JsonNode? n) =>
        Str(n) is { } s && decimal.TryParse(PersianText.ToLatinDigits(s).Replace("٬", "").Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Distinct non-empty labels from an array of strings (or one comma-separated string), at most <paramref name="max"/>.</summary>
    private static List<string> Labels(JsonNode? n, int max)
    {
        IEnumerable<string?> items = n switch
        {
            JsonArray a => a.Select(x => x is JsonObject o ? Str(o["label"]) ?? Str(o["name"]) ?? Str(o["title"]) : Str(x)),
            JsonValue => (Str(n) ?? "").Split(['،', ',', '؛', ';']),
            _ => [],
        };
        var list = new List<string>();
        foreach (var item in items)
        {
            if (Short(item, LabelLength) is not { } label || list.Any(x => SameLabel(x, label))) continue;
            list.Add(label);
            if (list.Count >= max) break;
        }
        return list;
    }

    private static string? Pick(string? raw, string[] allowed)
    {
        if (raw is null) return null;
        var t = raw.Trim();
        return allowed.FirstOrDefault(a => string.Equals(a, t, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ChannelOf(string? raw) => ComposerText.Norm(raw) switch
    {
        "پیامک" or "sms" or "text" => "sms",
        "ایمیل" or "رایانامه" or "mail" or "e-mail" => "email",
        _ => null,
    };

    /// <summary>Cleaned text (Persian letters, single spaces) cut to <paramref name="max"/> characters; null when empty.</summary>
    public static string? Short(string? s, int max)
    {
        var c = PersianText.Clean(s);
        if (c.Length == 0) return null;
        return c.Length <= max ? c : c[..max].TrimEnd() + "…";
    }
}
