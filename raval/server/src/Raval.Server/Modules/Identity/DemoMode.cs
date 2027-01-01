using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <param name="UserId">The demo account to sign in as, or to switch to.</param>
public sealed record DemoAccountInput(Guid? UserId);

/// <summary>The endpoints of demo mode (<see cref="DemoMode"/>) under /api/auth/demo.</summary>
public sealed class DemoModeModule : IModule
{
    public int Order => 11;
    public string Name => "demo-mode";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        // in no token scope on purpose (ApiScopes.Always): the list is anyone's, and the sign-in and the switch refuse a token
        var g = api.MapGroup("/auth/demo").WithTags("auth");
        g.MapGet("/", DemoMode.List).AllowAnonymous();
        g.MapPost("/signin", DemoMode.SignIn).AllowAnonymous().RequireRateLimiting("login").WithMetadata(AuthModule.FromStrangers);
        g.MapPost("/switch", DemoMode.Switch).RequireAuthorization().RequireRateLimiting("login");
    }
}

/// <summary>
/// Demo mode (docs/spec/DEMO.md §3). While the «demo» section is on (<see cref="DemoSettings"/>), the demo accounts — those
/// the demo seeder marked (<c>iam.users.demo</c>; no API sets the mark) — are listed on the sign-in page, signed into with
/// one click and switched between from the header. A demo sign-in is the password sign-in without the password: the
/// network policy (the allow list before anyone is looked up, then the rules that name the account), the account's status
/// and lock, closed local sign-in and two-step sign-in (<see cref="MfaPolicy.Demands"/>: a session that owes it reaches only
/// its step, as a Windows sign-in's does) all apply, and nothing counts toward the lockout, as no password is tried. The
/// mark opens only a local person's account: never a directory account (its password is the directory's), a service
/// account (no interactive sign-in) or an emergency account (its sealed password is its only way in, and its session is
/// exempt from the network policy), whatever the mark says. A sign-in and a switch are audited (<c>auth.demo_signin</c>,
/// <c>auth.demo_switch</c>). With the mode off the three endpoints answer 404, as an account that is not a demo account
/// does; the health page warns while it is on.
/// </summary>
public static class DemoMode
{
    /// <summary>What makes an account (alias <c>u</c>) a demo account here; its status is checked apart, to be told.</summary>
    internal const string Demo = "u.demo and u.deleted_at is null and u.source = 'local' and not u.is_service and not u.emergency";

    /// <summary>The cards' colours: one per account, the same in every installation (by user name), dark enough for white
    /// initials.</summary>
    private static readonly string[] Colors = ["#3b5bdb", "#099268", "#d9480f", "#7048e8", "#0c8599", "#c2255c", "#2f9e44", "#9c36b5", "#1971c2", "#e8590c"];

    /// <summary>The section, while demo mode is on; otherwise its endpoints do not exist (404).</summary>
    private static async Task<DemoSettings> On(IServiceProvider sp, CancellationToken ct)
    {
        var s = await sp.GetRequiredService<SettingsService>().Get<DemoSettings>(ct);
        return s.Enabled ? s : throw ApiException.NotFound("نسخهٔ نمایشی روشن نیست.");
    }

    private static ApiException SessionRequired() =>
        new(403, "session_required", "ورود نمایشی و تغییر کاربر فقط در نشست مرورگر انجام می‌شود؛ توکن API این کار را نمی‌کند.");

    private static ApiException NotADemoAccount() => ApiException.NotFound("حساب نمایشی پیدا نشد.");

