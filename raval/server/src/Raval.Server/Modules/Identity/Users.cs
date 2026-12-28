using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

public sealed record UserInput
{
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
    public string? Email { get; init; }
    public string? Mobile { get; init; }
    public string? NationalCode { get; init; }
    public string? EmployeeNo { get; init; }
    public string? Title { get; init; }
    public Guid? OrgUnitId { get; init; }
    public Guid? ManagerId { get; init; }
    /// <summary>ABAC attributes; null keeps the stored ones (update).</summary>
    public JsonObject? Attributes { get; init; }
    /// <summary>local | ldap (create only).</summary>
    public string? Source { get; init; }
    /// <summary>Service account: API tokens only, no interactive sign-in (create only).</summary>
    public bool? IsService { get; init; }
    public bool? IsSystemAdmin { get; init; }
    /// <summary>Create: an initial password; empty = a temporary one is generated (local accounts).</summary>
    public string? Password { get; init; }
    public bool? MustChangePassword { get; init; }
}

public sealed record StatusInput(string? Reason);
public sealed record PasswordResetInput(string? Password, bool? MustChange);
public sealed record AttributesInput(JsonObject? Attributes);

/// <summary>Normalised profile values after validation.</summary>
public sealed record UserProfile(string Username, string DisplayName, string? Email, string? Mobile, string? NationalCode, string? EmployeeNo, string? Title);

/// <summary>
/// People (iam.users): local and directory accounts, service accounts, status, credentials, ABAC attributes,
/// manager and org unit. Every change is audited; membership-relevant changes invalidate the access caches.
/// </summary>
public sealed class UserService(Db db, AccessService access, AuditService audit, SettingsService settings, SessionStore sessions, Notifier notifier, SodService sod)
{
    /// <summary>Attribute keys mirrored from the profile so ABAC conditions and dynamic groups can use them (user.attributes.title …).</summary>
    public static readonly string[] ProfileAttributes = ["title", "employeeNo", "department"];

    // ------------------------------------------------------------------------------------------ validation
    public static Dictionary<string, string[]> Validate(UserInput i, out UserProfile profile)
    {
        var errors = new Dictionary<string, List<string>>();
        void Add(string k, string m) { if (!errors.TryGetValue(k, out var l)) errors[k] = l = []; l.Add(m); }

        var username = IdentityText.Trim(i.Username) ?? "";
        if (username.Length == 0) Add("username", "نام کاربری لازم است.");
        else if (!IdentityText.UsernamePattern().IsMatch(username)) Add("username", "نام کاربری فقط حرف و عدد لاتین و . _ - @ دارد (۲ تا ۶۴ نویسه).");
        var display = PersianText.Clean(i.DisplayName);
        if (display.Length == 0) Add("displayName", "نام نمایشی لازم است.");
        else if (display.Length > 200) Add("displayName", "نام نمایشی بیش از حد بلند است.");
        var email = IdentityText.Trim(i.Email);
        if (email is not null && !IdentityText.EmailPattern().IsMatch(email)) Add("email", "نشانی ایمیل درست نیست.");
        var mobile = IdentityText.NormalizeMobile(i.Mobile);
        if (mobile is not null && !IranValidators.Mobile(mobile)) Add("mobile", "شمارهٔ همراه درست نیست (مثل ۰۹۱۲۱۲۳۴۵۶۷).");
        var nc = IdentityText.NormalizeNationalCode(i.NationalCode);
        if (nc is not null && !IranValidators.NationalCode(nc)) Add("nationalCode", "کد ملی معتبر نیست.");
        var emp = IdentityText.NormalizeDigits(i.EmployeeNo);
        if (emp is { Length: > 40 }) Add("employeeNo", "شمارهٔ پرسنلی بیش از حد بلند است.");
        var title = IdentityText.Trim(i.Title) is { } t ? PersianText.Clean(t) : null;
        foreach (var e in IdentityText.ValidateAttributes(i.Attributes)) Add("attributes", e);
        if (i.Source is not (null or "local" or "ldap")) Add("source", "نوع حساب باید محلی یا Active Directory باشد.");
        profile = new UserProfile(username, display, email, mobile, nc, emp, title);
        return errors.ToDictionary(x => x.Key, x => x.Value.ToArray());
    }

