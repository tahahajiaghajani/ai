using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// A committee step (a multi-instance user task with a «committee» rule, <see cref="CommitteeRule"/>): its members and chair
/// are checked before their tasks are created, the vote ends as soon as it is decided (MiChildCompleted), and the decision
/// becomes the step's outcome with its minutes («صورتجلسه», bpm.committee_minutes), a line in the case's history and an audit.
/// One person, one vote: a person listed twice stops the step (<see cref="CommitteeStart"/>), a member's vote is never
/// routed to someone who has another one (<see cref="CommitteeRoute"/>), nobody casts a second one
/// (<see cref="CommitteeRefusal"/>) and the decision counts people (<see cref="Committee.Counted"/>).
/// </summary>
public sealed partial class EngineRun
{
    private static string Fa(int x) => PersianText.ToPersianDigits(x.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The chair's key among the members (null: no chair) and the person of each member's place (loop «people»). A committee
    /// that cannot decide raises an incident instead: no members, more approvals needed than members, a chair who is not a
    /// member — or one person listed twice, who would have two votes.
    /// </summary>
    private async Task<(string? Chair, JsonArray People)> CommitteeStart(FlowNode node, CommitteeRule rule, JsonArray? members, IReadOnlyDictionary<string, JsonNode?> vars)
    {
        var name = node.DisplayName;
        if (members is null) throw new EngineFault($"اعضای کمیتهٔ «{name}» از مجموعهٔ چندنمونه‌ای خوانده می‌شوند و این مرحله مجموعه ندارد.", "committee");
        if (members.Count == 0) throw new EngineFault($"کمیتهٔ «{name}» عضوی ندارد.", "committee");
        var needed = rule.Needed(members.Count);
        if (needed > members.Count) throw new EngineFault($"کمیتهٔ «{name}» {Fa(needed)} رأی موافق لازم دارد اما {Fa(members.Count)} عضو دارد.", "committee");
        var people = await MemberPeople(members);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<Guid>();
        for (var i = 0; i < members.Count; i++)
            if (Committee.MemberKey(members[i]) is { } k && !keys.Add(k) || people[i].Id is { } p && !ids.Add(p))
                throw new EngineFault($"«{people[i].Name ?? Committee.MemberKey(members[i])}» دو بار در فهرست اعضای کمیتهٔ «{name}» آمده است؛ هر عضو یک رأی دارد.", "committee");
        var placed = new JsonArray(people.Select(p => (JsonNode?)p.Id?.ToString()).ToArray());
        if (rule.Chair is not { } chair)
            return rule.ChairMustApprove || rule.VetoOutcome is not null ? throw new EngineFault($"رئیس کمیتهٔ «{name}» تعیین نشده است.", "committee") : (null, placed);
        // a person picked in the designer, or an expression over the case (the chair chosen in a form)
        var key = Guid.TryParse(chair, out var id) ? id.ToString() : Committee.MemberKey(Eval(chair, vars, $"رئیس کمیتهٔ «{name}»"));
        if (key is null || !members.Any(m => Committee.MemberKey(m) == key)) throw new EngineFault($"رئیس کمیتهٔ «{name}» در فهرست اعضای آن نیست.", "committee");
        return (key, placed);
    }

    /// <summary>The person each member names — a user id, a picker's {id}, or a username — and their name (both null when
    /// the member names nobody known).</summary>
    private async Task<List<(Guid? Id, string? Name)>> MemberPeople(JsonArray members)
    {
        static string? Login(JsonNode? m) => m is JsonValue && m.G() is null && m.S()?.Trim().ToLowerInvariant() is { Length: > 0 } s ? s : null;
        var ids = members.Select(m => m.G()).OfType<Guid>().Distinct().ToArray();
        var logins = members.Select(Login).OfType<string>().Distinct().ToArray();
        var rows = (await C.QueryAsync<(Guid Id, string Login, string Name)>(Tx.Cmd(
            "select id, lower(username::text), display_name from iam.users where id = any(@ids) or lower(username::text) = any(@logins)", new { ids, logins }, Ct))).ToList();
        var byId = rows.ToDictionary(r => r.Id);
        var byLogin = rows.GroupBy(r => r.Login).ToDictionary(g => g.Key, g => g.First());
        return [.. members.Select(m => m.G() is { } g ? ((Guid?)g, byId.TryGetValue(g, out var u) ? u.Name : null)
            : Login(m) is { } login && byLogin.TryGetValue(login, out var l) ? (l.Id, l.Name) : ((Guid?)null, (string?)null))];
    }

    /// <summary>The person of each place of a committee's vote, as its start found them (a vote started before people were
    /// kept: read from its members now).</summary>
    private async Task<List<Guid?>> SeatPeople(TokenRow body) =>
        body.L["people"] is JsonArray people ? [.. people.Select(p => p.G())]
        : [.. (await MemberPeople(body.L["items"] as JsonArray ?? [])).Select(p => p.Id)];

    /// <summary>The vote's body token and place of a committee member's token (null for any other token).</summary>
    private static (TokenRow Body, int Index)? CommitteePlace(InstanceState inst, TokenRow? t) =>
        t is { IsMiChild: true, ParentId: { } bid } && inst.Tokens.TryGetValue(bid, out var body) && body.Live
        && inst.Model.Node(body.NodeId).Obj("committee") is not null
            ? (body, t.Loop?["index"].I() ?? 0) : null;

    /// <summary>
    /// One person, one vote, when a member's vote is routed: it never goes to someone who has another vote in the
    /// committee — another member, whoever holds another member's open vote or whoever cast one. A deputy who has one (the
    /// member is away and their out-of-office delegation names another member) is passed over: the vote stays with the
    /// member, noted on the task, for them to cast when back or for a case manager to hand on. Any other route to such a
    /// person (the rule itself, maker-checker sending an excluded member's vote to a manager who sits on the committee)
    /// raises an incident naming them.
    /// </summary>
    private async Task<AssignmentResult> CommitteeRoute(InstanceState inst, TokenRow t, FlowNode node, AssignmentResult assignment)
    {
        if (assignment.Assignee is not { } to || CommitteePlace(inst, t) is not { } place) return assignment;
        var (body, index) = place;
        var people = await SeatPeople(body);
        var own = index < people.Count ? people[index] : null;
        var others = new HashSet<Guid>(people.Where((p, i) => i != index && p is not null).Select(p => p!.Value));
        foreach (var v in (body.L["results"] as JsonArray ?? []).OfType<JsonObject>().Where(v => v["index"].I() != index))
            foreach (var x in new[] { v["by"].G(), v["onBehalfOf"].G() })
                if (x is { } who) others.Add(who);
        others.UnionWith(await VoteHolders(inst, body, t.Id));
        if (to == own || !others.Contains(to)) return assignment;
        var names = (await C.QueryAsync<(Guid Id, string Name)>(Tx.Cmd("select id, display_name from iam.users where id = any(@ids)",
            new { ids = new[] { to, assignment.DelegatedFrom ?? to, own ?? to } }, Ct))).ToDictionary(x => x.Id, x => x.Name);
        string Name(Guid id) => names.GetValueOrDefault(id) ?? id.ToString();
        if (assignment.DelegatedFrom is { } from && (from == own || !others.Contains(from)))
            return assignment with
            {
                Assignee = from, DelegatedFrom = null,
                Note = $"جانشین «{Name(from)}» («{Name(to)}») خود در این کمیته رأی دارد؛ این رأی نزد «{Name(from)}» ماند.",
            };
        var member = own is { } o ? Name(o) : Committee.MemberKey((body.L["items"] as JsonArray)?.ElementAtOrDefault(index)) ?? Fa(index + 1);
        throw new EngineFault($"رأی «{member}» در کمیتهٔ «{node.DisplayName}» به «{Name(to)}» می‌رسد که در همین کمیته رأی دیگری دارد؛ یک نفر دو رأی نمی‌دهد.", "committee");
    }

    /// <summary>The people who hold another member's open vote of the committee (its members' tasks but <paramref name="except"/>'s).</summary>
    private async Task<List<Guid>> VoteHolders(InstanceState inst, TokenRow body, Guid except)
    {
        var siblings = inst.Tokens.Values.Where(x => x.Live && x.ParentId == body.Id && x.Id != except).Select(x => x.Id).ToArray();
        return siblings.Length == 0 ? [] : [.. await C.QueryAsync<Guid>(Tx.Cmd(
            "select assignee_id from bpm.tasks where token_id = any(@siblings) and status in ('open', 'waiting') and assignee_id is not null", new { siblings }, Ct))];
    }

    /// <summary>
    /// One person, one vote, when a vote is cast or handed on: why <paramref name="actor"/> may not decide (or, with
    /// <paramref name="holding"/>, take) this committee member's task — they voted in the committee already, they are another
    /// member acting in this member's place (<see cref="Committee.Refusal"/>), or (<paramref name="holding"/>) they already
    /// hold another member's open vote; null when they may, or when the task is no committee vote.
    /// </summary>
    public async Task<string?> CommitteeRefusal(InstanceState inst, TaskRow task, Guid actor, bool holding = false)
    {
        if (task.TokenId is not { } tid || CommitteePlace(inst, inst.Tokens.GetValueOrDefault(tid)) is not { } place) return null;
        if (Committee.Refusal(place.Body.L, place.Index, actor, await SeatPeople(place.Body)) is { } refusal) return refusal;
        return holding && (await VoteHolders(inst, place.Body, tid)).Contains(actor)
            ? "رأی عضو دیگری از این کمیته در دست شماست؛ هر نفر یک رأی دارد." : null;
    }

    /// <summary>The vote has ended: the committee's decision is the step's outcome, and its minutes are kept with the case.</summary>
    private async Task CommitteeDecided(InstanceState inst, TokenRow body, FlowNode node, CommitteeRule rule)
    {
        var loop = body.L;
        var members = loop["items"] as JsonArray ?? [];
        var votes = (loop["results"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var chair = loop["chair"].S();
        var verdict = Committee.Decide(rule, members.Count, votes, chair, final: true);
        var outcome = verdict.Approved ? rule.ApproveOutcome : rule.RejectOutcome;
        var outcomes = node.Arr("outcomes") ?? DefaultOutcomes(node.Bool("approval"));
        string? Label(string? key) => key is null ? null : outcomes.OfType<JsonObject>().FirstOrDefault(o => o["key"].S() == key)?["label"].S() ?? key;
        var title = node.DisplayName;
        var minutesId = Guid.CreateVersion7();

        // names as they are today: the minutes are a record and do not change when someone is renamed or leaves
        var ids = members.Select(m => m.G()).Concat(votes.SelectMany(v => new[] { v["by"].G(), v["onBehalfOf"].G() })).OfType<Guid>().Distinct().ToArray();
        var logins = members.Where(m => m is JsonValue && m.G() is null).Select(m => m.S()!.Trim().ToLowerInvariant()).Distinct().ToArray();
        var people = (await C.QueryAsync<(Guid Id, string Username, string DisplayName)>(Tx.Cmd(
            "select id, username::text, display_name from iam.users where id = any(@ids) or lower(username::text) = any(@logins)", new { ids, logins }, Ct))).ToList();
        string? NameOfId(Guid id) => people.FirstOrDefault(p => p.Id == id).DisplayName;
        string NameOf(JsonNode? member) =>
            member.G() is { } g ? NameOfId(g) ?? g.ToString()
            : member is JsonValue && member.S() is { } login ? people.FirstOrDefault(p => string.Equals(p.Username, login.Trim(), StringComparison.OrdinalIgnoreCase)).DisplayName ?? login
            : member?["name"].S() ?? member?["label"].S() ?? member?.ToJsonString() ?? "—";

        var counted = Committee.Counted(votes).ToHashSet(ReferenceEqualityComparer.Instance);
        var rows = new JsonArray();
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            var key = Committee.MemberKey(member);
            var vote = votes.FirstOrDefault(v => v["index"].I() == i);
            var memberId = member.G();
            var by = vote?["by"].G();
            var behalf = vote?["onBehalfOf"].G();
            rows.Add(new JsonObject
            {
                ["index"] = i,
                ["member"] = member?.DeepClone(),
                ["memberName"] = NameOf(member),
                ["chair"] = key is not null && key == chair,
                ["outcome"] = vote?["outcome"].S(),
                ["outcomeLabel"] = Label(vote?["outcome"].S()),
                ["comment"] = vote?["comment"].S(),
                ["at"] = vote?["at"].S(),
                // who voted when it was not the member: a deputy, or the person the member referred the task to
                ["byName"] = by is { } b && b != memberId ? NameOfId(b) : null,
                ["onBehalfOfName"] = behalf is { } ob && ob != memberId && ob != by ? NameOfId(ob) : null,
                // a second vote of one person (a vote started before people were checked) is shown but not counted
                ["counted"] = vote is null ? null : counted.Contains(vote),
            });
        }
        var rules = new JsonObject
        {
            ["members"] = members.Count, ["needed"] = rule.Needed(members.Count), ["quorum"] = rule.Quorum,
            ["chair"] = chair, ["chairName"] = rows.OfType<JsonObject>().FirstOrDefault(r => r["chair"].B())?["memberName"].S(),
            ["chairMustApprove"] = rule.ChairMustApprove, ["vetoOutcome"] = rule.VetoOutcome, ["vetoLabel"] = Label(rule.VetoOutcome),
            ["approveOutcome"] = rule.ApproveOutcome, ["approveLabel"] = Label(rule.ApproveOutcome),
            ["rejectOutcome"] = rule.RejectOutcome, ["rejectLabel"] = Label(rule.RejectOutcome),
        };
        DateTime? startedAt = DateTime.TryParse(loop["startedAt"].S(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var s) ? s.ToUniversalTime() : null;
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.committee_minutes (id, instance_id, node_id, token_id, title, approved, outcome, reason, rules, votes, started_at, decided_at)
            values (@id, @instanceId, @nodeId, @tokenId, @title, @approved, @outcome, @reason, @rules, @votes, @startedAt, @now)
            """, new
        {
            id = minutesId, instanceId = inst.Row.Id, nodeId = node.Id, tokenId = body.Id, title, approved = verdict.Approved, outcome, reason = verdict.Reason,
            rules = new Jsonb(rules), votes = new Jsonb(rows), startedAt, now = Now,
        }, Ct));

        // the step's outcome is the committee's, not the last member's: what a gateway after it reads
        inst.Vars["outcome"] = outcome;
        if (node.Str("outcomeVariable") is { } ov && JsonVars.IsIdentifier(ov)) inst.Vars[ov] = outcome;
        if (inst.Vars["tasks"] is not JsonObject tasks) inst.Vars["tasks"] = tasks = [];
        tasks[node.Id] = new JsonObject
        {
            ["outcome"] = outcome, ["approved"] = verdict.Approved, ["reason"] = verdict.Reason, ["minutes"] = minutesId.ToString(), ["at"] = Now.ToString("O"),
        };
        inst.Dirty = true;

        await TaskAction(inst.Row.Id, null, "committee_decision", null, null, null, verdict.Reason, new JsonObject
        {
            ["minutesId"] = minutesId.ToString(), ["instanceId"] = inst.Row.Id.ToString(), ["title"] = title, ["approved"] = verdict.Approved,
            ["outcome"] = outcome, ["outcomeLabel"] = Label(outcome),
        });
        await _e.Audit.Write(Who, "process.committee_decided", "instance", inst.Row.Id.ToString(), new
        {
            step = node.Id, title, approved = verdict.Approved, outcome, reason = verdict.Reason, members = members.Count, votes = votes.Count,
            minutes = minutesId, number = inst.Row.Number,
        }, inst.Process.WorkspaceId, Tx, Ct);
    }
}
