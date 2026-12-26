using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Auth;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Storage;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Store;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using Raval.Tests.Composer.Knowledge;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// A process the composer made from a description, published, and cases of it played in the engine itself (docs/spec/COMPOSER.md §8): each step is
/// done by whoever the engine gave it to, who fills what their own task page asks of them. What is wrong with a made process shows where people would
/// meet it — a step that reaches the wrong person or nobody, a field nobody can fill, a condition the engine cannot read or reads another way than the
/// plan (<see cref="PlanRun"/>), a case that never ends.
/// </summary>
internal sealed class MadeProcess
{
    private readonly BankTestApp _app;
    public ProcessRow Row { get; }
    public Composition Made { get; }
    public ComposerPlan Plan { get; }

    private MadeProcess(BankTestApp app, ProcessRow row, Composition made, ComposerPlan plan) => (_app, Row, Made, Plan) = (app, row, made, plan);

    /// <summary>Composed by the rules alone, committed and published.</summary>
    /// <param name="reply">What the person answers a question it asks; null leaves it.</param>
    public static async Task<MadeProcess> Of(BankTestApp app, string description, Func<ComposerQuestion, string?>? reply = null)
    {
        app.Reset();
        app.Ai.Available = false;
        var (_, who) = await app.BankDesigner();
        var id = await app.WithScope(sp => sp.GetRequiredService<ComposerService>().Start(who, new ComposeRequest(app.Bank.Workspace, description, null), default));
        await app.Drive(id, 60);
        var made = await Preview(app, id);
        var asked = made.Questions.Where(q => !q.Answered && q.Required).ToList();
        if (asked.Count > 0)
        {
            var answers = asked.Select(q => new ComposeAnswer(q.Id, reply?.Invoke(q) ?? throw new InvalidOperationException($"asked {q.Id}: {q.Text}"))).ToList();
            await app.WithScope(async sp => { await sp.GetRequiredService<ComposerService>().Answers(who, id, new ComposeAnswersRequest(answers, null), default); return 0; });
            await app.Drive(id, 60);
            made = await Preview(app, id);
        }
        var (status, _) = await app.Row(id);
        Assert.True(status == "ready" && !made.HasErrors, $"{status}: {string.Join("; ", made.Questions.Where(q => !q.Answered).Select(q => q.Text).Concat(made.Issues.Where(i => i.Severity == ComposerIssue.Error).Select(i => i.Message)))}");
        var plan = JsonSerializer.Deserialize<ComposerState>((await app.Db.Scalar<string>("select state::text from bpm.compositions where id = @id", new { id }))!, ComposerJson.Options)!.Plan!;
        var admin = await app.AdminCtx();
        var row = await app.WithScope(async sp =>
        {
            var commit = await sp.GetRequiredService<ComposerCommit>().Commit(who, id, new CommitRequest(null, null, null), default);
            var defs = sp.GetRequiredService<ProcessDefinitions>();
            await defs.Publish(admin, commit.ProcessId, new PublishInput(null, "test"), default);
            return await defs.Get(commit.ProcessId, default);
        });
        return new MadeProcess(app, row, made, plan);
    }

    private static async Task<Composition> Preview(BankTestApp app, Guid id) =>
        JsonSerializer.Deserialize<Composition>((await app.Db.Scalar<string?>("select preview::text from bpm.compositions where id = @id", new { id }))!, ComposerJson.Options)!;

    // ================================================================== what is entered

    /// <summary>What a field is told: whether anything is, and its value (null: left empty).</summary>
    public delegate (bool Said, JsonNode? Value) Entry(FieldDef field);

    /// <summary>Values by the labels of their fields.</summary>
    public static Entry Labels(params (string Label, JsonNode? Value)[] of) =>
        f => of.FirstOrDefault(x => ComposerText.Norm(x.Label) == ComposerText.Norm(f.Label)) is { Label: not null } x ? (true, x.Value?.DeepClone()) : (false, null);