    /// <summary>GET /api/auth/demo (anonymous): the banner's notice and the active demo accounts with their title, unit,
    /// business roles, colour and the workspaces the seeder hints they show up in (<c>attributes.demoHint</c>) — in the
    /// order of the org chart: units as its tree shows them (from the root down, each unit before its subunits, sister
    /// units by their display order and name, as <c>OrgService.Tree</c>), in a unit its manager first and then the others
    /// by name (as the unit's members), the people without a unit last. The root's manager (the demo's CEO) comes first.</summary>
    public static async Task<IResult> List(IServiceProvider sp, Db db, CancellationToken ct)
    {
        var demo = await On(sp, ct);
        // chart.place: a unit's position in the tree as the numbers of it and its ancestors among their sisters, from the
        // root; int arrays sort element by element and a unit's own before its subunits' (a prefix sorts first)
        var rows = await db.Query<ListRow>($"""
            with recursive sisters as (
              select o.id, o.parent_id, row_number() over (partition by o.parent_id order by o.sort, o.name, o.id)::int as n
              from iam.org_units o where o.deleted_at is null
            ), chart(id, place) as (
              select s.id, array[s.n] from sisters s where s.parent_id is null
              union all
              select s.id, c.place || s.n from sisters s join chart c on c.id = s.parent_id where cardinality(c.place) < 64
            )
            select u.id, u.username::text as username, u.display_name, u.title, ou.name as unit, u.is_system_admin, u.attributes->'demoHint' as hint,
                   array(select distinct r.name from iam.user_roles ur join iam.roles r on r.id = ur.role_id
                         where ur.user_id = u.id and (ur.valid_to is null or ur.valid_to > now()) order by r.name) as roles
            from iam.users u
            left join iam.org_units ou on ou.id = u.org_unit_id and ou.deleted_at is null
            left join chart c on c.id = ou.id
            where {Demo} and u.status = 'active'
            order by c.place nulls last, (ou.manager_id = u.id) is true desc, u.display_name, u.id
            limit 500
            """, ct: ct);
        return Results.Ok(new
        {
            notice = string.IsNullOrWhiteSpace(demo.Notice) ? null : demo.Notice.Trim(),
            accounts = rows.Select(r => new
            {
                r.Id, r.Username, r.DisplayName, r.Title, r.Unit, roles = r.Roles ?? [], color = ColorOf(r.Username), hints = Hints(r.Hint),
                admin = r.IsSystemAdmin,
            }),
        });
    }

    /// <summary>POST /api/auth/demo/signin {userId} (anonymous, CSRF header, the login's rate limit): a session for the
    /// demo account, as <see cref="Open"/> decides.</summary>
    public static async Task<IResult> SignIn(DemoAccountInput? input, HttpContext http, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        await On(sp, ct);
        if (who.User is { IsApiToken: true }) throw SessionRequired();
        var opened = await Open(input?.UserId, "demo", http, who, sp, ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, opened.Token, AuthModule.CookieFor(http));
        await sp.GetRequiredService<AuditService>().Write(opened.SignedIn, "auth.demo_signin", "user", opened.Account.Id.ToString(),
            new { opened.Account.Username, mfaPending = !opened.MfaPassed }, ct: ct);
        return Results.Ok(new { status = opened.Status });
    }

    /// <summary>POST /api/auth/demo/switch {userId}: from a session only (an API token: session_required) — the target's
    /// session opens as at a demo sign-in, then the current session ends and the new one takes its cookie.</summary>
    public static async Task<IResult> Switch(DemoAccountInput? input, HttpContext http, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        await On(sp, ct);
        var me = who.Require();
        if (me.IsApiToken) throw SessionRequired();
        if (input?.UserId == me.Id) throw ApiException.BadRequest("هم‌اکنون با همین حساب کار می‌کنید.", "same_account");
        var opened = await Open(input?.UserId, "demo_switch", http, who, sp, ct);
        await sp.GetRequiredService<SessionStore>().Revoke(me.SessionId, ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, opened.Token, AuthModule.CookieFor(http));
        await sp.GetRequiredService<AuditService>().Write(who, "auth.demo_switch", "user", opened.Account.Id.ToString(), new
        {
            from = me.Id, fromUsername = me.Username, to = opened.Account.Id, toUsername = opened.Account.Username, mfaPending = !opened.MfaPassed,
        }, ct: ct);
        return Results.Ok(new { status = opened.Status });
    }

    private sealed record Opened(string Token, bool MfaPassed, Account Account, UserContext SignedIn)
    {
        /// <summary>What the browser does next: nothing, the code of the person's app (/api/auth/mfa/verify), or the
        /// enrolment the policy demands (/api/auth/mfa/setup).</summary>
        public string Status => MfaPassed ? "ok" : Account.MfaEnabled ? "mfa_verify_required" : "mfa_setup_required";
    }

