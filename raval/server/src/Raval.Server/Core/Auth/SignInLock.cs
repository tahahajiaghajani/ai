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
/// and whose sealed password is too long to guess.
/// <para>
/// A try is taken before its password is looked at and given back once it was right: checking one takes a while, and tries
/// counted afterwards would, sent all at once, all be let through — a single address could make the many that lock a name for
/// everyone. A name that no account has is counted and locked like any other, and neither a lock nor its end tells a stranger
/// that somebody signed in: the owner's sign-in ends the count of the network they are in alone.
/// </para>
/// What takes more than a guess to get wrong counts for the account as it does everywhere (<see cref="AuthModule"/>): a two-step
/// code, asked for after the right password, and the checks inside a session. An administrator who lifts the account's lock
/// lifts all of these (the trigger of migration 0620).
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

    /// <summary>A network's try at a name.</summary>
    /// <param name="Taken">the password may be looked at; not when the network has none left, or the name is locked for all</param>
    /// <param name="Last">the network's last: unless its password is right, it has locked the name there</param>
    /// <param name="Everywhere">the name is locked for all networks: only an emergency account is let through, and a wrong
    /// password of it is answered as that of any other name is then</param>
    internal sealed record Try(bool Taken, bool Last, bool Everywhere);

    /// <summary>Takes one of the tries a network has for a name (one statement: of however many at once, no more get through).</summary>
    public static async Task<Try> Take(Db db, SecuritySettings s, string username, string? ip, bool emergency, CancellationToken ct)
    {
        if (s.LockoutThreshold <= 0) return new(true, false, false);
        var (everywhere, last) = await db.One<(bool, bool?)>($"""
            with everywhere as (
              select exists(select 1 from iam.sign_in_failures where username = {Name} and network = '0.0.0.0/0' and locked_until > now()) as locked
            ), taken as (
              insert into iam.sign_in_failures as f (username, network, counts_until)
              select {Name}, {Network}, now() + make_interval(mins => @minutes) from everywhere where not locked or @emergency
              on conflict (username, network) do update set
                failures = case when f.counts_until > now() then f.failures + 1 else 1 end,
                counts_until = case when f.counts_until > now() then f.counts_until else excluded.counts_until end,
                locked_until = case when f.counts_until > now() and f.failures + 1 >= @tries then excluded.counts_until end
              where f.locked_until is null or f.locked_until <= now()
              returning f.locked_until is not null as last
            )
            select locked, (select last from taken) from everywhere
            """, new { username, ip, emergency, minutes = s.LockoutMinutes, tries = s.LockoutThreshold }, ct);
        return new(last is not null, last is true, everywhere);
    }

    /// <summary>Counts the wrong password of a taken try toward the lock for all networks; true when it set that lock.</summary>
    public static async Task<bool> Failed(Db db, SecuritySettings s, string username, CancellationToken ct) =>
        s.LockoutThreshold > 0 && await db.Scalar<bool>($"""
            insert into iam.sign_in_failures as f (username, network, counts_until)
            values ({Name}, '0.0.0.0/0', now() + make_interval(mins => @minutes))
            on conflict (username, network) do update set
              failures = case when f.counts_until > now() then f.failures + 1 else 1 end,
              counts_until = case when f.counts_until > now() then f.counts_until else excluded.counts_until end,
              locked_until = case when f.locked_until > now() then f.locked_until
                                  when f.counts_until > now() and f.failures + 1 >= @all then excluded.counts_until end
            returning coalesce(f.locked_until = now() + make_interval(mins => @minutes), false)
            """, new { username, minutes = s.LockoutMinutes, all = s.LockoutThreshold * Everywhere }, ct);

    /// <summary>The password was right: the network's tries at this name start anew.</summary>
    public static Task Passed(Db db, string username, string? ip) =>
        db.Exec($"delete from iam.sign_in_failures where username = {Name} and network = {Network}", new { username, ip });

    /// <summary>Gives back a try whose password was not looked at after all (the server was too busy, the person left).</summary>
    public static Task Back(Db db, string username, string? ip) => db.Exec($"""
        update iam.sign_in_failures set failures = failures - 1, locked_until = null where username = {Name} and network = {Network} and failures > 0
        """, new { username, ip });

    /// <summary>Counts a refused sign-in of this network, whatever the name: how many there were within the lockout's minutes.</summary>
    public static Task<int> FromHere(Db db, SecuritySettings s, string? ip, CancellationToken ct) => Count(db, s, "", Network, ip, ct);

    /// <summary>Counts a guess at an emergency account from where the network policy refuses it, whatever the network: how many
    /// there were within the lockout's minutes. They lock nothing (<see cref="EmergencyAccess.GuessedFromOutside"/>).</summary>
    public static Task<int> FromOutside(Db db, SecuritySettings s, string username, CancellationToken ct) => Count(db, s, username, "'::/0'", null, ct);

    private static Task<int> Count(Db db, SecuritySettings s, string username, string network, string? ip, CancellationToken ct) => db.Scalar<int>($"""
        insert into iam.sign_in_failures as f (username, network, counts_until) values ({Name}, {network}, now() + make_interval(mins => @minutes))
        on conflict (username, network) do update set
          failures = case when f.counts_until > now() then f.failures + 1 else 1 end,
          counts_until = case when f.counts_until > now() then f.counts_until else excluded.counts_until end
        returning failures
        """, new { username, ip, minutes = Math.Max(1, s.LockoutMinutes) }, ct);

    /// <summary>Throws away what no longer counts.</summary>
    public static Task Prune(Db db, CancellationToken ct) =>
        db.Exec("delete from iam.sign_in_failures where greatest(counts_until, locked_until) < now()", ct: ct);
}
