using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Realtime;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <summary>
/// Whether open live connections' credentials would still get a request to the hub in, by the rules every request meets:
/// the sign-in handler's (a session not revoked, expired or idle past the policy; a token not revoked or expired and never
/// an emergency account's; the person active and not deleted; the address allowed, by the token's own networks too, unless
/// it is an emergency account's session), the request guard's (two-step sign-in passed, or carried by a token when the
/// policy demands it of its owner; no password change owed) and the token scope middleware's (<see cref="ApiScopes"/>).
/// </summary>
public sealed class LiveCredentialCheck(Db db, SettingsService settings, AccessService access, NetworkPolicy network, ILogger<LiveCredentialCheck> log)
    : ILiveCredentialCheck
{
    private sealed class SessionRow
    {
        public string Id { get; set; } = "";
        public Guid UserId { get; set; }
        public bool Emergency { get; set; }
    }

    private sealed class TokenRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public string[]? Scopes { get; set; }
        public string[]? AllowedNetworks { get; set; }
        public bool MfaVerified { get; set; }
    }

    public async Task<IReadOnlySet<LiveCredential>> StillValid(IReadOnlyCollection<LiveCredential> credentials, CancellationToken ct)
    {
        var s = await settings.Get<SecuritySettings>(ct);
        var sessionIds = credentials.Where(c => TokenId(c.SessionId) is null).Select(c => c.SessionId).Distinct().ToArray();
        var tokenIds = credentials.Select(c => TokenId(c.SessionId)).OfType<Guid>().Distinct().ToArray();
        var sessions = sessionIds.Length == 0 ? new Dictionary<string, SessionRow>() : (await db.Query<SessionRow>("""
            select s.id, s.user_id, u.emergency from iam.sessions s join iam.users u on u.id = s.user_id
            where s.id = any(@sessionIds) and s.revoked_at is null and s.expires_at > now() and s.mfa_passed
              and s.last_seen_at > now() - make_interval(mins => @idle)
              and u.status = 'active' and u.deleted_at is null and not u.must_change_password
            """, new { sessionIds, idle = s.SessionIdleMinutes }, ct)).ToDictionary(r => r.Id);
        var tokens = tokenIds.Length == 0 ? new Dictionary<Guid, TokenRow>() : (await db.Query<TokenRow>("""
            select t.id, t.user_id, t.scopes, t.allowed_networks, t.mfa_verified from iam.api_tokens t join iam.users u on u.id = t.user_id
            where t.id = any(@tokenIds) and t.revoked_at is null and t.expires_at > now()
              and u.status = 'active' and u.deleted_at is null and not u.emergency
            """, new { tokenIds }, ct)).ToDictionary(r => r.Id);
        // the policies are asked once for a person at an address, whatever number of connections they hold from it
        var refused = new Dictionary<(Guid, ClientAddress), bool>();
        async Task<bool> Refused(LiveCredential c)
        {
            if (!refused.TryGetValue((c.UserId, c.Client), out var r))
                refused[(c.UserId, c.Client)] = r = await network.Refusal(s, c.UserId, c.Client, ct) is not null;
            return r;
        }

        var valid = new HashSet<LiveCredential>();
        foreach (var c in credentials)
        {
            try
            {
                if (TokenId(c.SessionId) is { } tokenId)
                {
                    if (!tokens.TryGetValue(tokenId, out var t) || t.UserId != c.UserId
                        || !ApiScopes.Allows(t.Scopes ?? [], HttpMethods.Get, LiveHub.Path)
                        || !NetworkPolicy.TokenAllows(t.AllowedNetworks ?? [], c.Client)
                        || await Refused(c)
                        || await MfaPolicy.Demands(s, access, c.UserId, ct) && !(t.MfaVerified && s.ApiTokensCarryMfa))
                        continue;
                }
                else if (!sessions.TryGetValue(c.SessionId, out var row) || row.UserId != c.UserId || !row.Emergency && await Refused(c))
                    continue;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // the others are still decided; this one is kept until the next check (as a whole batch is when the
                // database cannot be asked)
                log.LogWarning(e, "A live connection's credential could not be checked");
            }
            valid.Add(c);
        }
        return valid;
    }

    private static Guid? TokenId(string sessionId) =>
        sessionId.StartsWith("api:", StringComparison.Ordinal) && Guid.TryParse(sessionId.AsSpan(4), out var id) ? id : null;
}
