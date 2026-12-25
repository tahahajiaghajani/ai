using System.Text.Json.Nodes;
using Raval.Core.Auth;
using Raval.Core.Expressions;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Compiler;

/// <summary>
/// A directory for compiler tests, as the real one answers (COMPOSER.md §3.3): the initiator and the managers by their
/// rules, a sameAs by the earlier step's node (a step that is not earlier by the node its id would have — the compiler
/// must refuse it), names the test registered by their rules, and any other name a required question actor:&lt;step&gt;
/// whose answer «user:&lt;id&gt;» resolves to that person.
/// </summary>
internal sealed class FakeDirectory : IComposerDirectory
{
    private readonly Dictionary<string, (JsonObject Rule, string Display)> _names = new(StringComparer.Ordinal);

    /// <summary>Every call, in order: what was asked and with which context.</summary>
    public List<(PlanActor Actor, ResolveContext Context)> Calls { get; } = [];

    /// <summary>Resolutions returned as they are, by the actor's text.</summary>
    public Dictionary<string, ActorResolution> Fixed { get; } = new(StringComparer.Ordinal);

    public FakeDirectory Name(string name, JsonObject rule, string? display = null)
    {
        _names[name] = (rule, display ?? name);
        return this;
    }

    public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default)
    {
        Calls.Add((actor, context));
        var r = Decide(actor, context);
        // (the real one says when the person's answer named nobody)
        return Task.FromResult(context.Answer is { Length: > 0 } answer && !answer.StartsWith("user:", StringComparison.Ordinal)
            ? new ActorResolution { Rule = r.Rule, Display = r.Display, Question = r.Question, Issues = r.Issues, Unanswered = $"«{answer}» هم پیدا نشد." } : r);
    }

    private ActorResolution Decide(PlanActor actor, ResolveContext context)
    {
        if (Fixed.TryGetValue(actor.Text, out var fixedOne)) return fixedOne;
        if (context.Answer is { } answer && answer.StartsWith("user:", StringComparison.Ordinal) && Guid.TryParse(answer[5..], out var chosen))
            return new ActorResolution { Rule = Kit.UserRule(chosen), Display = "شخص برگزیده" };
        switch (actor.Kind)
        {
            case ActorKinds.Initiator:
                return new ActorResolution { Rule = new JsonObject { ["rule"] = "initiator" }, Display = "آغازکننده" };
            case ActorKinds.InitiatorManager:
                return new ActorResolution { Rule = new JsonObject { ["rule"] = "initiatorManager" }, Display = "مدیر آغازکننده" };
            case ActorKinds.PreviousManager:
                return new ActorResolution { Rule = new JsonObject { ["rule"] = "previousAssigneeManager" }, Display = "مدیر انجام‌دهندهٔ مرحلهٔ پیش" };
            case ActorKinds.ManagerChain:
                return new ActorResolution { Rule = new JsonObject { ["rule"] = "managerChain", ["levels"] = actor.Levels ?? 1 }, Display = "زنجیرهٔ مدیران" };
            case ActorKinds.SameAs:
            {
                var earlier = context.Earlier.FirstOrDefault(e => e.Id == actor.Step);
                return new ActorResolution
                {
                    Rule = new JsonObject { ["rule"] = "sameAs", ["nodeId"] = earlier?.NodeId ?? "Activity_" + actor.Step },
                    Display = $"انجام‌دهندهٔ «{earlier?.Name ?? actor.Step}»",
                };
            }
        }
        if (actor.Name is { } name && _names.TryGetValue(name, out var known))
            return new ActorResolution { Rule = (JsonObject)known.Rule.DeepClone(), Display = known.Display };
        return new ActorResolution
        {
            Display = actor.Text,
            Question = new ComposerQuestion
            {
                Id = "actor:" + context.StepId, Kind = "actor", Text = $"«{actor.Text}» کیست؟", AllowText = true,
                Options = [new QuestionOption("user:" + Kit.Ahmadi, "احمد احمدی", "کارشناس اعتبارات")],
            },
        };
    }

    public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DirectoryHint>>([]);
}

/// <summary>The workspace's references as the snapshot has them: its published forms, decision tables and processes.</summary>
internal sealed class SnapshotReferences(CatalogSnapshot catalog) : IReferenceChecker
{
    public bool FormsAvailable => true;

    public Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<string>?>(catalog.Forms.FirstOrDefault(f => f.Key == key)?.Fields.Select(f => f.Key).ToList());

    public Task<bool> DecisionExists(string key, CancellationToken ct) => Task.FromResult(catalog.Decisions.Any(d => d.Key == key));

    public Task<int[]?> ProcessVersions(string key, CancellationToken ct) =>
        Task.FromResult(catalog.Processes.FirstOrDefault(p => p.Key == key) is { } p ? p.CurrentVersion is { } v ? new[] { v } : [] : null);
}

