using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Identity.Directory;

/// <summary>
/// Sign-in against the bank's Active Directory / LDAP (bind as the person), just-in-time accounts (source "ldap"),
/// group and department mapping, Windows single sign-on name resolution and the scheduled full sync (users,
/// disabled accounts, managers, groups, memberships). Works entirely inside the bank network.
/// </summary>
public sealed class DirectoryService(Db db, SettingsService settings, LdapConnector ldap, AccessService access, AuditService audit, SessionStore sessions,
    SodService sod, ILogger<DirectoryService> log)
    : IDirectoryAuthenticator
{
    private const string DisabledBySync = "در Active Directory غیرفعال است";
    private const string MissingBySync = "در Active Directory پیدا نشد";

    public async Task<bool> Enabled(CancellationToken ct)
    {
        var s = await settings.Get<DirectorySettings>(ct);
        return s.Enabled && !string.IsNullOrWhiteSpace(s.Host);
    }

    public async Task<bool> SsoEnabled(CancellationToken ct)
    {
        var s = await settings.Get<DirectorySettings>(ct);
        return s.Enabled && s.SsoEnabled && !string.IsNullOrWhiteSpace(s.Host);
    }

    private static string[] UserAttributes(DirectorySettings s)
    {
        var a = s.Attributes;
        return new[] { a.Username, a.DisplayName, a.Email, a.Mobile, a.Title, a.Department, a.Manager, a.EmployeeId, a.NationalCode, a.UniqueId, a.MemberOf,
                "cn", "userAccountControl", "userPrincipalName" }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private ILdapSession BindService(DirectorySettings s)
    {
        try { return ldap.Bind(s, s.BindDn ?? "", s.BindPassword ?? ""); }
        catch (LdapBindException e) { throw new LdapUnavailableException($"حساب سرویس دامنه پذیرفته نشد: {e.Message}", e); }
    }

    private static string UserFilter(DirectorySettings s, string username) =>
        $"(&{Wrap(s.UserFilter)}({s.Attributes.Username}={LdapText.Escape(username)}))";

    private static string Wrap(string filter) => string.IsNullOrWhiteSpace(filter) ? "(objectClass=*)" : filter.Trim().StartsWith('(') ? filter.Trim() : $"({filter.Trim()})";

    /// <summary>The user name the person binds with when there is no service account.</summary>
    private static string BindName(DirectorySettings s, string username) =>
        !string.IsNullOrWhiteSpace(s.UpnSuffix) ? $"{username}@{s.UpnSuffix.Trim().TrimStart('@')}"
        : !string.IsNullOrWhiteSpace(s.Domain) ? $"{s.Domain.Trim()}\\{username}" : username;

    private static bool DisabledInDirectory(LdapEntry e) =>
        int.TryParse(e.First("userAccountControl"), out var uac) && (uac & 2) != 0;

    // ------------------------------------------------------------------------------------------ sign-in
    public async Task<Guid?> Authenticate(string username, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) return null;
        var s = await settings.Get<DirectorySettings>(ct);
        if (!s.Enabled) return null;
        username = username.Trim();
        try
        {
            LdapEntry? entry;
            ILdapSession? search = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(s.BindDn))
                {
                    search = BindService(s);
                    entry = search.Search(s.UserBase, UserFilter(s, username), UserAttributes(s), 2).FirstOrDefault();
                    if (entry is null) return null;
                    // the real check: bind as the person
                    using (ldap.Bind(s, entry.Dn, password)) { }
                }
                else
                {
                    search = ldap.Bind(s, BindName(s, username), password);
                    entry = search.Search(s.UserBase, UserFilter(s, username), UserAttributes(s), 2).FirstOrDefault();
                    if (entry is null) return null;
                }
            }
            catch (LdapBindException e)
            {
                log.LogInformation("directory refused {User}: {Reason}", username, e.Reason);
                return null;
            }
            finally { search?.Dispose(); }

            if (DisabledInDirectory(entry))
            {
                await db.Tx(async (c, tx) =>
                {
                    foreach (var off in await c.QueryAsync<Guid>(tx.Cmd("""
                        update iam.users set status = 'disabled', status_reason = @r, status_changed_at = now()
                        where source = 'ldap' and username = @username::citext and status = 'active' returning id
                        """, new { username, r = DisabledBySync }, ct)))
                    {
                        // its sessions end with it (iam.users_end_sessions); cached validations are not served again
                        sessions.Forget(off);
                        await audit.Log(UserContext.System(), "user.disabled", "user", off.ToString(), new { reason = DisabledBySync, source = "ldap", at = "sign-in" }, tx: tx, ct: ct);
                    }
                }, ct);
                return null;
            }
            var existing = await db.Scalar<bool>("select exists(select 1 from iam.users where username = @username::citext and source = 'ldap' and deleted_at is null)", new { username }, ct);
            if (!existing && !s.CreateUsersOnLogin) return null;
            var result = await Upsert(entry, s, ct);
            if (result.Problem is not null) log.LogWarning("directory sign-in of {User} refused: {Problem}", username, result.Problem);
            if (result.Id is { } id)
            {
                await SyncUserGroups(id, entry.All(s.Attributes.MemberOf), s, ct);
                access.InvalidatePrincipals(id);
            }
            return result.Id;
        }
        catch (LdapUnavailableException e)
        {
            log.LogWarning(e, "directory unavailable during sign-in");
            throw ApiException.Unavailable("سرور دامنه (Active Directory) در دسترس نیست؛ کمی بعد دوباره تلاش کنید.", "directory_unavailable");
        }
    }

    /// <summary>"BANK\ali" or "ali@BANK.LOCAL" → the account of a directory user (created from the directory when allowed).</summary>
    public async Task<Guid?> ResolveWindowsUser(string windowsName, CancellationToken ct)
    {
        var s = await settings.Get<DirectorySettings>(ct);
        if (!s.Enabled || !s.SsoEnabled || string.IsNullOrWhiteSpace(windowsName)) return null;
        string user = windowsName.Trim(), domain = "";
        if (user.Contains('\\')) { domain = user[..user.IndexOf('\\')]; user = user[(user.IndexOf('\\') + 1)..]; }
        else if (user.Contains('@')) { domain = user[(user.IndexOf('@') + 1)..]; user = user[..user.IndexOf('@')]; }
        if (domain.Length > 0)
        {
            // fail closed: a name from a domain we cannot recognise is never mapped by its bare user name (a trusted
            // domain's "SUB\a.karimi" is not this bank's a.karimi)
            var known = KnownDomains(s);
            if (known.Count == 0 || !known.Contains(domain))
            {
                log.LogWarning("windows sign-in from unknown domain {Domain} refused", domain);
                return null;
            }
        }
        // only directory accounts: a local account with the same name is never taken over by a Windows identity
        var id = await db.Scalar<Guid?>("select id from iam.users where username = @user::citext and source = 'ldap' and deleted_at is null and status = 'active'", new { user }, ct);
        // without a service account the directory cannot be searched: the known account, as before
        if (string.IsNullOrWhiteSpace(s.BindDn)) return id;
        try
        {
            using var session = BindService(s);
            var entry = session.Search(s.UserBase, UserFilter(s, user), UserAttributes(s), 2).FirstOrDefault();
            if (entry is null) return id;
            if (DisabledInDirectory(entry) || (id is null && !s.CreateUsersOnLogin)) return null;
            // like a password sign-in: refreshes the account, and refuses an account that belonged to another directory object
            var r = await Upsert(entry, s, ct);
            if (r.Id is { } nid)
            {
                await SyncUserGroups(nid, entry.All(s.Attributes.MemberOf), s, ct);
                access.InvalidatePrincipals(nid);
            }
            else if (r.Problem is not null) log.LogWarning("windows sign-in of {User} refused: {Problem}", user, r.Problem);
            return r.Id;
        }
        catch (Exception e) when (e is LdapUnavailableException or LdapBindException)
        {
            log.LogWarning(e, "directory lookup for windows sign-in failed");
            return id;
        }
    }

    /// <summary>
    /// Domain names a Windows identity may carry: the NetBIOS domain and UPN suffix of the settings (and its first
    /// label); with neither set, the DNS domain of the base DN (DC=bank,DC=local → bank.local, bank).
    /// </summary>
    public static HashSet<string> KnownDomains(DirectorySettings s)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? n) { if (!string.IsNullOrWhiteSpace(n)) names.Add(n.Trim().TrimStart('@')); }
        Add(s.Domain);
        Add(s.UpnSuffix);
        Add(s.UpnSuffix?.Trim().TrimStart('@').Split('.')[0]);
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(s.BaseDn))
        {
            var dcs = s.BaseDn.Split(',').Select(p => p.Trim()).Where(p => p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase)).Select(p => p[3..]).ToArray();
            if (dcs.Length > 0) { Add(string.Join('.', dcs)); Add(dcs[0]); }
        }
        return names;
    }

    // ------------------------------------------------------------------------------------------ mapping
    public sealed record MappedUser(string Username, string DisplayName, string? Email, string? Mobile, string? Title, string? Department,
        string? EmployeeNo, string? NationalCode, string ExternalId, string Dn, string? ManagerDn, bool Disabled);

    public static MappedUser? MapEntry(LdapEntry e, DirectorySettings s)
    {
        var a = s.Attributes;
        var username = e.First(a.Username);
        if (username is null || !IdentityText.UsernamePattern().IsMatch(username)) return null;
        var email = e.First(a.Email);
        if (email is not null && !IdentityText.EmailPattern().IsMatch(email)) email = null;
        var mobile = IdentityText.NormalizeMobile(e.First(a.Mobile));
        if (mobile is not null && !IranValidators.Mobile(mobile)) mobile = null;
        var nc = IdentityText.NormalizeNationalCode(e.First(a.NationalCode));
        if (nc is not null && !IranValidators.NationalCode(nc)) nc = null;
        var display = PersianText.Clean(e.First(a.DisplayName) ?? e.First("cn") ?? username);
        var title = e.First(a.Title) is { } t ? PersianText.Clean(t) : null;
        var dept = e.First(a.Department) is { } d ? PersianText.Clean(d) : null;
        return new MappedUser(username, display, email, mobile, title, dept, IdentityText.NormalizeDigits(e.First(a.EmployeeId)), nc,
            e.First(a.UniqueId) ?? e.Dn.ToLowerInvariant(), e.Dn, e.First(a.Manager), DisabledInDirectory(e));
    }

    private sealed class ExistingRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string Source { get; set; } = "";
        public string? ExternalId { get; set; }
        public string DisplayName { get; set; } = "";
        public string? Email { get; set; }
        public string? Mobile { get; set; }
        public string? Title { get; set; }
        public string? EmployeeNo { get; set; }
        public string? NationalCode { get; set; }
        public Guid? OrgUnitId { get; set; }
        public Guid? ManagerId { get; set; }
        public string? DirectoryDn { get; set; }
        public string Status { get; set; } = "";
        public string? StatusReason { get; set; }
        public JsonObject? Attributes { get; set; }
    }

    /// <summary>The DN stands in for the unique id when the directory has none (<see cref="MapEntry"/>); it changes when the object moves.</summary>
    private static bool IsDnId(string externalId) => externalId.Contains('=');

    public enum UpsertKind { Created, Updated, Unchanged, Skipped }
    public sealed record UpsertResult(Guid? Id, UpsertKind Kind, string? Problem = null);

    /// <summary>
    /// The unit with the department's name or code (the shallowest one, the oldest of equally deep ones), for departments
    /// without a mapping. <see cref="UnitsNamedSql"/> answers the same for many departments at once.
    /// </summary>
    internal const string UnitNamedSql = """
        select id from iam.org_units where deleted_at is null and (core.fa_normalize(name) = core.fa_normalize(@department) or code = @department)
        order by cardinality(path), id limit 1
        """;

    /// <summary><see cref="UnitNamedSql"/> for every department of <c>@departments</c> (text[]): rows (department, id).</summary>
    internal const string UnitsNamedSql = """
        with k as (select d, core.fa_normalize(d) as n from unnest(@departments::text[]) d),
             u as (select id, path, core.fa_normalize(name) as n, code from iam.org_units where deleted_at is null),
             m as (select k.d, u.id, u.path from k join u on u.n = k.n
                   union all
                   select k.d, u.id, u.path from k join u on u.code = k.d)
        select distinct on (d) d as department, id from m order by d, cardinality(path), id
        """;

    /// <summary>The explicit mapping of a department (compared as Persian text), if any.</summary>
    internal static DirectoryUnitMapping? MappingOf(DirectorySettings s, string department) =>
        s.UnitMappings.FirstOrDefault(m => PersianText.Normalize(m.Department) == PersianText.Normalize(department));

    /// <summary>
    /// The unit a directory account with <paramref name="department"/> is placed in: its mapping, else the unit with that
    /// name or code, else the default unit; null when departments are not mapped (the account keeps its unit), unless
    /// <paramref name="mapDepartments"/> asks where they would be. <paramref name="unitNamed"/> runs <see cref="UnitNamedSql"/>.
    /// </summary>
    internal static async Task<Guid?> Placement(DirectorySettings s, string? department, Func<string, Task<Guid?>> unitNamed, bool? mapDepartments = null)
    {
        if (!(mapDepartments ?? s.MapDepartments)) return null;
        if (department is not null)
        {
            if (MappingOf(s, department) is { } mapped) return mapped.OrgUnitId;
            if (await unitNamed(department) is { } byName) return byName;
        }
        return s.DefaultUnitId;
    }

    private Task<Guid?> UnitFor(NpgsqlConnection c, NpgsqlTransaction tx, string? department, DirectorySettings s, CancellationToken ct) =>
        Placement(s, department, d => c.ExecuteScalarAsync<Guid?>(tx.Cmd(UnitNamedSql, new { department = d }, ct)));

    /// <summary>
    /// Creates or refreshes the account of a directory entry (a local account with the same name is left alone). What
    /// the separation-of-duties rules read of a person — their name, title, employee number, unit, manager and attributes
    /// (a dynamic group may take them in, a unit's grants reach them) — is held to the rules and never refused: what it
    /// breaks is reported (<see cref="SodService.Reporting"/>).
    /// </summary>
    public async Task<UpsertResult> Upsert(LdapEntry entry, DirectorySettings s, CancellationToken ct)
    {
        var m = MapEntry(entry, s);
        if (m is null) return new(null, UpsertKind.Skipped, $"نام کاربری «{entry.First(s.Attributes.Username)}» در {entry.Dn} معتبر نیست.");
        var result = new UpsertResult(null, UpsertKind.Skipped);
        await sod.Reporting(UserContext.System(), "directory.user_synced", async (c, tx, check) =>
        {
            var cur = (await c.QueryAsync<ExistingRow>(tx.Cmd("""
                select id, username::text as username, source, external_id, display_name, email::text as email, mobile, title, employee_no, national_code,
                       org_unit_id, manager_id, directory_dn, status, status_reason, attributes
                from iam.users where deleted_at is null and ((source = 'ldap' and external_id = @ext) or username = @u::citext)
                order by (external_id = @ext) desc nulls last limit 1
                """, new { ext = m.ExternalId, u = m.Username }, ct))).FirstOrDefault();
            if (cur is not null && cur.Source != "ldap")
            {
                result = new UpsertResult(null, UpsertKind.Skipped, $"حساب محلی «{m.Username}» با همین نام وجود دارد و با دامنه یکی نمی‌شود.");
                return;
            }
            // the name matched an account of another directory object (a former employee's sAMAccountName given to
            // someone new): its groups, roles, grants and tokens must not pass to them, and it is not re-enabled here
            if (cur is not null && cur.ExternalId is { } known && known != m.ExternalId && !IsDnId(known) && !IsDnId(m.ExternalId))
            {
                result = new UpsertResult(null, UpsertKind.Skipped,
                    $"نام کاربری «{m.Username}» پیش‌تر به حساب دامنهٔ دیگری (با شناسهٔ متفاوت) تعلق داشته است؛ مدیر باید دربارهٔ حساب قبلی تصمیم بگیرد (حذف یا تغییر نام) تا این حساب ساخته شود.");
                return;
            }
            // identifiers already used by someone else are not copied
            var emp = m.EmployeeNo is not null && await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where employee_no = @e and deleted_at is null and id is distinct from @id)",
                new { e = m.EmployeeNo, id = cur?.Id }, ct)) ? null : m.EmployeeNo;
            var nc = m.NationalCode is not null && await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where national_code = @n and deleted_at is null and id is distinct from @id)",
                new { n = m.NationalCode, id = cur?.Id }, ct)) ? null : m.NationalCode;
            var unit = await UnitFor(c, tx, m.Department, s, ct) ?? cur?.OrgUnitId;
            var manager = m.ManagerDn is null ? null : await c.ExecuteScalarAsync<Guid?>(tx.Cmd(
                "select id from iam.users where lower(directory_dn) = lower(@dn) and deleted_at is null limit 1", new { dn = m.ManagerDn }, ct));
            var profile = new UserProfile(m.Username, m.DisplayName, m.Email, m.Mobile, nc ?? cur?.NationalCode, emp ?? cur?.EmployeeNo, m.Title);
            var attrs = UserService.MergeAttributes(cur?.Attributes, profile, m.Department);
            var status = m.Disabled ? "disabled" : cur is null ? "active"
                : cur.Status == "disabled" && cur.StatusReason is DisabledBySync or MissingBySync ? "active" : cur.Status;
            var reason = m.Disabled ? DisabledBySync : status == cur?.Status ? cur?.StatusReason : null;

            if (cur is null)
            {
                var id = Uuid7.New();
                // someone new holds nothing before: what their unit, manager and attributes give them is gained
                check.Include([id]);
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.users (id, username, display_name, email, mobile, national_code, employee_no, title, org_unit_id, manager_id, source,
                      external_id, directory_dn, status, status_reason, status_changed_at, attributes, last_synced_at)
                    values (@id, @Username, @DisplayName, @Email, @Mobile, @NationalCode, @EmployeeNo, @Title, @unit, @manager, 'ldap',
                      @ext, @dn, @status, @reason, now(), @attrs, now())
                    """, new
                {
                    id, profile.Username, profile.DisplayName, profile.Email, profile.Mobile, profile.NationalCode, profile.EmployeeNo, profile.Title,
                    unit, manager, ext = m.ExternalId, dn = m.Dn, status, reason, attrs = new Jsonb(attrs),
                }, ct));
                await audit.Log(UserContext.System(), "user.created", "user", id.ToString(), new { profile.Username, source = "ldap", dn = m.Dn }, tx: tx, ct: ct);
                result = new UpsertResult(id, UpsertKind.Created);
                return;
            }
            var changed = cur.Username != profile.Username || cur.DisplayName != profile.DisplayName || cur.Email != profile.Email || cur.Mobile != profile.Mobile
                || cur.Title != profile.Title || cur.EmployeeNo != profile.EmployeeNo || cur.NationalCode != profile.NationalCode || cur.OrgUnitId != unit
                || !string.Equals(cur.DirectoryDn, m.Dn, StringComparison.OrdinalIgnoreCase) || cur.ExternalId != m.ExternalId || cur.Status != status
                || !JsonNode.DeepEquals(cur.Attributes ?? new JsonObject(), attrs);
            // what the rules read of a person (PrincipalSet.RuleContext); the status is not among it (a disabled account
            // keeps what it holds, SodHoldings)
            if (cur.Username != profile.Username || cur.Title != profile.Title || cur.EmployeeNo != profile.EmployeeNo || cur.OrgUnitId != unit
                || (manager is { } boss && boss != cur.ManagerId) || !JsonNode.DeepEquals(cur.Attributes ?? new JsonObject(), attrs))
                await check.Before([cur.Id], ct);
            await c.ExecuteAsync(tx.Cmd("""
                update iam.users set username = @Username, display_name = @DisplayName, email = @Email, mobile = @Mobile, national_code = @NationalCode,
                  employee_no = @EmployeeNo, title = @Title, org_unit_id = @unit, manager_id = coalesce(@manager, manager_id), external_id = @ext,
                  directory_dn = @dn, attributes = @attrs, last_synced_at = now(),
                  status = @status, status_reason = @reason, status_changed_at = case when status <> @status then now() else status_changed_at end,
                  updated_at = case when @changed then now() else updated_at end
                where id = @id
                """, new
            {
                id = cur.Id, profile.Username, profile.DisplayName, profile.Email, profile.Mobile, profile.NationalCode, profile.EmployeeNo, profile.Title,
                unit, manager, ext = m.ExternalId, dn = m.Dn, attrs = new Jsonb(attrs), status, reason, changed,
            }, ct));
            // what a session carries (an account disabled here also loses its sessions: iam.users_end_sessions)
            if (cur.Status != status || cur.Username != profile.Username || cur.DisplayName != profile.DisplayName || cur.OrgUnitId != unit)
                sessions.Forget(cur.Id);
            if (cur.Status != status)
                await audit.Log(UserContext.System(), status == "active" ? "user.enabled" : "user.disabled", "user", cur.Id.ToString(), new { reason, source = "ldap" }, tx: tx, ct: ct);
            result = new UpsertResult(cur.Id, changed ? UpsertKind.Updated : UpsertKind.Unchanged);
        }, ct);
        return result;
    }

    /// <summary>
    /// Directory-managed memberships of one person (imported directory groups and mapped local groups) follow memberOf,
    /// held to the separation-of-duties rules and never refused: a membership gained, or one lost that a deny may have
    /// come through, is reported (<see cref="SodService.Reporting"/>).
    /// </summary>
    public async Task SyncUserGroups(Guid userId, IReadOnlyCollection<string> memberOf, DirectorySettings s, CancellationToken ct)
    {
        var dns = memberOf.Select(d => d.ToLowerInvariant()).ToHashSet();
        var cns = memberOf.Select(d => LdapText.CommonName(d)?.ToLowerInvariant()).Where(x => x is not null).ToHashSet();
        await sod.Reporting(UserContext.System(), "directory.memberships_synced", async (c, tx, check) =>
        {
            var managed = new HashSet<Guid>();
            var desired = new HashSet<Guid>();
            foreach (var (gid, dn) in await c.QueryAsync<(Guid, string)>(tx.Cmd("select id, lower(directory_dn) from iam.groups where kind = 'ldap' and deleted_at is null and directory_dn is not null", null, ct)))
            {
                managed.Add(gid);
                if (dns.Contains(dn)) desired.Add(gid);
            }
            foreach (var map in s.GroupMappings.Where(x => !string.IsNullOrWhiteSpace(x.DirectoryGroup)))
            {
                managed.Add(map.GroupId);
                var key = map.DirectoryGroup.Trim().ToLowerInvariant();
                if (key.Contains('=') ? dns.Contains(key) : cns.Contains(key)) desired.Add(map.GroupId);
            }
            if (managed.Count == 0) return;
            // one membership per group and person: one added by hand stays as it is
            var memberships = (await c.QueryAsync<(Guid Group, string Source)>(tx.Cmd("select group_id, source from iam.group_members where user_id = @userId", new { userId }, ct))).ToList();
            var current = memberships.Where(x => x.Source == "ldap").Select(x => x.Group).ToHashSet();
            var add = desired.Except(memberships.Select(x => x.Group)).ToArray();
            var stale = current.Where(g => managed.Contains(g) && !desired.Contains(g)).ToArray();
            if (add.Length == 0 && stale.Length == 0) return;
            await check.Before([userId], ct);
            // memberships can carry any grant (a mapped local group may hold system rights): audited like manual ones
            foreach (var g in add)
                if (await c.ExecuteAsync(tx.Cmd("""
                        insert into iam.group_members (group_id, user_id, source) select @g, @userId, 'ldap'
                        where exists(select 1 from iam.groups where id = @g and deleted_at is null) on conflict do nothing
                        """, new { g, userId }, ct)) > 0)
                    await audit.Log(UserContext.System(), "group.members_added", "group", g.ToString(), new { users = new[] { userId }, source = "ldap" }, tx: tx, ct: ct);
            if (stale.Length > 0)
            {
                await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where user_id = @userId and source = 'ldap' and group_id = any(@stale)", new { userId, stale }, ct));
                foreach (var g in stale)
                    await audit.Log(UserContext.System(), "group.member_removed", "group", g.ToString(), new { user = userId, source = "ldap" }, tx: tx, ct: ct);
            }
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ full sync
    public async Task<JsonObject> Sync(string trigger, Guid? by, CancellationToken ct)
    {
        var s = await settings.Get<DirectorySettings>(ct);
        if (!s.Enabled || string.IsNullOrWhiteSpace(s.Host)) throw ApiException.BadRequest("اتصال به Active Directory فعال نیست.");
        var runId = Uuid7.New();
        await db.Exec("insert into iam.directory_sync_runs (id, trigger, triggered_by) values (@runId, @trigger, @by)", new { runId, trigger, by }, ct);
        var sw = Stopwatch.StartNew();
        var stats = new JsonObject();
        var problems = new JsonArray();
        try
        {
            using var session = BindService(s);
            int created = 0, updated = 0, unchanged = 0, skipped = 0;
            var seen = new HashSet<string>();
            var dnToUser = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            var managers = new List<(Guid User, string ManagerDn)>();
            foreach (var e in session.Search(s.UserBase, Wrap(s.UserFilter), UserAttributes(s)))
            {
                ct.ThrowIfCancellationRequested();
                UpsertResult r;
                try { r = await Upsert(e, s, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    r = new(null, UpsertKind.Skipped, $"{e.Dn}: {ex.Message}");
                }
                switch (r.Kind)
                {
                    case UpsertKind.Created: created++; break;
                    case UpsertKind.Updated: updated++; break;
                    case UpsertKind.Unchanged: unchanged++; break;
                    default:
                        skipped++;
                        if (r.Problem is not null && problems.Count < 50) problems.Add(r.Problem);
                        break;
                }
                if (r.Id is { } id)
                {
                    seen.Add(MapEntry(e, s)!.ExternalId);
                    dnToUser[e.Dn] = id;
                    if (e.First(s.Attributes.Manager) is { } mdn) managers.Add((id, mdn));
                }
            }
            stats["users"] = new JsonObject { ["found"] = seen.Count + skipped, ["created"] = created, ["updated"] = updated, ["unchanged"] = unchanged, ["skipped"] = skipped };

            // accounts that left the directory
            var disabled = 0;
            if (s.DisableMissingUsers)
            {
                var ldapActive = await db.Scalar<int>("select count(*) from iam.users where source = 'ldap' and deleted_at is null and status = 'active'", ct: ct);
                var missing = await db.Scalar<int>("select count(*) from iam.users where source = 'ldap' and deleted_at is null and status = 'active' and (external_id is null or external_id <> all(@seen))",
                    new { seen = seen.ToArray() }, ct);
                if (seen.Count == 0) problems.Add("جستجوی دامنه هیچ کاربری برنگرداند؛ برای پیشگیری از خطا هیچ حسابی غیرفعال نشد.");
                else if (missing > 10 && missing > ldapActive / 2) problems.Add($"{PersianText.ToPersianDigits(missing.ToString())} حساب (بیش از نیمی از حساب‌های دامنه) پیدا نشدند؛ احتمال خطای پیکربندی هست و حسابی غیرفعال نشد.");
                else if (missing > 0)
                {
                    var ids = (await db.Query<Guid>("""
                        update iam.users set status = 'disabled', status_reason = @r, status_changed_at = now()
                        where source = 'ldap' and deleted_at is null and status = 'active' and (external_id is null or external_id <> all(@seen))
                        returning id
                        """, new { seen = seen.ToArray(), r = MissingBySync }, ct)).ToList();
                    disabled = ids.Count;
                    // their sessions ended with the update (iam.users_end_sessions); cached validations are not served again
                    foreach (var id in ids) sessions.Forget(id);
                    foreach (var id in ids) await audit.Log(UserContext.System(), "user.disabled", "user", id.ToString(), new { reason = MissingBySync, source = "ldap" }, ct: ct);
                }
            }
            stats["disabled"] = disabled;

            // managers (second pass: everyone exists now), in one change held to the separation-of-duties rules (a dynamic
            // group may read a person's manager) and reported, never refused
            var bosses = new List<(Guid User, Guid Manager)>();
            foreach (var (user, mdn) in managers)
            {
                var mgr = dnToUser.TryGetValue(mdn, out var mid) ? mid
                    : await db.Scalar<Guid?>("select id from iam.users where lower(directory_dn) = lower(@mdn) and deleted_at is null limit 1", new { mdn }, ct) ?? Guid.Empty;
                if (mgr == Guid.Empty || mgr == user) continue;
                bosses.Add((user, mgr));
            }
            var managersSet = 0;
            if (bosses.Count > 0)
                await sod.Reporting(UserContext.System(), "directory.managers_synced", async (c, tx, check) =>
                {
                    var users = bosses.Select(b => b.User).ToArray();
                    var mgrs = bosses.Select(b => b.Manager).ToArray();
                    var changing = (await c.QueryAsync<Guid>(tx.Cmd("""
                        select u.id from iam.users u join unnest(@users, @mgrs) as t(id, mgr) on t.id = u.id where u.manager_id is distinct from t.mgr
                        """, new { users, mgrs }, ct))).ToArray();
                    if (changing.Length == 0) return;
                    await check.Before(changing, ct);
                    managersSet = await c.ExecuteAsync(tx.Cmd("""
                        update iam.users u set manager_id = t.mgr from unnest(@users, @mgrs) as t(id, mgr)
                        where u.id = t.id and u.manager_id is distinct from t.mgr
                        """, new { users, mgrs }, ct));
                }, ct);
            stats["managers"] = managersSet;

            stats["groups"] = await SyncGroups(session, s, dnToUser, problems, ct);
        }
        catch (Exception e) when (e is LdapUnavailableException or LdapBindException)
        {
            await db.Exec("update iam.directory_sync_runs set status = 'failed', finished_at = now(), error = @e, stats = @stats where id = @runId",
                new { runId, e = e.Message, stats = new Jsonb(stats) }, ct);
            throw ApiException.Unavailable(e.Message, "directory_unavailable");
        }
        stats["problems"] = problems;
        stats["ms"] = sw.ElapsedMilliseconds;
        await db.Exec("update iam.directory_sync_runs set status = 'ok', finished_at = now(), stats = @stats where id = @runId", new { runId, stats = new Jsonb(stats) }, ct);
        await audit.Log(UserContext.System(), "directory.synced", "directory", runId.ToString(), new { trigger, by, stats }, ct: ct);
        access.InvalidatePrincipals();
        return stats;
    }

    /// <summary>The people of groups and of the groups nested in them, enabled or not (unexpired memberships).</summary>
    private const string PeopleUnderSql = """
        with recursive sub(id) as (select unnest(@groups::uuid[]) union select gg.child_id from iam.group_groups gg join sub on gg.parent_id = sub.id)
        select distinct gm.user_id from iam.group_members gm join sub on sub.id = gm.group_id
        where gm.expires_at is null or gm.expires_at > now()
        """;

    private async Task<JsonObject> SyncGroups(ILdapSession session, DirectorySettings s, Dictionary<string, Guid> dnToUser, JsonArray problems, CancellationToken ct)
    {
        var a = s.Attributes;
        var result = new JsonObject();
        async Task<HashSet<Guid>> UsersOf(IEnumerable<string> memberDns)
        {
            var set = new HashSet<Guid>();
            var unknown = new List<string>();
            foreach (var dn in memberDns)
                if (dnToUser.TryGetValue(dn, out var u)) set.Add(u); else unknown.Add(dn.ToLowerInvariant());
            if (unknown.Count > 0)
                foreach (var u in await db.Query<Guid>("select id from iam.users where lower(directory_dn) = any(@unknown) and deleted_at is null", new { unknown = unknown.ToArray() }, ct))
                    set.Add(u);
            return set;
        }
        async Task<(int Added, int Removed)> ReplaceMembers(Guid groupId, HashSet<Guid> users)
        {
            var current = (await db.Query<Guid>("select user_id from iam.group_members where group_id = @groupId and source = 'ldap'", new { groupId }, ct)).ToHashSet();
            var add = users.Except(current).ToArray();
            var remove = current.Except(users).ToArray();
            if (add.Length == 0 && remove.Length == 0) return (0, 0);
            await sod.Reporting(UserContext.System(), "directory.group_members_synced", async (c, tx, check) =>
            {
                // separation of duties: who joins the group (and the groups above it), and who leaves it, since a deny it
                // carried may have withheld a level
                await check.Before([.. add, .. remove], ct);
                if (add.Length > 0)
                {
                    var added = (await c.QueryAsync<Guid>(tx.Cmd("""
                        insert into iam.group_members (group_id, user_id, source) select @groupId, u, 'ldap' from unnest(@add) u
                        on conflict (group_id, user_id) do nothing returning user_id
                        """, new { groupId, add }, ct))).ToArray();
                    if (added.Length > 0)
                        await audit.Log(UserContext.System(), "group.members_added", "group", groupId.ToString(), new { users = added, source = "ldap" }, tx: tx, ct: ct);
                }
                if (remove.Length > 0)
                {
                    await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where group_id = @groupId and source = 'ldap' and user_id = any(@remove)", new { groupId, remove }, ct));
                    await audit.Log(UserContext.System(), "group.member_removed", "group", groupId.ToString(), new { users = remove, source = "ldap" }, tx: tx, ct: ct);
                }
            }, ct);
            return (add.Length, remove.Length);
        }

        // the groups nested in a directory group follow the directory: the people of a child that joins it (or leaves it)
        // join (or leave) it and the groups above it
        async Task Nest(Guid gid, HashSet<Guid> children, string dn)
        {
            var current = (await db.Query<Guid>("select child_id from iam.group_groups where parent_id = @gid", new { gid }, ct)).ToHashSet();
            var gone = current.Except(children).ToArray();
            var fresh = children.Except(current).ToArray();
            if (gone.Length == 0 && fresh.Length == 0) return;
            await sod.Reporting(UserContext.System(), "directory.group_nesting_synced", async (c, tx, check) =>
            {
                // directory nesting can be cyclic; Raval's cannot (taking children out of this group makes no path back to it)
                var nest = new List<Guid>();
                foreach (var child in fresh)
                    if (await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                            with recursive d(id) as (select @child::uuid union select gg.child_id from iam.group_groups gg join d on gg.parent_id = d.id)
                            select exists(select 1 from d where id = @gid)
                            """, new { child, gid }, ct)))
                        problems.Add($"حلقه در عضویت گروه‌های دامنه نادیده گرفته شد: {dn}");
                    else nest.Add(child);
                if (gone.Length == 0 && nest.Count == 0) return;
                await check.Before([.. await c.QueryAsync<Guid>(tx.Cmd(PeopleUnderSql, new { groups = gone.Concat(nest).ToArray() }, ct))], ct);
                await c.ExecuteAsync(tx.Cmd("delete from iam.group_groups where parent_id = @gid and child_id = any(@gone)", new { gid, gone }, ct));
                foreach (var child in nest)
                    await c.ExecuteAsync(tx.Cmd("insert into iam.group_groups (parent_id, child_id) values (@gid, @child) on conflict do nothing", new { gid, child }, ct));
            }, ct);
        }

        int added = 0, removed = 0;
        if (s.ImportGroups)
        {
            var entries = session.Search(s.GroupBase, Wrap(s.GroupFilter), new[] { a.GroupName, a.GroupMember, a.UniqueId, "description", "cn" }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()).ToList();
            var dnToGroup = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            int created = 0, renamed = 0;
            foreach (var e in entries)
            {
                var ext = e.First(a.UniqueId) ?? e.Dn.ToLowerInvariant();
                var name = PersianText.Clean(e.First(a.GroupName) ?? LdapText.CommonName(e.Dn) ?? e.Dn);
                var existing = await db.One<(Guid Id, string Name)>("select id, name from iam.groups where kind = 'ldap' and external_id = @ext and deleted_at is null", new { ext }, ct);
                // a local group may already use the name: the directory group gets a suffix
                var finalName = await db.Scalar<bool>("select exists(select 1 from iam.groups where name = @name and deleted_at is null and id is distinct from @id)", new { name, id = existing.Id == Guid.Empty ? (Guid?)null : existing.Id }, ct)
                    ? $"{name} (دامنه)" : name;
                if (existing.Id == Guid.Empty)
                {
                    var id = Uuid7.New();
                    await db.Exec("""
                        insert into iam.groups (id, name, description, kind, external_id, directory_dn, last_synced_at, updated_at)
                        values (@id, @finalName, @d, 'ldap', @ext, @dn, now(), now())
                        """, new { id, finalName, d = e.First("description"), ext, dn = e.Dn }, ct);
                    dnToGroup[e.Dn] = id;
                    created++;
                }
                else
                {
                    if (existing.Name != finalName) renamed++;
                    await db.Exec("update iam.groups set name = @finalName, directory_dn = @dn, last_synced_at = now() where id = @id", new { id = existing.Id, finalName, dn = e.Dn }, ct);
                    dnToGroup[e.Dn] = existing.Id;
                }
            }
            // memberships and nesting
            foreach (var e in entries)
            {
                var gid = dnToGroup[e.Dn];
                var members = e.All(a.GroupMember);
                var (ad, rm) = await ReplaceMembers(gid, await UsersOf(members.Where(m => !dnToGroup.ContainsKey(m))));
                added += ad; removed += rm;
                var children = members.Where(dnToGroup.ContainsKey).Select(m => dnToGroup[m]).Where(c => c != gid).ToHashSet();
                await Nest(gid, children, e.Dn);
            }
            var gone = 0;
            if (entries.Count > 0)
            {
                var ids = (await db.Query<Guid>("select id from iam.groups where kind = 'ldap' and deleted_at is null and id <> all(@keep)",
                    new { keep = dnToGroup.Values.ToArray() }, ct)).ToArray();
                if (ids.Length > 0)
                    await sod.Reporting(UserContext.System(), "directory.groups_removed", async (c, tx, check) =>
                    {
                        // separation of duties: their people (and those of the groups nested in them) leave them and the groups
                        // above them, and what a deny on one withheld comes back
                        await check.Before([.. await c.QueryAsync<Guid>(tx.Cmd(PeopleUnderSql, new { groups = ids }, ct))], ct);
                        gone = await c.ExecuteAsync(tx.Cmd("update iam.groups set deleted_at = now() where id = any(@ids) and deleted_at is null", new { ids }, ct));
                        await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where group_id = any(@ids)", new { ids }, ct));
                        await c.ExecuteAsync(tx.Cmd("delete from iam.group_groups where parent_id = any(@ids) or child_id = any(@ids)", new { ids }, ct));
                    }, ct);
            }
            result["imported"] = new JsonObject { ["found"] = entries.Count, ["created"] = created, ["renamed"] = renamed, ["removed"] = gone };
        }

        var mapped = 0;
        foreach (var map in s.GroupMappings.Where(x => !string.IsNullOrWhiteSpace(x.DirectoryGroup)))
        {
            var key = map.DirectoryGroup.Trim();
            var exists = await db.Scalar<bool>("select exists(select 1 from iam.groups where id = @id and deleted_at is null and kind = 'local')", new { id = map.GroupId }, ct);
            if (!exists) { problems.Add($"گروه مقصد نگاشت «{key}» پیدا نشد یا محلی نیست."); continue; }
            var filter = key.Contains('=')
                ? $"(&{Wrap(s.GroupFilter)}(distinguishedName={LdapText.Escape(key)}))"
                : $"(&{Wrap(s.GroupFilter)}({a.GroupName}={LdapText.Escape(key)}))";
            var entry = session.Search(s.GroupBase, filter, [a.GroupMember, a.GroupName], 1).FirstOrDefault();
            if (entry is null) { problems.Add($"گروه «{key}» در دامنه پیدا نشد."); continue; }
            var (ad, rm) = await ReplaceMembers(map.GroupId, await UsersOf(entry.All(a.GroupMember)));
            added += ad; removed += rm;
            mapped++;
        }
        result["mapped"] = mapped;
        result["membershipsAdded"] = added;
        result["membershipsRemoved"] = removed;
        return result;
    }

    // ------------------------------------------------------------------------------------------ diagnostics
    /// <summary>
    /// Tries the settings of the form (saved or not): which domain controller answers the service account, and samples of
    /// users, groups and one person. A connection that is not protected (<see cref="DirectorySettings.IsInsecure"/>) is
    /// not even tried until it is acknowledged as a test lab's: the test sends the service account's password as a
    /// sign-in would.
    /// </summary>
    public async Task<object> Test(DirectorySettings s, string? username, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (s.Security == "none") warnings.Add("گذرواژه‌ها بدون رمزنگاری از شبکه عبور می‌کنند؛ LDAPS یا StartTLS را فعال کنید.");
        if (!s.ValidateCertificate) warnings.Add("بررسی گواهی سرور خاموش است؛ فقط در محیط آزمایشی.");
        if (string.IsNullOrWhiteSpace(s.BaseDn) && string.IsNullOrWhiteSpace(s.UserBaseDn)) warnings.Add("مسیر پایهٔ جستجو (Base DN) تنظیم نشده است.");
        static TestStep Step(string name, bool ok, long ms, string? message) => new(name, ok, ms, message);
        var steps = new List<TestStep>();
        const string connect = "اتصال و احراز هویت حساب سرویس";
        if (s.IsInsecure() && !s.AllowInsecureConnection)
        {
            steps.Add(Step(connect, false, 0, "اتصال ناامن آزموده نشد: LDAPS یا StartTLS با بررسی گواهی را برگزینید، یا برای محیط آزمایشی ناامن بودن اتصال را صریحاً بپذیرید."));
            return new { ok = false, steps, warnings, users = Array.Empty<object>(), groups = Array.Empty<object>() };
        }
        var sw = Stopwatch.StartNew();
        ILdapSession? session = null;
        try
        {
            LdapServer answered;
            if (string.IsNullOrWhiteSpace(s.BindDn)) session = ldap.Bind(s, "", "", out answered);
            else
                try { session = ldap.Bind(s, s.BindDn, s.BindPassword ?? "", out answered); }
                catch (LdapBindException e) { throw new LdapUnavailableException($"حساب سرویس دامنه پذیرفته نشد: {e.Message}", e); }
            steps.Add(Step(connect, true, sw.ElapsedMilliseconds, $"{answered} — {(string.IsNullOrWhiteSpace(s.BindDn) ? "اتصال ناشناس" : s.BindDn)}"));
            foreach (var (server, _, reason) in ldap.Failing(s))
                warnings.Add($"سرور {server} در دقیقهٔ گذشته پاسخ نداد ({reason})؛ تا دوباره پاسخ دهد، پس از سرورهای دیگر پرسیده می‌شود.");
        }
        catch (Exception e) when (e is LdapBindException or LdapUnavailableException)
        {
            steps.Add(Step(connect, false, sw.ElapsedMilliseconds, e.Message));
            return new { ok = false, steps, warnings, users = Array.Empty<object>(), groups = Array.Empty<object>() };
        }
        using (session)
        {
            var users = new List<object>();
            sw.Restart();
            try
            {
                foreach (var e in session.Search(s.UserBase, Wrap(s.UserFilter), UserAttributes(s), 10))
                    users.Add(Describe(e, s));
                steps.Add(Step("جستجوی کاربران", users.Count > 0, sw.ElapsedMilliseconds, users.Count > 0 ? null : "هیچ کاربری با این فیلتر پیدا نشد."));
            }
            catch (LdapUnavailableException e) { steps.Add(Step("جستجوی کاربران", false, sw.ElapsedMilliseconds, e.Message)); }

            var groups = new List<object>();
            if (s.ImportGroups || s.GroupMappings.Count > 0)
            {
                sw.Restart();
                try
                {
                    foreach (var e in session.Search(s.GroupBase, Wrap(s.GroupFilter), [s.Attributes.GroupName, s.Attributes.GroupMember], 10))
                        groups.Add(new { dn = e.Dn, name = e.First(s.Attributes.GroupName) ?? LdapText.CommonName(e.Dn), members = e.All(s.Attributes.GroupMember).Length });
                    steps.Add(Step("جستجوی گروه‌ها", groups.Count > 0, sw.ElapsedMilliseconds, groups.Count > 0 ? null : "هیچ گروهی با این فیلتر پیدا نشد."));
                }
                catch (LdapUnavailableException e) { steps.Add(Step("جستجوی گروه‌ها", false, sw.ElapsedMilliseconds, e.Message)); }
            }

            object? person = null;
            if (!string.IsNullOrWhiteSpace(username))
            {
                sw.Restart();
                try
                {
                    var e = session.Search(s.UserBase, UserFilter(s, username.Trim()), UserAttributes(s), 2).FirstOrDefault();
                    person = e is null ? null : Describe(e, s);
                    steps.Add(Step($"یافتن «{username}»", e is not null, sw.ElapsedMilliseconds, e is null ? "این کاربر پیدا نشد." : null));
                }
                catch (LdapUnavailableException e) { steps.Add(Step($"یافتن «{username}»", false, sw.ElapsedMilliseconds, e.Message)); }
            }
            return new { ok = steps.All(x => x.Ok), steps, warnings, users, groups, person };
        }
    }

    private static object Describe(LdapEntry e, DirectorySettings s)
    {
        var m = MapEntry(e, s);
        return new
        {
            dn = e.Dn,
            valid = m is not null,
            username = m?.Username ?? e.First(s.Attributes.Username),
            displayName = m?.DisplayName,
            email = m?.Email,
            mobile = m?.Mobile,
            title = m?.Title,
            department = m?.Department,
            employeeNo = m?.EmployeeNo,
            manager = LdapText.CommonName(m?.ManagerDn),
            disabled = m?.Disabled ?? false,
            memberOf = e.All(s.Attributes.MemberOf).Select(LdapText.CommonName).Take(30),
        };
    }

    // ------------------------------------------------------------------------------------------ endpoints
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/directory", "identity");
        g.MapGet("/status", async (UserContext who, AccessService access, Db db, SettingsService settings, LdapConnector ldap, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var s = await settings.Get<DirectorySettings>(ct);
            return Results.Ok(new
            {
                enabled = s.Enabled && !string.IsNullOrWhiteSpace(s.Host),
                s.SyncEnabled,
                s.SsoEnabled,
                // not protected (plain LDAP or no certificate check): acknowledged as a test lab's, or stored before the rule
                insecure = s.IsInsecure(),
                insecureAcknowledged = s.IsInsecure() && s.AllowInsecureConnection,
                servers = s.Servers().Select(x => x.ToString()),
                failing = ldap.Failing(s).Select(f => new { server = f.Server.ToString(), at = f.At, reason = f.Reason }),
                users = await db.Scalar<long>("select count(*) from iam.users where source = 'ldap' and deleted_at is null", ct: ct),
                activeUsers = await db.Scalar<long>("select count(*) from iam.users where source = 'ldap' and deleted_at is null and status = 'active'", ct: ct),
                groups = await db.Scalar<long>("select count(*) from iam.groups where kind = 'ldap' and deleted_at is null", ct: ct),
                lastRun = await db.Row("select id, started_at, finished_at, status, trigger, stats, error from iam.directory_sync_runs order by started_at desc, id desc limit 1", ct: ct),
            });
        });
        g.MapGet("/runs", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            return Results.Ok(await db.Rows("""
                select r.id, r.started_at, r.finished_at, r.status, r.trigger, r.stats, r.error, u.display_name as triggered_by_name
                from iam.directory_sync_runs r left join iam.users u on u.id = r.triggered_by order by r.started_at desc, r.id desc limit 50
                """, ct: ct));
        });
        // tests the settings in the form (not yet saved); a masked secret means "the stored one"
        g.MapPost("/test", async (DirectoryTestInput input, UserContext who, AccessService access, SettingsService settings, DirectoryService dir, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var stored = await settings.Get<DirectorySettings>(ct);
            var s = input.Settings ?? stored;
            if (s.BindPassword == SettingsService.Mask) s.BindPassword = stored.BindPassword;
            return Results.Ok(await dir.Test(s, input.Username, ct));
        });
        g.MapPost("/sync", async (UserContext who, AccessService access, JobQueue queue, AuditService audit, DirectoryService dir, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            if (!await dir.Enabled(ct)) throw ApiException.BadRequest("اتصال به Active Directory فعال نیست.");
            var job = await queue.Enqueue(Lanes.System, DirectorySyncJob.KindName, new { manual = true, by = who.Id },
                new EnqueueOptions(Priority: 5, OwnerId: who.Id, DedupeKey: "directory-sync-manual", MaxAttempts: 1), ct: ct);
            await audit.Log(who, "directory.sync_requested", "directory", job.ToString(), ct: ct);
            return Results.Ok(new { jobId = job });
        });
    }
}

