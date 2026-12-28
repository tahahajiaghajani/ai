using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Seed;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

public sealed record SeedRecord(Guid Id, DateTime CreatedAt, string Branch, string LoanType, string Status, decimal Amount, string NationalCode, Guid CreatedBy, bool Shared, bool Vip);
public sealed record SeedInstance(Guid Id, DateTime Started, string Variant, Guid Initiator, string Status);

/// <summary>
/// Realistic data for report and analytics tests: two branches, people with different access, a published loan
/// form with ~180 records over twelve months (plus drafts, deleted rows and one record shared item-level), and a
/// loan-approval process with a model, 48 cases over six months (normal, rejected, rework, deviating and open),
/// their tasks and activity log.
/// </summary>
public sealed class ReportSeed
{
    public required TestApp App { get; init; }
    public Guid Admin, Analyst, TehranReader, Outsider, Submitter, Monitor, Clerk1, Clerk2, Manager, Nobody;
    public Guid UnitTehran, UnitIsfahan;
    public Guid Workspace, WorkspaceSec;
    public Guid Form, FormSec;
    public Guid Process, ProcessSec, Version;
    /// <summary>When the seed ran: the form records hang off it.</summary>
    public DateTime Now;
    /// <summary>
    /// The instant the process cases hang off: the last <see cref="WorkingTimeOfTheWeek"/> before the seed ran that is no
    /// holiday. Their steps then fall on the same weekdays and hours whenever the tests run, so their working time (office
    /// hours, weekends) is the same; tests that read it freeze the engine's clock (ProcessClock) here.
    /// </summary>
    public DateTime ProcessNow;
    /// <summary>Tuesday 13:00 Tehran time: in office hours, and the reviews of half the cases fall in office hours a day before.</summary>
    public static readonly (DayOfWeek Day, TimeSpan Time) WorkingTimeOfTheWeek = (DayOfWeek.Tuesday, new TimeSpan(13, 0, 0));

    /// <summary>The last <see cref="WorkingTimeOfTheWeek"/> (Tehran time) at or before <paramref name="utc"/> on a day that is
    /// not one of <paramref name="holidays"/>.</summary>
    public static DateTime LastWorkingTimeOfTheWeek(DateTime utc, IReadOnlySet<DateOnly>? holidays = null)
    {
        var local = Jalali.ToTehran(utc);
        var at = local.Date + WorkingTimeOfTheWeek.Time;
        while (at.DayOfWeek != WorkingTimeOfTheWeek.Day || at > local || holidays?.Contains(DateOnly.FromDateTime(at)) == true) at = at.AddDays(-1);
        return Jalali.FromTehran(at);
    }

    /// <summary>The variant of the k-th case (k = 0 … 47).</summary>
    public static string VariantOf(int k) => (k % 6) switch
    {
        0 or 1 or 2 => "approve",
        3 => k % 12 == 9 ? "deviate" : "reject",
        4 => "rework",
        _ => "open",
    };

    /// <summary>The user steps of a variant: node, who performs it (1 = Clerk1, 2 = Clerk2, 3 = Manager) and hours; an hour of
    /// waiting goes before each.</summary>
    public static (string Node, int Actor, double Hours)[] StepsOf(string variant) => variant switch
    {
        "approve" => [("review", 1, 4.0), ("approve", 3, 20.0)],
        "reject" => [("review", 2, 6.0), ("reject", 3, 2.0)],
        "rework" => [("review", 1, 3.0), ("approve", 3, 10.0), ("review", 1, 2.0), ("approve", 3, 5.0)],
        "deviate" => [("review", 2, 5.0)],
        _ => [],
    };

    /// <summary>When the k-th case started, the cases hanging off <paramref name="now"/>: 84 hours apart.</summary>
    public static DateTime StartOf(DateTime now, int k) => now.AddHours(-(k * 84 + 30));

    /// <summary>The completed user steps of the 48 cases had they hung off <paramref name="now"/> (node, created, completed).</summary>
    public static IEnumerable<(string Node, DateTime Created, DateTime Completed)> CompletedSteps(DateTime now)
    {
        for (var k = 0; k < 48; k++)
        {
            var t = StartOf(now, k);
            foreach (var (node, _, hours) in StepsOf(VariantOf(k)))
            {
                t = t.AddHours(1);
                yield return (node, t, t.AddHours(hours));
                t = t.AddHours(hours);
            }
        }
    }
    public readonly List<SeedRecord> Records = [];
    public readonly List<SeedInstance> Instances = [];
    public const string FormKey = "loan";
    public const string Dataset = "form:loan";

