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
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;

namespace Raval.Modules.Identity;

public sealed record OrgUnitInput(Guid? ParentId, string? Name, string? Code, string? Kind, Guid? ManagerId, int? Sort, string? Description, JsonObject? Attributes);
public sealed record OrgMoveInput(Guid ParentId, int? Sort);
public sealed record RoleInput(string? Code, string? Name, string? Description, string? Category);
public sealed record HolderInput(Guid UserId, Guid RoleId, Guid? OrgUnitId, DateTime? ValidTo, string? Note);
public sealed record HolderUpdateInput(DateTime? ValidTo, string? Note);

/// <summary>
/// The org chart (iam.org_units: organization → region → branch → department → team, codes and managers) and
/// business roles («رئیس شعبه», «کارشناس اعتبارات») held by people per unit with an optional end date. The unit
/// path is kept by the database (trigger) so moves re-point the whole subtree; every structural change clears the
/// access engine's principal cache because org-unit and role grants follow it.
/// </summary>
public sealed class OrgService(Db db, AccessService access, AuditService audit, SodService sod, SettingsService settings)
{
    public static readonly string[] Kinds = ["organization", "region", "branch", "department", "team"];

    // ------------------------------------------------------------------------------------------ directory placement
    // With departments matched to units (DirectorySettings.MapDepartments), the org chart decides where the directory
    // places people: at its next sign-in or sync a directory account lands in its department's mapped unit, else in the
    // shallowest unit with the department's name or code, else in the default unit — wherever those units are then. A
    // change of a unit's name, code, place or existence that moves a department elsewhere is an implicit mapping change
    // and follows the directory section's rules (DirectorySettingsGuard): the people of that department may gain or
    // lose only global rights the administrator holds; and an administrator whose own account comes from the directory
    // (measured as if departments were matched: switching that on is not theirs to do) gains or loses nothing on any
    // securable beyond what they already hold, as with any change of their own unit — nor does anyone through a move of
    // the unit they are in today.

    /// <summary>A unit and its path (ancestors from the root, the unit last) as the change's transaction sees it.</summary>
    private sealed record Spot(Guid Id, Guid[] Path);

    /// <summary>The acting administrator: whether their account comes from the directory, the department its last
    /// sign-in recorded (<see cref="UserService.Department"/>), and their unit today.</summary>
    private sealed record Actor(bool Directory, string? Department, Guid? OrgUnitId);

    /// <summary>Where each department lands, where the directory would place the actor, and the actor's unit today.</summary>
    private sealed record Placements(Dictionary<string, Spot?> Departments, Spot? Mine, Spot? Today);

    /// <summary>The actor to measure, or null for a system administrator (who brings anyone anything).</summary>
    private async Task<Actor?> ActorOf(UserContext who, CancellationToken ct)
    {
        if (who.IsSystem || who.User is not { IsSystemAdmin: false } me) return null;
        var a = await db.One<(bool Ldap, string? Department, Guid? OrgUnitId)>(
            "select source = 'ldap', attributes->>'department', org_unit_id from iam.users where id = @id and deleted_at is null", new { id = me.Id }, ct);
        return new Actor(a.Ldap, a.Department, a.OrgUnitId);
    }

    /// <summary>Placements in the transaction's view of the org chart (<see cref="DirectoryService.Placement"/>, all departments in one query).</summary>
    private static async Task<Placements> Place(NpgsqlConnection c, NpgsqlTransaction tx, DirectorySettings s, Actor actor, string[] departments, CancellationToken ct)
    {
        var keys = departments.Append(actor.Department ?? "").Where(d => d.Length > 0).Distinct().ToArray();
        var named = (await c.QueryAsync<(string Department, Guid Id)>(tx.Cmd(DirectoryService.UnitsNamedSql, new { departments = keys }, ct)))
            .ToDictionary(x => x.Department, x => x.Id);
        Task<Guid?> Named(string d) => Task.FromResult(named.TryGetValue(d, out var u) ? u : (Guid?)null);
        var units = new Dictionary<string, Guid?>();
        foreach (var d in departments) units[d] = await DirectoryService.Placement(s, d, Named);
        var mine = actor.Directory ? await DirectoryService.Placement(s, actor.Department, Named, mapDepartments: true) ?? actor.OrgUnitId : null;
        var ids = units.Values.Append(mine).Append(actor.OrgUnitId).Where(u => u is not null).Select(u => u!.Value).Distinct().ToArray();
        var paths = (await c.QueryAsync<(Guid Id, Guid[] Path)>(tx.Cmd("select id, path from iam.org_units where id = any(@ids)", new { ids }, ct)))
            .ToDictionary(x => x.Id, x => x.Path);
        Spot? At(Guid? unit) => unit is { } id ? new Spot(id, paths.GetValueOrDefault(id) ?? [id]) : null;
        return new Placements(units.ToDictionary(x => x.Key, x => At(x.Value)), At(mine), At(actor.OrgUnitId));
    }

