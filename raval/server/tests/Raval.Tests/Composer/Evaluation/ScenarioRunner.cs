using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Tests.Composer.Knowledge;
using Raval.Tests.Composer.Pipeline;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// The composer's evaluation (docs/spec/COMPOSER.md §8): a scenario is a Persian description of a banking process on the
/// sample bank (<see cref="BankTestApp"/>, docs/spec/COMPOSER-SCENARIOS.md), the agents' answers as a good model gives them,
/// replies to the questions a person would give, and expectations. <see cref="Run"/> plays it through the real pipeline
/// (catalog, directory, compiler, job, commit) with the model given (recorded answers offline, a real model live) and
/// scores every expectation; the offline test demands them all, the live run reports the score.
/// </summary>
public sealed class Scenario
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>The recorded answers: structure, forms, review (each the agent's whole JSON).</summary>
    public JsonObject Answers { get; set; } = [];
    /// <summary>What a person answers when asked: question id → value; «@kind:name» names the bank's people, roles,
    /// groups, units and skills by name («user:@رضا محمدی»).</summary>
    public Dictionary<string, string> Replies { get; set; } = [];
    public Expectations Expect { get; set; } = new();

    public static string Folder([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "scenarios");

    /// <param name="folder">Another folder of texts in the same shape (the live run on descriptions of one's own).</param>
    public static List<Scenario> All(string? folder = null) =>
    [
        .. Directory.GetFiles(string.IsNullOrEmpty(folder) ? Folder() : folder, "*.json").Order(StringComparer.Ordinal)
            .Select(f => JsonSerializer.Deserialize<Scenario>(File.ReadAllText(f), ComposerJson.Options)!),
    ];
}

public sealed class Expectations
{
    /// <summary>Steps by the plan's id (offline) — or by a word of their name (live: a real model picks its own ids).</summary>
    public List<StepExpectation> Steps { get; set; } = [];
    /// <summary>Labels of the case form's fields (at least these).</summary>
    public List<string> Fields { get; set; } = [];
    /// <summary>Labels taken from an existing form's field («از فرم X»).</summary>
    public List<string> Reused { get; set; } = [];
    /// <summary>Keys of existing forms the composition reuses as they are.</summary>
    public List<string> ExistingForms { get; set; } = [];
    /// <summary>Ids of questions asked before the replies.</summary>
    public List<string> Questions { get; set; } = [];
    /// <summary>Words of warnings or notes that must be there.</summary>
    public List<string> Warnings { get; set; } = [];
    /// <summary>The number of step forms (role step).</summary>
    public int? StepForms { get; set; }
    /// <summary>Commit creates the forms and the process (the default).</summary>
    public bool Commit { get; set; } = true;
}

public sealed class StepExpectation
{
    public string? Id { get; set; }
    /// <summary>A word of the step's name (live matching).</summary>
    public string? Name { get; set; }
    public string? Kind { get; set; }
    /// <summary>The assignment's rule (user, candidates, initiatorRole, roleInUnit, unitManager, managerChain …).</summary>
    public string? Rule { get; set; }
    public string? Role { get; set; }
    public string? Person { get; set; }
    public string? Group { get; set; }
    public string? Unit { get; set; }
    public string? UnitKind { get; set; }
    /// <summary>The label of the form's field whose value is the unit («مدیر واحد مبدأ» → the field «واحد مبدأ»).</summary>
    public string? UnitField { get; set; }
    public int? Levels { get; set; }
    public string? Skill { get; set; }
    /// <summary>The step's node in a sameAs.</summary>
    public string? SameAs { get; set; }
    /// <summary>Parts of the compiled expression of its condition (a field key, a number …).</summary>
    public List<string> Condition { get; set; } = [];
    /// <summary>Labels the step enters (editable or required there).</summary>
    public List<string> Fills { get; set; } = [];
    /// <summary>Its deadline as the preview says it («۲ روز کاری»).</summary>
    public string? Due { get; set; }
    /// <summary>notify: the step exists as a notification (a service task).</summary>
    public bool? Notify { get; set; }
}

/// <summary>One check of a scenario's run and whether it held.</summary>
public sealed record Check(string What, bool Ok, string? Detail = null);

public sealed class ScenarioResult
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public List<Check> Checks { get; } = [];
    public int Passed => Checks.Count(c => c.Ok);
    public double Score => Checks.Count == 0 ? 0 : (double)Passed / Checks.Count;
    public Composition? Preview { get; set; }
    public List<string> Errors { get; set; } = [];
    public TimeSpan Took { get; set; }
    public bool AiUsed { get; set; }
    /// <summary>The composition's state (the agents' JSON, notes): what to read when a live score is low.</summary>
    public string? State { get; set; }
    public string Failed => string.Join("\n", Checks.Where(c => !c.Ok).Select(c => $"✗ {c.What}{(c.Detail is null ? "" : " — " + c.Detail)}"));
}