public sealed record DirectoryTestInput(DirectorySettings? Settings, string? Username);
public sealed record TestStep(string Name, bool Ok, long Ms, string? Message);

/// <summary>Scheduled (every 15 minutes it checks whether the configured interval has passed) and manual directory sync.</summary>
public sealed class DirectorySyncJob(DirectoryService directory, SettingsService settings, Db db) : IJobHandler
{
    public const string KindName = "identity.directory_sync";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var manual = job.Get("manual", false);
        var s = await settings.Get<DirectorySettings>(ct);
        if (!s.Enabled || string.IsNullOrWhiteSpace(s.Host)) return JobOutcome.Done(new JsonObject { ["skipped"] = "disabled" });
        if (!manual)
        {
            if (!s.SyncEnabled) return JobOutcome.Done(new JsonObject { ["skipped"] = "sync off" });
            var last = await db.Scalar<DateTime?>("select max(started_at) from iam.directory_sync_runs where status in ('ok', 'running')", ct: ct);
            if (last is { } l && l.AddMinutes(Math.Max(15, s.SyncIntervalMinutes)) > DateTime.UtcNow) return JobOutcome.Done(new JsonObject { ["skipped"] = "not due" });
        }
        try
        {
            var stats = await directory.Sync(manual ? "manual" : "scheduled", job.Get<Guid?>("by", null), ct);
            return JobOutcome.Done(stats);
        }
        catch (ApiException e) { return JobOutcome.Fail(e.Message); }
    }
}