    /// <summary>What the people of a unit gain or lose when it moves: the grants "with sub-units" of the parents it leaves and joins.</summary>
    private async Task<List<AccessService.Carried>> Moved(Spot? before, Spot? after, CancellationToken ct)
    {
        if (before is null || after is null || before.Id != after.Id || before.Path.SequenceEqual(after.Path)) return [];
        HashSet<Guid> was = [.. before.Path.Where(u => u != before.Id)], now = [.. after.Path.Where(u => u != after.Id)];
        return await access.CarriedToSubUnits(was.Union(now).Except(was.Intersect(now)), everywhere: true, ct);
    }

    /// <summary>The change between <paramref name="before"/> and <paramref name="after"/>, held to the rules above.</summary>
    private async Task DemandPlacementGrantable(UserContext who, Actor actor, Placements before, Placements after, CancellationToken ct)
    {
        foreach (var (department, from) in before.Departments)
        {
            var to = after.Departments[department];
            if (from?.Id == to?.Id) continue;
            var global = Perm.None;
            foreach (var spot in new[] { from, to })
                if (spot is not null) global |= AccessService.GlobalPart(await access.CarriedByUnit(spot.Id, spot.Path, everywhere: false, ct));
            try { await access.DemandGrantable(who, global, ct); }
            catch (ApiException e) when (e.Status == 403)
            {
                throw ApiException.Forbidden($"دایرکتوری کاربران ادارهٔ «{department}» را در واحدی با همین نام یا کد می‌گذارد و این تغییر واحد آنان را عوض می‌کند؛ " + e.Message);
            }
        }
        // their unit today, moved under other parents
        var today = await Moved(before.Today, after.Today, ct);
        if (today.Count > 0) await access.DemandGrantable(who, today, self: true, ct);
        if (!actor.Directory) return;
        // the unit the directory places them in
        var mine = new List<AccessService.Carried>();
        if (before.Mine?.Id != after.Mine?.Id)
        {
            foreach (var spot in new[] { before.Mine, after.Mine })
                if (spot is not null) mine.AddRange(await access.CarriedByUnit(spot.Id, spot.Path, everywhere: true, ct));
        }
        else mine.AddRange(await Moved(before.Mine, after.Mine, ct));
        if (mine.Count == 0) return;
        try { await access.DemandGrantable(who, mine, self: true, ct); }
        catch (ApiException e) when (e.Status == 403)
        {
            var which = string.IsNullOrWhiteSpace(actor.Department) ? "" : $" (ادارهٔ «{actor.Department}»)";
            throw ApiException.Forbidden($"حساب شما از دایرکتوری می‌آید و این تغییر واحدی را که دایرکتوری شما را{which} در آن می‌گذارد عوض می‌کند؛ " + e.Message);
        }
    }