    /// <summary>
    /// The department the directory recorded for the person (<c>attributes.department</c>, written only by a directory
    /// sign-in or sync): the directory places the account in an org unit by it, and the guards of the directory settings
    /// and the org chart measure a directory administrator by it, so the user form and the import keep it as stored.
    /// </summary>
    public static string? Department(JsonObject? attributes) =>
        attributes?["department"] is JsonValue v && v.TryGetValue<string>(out var d) ? d : null;

    /// <summary>Custom attributes plus the profile-mirrored ones.</summary>
    public static JsonObject MergeAttributes(JsonObject? custom, UserProfile p, string? department = null)
    {
        var a = new JsonObject();
        if (custom is not null)
            foreach (var (k, v) in custom)
                if (!ProfileAttributes.Contains(k)) a[k] = v?.DeepClone();
        if (p.Title is not null) a["title"] = p.Title;
        if (p.EmployeeNo is not null) a["employeeNo"] = p.EmployeeNo;
        if (department is not null) a["department"] = department;
        return a;
    }

    /// <summary>Unique username, national code and employee number among active accounts (friendly 409s).</summary>
    public async Task CheckUnique(NpgsqlConnection c, NpgsqlTransaction tx, UserProfile p, Guid? self, CancellationToken ct)
    {
        var clash = await c.QueryFirstOrDefaultAsync<(string? U, string? N, string? E)>(tx.Cmd("""
            select
              (select display_name from iam.users where username = @Username and deleted_at is null and id is distinct from @self limit 1),
              (select display_name from iam.users where national_code = @NationalCode and deleted_at is null and id is distinct from @self limit 1),
              (select display_name from iam.users where employee_no = @EmployeeNo and deleted_at is null and id is distinct from @self limit 1)
            """, new { p.Username, p.NationalCode, p.EmployeeNo, self }, ct));
        if (clash.U is not null) throw ApiException.Conflict($"نام کاربری «{p.Username}» قبلاً برای «{clash.U}» ثبت شده است.", "duplicate_username");
        if (clash.N is not null) throw ApiException.Conflict($"این کد ملی برای «{clash.N}» ثبت شده است.", "duplicate_national_code");
        if (clash.E is not null) throw ApiException.Conflict($"این شمارهٔ پرسنلی برای «{clash.E}» ثبت شده است.", "duplicate_employee_no");
    }