    public static readonly JsonObject Schema = JsonNode.Parse("""
        {"components":[
          {"type":"section","key":"s1","label":"مشخصات","components":[
            {"type":"text","key":"applicantName","label":"نام متقاضی"},
            {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
            {"type":"select","key":"branch","label":"شعبه","options":[{"value":"tehran","label":"تهران"},{"value":"isfahan","label":"اصفهان"},{"value":"mashhad","label":"مشهد"}]}
          ]},
          {"type":"columns","key":"c1","columns":[
            {"width":12,"components":[
              {"type":"currency","key":"amount","label":"مبلغ وام"},
              {"type":"select","key":"loanType","label":"نوع وام","options":[{"value":"home","label":"مسکن"},{"value":"car","label":"خودرو"},{"value":"personal","label":"شخصی"}]}
            ]},
            {"width":12,"components":[
              {"type":"radio","key":"decision","label":"نتیجه بررسی","options":[{"value":"approved","label":"تأیید شده"},{"value":"pending","label":"در انتظار"},{"value":"rejected","label":"رد شده"}]},
              {"type":"number","key":"installments","label":"تعداد اقساط","decimals":0},
              {"type":"date","key":"requestDate","label":"تاریخ درخواست"},
              {"type":"checkbox","key":"vip","label":"مشتری ویژه"},
              {"type":"file","key":"attachment","label":"پیوست"}
            ]}
          ]}
        ]}
        """)!.AsObject();

    public static UserContext Who(Guid id, string name = "u") => UserContext.For(new SessionUser(id, name, name, null, false, true, false, "t"));

