using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Modules.Workspaces;

/// <summary>
/// An archived workspace is frozen until it is restored: nothing is written into its forms and records (records,
/// comments, links, imports, design) or its document libraries, its processes start no case and its automation rules
/// run nothing; what it holds stays readable at its address. Every such write asks here inside its own transaction
/// (forms through <c>FormStore.RequireWritable</c>, libraries through <c>LibraryService.RequireWritable</c>): the
/// workspace rows are key-share locked until that transaction ends (writes do not
/// wait for each other, nor for a rename), and <see cref="WorkspacesModule"/> archives under the row's update lock, so an
/// archive waits for the writes in flight and a write that comes after it sees it.
/// </summary>
public static class WorkspaceGuard
{
    public const string Code = "workspace_archived";

    /// <summary>The refusal (409 <see cref="Code"/>) of a write into an archived workspace.</summary>
    public static ApiException Refusal(string? name) =>
        new(409, Code, $"فضای کاری «{name}» بایگانی شده است؛ تا بازگردانی آن، چیزی در آن ثبت یا تغییر داده نمی‌شود و فرایندی در آن آغاز نمی‌شود.");

    /// <summary>The name of an archived one of these workspaces (null when none is), their rows key-share locked until <paramref name="tx"/> ends.</summary>
    public static async Task<string?> Archived(NpgsqlTransaction tx, IEnumerable<Guid> workspaceIds, CancellationToken ct)
    {
        var ids = workspaceIds.Distinct().Order().ToArray();
        if (ids.Length == 0) return null;
        var rows = await tx.Connection!.QueryAsync<(string Name, bool Archived)>(tx.Cmd(
            "select name, archived_at is not null from core.workspaces where id = any(@ids) order by id for key share", new { ids }, ct));
        return rows.Where(r => r.Archived).Select(r => r.Name).FirstOrDefault();
    }

    /// <summary>Throws <see cref="Refusal"/> when one of these workspaces is archived (see <see cref="Archived"/>).</summary>
    public static async Task RequireWritable(NpgsqlTransaction tx, IEnumerable<Guid> workspaceIds, CancellationToken ct)
    {
        if (await Archived(tx, workspaceIds, ct) is { } name) throw Refusal(name);
    }

    public static Task RequireWritable(NpgsqlTransaction tx, Guid workspaceId, CancellationToken ct) => RequireWritable(tx, [workspaceId], ct);

    /// <summary>The check outside a transaction (before heavy work, or where the write's transaction is another module's):
    /// the name of the workspace when it is archived now.</summary>
    public static Task<string?> ArchivedName(Db db, Guid workspaceId, CancellationToken ct) =>
        db.Scalar<string?>("select name from core.workspaces where id = @workspaceId and archived_at is not null", new { workspaceId }, ct);
}
