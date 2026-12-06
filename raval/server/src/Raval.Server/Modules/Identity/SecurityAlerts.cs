using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Realtime;

namespace Raval.Modules.Identity;

/// <summary>
/// <see cref="ISecurityAlerts"/>: the security officers (manage_security) and auditors (audit_log) — the system
/// administrators when nobody holds either — are told in the app and, by the kind's mandatory template, by email and
/// SMS. An emergency account is never told: it is not a person.
/// </summary>
public sealed class SecurityAlerts(Db db, PrincipalDirectory directory, IServiceScopeFactory scopes) : ISecurityAlerts
{
    public async Task Raise(SecurityAlert alert, CancellationToken ct = default)
    {
        var people = (await directory.GlobalHolders(Perm.ManageSecurity, 50, ct)).Concat(await directory.GlobalHolders(Perm.ViewAuditLog, 50, ct)).ToHashSet();
        var emergency = (await db.Query<Guid>("select id from iam.users where emergency and id = any(@people)", new { people = people.ToArray() }, ct)).ToHashSet();
        people.ExceptWith(emergency);
        if (people.Count == 0)
            people = (await db.Query<Guid>("""
                select id from iam.users where is_system_admin and not emergency and deleted_at is null and status = 'active' order by created_at, id limit 50
                """, ct: ct)).ToHashSet();
        if (people.Count == 0) return;
        using var scope = scopes.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        await db.Tx(async (_, tx) =>
        {
            foreach (var p in people)
                await notifier.Add(tx, new NotificationInput(p, SecurityAlert.Kind, alert.Title, alert.Body, alert.Link, new { }), ct);
        }, ct);
        await notifier.Flush();
    }
}
