using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Compile;

// §3.3 actors: who does each step and who a notification reaches, through the directory; escalation targets the same way.
internal sealed partial class CompileRun
{
    private const string InitiatorText = "آغازکنندهٔ درخواست";

    /// <summary>
    /// The people of every step, in plan order (a sameAs needs the steps before it): person steps get the engine's
    /// assignment rule from the directory, notifications their recipients. A step nobody can be found for has no rule and
    /// says why — the directory's question, or an error <c>no_actor</c>.
    /// </summary>
    private async Task ResolveActors()
    {
        foreach (var s in _all)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Person) await ResolvePerson(s);
            else if (s.Kind == StepKinds.Notify) await ResolveRecipients(s);
        }
    }

    private static bool IsSystemActor(PlanActor? a) =>
        a is null || string.Equals((a.Kind ?? "").Trim(), ActorKinds.System, StringComparison.OrdinalIgnoreCase);

    private async Task ResolvePerson(StepInfo s)
    {
        var actor = s.Plan.Actor;
        if (IsSystemActor(actor))
        {
            if (s.Manual)
            {
                // an operation done by hand: whoever did the last step for sure before it, else the initiator
                var last = s.Before.LastOrDefault(b => b.Person && Unconditional(b) && b.Assignment is not null);
                if (last is not null)
                {
                    s.Assignment = new JsonObject { ["rule"] = "sameAs", ["nodeId"] = last.NodeId };
                    s.ActorDisplay = $"انجام‌دهندهٔ «{last.Name}»";
                }
                else
                {
                    s.Assignment = new JsonObject { ["rule"] = "initiator" };
                    s.ActorDisplay = InitiatorText;
                }
                s.ActorResolved = true;
                return;
            }
            Error("no_actor", $"برای «{s.Name}» گفته نشده چه کسی آن را انجام می‌دهد.", s.Id);
            s.ActorReported = true;
            return;
        }
        if (Nameless(actor!) && !_answers.ContainsKey("actor:" + s.Id))
        {
            AskWho(s);
            return;
        }
        if ((await InUnitOfField(s, actor!) ?? OfField(s, actor!) ?? ManagerOfField(s, actor!)) is { } placed)
        {
            (s.Assignment, s.ActorDisplay, s.ActorResolved) = (placed.Rule, placed.Display, true);
            return;
        }
        var resolution = actor!.Or is { Count: > 0 } ? await OneOf(actor, s.Id, s, $"شرح می‌گوید «{s.Name}» با «{{0}}» است. ", "انجام بدهد") : await Resolve(actor, s.Id, s);
        s.Assignment = resolution.Rule?.DeepClone() as JsonObject;
        s.ActorDisplay = resolution.Display is { Length: > 0 } d ? d : PersianText.Clean(actor!.Text);
        s.ActorResolved = resolution.Resolved;
        if (!resolution.Resolved)
        {
            s.ActorReported = true;
            if (resolution.Question is not { Required: true } && !resolution.Issues.Any(i => i.Code == "no_actor" && i.Severity == ComposerIssue.Error))
                Error("no_actor", $"انجام‌دهندهٔ «{s.Name}» («{PersianText.Clean(actor!.Text)}») در سامانه پیدا نشد.", s.Id);
            return;
        }
        if (Rule(s.Assignment) == "sameAs") CheckSameAs(s);
    }

    /// <summary>
    /// «رئیس شعبه یا معاون شعبه»: whoever of them takes the task first — people, groups, units and roles of one unit go in one rule. Rules the
    /// engine cannot join (a role near the initiator, somebody's manager) leave the first of them, and the person is asked which; so is
    /// one of them nobody was found for. Their answer decides alone; one that names nobody leaves the question standing, saying so.
    /// </summary>
    /// <param name="questionStep">What the question is about: the step, or its escalation.</param>
    /// <param name="said">What the text says of them, for the question ({0}: their names).</param>
    private async Task<ActorResolution> OneOf(PlanActor actor, string questionStep, StepInfo s, string said, string does)
    {
        var note = "";
        if (_answers.TryGetValue("actor:" + questionStep, out var answer) && answer.Length > 0)
        {
            var answered = await Find(Alone(actor), questionStep, s, answer);
            if (answered is { Resolved: true, Unanswered: null })
            {
                Tell(answered.Issues, s);
                return answered;
            }
            note = answered.Unanswered is { } unknown ? unknown + " " : "";
        }
        var all = new List<(PlanActor Said, ActorResolution Found)>();
        foreach (var one in Alternatives(actor, s)) all.Add((one, await Find(one, questionStep, s)));
        Tell(all.SelectMany(x => x.Found.Issues), s);
        string Called((PlanActor Said, ActorResolution Found) x) => x.Found is { Resolved: true, Display.Length: > 0 } ? x.Found.Display! : PersianText.Clean(x.Said.Text);
        var names = string.Join(" یا ", all.Select(Called));
        var found = all.Where(x => x.Found.Resolved).ToList();
        if (found.Count == all.Count && found.All(x => Rule(x.Found.Rule) is "user" or "candidates" && x.Found.Rule!["includeSubUnits"] is null))
        {
            var principals = new JsonArray([.. found.SelectMany(x => x.Found.Rule!["principals"]!.AsArray()).DistinctBy(p => p!.ToJsonString()).Select(p => p!.DeepClone())]);
            return new ActorResolution { Rule = new JsonObject { ["rule"] = "candidates", ["principals"] = principals }, Display = names };
        }
        var missing = all.Where(x => !x.Found.Resolved).Select(x => $"«{PersianText.Clean(x.Said.Text)}»").ToList();
        Ask(new ComposerQuestion
        {
            Id = "actor:" + questionStep, Kind = "actor", About = s.Id, AllowText = true, Required = found.Count == 0,
            Text = note + string.Format(System.Globalization.CultureInfo.InvariantCulture, said, names) + (missing.Count > 0 ? $"{string.Join(" و ", missing)} پیدا نشد؛ چه کسی {does}؟" : $"این‌ها در یک مرحله با هم گذاشته نمی‌شوند؛ کدام {does}؟"),
            Options = [.. all.SelectMany(x => x.Found.Resolved ? OptionOf(x.Found) is { } o ? [o] : [] : x.Found.Question?.Options ?? []).DistinctBy(o => o.Value).Take(MostOfOneOf)],
        });
        if (found.Count == 0) return new ActorResolution { Display = names, Question = new ComposerQuestion { Id = "actor:" + questionStep, Required = true } };
        Warning($"«{s.Name}» فعلاً به «{Called(found[0])}» سپرده شد؛ شرح {string.Join(" و ", all.Where(x => x != found[0]).Select(x => $"«{Called(x)}»"))} را هم گفته است.", s.Id);
        return new ActorResolution { Rule = found[0].Found.Rule, Display = Called(found[0]) };
    }

    /// <summary>What the directory says beside whom it found, about the step unless it says otherwise. Units without a head (<see cref="ComposerDirectory.NoHead"/>) stop whoever a head's step
    /// is asked for, not a notice, which finds somebody else; and they are told once, however many steps are their heads'.</summary>
    private void Tell(IEnumerable<ComposerIssue> issues, StepInfo s)
    {
        foreach (var issue in issues)
            if (issue.Code != ComposerDirectory.NoHead || s.Person && !_issues.Any(i => i.Code == issue.Code && i.Message == issue.Message)) Add(issue with { Ref = issue.Ref ?? s.Id });
    }

    /// <summary>Asks the directory about one of several, telling nothing of it yet.</summary>
    private Task<ActorResolution> Find(PlanActor one, string questionStep, StepInfo s, string? answer = null) =>
        ManagerOfField(s, one, questionStep) is { } manager ? Task.FromResult(new ActorResolution { Rule = manager.Rule, Display = manager.Display }) : directory.Resolve(who, one, new ResolveContext { StepId = questionStep, Answer = answer, Earlier = [.. s.Before.Select(b => b.Ref())], Catalog = catalog }, ct);

    private static PlanActor Alone(PlanActor a) => new() { Text = a.Text, Kind = a.Kind, Name = a.Name, Unit = a.Unit, Levels = a.Levels, Of = a.Of, Pick = a.Pick, Step = a.Step, After = a.After };

    /// <summary>Most of «الف یا ب یا …» the directory is asked about: as many as a question offers.</summary>
    private const int MostOfOneOf = 8;

    /// <summary>
    /// «الف یا ب یا …» as the directory is asked about them: each once (by what it looks up of them) and <see cref="MostOfOneOf"/> at most,
    /// the rest left out, saying so. Each costs lookups in the directory, and the plan's cap of steps does not bound how many one sentence
    /// names: four hundred of them took a minute in an organisation of thirty thousand.
    /// </summary>
    private List<PlanActor> Alternatives(PlanActor actor, StepInfo s)
    {
        var all = actor.Or!.Prepend(Alone(actor))
            .DistinctBy(a => ((a.Kind ?? "").Trim().ToLowerInvariant(), ComposerText.Norm(string.IsNullOrWhiteSpace(a.Name) ? a.Text : a.Name), ComposerText.Norm(a.Unit), a.Levels, a.Pick, a.Step))
            .ToList();
        if (all.Count <= MostOfOneOf) return all;
        Warning($"شرح برای «{s.Name}» {CompileText.Digits(all.Count)} نفر را نام برده است؛ {CompileText.Digits(MostOfOneOf)} نفرِ نخست گذاشته شد و بقیه کنار ماند.", s.Id);
        return all[..MostOfOneOf];
    }

    /// <summary>Whoever a rule names, as an answer to «who does it».</summary>
    private QuestionOption? OptionOf(ActorResolution of)
    {
        string? Text(string key) => of.Rule?[key] is JsonValue v && v.TryGetValue<string>(out var x) && x.Length > 0 ? x : null;
        var value = Rule(of.Rule) switch
        {
            "initiatorRole" or "roleInUnit" => "role:" + Text("roleId"),
            "initiator" => "initiator",
            "initiatorManager" => "initiatorManager",
            "previousAssigneeManager" => "previousManager",
            "managerChain" => "managerChain:" + of.Rule!["levels"],
            "unitManager" => (Text("unitId") ?? Text("unitKind")) is { } unit ? "unitManager:" + unit : "unitManager",
            "sameAs" => _all.FirstOrDefault(x => x.NodeId == Text("nodeId")) is { } step ? "step:" + step.Id : null,
            _ when of.Rule?["principals"] is JsonArray { Count: 1 } one && one[0] is JsonObject p && p["type"]?.GetValue<string>() is { } type => (type == "org_unit" ? "unit" : type) + ":" + p["id"],
            _ => null,
        };
        return value is null ? null : new QuestionOption(value, of.Display ?? value);
    }

    /// <summary>The plan has no words for who does it (the description names nobody).</summary>
    private static bool Nameless(PlanActor a) =>
        string.IsNullOrWhiteSpace(a.Text) && string.IsNullOrWhiteSpace(a.Name) && string.IsNullOrWhiteSpace(a.Unit) && string.IsNullOrWhiteSpace(a.Step)
        && ((a.Kind ?? "").Trim() is var k && !new[] { ActorKinds.Initiator, ActorKinds.InitiatorManager, ActorKinds.PreviousManager, ActorKinds.ManagerChain, ActorKinds.UnitManager }.Contains(k, StringComparer.OrdinalIgnoreCase));

    /// <summary>Most people of earlier steps offered for a step nobody was named for.</summary>
    private const int MaxEarlier = 4;

    /// <summary>«قرارداد امضا می‌شود»: nobody was named. Whoever did a step before it, whoever started or their manager may be picked,
    /// or somebody named in the person's own words.</summary>
    private void AskWho(StepInfo s)
    {
        s.ActorDisplay = "";
        s.ActorReported = true;
        var earlier = s.Before.Where(b => b is { Person: true, ActorResolved: true } && Unconditional(b) && Rule(b.Assignment) is not ("sameAs" or "initiator" or "initiatorManager"))
            .DistinctBy(b => b.ActorDisplay).TakeLast(MaxEarlier).Reverse()
            .Select(b => new QuestionOption("step:" + b.Id, b.ActorDisplay ?? b.Name, $"انجام‌دهندهٔ «{b.Name}»"));
        Ask(new ComposerQuestion
        {
            Id = "actor:" + s.Id, Kind = "actor", About = s.Id, AllowText = true, Required = true,
            Text = $"چه کسی «{s.Name}» را انجام می‌دهد؟ شرح کسی را برای آن نام نبرده است.",
            Options = [.. earlier, new QuestionOption("initiator", InitiatorText), new QuestionOption("initiatorManager", "مدیر مستقیم آغازکننده")],
        });
    }

    /// <summary>
    /// «مدیر واحد مبدأ»، «کارشناس حقوقی واحد مقصد»: the unit is one the case names in a field («واحد مبدأ», entered before this step), not one of
    /// the organisation by that name: the engine reads it from the case. Null when the words name no such field.
    /// </summary>
    /// <param name="question">What the person may have answered about instead: the step, or its escalation.</param>
    private async Task<(JsonObject Rule, string Display)?> InUnitOfField(StepInfo s, PlanActor actor, string? question = null)
    {
        if (_answers.ContainsKey("actor:" + (question ?? s.Id))) return null;
        var kind = (actor.Kind ?? "").Trim();
        var manager = string.Equals(kind, ActorKinds.UnitManager, StringComparison.OrdinalIgnoreCase);
        if (!manager && !string.Equals(kind, ActorKinds.Role, StringComparison.OrdinalIgnoreCase)) return null;
        var words = Concerned(!string.IsNullOrWhiteSpace(actor.Unit) ? actor.Unit : manager ? actor.Name ?? actor.Of : actor.Of);
        // («واحد» alone names no field, unless the plan says that it does)
        if (words.Length == 0 || actor.Of is null && !words.Contains(' ')) return null;
        var fields = _forms.SelectMany(f => f.Fields).Where(f => f.Type == "orgUnit" && !f.Sensitive
            && (f.EnteredBy is null || s.Before.Contains(f.EnteredBy)) && (Concerned(f.Label) == words || f.Aliases.Any(a => Concerned(a) == words))).ToList();
        if (fields is not [var field]) return null;
        if (manager)
            return (new JsonObject { ["rule"] = "unitManager", ["unitFrom"] = "variable", ["unitVariable"] = field.Key }, $"مدیر «{field.Label}» (واحدی که در فرم انتخاب شده)");
        // the role alone, then in that unit
        var role = await directory.Resolve(who, new PlanActor { Text = actor.Name ?? actor.Text, Kind = ActorKinds.Role, Name = actor.Name ?? actor.Text },
            new ResolveContext { StepId = s.Id, Earlier = [.. s.Before.Select(b => b.Ref())], Catalog = catalog }, ct);
        var id = role.Rule?["roleId"] ?? (role.Rule?["principals"] is JsonArray { Count: 1 } one && one[0] is JsonObject p && p["type"]?.GetValue<string>() == "role" ? p["id"] : null);
        if (id is null) return null;
        var name = role.Rule?["roleName"]?.GetValue<string>() ?? (role.Rule?["principals"]?[0]?["name"]?.GetValue<string>()) ?? PersianText.Clean(actor.Name);
        return (new JsonObject { ["rule"] = "roleInUnit", ["unitFrom"] = "variable", ["unitVariable"] = field.Key, ["roleId"] = id.DeepClone(), ["roleName"] = name },
            $"سمت {name} در «{field.Label}» (واحدی که در فرم انتخاب شده)");
    }

    /// <summary>«واحد مربوط»، «واحد مذکور»، «واحد منتخب»: the unit the case is about, said one way.</summary>
    private static string Concerned(string? words)
    {
        var said = ComposerText.Norm(words);
        foreach (var end in new[] { " مربوط", " ذیربط", " ذی ربط", " مذکور", " منتخب", " انتخابی", " انتخاب شده", " مورد نظر", " موردنظر" })
            if (said.EndsWith(end, StringComparison.Ordinal)) return said[..^end.Length] + " مربوطه";
        return said;
    }

    /// <summary>«کارمند» who is chosen in the case (a person field «کارمند», entered before this step), «واحد مربوطه» (a field of a unit): the engine reads them from
    /// the case, a unit as its people. Null when no such field has that name.</summary>
    private (JsonObject Rule, string Display)? OfField(StepInfo s, PlanActor actor, string? question = null)
    {
        if (_answers.ContainsKey("actor:" + (question ?? s.Id)) || !string.IsNullOrWhiteSpace(actor.Unit)) return null;
        if (string.Equals((actor.Kind ?? "").Trim(), ActorKinds.Unit, StringComparison.OrdinalIgnoreCase))
        {
            var unit = Concerned(actor.Name ?? actor.Text);
            return unit.Contains(' ') && _forms.SelectMany(f => f.Fields).Where(f => f.Type == "orgUnit" && !f.Sensitive && (f.EnteredBy is null || s.Before.Contains(f.EnteredBy))
                    && (Concerned(f.Label) == unit || f.Aliases.Any(a => Concerned(a) == unit))).ToList() is [var chosen]
                ? (new JsonObject { ["rule"] = "variable", ["variable"] = chosen.Key }, $"کارکنان واحدی که در «{chosen.Label}» انتخاب شده") : null;
        }
        if (!string.Equals((actor.Kind ?? "").Trim(), ActorKinds.Role, StringComparison.OrdinalIgnoreCase)) return null;
        var name = Person(actor.Name ?? actor.Text);
        return name.Length > 0 && _forms.SelectMany(f => f.Fields).Where(f => f.Type == "user" && !f.Sensitive && (f.EnteredBy is null || s.Before.Contains(f.EnteredBy))
                && (Person(f.Label) == name || f.Aliases.Any(a => Person(a) == name))).ToList() is [var field]
            ? (new JsonObject { ["rule"] = "variable", ["variable"] = field.Key }, $"شخصی که در «{field.Label}» انتخاب شده") : null;

        // («نام جانشین» picks «جانشین»)
        static string Person(string? words) => ComposerText.Norm(words) is var w && new[] { "نام و نام خانوادگی ", "نام خانوادگی ", "نام " }.FirstOrDefault(x => w.StartsWith(x, StringComparison.Ordinal)) is { } called ? w[called.Length..] : w;
    }

    /// <summary>
    /// «مدیر مستقیم کارمند» of a case somebody else starts for them: the manager of whoever the case's field chooses (<see cref="PlanActor.Of"/>), never
    /// that person themselves nor whoever started. Null when whoever started is meant — or, told, when no field before the step chooses them.
    /// </summary>
    private (JsonObject Rule, string Display)? ManagerOfField(StepInfo s, PlanActor actor, string? question = null)
    {
        if (_answers.ContainsKey("actor:" + (question ?? s.Id)) || actor.Of is not { Length: > 0 } of || !string.Equals((actor.Kind ?? "").Trim(), ActorKinds.InitiatorManager, StringComparison.OrdinalIgnoreCase)) return null;
        var name = ComposerText.Norm(of);
        if (_forms.SelectMany(f => f.Fields).Where(f => f.Type == "user" && !f.Sensitive && (f.EnteredBy is null || s.Before.Contains(f.EnteredBy))
                && (ComposerText.Norm(f.Label) == name || f.Aliases.Any(a => ComposerText.Norm(a) == name))).ToList() is [var field])
            return (new JsonObject { ["rule"] = "personManager", ["variable"] = field.Key, ["skipSubject"] = true, ["subjectVariable"] = field.Key }, $"مدیر مستقیم شخصی که در «{field.Label}» انتخاب شده");
        Warning($"«{s.Name}» با مدیر مستقیم «{PersianText.Clean(of)}» است، ولی هیچ فرمی پیش از آن این شخص را انتخاب نمی‌کند؛ مدیر مستقیم آغازکننده گذاشته شد.", s.Id);
        return null;
    }

    /// <summary>A sameAs rule must name a person step done before this one on every path: the engine takes whoever did it.</summary>
    private void CheckSameAs(StepInfo s)
    {
        var nodeId = s.Assignment?["nodeId"] is JsonValue v && v.TryGetValue<string>(out var n) ? n : null;
        var target = s.Before.FirstOrDefault(b => b.Person && b.NodeId == nodeId);
        if (target is null)
        {
            var named = _all.FirstOrDefault(x => x.NodeId == nodeId);
            Error("same_as_later", named is null
                ? $"«{s.Name}» به انجام‌دهندهٔ مرحله‌ای سپرده شده که در روال نیست."
                : $"«{s.Name}» به انجام‌دهندهٔ «{named.Name}» سپرده شده که پیش از آن (در همهٔ مسیرها) انجام نمی‌شود.", s.Id);
            s.Assignment = null;
            s.ActorResolved = false;
            s.ActorReported = true;
            return;
        }
        if (!Unconditional(target))
            Warning($"«{s.Name}» به انجام‌دهندهٔ «{target.Name}» سپرده شده که گاهی انجام نمی‌شود؛ آن‌گاه پرونده در این مرحله می‌ماند.", s.Id);
    }

    /// <summary>The step happens whenever the path reaches it: no condition of its own nor of a block it sits in.</summary>
    private bool Unconditional(StepInfo s) => s.Plan.OnlyIf is null && ByItself(s) != "continue" && Deemed(s) is null && s.Ancestors().All(a => a.Plan.OnlyIf is null);

    private static string? Rule(JsonObject? assignment) =>
        assignment?["rule"] is JsonValue v && v.TryGetValue<string>(out var r) ? r : null;

    /// <summary>The question that was asked about each name, by the words for whom: «واحد آموزش» of three steps is asked once, and the answer is for all three.</summary>
    private readonly Dictionary<string, string> _askedFor = new(StringComparer.Ordinal);

    /// <summary>What was said of whom, where it means the same in every step; null for whoever depends on the step («انجام‌دهندهٔ همان مرحله»، «مدیر او»).</summary>
    private static string? SaidOf(PlanActor a) => (a.Kind ?? "").Trim() is var kind && new[] { ActorKinds.Role, ActorKinds.Unit, ActorKinds.UnitManager, ActorKinds.Group, ActorKinds.Person, ActorKinds.Skill, "" }.Contains(kind, StringComparer.OrdinalIgnoreCase)
        && a.Of is null && a.Step is null && ComposerText.Norm(a.Name ?? a.Text) is { Length: > 0 } name ? $"{kind.ToLowerInvariant()}|{name}|{ComposerText.Norm(a.Unit)}|{a.Levels}|{ComposerText.Norm(a.After)}" : null;

    /// <summary>Asks the directory, and keeps its question and issues (about this step unless they say otherwise).</summary>
    private async Task<ActorResolution> Resolve(PlanActor actor, string questionStep, StepInfo s)
    {
        var own = "actor:" + questionStep;
        var said = SaidOf(actor);
        // (what the person answered about one of them is told of the next)
        if (said is not null && _answers.ContainsKey(own)) _askedFor.TryAdd(said, own);
        var asked = said is null || _answers.ContainsKey(own) ? null : _askedFor.GetValueOrDefault(said);
        var resolution = await directory.Resolve(who, actor, new ResolveContext
        {
            StepId = questionStep,
            Answer = _answers.TryGetValue(asked ?? own, out var a) && a.Length > 0 ? a : null,
            Earlier = [.. s.Before.Select(b => b.Ref())],
            Catalog = catalog,
        }, ct);
        if (resolution.Question is { } q && asked is null)
        {
            q.About ??= s.Id;
            Ask(q);
            if (said is not null) _askedFor.TryAdd(said, q.Id);
        }
        Tell(resolution.Issues, s);
        return resolution;
    }

    /// <summary>
    /// «مدیر بخش درخواست را بررسی می‌کند» where whoever asks is that head: the work is the head's above them (the engine's <c>skipSubject</c>), as the four-eyes rule makes it of an
    /// approval. Not where they are to hear of its being late: the engine tells those a step is about nothing of it.
    /// </summary>
    private void NotTheirOwn()
    {
        foreach (var s in _all.Where(x => x.Person && x.Kind != StepKinds.Approval && Rule(x.Assignment) == "unitManager" && x.Assignment!["unitFrom"]?.GetValue<string>() == "initiator"))
        {
            var told = (s.Escalations ?? []).Select(e => e?["to"]).OfType<JsonObject>().ToList();
            if (told.Any(to => Rule(to) == "initiator")) continue;
            // (a reminder to whoever has the step finds them by the same rule)
            foreach (var same in told.Where(to => JsonNode.DeepEquals(to, s.Assignment)).ToList()) same["skipSubject"] = true;
            s.Assignment!["skipSubject"] = true;
        }
    }

    // ------------------------------------------------------------------------------------------ notifications
    /// <summary>
    /// Whom a notification reaches, in what the engine's notification connector can say: principals, «initiator»,
    /// «participants», or an expression returning people. An assignment rule it cannot say (the initiator's manager, a
    /// skill …) becomes the closest it can — whoever did an earlier step with that same rule, else everyone who took part
    /// in the case — with a warning.
    /// </summary>
    private async Task ResolveRecipients(StepInfo s)
    {
        var notice = s.Plan.Notice;
        var channel = (notice?.Channel ?? "").Trim().ToLowerInvariant();
        if (channel is "email" or "sms")
            Warning($"«{s.Name}» در سامانه فرستاده می‌شود؛ رسیدنش با {(channel == "sms" ? "پیامک" : "ایمیل")} به تنظیمات اعلان هر گیرنده بستگی دارد.", s.Id);
        if (IsSystemActor(notice?.To))
        {
            s.NotifyTo = new JsonArray("initiator");
            s.ActorDisplay = InitiatorText;
            s.ActorResolved = true;
            Warning($"گیرندهٔ «{s.Name}» گفته نشده بود؛ به {InitiatorText} فرستاده می‌شود.", s.Id);
            return;
        }
        var actor = notice!.To!;
        if (string.Equals((actor.Kind ?? "").Trim(), ActorKinds.Initiator, StringComparison.OrdinalIgnoreCase))
        {
            s.NotifyTo = new JsonArray("initiator");
            s.ActorDisplay = InitiatorText;
            s.ActorResolved = true;
            return;
        }
        // «به رئیس شعبه یا معاون شعبه خبر داده شود»: to each of them
        if (actor.Or is { Count: > 0 })
        {
            var reached = new JsonArray();
            var people = new List<string>();
            var names = new List<string>();
            var asked = false;
            foreach (var one in Alternatives(actor, s))
            {
                // (an answer is about the one nobody was found for: the others stay)
                var r = await Each(one, s.Id, s, asked);
                if (r.Rule is not { } its) { asked = true; continue; }
                s.ActorDisplay = r.Display is { Length: > 0 } called ? called : PersianText.Clean(one.Text);
                var to = Recipients(its, s);
                if (to is JsonArray some) { foreach (var x in some) if (!reached.Any(y => JsonNode.DeepEquals(x, y))) reached.Add(x?.DeepClone()); }
                else people.Add(to.GetValue<string>());
                names.Add(s.ActorDisplay);
            }
            // (people only the case knows go in one expression; beside names of the organisation the engine takes no such one)
            if (reached.Count == 0 && people.Count > 0) s.NotifyTo = people.Count == 1 ? people[0] : "[" + string.Join(", ", people.Select(p => "(" + p + ")")) + "]";
            else if (reached.Count > 0)
            {
                s.NotifyTo = reached;
                if (people.Count > 0) Warning($"«{s.Name}» در یک پیام به همهٔ این‌ها نمی‌رسد ({string.Join("، ", names)})؛ برای کسی که پیش‌تر کاری در پرونده کرده است مرحلهٔ اطلاع‌رسانی جدا بگذارید.", s.Id);
            }
            if (names.Count > 0) { s.ActorDisplay = string.Join(" و ", names); s.ActorResolved = !asked; s.ActorReported = asked; return; }
        }
        if ((OfField(s, actor) ?? ManagerOfField(s, actor)) is { } chosen)
        {
            (s.NotifyTo, s.ActorDisplay, s.ActorResolved) = (Recipients(chosen.Rule, s), chosen.Display, true);
            return;
        }
        var resolution = await Resolve(actor, s.Id, s);
        s.ActorDisplay = resolution.Display is { Length: > 0 } d ? d : PersianText.Clean(actor.Text);
        if (resolution.Rule is not { } rule)
        {
            s.NotifyTo = new JsonArray("initiator");
            s.ActorResolved = false;
            s.ActorReported = true;
            if (resolution.Question is not { Required: true } && !resolution.Issues.Any(i => i.Code == "no_actor" && i.Severity == ComposerIssue.Error))
                Error("no_actor", $"گیرندهٔ «{s.Name}» («{PersianText.Clean(actor.Text)}») در سامانه پیدا نشد.", s.Id);
            return;
        }
        s.ActorResolved = true;
        s.NotifyTo = Recipients(rule, s);
    }

    /// <summary>One of several who are told: by its own words; when nobody is found for them, by the person's answer, else it is asked about
    /// (once for all of them: one question, one answer).</summary>
    private async Task<ActorResolution> Each(PlanActor one, string questionStep, StepInfo s, bool asked)
    {
        var r = await Find(one, questionStep, s);
        if (!r.Resolved && !asked) return await Resolve(one, questionStep, s);
        Tell(r.Issues, s);
        if (!r.Resolved) Warning($"«{PersianText.Clean(one.Text)}» برای «{s.Name}» پیدا نشد و خبری به او نمی‌رسد.", s.Id);
        return r;
    }

    private JsonNode Recipients(JsonObject rule, StepInfo s)
    {
        var principals = rule["principals"] as JsonArray;
        string? Text(string key) => rule[key] is JsonValue v && v.TryGetValue<string>(out var x) && !string.IsNullOrWhiteSpace(x) ? x : null;
        switch (Rule(rule))
        {
            case "user":
            case "candidates":
                if (rule["includeSubUnits"] is JsonValue sub && sub.TryGetValue<bool>(out var withSub) && withSub)
                    Warning($"«{s.Name}» فقط به افراد خود واحدها می‌رسد، نه زیرواحدهای آن‌ها.", s.Id);
                return principals?.DeepClone() ?? new JsonArray("initiator");
            case "roundRobin":
            case "leastLoaded":
                Warning($"«{s.Name}» به همهٔ این افراد می‌رسد، نه فقط یکی از آن‌ها.", s.Id);
                return principals?.DeepClone() ?? new JsonArray("initiator");
            case "initiator":
                return new JsonArray("initiator");
            case "roleInUnit" when Text("unitFrom") == "fixed" && Text("roleId") is { } role && Text("unitId") is { } unit:
                return new JsonArray(new JsonObject { ["type"] = "role", ["id"] = role, ["unitId"] = unit });
            case "roleInUnit" or "initiatorRole" when Text("roleId") is { } role:
                Warning($"«{s.Name}» به همهٔ دارندگان این سمت می‌رسد، نه فقط دارندهٔ آن در واحد پرونده.", s.Id);
                return new JsonArray(new JsonObject { ["type"] = "role", ["id"] = role });
            case "sameAs" when Text("nodeId") is { } nodeId:
                if (s.Before.FirstOrDefault(b => b.Person && b.NodeId == nodeId) is null)
                {
                    Error("same_as_later", $"«{s.Name}» به انجام‌دهندهٔ مرحله‌ای فرستاده می‌شود که پیش از آن انجام نمی‌شود.", s.Id);
                    return new JsonArray("initiator");
                }
                return Performer(nodeId);
            case "expression" when Text("expression") is { } expression:
                return JsonValue.Create(expression);
            // (a unit chosen in the case is no person a notice could be sent to)
            case "variable" when Text("variable") is { } variable && !_forms.SelectMany(f => f.Fields).Any(f => f.Key == variable && f.Type == "orgUnit"):
                return JsonValue.Create(variable);
        }
        // the closest the connector can say: whoever did an earlier step that had this same rule
        var same = s.Before.LastOrDefault(b => b.Person && b.Assignment is not null && JsonNode.DeepEquals(b.Assignment, rule));
        if (same is not null)
        {
            Warning($"«{s.Name}» به انجام‌دهندهٔ «{same.Name}» فرستاده می‌شود (همان کسی که گفته‌اید).", s.Id);
            return Performer(same.NodeId);
        }
        Warning($"اعلان نمی‌تواند خودش «{s.ActorDisplay}» را پیدا کند؛ «{s.Name}» به همهٔ کسانی که تا این‌جا در پرونده کاری کرده‌اند می‌رسد.", s.Id);
        return new JsonArray("participants");
    }

    /// <summary>An expression naming who did a step (for whom, when they acted for someone): the engine's sameAs.</summary>
    private static JsonNode Performer(string nodeId) =>
        JsonValue.Create($"(typeof tasks !== \"undefined\" && tasks.{nodeId}) ? (tasks.{nodeId}.onBehalfOf || tasks.{nodeId}.by) : null");

    // ------------------------------------------------------------------------------------------ escalation
    /// <summary>
    /// Escalations of person steps in the engine's shapes: «remind» reminds the performer (a reminder at the deadline plus
    /// the delay), «reassign»/«notify» are an escalation level past the deadline (to the person the plan names, else the
    /// performer's manager). Without a deadline a delay counts from the task's start, with a warning. The case's deadline
    /// is read here too (an error when it is no duration).
    /// </summary>
    private async Task ResolveEscalations()
    {
        foreach (var s in _all.Where(x => x.Person && x.Plan.Escalation is not null && ByItself(x) is null))
        {
            ct.ThrowIfCancellationRequested();
            var e = s.Plan.Escalation!;
            var action = (e.Action ?? "").Trim().ToLowerInvariant();
            if (action is not ("remind" or "reassign" or "notify"))
            {
                Warning($"کنش «{e.Action}» برای پیگیری «{s.Name}» شناخته نیست؛ یادآوری گذاشته شد.", s.Id);
                action = "remind";
            }
            var after = After(e, s, $"زمان پیگیری «{s.Name}»");
            if (after is null && !string.IsNullOrWhiteSpace(e.After) && PlanMoment.Of(e.After) is null) continue; // bad_duration already said
            var timed = s.Due is not null || s.DueBy is not null;
            // («اگر در مهلت انجام نشد»، «اگر ۲ روز از مهلت گذشت»، and without a deadline «اگر تا ۲ روز انجام نشد»)
            var when = !timed ? $"اگر تا {(after is { } since ? CompileText.Duration(since, true) : "")} انجام نشد" : after is { } gone ? $"اگر {CompileText.Duration(gone, true)} از مهلت گذشت" : "اگر در مهلت انجام نشد";
            if (action == "remind")
            {
                if (!timed && after is null)
                {
                    Warning($"یادآوری «{s.Name}» نه مهلت دارد نه زمان؛ گذاشته نشد.", s.Id);
                    continue;
                }
                s.Late.Add($"{when}، به انجام‌دهنده یادآوری می‌شود");
                // (a reminder counts from the task's beginning: at a day of the case it is a notice to whoever has it)
                if (s.DueBy is not null)
                {
                    var own = new JsonObject { ["on"] = after is null ? "deadline" : "pastDeadline", ["action"] = "notify", ["label"] = after is { } late ? $"یادآوری {CompileText.Duration(late, true)} پس از مهلت" : "یادآوری در پایان مهلت" };
                    if (after is { } more) own["after"] = more.ToString();
                    if (s.Assignment is { } its) own["to"] = its.DeepClone();
                    s.Escalations = [own];
                    continue;
                }
                if (s.Due is null) Warning($"«{s.Name}» مهلت ندارد؛ یادآوری پس از {CompileText.Duration(after!.Value, true)} از ساختن کار فرستاده می‌شود.", s.Id);
                var at = s.Due is { } due ? after is { } a ? Sum(due, a) : due : after!.Value;
                s.Reminders = [new JsonObject { ["after"] = at.ToString(), ["businessTime"] = true }];
                continue;
            }
            var level = new JsonObject();
            var verb = action == "reassign" ? "واگذاری" : "اعلان";
            if (timed)
            {
                if (after is { } a)
                {
                    level["on"] = "pastDeadline";
                    level["after"] = a.ToString();
                    level["label"] = $"{verb} {CompileText.Duration(a, true)} پس از مهلت";
                }
                else
                {
                    level["on"] = "deadline";
                    level["label"] = $"{verb} در پایان مهلت";
                }
            }
            else if (after is { } a)
            {
                level["on"] = "start";
                level["after"] = a.ToString();
                level["label"] = $"{verb} پس از {CompileText.Duration(a, true)}";
                Warning($"«{s.Name}» مهلت ندارد؛ {verb} پس از {CompileText.Duration(a, true)} از ساختن کار انجام می‌شود.", s.Id);
            }
            else
            {
                Warning($"پیگیری «{s.Name}» نه مهلت دارد نه زمان؛ گذاشته نشد.", s.Id);
                continue;
            }
            level["action"] = action;
            s.Late.Add($"{when}، به {(IsSystemActor(e.To) ? TheirManager(s) : $"«{PlanParser.Said(e.To)}»")} {(action == "reassign" ? "سپرده" : "خبر داده")} می‌شود");
            // «به مدیر مالی و معاون شعبه خبر داده شود»: a level for each of them; handed over, whoever of them takes it
            s.Escalations = [];
            foreach (var to in IsSystemActor(e.To) ? [null] : await Reached(e.To!, s.Id + ".escalation", s, over: action == "reassign"))
            {
                var one = level.DeepClone().AsObject();
                if (to is not null) one["to"] = to.DeepClone();
                else one["queueManager"] = true;
                s.Escalations.Add(one);
            }
        }
    }

    /// <summary>How long past the deadline (without one, since the step began) something comes of it; a day of the case it is said to be instead is told, and it is as the deadline passes.</summary>
    private IsoDuration? After(PlanEscalation e, StepInfo s, string what)
    {
        if (string.IsNullOrWhiteSpace(e.After)) return null;
        if (PlanMoment.Of(e.After) is not { } day) return Duration(e.After, what, s.Id);
        Warning($"«{s.Name}» مهلت خودش را دارد و پیگیری‌اش به «{day.Label}» بسته شده؛ پیگیری در پایان مهلت انجام می‌شود.", s.Id);
        return null;
    }

    /// <summary>The process's config: the case deadline.</summary>
    private JsonObject? ProcessConfig()
    {
        if (string.IsNullOrWhiteSpace(plan.CaseDue)) return null;
        // «کل پرونده باید تا تاریخ تحویل تمام شود»: a day the start form holds
        if (PlanMoment.Of(plan.CaseDue) is { } day)
            return Moment(day, null, "مهلت پرونده", wait: false) is { } by ? new JsonObject { ["due"] = new JsonObject { ["expression"] = by.Expr, ["businessTime"] = true } } : null;
        var due = Duration(plan.CaseDue, "مهلت پرونده", null);
        return due is null ? null : new JsonObject { ["due"] = new JsonObject { ["duration"] = due.Value.ToString(), ["businessTime"] = true } };
    }
}
