using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>An earlier step a task can be returned to: the node, the title it had, who did it (for the person they acted for) and when.</summary>
public sealed record ReturnTarget(string NodeId, string Name, Guid By, string? ByName, DateTime CompletedAt);

public sealed class ReturnTargetRow
{
    public string NodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid? By { get; set; }
    public string? ByName { get; set; }
    public DateTime CompletedAt { get; set; }
    /// <summary>The task: of completions at one moment, the one made last is the latest.</summary>
    public Guid Id { get; set; }
}

public sealed partial class EngineRun
{
    /// <summary>
    /// The latest completion of each step of the case done before a task was created (@i instance, @created the task's
    /// creation, @id the task): user, approval and manual steps, with who did it (for the person they acted for).
    /// </summary>
    public const string ReturnTargetsSql = """
        select distinct on (t.node_id) t.node_id, t.name, coalesce(t.on_behalf_of, t.completed_by) as by, u.display_name as by_name, t.completed_at, t.id
        from bpm.tasks t left join iam.users u on u.id = coalesce(t.on_behalf_of, t.completed_by)
        where t.instance_id = @i and t.status = 'completed' and t.kind in ('user', 'approval', 'manual') and t.created_at <= @created and t.id <> @id
        order by t.node_id, t.completed_at desc, t.id desc
        """;

    /// <summary>
    /// The earlier steps on the case's path a task may be returned to, newest first: done before it, in the same scope (not
    /// inside or outside a sub-process of it), not this step itself nor a multi-instance step, and before it on the
    /// process's way forward (<see cref="ProcessModel.IsReturnTarget"/>): not a step of a side path that ends elsewhere, not
    /// a step after it that a rework loop's earlier round did (the case would move on past this step and the ones between),
    /// and not in a parallel branch that has joined since (going back there would stop the case at the join).
    /// </summary>
    public static List<ReturnTarget> ReturnTargets(ProcessModel model, TaskRow task, IEnumerable<ReturnTargetRow> rows)
    {
        if (!model.Nodes.TryGetValue(task.NodeId, out var here)) return [];
        return rows
            .Where(r => r.By is not null && r.NodeId != task.NodeId && model.Nodes.TryGetValue(r.NodeId, out var n)
                && n.Scope == here.Scope && n.MultiInstance is null && model.IsReturnTarget(r.NodeId, task.NodeId))
            .OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id)
            .Select(r => new ReturnTarget(r.NodeId, r.Name, r.By!.Value, r.ByName, r.CompletedAt))
            .ToList();
    }

    /// <summary>
    /// Whether the case may go back from a task's token to an earlier step (<see cref="ReturnToStep"/>,
    /// <see cref="ReturnToPrevious"/>): never from one instance of a multi-instance step, and only while the token is the one
    /// live token of its scope (no parallel branch or side path runs beside it, nor waits for it at a join). The task page
    /// offers either return only when this holds.
    /// </summary>
    public static bool CanGoBack(TokenRow token, IEnumerable<TokenRow> live) =>
        !token.IsMiChild && !live.Any(x => x.Live && x.ParentId == token.ParentId && x.Id != token.Id);

    /// <summary>Sends the case back to an earlier completed step of its path (<see cref="ReturnTargets"/>), to the person who did it there.</summary>
    public async Task ReturnToStep(InstanceState inst, TaskRow task, Guid actor, string reason, string nodeId)
    {
        var token = task.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var tk) && tk.Live ? tk : throw ApiException.Conflict("این کار دیگر فعال نیست.");
        if (!CanGoBack(token, inst.Tokens.Values))
            throw ApiException.Conflict("در مسیرهای موازی یا چندنمونه‌ای برگشت به مرحله‌های پیشین ممکن نیست؛ به آغازگر برگردانید یا ارجاع دهید.");
        var rows = await C.QueryAsync<ReturnTargetRow>(Tx.Cmd(ReturnTargetsSql, new { i = inst.Row.Id, created = task.CreatedAt, id = task.Id }, Ct));
        var target = ReturnTargets(inst.Model, task, rows).FirstOrDefault(x => x.NodeId == nodeId)
            ?? throw ApiException.BadRequest("برگشت به این مرحله ممکن نیست؛ یکی از مرحله‌های انجام‌شدهٔ پیشین همین مسیر را انتخاب کنید.");
        var node = inst.Model.Node(task.NodeId);
        await CloseReturned(inst, task, actor, reason, "step", new JsonObject { ["nodeId"] = target.NodeId, ["step"] = target.Name, ["targetName"] = target.ByName });
        await ClearWaits(token);
        await LogEnd(token, "returned", actor);
        MoveTo(token, target.NodeId, null);
        token.D["forceAssignee"] = target.By.ToString();
        token.D["returnInfo"] = await ReturnInfo(actor, reason, node.DisplayName);
        Enter(inst, token);
    }
}