    /// <summary>
    /// Runs a change of the org chart in one transaction: the placements of <paramref name="departments"/> (the names and
    /// codes it touches) and of the actor are read before and after it, and what moved is held to the rules above before
    /// the change is committed; the people the change concerns (<see cref="SodCheck.Before"/>) are held to separation of
    /// duties (<paramref name="action"/>: the change's audit action).
    /// </summary>
    private async Task Placing(UserContext who, string action, IEnumerable<string?> departments, Func<NpgsqlConnection, NpgsqlTransaction, SodCheck, Task> change,
        CancellationToken ct)
    {
        var actor = await ActorOf(who, ct);
        var keys = departments.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!).Distinct().ToArray();
        var s = actor is null ? null : await settings.Get<DirectorySettings>(ct);
        await sod.Guard(who, action, async (c, tx, check) =>
        {
            var before = actor is null ? null : await Place(c, tx, s!, actor, keys, ct);
            await change(c, tx, check);
            if (actor is not null) await DemandPlacementGrantable(who, actor, before!, await Place(c, tx, s!, actor, keys, ct), ct);
        }, ct);
    }

    private sealed class UnitRow
    {
        public Guid Id { get; set; }
        public Guid? ParentId { get; set; }
        public string Name { get; set; } = "";
        public string? Code { get; set; }
        public string Kind { get; set; } = "";
        public Guid? ManagerId { get; set; }
        public Guid[] Path { get; set; } = [];
    }

    private async Task<UnitRow> Unit(Guid id, CancellationToken ct) =>
        await db.One<UnitRow>("select id, parent_id, name, code, kind, manager_id, path from iam.org_units where id = @id and deleted_at is null", new { id }, ct)
        ?? throw ApiException.NotFound("واحد سازمانی پیدا نشد.");

    // ------------------------------------------------------------------------------------------ units
    public Task<List<JsonObject>> Tree(CancellationToken ct) => db.Rows("""
        select o.id, o.parent_id, o.name, o.code, o.kind, o.manager_id, m.display_name as manager_name, o.sort, o.description, o.attributes,
               o.external_id, cardinality(o.path) as depth,
               (select count(*) from iam.users u where u.org_unit_id = o.id and u.deleted_at is null)::int as users,
               (select count(*) from iam.user_roles ur where ur.org_unit_id = o.id and (ur.valid_to is null or ur.valid_to > now()))::int as role_holders,
               (select count(*) from iam.role_assignments ra where ra.principal_type = 'org_unit' and ra.principal_id = o.id)::int as grants
        from iam.org_units o left join iam.users m on m.id = o.manager_id
        where o.deleted_at is null
        order by cardinality(o.path), o.sort, o.name
        """, ct: ct);

    private Dictionary<string, string[]> Validate(OrgUnitInput i, out string name, out string? code, out string kind)
    {
        var errors = new Dictionary<string, string[]>();
        name = PersianText.Clean(i.Name);
        code = IdentityText.Trim(i.Code) is { } c ? PersianText.ToLatinDigits(c) : null;
        kind = i.Kind ?? "department";
        if (name.Length == 0) errors["name"] = ["نام واحد لازم است."];
        if (code is not null && !IdentityText.CodePattern().IsMatch(code)) errors["code"] = ["کد واحد فقط حرف و عدد لاتین و . _ - دارد."];
        if (!Kinds.Contains(kind)) errors["kind"] = ["نوع واحد شناخته نیست."];
        foreach (var e in IdentityText.ValidateAttributes(i.Attributes)) errors["attributes"] = [.. errors.GetValueOrDefault("attributes", []), e];
        return errors;
    }

    private static async Task CheckUnitRefs(NpgsqlConnection c, NpgsqlTransaction tx, Guid? self, string? code, Guid? managerId, CancellationToken ct)
    {
        if (code is not null && await c.ExecuteScalarAsync<bool>(tx.Cmd(
                "select exists(select 1 from iam.org_units where code = @code and deleted_at is null and id is distinct from @self)", new { code, self }, ct)))
            throw ApiException.Conflict($"کد «{code}» برای واحد دیگری ثبت شده است.", "duplicate_code");
        if (managerId is { } m && !await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where id = @m and deleted_at is null)", new { m }, ct)))
            throw ApiException.BadRequest("مدیر واحد پیدا نشد.");
    }

    public async Task<Guid> Create(UserContext who, OrgUnitInput input, CancellationToken ct)
    {
        var errors = Validate(input, out var name, out var code, out var kind);
        if (input.ParentId is null) errors["parentId"] = ["واحد والد را انتخاب کنید."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var parent = await Unit(input.ParentId!.Value, ct);
        var id = Guid.CreateVersion7();
        await Placing(who, "org.unit_created", [name, code], async (c, tx, _) =>
        {
            await CheckUnitRefs(c, tx, null, code, input.ManagerId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.org_units (id, parent_id, name, code, kind, manager_id, sort, description, attributes, updated_at)
                values (@id, @parent, @name, @code, @kind, @ManagerId, @sort, @d, @attrs, now())
                """, new { id, parent = parent.Id, name, code, kind, input.ManagerId, sort = input.Sort ?? 0, d = IdentityText.Trim(input.Description), attrs = new Jsonb(input.Attributes ?? new JsonObject()) }, ct));
            await audit.Log(who, "org.unit_created", "org_unit", id.ToString(), new { name, code, kind, parent = parent.Name, input.ManagerId }, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    public async Task Update(UserContext who, Guid id, OrgUnitInput input, CancellationToken ct)
    {
        var cur = await Unit(id, ct);
        var errors = Validate(input, out var name, out var code, out var kind);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        await Placing(who, "org.unit_updated", [cur.Name, cur.Code, name, code], async (c, tx, _) =>
        {
            await CheckUnitRefs(c, tx, id, code, input.ManagerId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update iam.org_units set name = @name, code = @code, kind = @kind, manager_id = @ManagerId, sort = coalesce(@Sort, sort),
                  description = @d, attributes = coalesce(@attrs, attributes), updated_at = now()
                where id = @id
                """, new { id, name, code, kind, input.ManagerId, input.Sort, d = IdentityText.Trim(input.Description), attrs = new Jsonb(input.Attributes) }, ct));
            await audit.Log(who, "org.unit_updated", "org_unit", id.ToString(), new
            {
                name = cur.Name != name ? new { from = cur.Name, to = name } : null,
                code = cur.Code != code ? new { from = cur.Code, to = code } : null,
                kind = cur.Kind != kind ? new { from = cur.Kind, to = kind } : null,
                manager = cur.ManagerId != input.ManagerId ? new { from = cur.ManagerId, to = input.ManagerId } : null,
            }, tx: tx, ct: ct);
        }, ct);
    }

    public async Task Move(UserContext who, Guid id, OrgMoveInput input, CancellationToken ct)
    {
        var unit = await Unit(id, ct);
        if (unit.ParentId is null) throw ApiException.BadRequest("ریشهٔ سازمان جابه‌جا نمی‌شود.");
        var parent = await Unit(input.ParentId, ct);
        if (parent.Path.Contains(id)) throw ApiException.BadRequest($"«{parent.Name}» زیرمجموعهٔ «{unit.Name}» است؛ واحد را نمی‌توان زیر زیرمجموعهٔ خودش برد.");
        // the subtree's people gain what the new parents grant "with sub-units" and lose what the old ones did (the
        // actor's own unit, today's or the one the directory places them in, is measured with the placements); and the
        // subtree's units, deeper or shallower now, may become or stop being the unit a department's name picks
        var oldParents = unit.Path.Where(u => u != id).ToHashSet();
        var newParents = parent.Path.ToHashSet();
        Guid[] changed = [.. oldParents.Union(newParents).Except(oldParents.Intersect(newParents))];
        await access.DemandGrantable(who, await access.GlobalCarriedToSubUnits(changed, ct), ct);
        // a business role the actor holds in the subtree gains or loses for them on any securable what is granted to it
        // "with sub-units" in those parents (their own unit in it is measured with the placements below)
        if (who.User is { IsSystemAdmin: false } me && await db.Scalar<bool>("""
                select exists(select 1 from iam.user_roles ur join iam.org_units o on o.id = ur.org_unit_id
                              where ur.user_id = @me and @id = any(o.path) and (ur.valid_to is null or ur.valid_to > now()))
                """, new { me = me.Id, id }, ct))
            await access.DemandGrantable(who, await access.CarriedToSubUnits(changed, everywhere: true, ct), self: true, ct);
        var names = await db.Query<(string Name, string? Code)>("select name, code from iam.org_units where @id = any(path) and deleted_at is null", new { id }, ct);
        await Placing(who, "org.unit_moved", names.SelectMany(n => new[] { n.Name, n.Code }), async (c, tx, check) =>
        {
            // separation of duties: the subtree's people and its role holders are under other units now (dynamic groups
            // that read the unit, grants to units «with sub-units» and to roles scoped there)
            await check.Before([.. await c.QueryAsync<Guid>(tx.Cmd("""
                select u.id from iam.users u join iam.org_units o on o.id = u.org_unit_id where @id = any(o.path) and u.deleted_at is null
                union
                select ur.user_id from iam.user_roles ur join iam.org_units o on o.id = ur.org_unit_id where @id = any(o.path)
                """, new { id }, ct))], ct);
            await c.ExecuteAsync(tx.Cmd("update iam.org_units set parent_id = @p, sort = coalesce(@s, sort), updated_at = now() where id = @id",
                new { id, p = parent.Id, s = input.Sort }, ct));
            var moved = await c.ExecuteScalarAsync<int>(tx.Cmd("select count(*) from iam.org_units where @id = any(path)", new { id }, ct));
            await audit.Log(who, "org.unit_moved", "org_unit", id.ToString(), new { unit = unit.Name, from = unit.ParentId, to = parent.Id, toName = parent.Name, units = moved }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals();
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var unit = await Unit(id, ct);
        if (unit.ParentId is null) throw ApiException.BadRequest("ریشهٔ سازمان حذف نمی‌شود.");
        var use = await db.One<(int Children, int Users, int Holders, int Grants)>("""
            select (select count(*) from iam.org_units where parent_id = @id and deleted_at is null)::int,
                   (select count(*) from iam.users where org_unit_id = @id and deleted_at is null)::int,
                   (select count(*) from iam.user_roles where org_unit_id = @id)::int,
                   (select count(*) from iam.role_assignments where (principal_type = 'org_unit' and principal_id = @id) or scope_unit_id = @id)::int
            """, new { id }, ct);
        var reasons = new List<string>();
        if (use.Children > 0) reasons.Add($"{PersianText.ToPersianDigits(use.Children.ToString())} زیرواحد");
        if (use.Users > 0) reasons.Add($"{PersianText.ToPersianDigits(use.Users.ToString())} کاربر");
        if (use.Holders > 0) reasons.Add($"{PersianText.ToPersianDigits(use.Holders.ToString())} سمت");
        if (use.Grants > 0) reasons.Add($"{PersianText.ToPersianDigits(use.Grants.ToString())} دسترسی");
        if (reasons.Count > 0) throw ApiException.Conflict($"این واحد هنوز {string.Join("، ", reasons)} دارد؛ ابتدا آن‌ها را منتقل یا حذف کنید.", "in_use");
        // a department of its name or code goes to the next unit that has it (or to the default unit)
        await Placing(who, "org.unit_deleted", [unit.Name, unit.Code], async (c, tx, _) =>
        {
            await c.ExecuteAsync(tx.Cmd("update iam.org_units set deleted_at = now(), code = null where id = @id", new { id }, ct));
            await audit.Log(who, "org.unit_deleted", "org_unit", id.ToString(), new { unit.Name, unit.Code }, tx: tx, ct: ct);
        }, ct);
    }

    public async Task<Paged<JsonObject>> Members(Guid id, bool subtree, string? q, int page, int pageSize, CancellationToken ct)
    {
        _ = await Unit(id, ct);
        var p = new PageQuery(page, pageSize);
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        const string where = """
            where u.deleted_at is null and (u.org_unit_id = @id or (@subtree and @id = any(ou.path)))
              and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text) like @term)
            """;
        var args = new { id, subtree, term, p.SafeSize, p.Offset };
        var items = await db.Rows($"""
            select u.id, u.username::text as username, u.display_name, u.title, u.status, ou.name as org_unit_name, u.org_unit_id,
                   (ou.manager_id = u.id) as is_manager
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
            {where} order by (ou.manager_id = u.id) desc nulls last, u.display_name limit @SafeSize offset @Offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id {where}", args, ct);
        return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
    }

    // ------------------------------------------------------------------------------------------ business roles
    public Task<List<JsonObject>> Roles(CancellationToken ct) => db.Rows("""
        select r.id, r.code, r.name, r.description, r.category, r.created_at,
               (select count(*) from iam.user_roles ur where ur.role_id = r.id and (ur.valid_to is null or ur.valid_to > now()))::int as holders,
               (select count(*) from iam.role_assignments ra where ra.principal_type = 'role' and ra.principal_id = r.id)::int as grants
        from iam.roles r order by r.category nulls last, r.name
        """, ct: ct);

    private static Dictionary<string, string[]> ValidateRole(RoleInput i, out string code, out string name)
    {
        var errors = new Dictionary<string, string[]>();
        code = IdentityText.Trim(i.Code) ?? "";
        name = PersianText.Clean(i.Name);
        if (!IdentityText.CodePattern().IsMatch(code)) errors["code"] = ["کد سمت لازم است و فقط حرف و عدد لاتین و . _ - دارد."];
        if (name.Length == 0) errors["name"] = ["نام سمت لازم است."];
        return errors;
    }

    public async Task<Guid> CreateRole(UserContext who, RoleInput input, CancellationToken ct)
    {
        var errors = ValidateRole(input, out var code, out var name);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (await db.Scalar<bool>("select exists(select 1 from iam.roles where code = @code)", new { code }, ct))
            throw ApiException.Conflict($"سمتی با کد «{code}» وجود دارد.", "duplicate_code");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("insert into iam.roles (id, code, name, description, category, updated_at) values (@id, @code, @name, @d, @cat, now())",
                new { id, code, name, d = IdentityText.Trim(input.Description), cat = IdentityText.Trim(input.Category) }, ct));
            await audit.Log(who, "org.role_created", "role", id.ToString(), new { code, name }, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    public async Task UpdateRole(UserContext who, Guid id, RoleInput input, CancellationToken ct)
    {
        var errors = ValidateRole(input, out var code, out var name);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (await db.Scalar<bool>("select exists(select 1 from iam.roles where code = @code and id <> @id)", new { code, id }, ct))
            throw ApiException.Conflict($"سمتی با کد «{code}» وجود دارد.", "duplicate_code");
        await db.Tx(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(tx.Cmd("update iam.roles set code = @code, name = @name, description = @d, category = @cat, updated_at = now() where id = @id",
                new { id, code, name, d = IdentityText.Trim(input.Description), cat = IdentityText.Trim(input.Category) }, ct));
            if (n == 0) throw ApiException.NotFound("سمت پیدا نشد.");
            await audit.Log(who, "org.role_updated", "role", id.ToString(), new { code, name }, tx: tx, ct: ct);
        }, ct);
    }

    public async Task DeleteRole(UserContext who, Guid id, CancellationToken ct)
    {
        await access.DemandGrantable(who, "role", id, ct, self: await access.ActorIn(who, "role", id, ct));
        await sod.Guard(who, "org.role_deleted", async (c, tx, check) =>
        {
            // separation of duties: its holders lose the role and what it is given; a deny among that withheld a level,
            // and a dynamic group may read their roles
            await check.Before([.. await c.QueryAsync<Guid>(tx.Cmd("select distinct user_id from iam.user_roles where role_id = @id", new { id }, ct))], ct);
            var role = await c.QueryFirstOrDefaultAsync<(string Code, string Name)>(tx.Cmd("select code, name from iam.roles where id = @id for update", new { id }, ct));
            if (role.Code is null) throw ApiException.NotFound("سمت پیدا نشد.");
            var grants = await c.ExecuteAsync(tx.Cmd("delete from iam.role_assignments where principal_type = 'role' and principal_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.sod_rules where (left_type = 'role' and left_id = @id) or (right_type = 'role' and right_id = @id)", new { id }, ct));
            var holders = await c.ExecuteAsync(tx.Cmd("delete from iam.user_roles where role_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.roles where id = @id", new { id }, ct));
            await audit.Log(who, "org.role_deleted", "role", id.ToString(), new { role.Code, role.Name, grants, holders }, tx: tx, ct: ct);
        }, ct);
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
    }

    public Task<List<JsonObject>> Holders(Guid? roleId, Guid? unitId, Guid? userId, bool includeExpired, CancellationToken ct) => db.Rows("""
        select ur.id, ur.user_id, u.username::text as username, u.display_name, ur.role_id, r.name as role_name, r.code as role_code,
               ur.org_unit_id, ou.name as org_unit_name, ur.valid_to, coalesce(ur.valid_to <= now(), false) as expired, ur.note, ur.source,
               ur.assigned_at, ab.display_name as assigned_by_name
        from iam.user_roles ur
        join iam.users u on u.id = ur.user_id and u.deleted_at is null
        join iam.roles r on r.id = ur.role_id
        left join iam.org_units ou on ou.id = ur.org_unit_id
        left join iam.users ab on ab.id = ur.assigned_by
        where (@roleId::uuid is null or ur.role_id = @roleId) and (@unitId::uuid is null or ur.org_unit_id = @unitId)
          and (@userId::uuid is null or ur.user_id = @userId) and (@includeExpired or ur.valid_to is null or ur.valid_to > now())
        order by r.name, ou.name nulls first, u.display_name
        limit 2000
        """, new { roleId, unitId, userId, includeExpired }, ct);

    public async Task<Guid> AddHolder(UserContext who, HolderInput input, CancellationToken ct)
    {
        var validTo = Dates.Utc(input.ValidTo, endOfDay: true);
        if (validTo is { } v && v <= DateTime.UtcNow) throw ApiException.BadRequest("تاریخ پایان گذشته است.");
        await access.DemandGrantable(who, "role", input.RoleId, ct, self: input.UserId == who.User?.Id);
        var id = Guid.CreateVersion7();
        await sod.Guard(who, "org.role_assigned", async (c, tx, check) =>
        {
            // separation of duties: giving the role again in the same unit renews the holding, which counts as gaining it
            await check.Before([input.UserId], ct, SodWithout.Holding(input.RoleId, input.OrgUnitId));
            if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where id = @u and deleted_at is null)", new { u = input.UserId }, ct)))
                throw ApiException.BadRequest("کاربر پیدا نشد.");
            var role = await c.ExecuteScalarAsync<string?>(tx.Cmd("select name from iam.roles where id = @r", new { r = input.RoleId }, ct))
                ?? throw ApiException.BadRequest("سمت پیدا نشد.");
            if (input.OrgUnitId is { } ou && !await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.org_units where id = @ou and deleted_at is null)", new { ou }, ct)))
                throw ApiException.BadRequest("واحد سازمانی پیدا نشد.");
            id = await c.ExecuteScalarAsync<Guid>(tx.Cmd("""
                insert into iam.user_roles (id, user_id, role_id, org_unit_id, valid_to, note, assigned_by, assigned_at, source)
                values (@id, @UserId, @RoleId, @OrgUnitId, @validTo, @note, @by, now(), 'manual')
                on conflict (user_id, role_id, coalesce(org_unit_id, '00000000-0000-0000-0000-000000000000'::uuid))
                do update set valid_to = excluded.valid_to, note = excluded.note, assigned_by = excluded.assigned_by, assigned_at = now()
                returning id
                """, new { id, input.UserId, input.RoleId, input.OrgUnitId, validTo, note = IdentityText.Trim(input.Note), by = who.User?.Id }, ct));
            await audit.Log(who, "org.role_assigned", "user", input.UserId.ToString(), new { role, input.RoleId, input.OrgUnitId, validTo, input.Note }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(input.UserId);
        return id;
    }

    private async Task<(Guid RoleId, Guid UserId, Guid? UnitId)> Holding(Guid holdingId, CancellationToken ct)
    {
        var h = await db.One<(Guid RoleId, Guid UserId, Guid? UnitId)>("select role_id, user_id, org_unit_id from iam.user_roles where id = @holdingId", new { holdingId }, ct);
        return h.RoleId == Guid.Empty ? throw ApiException.NotFound() : h;
    }

    public async Task UpdateHolder(UserContext who, Guid id, HolderUpdateInput input, CancellationToken ct)
    {
        var validTo = Dates.Utc(input.ValidTo, endOfDay: true);
        var (roleId, holderId, unitId) = await Holding(id, ct);
        await access.DemandGrantable(who, "role", roleId, ct, self: holderId == who.User?.Id);
        Guid userId = default;
        await sod.Guard(who, "org.role_holding_changed", async (c, tx, check) =>
        {
            // renewing or extending a holding is holding the role again: the same separation-of-duties check as assigning;
            // ending it is held as removing it is
            await check.Before([holderId], ct, validTo is { } end && end <= DateTime.UtcNow ? null : SodWithout.Holding(roleId, unitId));
            _ = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select user_id from iam.user_roles where id = @id for update", new { id }, ct)) ?? throw ApiException.NotFound();
            userId = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("update iam.user_roles set valid_to = @validTo, note = @note where id = @id returning user_id",
                new { id, validTo, note = IdentityText.Trim(input.Note) }, ct)) ?? throw ApiException.NotFound();
            await audit.Log(who, "org.role_holding_changed", "user", userId.ToString(), new { holding = id, validTo, input.Note }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(userId);
    }

    public async Task RemoveHolder(UserContext who, Guid id, CancellationToken ct)
    {
        var (roleId, holderId, _) = await Holding(id, ct);
        await access.DemandGrantable(who, "role", roleId, ct, self: holderId == who.User?.Id);
        Guid userId = default;
        await sod.Guard(who, "org.role_unassigned", async (c, tx, check) =>
        {
            // separation of duties: giving up a role gives what a deny on it withheld, and a dynamic group may read the
            // person's roles
            await check.Before([holderId], ct);
            var row = await c.QueryFirstOrDefaultAsync<(Guid UserId, Guid RoleId, Guid? OrgUnitId)>(tx.Cmd(
                "delete from iam.user_roles where id = @id returning user_id, role_id, org_unit_id", new { id }, ct));
            if (row.UserId == Guid.Empty) throw ApiException.NotFound();
            userId = row.UserId;
            await audit.Log(who, "org.role_unassigned", "user", row.UserId.ToString(), new { row.RoleId, row.OrgUnitId }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(userId);
    }

    // ------------------------------------------------------------------------------------------ endpoints
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/org", "identity");
        g.MapGet("/units", async (UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers, Perm.ManageSecurity);
            return Results.Ok(await org.Tree(ct));
        });
        g.MapPost("/units", async (OrgUnitInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            return Results.Ok(new { id = await org.Create(who, input, ct) });
        });
        g.MapPut("/units/{id:guid}", async (Guid id, OrgUnitInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/units/{id:guid}/move", async (Guid id, OrgMoveInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.Move(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/units/{id:guid}", async (Guid id, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/units/{id:guid}/members", async (Guid id, bool? subtree, string? q, int? page, int? pageSize, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            return Results.Ok(await org.Members(id, subtree == true, q, page ?? 1, pageSize ?? 50, ct));
        });

        g.MapGet("/roles", async (UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers, Perm.ManageSecurity, Perm.ManageGroups);
            return Results.Ok(await org.Roles(ct));
        });
        g.MapPost("/roles", async (RoleInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            return Results.Ok(new { id = await org.CreateRole(who, input, ct) });
        });
        g.MapPut("/roles/{id:guid}", async (Guid id, RoleInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.UpdateRole(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/roles/{id:guid}", async (Guid id, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.DeleteRole(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/holders", async (Guid? roleId, Guid? unitId, Guid? userId, bool? includeExpired, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            return Results.Ok(await org.Holders(roleId, unitId, userId, includeExpired == true, ct));
        });
        g.MapPost("/holders", async (HolderInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            return Results.Ok(new { id = await org.AddHolder(who, input, ct) });
        });
        g.MapPut("/holders/{id:guid}", async (Guid id, HolderUpdateInput input, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.UpdateHolder(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/holders/{id:guid}", async (Guid id, UserContext who, AccessService access, OrgService org, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await org.RemoveHolder(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
