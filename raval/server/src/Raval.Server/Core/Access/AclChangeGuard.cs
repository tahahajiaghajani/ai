using Npgsql;
using Raval.Core.Auth;

namespace Raval.Core.Access;

/// <summary>
/// Rules about who may hold what together that a change of an ACL may break: separation of duties between two
/// permission levels held on one securable (Modules/Identity, <c>SodService</c>). <see cref="Securables"/> runs each
/// change of an ACL that can give someone rights — a grant, the removal of a deny, inheritance restored, securables put
/// under another parent (<see cref="Securables.Reparenting"/>: a move, a restore elsewhere) — through the guard registered
/// for this interface (at most one): it runs <c>write</c> in one transaction, compares what people hold before and after
/// it, and refuses the change (the transaction rolled back, the refusal audited after it) or lets it through with a
/// warning. Without a guard the change runs in a plain transaction.
/// </summary>
public interface IAclChangeGuard
{
    /// <param name="who">Who changes the ACL.</param>
    /// <param name="securableIds">The securables whose ACLs change (each one's as it reads it now: its parent's while it
    /// inherits), and the securables they are put under.</param>
    /// <param name="change">What the change is, as its audit action («permissions.granted»).</param>
    /// <param name="write">The change, on the transaction's connection.</param>
    Task Run(UserContext who, IReadOnlyCollection<Guid> securableIds, string change, Func<NpgsqlConnection, NpgsqlTransaction, Task> write, CancellationToken ct);
}