/// <summary>Builders of plans and snapshots, the compiler with the fakes, and readers of what it made.</summary>
internal static class Kit
{
    public static readonly ExpressionEngine Expressions = new();
    public static readonly Guid Ahmadi = Guid.Parse("0190a000-0000-7000-8000-000000000001");
    public static readonly Guid Workspace = Guid.Parse("0190a000-0000-7000-8000-0000000000aa");

    public static UserContext Who { get; } =
        UserContext.For(new SessionUser(Guid.Parse("0190a000-0000-7000-8000-000000000099"), "designer", "طراح", null, false, true, false, "test"));

    public static JsonObject UserRule(Guid id, string name = "احمد احمدی") => new()
    {
        ["rule"] = "user",
        ["principals"] = new JsonArray(new JsonObject { ["type"] = "user", ["id"] = id.ToString(), ["name"] = name }),
    };

    /// <summary>A directory knowing «احمدی» (a person) and «کارشناس اعتبارات» (a role held in one unit).</summary>
    public static FakeDirectory Directory() => new FakeDirectory()
        .Name("احمدی", UserRule(Ahmadi), "احمد احمدی")
        .Name("کارشناس اعتبارات", new JsonObject
        {
            ["rule"] = "candidates",
            ["principals"] = new JsonArray(new JsonObject { ["type"] = "role", ["id"] = "0190a000-0000-7000-8000-0000000000c1", ["unitId"] = "0190a000-0000-7000-8000-0000000000d1" }),
        }, "سمت کارشناس اعتبارات (ادارهٔ اعتبارات)");

    public static async Task<Composition> Compile(ComposerPlan plan, CatalogSnapshot? catalog = null, FakeDirectory? directory = null,
        IEnumerable<ComposerAnswer>? answers = null, CompileOptions? options = null, IReferenceChecker? references = null)
    {
        catalog ??= Catalog();
        var compiler = new PlanCompiler(directory ?? Directory(), Expressions, _ => references ?? new SnapshotReferences(catalog));
        return await compiler.Compile(Who, plan, catalog, [.. answers ?? []], options ?? new CompileOptions());
    }

    public static ComposerAnswer Answer(string question, string value) => new() { QuestionId = question, Value = value };

    // ------------------------------------------------------------------------------------------ snapshots
    public static CatalogSnapshot Catalog(IEnumerable<CatalogForm>? forms = null, IEnumerable<KnownField>? fields = null,
        IEnumerable<CatalogProcess>? processes = null, IEnumerable<CatalogNamed>? decisions = null, IEnumerable<CatalogNamed>? connections = null) => new()
    {
        WorkspaceId = Workspace, WorkspaceName = "اعتبارات", CanViewDirectory = true,
        Forms = [.. forms ?? []], Fields = [.. fields ?? []], Processes = [.. processes ?? []], Decisions = [.. decisions ?? []],
        Connections = [.. connections ?? []],
    };

    public static CatalogField CatalogField(string key, string label, string type = "text", bool required = false, JsonObject? definition = null)
    {
        var def = definition ?? new JsonObject();
        def["key"] ??= key;
        def["type"] ??= type;
        def["label"] ??= label;
        return new CatalogField
        {
            Key = key, Label = label, Type = type, Required = required, Sensitive = def["sensitive"]?.GetValue<bool>() == true,
            Options = (def["options"] as JsonArray ?? []).Select(o => o!["label"]!.GetValue<string>()).ToList(), Definition = def,
        };
    }

    public static CatalogForm CatalogForm(string key, string title, string kind = "form", params CatalogField[] fields) => new()
    {
        Id = Guid.NewGuid(), WorkspaceId = Workspace, Key = key, Title = title, Kind = kind, Version = 3, Fields = [.. fields],
    };

    public static KnownField Known(string label, string key, string type, JsonObject definition, params string[] forms) => new()
    {
        NormalizedLabel = Raval.Core.Persian.PersianText.Normalize(label), Label = label, Key = key, Type = type,
        Sensitive = definition["sensitive"]?.GetValue<bool>() == true, Definition = definition, Forms = [.. forms], Count = forms.Length,
    };

    // ------------------------------------------------------------------------------------------ plans
    public static ComposerPlan Plan(string name, IEnumerable<PlanStep> steps, params PlanField[] caseFields) => new()
    {
        Name = name, Summary = "روالی برای آزمون", Steps = [.. steps],
        Forms = [new PlanForm { Ref = "case", Title = "فرم " + name, Role = FormRoles.Case, Sections = [new PlanSection { Title = "اطلاعات درخواست", Fields = [.. caseFields] }] }],
    };

    public static PlanStep Task(string id, string name, PlanActor? actor, params string[] fills) =>
        new() { Id = id, Name = name, Kind = StepKinds.Task, Actor = actor, Fills = [.. fills] };