public static class ScenarioRunner
{
    /// <summary>The recorded answers by the agent a request is for (the schema tells: a repair asks the same agent again).</summary>
    public static Func<ChatRequest, AiCaller, string> Recorded(Scenario s) => (r, caller) =>
    {
        if (caller.Feature == "process.compose.review") return s.Answers["review"]?.ToJsonString() ?? """{"issues":[]}""";
        if (Answers.IsForms(r)) return s.Answers["forms"]!.ToJsonString();
        return s.Answers["structure"]!.ToJsonString();
    };

    /// <summary>
    /// Plays the scenario: starts the composition as <paramref name="who"/>, drives its job, replies to the questions it asks
    /// (once), checks the preview against the expectations, and commits. <paramref name="byName"/> matches steps by a word of
    /// their name instead of the plan's id (a live model).
    /// </summary>
    public static async Task<ScenarioResult> Run(BankTestApp app, Scenario s, UserContext who, bool byName = false, int maxRuns = 60)
    {
        var started = DateTime.UtcNow;
        var result = new ScenarioResult { Name = s.Name };
        var id = await app.WithScope(sp => sp.GetRequiredService<ComposerService>().Start(who,
            new ComposeRequest(app.Bank.Workspace, s.Description, null), default));
        await app.Drive(id, maxRuns);
        var (status, _) = await app.Row(id);
        var preview = await Preview(app, id);
        // the questions it asked before any reply
        foreach (var q in s.Expect.Questions)
            result.Checks.Add(new Check($"پرسش {q}", preview?.Questions.Any(x => x.Id == q || (byName && x.Kind == q.Split(':')[0])) == true,
                preview is null ? "پیش‌نمایشی نیست" : string.Join("، ", preview.Questions.Select(x => x.Id))));
        if (status is "questions" or "ready" && preview is not null)
        {
            var replies = preview.Questions.Where(q => !q.Answered)
                .Select(q => (q, value: Reply(app.Bank, s, q))).Where(x => x.value is not null)
                .Select(x => new ComposeAnswer(x.q.Id, x.value)).ToList();
            if (replies.Count > 0)
            {
                await app.WithScope(async sp => { await sp.GetRequiredService<ComposerService>().Answers(who, id, new ComposeAnswersRequest(replies, null), default); return 0; });
                await app.Drive(id, maxRuns);
                (status, _) = await app.Row(id);
                preview = await Preview(app, id);
            }
        }
        result.Status = status;
        result.Preview = preview;
        result.AiUsed = await app.Db.Scalar<bool>("select ai_used from bpm.compositions where id = @id", new { id });
        result.State = await app.Db.Scalar<string?>("select jsonb_pretty(state) from bpm.compositions where id = @id", new { id });
        result.Checks.Add(new Check("آماده", status == "ready", status + (preview is null ? "" : " — " + string.Join("؛ ", preview.Questions.Where(q => q.Required && !q.Answered).Select(q => q.Id + ": " + q.Text)))));
        if (preview is null)
        {
            result.Took = DateTime.UtcNow - started;
            return result;
        }
        result.Errors = [.. preview.Issues.Where(i => i.Severity == ComposerIssue.Error).Select(i => $"{i.Code}: {i.Message}")];
        result.Checks.Add(new Check("بی‌خطا", result.Errors.Count == 0, string.Join("؛ ", result.Errors)));
        CheckSteps(app.Bank, s, preview, byName, result);
        CheckForms(s, preview, result);
        foreach (var w in s.Expect.Warnings)
            result.Checks.Add(new Check($"هشدار «{w}»", preview.Issues.Any(i => i.Message.Contains(w, StringComparison.Ordinal)),
                string.Join("؛ ", preview.Issues.Where(i => i.Severity != ComposerIssue.Error).Select(i => i.Message))));
        if (s.Expect.Commit && status == "ready" && result.Errors.Count == 0)
        {
            try
            {
                var commit = await app.WithScope(sp => sp.GetRequiredService<ComposerCommit>().Commit(who, id, new CommitRequest(null, null, null), default));
                var draft = await app.Db.Scalar<string>("select draft_xml from bpm.processes where id = @p", new { p = commit.ProcessId });
                result.Checks.Add(new Check("ساخت", draft is { Length: > 0 }, string.Join("؛ ", commit.Warnings)));
            }
            catch (Exception e)
            {
                result.Checks.Add(new Check("ساخت", false, e.Message));
            }
        }
        result.Took = DateTime.UtcNow - started;
        return result;
    }

