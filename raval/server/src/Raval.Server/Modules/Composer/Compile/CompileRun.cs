using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Raval.Core.Auth;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>
/// One compilation (<see cref="PlanCompiler"/>): the phases run in a fixed order over the plan read top to bottom, and
/// every list it produces keeps that order, so the result depends on nothing but its inputs.
/// </summary>
internal sealed partial class CompileRun(UserContext who, ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyList<ComposerAnswer> answers,
    CompileOptions options, IComposerDirectory directory, ExpressionEngine expressions, IReferenceChecker references, CancellationToken ct)
{
    /// <summary>Names the engine keeps among the case variables (EngineRun.VarsFor, CompleteTask): a field by one of these
    /// names would be overwritten by the engine, or overwrite what conditions read.</summary>
    /// <summary>Names the engine writes into the case's variables (its own, a form record's id, a multi-instance's counters):
    /// a field keyed so would be overwritten. A decision table's result is <c>decision_&lt;step&gt;</c> (field keys never
    /// start so: <see cref="UniqueKey"/>).</summary>
    private static readonly string[] EngineNames =
    [
        "tasks", "outcome", "initiator", "instanceId", "caseNumber", "businessKey", "recordId", "recordIdNumber", "loopCounter",
        "nrOfInstances", "nrOfCompletedInstances", "nrOfActiveInstances",
    ];

    private static readonly JsonSerializerOptions Literal = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly Dictionary<string, string> _answers = answers
        .Where(a => a is not null && !string.IsNullOrWhiteSpace(a.QuestionId))
        .GroupBy(a => a.QuestionId.Trim(), StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => (g.Last().Value ?? "").Trim(), StringComparer.Ordinal);

    private readonly List<ComposerIssue> _issues = [];
    private readonly HashSet<(string, string, string?, string?)> _issueKeys = [];
    private readonly List<ComposerQuestion> _questions = [];
    private readonly List<StepInfo> _top = [];
    private readonly List<StepInfo> _all = [];
    private readonly Dictionary<string, StepInfo> _byId = new(StringComparer.Ordinal);
    private readonly List<FormInfo> _forms = [];
    private FormInfo _case = null!;
    /// <summary>Field keys taken in the composition: case variables are one flat namespace, whatever form a field is in.</summary>
    private readonly HashSet<string> _keys = new(EngineNames, StringComparer.Ordinal);
    private string _processKey = "";

    public async Task<Composition> Run()
    {
        var name = PersianText.Clean(options.ProcessName) is { Length: > 0 } chosen ? chosen
            : PersianText.Clean(plan.Name) is { Length: > 0 } planned ? planned : "فرایند جدید";
        Flatten();
        if (_all.Count == 0) Error("no_steps", "روال هیچ مرحله‌ای ندارد؛ دست‌کم یک مرحله لازم است.");
        _processKey = ProcessKey(name);
        ResolveOperations();
        ComputeBefore(_top, []);
        BuildForms(name);
        await ResolveActors();
        Deadlines();
        await ResolveEscalations();
        Timeouts();
        await Reminders();
        NotTheirOwn();
        CompileConditions();
        ComputeStates();
        var model = BuildModel(name);
        var xml = BpmnWriter.Write(model);
        await Lint(xml);
        return Preview(name, xml);
    }

    // ------------------------------------------------------------------------------------------ issues and questions
    /// <summary>An issue once; what is only a note is told once however many steps it is about («سمتی به نام «مدیر بخش» تعریف نشده است …»).</summary>
    private void Add(ComposerIssue issue)
    {
        if (_issueKeys.Add((issue.Severity, issue.Message, issue.Severity == ComposerIssue.Info ? null : issue.Ref, issue.Code))) _issues.Add(issue);
    }

    private void Error(string code, string message, string? reference = null) => Add(new ComposerIssue(ComposerIssue.Error, message, reference, code));
    private void Warning(string message, string? reference = null, string? code = null) => Add(new ComposerIssue(ComposerIssue.Warning, message, reference, code));
    private void Info(string message, string? reference = null) => Add(new ComposerIssue(ComposerIssue.Info, message, reference));

    /// <summary>Adds a question once (the first wins: one id, one question). Returns the answer that stands, if any.</summary>
    private string? Ask(ComposerQuestion question)
    {
        var existing = _questions.FirstOrDefault(q => q.Id == question.Id);
        if (existing is not null) return existing.Answer;
        _questions.Add(question);
        return question.Answer;
    }

    /// <summary>The person's answer to a question when it is one of <paramref name="allowed"/> (case-insensitive), in its
    /// allowed spelling; any other answer is ignored, so the question stays open.</summary>
    private string? Answer(string questionId, IEnumerable<string> allowed)
    {
        if (!_answers.TryGetValue(questionId, out var a) || a.Length == 0) return null;
        return allowed.FirstOrDefault(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------------------------------ steps
    /// <summary>Reads the plan's steps into <see cref="StepInfo"/>s: safe unique ids, known kinds, node ids.</summary>
    private void Flatten()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // every id the plan writes: an id made for another step (a duplicate's «a_2», a fallback «s3») never takes one of them
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Reserve(List<PlanStep>? steps)
        {
            foreach (var p in steps ?? [])
            {
                if (p is null) continue;
                if ((p.Id ?? "").Trim() is { Length: > 0 } r) reserved.Add(r);
                foreach (var b in p.Branches ?? []) Reserve(b?.Steps);
            }
        }
        Reserve(plan.Steps);
        var order = 0;
        List<StepInfo> Walk(List<PlanStep>? steps, StepInfo? parent, int branch)
        {
            var list = new List<StepInfo>();
            foreach (var p in steps ?? [])
            {
                if (p is null) continue;
                var raw = (p.Id ?? "").Trim();
                var id = StepId(raw, taken, reserved, order);
                var stepName = PersianText.Clean(p.Name) is { Length: > 0 } n ? n : $"مرحلهٔ {CompileText.Digits(order + 1)}";
                var kind = StepKinds.All.FirstOrDefault(k => string.Equals(k, (p.Kind ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (kind is null)
                {
                    Error("bad_kind", $"نوع «{p.Kind}» برای مرحلهٔ «{stepName}» شناخته نیست (کار، تأیید، اطلاع‌رسانی، انتظار، تصمیم، هم‌زمان، عملیات یا پایان).", id);
                    kind = StepKinds.Task;
                }
                var s = new StepInfo { Plan = p, Id = id, Kind = kind, Order = order++, Name = stepName, Parent = parent, BranchIndex = branch };
                s.NodeId = kind switch
                {
                    StepKinds.Wait => "Event_" + id,
                    StepKinds.Decision or StepKinds.Parallel => "Gateway_" + id,
                    StepKinds.End => "EndEvent_" + id,
                    _ => "Activity_" + id,
                };
                _all.Add(s);
                if (raw.Length > 0 && !_byId.TryAdd(raw, s) && _byId[raw] != s)
                    Warning($"شناسهٔ «{raw}» برای چند مرحله آمده است؛ مرحلهٔ «{stepName}» شناسهٔ «{id}» گرفت و ارجاع‌ها به نخستین می‌رسند.", id);
                _byId.TryAdd(id, s);
                list.Add(s);
                if (s.IsBlock)
                    foreach (var (b, i) in (p.Branches ?? []).Select((b, i) => (b, i)))
                        s.Branches.Add(Walk(b?.Steps, s, i));
                else if (p.Branches is { Count: > 0 })
                    Warning($"«{stepName}» تصمیم یا مسیر هم‌زمان نیست؛ مسیرهایی که برایش آمده بود نادیده گرفته شد.", id);
            }
            return list;
        }
        _top.AddRange(Walk(plan.Steps, null, -1));
    }

    /// <summary>A Latin id usable in node ids and in expressions (letters, digits, «_»), unique in the plan.</summary>
    private static string StepId(string raw, HashSet<string> taken, IReadOnlySet<string> reserved, int index)
    {
        var sb = new StringBuilder();
        foreach (var ch in raw)
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(ch);
            else if (ch is '_' or '-') sb.Append('_');
        var id = sb.ToString().Trim('_');
        if (id.Length == 0) id = "s" + (index + 1);
        else if (!char.IsAsciiLetter(id[0])) id = "s" + id;
        if (id.Length > 40) id = id[..40];
        var candidate = id;
        for (var i = 2; (!string.Equals(candidate, raw, StringComparison.OrdinalIgnoreCase) && reserved.Contains(candidate)) || !taken.Add(candidate); i++)
            candidate = id + "_" + i;
        return candidate;
    }

    /// <summary>A step by the plan's id (as written, then made safe), any letter case.</summary>
    private StepInfo? StepById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();
        if (_byId.TryGetValue(key, out var s)) return s;
        foreach (var (k, v) in _byId)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>
    /// What is done before each step on every path to it: the steps before it in its sequence, and before its block; a
    /// decision's branch steps count after the decision only on their own path (one of them ran), a parallel block's all
    /// count after its join. Steps after an end on the same path are never reached.
    /// </summary>
    private List<StepInfo> ComputeBefore(List<StepInfo> sequence, List<StepInfo> before)
    {
        var done = new List<StepInfo>(before);
        foreach (var s in sequence)
        {
            s.Before = [.. done];
            if (s.IsBlock)
            {
                var ends = s.Branches.Select(branch => ComputeBefore(branch, [.. done, s])).ToList();
                done.Add(s);
                // after a join, what every branch did on all of its own paths (a decision inside a branch: only its common part)
                if (s.Kind == StepKinds.Parallel)
                {
                    var seen = done.ToHashSet();
                    foreach (var x in ends.SelectMany(e => e))
                        if (seen.Add(x)) done.Add(x);
                }
            }
            else done.Add(s);
        }
        return done;
    }

    private static bool IsPersonKind(string kind) => kind is StepKinds.Task or StepKinds.Approval;

    /// <summary>Whether <paramref name="earlier"/> can have happened before <paramref name="later"/> on some path: it comes
    /// first in the plan and is not on another branch of a decision both sit in.</summary>
    private static bool Precedes(StepInfo earlier, StepInfo later)
    {
        if (earlier.Order >= later.Order) return false;
        var a = earlier;
        while (a.Parent is { } pa)
        {
            var b = later;
            while (b.Parent is { } pb)
            {
                if (pa == pb && pa.Kind == StepKinds.Decision && a.BranchIndex != b.BranchIndex) return false;
                b = pb;
            }
            a = pa;
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------ durations
    /// <summary>An ISO 8601 duration of the plan, Persian digits allowed; an error with the repairable code when it is
    /// not one (or is zero).</summary>
    /// <param name="working">It is counted in working time: a whole day of the clock («ظرف ۴۸ ساعت») is a working day, not three of eight hours each.</param>
    private IsoDuration? Duration(string? text, string what, string? reference, bool working = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (IsoDuration.TryParse(text, out var d) && !d.IsZero)
        {
            if (!working || d.Hours < 24) return d;
            // (part of a day more is as much of a working day of eight hours)
            var days = d with { Days = d.Days + d.Hours / 24, Hours = (d.Hours % 24 + 2) / 3 };
            Info($"{what} {CompileText.Duration(d, false)} گفته شده؛ {CompileText.Duration(days, true)} حساب شد، چون شب و روز تعطیل در مهلت شمرده نمی‌شود.", reference);
            return days;
        }
        Error("bad_duration", $"{what} «{text}» مدت درستی نیست؛ مدت به قالب ISO 8601 نوشته می‌شود (مثل P2D برای دو روز یا PT4H برای چهار ساعت).", reference);
        return null;
    }

    private static IsoDuration Sum(IsoDuration a, IsoDuration b) =>
        new(a.Years + b.Years, a.Months + b.Months, a.Weeks + b.Weeks, a.Days + b.Days, a.Hours + b.Hours, a.Minutes + b.Minutes, a.Seconds + b.Seconds);

    /// <summary>Deadlines of the steps (person steps only: nothing else waits for anyone).</summary>
    private void Deadlines()
    {
        foreach (var s in _all)
        {
            if (string.IsNullOrWhiteSpace(s.Plan.Due)) continue;
            // «تا تاریخ بازگشت»: a day the case knows
            if (PlanMoment.Of(s.Plan.Due) is { } moment)
            {
                if (!s.Person) Info($"مهلت «{s.Name}» نادیده گرفته شد: مهلت برای مرحله‌ای است که کسی انجام می‌دهد.", s.Id);
                else if (Moment(moment, s, $"مهلت «{s.Name}»", wait: false) is { } day) (s.DueBy, s.DueText, s.DueIn) = (day.Expr, day.Text, day.Length);
                continue;
            }
            var due = Duration(s.Plan.Due, $"مهلت «{s.Name}»", s.Id);
            if (s.Person) s.Due = due;
            else if (due is not null) Info($"مهلت «{s.Name}» نادیده گرفته شد: مهلت برای مرحله‌ای است که کسی انجام می‌دهد.", s.Id);
        }
    }

    // ------------------------------------------------------------------------------------------ text helpers
    /// <summary>A JavaScript string literal (JSON's, which the expression engine reads), Persian kept as is.</summary>
    private static string Js(string value) => JsonSerializer.Serialize(value, Literal);

    /// <summary>Text for a notification's title or body: the engine renders «{{…}}» as expressions, which a person's words
    /// must never become.</summary>
    private static string PlainTemplate(string text)
    {
        var s = text;
        while (s.Contains("{{", StringComparison.Ordinal) || s.Contains("}}", StringComparison.Ordinal))
            s = s.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal);
        return s;
    }
}