    public static PlanStep Approval(string id, string name, PlanActor? actor, string? onReject = null) =>
        new() { Id = id, Name = name, Kind = StepKinds.Approval, Actor = actor, OnReject = onReject };

    public static PlanActor Person(string name) => new() { Text = "آقای " + name, Kind = ActorKinds.Person, Name = name };
    public static PlanActor Role(string name) => new() { Text = name, Kind = ActorKinds.Role, Name = name };
    public static PlanActor Initiator() => new() { Text = "خود درخواست‌دهنده", Kind = ActorKinds.Initiator };
    public static PlanActor Manager() => new() { Text = "مدیر درخواست‌دهنده", Kind = ActorKinds.InitiatorManager };
    public static PlanActor SameAs(string step) => new() { Text = "همان کسی که بررسی کرد", Kind = ActorKinds.SameAs, Step = step };

    public static PlanField Field(string label, string type = "text", bool required = false, string? step = null, params string[] options) =>
        new() { Label = label, Type = type, Required = required, Step = step, Options = [.. options] };

    public static PlanCondition When(string field, string op, string? value = null, params string[] values) =>
        new() { Field = field, Op = op, Value = value, Values = [.. values] };

    public static PlanCondition Outcome(string step, string outcome, string? op = null) => new() { Step = step, Outcome = outcome, Op = op };

    // ------------------------------------------------------------------------------------------ reading the result
    public static ProcessModel Model(Composition c)
    {
        var parsed = BpmnParser.Parse(c.Xml);
        Assert.True(parsed.Model is not null, string.Join(" | ", parsed.Issues.Select(i => i.Message)));
        return parsed.Model!;
    }

    public static string[] Errors(Composition c) => [.. c.Issues.Where(i => i.Severity == ComposerIssue.Error).Select(i => i.Code ?? "")];

    public static string Describe(Composition c) =>
        string.Join("\n", c.Issues.Select(i => $"{i.Severity} {i.Code} [{i.Ref}] {i.Message}"));

    /// <summary>The composition compiles to something publishable: no error and no open question.</summary>
    public static void Clean(Composition c)
    {
        Assert.False(c.HasErrors, Describe(c));
        Assert.False(c.HasOpenQuestions, string.Join("\n", c.Questions.Select(q => $"{q.Id}: {q.Text}")));
    }

    public static ComposerIssue Issue(Composition c, string code) =>
        c.Issues.FirstOrDefault(i => i.Code == code) ?? throw new Xunit.Sdk.XunitException($"no issue {code}:\n{Describe(c)}");

    /// <summary>The flows leaving a node, by their target.</summary>
    public static List<SequenceFlow> Out(ProcessModel m, string node) => [.. m.Flows.Values.Where(f => f.Source == node)];

    public static SequenceFlow FlowTo(ProcessModel m, string from, string to) =>
        m.Flows.Values.FirstOrDefault(f => f.Source == from && f.Target == to)
        ?? throw new Xunit.Sdk.XunitException($"no flow {from} → {to}; flows of {from}: {string.Join(", ", Out(m, from).Select(f => f.Target))}");

    public static ComposedStep Step(Composition c, string id) =>
        c.Steps.FirstOrDefault(s => s.Id == id) ?? throw new Xunit.Sdk.XunitException($"no step {id}: {string.Join(", ", c.Steps.Select(s => s.Id))}");

    public static ComposedField FieldOf(Composition c, string label) =>
        c.Forms.SelectMany(f => f.Fields).FirstOrDefault(f => f.Label == label) ?? throw new Xunit.Sdk.XunitException($"no field «{label}»");

    /// <summary>The fields of a schema, sections opened.</summary>
    public static IEnumerable<JsonObject> SchemaFields(JsonObject schema)
    {
        foreach (var c in (schema["components"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (c["type"]?.GetValue<string>() == "section")
                foreach (var inner in SchemaFields(c)) yield return inner;
            else yield return c;
        }
    }

    /// <summary>The field states a node shows, by field label.</summary>
    public static Dictionary<string, string> States(Composition c, ProcessModel m, string nodeId)
    {
        var labels = c.Forms.SelectMany(f => f.Fields).GroupBy(f => f.Key).ToDictionary(g => g.Key, g => g.First().Label);
        var states = m.Node(nodeId).Obj("fieldStates") ?? [];
        return states.ToDictionary(kv => labels.GetValueOrDefault(kv.Key, kv.Key), kv => kv.Value!.GetValue<string>());
    }

    /// <summary>Evaluates a compiled expression as the engine does, over case variables.</summary>
    public static bool Holds(string expression, object variables)
    {
        var vars = System.Text.Json.JsonSerializer.SerializeToNode(variables) as JsonObject ?? [];
        var scope = vars.ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone());
        return Expressions.EvaluateBool(expression, scope);
    }
}