    private static async Task<Composition?> Preview(BankTestApp app, Guid id)
    {
        var node = await app.Db.Scalar<string?>("select preview::text from bpm.compositions where id = @id", new { id });
        return node is null ? null : JsonSerializer.Deserialize<Composition>(node, ComposerJson.Options);
    }

    /// <summary>The scenario's reply to a question, its bank names made ids; for a question it has none for, the first
    /// option when the question is a form's (keep the existing form) — else nothing.</summary>
    internal static string? Reply(BankIds bank, Scenario s, ComposerQuestion q)
    {
        if (!s.Replies.TryGetValue(q.Id, out var v))
        {
            // a live model names its steps itself: a reply by the question's kind and the step's words
            var key = s.Replies.Keys.FirstOrDefault(k => k.StartsWith(q.Kind + ":", StringComparison.Ordinal) && k.Contains('~')
                && q.Text.Contains(k[(k.IndexOf('~') + 1)..], StringComparison.Ordinal));
            if (key is null)
            {
                // a form the composer would reuse without some of the plan's information: the person keeps the existing
                // form when it lacks one at most («… این اطلاعات را ندارد: «X»»), and takes a new one when it lacks more
                if (q.Kind != "form") return null;
                var missing = q.Text.Split(':').ElementAtOrDefault(1)?.Count(ch => ch == '«') ?? 0;
                return missing <= 1 ? q.Options.FirstOrDefault(o => o.Value.StartsWith("reuse:", StringComparison.Ordinal))?.Value
                    : q.Options.FirstOrDefault(o => o.Value == "new")?.Value;
            }
            v = s.Replies[key];
        }
        var at = v.IndexOf(":@", StringComparison.Ordinal);
        if (at < 0) return v;
        var kind = v[..at];
        var name = v[(at + 2)..];
        var map = kind switch
        {
            "user" => bank.People, "role" => bank.Roles, "group" => bank.Groups, "unit" or "unitManager" => bank.Units, "skill" => bank.Skills, _ => null,
        };
        return map is not null && map.TryGetValue(name, out var gid) ? $"{kind}:{gid}" : v;
    }