    /// <summary>A page as the person sends it back: what it showed them, and every field they may fill, filled — as told, else with something it takes.</summary>
    private async Task<JsonObject> Filled(JsonObject? schema, JsonObject? states, JsonObject? shown, Guid by, Entry? told)
    {
        var data = shown is null ? [] : (JsonObject)shown.DeepClone();
        if (schema is null) return data;
        foreach (var f in ParsedSchema.Parse(schema).Fields)
        {
            if (states?[f.Key]?.GetValue<string>() is "hidden" or "readonly" || f.Type == "hidden" || FieldTypes.Computed.Contains(f.Type) || f.FilledBy is not null) continue;
            if (told?.Invoke(f) is { Said: true } said) data[f.Key] = said.Value;
            else if (FormValidator.Empty(data[f.Key]) && await Some(f, by) is { } some) data[f.Key] = some;
        }
        return data;
    }

    private async Task<JsonNode?> Some(FieldDef f, Guid by)
    {
        switch (f.Type)
        {
            case "number" or "rating" or "slider" or "percent" or "currency":
                var n = f.Type switch { "currency" => 1_000_000d, "percent" => 10, _ => 5 };
                return Math.Min(Math.Max(n, f.Validation?.Min ?? n), f.Validation?.Max ?? n);
            case "date": return "2026-12-30";
            case "datetime": return "2026-12-30T10:00";
            case "time": return "10:00";
            case "checkbox" or "switch": return true;
            case "select" or "radio": return f.OptionsSource is { } list ? (await Listed(list))?["value"]?.DeepClone() : f.Options?.FirstOrDefault()?.Value;
            case "multiselect" or "checkboxes": return new JsonArray(f.OptionsSource is { } lists ? (await Listed(lists))?["value"]?.DeepClone() : f.Options?.FirstOrDefault()?.Value);
            case "user": return Principal("user", _app.Bank.People["رضا محمدی"], "رضا محمدی");
            case "users": return new JsonArray(Principal("user", _app.Bank.People["رضا محمدی"], "رضا محمدی"));
            case "group": return Principal("group", _app.Bank.Groups["کارپردازان"], "کارپردازان");
            case "orgUnit": return Principal("org_unit", _app.Bank.Units["اداره مالی"], "اداره مالی");
            case "nationalCode": return Valid("049937089", 10, IranValidators.NationalCode);
            case "legalId": return Valid("1010057136", 10, IranValidators.LegalNationalId);
            case "card": return Valid("603799111111111", 10, IranValidators.CardNumber);
            case "sheba": return Enumerable.Range(2, 97).Select(c => $"IR{c:00}0170000000123456789012").First(IranValidators.Sheba);
            case "postalCode": return "1969833111";
            case "mobile": return "09121234567";
            case "phone": return "02188887777";
            case "email": return "someone@bank.test";
            case "file" or "image" or "signature": return await Paper(by);
            case "files": return new JsonArray(await Paper(by));
            case "lookup": return f.OptionsSource is { } from && await Listed(from) is { } record ? f.Multiple ? new JsonArray(record) : record : null;
            case "grid":
                var row = new JsonObject();
                foreach (var c in f.Components ?? []) if (!FieldTypes.Computed.Contains(c.Type)) row[c.Key] = await Some(c, by);
                return new JsonArray(row);
            default: return "متن نمونه";
        }
    }

    private static string Valid(string digits, int of, Func<string?, bool> check) => Enumerable.Range(0, of).Select(d => digits + d).First(check);

    public static JsonObject Principal(string type, Guid id, string name) => new() { ["type"] = type, ["id"] = id.ToString(), ["name"] = name };

    private async Task<JsonNode> Paper(Guid by)
    {
        // (a picture is a file too: what an image, a signature and a document all take)
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        var blob = await _app.WithScope(sp => sp.GetRequiredService<BlobStore>().Save(new MemoryStream(png), "نمونه.png", "image/png", by));
        return new JsonObject { ["id"] = blob.Id.ToString(), ["name"] = "نمونه.png", ["size"] = blob.Size, ["type"] = blob.ContentType };
    }

