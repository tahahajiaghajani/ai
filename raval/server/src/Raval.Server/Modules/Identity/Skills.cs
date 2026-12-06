using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;

namespace Raval.Modules.Identity;

public sealed record SkillInput(string? Code, string? Name, string? Category, string? Description);
public sealed record UserSkillInput(Guid SkillId, int Level, string? Note);
public sealed record WorkInput(List<UserSkillInput>? Skills, int? Capacity, List<int>? WorkDays, string? WorkStart, string? WorkEnd);

/// <summary>
/// People's skills and work profiles for the process engine's assignment: a catalogue of skills (iam.skills), who has
/// each at which level 1–5 (iam.user_skills) and a person's own working days and hours and how many open tasks they take
/// at once (iam.work_profiles). The skill rule routes a task to the least-loaded available person with the skills;
/// round-robin and least-loaded skip people who are off duty or at capacity. Kept by the org-chart administrators (a
/// user administrator may set people's skills and profiles too); nobody sets their own, since that steers work to them.
/// </summary>
public sealed class SkillService(Db db, AuditService audit, AccessService access)
{
    public const int MaxLevel = 5;

    public Task<List<JsonObject>> List(CancellationToken ct) => db.Rows("""
        select s.id, s.code, s.name, s.category, s.description, s.created_at, s.updated_at,
               (select count(*) from iam.user_skills us join iam.users u on u.id = us.user_id
                where us.skill_id = s.id and u.deleted_at is null and u.status = 'active')::int as people
        from iam.skills s where s.deleted_at is null order by s.category nulls last, s.name
        """, ct: ct);

    private static Dictionary<string, string[]> Validate(SkillInput i, out string code, out string name)
    {
        var errors = new Dictionary<string, string[]>();
        code = IdentityText.Trim(i.Code) ?? "";
        name = PersianText.Clean(i.Name);
        if (!IdentityText.CodePattern().IsMatch(code)) errors["code"] = ["کد مهارت لازم است و فقط حرف و عدد لاتین و . _ - دارد."];
        if (name.Length == 0) errors["name"] = ["نام مهارت لازم است."];
        else if (name.Length > 200) errors["name"] = ["نام مهارت بلندتر از ۲۰۰ نویسه است."];
        return errors;
    }