    private static void CheckSteps(BankIds bank, Scenario s, Composition preview, bool byName, ScenarioResult result)
    {
        var used = new HashSet<ComposedStep>();
        foreach (var e in s.Expect.Steps)
        {
            var label = e.Id ?? e.Name ?? "?";
            ComposedStep? step;
            if (byName)
            {
                // a real model numbers its steps itself: the expectation is matched to the step that meets most of it
                step = preview.Steps.Where(x => x.Kind != "start" && !used.Contains(x))
                    .Select(x => (x, score: StepChecks(bank, e, x, preview, true).Count(c => c.Ok) + (e.Kind is not null && x.Kind == e.Kind ? 0.5 : 0)))
                    .OrderByDescending(t => t.score).ThenBy(t => preview.Steps.IndexOf(t.x)).Select(t => t.x).FirstOrDefault();
            }
            else step = e.Id is null
                ? preview.Steps.FirstOrDefault(x => e.Name is not null && ComposerText.ContainsWords(x.Name, e.Name) && (e.Kind is null || x.Kind == e.Kind))
                : preview.Steps.FirstOrDefault(x => x.Id == e.Id);
            if (step is null)
            {
                result.Checks.Add(new Check($"مرحلهٔ {label}", false, "نیست: " + string.Join("، ", preview.Steps.Select(x => $"{x.Id} {x.Name}"))));
                continue;
            }
            used.Add(step);
            foreach (var c in StepChecks(bank, e, step, preview, byName)) result.Checks.Add(c with { What = $"{label} ({step.Name}): {c.What}" });
        }
    }

    private static List<Check> StepChecks(BankIds bank, StepExpectation e, ComposedStep step, Composition preview, bool byName)
    {
        var checks = new List<Check>();
        void Is(string what, bool ok, string? detail = null) => checks.Add(new Check(what, ok, detail));
        if (e.Kind is not null) Is("نوع " + e.Kind, step.Kind == e.Kind, step.Kind);
        var rule = step.Assignment;
        string? Str(JsonObject? o, string k) => o?[k] is JsonValue jv && jv.TryGetValue<string>(out var x) ? x : null;
        var principal = rule?["principals"] is JsonArray ps && ps.Count > 0 ? ps[0] as JsonObject : null;
        var ruleText = rule?.ToJsonString() ?? "بی‌قاعده: " + step.Actor;
        // «a|b»: either is right (an equivalent rule a good model may choose)
        if (e.Rule is not null) Is("قاعدهٔ " + e.Rule, e.Rule.Split('|').Contains(Str(rule, "rule")), ruleText);
        if (e.Role is not null) Is("سمت " + e.Role, (Str(rule, "roleId") ?? (Str(principal, "type") == "role" ? Str(principal, "id") : null)) == bank.Roles[e.Role].ToString(), ruleText);
        if (e.Person is not null) Is("شخص " + e.Person, Str(principal, "id") == bank.People[e.Person].ToString(), ruleText);
        if (e.Group is not null) Is("گروه " + e.Group, Str(principal, "type") == "group" && Str(principal, "id") == bank.Groups[e.Group].ToString(), ruleText);
        if (e.Unit is not null) Is("واحد " + e.Unit, (Str(rule, "unitId") ?? Str(principal, "unitId") ?? (Str(principal, "type") == "org_unit" ? Str(principal, "id") : null)) == bank.Units[e.Unit].ToString(), ruleText);
        if (e.UnitKind is not null) Is("نوع واحد " + e.UnitKind, Str(rule, "unitKind") == e.UnitKind, ruleText);
        if (e.UnitField is not null)
            Is("واحد فیلد " + e.UnitField, Str(rule, "unitFrom") == "variable" && preview.Forms.SelectMany(f => f.Fields)
                .Any(f => f.Key == Str(rule, "unitVariable") && ComposerText.Norm(f.Label) == ComposerText.Norm(e.UnitField)), ruleText);
        if (e.Levels is not null) Is("سطح " + e.Levels, rule?["levels"]?.GetValue<int>() == e.Levels, ruleText);
        if (e.Skill is not null) Is("مهارت " + e.Skill, (rule?["skills"] as JsonArray)?.Any(x => Str(x as JsonObject, "skillId") == bank.Skills[e.Skill].ToString()) == true, ruleText);
        if (e.SameAs is not null)
        {
            // offline by the plan's id; live: the target is any earlier person step whose node the rule names
            var target = byName ? preview.Steps.FirstOrDefault(x => x.NodeId == Str(rule, "nodeId")) : preview.Steps.FirstOrDefault(x => x.Id == e.SameAs);
            Is("همان انجام‌دهندهٔ " + e.SameAs, Str(rule, "rule") == "sameAs" && target is not null && Str(rule, "nodeId") == target.NodeId, ruleText);
        }
        foreach (var c in e.Condition)
            Is("شرط شامل " + c, (step.Expression ?? "").Contains(c, StringComparison.Ordinal), step.Expression ?? "بی‌شرط");
        foreach (var f in e.Fills)
            Is("ورود " + f, step.Editable.Concat(step.Required).Any(x => ComposerText.Norm(x) == ComposerText.Norm(f)),
                string.Join("، ", step.Editable.Concat(step.Required).Distinct()));
        if (e.Due is not null) Is("مهلت " + e.Due, step.Due == e.Due, step.Due ?? "بی‌مهلت");
        if (e.Notify is true) Is("اعلان", step.Kind == StepKinds.Notify, step.Kind);
        return checks;
    }

