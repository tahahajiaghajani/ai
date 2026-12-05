using Raval.Core.Http;

namespace Raval.Core.Auth;

public sealed record SessionUser(
    Guid Id,
    string Username,
    string DisplayName,
    Guid? OrgUnitId,
    bool IsSystemAdmin,
    bool MfaPassed,
    bool MustChangePassword,
    string SessionId);

/// <summary>The person behind the current request (scoped). Set by <see cref="SessionMiddleware"/>; jobs use
/// <see cref="System(Guid?)"/>.</summary>
public sealed class UserContext
{
    public SessionUser? User { get; set; }
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>True for background work running on behalf of the system (no permission checks).</summary>
    public bool IsSystem { get; private set; }

    public bool IsAuthenticated => User is not null || IsSystem;
    public Guid Id => User?.Id ?? (IsSystem ? Guid.Empty : throw ApiException.Unauthorized());
    public string DisplayName => User?.DisplayName ?? (IsSystem ? "سامانه" : "");

    public SessionUser Require() => User ?? throw ApiException.Unauthorized();

    public static UserContext System() => new() { IsSystem = true };

    public static UserContext For(SessionUser user, string? ip = null) => new() { User = user, Ip = ip };
}
