using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Identity;
using Raval.Modules.Reports;

namespace Raval.Modules.Demo;

/// <summary>
/// The seeder core (docs/spec/DEMO.md §4.1): refuses a database that already has demo accounts, builds the directory
/// (§4.3) and the settings (§4.2) through the identity and settings services, then runs every <see cref="IDemoWorkspace"/>
/// by <see cref="IDemoWorkspace.Order"/> — all Seed, then all SeedCases on the demo's clock (<see cref="DemoContext.At"/>; their
/// times are given in <see cref="DemoTimes"/> once all are seeded) — and writes the people's demo hints.
/// SQL only where no service exists: the demo flag (iam.users.demo has no API, by design).
/// </summary>
public static partial class DemoSeeder
{
    /// <summary>The notice of demo mode (§4.2): the banner prints «نسخهٔ نمایشی» itself and this after it.</summary>
    public const string Notice = "همهٔ نام‌ها و داده‌ها ساختگی‌اند.";

    /// <summary>How long the demo keeps a report's result (§4.2): seconds, not the minute of an installation, so a case moved on
    /// in the presentation is in the dashboard's next run.</summary>
    public const int ReportCacheSeconds = 5;

    /// <summary>The workspaces of the demo in the order they are seeded (every <see cref="IDemoWorkspace"/> in the assembly).</summary>
    public static IReadOnlyList<IDemoWorkspace> Workspaces() =>
        [.. typeof(DemoSeeder).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IDemoWorkspace).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) is not null)
            .Select(t => (IDemoWorkspace)Activator.CreateInstance(t)!)
            .OrderBy(w => w.Order).ThenBy(w => w.Key, StringComparer.Ordinal)];

    private static async partial Task<DemoSeedResult> RunCore(IServiceProvider root, DemoSeedOptions options, CancellationToken ct)
    {
        var db = root.GetRequiredService<Db>();
        if (await db.Scalar<bool>("select exists(select 1 from iam.users where demo)", ct: ct))
            throw new InvalidOperationException("demo: this database already has demo accounts; the demo is seeded once, into a fresh database");
        var taken = (await db.Query<string>("select username::text from iam.users where deleted_at is null and username = any(@names::citext[])",
            new { names = DemoDirectory.People.Select(p => p.Username).ToArray() }, ct)).ToList();
        if (taken.Count > 0)
            throw new InvalidOperationException($"demo: the database already has accounts named {string.Join(", ", taken)}; the demo is seeded into a fresh database");

        var ctx = new DemoContext(root, options);
        await BuildDirectory(ctx, options, ct);
        await ApplySettings(ctx, ct);
        await AddHolidays(ctx, ct);
        var workspaces = Workspaces();
        foreach (var w in workspaces) await w.Seed(ctx, ct);
        if (options.SampleCases)
        {
            // each workspace's cases on the demo's clock (DemoContext.At): the next starts on the real one again
            await ctx.StartClock(ct);
            try
            {
                foreach (var w in workspaces)
                {
                    await w.SeedCases(ctx, ct);
                    await ctx.Present(ct);
                }
            }
            finally { ctx.ReleaseClock(); }
            await DemoTimes.Apply(ctx, ct);
        }
        await WriteHints(ctx, ct);
        return new DemoSeedResult(ctx.Users, ctx.Workspaces, ctx.Forms, ctx.Processes, ctx.Cases, ctx.Records, ctx.Documents, ctx.Notes);
    }

    // ------------------------------------------------------------------------------------------ directory (§4.3)
    private static async Task BuildDirectory(DemoContext ctx, DemoSeedOptions options, CancellationToken ct)
    {
        UserInput Input(DemoDirectory.PersonDef p, Guid unit) => new()
        {
            Username = p.Username, DisplayName = p.Name, Email = p.Email, Mobile = p.Mobile, EmployeeNo = p.EmployeeNo, Title = p.Title,
            OrgUnitId = unit, Password = options.Password, MustChangePassword = false,
        };

        // the administrator first, as the system (only a system administrator, or the system, makes one), with the system
        // administrator level on the root as the first-admin setup gives it; everything after is done as them
        var adminDef = DemoDirectory.Person(AdminUsername);
        await ctx.AsSystem(sp => sp.GetRequiredService<UserService>().Create(UserContext.System(), Input(adminDef, Seeder.RootOrgUnit) with { IsSystemAdmin = true }, ct));
        await ctx.Refresh(ct);
        await ctx.Grant(WellKnown.SystemSecurable, DemoPrincipal.Person(AdminUsername), BuiltinLevels.SystemAdmin.Code, "مدیر سامانهٔ نسخهٔ نمایشی", ct: ct);

        // units (no managers yet: they are people of the units), then the people in them, then the managers
        var sort = 0;
        foreach (var u in DemoDirectory.Units)
        {
            var parent = ctx.Unit(u.Parent);
            await ctx.With(AdminUsername, (sp, who) => sp.GetRequiredService<OrgService>()
                .Create(who, new OrgUnitInput(parent, u.Name, u.Key, "department", null, sort++, null, null), ct));
            await ctx.Refresh(ct);
        }
        var created = new List<Guid>();
        foreach (var p in DemoDirectory.People.Where(p => p.Username != AdminUsername))
        {
            var (id, _) = await ctx.With(AdminUsername, (sp, who) => sp.GetRequiredService<UserService>().Create(who, Input(p, ctx.Unit(p.Unit)), ct));
            created.Add(id);
        }
        await ctx.Refresh(ct);
        await ctx.With(AdminUsername, async (sp, who) =>
        {
            var org = sp.GetRequiredService<OrgService>();
            await org.Update(who, Seeder.RootOrgUnit, new OrgUnitInput(null, DemoDirectory.OrganisationName, "ROOT", "organization",
                ctx.User(DemoDirectory.RootManager), null, "سازمان ساختگی نسخهٔ نمایشی", null), ct);
            foreach (var u in DemoDirectory.Units)
                await org.Update(who, ctx.Unit(u.Key), new OrgUnitInput(null, u.Name, u.Key, "department", ctx.User(u.Manager), null, null, null), ct);
        });

        // business roles, each held in its holder's unit
        foreach (var r in DemoDirectory.Roles)
            await ctx.With(AdminUsername, async (sp, who) =>
            {
                var org = sp.GetRequiredService<OrgService>();
                var roleId = await org.CreateRole(who, new RoleInput(r.Code, r.Name, r.Description, null), ct);
                foreach (var h in r.Holders)
                    await org.AddHolder(who, new HolderInput(ctx.User(h), roleId, ctx.Unit(DemoDirectory.Person(h).Unit), null, null), ct);
            });

        // groups and their members
        foreach (var g in DemoDirectory.Groups)
            await ctx.With(AdminUsername, async (sp, who) =>
            {
                var groups = sp.GetRequiredService<GroupService>();
                var groupId = await groups.Create(who, new GroupInput(g.Name, g.Description, "local", null, null), ct);
                await groups.AddMembers(who, groupId, [.. g.Members.Distinct().Select(ctx.User)], null, ct);
            });

        // the demo flag (no API sets it): every account but the former employees, who are disabled — they left
        var accounts = DemoDirectory.Accounts.Select(p => ctx.User(p.Username)).ToArray();
        await ctx.Service<Db>().Exec("update iam.users set demo = true where id = any(@accounts)", new { accounts }, ct);
        ctx.Service<AccessService>().InvalidatePrincipals();
        foreach (var p in DemoDirectory.People.Where(p => p.Former))
            await ctx.With(AdminUsername, (sp, who) => sp.GetRequiredService<UserService>().SetStatus(who, ctx.User(p.Username), false, "پایان همکاری", ct));
        await ctx.Refresh(ct);
        ctx.CountUsers(created.Count + 1);
        ctx.Note($"{DemoDirectory.Accounts.Count()} demo accounts share the password of the package; «{AdminUsername}» is the system administrator.");
    }

    // ------------------------------------------------------------------------------------------ settings (§4.2)
    private static async Task ApplySettings(DemoContext ctx, CancellationToken ct)
    {
        await Save<DemoSettings>(ctx, "demo", s =>
        {
            s.Enabled = true;
            s.Notice = Notice;
        }, ct);
        await Save<GeneralSettings>(ctx, "general", s =>
        {
            s.OrgName = DemoDirectory.OrganisationName;
            s.OrgNameEn = "Sample Bank";
        }, ct);
        await Save<SecuritySettings>(ctx, "security", s =>
        {
            s.MfaRequired = "none";
            s.PasswordMaxAgeDays = 0;
            s.IpAllowList.Clear();
            s.NetworkRules.Clear();
            s.SessionMaxHours = Math.Max(s.SessionMaxHours, 8);
            s.SessionIdleMinutes = Math.Max(s.SessionIdleMinutes, 8 * 60);
        }, ct);
        await Save<ReportSettings>(ctx, "reports", s => s.CacheSeconds = Math.Min(s.CacheSeconds, ReportCacheSeconds), ct);
    }

    /// <summary>
    /// The fixed solar holidays of the build's Jalali year, the year before and the year after, as «تقویم کاری» adds a year's
    /// (audited as the administrator): the server seeds only this and next year's at start-up, and the sample history — the
    /// cases' weeks before <see cref="DemoContext.HistoryEnd"/>, the lists' records and the documents months back — reaches
    /// into the year before when the package is built in its first months, across Nowruz. The cases' clock reads the calendar
    /// after this (<see cref="DemoContext.StartClock"/>).
    /// </summary>
    private static async Task AddHolidays(DemoContext ctx, CancellationToken ct)
    {
        var (year, _, _) = Jalali.Parts(ctx.BuiltAt);
        var audit = ctx.Service<AuditService>();
        foreach (var y in new[] { year - 1, year, year + 1 })
            await ctx.Service<Db>().Tx(async (_, tx) =>
            {
                var added = await Seeder.AddFixedHolidays(tx, y, ct);
                if (added > 0)
                    await audit.Log(ctx.Admin, "calendar.fixed_holidays_added", "holiday", y.ToString(CultureInfo.InvariantCulture), new { added }, tx: tx, ct: ct);
            }, ct);
        ctx.Service<BusinessCalendar>().Invalidate();
    }

    /// <summary>Saves a section as the administrator and audits it in the same transaction, as the settings page does.</summary>
    private static async Task Save<T>(DemoContext ctx, string key, Action<T> change, CancellationToken ct) where T : class, new()
    {
        var admin = ctx.Admin;
        var settings = ctx.Service<SettingsService>();
        var audit = ctx.Service<AuditService>();
        await ctx.Service<Db>().Tx(async (_, tx) =>
        {
            var saved = await settings.Update(change, admin.Id, ct);
            await audit.Write(admin, "settings.changed", "settings", key, new { version = saved.Version, restoredFrom = (Guid?)null, changes = saved.Changes }, tx: tx, ct: ct);
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ hints
    /// <summary>attributes.demoHint of every person a workspace named (<see cref="DemoContext.Hint"/>), for the quick sign-in.</summary>
    private static async Task WriteHints(DemoContext ctx, CancellationToken ct)
    {
        foreach (var (username, hints) in ctx.HintsByUser)
            await ctx.With(AdminUsername, (sp, who) => sp.GetRequiredService<UserService>()
                .SetAttributes(who, ctx.User(username), new JsonObject { ["demoHint"] = new JsonArray([.. hints.Select(h => (JsonNode?)h)]) }, ct));
    }
}