    private static void CheckForms(Scenario s, Composition preview, ScenarioResult result)
    {
        var all = preview.Forms.SelectMany(f => f.Fields).ToList();
        foreach (var label in s.Expect.Fields)
            result.Checks.Add(new Check($"فیلد «{label}»", label.Split('|').Any(l => all.Any(f => ComposerText.Norm(f.Label) == ComposerText.Norm(l))),
                string.Join("، ", all.Select(f => f.Label))));
        foreach (var label in s.Expect.Reused)
            result.Checks.Add(new Check($"فیلد موجود «{label}»", all.Any(f => ComposerText.Norm(f.Label) == ComposerText.Norm(label) && f.ReusedFromForm is not null),
                string.Join("، ", all.Where(f => f.ReusedFromForm is not null).Select(f => f.Label))));
        foreach (var key in s.Expect.ExistingForms)
            result.Checks.Add(new Check($"فرم موجود {key}", preview.Forms.Any(f => f.Status == "existing" && f.Key == key),
                string.Join("، ", preview.Forms.Select(f => $"{f.Key} ({f.Status})"))));
        if (s.Expect.StepForms is { } n)
            result.Checks.Add(new Check($"{n} فرم مرحله", preview.Forms.Count(f => f.Role == FormRoles.Step) == n,
                string.Join("، ", preview.Forms.Select(f => $"{f.Title} ({f.Role})"))));
    }

    /// <summary>A Markdown table of the results (the live run's report).</summary>
    public static string Report(IReadOnlyList<ScenarioResult> results, string model)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"# Composer evaluation — {model}");
        sb.AppendLine();
        sb.AppendLine($"Overall: {results.Sum(r => r.Passed)}/{results.Sum(r => r.Checks.Count)} checks ({100.0 * results.Sum(r => r.Passed) / Math.Max(1, results.Sum(r => r.Checks.Count)):0.0}%), " +
                      $"{results.Count(r => r.Status == "ready")}/{results.Count} ready, {results.Count(r => r.Errors.Count == 0 && r.Status == "ready")}/{results.Count} without errors.");
        sb.AppendLine();
        sb.AppendLine("| scenario | status | AI | checks | score | time |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var r in results)
            sb.AppendLine($"| {r.Name} | {r.Status} | {(r.AiUsed ? "yes" : "no")} | {r.Passed}/{r.Checks.Count} | {100 * r.Score:0}% | {r.Took.TotalSeconds:0}s |");
        sb.AppendLine();
        foreach (var r in results.Where(r => r.Passed < r.Checks.Count))
        {
            sb.AppendLine($"## {r.Name}");
            sb.AppendLine("```");
            sb.AppendLine(r.Failed);
            sb.AppendLine("```");
        }
        return sb.ToString();
    }
}
