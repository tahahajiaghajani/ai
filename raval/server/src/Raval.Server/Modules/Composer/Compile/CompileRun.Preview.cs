using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Composer.Compile;

// §3.6 lint and the preview: the process linter over the XML (the composition's own forms answered from their schemas),
// then the composition as the page shows it.
internal sealed partial class CompileRun
{
    /// <summary>
    /// Runs the process linter. Its errors become errors (code <c>lint:&lt;code&gt;</c>), its warnings stay warnings, each
    /// about the step its element belongs to. A step whose missing performer a question or an issue already explains is
    /// not told again.
    /// </summary>
    private async Task Lint(string xml)
    {
        var newForms = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
        foreach (var form in _forms.Where(f => f.IsNew && f.Schema is not null && f.Key.Length > 0))
            newForms[form.Key] = ParsedSchema.Parse((JsonObject)form.Schema!.DeepClone()).Fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var result = await Linter.Run(xml, expressions, new CompositionReferences(references, newForms), ct);
        // flows are numbered as the writer numbers them (Flow_1 …): a flow's issue is about the step it leaves
        List<SimpleFlow> flows = _model is null ? [] : BpmnWriter.Normalize(_model).Flows;
        var timeless = new List<StepInfo>();
        foreach (var issue in result.Issues)
        {
            var step = StepOf(issue.ElementId, flows);
            if (issue.Code == "no_assignment" && step is { ActorReported: true }) continue;
            // (a line for each step would hide what matters; a request sent back to be corrected is no step the person gives a deadline to)
            if (issue.Code == "no_due" && step is not null) { if (issue.ElementId == step.NodeId && !timeless.Contains(step)) timeless.Add(step); continue; }
            var reference = step?.Id ?? issue.ElementId;
            if (issue.IsError) Error("lint:" + issue.Code, issue.Message, reference);
            else Warning(issue.Message, reference, "lint:" + issue.Code);
        }
        var names = timeless.Select(x => x.Name).Distinct().ToList();
        if (timeless.Count > 0)
            Add(new ComposerIssue(ComposerIssue.Info, (timeless.Count == _all.Count(x => x.Person) ? "برای هیچ مرحله‌ای مهلت گفته نشده است" : $"برای {string.Join("، ", names.Take(MaxTimeless).Select(x => $"«{x}»"))}{(names.Count > MaxTimeless ? " و …" : "")} مهلت گفته نشده است")
                + "؛ اگر مهلتی دارند، بگویید (مثلاً «تأیید مدیر ظرف ۲ روز»).", null, "lint:no_due"));
    }

    /// <summary>Most steps without a deadline that are named.</summary>
    private const int MaxTimeless = 6;

