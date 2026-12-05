using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Modules.Identity;

public sealed record SodRuleInput(string Name, string LeftType, Guid LeftId, string RightType, Guid RightId, string Enforcement = "block", string? Description = null);

/// <summary>
/// Static separation of duties (banking "four eyes" on people): pairs of business roles or groups nobody may hold
/// together, e.g. «ثبت پرداخت» and «تأیید پرداخت». Checked when a person is added to a group or given a role
/// (block or warn), and reported for people who already hold both sides.
/// </summary>
public sealed class SodService(Db db, AuditService audit, PrincipalDirectory directory)
{
    public sealed record Conflict(Guid RuleId, string Name, string Enforcement, string? Description);

    private sealed class RuleRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string LeftType { get; set; } = "";
        public Guid LeftId { get; set; }
        public string RightType { get; set; } = "";
        public Guid RightId { get; set; }
        public string Enforcement { get; set; } = "block";
        public string? Description { get; set; }
    }

    /// <summary>What holding <c>type</c>/<c>id</c> brings (a group brings its parent groups along) and the rules about it.</summary>
    private sealed record Gain(HashSet<(string, Guid)> Gained, List<RuleRow> Rules);

    private async Task<IEnumerable<T>> Q<T>(NpgsqlTransaction? tx, string sql, object args, CancellationToken ct) => tx?.Connection is { } c
        ? await c.QueryAsync<T>(tx.Cmd(sql, args, ct))
        : await db.Query<T>(sql, args, ct);

    private async Task<Gain> Gains(string type, Guid id, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var gained = new HashSet<(string, Guid)> { (type, id) };
        if (type == "group")
            foreach (var p in await Q<Guid>(tx, """
                with recursive up(id) as (select @id::uuid union select gg.parent_id from iam.group_groups gg join up on gg.child_id = up.id)
                select id from up
                """, new { id }, ct))
                gained.Add(("group", p));
        var ids = gained.Select(x => x.Item2).ToArray();
        return new(gained, (await Q<RuleRow>(tx, "select * from iam.sod_rules where left_id = any(@ids) or right_id = any(@ids)", new { ids }, ct)).ToList());
    }

    private async Task<List<Conflict>> Conflicts(Guid userId, Gain gain, NpgsqlTransaction? tx, CancellationToken ct)
    {
        var held = new HashSet<(string, Guid)>(gain.Gained);
        foreach (var r in await Q<Guid>(tx, "select role_id from iam.user_roles where user_id = @userId and (valid_to is null or valid_to > now())", new { userId }, ct))
            held.Add(("role", r));
        foreach (var g in await Q<Guid>(tx, """
            with recursive m(id) as (
              select gm.group_id from iam.group_members gm join iam.groups g on g.id = gm.group_id and g.deleted_at is null
              where gm.user_id = @userId and (gm.expires_at is null or gm.expires_at > now())
              union select gg.parent_id from iam.group_groups gg join m on gg.child_id = m.id)
            select id from m
            """, new { userId }, ct))
            held.Add(("group", g));

        var result = new List<Conflict>();
        foreach (var r in gain.Rules)
        {
            var left = (r.LeftType, r.LeftId);
            var right = (r.RightType, r.RightId);
            if ((gain.Gained.Contains(left) && held.Contains(right)) || (gain.Gained.Contains(right) && held.Contains(left)))
                result.Add(new Conflict(r.Id, r.Name, r.Enforcement, r.Description));
        }
        return result;
    }

    /// <summary>Rules the person would break by also holding <paramref name="type"/>/<paramref name="id"/> (a group brings its parent groups along).</summary>
    public async Task<List<Conflict>> Check(Guid userId, string type, Guid id, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        var gain = await Gains(type, id, tx, ct);
        return gain.Rules.Count == 0 ? [] : await Conflicts(userId, gain, tx, ct);
    }

    /// <summary>Throws 409 for a blocking rule; records a warning in the audit log for a warning rule.</summary>
    public Task Enforce(UserContext who, Guid userId, string type, Guid id, NpgsqlTransaction? tx = null, CancellationToken ct = default) =>
        EnforceMany(who, [userId], type, id, tx, ct);

    /// <summary>
    /// <see cref="Enforce"/> for several people who gain the same group or role at once: nesting a group makes every
    /// member of the child a member of the parent, and renewing an expired membership or holding counts as gaining it.
    /// </summary>
    public async Task EnforceMany(UserContext who, IEnumerable<Guid> userIds, string type, Guid id, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        var gain = await Gains(type, id, tx, ct);
        if (gain.Rules.Count == 0) return;
        foreach (var userId in userIds)
        {
            var conflicts = await Conflicts(userId, gain, tx, ct);
            var block = conflicts.FirstOrDefault(c => c.Enforcement == "block");
            if (block is not null)
                throw new ApiException(409, "sod_conflict", $"تفکیک وظایف: این کار قاعدهٔ «{block.Name}» را نقض می‌کند.{(block.Description is { Length: > 0 } d ? " " + d : "")}")
                { Extra = new { rule = block.RuleId, user = userId } };
            foreach (var w in conflicts)
                await audit.Log(who, "sod.warning", "user", userId.ToString(), new { rule = w.RuleId, w.Name, type, id }, tx: tx, ct: ct);
        }
    }

    /// <summary>People who currently hold both sides of a rule.</summary>
    public async Task<List<object>> Violations(CancellationToken ct = default)
    {
        var rules = (await db.Query<RuleRow>("select * from iam.sod_rules order by name", ct: ct)).ToList();
        var result = new List<object>();
        foreach (var r in rules)
        {
            var left = await Holders(r.LeftType, r.LeftId, ct);
            var right = await Holders(r.RightType, r.RightId, ct);
            left.IntersectWith(right);
            if (left.Count == 0) continue;
            var people = await db.Rows("select id, username::text as username, display_name from iam.users where id = any(@ids) order by display_name",
                new { ids = left.ToArray() }, ct);
            result.Add(new { rule = new { r.Id, r.Name, r.Enforcement, r.Description }, users = people });
        }
        return result;
    }

    private async Task<HashSet<Guid>> Holders(string type, Guid id, CancellationToken ct) =>
        type == "role" ? await directory.UsersOf("role", id, null, false, ct) : await directory.GroupMembers(id, ct);

    public async Task<Guid> Create(UserContext who, SodRuleInput input, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.Name)) errors["name"] = ["نام قاعده لازم است."];
        if (input.LeftType is not ("role" or "group") || input.RightType is not ("role" or "group")) errors["type"] = ["هر سوی قاعده باید سمت یا گروه باشد."];
        if (input.LeftType == input.RightType && input.LeftId == input.RightId) errors["right"] = ["دو سوی قاعده یکسان است."];
        if (input.Enforcement is not ("block" or "warn")) errors["enforcement"] = ["اجرای قاعده باید «جلوگیری» یا «هشدار» باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        async Task Exists(string t, Guid i)
        {
            var ok = t == "role"
                ? await db.Scalar<bool>("select exists(select 1 from iam.roles where id = @i)", new { i }, ct)
                : await db.Scalar<bool>("select exists(select 1 from iam.groups where id = @i and deleted_at is null)", new { i }, ct);
            if (!ok) throw ApiException.BadRequest(t == "role" ? "سمت پیدا نشد." : "گروه پیدا نشد.");
        }
        await Exists(input.LeftType, input.LeftId);
        await Exists(input.RightType, input.RightId);
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.sod_rules (id, name, left_type, left_id, right_type, right_id, enforcement, description, created_by)
                values (@id, @Name, @LeftType, @LeftId, @RightType, @RightId, @Enforcement, @Description, @by)
                """, new { id, input.Name, input.LeftType, input.LeftId, input.RightType, input.RightId, input.Enforcement, input.Description, by = who.User?.Id }, ct));
            await audit.Log(who, "sod.rule_created", "sod_rule", id.ToString(), input, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/admin/sod").WithTags("identity").RequireAuthorization();
        g.MapGet("/rules", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await db.Rows("""
                select r.id, r.name, r.enforcement, r.description, r.created_at, r.left_type, r.left_id, r.right_type, r.right_id,
                       coalesce(lr.name, lg.name) as left_name, coalesce(rr.name, rg.name) as right_name
                from iam.sod_rules r
                left join iam.roles lr on r.left_type = 'role' and lr.id = r.left_id
                left join iam.groups lg on r.left_type = 'group' and lg.id = r.left_id
                left join iam.roles rr on r.right_type = 'role' and rr.id = r.right_id
                left join iam.groups rg on r.right_type = 'group' and rg.id = r.right_id
                order by r.name
                """, ct: ct));
        });
        g.MapPost("/rules", async (SodRuleInput input, UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            return Results.Ok(new { id = await sod.Create(who, input, ct) });
        });
        g.MapDelete("/rules/{id:guid}", async (Guid id, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var n = await db.Exec("delete from iam.sod_rules where id = @id", new { id }, ct);
            if (n == 0) throw ApiException.NotFound();
            await audit.Log(who, "sod.rule_deleted", "sod_rule", id.ToString(), ct: ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/violations", async (UserContext who, AccessService access, SodService sod, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await sod.Violations(ct));
        });
    }
}