    /// <summary>The first record of a list, as a field pointing to it holds it.</summary>
    private async Task<JsonObject?> Listed(OptionsSourceDef list)
    {
        var record = await _app.Db.Row("""
            select r.id, r.number, r.title, r.data from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and f.deleted_at is null and r.deleted_at is null order by r.created_at, r.id limit 1
            """, new { key = list.FormKey });
        if (record is null) return null;
        string? Text(string of) => (of switch { "$number" => record["number"], "$title" => record["title"], "$id" => record["id"], _ => (record["data"] as JsonObject)?[of] })?.ToString();
        return new JsonObject { ["value"] = Text(list.ValueField), ["label"] = Text(list.LabelField), ["recordId"] = record["id"]!.ToString() };
    }

    // ================================================================== a case

    /// <summary>Starts a case as the start page does: the form it shows, filled.</summary>
    public async Task<Guid> Start(Guid starter, Entry? told = null) => await Told("the start", () => _app.WithScope(async sp =>
    {
        var version = await _app.Db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id and version = @v", new { id = Row.Id, v = Row.CurrentVersion });
        var start = (await sp.GetRequiredService<ModelCache>().Get(version)).NoneStarts(null).First();
        var forms = sp.GetRequiredService<IFormRecords>();
        var form = start.Obj("form") is { } f ? await forms.GetFormByKey(f["key"]!.GetValue<string>(), f["version"]?.GetValue<int>()) : null;
        var states = ProcessEngine.EffectiveStates(start.Obj("fieldStates"), start.Str("defaultFieldState"), form is null ? null : forms.Fields(form.Schema));
        var data = await Filled(form?.Schema, ProcessEngine.StatesJson(states), null, starter, told);
        return (await sp.GetRequiredService<ProcessEngine>().Start(BankTestApp.Ctx(starter, "starter"), Row, new StartInput(data), default)).InstanceId;
    }));