    private StepInfo? StepOf(string? elementId, List<SimpleFlow> flows)
    {
        if (string.IsNullOrEmpty(elementId)) return null;
        if (_nodeStep.TryGetValue(elementId, out var step)) return step;
        if (elementId.StartsWith("Flow_", StringComparison.Ordinal)
            && int.TryParse(elementId.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= flows.Count)
            return _nodeStep.GetValueOrDefault(flows[n - 1].From);
        return null;
    }

    // ------------------------------------------------------------------------------------------ the composition
    private Composition Preview(string name, string xml) => new()
    {
        Name = name,
        Summary = PersianText.Clean(plan.Summary) is { Length: > 0 } summary ? summary : null,
        Category = PersianText.Clean(plan.Category) is { Length: > 0 } category ? category : null,
        ProcessKey = _processKey,
        Xml = xml,
        Forms = [.. _forms.Select(ComposedFormOf)],
        Steps = ComposedSteps(),
        // errors first, then warnings, then notes, each in the order they were found
        Issues = [.. _issues.Select((issue, i) => (issue, i)).OrderBy(x => Rank(x.issue.Severity)).ThenBy(x => x.i).Select(x => x.issue)],
        Questions = [.. _questions],
        SimilarProcesses = Similar(name),
        Reuse = Counts(),
    };

    private static int Rank(string severity) => severity switch { ComposerIssue.Error => 0, ComposerIssue.Warning => 1, _ => 2 };

    private ComposedForm ComposedFormOf(FormInfo form) => new()
    {
        Ref = form.Ref,
        Title = form.Title,
        Role = form.Role,
        Status = form.IsNew ? "new" : "existing",
        Key = form.Key,
        ExistingFormId = form.Existing?.Id,
        ExistingVersion = form.Existing?.Version,
        Schema = form.IsNew ? form.Schema?.DeepClone() as JsonObject : null,
        Fields =
        [
            .. form.Fields.Select(f => new ComposedField
            {
                Key = f.Key, Label = f.Label, Type = f.Type, TypeLabel = TypeLabel(f.Type), Required = f.Required, Sensitive = f.Sensitive,
                Options = [.. f.Options.Select(o => o.Label)], Settings = InWords(f), Step = f.EnteredAt, ReusedFromForm = f.ReusedFromForm, ReusedFromKey = f.ReusedFromKey,
            }),
        ],
    };

    /// <summary>The start, then every step in plan order (a rejection's rework right after its approval).</summary>
    private List<ComposedStep> ComposedSteps()
    {
        var list = new List<ComposedStep>
        {
            Fill(new ComposedStep
            {
                Id = "start", NodeId = "StartEvent_1", Name = "ثبت درخواست", Kind = "start", KindLabel = CompileText.KindLabel("start"),
                Actor = InitiatorText, ActorResolved = true, FormRef = _case.Ref, FormMode = "case",
            }, _startStates),
        };
        foreach (var s in _all.OrderBy(x => x.Order))
        {
            var (condition, expression) = When(s);
            var step = new ComposedStep
            {
                Id = s.Id, NodeId = s.NodeId, Name = s.Person ? TaskName(s) : s.Name, Kind = s.Kind, KindLabel = CompileText.KindLabel(s.Kind),
                ParentId = s.Parent?.Id, Branch = s.Parent is { } p ? BranchName(p, s.BranchIndex) : null,
                Condition = condition, Expression = expression,
            };
            if (s.Person)
            {
                step.Actor = s.ActorDisplay;
                step.ActorResolved = s.ActorResolved;
                step.Assignment = s.Assignment?.DeepClone() as JsonObject;
                step.FormRef = (s.StepForm ?? _case).Ref;
                step.FormMode = s.StepForm is null ? "case" : "task";
                step.Due = s.DueText ?? (s.Due is { } due ? CompileText.Duration(due, true) : null);
                step.Late = [.. s.Late];
                Fill(step, s.States);
            }
            else if (s.Kind == StepKinds.Notify)
            {
                step.Actor = s.ActorDisplay;
                step.ActorResolved = s.ActorResolved;
            }
            else
            {
                step.ActorResolved = true;
                if (s.Kind == StepKinds.Wait) step.Due = s.DueText ?? (IsoDurationOf(s.Plan.Wait) is { } wait ? CompileText.Duration(wait, s.Plan.WaitWorking) : null);
                if (s.Kind == StepKinds.Operation && s.OperationTitle is { } title) step.Actor = $"سامانه («{title}»)";
            }
            list.Add(step);
            if (s.ReworkNodeId is { } rework)
                list.Add(Fill(new ComposedStep
                {
                    Id = s.Id + "_rework", NodeId = rework, Name = "اصلاح درخواست", Kind = StepKinds.Task, KindLabel = CompileText.KindLabel(StepKinds.Task),
                    ParentId = s.Id, Branch = "رد", Actor = InitiatorText, ActorResolved = true,
                    Assignment = new JsonObject { ["rule"] = "initiator" }, FormRef = _case.Ref, FormMode = "case",
                }, _startStates));
        }
        return list;
    }

    private static IsoDuration? IsoDurationOf(string? text) => IsoDuration.TryParse(text, out var d) && !d.IsZero ? d : null;

    private static ComposedStep Fill(ComposedStep step, IEnumerable<(FieldInfo Field, string State)> states)
    {
        foreach (var (f, state) in states)
            (state switch
            {
                "required" => step.Required,
                "editable" => step.Editable,
                "readonly" => step.ReadOnly,
                _ => step.Hidden,
            }).Add(f.Label);
        return step;
    }

    /// <summary>When a step happens, in words and as an expression: the conditions of the blocks and branches it sits in,
    /// outermost first, then its own.</summary>
    private static (string? Text, string? Expression) When(StepInfo s)
    {
        var texts = new List<string>();
        var exprs = new List<string>();
        var chain = s.Ancestors().Reverse().ToList();
        for (var i = 0; i < chain.Count; i++)
        {
            var block = chain[i];
            if (block.OnlyIfText is { Length: > 0 } t) texts.Add(t);
            if (block.OnlyIfExpr is { } e) exprs.Add(e);
            var inner = i + 1 < chain.Count ? chain[i + 1] : s;
            if (block.Kind == StepKinds.Decision && inner.BranchIndex >= 0 && inner.BranchIndex < block.BranchConditions.Count)
            {
                var (text, expr, isDefault, _) = block.BranchConditions[inner.BranchIndex];
                if (text is { Length: > 0 }) texts.Add(text);
                if (!isDefault && expr is not null) exprs.Add(expr);
            }
        }
        if (s.OnlyIfText is { Length: > 0 } own) texts.Add(own);
        if (s.OnlyIfExpr is { } ownExpr) exprs.Add(ownExpr);
        return (texts.Count == 0 ? null : string.Join(" و ", texts),
            exprs.Count == 0 ? null : exprs.Count == 1 ? exprs[0] : string.Join(" && ", exprs.Select(Paren)));
    }

    // ------------------------------------------------------------------------------------------ similar processes, reuse
    /// <summary>
    /// Processes the person can see that look like this one — by name, description and step names, each where both
    /// have it — best first, at most three, from a score of 0.35.
    /// </summary>
    private List<SimilarProcess> Similar(string name)
    {
        var steps = string.Join(" ", _all.Where(s => s.Person).Select(s => s.Name));
        var summary = PersianText.Clean(plan.Summary);
        var list = new List<SimilarProcess>();
        foreach (var p in catalog.Processes)
        {
            double score = 0, weight = 0;
            void Part(double w, string a, string b)
            {
                if (a.Length == 0 || b.Length == 0) return;
                score += w * ComposerText.Similarity(a, b);
                weight += w;
            }
            Part(0.6, name, p.Name);
            Part(0.2, summary, PersianText.Clean(p.Description));
            Part(0.2, steps, string.Join(" ", p.Steps));
            if (weight == 0) continue;
            var total = Math.Round(score / weight, 2, MidpointRounding.AwayFromZero);
            if (total < 0.35) continue;
            list.Add(new SimilarProcess { Id = p.Id, Key = p.Key, Name = p.Name, Score = total, CanReplaceDraft = p.CanDesign && !p.DraftChanged });
        }
        return [.. list.OrderByDescending(x => x.Score).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).Take(3)];
    }

    private ReuseCounts Counts() => new()
    {
        ExistingForms = _forms.Count(f => !f.IsNew),
        NewForms = _forms.Count(f => f.IsNew),
        ReusedFields = _forms.Sum(f => f.IsNew ? f.Fields.Count(x => x.ReusedFromKey is not null) : f.Fields.Count),
        NewFields = _forms.Where(f => f.IsNew).Sum(f => f.Fields.Count(x => x.ReusedFromKey is null)),
    };
}