    private static async Task Assign(NpgsqlConnection c, NpgsqlTransaction tx, Guid securable, string type, Guid? principal, Guid level, JsonNode? rowFilter = null) =>
        await c.ExecuteAsync(tx.Cmd("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter)
            values (gen_random_uuid(), @securable, @type, @principal, @level, @rf)
            """, new { securable, type, principal, level, rf = new Jsonb(rowFilter) }));

    public static async Task<ReportSeed> Create(TestApp app)
    {
        var s = new ReportSeed { App = app };
        var db = app.Database.Db;
        s.Now = DateTime.UtcNow;
        var holidays = (await db.Query<DateTime>("select day::timestamp from core.holidays")).Select(DateOnly.FromDateTime).ToHashSet();
        s.ProcessNow = LastWorkingTimeOfTheWeek(s.Now, holidays);
        s.UnitTehran = Guid.CreateVersion7();
        s.UnitIsfahan = Guid.CreateVersion7();
        await db.Exec("""
            insert into iam.org_units (id, parent_id, name, code, kind, path) values
              (@t, @root, 'شعبه ونک', 'B-TEH', 'branch', array[@root, @t]::uuid[]),
              (@i, @root, 'شعبه اصفهان', 'B-ISF', 'branch', array[@root, @i]::uuid[])
            """, new { t = s.UnitTehran, i = s.UnitIsfahan, root = Seeder.RootOrgUnit });
        s.Admin = await app.CreateUser("rpt_admin", admin: true, displayName: "مدیر سامانه");
        s.Analyst = await app.CreateUser("rpt_analyst", orgUnitId: s.UnitTehran, displayName: "تحلیلگر");
        s.TehranReader = await app.CreateUser("rpt_tehran", orgUnitId: s.UnitTehran, displayName: "خواننده تهران");
        s.Outsider = await app.CreateUser("rpt_outsider", orgUnitId: s.UnitIsfahan, displayName: "بیرونی");
        s.Submitter = await app.CreateUser("rpt_submitter", orgUnitId: s.UnitIsfahan, displayName: "متقاضی");
        s.Monitor = await app.CreateUser("rpt_monitor", orgUnitId: s.UnitTehran, displayName: "ناظر فرایند");
        s.Clerk1 = await app.CreateUser("rpt_clerk1", orgUnitId: s.UnitTehran, displayName: "علی رضایی");
        s.Clerk2 = await app.CreateUser("rpt_clerk2", orgUnitId: s.UnitIsfahan, displayName: "مریم احمدی");
        s.Manager = await app.CreateUser("rpt_manager", orgUnitId: s.UnitTehran, displayName: "رئیس شعبه");
        s.Nobody = await app.CreateUser("rpt_nobody", displayName: "بدون دسترسی");

        s.Workspace = Guid.CreateVersion7();
        s.Form = Guid.CreateVersion7();
        s.Process = Guid.CreateVersion7();
        s.Version = Guid.CreateVersion7();
        var securables = app.Services.GetRequiredService<Securables>();
        await db.Tx(async (c, tx) =>
        {
            s.WorkspaceSec = await securables.Create(tx, "workspace", WellKnown.SystemSecurable, "وام‌ها", s.Admin, s.Workspace);
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = id where id = @id", new { id = s.WorkspaceSec }));
            await c.ExecuteAsync(tx.Cmd("insert into core.workspaces (id, securable_id, key, name) values (@id, @sid, 'loans', 'وام‌ها')", new { id = s.Workspace, sid = s.WorkspaceSec }));
            await Assign(c, tx, s.WorkspaceSec, "user", s.Analyst, BuiltinLevels.Design.Id);
            await Assign(c, tx, s.WorkspaceSec, "user", s.TehranReader, BuiltinLevels.ReadLevel.Id);

            // form with its own ACL: analyst designs, the Tehran reader sees only Tehran rows, the submitter only submits
            s.FormSec = await securables.Create(tx, "form", s.WorkspaceSec, "درخواست وام", s.Admin, s.Workspace);
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = id where id = @id", new { id = s.FormSec }));
            await Assign(c, tx, s.FormSec, "user", s.Analyst, BuiltinLevels.Design.Id);
            await Assign(c, tx, s.FormSec, "user", s.TehranReader, BuiltinLevels.ReadLevel.Id, JsonNode.Parse("""{"field":"branch","op":"eq","value":"tehran"}"""));
            await Assign(c, tx, s.FormSec, "user", s.Submitter, BuiltinLevels.Submit.Id);
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.forms (id, workspace_id, securable_id, key, title, kind, status, current_version, draft_schema)
                values (@id, @ws, @sid, 'loan', 'درخواست وام', 'form', 'published', 1, @schema)
                """, new { id = s.Form, ws = s.Workspace, sid = s.FormSec, schema = new Jsonb(Schema) }));
            await c.ExecuteAsync(tx.Cmd("insert into forms.form_versions (form_id, version, schema) values (@id, 1, @schema)", new { id = s.Form, schema = new Jsonb(Schema) }));

