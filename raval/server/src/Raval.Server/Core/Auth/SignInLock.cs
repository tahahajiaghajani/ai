using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>
/// The lockout of wrong passwords in the web edition, whose sign-in page the whole Internet reaches. On a server of one's own
/// the policy's tries (<see cref="SecuritySettings.LockoutThreshold"/>, within its minutes) lock the account, from wherever
/// they came; here anybody who knows a name could so keep its owner out for good. Counted instead by the name and the network
/// they come from (an IPv4 address, an IPv6 /64): the tries lock the name for that network alone, and
/// <see cref="Everywhere"/> times as many, from all networks together, lock it for all, so that guessing from many addresses
/// at once stays slow — but for an emergency account, which nobody may keep shut from outside (<see cref="EmergencyAccess"/>)
/// and whose sealed password is too long to guess. A name that no account has is counted and locked like any other: the answer
/// tells nobody which names exist. What takes more than a guess to get wrong counts for the account as it does everywhere
/// (<see cref="AuthModule"/>): a two-step code, asked for after the right password, and the checks inside a session. What
/// lifts the account's lock lifts these (the trigger of migration 0620).
/// </summary>
internal static class SignInLock
{
    private const int Everywhere = 20;

    /// <summary>Refused sign-ins of one network, within the lockout's minutes, that the audit log lists one by one: it takes no
    /// deletion, and a stranger must not fill the database with their tries.</summary>
    public const int Listed = 50;

    /// <summary>The name as it is counted (a local account's has at most 64 characters), and the network of @ip (no address: one
    /// of its own).</summary>
    private const string Name = "left(lower(@username), 64)",
        Network = "network(set_masklen(coalesce(@ip, '0.0.0.0')::inet, case when @ip like '%:%' then 64 else 32 end))";

    /// <summary>SQL: whether the account <c>u</c> (iam.users) is locked, for everyone or for some network: what the administration
    /// shows, and lifts with the account's lock.</summary>
    public const string Account = "(coalesce(u.locked_until > now(), false) or left(lower(u.username::text), 64) in (select f.username from iam.sign_in_failures f where f.locked_until > now()))";

    public static ApiException Closed() => new(423, "locked", "به دلیل تلاش‌های ناموفق، ورود با این نام از اینجا موقتاً بسته است؛ کمی بعد دوباره تلاش کنید.");

    /// <summary>Whether the name is locked for whoever is at <paramref name="ip"/>.</summary>
    public static Task<bool> Holds(Db db, string username, string? ip, bool emergency, CancellationToken ct) => db.Scalar<bool>($"""
        select exists(select 1 from iam.sign_in_failures
                      where username = {Name} and (network = {Network} or network = '0.0.0.0/0' and not @emergency) and locked_until > now())
        """, new { username, ip, emergency }, ct);

    /// <summary>Counts a wrong password; true when it locked the name.</summary>
    public static async Task<bool> Failed(Db db, SecuritySettings s, string username, string? ip, CancellationToken ct) =>
        // (both rows in one order: two failures at once never wait for each other)
        s.LockoutThreshold > 0 && (await db.Query<bool>($"""
            insert into iam.sign_in_failures as f (username, network, counts_until)
            select {Name}, net, now() + make_interval(mins => @minutes) from (values ('0.0.0.0/0'::cidr), ({Network}::cidr)) k (net) order by net
            on conflict (username, network) do update set
              failures = case when f.counts_until > now() then f.failures + 1 else 1 end,
              counts_until = case when f.counts_until > now() then f.counts_until else excluded.counts_until end,
              locked_until = case when f.locked_until > now() then f.locked_until
                                  when f.counts_until > now() and f.failures + 1 >= case when f.network = '0.0.0.0/0' then @all else @here end then excluded.counts_until end
            returning coalesce(locked_until = now() + make_interval(mins => @minutes), false)
            """, new { username, ip, minutes = s.LockoutMinutes, here = s.LockoutThreshold, all = s.LockoutThreshold * Everywhere }, ct)).Contains(true);

    /// <summary>Counts a refused sign-in of this network, whatever the name: how many there were within the lockout's minutes.</summary>
    public static Task<int> FromHere(Db db, SecuritySettings s, string? ip, CancellationToken ct) => db.Scalar<int>($"""
        insert into iam.sign_in_failures as f (username, network, counts_until) values ('', {Network}, now() + make_interval(mins => @minutes))
        on conflict (username, network) do update set
          failures = case when f.counts_until > now() then f.failures + 1 else 1 end,
          counts_until = case when f.counts_until > now() then f.counts_until else excluded.counts_until end
        returning failures
        """, new { ip, minutes = Math.Max(1, s.LockoutMinutes) }, ct);

    /// <summary>Throws away what no longer counts.</summary>
    public static Task Prune(Db db, CancellationToken ct) =>
        db.Exec("delete from iam.sign_in_failures where greatest(counts_until, locked_until) < now()", ct: ct);
}
