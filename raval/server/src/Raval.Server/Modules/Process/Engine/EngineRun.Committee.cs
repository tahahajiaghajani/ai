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
/// </summary>
public sealed partial class EngineRun
{
    private static string Fa(int x) => PersianText.ToPersianDigits(x.ToString(CultureInfo.InvariantCulture));

    /// <summary>The chair's key among the members (null: no chair); a committee that cannot decide raises an incident instead.</summary>
    private string? CommitteeChair(FlowNode node, CommitteeRule rule, JsonArray? members, IReadOnlyDictionary<string, JsonNode?> vars)
    {
        var name = node.DisplayName;
        if (members is null) throw new EngineFault($"اعضای کمیتهٔ «{name}» از مجموعهٔ چندنمونه‌ای خوانده می‌شوند و این مرحله مجموعه ندارد.", "committee");
        if (members.Count == 0) throw new EngineFault($"کمیتهٔ «{name}» عضوی ندارد.", "committee");
        var needed = rule.Needed(members.Count);
        if (needed > members.Count) throw new EngineFault($"کمیتهٔ «{name}» {Fa(needed)} رأی موافق لازم دارد اما {Fa(members.Count)} عضو دارد.", "committee");
        if (rule.Chair is not { } chair)
            return rule.ChairMustApprove || rule.VetoOutcome is not null ? throw new EngineFault($"رئیس کمیتهٔ «{name}» تعیین نشده است.", "committee") : null;
        // a person picked in the designer, or an expression over the case (the chair chosen in a form)
        var key = Guid.TryParse(chair, out var id) ? id.ToString() : Committee.MemberKey(Eval(chair, vars, $"رئیس کمیتهٔ «{name}»"));
        if (key is null || !members.Any(m => Committee.MemberKey(m) == key)) throw new EngineFault($"رئیس کمیتهٔ «{name}» در فهرست اعضای آن نیست.", "committee");
        return key;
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