            // process with its own ACL: analyst designs (monitors), the monitor user monitors
            s.ProcessSec = await securables.Create(tx, "process", s.WorkspaceSec, "تأیید وام", s.Admin, s.Workspace);
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = id where id = @id", new { id = s.ProcessSec }));
            await Assign(c, tx, s.ProcessSec, "user", s.Analyst, BuiltinLevels.Design.Id);
            await Assign(c, tx, s.ProcessSec, "user", s.Monitor, BuiltinLevels.Monitor.Id);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, status, current_version) values (@id, @ws, @sid, 'loan-approval', 'تأیید وام', 'published', 1)
                """, new { id = s.Process, ws = s.Workspace, sid = s.ProcessSec }));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.process_versions (id, process_id, version, bpmn_xml, model) values (@id, @p, 1, '<definitions/>', @model)",
                new { id = s.Version, p = s.Process, model = new Jsonb(Model) }));
        });
        await s.SeedRecords(db);
        await s.SeedProcess(db);
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        app.Services.GetRequiredService<Catalog>().Invalidate();
        app.Services.GetRequiredService<ReportCache>().Clear();
        return s;
    }

    public static readonly JsonObject Model = JsonNode.Parse("""
        {"nodes":[
          {"id":"start","type":"startEvent","name":"شروع"},
          {"id":"review","type":"userTask","name":"بررسی کارشناس"},
          {"id":"gw","type":"exclusiveGateway"},
          {"id":"approve","type":"userTask","name":"تأیید رئیس"},
          {"id":"reject","type":"userTask","name":"رد درخواست"},
          {"id":"gw2","type":"exclusiveGateway"},
          {"id":"end","type":"endEvent","name":"پایان"}],
         "flows":[
          {"id":"f1","source":"start","target":"review"},
          {"id":"f2","source":"review","target":"gw"},
          {"id":"f3","source":"gw","target":"approve"},
          {"id":"f4","source":"gw","target":"reject"},
          {"id":"f5","source":"approve","target":"gw2"},
          {"id":"f6","source":"gw2","target":"end"},
          {"id":"f7","source":"gw2","target":"review"},
          {"id":"f8","source":"reject","target":"end"}]}
        """)!.AsObject();

    private async Task SeedRecords(Db db)
    {
        string[] branches = ["tehran", "tehran", "isfahan", "mashhad", "tehran", "isfahan"];
        string[] types = ["home", "car", "personal"];
        string[] decisions = ["approved", "pending", "rejected", "approved"];
        await db.Tx(async (c, tx) =>
        {
            for (var i = 0; i < 180; i++)
            {
                var id = Guid.CreateVersion7();
                var created = Now.AddHours(-(i * 47 + 5));
                var branch = branches[i % branches.Length];
                var amount = 50_000_000m + (i % 7) * 25_000_000m;
                var nc = $"00{i:D8}";
                var by = i % 10 == 0 ? Submitter : Clerk1;
                var shared = i == 7;
                var vip = i % 5 == 0;
                Guid? sec = null;
                if (shared)
                {
                    // item-level permissions: only the outsider (and admins) read this record
                    sec = Guid.CreateVersion7();
                    await c.ExecuteAsync(tx.Cmd("insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, title) values (@id, 'record', @p, @id, false, @ws, 'r')",
                        new { id = sec, p = FormSec, ws = Workspace }));
                    await Assign(c, tx, sec.Value, "user", Outsider, BuiltinLevels.ReadLevel.Id);
                }
                var local = Jalali.ToTehran(created);
                var data = new JsonObject
                {
                    ["applicantName"] = $"متقاضی {i}",
                    ["nationalCode"] = nc,
                    ["branch"] = branch,
                    // a few amounts typed with Persian digits and separators, as people do
                    ["amount"] = i % 25 == 3 ? JsonValue.Create(PersianText.FormatNumber(amount)) : JsonValue.Create(amount),
                    ["loanType"] = types[i % 3],
                    ["decision"] = decisions[i % 4],
                    ["installments"] = 12 + i % 3 * 12,
                    ["requestDate"] = local.ToString("yyyy-MM-dd"),
                    ["vip"] = vip,
                };
                await c.ExecuteAsync(tx.Cmd("""
                    insert into forms.records (id, form_id, form_version, number, data, status, securable_id, owner_id, org_unit_id, created_by, created_at, updated_at)
                    values (@id, @form, 1, @number, @data, 'submitted', @sec, @by, @unit, @by, @created, @created)
                    """, new { id, form = Form, number = $"L-{i:D4}", data = new Jsonb(data), sec, by, unit = branch == "tehran" ? UnitTehran : UnitIsfahan, created }));
                Records.Add(new SeedRecord(id, created, branch, types[i % 3], decisions[i % 4], amount, nc, by, shared, vip));
            }
            // drafts and deleted rows never count
            for (var i = 0; i < 3; i++)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into forms.records (id, form_id, form_version, data, status, created_by, created_at) values (gen_random_uuid(), @form, 1, @data, 'draft', @by, now())
                    """, new { form = Form, data = new Jsonb(new JsonObject { ["branch"] = "tehran", ["amount"] = 999_000_000 }), by = Clerk1 }));
            for (var i = 0; i < 2; i++)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into forms.records (id, form_id, form_version, data, status, created_by, created_at, deleted_at) values (gen_random_uuid(), @form, 1, @data, 'submitted', @by, now(), now())
                    """, new { form = Form, data = new Jsonb(new JsonObject { ["branch"] = "tehran", ["amount"] = 999_000_000 }), by = Clerk1 }));
        });
    }

    private async Task SeedProcess(Db db)
    {
        await db.Tx(async (c, tx) =>
        {
            for (var k = 0; k < 48; k++)
            {
                var id = Guid.CreateVersion7();
                var start = StartOf(ProcessNow, k);
                var variant = VariantOf(k);
                var steps = StepsOf(variant).Select(x => (x.Node, x.Actor switch { 1 => Clerk1, 2 => Clerk2, _ => Manager }, x.Hours)).ToArray();
                var initiator = k % 4 == 0 ? Submitter : Clerk1;
                var status = variant == "open" ? "active" : "completed";
                var t = start;
                var log = new List<(string Node, string Type, string? Name, DateTime S, DateTime? E, Guid? Actor)>
                {
                    ("start", "startEvent", "شروع", t, t, null),
                };
                foreach (var (node, actor, hours) in steps)
                {
                    t = t.AddHours(1); // waiting before each step
                    var name = node switch { "review" => "بررسی کارشناس", "approve" => "تأیید رئیس", _ => "رد درخواست" };
                    log.Add((node, "userTask", name, t, t.AddHours(hours), actor));
                    t = t.AddHours(hours);
                    if (node == "review") log.Add(("gw", "exclusiveGateway", null, t, t, null));
                    if (node == "approve") log.Add(("gw2", "exclusiveGateway", null, t, t, null));
                }
                DateTime? ended = status == "completed" ? t.AddMinutes(1) : null;
                if (ended is not null) log.Add(("end", "endEvent", "پایان", ended.Value, ended.Value, null));
                await c.ExecuteAsync(tx.Cmd("""
                    insert into bpm.instances (id, process_id, version_id, number, title, status, initiator_id, org_unit_id, started_at, ended_at, due_at)
                    values (@id, @p, @v, @number, @title, @status, @initiator, @unit, @start, @ended, @due)
                    """, new { id, p = Process, v = Version, number = $"1405-{k:D4}", title = $"پرونده {k}", status, initiator, unit = UnitTehran, start, ended, due = start.AddHours(72) }));
                // participants as the engine records them: the initiator, then assignees and performers of each step
                await c.ExecuteAsync(tx.Cmd("insert into bpm.participants (instance_id, user_id, role) values (@id, @initiator, 'initiator')", new { id, initiator }));
                foreach (var e in log)
                {
                    Guid? taskId = null;
                    if (e.Type == "userTask")
                    {
                        taskId = Guid.CreateVersion7();
                        await c.ExecuteAsync(tx.Cmd("""
                            insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, completed_at, completed_by, due_at, outcome)
                            values (@tid, @id, @p, @node, @name, @actor, 'completed', @s, @e, @actor, @due, @outcome)
                            """, new { tid = taskId, id, p = Process, node = e.Node, name = e.Name, actor = e.Actor, s = e.S, e = e.E, due = e.S.AddHours(24),
                            outcome = e.Node == "reject" ? "reject" : "approve" }));
                        await c.ExecuteAsync(tx.Cmd("""
                            insert into bpm.participants (instance_id, user_id, role) values (@id, @actor, 'assignee'), (@id, @actor, 'performer') on conflict do nothing
                            """, new { id, actor = e.Actor }));
                    }
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into bpm.activity_log (instance_id, process_id, version_id, node_id, node_type, node_name, task_id, started_at, ended_at, actor_id)
                        values (@id, @p, @v, @node, @type, @name, @taskId, @s, @e, @actor)
                        """, new { id, p = Process, v = Version, node = e.Node, type = e.Type, name = e.Name, taskId, s = e.S, e = e.E, actor = e.Actor }));
                }
                if (variant == "open")
                {
                    // the open case waits in Clerk2's kartable at "review"
                    var created = start.AddHours(1);
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, candidate_users, status, created_at, due_at)
                        values (gen_random_uuid(), @id, @p, 'review', 'بررسی کارشناس', @actor, array[@actor, @other]::uuid[], 'open', @created, @due)
                        """, new { id, p = Process, actor = Clerk2, other = Clerk1, created, due = created.AddHours(48) }));
                    await c.ExecuteAsync(tx.Cmd("insert into bpm.participants (instance_id, user_id, role) values (@id, @actor, 'assignee') on conflict do nothing", new { id, actor = Clerk2 }));
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into bpm.activity_log (instance_id, process_id, version_id, node_id, node_type, node_name, started_at, actor_id)
                        values (@id, @p, @v, 'review', 'userTask', 'بررسی کارشناس', @created, @actor)
                        """, new { id, p = Process, v = Version, created, actor = Clerk2 }));
                }
                Instances.Add(new SeedInstance(id, start, variant, initiator, status));
            }
        });
    }
}
