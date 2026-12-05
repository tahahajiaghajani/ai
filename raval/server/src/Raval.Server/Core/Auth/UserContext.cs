using Raval.Core.Http;

namespace Raval.Core.Auth;

/// <param name="MfaPassed">The session owes no two-step step (it passed one, or none is owed); for an API token: the policy
/// demands none of its owner, or the token carries one (<see cref="SessionStore.ValidateApiToken"/>).</param>
/// <param name="MfaVerified">A second factor was checked in this very session (a code at sign-in, verification or
/// enrolment): what an API token made in it may carry. Never true for an API token.</param>
/// <param name="Emergency">A session of an emergency account (<see cref="EmergencyAccess"/>): short, alerted, and exempt
/// from the network policy. Never true for an API token.</param>
public sealed record SessionUser(
    Guid Id,
    string Username,
    string DisplayName,
    Guid? OrgUnitId,
    bool IsSystemAdmin,
    bool MfaPassed,
    bool MustChangePassword,
    string SessionId,
    bool MfaVerified = false,
    bool Emergency = false)
{
    /// <summary>The request was authenticated by an API token ("Authorization: Bearer rv_…"), not a session.</summary>
    public bool IsApiToken => SessionId.StartsWith("api:", StringComparison.Ordinal);
}

/// <summary>The person behind the current request (scoped). Set by <see cref="SessionMiddleware"/>; jobs use
/// <see cref="System(Guid?)"/>.</summary>
public sealed class UserContext
{
    public SessionUser? User { get; set; }
    public string? Ip { get; set; }
    /// <summary>Where the request comes from as the network policy reads it (set with <see cref="Ip"/> for each request).</summary>
    public Security.ClientAddress Client { get; set; }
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
