using System.Text.Json.Nodes;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm.Api;

/// <summary>One kartable action over selected tasks: complete (with one outcome), forward (to one receiver) or initial.</summary>
public sealed record BulkRequest(string? Action, Guid[]? TaskIds, string? Outcome, string? Comment, Guid? TargetId, string? TargetType, string? Note);

/// <summary>What happened to one task of a bulk action: done, or the Persian reason it was not (and its error code).</summary>
public sealed record BulkItem(Guid TaskId, bool Ok, string? Error, string? Code);

/// <summary>
/// /api/tasks/{id}/paraf|sign|recall, /api/tasks/bulk and /api/instances/{id}/print — the kartable acts banks work with:
/// initials and signatures bound to the person and the case data they read, bulk actions with a result per task, the
/// recall of a forward, and the printable case file.
/// </summary>
public static class KartableActions
{
    public const int BulkLimit = 100;

    public static void Map(IEndpointRouteBuilder api)
    {
        var tasks = api.Group("/tasks", "tasks");
        tasks.MapPost("/{id:guid}/paraf", async (Guid id, SealInput input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.Paraf(who, id, input, bulk: false, ct)));
        // no address-wide limiter: a wrong password or code counts toward the account's lockout (AuthModule.Reauthenticate),
        // and a branch signs its day's work through one address
        tasks.MapPost("/{id:guid}/sign", async (Guid id, SignInput input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.Sign(who, id, input, ct)));
        tasks.MapPost("/{id:guid}/recall", async (Guid id, UserContext who, ProcessEngine engine, CancellationToken ct) =>
        {
            await engine.Recall(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        tasks.MapPost("/bulk", Bulk);

        var instances = api.Group("/instances", "instances");
        instances.MapGet("/{id:guid}/print", async (Guid id, Guid? taskId, UserContext who, ProcessQueries queries, AuditService audit, CancellationToken ct) =>
            Results.Ok(await queries.CaseFile(who, id, taskId, audit, ct)));
    }

    /// <summary>
    /// Each selected task goes through the same engine call (and so the same access checks, maker-checker and audit) as the
    /// single action, in a transaction of its own: one that is refused does not stop the others. The answer lists every
    /// task with its result; the bulk action itself is audited too.
    /// </summary>
    private static async Task<IResult> Bulk(BulkRequest input, UserContext who, ProcessEngine engine, Db db, AuditService audit, ILoggerFactory logs, CancellationToken ct)
    {
        var me = who.Require().Id;
        var action = input.Action ?? "";
        if (action is not ("complete" or "forward" or "paraf")) throw ApiException.BadRequest("این کار گروهی شناخته نیست.");
        var ids = (input.TaskIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw ApiException.BadRequest("کاری انتخاب نشده است.");
        if (ids.Count > BulkLimit) throw ApiException.BadRequest($"در هر بار حداکثر {PersianText.FormatNumber(BulkLimit)} کار را می‌توانید انتخاب کنید.");
        if (action == "forward" && input.TargetId is null)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["targetId"] = ["گیرندهٔ ارجاع را انتخاب کنید."] });
        var log = logs.CreateLogger("Raval.Process.Bulk");
        var results = new List<BulkItem>(ids.Count);
        foreach (var id in ids)
        {
            try
            {
                switch (action)
                {
                    case "complete":
                        // the form as the single action sends it: what the person saved of it (their draft), else nothing new
                        var draft = await db.Scalar<string?>("select data::text from bpm.tasks where id = @id and draft_by = @me and status = 'open'", new { id, me }, ct);
                        await engine.Complete(who, id, new CompleteInput(input.Outcome, draft is null ? null : JsonNode.Parse(draft) as JsonObject, input.Comment), ct);
                        break;
                    case "forward":
                        await engine.Forward(who, id, new ForwardInput(input.TargetId!.Value, input.TargetType, input.Note), ct);
                        break;
                    default:
                        await engine.Paraf(who, id, new SealInput(null, input.Note), bulk: true, ct);
                        break;
                }
                results.Add(new BulkItem(id, true, null, null));
            }
            catch (ApiException e)
            {
                var detail = e.Errors is { Count: > 0 } errors ? string.Join(" ", errors.SelectMany(x => x.Value)) : e.Message;
                results.Add(new BulkItem(id, false, detail, e.Code));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "bulk {Action} of task {Task} failed", action, id);
                results.Add(new BulkItem(id, false, "خطای پیش‌بینی‌نشده؛ دوباره تلاش کنید.", "error"));
            }
        }
        var done = results.Count(r => r.Ok);
        await audit.Write(who, "process.tasks_bulk", "task", null,
            new { action, count = ids.Count, done, failed = ids.Count - done, outcome = input.Outcome, target = input.TargetId, targetType = input.TargetType }, ct: ct);
        return Results.Ok(new { results, done, failed = ids.Count - done });
    }
}
