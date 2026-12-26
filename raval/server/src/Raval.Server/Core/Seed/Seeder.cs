using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Persian;

namespace Raval.Core.Seed;

/// <summary>Idempotent start-up data: built-in permission levels, the system root securable and its default
/// grants, the root org unit, the default workspace and the fixed solar holidays.</summary>
public static class Seeder
{
    public static readonly Guid DefaultWorkspaceId = new("00000000-0000-0000-0002-000000000001");
    public static readonly Guid DefaultWorkspaceSecurable = new("00000000-0000-0000-0002-000000000002");
    public static readonly Guid RootOrgUnit = new("00000000-0000-0000-0003-000000000001");

    public static async Task Run(Db db, ILogger log, CancellationToken ct = default)
    {
        await db.Tx(async (c, tx) =>
        {
            foreach (var l in BuiltinLevels.All)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.permission_levels (id, code, name, description, permissions, is_builtin, scope, sort)
                    values (@Id, @Code, @Name, @Description, @p, true, @Scope, @Sort)
                    on conflict (id) do update set name = excluded.name, description = excluded.description,
                      permissions = excluded.permissions, scope = excluded.scope, sort = excluded.sort, is_builtin = true
                    """, new { l.Id, l.Code, l.Name, l.Description, p = (long)l.Perms, l.Scope, l.Sort }, ct));

            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.securables (id, type, parent_id, acl_id, inherits, title)
                values (@root, 'system', null, @root, false, 'سامانه')
                on conflict (id) do nothing
                """, new { root = WellKnown.SystemSecurable }, ct));

            // everyone may use the directory pickers
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, reason)
                select @id, @root, 'everyone', null, @lvl, 'پیش‌فرض: جستجوی همکاران'
                where not exists (select 1 from iam.role_assignments where securable_id = @root and principal_type = 'everyone' and permission_level_id = @lvl)
                """, new { id = Uuid7.New(), root = WellKnown.SystemSecurable, lvl = BuiltinLevels.Member.Id }, ct));

            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.org_units (id, parent_id, name, code, kind, path, sort)
                values (@id, null, 'سازمان', 'ROOT', 'organization', array[@id]::uuid[], 0)
                on conflict (id) do nothing
                """, new { id = RootOrgUnit }, ct));

            var hasWs = await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from core.workspaces where id = @id)", new { id = DefaultWorkspaceId }, ct));
            if (!hasWs)
            {
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, title)
                    values (@sid, 'workspace', @root, @sid, false, @wid, 'فضای عمومی')
                    on conflict (id) do nothing
                    """, new { sid = DefaultWorkspaceSecurable, root = WellKnown.SystemSecurable, wid = DefaultWorkspaceId }, ct));
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.workspaces (id, securable_id, key, name, description, icon, color)
                    values (@wid, @sid, 'general', 'فضای عمومی', 'فرم‌ها و فرایندهای همهٔ کارکنان', 'appstore', 'blue')
                    """, new { wid = DefaultWorkspaceId, sid = DefaultWorkspaceSecurable }, ct));
                // everyone can submit forms and start processes here and sees only their own items (row filter)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, reason)
                    values (@id, @sid, 'everyone', null, @lvl, 'پیش‌فرض فضای عمومی')
                    """, new { id = Uuid7.New(), sid = DefaultWorkspaceSecurable, lvl = BuiltinLevels.Submit.Id }, ct));
            }

            // fixed solar holidays of this and next Jalali year (lunar ones are added each year by the administrator)
            var (jy, _, _) = Jalali.Parts(DateTime.UtcNow);
            foreach (var y in new[] { jy, jy + 1 })
                await AddFixedHolidays(tx, y, ct);
        }, ct);
        log.LogInformation("seed data ensured");
    }

    /// <summary>The fixed solar holidays of Jalali <paramref name="year"/> as official holidays, each a day of Tehran; a day
    /// core.holidays has already is kept as it is. Returns how many were added.</summary>
    public static async Task<int> AddFixedHolidays(NpgsqlTransaction tx, int year, CancellationToken ct)
    {
        var added = 0;
        foreach (var (day, title) in FixedHolidaysOf(year))
            added += await tx.Connection!.ExecuteAsync(tx.Cmd("insert into core.holidays (day, title, kind) values (@day, @title, 'official') on conflict (day) do nothing",
                new { day, title }, ct));
        return added;
    }

    /// <summary>The fixed solar holidays of Jalali <paramref name="year"/>, each a day of Tehran (what
    /// <see cref="AddFixedHolidays"/> adds).</summary>
    public static IEnumerable<(DateOnly Day, string Title)> FixedHolidaysOf(int year) =>
        FixedHolidays.Where(h => h.D <= Jalali.DaysInMonth(year, h.M))
            .Select(h => (DateOnly.FromDateTime(Jalali.ToTehran(Jalali.ToUtc(year, h.M, h.D)).Date), h.Title));

    private static readonly (int M, int D, string Title)[] FixedHolidays =
    [
        (1, 1, "نوروز"), (1, 2, "نوروز"), (1, 3, "نوروز"), (1, 4, "نوروز"),
        (1, 12, "روز جمهوری اسلامی"), (1, 13, "روز طبیعت"),
        (3, 14, "رحلت امام خمینی"), (3, 15, "قیام ۱۵ خرداد"),
        (11, 22, "پیروزی انقلاب اسلامی"), (12, 29, "ملی شدن صنعت نفت"),
    ];
}