    private static async Task CheckReferences(NpgsqlConnection c, NpgsqlTransaction tx, Guid? self, Guid? orgUnitId, Guid? managerId, CancellationToken ct)
    {
        if (orgUnitId is { } ou && !await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.org_units where id = @ou and deleted_at is null)", new { ou }, ct)))
            throw ApiException.BadRequest("واحد سازمانی پیدا نشد.");
        if (managerId is { } m)
        {
            if (m == self) throw ApiException.BadRequest("کاربر نمی‌تواند مدیر خودش باشد.");
            if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where id = @m and deleted_at is null)", new { m }, ct)))
                throw ApiException.BadRequest("مدیر مستقیم پیدا نشد.");
            if (self is { } s)
            {
                // the new manager must not report (directly or indirectly) to this person
                var cycle = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                    with recursive up(id, depth) as (
                      select manager_id, 1 from iam.users where id = @m
                      union all
                      select u.manager_id, up.depth + 1 from iam.users u join up on u.id = up.id where up.depth < 50)
                    select exists(select 1 from up where id = @s)
                    """, new { m, s }, ct));
                if (cycle) throw ApiException.BadRequest("این انتخاب، زنجیرهٔ مدیران را دوری می‌کند (مدیرِ انتخاب‌شده زیرمجموعهٔ همین کاربر است).");
            }
        }
    }

    // ------------------------------------------------------------------------------------------ queries
    public async Task<Paged<JsonObject>> List(string? q, string? status, string? source, Guid? orgUnitId, bool subtree, Guid? groupId, Guid? roleId,
        bool? isService, int page, int pageSize, CancellationToken ct)
    {
        var p = new PageQuery(page, pageSize);
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        // empty filters (?status=&source=) are no filters
        status = IdentityText.Trim(status);
        source = IdentityText.Trim(source);
        const string where = """
            where u.deleted_at is null
              and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text || ' ' || coalesce(u.employee_no, '') || ' ' ||
                   coalesce(u.national_code, '') || ' ' || coalesce(u.email::text, '') || ' ' || coalesce(u.mobile, '') || ' ' || coalesce(u.title, '')) like @term)
              and (@status::text is null or (@status = 'locked' and u.locked_until > now()) or (@status in ('active', 'disabled') and u.status = @status)
                   or (@status = 'mfa' and u.mfa_enabled) or (@status = 'admin' and u.is_system_admin))
              and (@source::text is null or u.source = @source)
              and (@unit::uuid is null or u.org_unit_id = @unit or (@subtree and @unit = any(ou.path)))
              and (@groupId::uuid is null or exists(select 1 from iam.group_members gm where gm.group_id = @groupId and gm.user_id = u.id))
              and (@roleId::uuid is null or exists(select 1 from iam.user_roles ur where ur.role_id = @roleId and ur.user_id = u.id))
              and (@isService::boolean is null or u.is_service = @isService)
            """;
        var args = new { term, status, source, unit = orgUnitId, subtree, groupId, roleId, isService, p.SafeSize, p.Offset };
        var items = await db.Rows($"""
            select u.id, u.username::text as username, u.display_name, u.email::text as email, u.mobile, u.title, u.employee_no, u.national_code,
                   u.org_unit_id, ou.name as org_unit_name, u.source, u.status, u.is_service, u.is_system_admin, u.mfa_enabled, u.demo,
                   coalesce(u.locked_until > now(), false) as locked, u.last_login_at, u.created_at
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
            {where}
            order by u.display_name, u.username
            limit @SafeSize offset @Offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id {where}", args, ct);
        return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
    }

    public async Task<JsonObject> Get(Guid id, CancellationToken ct)
    {
        var u = await db.Row("""
            select u.id, u.username::text as username, u.display_name, u.email::text as email, u.mobile, u.national_code, u.employee_no, u.title,
                   u.org_unit_id, ou.name as org_unit_name, u.manager_id, m.display_name as manager_name, u.source, u.external_id, u.directory_dn,
                   u.status, u.status_reason, u.status_changed_at, u.is_service, u.is_system_admin, u.mfa_enabled, u.demo, u.must_change_password,
                   u.failed_logins, u.locked_until, coalesce(u.locked_until > now(), false) as locked, u.last_login_at, u.password_changed_at,
                   u.attributes, u.created_at, u.updated_at, u.last_synced_at,
                   (select array_agg(a.name order by array_position(ou.path, a.id)) from iam.org_units a where a.id = any(ou.path)) as org_unit_path
            from iam.users u
            left join iam.org_units ou on ou.id = u.org_unit_id
            left join iam.users m on m.id = u.manager_id
            where u.id = @id and u.deleted_at is null
            """, new { id }, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        u["groups"] = new JsonArray([.. (await db.Rows("""
            select g.id, g.name, g.kind, gm.expires_at, gm.source, gm.added_at
            from iam.group_members gm join iam.groups g on g.id = gm.group_id and g.deleted_at is null
            where gm.user_id = @id order by g.name
            """, new { id }, ct)).Cast<JsonNode>()]);
        var principals = await access.Principals(id, ct);
        u["effectiveGroups"] = new JsonArray([.. (await db.Rows("select id, name, kind from iam.groups where id = any(@ids) order by name",
            new { ids = principals.Groups.ToArray() }, ct)).Cast<JsonNode>()]);
        u["roles"] = new JsonArray([.. (await db.Rows("""
            select ur.id, ur.role_id, r.name as role_name, r.code as role_code, ur.org_unit_id, ou.name as org_unit_name, ur.valid_to, ur.note, ur.source
            from iam.user_roles ur join iam.roles r on r.id = ur.role_id left join iam.org_units ou on ou.id = ur.org_unit_id
            where ur.user_id = @id order by r.name
            """, new { id }, ct)).Cast<JsonNode>()]);
        u["reports"] = new JsonArray([.. (await db.Rows("select id, username::text as username, display_name, title from iam.users where manager_id = @id and deleted_at is null order by display_name limit 200",
            new { id }, ct)).Cast<JsonNode>()]);
        u["delegations"] = new JsonArray([.. (await db.Rows("""
            select d.id, d.from_user, f.display_name as from_name, d.to_user, t.display_name as to_name, d.valid_from, d.valid_to, d.scope, d.reason
            from iam.delegations d join iam.users f on f.id = d.from_user join iam.users t on t.id = d.to_user
            where (d.from_user = @id or d.to_user = @id) and d.revoked_at is null and d.valid_to > now()
            order by d.valid_from
            """, new { id }, ct)).Cast<JsonNode>()]);
        u["activeSessions"] = await db.Scalar<long>("""
            select count(*) from iam.sessions
            where user_id = @id and revoked_at is null and expires_at > now() and last_seen_at > now() - make_interval(mins => @idle)
            """, new { id, idle = (await settings.Get<SecuritySettings>(ct)).SessionIdleMinutes }, ct);
        u["apiTokens"] = await db.Scalar<long>("select count(*) from iam.api_tokens where user_id = @id and revoked_at is null and (expires_at is null or expires_at > now())", new { id }, ct);
        u["globalPermissions"] = new JsonArray([.. Perms.Codes(await access.EffectiveFor(id, WellKnown.SystemSecurable, null, ct) & (Perm)Perms.GlobalMask).Select(c => (JsonNode)c)]);
        return u;
    }

    // ------------------------------------------------------------------------------------------ changes
    public async Task<(Guid Id, string? TemporaryPassword)> Create(UserContext who, UserInput input, CancellationToken ct)
    {
        var errors = Validate(input, out var p);
        var source = input.Source ?? "local";
        var isService = input.IsService == true;
        if (isService && source != "local") errors["isService"] = ["حساب سرویس فقط محلی است."];
        var s = await settings.Get<SecuritySettings>(ct);
        string? temporary = null, hash = null;
        var mustChange = false;
        if (source == "local" && !isService)
        {
            if (!string.IsNullOrEmpty(input.Password))
            {
                var pe = PasswordPolicy.Check(input.Password, s, p.Username);
                if (pe.Count > 0) errors["password"] = [.. pe];
                hash = await PasswordHasher.HashAsync(input.Password, ct);
                mustChange = input.MustChangePassword ?? true;
            }
            else
            {
                temporary = IdentityText.TemporaryPassword(s, p.Username);
                hash = await PasswordHasher.HashAsync(temporary, ct);
                mustChange = true;
            }
        }
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (input.IsSystemAdmin == true && !(who.User?.IsSystemAdmin ?? who.IsSystem))
            throw ApiException.Forbidden("فقط مدیر سامانه می‌تواند مدیر سامانهٔ دیگری تعیین کند.");
        await DemandProfileGrantable(who, null, p, input.ManagerId, input.OrgUnitId, MergeAttributes(input.Attributes, p), ct);

        var id = Uuid7.New();
        await sod.Guard(who, "user.created", async (c, tx, check) =>
        {
            check.Include([id]);
            await CheckUnique(c, tx, p, null, ct);
            await CheckReferences(c, tx, null, input.OrgUnitId, input.ManagerId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.users (id, username, display_name, email, mobile, national_code, employee_no, title, org_unit_id, manager_id,
                  source, password_hash, password_changed_at, must_change_password, status, is_service, is_system_admin, attributes, created_by, status_changed_at)
                values (@id, @Username, @DisplayName, @Email, @Mobile, @NationalCode, @EmployeeNo, @Title, @OrgUnitId, @ManagerId,
                  @source, @hash, case when @hash is null then null else now() end, @mustChange, 'active', @isService, @admin, @attrs, @by, now())
                """, new
            {
                id, p.Username, p.DisplayName, p.Email, p.Mobile, p.NationalCode, p.EmployeeNo, p.Title, input.OrgUnitId, input.ManagerId,
                source, hash, mustChange, isService, admin = input.IsSystemAdmin == true, attrs = new Jsonb(MergeAttributes(input.Attributes, p)), by = who.User?.Id,
            }, ct));
            await audit.Log(who, "user.created", "user", id.ToString(), new
            {
                p.Username, p.DisplayName, source, isService, input.OrgUnitId, input.ManagerId, isSystemAdmin = input.IsSystemAdmin == true,
                temporaryPassword = temporary is not null,
            }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(id);
        return (id, temporary);
    }

    private sealed class CurrentRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Email { get; set; }
        public string? Mobile { get; set; }
        public string? NationalCode { get; set; }
        public string? EmployeeNo { get; set; }
        public string? Title { get; set; }
        public Guid? OrgUnitId { get; set; }
        public Guid? ManagerId { get; set; }
        public string Source { get; set; } = "local";
        public string Status { get; set; } = "active";
        public bool IsService { get; set; }
        public bool IsSystemAdmin { get; set; }
        public bool Emergency { get; set; }
        public JsonObject? Attributes { get; set; }
    }

    /// <summary>The global rights the profile change brings along (or removes) must be the actor's own; on their own
    /// profile every right on every securable (<see cref="AdminGuard.DemandGrantable(AccessService, UserContext, IReadOnlyCollection{AccessService.Carried}, bool, CancellationToken)"/>).
    /// A new person (<paramref name="id"/> null) starts from an empty profile.</summary>
    internal async Task DemandProfileGrantable(UserContext who, Guid? id, UserProfile p, Guid? managerId, Guid? orgUnitId, JsonObject attrs, CancellationToken ct)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        var before = id is { } uid ? await access.Principals(uid, ct) : new PrincipalSet();
        var after = await access.WithProfile(before, p.Username, p.Title, p.EmployeeNo, managerId, orgUnitId, attrs, ct);
        var self = id is { } target && target == who.User?.Id;
        await access.DemandGrantable(who, await access.ChangedByProfile(before, after, everywhere: self, ct), self, ct);
    }

    private Task<CurrentRow?> Current(Guid id, CancellationToken ct) => db.One<CurrentRow>("""
        select id, username::text as username, display_name, email::text as email, mobile, national_code, employee_no, title, org_unit_id, manager_id,
               source, status, is_service, is_system_admin, emergency, attributes
        from iam.users where id = @id and deleted_at is null
        """, new { id }, ct);

    public async Task Update(UserContext who, Guid id, UserInput input, CancellationToken ct)
    {
        var cur = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        var errors = Validate(input with { Source = null }, out var p);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (cur.Source == "ldap" && !string.Equals(cur.Username, p.Username, StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest("نام کاربری حساب‌های Active Directory از دامنه می‌آید و تغییر نمی‌کند.");
        var adminFlag = input.IsSystemAdmin ?? cur.IsSystemAdmin;
        if (adminFlag != cur.IsSystemAdmin)
        {
            if (!(who.User?.IsSystemAdmin ?? who.IsSystem)) throw ApiException.Forbidden("فقط مدیر سامانه می‌تواند این نقش را تغییر دهد.");
            if (who.User?.Id == id) throw ApiException.BadRequest("نقش مدیر سامانه را برای حساب خودتان نمی‌توانید تغییر دهید.");
        }
        var attrs = MergeAttributes(input.Attributes ?? cur.Attributes, p, Department(cur.Attributes));
        var changed = new List<string>();
        if (cur.Username != p.Username) changed.Add("username");
        if (cur.DisplayName != p.DisplayName) changed.Add("displayName");
        if (cur.Email != p.Email) changed.Add("email");
        if (cur.Mobile != p.Mobile) changed.Add("mobile");
        if (cur.NationalCode != p.NationalCode) changed.Add("nationalCode");
        if (cur.EmployeeNo != p.EmployeeNo) changed.Add("employeeNo");
        if (cur.Title != p.Title) changed.Add("title");
        if (cur.OrgUnitId != input.OrgUnitId) changed.Add("orgUnitId");
        if (cur.ManagerId != input.ManagerId) changed.Add("managerId");
        if (adminFlag != cur.IsSystemAdmin) changed.Add("isSystemAdmin");
        if (!JsonNode.DeepEquals(cur.Attributes ?? new JsonObject(), attrs)) changed.Add("attributes");
        if (changed.Count == 0) return;
        // a unit, title or attribute can bring rights along (unit grants, dynamic groups, conditions)
        if (changed.Intersect(["username", "title", "employeeNo", "orgUnitId", "managerId", "attributes"]).Any())
            await DemandProfileGrantable(who, id, p, input.ManagerId, input.OrgUnitId, attrs, ct);

        await sod.Guard(who, "user.updated", async (c, tx, check) =>
        {
            await check.Before([id], ct);
            await CheckUnique(c, tx, p, id, ct);
            await CheckReferences(c, tx, id, input.OrgUnitId, input.ManagerId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update iam.users set username = @Username, display_name = @DisplayName, email = @Email, mobile = @Mobile, national_code = @NationalCode,
                  employee_no = @EmployeeNo, title = @Title, org_unit_id = @OrgUnitId, manager_id = @ManagerId, is_system_admin = @admin,
                  attributes = @attrs, updated_at = now()
                where id = @id
                """, new { id, p.Username, p.DisplayName, p.Email, p.Mobile, p.NationalCode, p.EmployeeNo, p.Title, input.OrgUnitId, input.ManagerId, admin = adminFlag, attrs = new Jsonb(attrs) }, ct));
            await audit.Log(who, "user.updated", "user", id.ToString(), new
            {
                changed,
                orgUnit = changed.Contains("orgUnitId") ? new { from = cur.OrgUnitId, to = input.OrgUnitId } : null,
                manager = changed.Contains("managerId") ? new { from = cur.ManagerId, to = input.ManagerId } : null,
                attributes = changed.Contains("attributes") ? new { from = cur.Attributes, to = attrs } : null,
                isSystemAdmin = changed.Contains("isSystemAdmin") ? adminFlag : (bool?)null,
            }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(id);
        if (changed.Contains("isSystemAdmin") || changed.Contains("username") || changed.Contains("displayName")) sessions.Forget(id);
    }

    public async Task SetAttributes(UserContext who, Guid id, JsonObject? attributes, CancellationToken ct)
    {
        var cur = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        var errs = IdentityText.ValidateAttributes(attributes);
        if (errs.Count > 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["attributes"] = [.. errs] });
        var p = new UserProfile(cur.Username, cur.DisplayName, cur.Email, cur.Mobile, cur.NationalCode, cur.EmployeeNo, cur.Title);
        var attrs = MergeAttributes(attributes, p, Department(cur.Attributes));
        await DemandProfileGrantable(who, id, p, cur.ManagerId, cur.OrgUnitId, attrs, ct);
        await sod.Guard(who, "user.attributes_changed", async (c, tx, check) =>
        {
            await check.Before([id], ct);
            await c.ExecuteAsync(tx.Cmd("update iam.users set attributes = @attrs, updated_at = now() where id = @id", new { id, attrs = new Jsonb(attrs) }, ct));
            await audit.Log(who, "user.attributes_changed", "user", id.ToString(), new { from = cur.Attributes, to = attrs }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(id);
    }

    public async Task SetStatus(UserContext who, Guid id, bool active, string? reason, CancellationToken ct)
    {
        var cur = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        if (!active && who.User?.Id == id) throw ApiException.BadRequest("حساب خودتان را نمی‌توانید غیرفعال کنید.");
        var status = active ? "active" : "disabled";
        if (cur.Status == status) return;
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update iam.users set status = @status, status_reason = @reason, status_changed_at = now(), updated_at = now(),
                  failed_logins = case when @active then 0 else failed_logins end, locked_until = case when @active then null else locked_until end
                where id = @id
                """, new { id, status, reason = IdentityText.Trim(reason), active }, ct));
            await audit.Log(who, active ? "user.enabled" : "user.disabled", "user", id.ToString(), new { reason }, tx: tx, ct: ct);
        }, ct);
        if (!active) await sessions.RevokeAll(id, ct: ct);
        sessions.Forget(id);
        access.InvalidatePrincipals(id);
    }

    public async Task Unlock(UserContext who, Guid id, CancellationToken ct)
    {
        _ = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        // clearing a lock between password guesses is as much a takeover aid as a reset
        await access.DemandContains(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update iam.users set failed_logins = 0, locked_until = null where id = @id", new { id }, ct));
            await audit.Log(who, "user.unlocked", "user", id.ToString(), tx: tx, ct: ct);
        }, ct);
    }

    public async Task<string?> ResetPassword(UserContext who, Guid id, PasswordResetInput input, CancellationToken ct)
    {
        var cur = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        if (cur.Source != "local") throw ApiException.BadRequest("گذرواژهٔ حساب‌های Active Directory در دامنه بازنشانی می‌شود.");
        if (cur.IsService) throw ApiException.BadRequest("حساب سرویس گذرواژه ندارد؛ برای آن توکن API بسازید.");
        // whoever set it would hold access the network policy does not reach (EmergencyAccess): only a system
        // administrator's seal sets it
        if (cur.Emergency)
            throw ApiException.BadRequest("گذرواژهٔ حساب اضطراری فقط با «مهر و موم تازه» در صفحهٔ امنیت، بخش دسترسی اضطراری، عوض می‌شود.", "emergency_account");
        var s = await settings.Get<SecuritySettings>(ct);
        string? temporary = null;
        var password = input.Password;
        if (string.IsNullOrEmpty(password)) password = temporary = IdentityText.TemporaryPassword(s, cur.Username);
        else if (PasswordPolicy.Check(password, s, cur.Username) is { Count: > 0 } pe)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["password"] = [.. pe] });
        // a password the administrator chooses does not bring back one of the person's earlier ones either
        else if (await PasswordHistory.Reused(db, id, password, s.PasswordHistoryCount, ct))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["password"] = [PasswordHistory.Message(s.PasswordHistoryCount)] });
        var mustChange = temporary is not null || input.MustChange != false;
        var hash = await PasswordHasher.HashAsync(password, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update iam.users set password_hash = @h, password_changed_at = now(), must_change_password = @mustChange,
                  failed_logins = 0, locked_until = null, updated_at = now()
                where id = @id
                """, new { id, h = hash, mustChange }, ct));
            await audit.Log(who, "user.password_reset", "user", id.ToString(), new { mustChange, generated = temporary is not null }, tx: tx, ct: ct);
            if (who.User?.Id != id)
                await notifier.Add(tx, Notice.Of(id, "security.password_reset", "گذرواژهٔ حساب شما بازنشانی شد",
                    $"گذرواژهٔ حساب شما را {who.DisplayName} بازنشانی کرد. اگر از این کار خبر ندارید با واحد امنیت تماس بگیرید."), ct);
        }, ct);
        await sessions.RevokeAll(id, ct: ct);
        sessions.Forget(id);
        return temporary;
    }

    public async Task ResetMfa(UserContext who, Guid id, CancellationToken ct)
    {
        _ = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update iam.users set mfa_enabled = false, mfa_secret = null, mfa_last_step = null, updated_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "user.mfa_reset", "user", id.ToString(), tx: tx, ct: ct);
            if (who.User?.Id != id)
                await notifier.Add(tx, Notice.Of(id, "security.mfa_reset", "ورود دومرحله‌ای حساب شما بازنشانی شد",
                    $"{who.DisplayName} ورود دومرحله‌ای حساب شما را بازنشانی کرد؛ در ورود بعدی دوباره آن را راه‌اندازی کنید."), ct);
        }, ct);
        await sessions.RevokeAll(id, ct: ct);
        sessions.Forget(id);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var cur = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        if (who.User?.Id == id) throw ApiException.BadRequest("حساب خودتان را نمی‌توانید حذف کنید.");
        await db.Tx(async (c, tx) =>
        {
            var grants = await c.ExecuteAsync(tx.Cmd("delete from iam.role_assignments where principal_type = 'user' and principal_id = @id", new { id }, ct));
            var memberships = await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where user_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.group_owners where user_id = @id", new { id }, ct));
            var roles = await c.ExecuteAsync(tx.Cmd("delete from iam.user_roles where user_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.delegations set revoked_at = now() where (from_user = @id or to_user = @id) and revoked_at is null", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.api_tokens set revoked_at = now() where user_id = @id and revoked_at is null", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.users set manager_id = null where manager_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.org_units set manager_id = null where manager_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.users set deleted_at = now(), status = 'disabled', status_reason = 'حذف شده', status_changed_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "user.deleted", "user", id.ToString(), new { cur.Username, cur.DisplayName, grants, memberships, roles }, tx: tx, ct: ct);
        }, ct);
        await sessions.RevokeAll(id, ct: ct);
        sessions.Forget(id);
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
    }

    public async Task RevokeSessions(UserContext who, Guid id, CancellationToken ct)
    {
        _ = await Current(id, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        await access.DemandContains(who, id, ct);
        await sessions.RevokeAll(id, who.User?.Id == id ? who.User.SessionId : null, ct);
        await audit.Log(who, "user.sessions_revoked", "user", id.ToString(), ct: ct);
    }

    // ------------------------------------------------------------------------------------------ endpoints
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/users", "identity");

        g.MapGet("/", async (string? q, string? status, string? source, Guid? orgUnitId, bool? subtree, Guid? groupId, Guid? roleId, bool? isService,
            int? page, int? pageSize, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ResetPasswords);
            return Results.Ok(await users.List(q, status, source, orgUnitId, subtree == true, groupId, roleId, isService, page ?? 1, pageSize ?? 50, ct));
        });
        g.MapGet("/{id:guid}", async (Guid id, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ResetPasswords);
            return Results.Ok(await users.Get(id, ct));
        });
        g.MapPost("/", async (UserInput input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            var (id, temporary) = await users.Create(who, input, ct);
            return Results.Ok(new { id, temporaryPassword = temporary });
        });
        g.MapPut("/{id:guid}", async (Guid id, UserInput input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await users.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPut("/{id:guid}/attributes", async (Guid id, AttributesInput input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ManageSecurity);
            await users.SetAttributes(who, id, input.Attributes, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/disable", async (Guid id, StatusInput? input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await users.SetStatus(who, id, false, input?.Reason, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/enable", async (Guid id, StatusInput? input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await users.SetStatus(who, id, true, input?.Reason, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/unlock", async (Guid id, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ResetPasswords);
            await users.Unlock(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/reset-password", async (Guid id, PasswordResetInput? input, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ResetPasswords, Perm.ManageUsers);
            var temporary = await users.ResetPassword(who, id, input ?? new PasswordResetInput(null, true), ct);
            return Results.Ok(new { ok = true, temporaryPassword = temporary });
        });
        g.MapPost("/{id:guid}/reset-mfa", async (Guid id, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ResetPasswords, Perm.ManageSecurity);
            await users.ResetMfa(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/revoke-sessions", async (Guid id, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ManageSecurity);
            await users.RevokeSessions(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, UserService users, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await users.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/attribute-keys", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageUsers, Perm.ManageGroups, Perm.ManageSecurity);
            return Results.Ok(await db.Rows("""
                select k as key, count(*)::int as users from iam.users u, jsonb_object_keys(u.attributes) k
                where u.deleted_at is null group by k order by k
                """, ct: ct));
        });
    }
}