    public async Task<Guid> Create(UserContext who, SkillInput input, CancellationToken ct)
    {
        var errors = Validate(input, out var code, out var name);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.skills where code = @code and deleted_at is null)", new { code }, ct)))
                throw ApiException.Conflict($"مهارتی با کد «{code}» وجود دارد.", "duplicate_code");
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.skills (id, code, name, category, description) values (@id, @code, @name, @cat, @d)
                """, new { id, code, name, cat = IdentityText.Trim(input.Category), d = IdentityText.Trim(input.Description) }, ct));
            await audit.Log(who, "org.skill_created", "skill", id.ToString(), new { code, name }, tx: tx, ct: ct);
        }, ct);
        return id;
    }

    public async Task Update(UserContext who, Guid id, SkillInput input, CancellationToken ct)
    {
        var errors = Validate(input, out var code, out var name);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        await db.Tx(async (c, tx) =>
        {
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.skills where code = @code and id <> @id and deleted_at is null)", new { code, id }, ct)))
                throw ApiException.Conflict($"مهارتی با کد «{code}» وجود دارد.", "duplicate_code");
            var n = await c.ExecuteAsync(tx.Cmd("""
                update iam.skills set code = @code, name = @name, category = @cat, description = @d, updated_at = now() where id = @id and deleted_at is null
                """, new { id, code, name, cat = IdentityText.Trim(input.Category), d = IdentityText.Trim(input.Description) }, ct));
            if (n == 0) throw ApiException.NotFound("مهارت پیدا نشد.");
            await audit.Log(who, "org.skill_updated", "skill", id.ToString(), new { code, name }, tx: tx, ct: ct);
        }, ct);
    }

    /// <summary>Removes a skill from the catalogue and from everyone who had it. A process step that asks for it then
    /// stops with an incident naming the skill instead of routing to whoever is left.</summary>
    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        await db.Tx(async (c, tx) =>
        {
            var skill = await c.QueryFirstOrDefaultAsync<(string Code, string Name)>(tx.Cmd(
                "select code, name from iam.skills where id = @id and deleted_at is null for update", new { id }, ct));
            if (skill.Code is null) throw ApiException.NotFound("مهارت پیدا نشد.");
            var holders = await c.ExecuteAsync(tx.Cmd("delete from iam.user_skills where skill_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.skills set deleted_at = now(), updated_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "org.skill_deleted", "skill", id.ToString(), new { skill.Code, skill.Name, holders }, tx: tx, ct: ct);
        }, ct);
    }

    /// <summary>People (active ones) with their skills and work profiles; filtered by a search term and by a skill at a minimum level.</summary>
    public async Task<Paged<JsonObject>> People(string? q, Guid? skillId, int? minLevel, int page, int pageSize, CancellationToken ct)
    {
        var p = new PageQuery(page, pageSize);
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        const string where = """
            where u.deleted_at is null and u.status = 'active'
              and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text) like @term)
              and (@skillId::uuid is null or exists (select 1 from iam.user_skills x where x.user_id = u.id and x.skill_id = @skillId and x.level >= @minLevel))
            """;
        var args = new { term, skillId, minLevel = Math.Clamp(minLevel ?? 1, 1, MaxLevel), p.SafeSize, p.Offset };
        var items = await db.Rows($"""
            select u.id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name,
                   coalesce((select jsonb_agg(jsonb_build_object('skillId', s.id, 'code', s.code, 'name', s.name, 'level', us.level, 'note', us.note)
                                              order by us.level desc, s.name)
                             from iam.user_skills us join iam.skills s on s.id = us.skill_id and s.deleted_at is null
                             where us.user_id = u.id), '[]'::jsonb) as skills,
                   wp.capacity, wp.work_days, wp.work_start, wp.work_end
            from iam.users u
            left join iam.org_units ou on ou.id = u.org_unit_id
            left join iam.work_profiles wp on wp.user_id = u.id
            {where} order by u.display_name, u.username limit @SafeSize offset @Offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from iam.users u {where}", args, ct);
        return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
    }

    /// <summary>One person's skills and work profile.</summary>
    public async Task<JsonObject> Work(Guid userId, CancellationToken ct)
    {
        var person = await db.Row("""
            select u.id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name,
                   wp.capacity, wp.work_days, wp.work_start, wp.work_end, wp.updated_at
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id left join iam.work_profiles wp on wp.user_id = u.id
            where u.id = @userId and u.deleted_at is null
            """, new { userId }, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
        person["skills"] = new JsonArray((await db.Rows("""
            select s.id as skill_id, s.code, s.name, s.category, us.level, us.note, us.assigned_at
            from iam.user_skills us join iam.skills s on s.id = us.skill_id and s.deleted_at is null
            where us.user_id = @userId order by us.level desc, s.name
            """, new { userId }, ct)).Select(x => (JsonNode?)x).ToArray());
        return person;
    }

    private static readonly string[] TimeFormats = ["h\\:mm", "hh\\:mm"];

    private static string? Hhmm(string? s, string field, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = PersianText.ToLatinDigits(s.Trim());
        if (TimeSpan.TryParseExact(t, TimeFormats, CultureInfo.InvariantCulture, out var ts) && ts < TimeSpan.FromDays(1))
            return ts.ToString("hh\\:mm", CultureInfo.InvariantCulture);
        errors[field] = ["ساعت را به شکل ۰۸:۰۰ بنویسید."];
        return null;
    }

    /// <summary>Replaces a person's skills and work profile (an empty profile with no skills leaves nothing behind).</summary>
    public async Task SetWork(UserContext who, Guid userId, WorkInput input, CancellationToken ct)
    {
        var me = who.Require();
        if (userId == me.Id && !me.IsSystemAdmin)
            throw ApiException.Forbidden("مهارت‌ها و ظرفیت خودتان را مدیر دیگری ثبت کند؛ این‌ها کار را به سمت شما می‌فرستند.");
        await access.DemandContains(who, userId, ct);
        var errors = new Dictionary<string, string[]>();
        var skills = input.Skills ?? [];
        if (skills.GroupBy(s => s.SkillId).Any(g => g.Count() > 1)) errors["skills"] = ["هر مهارت یک بار می‌آید."];
        if (skills.Any(s => s.Level is < 1 or > MaxLevel)) errors["skills"] = ["سطح مهارت از ۱ تا ۵ است."];
        if (input.Capacity is { } cap && cap is < 1 or > 1000) errors["capacity"] = ["ظرفیت از ۱ تا ۱۰۰۰ کار باز است."];
        var days = input.WorkDays?.Distinct().OrderBy(d => d).ToList();
        if (days is not null && days.Any(d => d is < 0 or > 6)) errors["workDays"] = ["روزهای کاری از شنبه (۰) تا جمعه (۶) است."];
        if (days is { Count: 0 }) days = null;
        var start = Hhmm(input.WorkStart, "workStart", errors);
        var end = Hhmm(input.WorkEnd, "workEnd", errors);
        if (!errors.ContainsKey("workStart") && !errors.ContainsKey("workEnd"))
        {
            if ((start is null) != (end is null)) errors["workEnd"] = ["ساعت شروع و پایان با هم می‌آیند."];
            else if (start is not null && start == end) errors["workEnd"] = ["ساعت پایان با شروع یکی است."];
        }
        if (errors.Count > 0) throw ApiException.Validation(errors);
        await db.Tx(async (c, tx) =>
        {
            var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("select display_name from iam.users where id = @userId and deleted_at is null for update", new { userId }, ct))
                ?? throw ApiException.NotFound("کاربر پیدا نشد.");
            var ids = skills.Select(s => s.SkillId).ToArray();
            var known = (await c.QueryAsync<(Guid Id, string Code)>(tx.Cmd("select id, code from iam.skills where id = any(@ids) and deleted_at is null", new { ids }, ct)))
                .ToDictionary(x => x.Id, x => x.Code);
            if (ids.Any(i => !known.ContainsKey(i))) throw ApiException.Validation(new Dictionary<string, string[]> { ["skills"] = ["یکی از مهارت‌ها در فهرست مهارت‌ها نیست."] });
            var before = (await c.QueryAsync<(string Code, int Level)>(tx.Cmd("""
                select s.code, us.level from iam.user_skills us join iam.skills s on s.id = us.skill_id where us.user_id = @userId order by s.code
                """, new { userId }, ct))).Select(x => $"{x.Code}:{x.Level}").ToArray();
            await c.ExecuteAsync(tx.Cmd("delete from iam.user_skills where user_id = @userId and not (skill_id = any(@ids))", new { userId, ids }, ct));
            foreach (var s in skills)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.user_skills (user_id, skill_id, level, note, assigned_by, assigned_at) values (@userId, @skill, @level, @note, @by, now())
                    on conflict (user_id, skill_id) do update set level = excluded.level, note = excluded.note,
                      assigned_by = case when iam.user_skills.level <> excluded.level then excluded.assigned_by else iam.user_skills.assigned_by end,
                      assigned_at = case when iam.user_skills.level <> excluded.level then excluded.assigned_at else iam.user_skills.assigned_at end
                    """, new { userId, skill = s.SkillId, level = (short)s.Level, note = IdentityText.Trim(s.Note), by = me.Id }, ct));
            if (input.Capacity is null && days is null && start is null)
                await c.ExecuteAsync(tx.Cmd("delete from iam.work_profiles where user_id = @userId", new { userId }, ct));
            else
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.work_profiles (user_id, capacity, work_days, work_start, work_end, updated_by, updated_at)
                    values (@userId, @capacity, @days, @start, @end, @by, now())
                    on conflict (user_id) do update set capacity = excluded.capacity, work_days = excluded.work_days, work_start = excluded.work_start,
                      work_end = excluded.work_end, updated_by = excluded.updated_by, updated_at = now()
                    """, new { userId, capacity = input.Capacity, days = days?.Select(d => (short)d).ToArray(), start, end, by = me.Id }, ct));
            var after = skills.Select(s => $"{known[s.SkillId]}:{s.Level}").Order(StringComparer.Ordinal).ToArray();
            await audit.Log(who, "org.user_work_changed", "user", userId.ToString(), new
            {
                user = name, skillsBefore = before, skills = after, capacity = input.Capacity, workDays = days, workStart = start, workEnd = end,
            }, tx: tx, ct: ct);
        }, ct);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/skills", "identity");
        g.MapGet("/", async (UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            return Results.Ok(await skills.List(ct));
        });
        g.MapPost("/", async (SkillInput input, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            return Results.Ok(new { id = await skills.Create(who, input, ct) });
        });
        g.MapPut("/{id:guid}", async (Guid id, SkillInput input, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await skills.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageOrgChart, ct);
            await skills.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/people", async (string? q, Guid? skillId, int? minLevel, int? page, int? pageSize, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            return Results.Ok(await skills.People(q, skillId, minLevel, page ?? 1, pageSize ?? 50, ct));
        });
        g.MapGet("/people/{userId:guid}", async (Guid userId, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            return Results.Ok(await skills.Work(userId, ct));
        });
        g.MapPut("/people/{userId:guid}", async (Guid userId, WorkInput input, UserContext who, AccessService access, SkillService skills, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageOrgChart, Perm.ManageUsers);
            await skills.SetWork(who, userId, input, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