    public async Task<List<TaskRow>> Open(Guid instance) =>
        (await _app.Db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @instance and status in ('open', 'waiting') order by created_at, id", new { instance })).ToList();

    /// <summary>The plan's step a task stands for (<see cref="PlanRun.Correction"/> for a request sent back).</summary>
    public string StepOf(TaskRow task) => task.NodeId.EndsWith("_rework", StringComparison.Ordinal) ? PlanRun.Correction : Made.Steps.FirstOrDefault(s => s.NodeId == task.NodeId)?.Id ?? task.NodeId;

    /// <summary>Whom the task went to: the one it is given to, else everybody who may claim it.</summary>
    public async Task<List<Guid>> Takers(TaskRow t)
    {
        if (t.AssigneeId is { } one) return [one];
        var takers = new List<Guid>();
        foreach (var r in (t.CandidateRoles ?? []).OfType<JsonObject>())
            takers.AddRange(await _app.Db.Query<Guid>("select user_id from iam.user_roles where role_id = @role and (@unit::uuid is null or org_unit_id = @unit)",
                new { role = Guid.Parse(r["roleId"]!.GetValue<string>()), unit = r["unitId"]?.GetValue<string>() is { } u ? Guid.Parse(u) : (Guid?)null }));
        takers.AddRange(await _app.Db.Query<Guid>("""
            select u.id from iam.users u where u.id = any(@users) or u.org_unit_id = any(@units) or exists (select 1 from iam.group_members m where m.user_id = u.id and m.group_id = any(@groups))
            """, new { users = t.CandidateUsers, units = t.CandidateUnits, groups = t.CandidateGroups }));
        var active = (await _app.Db.Query<Guid>("select id from iam.users where id = any(@takers) and status = 'active' and not id = any(@not) order by id", new { takers = takers.ToArray(), not = t.ExcludedUsers })).ToList();
        Assert.True(active.Count > 0, $"nobody may take «{t.Name}»");
        return active;
    }

    /// <summary>
    /// Everybody the plan's words can mean, asked of the directory itself and not of the compiler's rule: the holders of a role (of a branch's, those
    /// of the branch of whoever started), a group's members, a unit's people or its head, the manager of whoever started or of the person chosen in the
    /// case, whoever did an earlier step. Null: not told apart here.
    /// </summary>
    private async Task<HashSet<Guid>?> Meant(PlanActor? a, Guid instance, Guid starter, IReadOnlyList<(string Step, string Name, Guid By)> done)
    {
        if (a is null) return null;
        async Task<HashSet<Guid>> Ask(string sql, object args) => [.. await _app.Db.Query<Guid>(sql, args)];
        const string manager = "select coalesce(u.manager_id, (select o.manager_id from iam.org_units o where o.id = u.org_unit_id)) from iam.users u where u.id = @id and coalesce(u.manager_id, (select o.manager_id from iam.org_units o where o.id = u.org_unit_id)) is not null";
        var name = PersianText.Normalize(a.Name ?? "");
        HashSet<Guid>? meant = a.Kind switch
        {
            ActorKinds.Person => await Ask("select id from iam.users where core.fa_normalize(display_name) like '%' || @name", new { name }),
            ActorKinds.Group => await Ask("select m.user_id from iam.group_members m join iam.groups g on g.id = m.group_id where core.fa_normalize(g.name) like '%' || @name || '%'", new { name }),
            ActorKinds.Unit => await Ask("select u.id from iam.users u join iam.org_units o on o.id = u.org_unit_id where core.fa_normalize(o.name) like '%' || @name", new { name }),
            ActorKinds.UnitManager when PersianText.Normalize(a.Unit ?? "") is { Length: > 0 } unit && a.Of is null => await Ask("select manager_id from iam.org_units where core.fa_normalize(name) like '%' || @unit and manager_id is not null", new { unit }),
            ActorKinds.Initiator => [starter],
            ActorKinds.InitiatorManager when a.Of is null => await Ask(manager, new { id = starter }),
            ActorKinds.InitiatorManager => await Ask(manager, new { id = await Chosen(instance, a.Of!) }),
            ActorKinds.SameAs => done.LastOrDefault(d => d.Step == a.Step) is { Step: not null } earlier ? [earlier.By] : null,
            ActorKinds.Role => await Ask("""
                select ur.user_id from iam.user_roles ur join iam.roles r on r.id = ur.role_id where core.fa_normalize(r.name) = @name
                  and (not r.code like 'branch\_%' or ur.org_unit_id = (select org_unit_id from iam.users where id = @starter))
                """, new { name, starter }),
            _ => null,
        };
        foreach (var other in a.Or ?? []) if (meant is not null) meant = await Meant(other, instance, starter, done) is { } also ? [.. meant, .. also] : null;
        return meant is { Count: 0 } ? null : meant;
    }

    /// <summary>The person a field of the case names.</summary>
    private async Task<Guid?> Chosen(Guid instance, string label) =>
        Made.Forms.SelectMany(f => f.Fields).FirstOrDefault(f => ComposerText.Norm(f.Label) == ComposerText.Norm(label)) is { } field
            ? await _app.Db.Scalar<Guid?>("select (variables->@key->>'id')::uuid from bpm.instances where id = @instance", new { instance, key = field.Key }) : null;

    /// <summary>Does a task as whoever it went to, on their own task page: its fields filled, its first outcome chosen (an approval approves).</summary>
    public async Task<Guid> Do(TaskRow t, bool refuse = false, Entry? told = null)
    {
        var by = (await Takers(t))[0];
        var who = BankTestApp.Ctx(by, "taker");
        await Told($"«{t.Name}»", () => _app.WithScope(async sp =>
        {
            var detail = await sp.GetRequiredService<ProcessQueries>().TaskDetail(who, t.Id, default);
            var page = (JsonObject)JsonSerializer.SerializeToNode(detail, detail.GetType(), JsonSerializerOptions.Web)!;
            Assert.True(page["actions"]!["complete"]!.GetValue<bool>(), $"whoever «{t.Name}» went to may not do it: {page["makerChecker"]}");
            var form = page["form"] as JsonObject;
            var data = await Filled(form?["schema"] as JsonObject, form?["fieldStates"] as JsonObject, form?["data"] as JsonObject, by, told);
            var outcome = t.Outcomes.OfType<JsonObject>().First(o => !t.Approval || o["key"]!.GetValue<string>() == (refuse ? "reject" : "approve"));
            var comment = outcome["requireComment"]?.GetValue<bool>() is true ? "دلیل" : null;
            return await sp.GetRequiredService<ProcessEngine>().Complete(who, t.Id, new CompleteInput(outcome["key"]!.GetValue<string>(), data, comment), default);
        }));
        return by;
    }

    /// <summary>What a form refuses, with the fields it names.</summary>
    private static async Task<T> Told<T>(string where, Func<Task<T>> work)
    {
        try { return await work(); }
        catch (ApiException e) { throw new InvalidOperationException($"{where}: {e.Message} {string.Join("; ", (e.Errors ?? new Dictionary<string, string[]>()).Select(x => $"{x.Key}: {string.Join(", ", x.Value)}"))}", e); }
    }

    public async Task<string> Status(Guid instance) => (await _app.Db.Scalar<string>("select status from bpm.instances where id = @instance", new { instance }))!;

    private async Task<List<string>> Incidents(Guid instance) =>
        (await _app.Db.Query<string>("select node_id || ': ' || error from bpm.incidents where instance_id = @instance and resolved_at is null", new { instance })).ToList();

    /// <summary>Plays the case to its end: every open task done by whoever it went to, a wait let pass. Throws where it stops short of it.</summary>
    /// <param name="refuse">Whether an approval is refused: its step and how many times it was done before.</param>
    /// <param name="before">Seen before a task is done, with what was done until then.</param>
    /// <returns>The steps in the order they were done, each with who did it.</returns>
    public async Task<List<(string Step, string Name, Guid By)>> Play(Guid instance, Func<string, int, bool>? refuse = null, Entry? told = null,
        Func<TaskRow, IReadOnlyList<(string Step, string Name, Guid By)>, Task>? before = null, int most = 60)
    {
        var done = new List<(string Step, string Name, Guid By)>();
        string So() => string.Join(" ← ", done.Select(d => d.Name));
        while (await Status(instance) == "active")
        {
            Assert.True(await Incidents(instance) is [], $"{string.Join("; ", await Incidents(instance))} after {So()}");
            Assert.True(done.Count < most, "the case does not end: " + So());
            if (await Open(instance) is [var task, ..])
            {
                var step = StepOf(task);
                if (before is not null) await before(task, done);
                done.Add((step, task.Name, await Do(task, task.Approval && refuse?.Invoke(step, done.Count(d => d.Step == step)) is true, told)));
            }
            else
            {
                var timers = (await _app.Db.Query<Guid>("select id from bpm.timers where instance_id = @instance and status = 'waiting' order by due_at, id", new { instance })).ToList();
                Assert.True(timers.Count > 0, "the case waits for nobody after " + So());
                await _app.WithScope(async sp => { await sp.GetRequiredService<ProcessEngine>().FireTimer(timers[0], default); return 0; });
            }
        }
        Assert.Empty(await Incidents(instance));
        return done;
    }

    /// <summary>Who was told, by the messages of the case's notices.</summary>
    public async Task<HashSet<Guid>> Told(DateTime since) =>
        (await _app.Db.Query<Guid>("select distinct user_id from core.notifications where kind = 'process.notification' and created_at >= @since", new { since })).ToHashSet();

    // ================================================================== against the plan

    /// <summary>What is entered for a case of the plan (<see cref="PlanRun.Cases"/>); null when the form takes no such value (no choice but those the
    /// conditions name).</summary>
    private Entry Tell(IReadOnlyDictionary<string, object> values) => f =>
    {
        if (!values.TryGetValue(ComposerText.Norm(f.Label), out var v)) return (false, null);
        var options = f.Options ?? [];
        return (true, v switch
        {
            // (a day compared with another: so many from today on)
            decimal n when f.Type == "date" => JsonValue.Create(DateOnly.FromDateTime(DateTime.UtcNow).AddDays((int)n).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)),
            decimal n => JsonValue.Create((double)n),
            bool b => JsonValue.Create(b),
            PlanRun.Other => options.FirstOrDefault(o => !PlanRun.Named(Plan, f.Label).Contains(ComposerText.Norm(o.Label)))?.Value is { } other ? JsonValue.Create(other)
                : options.Count > 0 ? null : JsonValue.Create("چیز دیگر"),
            string s when options.Count > 0 => options.FirstOrDefault(o => ComposerText.Norm(o.Label) == s)?.Value ?? options.FirstOrDefault(o => ComposerText.ContainsWords(o.Label, s))?.Value ?? throw new InvalidOperationException($"«{f.Label}» has no «{s}»"),
            string s => JsonValue.Create(s),
            _ => null,
        });
    };

