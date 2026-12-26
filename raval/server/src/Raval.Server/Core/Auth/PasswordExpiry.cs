using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>
/// Every morning (before office hours, Tehran time) the people whose password expires within the policy's warning days
/// (<see cref="SecuritySettings.PasswordExpiryWarningDays"/>, with a maximum age) are told so once per password: a
/// notification on the bell, delivered by email or SMS as their preferences say, pointing at «حساب من». An expired
/// password is not the job's: the next sign-in asks for a new one.
/// </summary>
public sealed class PasswordExpiryJob(Db db, SettingsService settings, Notifier notifier) : IJobHandler
{
    public const string KindName = "auth.password_expiry";
    public const string NoticeKind = "security.password_expiry";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var s = await settings.Get<SecuritySettings>(ct);
        if (s.PasswordMaxAgeDays <= 0 || s.PasswordExpiryWarningDays <= 0) return JobOutcome.Done(new JsonObject { ["skipped"] = "off" });
        var told = 0;
        await db.Tx(async (c, tx) =>
        {
            // local accounts that sign in with a password (not service accounts, not emergency accounts — a sealed password
            // does not age —, not ones already owing a new password),
            // not yet told about this password (a notice older than the password was about an earlier one)
            var due = (await c.QueryAsync<(Guid Id, DateTime ExpiresAt)>(tx.Cmd("""
                with due as (
                  select id, coalesce(password_changed_at, created_at) + make_interval(days => @maxAge) as expires_at
                  from iam.users
                  where source = 'local' and status = 'active' and deleted_at is null and not is_service and not emergency and password_hash is not null
                    and not must_change_password
                    and (password_expiry_noticed_at is null or password_expiry_noticed_at < coalesce(password_changed_at, created_at)))
                update iam.users u set password_expiry_noticed_at = now()
                from due
                where u.id = due.id and due.expires_at > now() and due.expires_at <= now() + make_interval(days => @warn)
                returning u.id, due.expires_at
                """, new { maxAge = s.PasswordMaxAgeDays, warn = s.PasswordExpiryWarningDays }, ct))).ToList();
            foreach (var (id, expiresAt) in due)
                await notifier.Add(tx, new NotificationInput(id, NoticeKind, "گذرواژهٔ شما به‌زودی منقضی می‌شود",
                    $"گذرواژهٔ حساب شما {Jalali.Format(expiresAt, true, true)} منقضی می‌شود؛ پیش از آن، از «حساب من» گذرواژهٔ تازه‌ای بگذارید.", "/me"), ct);
            told = due.Count;
        }, ct);
        await notifier.Flush();
        return JobOutcome.Done(new JsonObject { ["notified"] = told });
    }
}
