using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>The identity a rule acts as, decided again at every run.</summary>
public sealed record RunIdentity(UserContext? Who, string? SkipCode, string? Error)
{
    public bool Ok => Who is not null;
    public static RunIdentity Fail(string message) => new(null, SkipCodes.Identity, message);
}

/// <summary>
/// Run-as identities. «owner» is the rule's author (the person who last saved it) acting with their own permissions —
/// the same UserContext the scheduled reports build for a person outside a request; it must still be active and still
/// manage the rule. «system» (no permission checks) is only for an author who is still a system administrator, and
/// never while separation of duties keeps administrators away from business data; it still changes no record of a case
/// an open step of which is about its author (RuleRunner, StepSubject).
/// </summary>
public sealed class Identities(Db db, AccessService access, SettingsService settings)
{
    private sealed class UserRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    /// <summary>A person as a UserContext outside a request (session id marks automation in the audit trail).</summary>
    public async Task<UserContext?> Person(Guid userId, string session, CancellationToken ct)
    {
        var u = await db.One<UserRow>("select id, username::text as username, display_name, org_unit_id, is_system_admin, status, deleted_at from iam.users where id = @userId",
            new { userId }, ct);
        if (u is null || u.DeletedAt is not null || u.Status != "active") return null;
        return UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, session));
    }

    public async Task<RunIdentity> Resolve(RuleRow rule, CancellationToken ct)
    {
        var who = await Person(rule.OwnerId, "automation:" + rule.Id, ct);
        if (who is null) return RunIdentity.Fail("نویسندهٔ قاعده غیرفعال یا حذف شده است؛ قاعده کاری انجام نداد.");
        if (rule.RunAs == "system")
        {
            if (await SystemRefusal(who, ct) is { } why) return RunIdentity.Fail(why);
            return new RunIdentity(UserContext.System(), null, null);
        }
        if (!(await access.Effective(who, rule.SecurableId, ct)).Has(Perm.ManageLists))
            return RunIdentity.Fail("نویسندهٔ قاعده دیگر اجازهٔ مدیریت این قاعده را ندارد؛ قاعده کاری انجام نداد.");
        return new RunIdentity(who, null, null);
    }

    /// <summary>Why this person may not run rules as the system (null: allowed).</summary>
    public async Task<string?> SystemRefusal(UserContext who, CancellationToken ct)
    {
        if (who.IsSystem) return null;
        if (who.User is null || !(await access.Principals(who.User.Id, ct)).IsSystemAdmin)
            return "اجرا با هویت سامانه فقط برای قاعده‌هایی است که مدیر سامانه نوشته است.";
        if ((await settings.Get<SecuritySettings>(ct)).SeparationOfDuties)
            return "با جداسازی وظایف، اجرای قاعده با هویت سامانه مجاز نیست.";
        return null;
    }
}