    /// <summary>
    /// The session a demo account gets, under the rules of the password sign-in (<see cref="AuthModule"/>) without the
    /// password: the allow list before the account is looked up (from where it refuses, neither a name nor a demo account is
    /// told), the network rules that name the account, its status, its lock, closed local sign-in (system administrators
    /// excepted, as there) and two-step sign-in — an enrolled person or one the policy demands it of gets a session that
    /// owes the step. Refusals are audited <c>auth.login_failed</c> with the <paramref name="method"/>; a network refusal
    /// is answered after the same random pause as the password's. The mark is read again once the session exists: an
    /// account that stopped being a demo account meanwhile (made an emergency account, say) keeps no session opened
    /// without its password.
    /// </summary>
    private static async Task<Opened> Open(Guid? userId, string method, HttpContext http, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var db = sp.GetRequiredService<Db>();
        var audit = sp.GetRequiredService<AuditService>();
        var s = await sp.GetRequiredService<SettingsService>().Get<SecuritySettings>(ct);
        var client = ClientAddress.Of(http);
        var ip = client.Address?.ToString();
        Task Failed(Account? a, string reason, string? rule = null) => audit.Write(who, "auth.login_failed", "user", (a?.Id ?? userId)?.ToString(),
            new { username = a?.Username, reason, rule, ip, method }, ct: ct);
        async Task<ApiException> NetworkRefused(Account? a, NetworkRefusal refusal)
        {
            await Failed(a, "network", refusal.Rule?.Name);
            await AuthModule.RefusalPause(started, ct);
            return AuthModule.NetworkNotAllowed();
        }

        if (!NetworkPolicy.ListAllows(s, client)) throw await NetworkRefused(null, new NetworkRefusal(null));
        if (userId is not { } id) throw ApiException.Validation(new Dictionary<string, string[]> { ["userId"] = ["حساب نمایشی را انتخاب کنید."] });
        var a = await db.One<Account>($"{Account.Select} where u.id = @id and {Demo}", new { id }, ct) ?? throw NotADemoAccount();
        if (await sp.GetRequiredService<NetworkPolicy>().Refusal(s, a.Id, client, ct) is { } refused) throw await NetworkRefused(a, refused);
        if (a.Status != "active")
        {
            await Failed(a, "disabled");
            throw new ApiException(403, "inactive", $"حساب «{a.DisplayName}» غیرفعال است.");
        }
        if (a.LockedUntil > DateTime.UtcNow) throw AuthModule.Locked();
        if (!s.AllowLocalLogin && !a.IsSystemAdmin)
        {
            await Failed(a, "local_disabled");
            throw new ApiException(403, "local_disabled", "ورود با حساب محلی بسته است؛ حساب‌های نمایشی هم وارد نمی‌شوند.");
        }

        var mfaPassed = !a.MfaEnabled && !await MfaPolicy.Demands(s, sp.GetRequiredService<AccessService>(), a.Id, ct);
        var sessions = sp.GetRequiredService<SessionStore>();
        var userAgent = http.Request.Headers.UserAgent.ToString();
        var token = await sessions.Create(a.Id, mfaPassed, ip, userAgent, ct);
        if (!await db.Scalar<bool>($"select exists(select 1 from iam.users u where u.id = @id and u.status = 'active' and {Demo})", new { id = a.Id }, ct))
        {
            await sessions.Revoke(Tokens.Sha256(token), ct);
            throw NotADemoAccount();
        }
        var signedIn = new UserContext
        {
            Ip = ip, Client = client, UserAgent = userAgent,
            User = new SessionUser(a.Id, a.Username, a.DisplayName, null, a.IsSystemAdmin, mfaPassed, false, ""),
        };
        return new Opened(token, mfaPassed, a, signedIn);
    }

    /// <summary>The workspaces the seeder hints a person shows up in: a text or a list of texts, each one or several names
    /// apart by commas.</summary>
    internal static string[] Hints(JsonNode? hint)
    {
        IEnumerable<JsonNode?> items = hint is JsonArray list ? list : [hint];
        return items
            .Select(x => x is JsonValue v && v.TryGetValue<string>(out var text) ? text : null)
            .Where(x => x is not null)
            .SelectMany(x => x!.Split([',', '،'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct()
            .ToArray();
    }

    /// <summary>A colour of <see cref="Colors"/> by the user name (FNV-1a of its lower case).</summary>
    internal static string ColorOf(string username)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(username.ToLowerInvariant())) hash = (hash ^ b) * 16777619u;
        return Colors[hash % (uint)Colors.Length];
    }

    private sealed class Account
    {
        public const string Select = """
            select u.id, u.username::text as username, u.display_name, u.status, u.locked_until, u.mfa_enabled, u.is_system_admin
            from iam.users u
            """;

        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTime? LockedUntil { get; set; }
        public bool MfaEnabled { get; set; }
        public bool IsSystemAdmin { get; set; }
    }

    private sealed class ListRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Title { get; set; }
        public string? Unit { get; set; }
        public bool IsSystemAdmin { get; set; }
        public JsonNode? Hint { get; set; }
        public string[]? Roles { get; set; }
    }
}