    /// <summary>
    /// Plays the process every way its plan can go — a case for each different way the conditions make it, at both sides of every number, and one with
    /// each approval refused the first time — and tells where the engine did other steps than the plan does, or gave one to somebody the plan does not mean.
    /// </summary>
    /// <returns>The cases played, the steps whose people were asked of the directory, and what went wrong.</returns>
    public async Task<(int Cases, int People, List<string> Wrong)> Compare(Guid starter, Action<string>? log = null)
    {
        var wrong = new List<string>();
        // (what the system would do and nothing it knows does is somebody's work by hand)
        var byHand = Made.Steps.Where(s => s.Kind == StepKinds.Operation && s.Assignment is not null).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        List<string>? Route(IReadOnlyDictionary<string, object> values, string? refused = null) => PlanRun.Route(Plan, values, refused, byHand);
        var ways = PlanRun.Cases(Plan).GroupBy(v => string.Join(' ', Route(v)!), StringComparer.Ordinal).SelectMany(g => g.Take(3)).ToList();
        var (cases, people) = (0, 0);
        async Task Try(IReadOnlyDictionary<string, object> values, string? refused)
        {
            if (Route(values, refused) is not { } route) return;
            cases++;
            var said = string.Join("، ", values.Select(v => $"{v.Key} = {v.Value}").Append(refused is null ? "" : $"رد {refused}").Where(x => x.Length > 0));
            var tell = Tell(values);
            var id = await Start(starter, tell);
            var done = await Play(id, (step, before) => step == refused && before == 0, tell, async (task, until) =>
            {
                if (PlanRun.All(Plan.Steps).FirstOrDefault(s => s.Id == StepOf(task))?.Actor is not { } actor || await Meant(actor, id, starter, until) is not { } meant) return;
                people++;
                if (await Takers(task) is var takers && !takers.All(meant.Contains))
                    wrong.Add($"[{said}] «{task.Name}» is for {actor.Kind} «{actor.Name ?? actor.Text}», and went to {string.Join("، ", await _app.Db.Query<string>("select display_name from iam.users where id = any(@ids)", new { ids = takers.Where(t => !meant.Contains(t)).ToArray() }))}");
            });
            log?.Invoke($"[{said}] {string.Join(" ← ", done.Select(d => d.Name))}");
            Assert.Equal("completed", await Status(id));
            var did = done.Select(d => d.Step).ToList();
            // (branches at the same time are done in no order)
            var same = PlanRun.InParallel(Plan) ? did.Order(StringComparer.Ordinal).SequenceEqual(route.Order(StringComparer.Ordinal)) : did.SequenceEqual(route);
            if (!same) wrong.Add($"[{said}] the plan does {string.Join(' ', route)}, the engine did {string.Join(' ', did)}");
        }
        foreach (var way in ways) await Try(way, null);
        foreach (var approval in PlanRun.All(Plan.Steps).Where(s => s.Kind == StepKinds.Approval))
            if (ways.FirstOrDefault(w => Route(w)!.Contains(approval.Id)) is { } on) await Try(on, approval.Id);
            else wrong.Add($"no case reaches {approval.Id} «{approval.Name}»");
        return (cases, people, wrong);
    }
}
