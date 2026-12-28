using Raval.Core.Auth;
using Raval.Core.Http;

namespace Raval.Core.Access;

/// <summary>
/// A module's say over who changes the permissions of one of its items now, beyond the rights the change takes
/// (ManagePermissions, or «share» on an item): the process module keeps a person an open step of a case is about from
/// changing the permissions of that case and of its records while the step is open (<c>CaseAclRule</c>). Where
/// <see cref="IAclChangeGuard"/> weighs what a change gives people, a rule weighs who makes it. <see cref="Securables"/>
/// asks every rule registered for this interface before each change of an ACL — a grant or a share, an assignment or a
/// share taken back, inheritance broken or restored, a classification — and refuses it with the first refusal; the
/// permissions page shows that refusal instead of its controls.
/// </summary>
public interface IAclChangeRule
{
    /// <summary>The refusal to give <paramref name="who"/> for changing the permissions of <paramref name="target"/> now
    /// (its status, code and message), or null when the rule has nothing against it.</summary>
    Task<ApiException?> Refusal(UserContext who, SecurableRow target, CancellationToken ct);
}
