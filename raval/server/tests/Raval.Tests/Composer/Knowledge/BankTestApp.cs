using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer;
using Raval.Modules.Forms.Services;
using Raval.Tests.Composer.Pipeline;

namespace Raval.Tests.Composer.Knowledge;

/// <summary>
/// The whole server with the composer's real catalog, directory and compiler, on the shared directory of the evaluation
/// («بانک نمونه», docs/spec/COMPOSER-SCENARIOS.md): units of several kinds, roles held in one unit or in many (and one
/// nobody holds), groups, people (two «محمدی»), skills, published forms and lists with known fields (sensitive ones too),
/// a published process and a decision table. <see cref="Bank"/> holds the ids.
/// </summary>
public class BankTestApp : ComposerTestApp
{
    protected override bool Real => true;

    public BankIds Bank { get; } = new();

    protected override async Task Seed() => await SeedBank();

    protected async Task SeedBank()
    {
        var b = Bank;
        b.Workspace = await Workspace();
        var admin = await AdminCtx();

        // ---------------------------------------------------------------- units (kinds as written in Persian, and one Latin)
        async Task<Guid> Unit(string name, string kind, Guid? parent)
        {
            var id = Guid.NewGuid();
            await Db.Exec("""
                insert into iam.org_units (id, parent_id, name, kind, path)
                values (@id, @parent, @name, @kind, coalesce((select path from iam.org_units where id = @parent), '{}') || @id)
                """, new { id, parent, name, kind });
            b.Units[name] = id;
            return id;
        }
        var hq = await Unit("ستاد مرکزی", "ستاد", null);
        foreach (var d in new[] { "اداره اعتبارات", "اداره حقوقی", "اداره منابع انسانی", "اداره پشتیبانی و تدارکات", "اداره فناوری اطلاعات", "اداره مالی", "اداره بازرسی" })
            await Unit(d, "اداره", hq);
        var region = await Unit("مدیریت امور شعب تهران", "مدیریت", null);
        foreach (var br in new[] { "شعبه ونک", "شعبه تجریش", "شعبه بازار" }) await Unit(br, "branch", region);

        // ---------------------------------------------------------------- people
        async Task<Guid> Person(string name, string username, string title, string unit)
        {
            var id = await CreateUser(username);
            await Db.Exec("update iam.users set display_name = @name, title = @title, org_unit_id = @unit where id = @id",
                new { id, name, title, unit = b.Units[unit] });
            b.People[name] = id;
            return id;
        }
        await Person("احمد احمدی", Name("ahmadi"), "کارشناس اعتبارات", "اداره اعتبارات");
        await Person("علی محمدی", Name("amohammadi"), "رئیس شعبه", "شعبه ونک");
        await Person("رضا محمدی", Name("rmohammadi"), "کارشناس مالی", "اداره مالی");
        await Person("مریم رضایی", Name("rezaei"), "مدیر منابع انسانی", "اداره منابع انسانی");
        await Person("سارا کریمی", Name("karimi"), "کارشناس حقوقی", "اداره حقوقی");
        await Person("حسین موسوی", Name("mousavi"), "مدیر مالی", "اداره مالی");
        await Db.Exec("update iam.org_units set manager_id = @m where id = @u", new { m = b.People["حسین موسوی"], u = b.Units["اداره مالی"] });
        await Db.Exec("update iam.org_units set manager_id = @m where id = @u", new { m = b.People["مریم رضایی"], u = b.Units["اداره منابع انسانی"] });
        // a holder for every branch role: people the directory never names
        async Task<Guid> Extra(string unit) => await Person("کارمند " + unit, Name("staff"), "کارمند", unit);

        // ---------------------------------------------------------------- roles
        async Task Role(string name, string code, params string[] units)
        {
            var id = Guid.NewGuid();
            await Db.Exec("insert into iam.roles (id, code, name) values (@id, @code, @name)", new { id, code, name });
            b.Roles[name] = id;
            foreach (var u in units)
            {
                var holder = name == "رئیس شعبه" && u == "شعبه ونک" ? b.People["علی محمدی"]
                    : name == "کارشناس اعتبارات" && u == "اداره اعتبارات" ? b.People["احمد احمدی"]
                    : name == "کارشناس حقوقی" ? b.People["سارا کریمی"]
                    : name == "مدیر منابع انسانی" ? b.People["مریم رضایی"]
                    : name == "مدیر مالی" ? b.People["حسین موسوی"]
                    : await Extra(u);
                await Db.Exec("insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (@id, @holder, @role, @unit)",
                    new { id = Guid.NewGuid(), holder, role = id, unit = b.Units[u] });
            }
        }
        string[] branches = ["شعبه ونک", "شعبه تجریش", "شعبه بازار"];
        await Role("رئیس شعبه", "branch_head", branches);
        await Role("معاون شعبه", "branch_deputy", branches);
        await Role("کارشناس اعتبارات", "credit_expert", "اداره اعتبارات", "شعبه ونک");
        await Role("کارشناس حقوقی", "legal_expert", "اداره حقوقی");
        await Role("مدیر منابع انسانی", "hr_manager", "اداره منابع انسانی");
        await Role("کارشناس منابع انسانی", "hr_expert", "اداره منابع انسانی");
        await Role("مسئول تدارکات", "procurement", "اداره پشتیبانی و تدارکات");
        await Role("مدیر مالی", "cfo", "اداره مالی");
        await Role("کارشناس فناوری اطلاعات", "it_expert", "اداره فناوری اطلاعات");
        await Role("دبیر کمیته اعتباری", "credit_secretary", "اداره اعتبارات");
        await Role("مدیر امور شعب", "branches_manager", "مدیریت امور شعب تهران");
        await Role("بازرس", "inspector");

        // ---------------------------------------------------------------- groups and skills
        foreach (var g in new[] { "گروه کارشناسان حقوقی", "کمیته اعتباری", "میز خدمت فناوری اطلاعات", "کارپردازان" })
        {
            var id = Guid.NewGuid();
            await Db.Exec("insert into iam.groups (id, name) values (@id, @g)", new { id, g });
            b.Groups[g] = id;
        }
        foreach (var (name, code) in new[] { ("تحلیل اعتبار", "credit_analysis"), ("حقوق قراردادها", "contract_law") })
        {
            var id = Guid.NewGuid();
            await Db.Exec("insert into iam.skills (id, code, name) values (@id, @code, @name)", new { id, code, name });
            b.Skills[name] = id;
        }
        await Db.Exec("insert into iam.user_skills (user_id, skill_id, level) values (@u, @s, 4)", new { u = b.People["سارا کریمی"], s = b.Skills["حقوق قراردادها"] });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();

        // ---------------------------------------------------------------- forms and lists
        await using (var scope = Services.CreateAsyncScope())
        {
            var forms = scope.ServiceProvider.GetRequiredService<FormStore>();
            async Task<Guid> Form(string key, string title, string kind, params JsonObject[] fields)
            {
                var schema = new JsonObject { ["components"] = new JsonArray(fields.Select(f => (JsonNode?)f).ToArray()) };
                var id = await forms.Create(admin, new FormInput(b.Workspace, key, title, null, null, kind, schema));
                await forms.Publish(admin, id, "نسخهٔ نخست");
                b.Forms[key] = id;
                return id;
            }
            static JsonObject F(string key, string label, string type, bool sensitive = false, params string[] options)
            {
                var f = new JsonObject { ["key"] = key, ["label"] = label, ["type"] = type };
                if (sensitive) f["sensitive"] = true;
                if (options.Length > 0)
                    f["options"] = new JsonArray(options.Select((o, i) => (JsonNode?)new JsonObject { ["value"] = "o" + (i + 1), ["label"] = o }).ToArray());
                return f;
            }
            await Form("leave-request", "درخواست مرخصی", "form",
                F("leaveType", "نوع مرخصی", "select", false, "استحقاقی", "استعلاجی", "بدون حقوق"),
                F("fromDate", "از تاریخ", "date"), F("toDate", "تا تاریخ", "date"), F("days", "تعداد روز", "number"),
                F("notes", "توضیحات", "textarea"));
            await Form("customers", "اطلاعات مشتری", "list",
                F("firstName", "نام", "text"), F("lastName", "نام خانوادگی", "text"), F("nationalCode", "کد ملی", "nationalCode", true),
                F("birthDate", "تاریخ تولد", "date"), F("mobile", "شماره همراه", "mobile"), F("address", "نشانی", "textarea"));
            await Form("branches", "شعب", "list", F("branchName", "نام شعبه", "text"), F("branchCode", "کد شعبه", "text"));
            await Form("loan-types", "انواع وام", "list", F("title", "عنوان", "text"));
            await Form("loan-file", "پرونده تسهیلات", "form",
                F("loanAmount", "مبلغ وام", "currency"), F("accountNumber", "شماره حساب", "text"), F("sheba", "شماره شبا", "sheba", true),
                F("nationalCode", "کد ملی", "nationalCode", true), F("mobile", "شماره همراه", "mobile"));

            // ---------------------------------------------------------------- a process and a decision table
            var processes = scope.ServiceProvider.GetRequiredService<ProcessDefinitions>();
            b.Process = await processes.Create(admin, new ProcessInput(b.Workspace, "qarz-loan", "درخواست وام قرض‌الحسنه", "وام قرض‌الحسنه کارکنان", null, null, null), default);
            var model = new SimpleModel
            {
                Key = "qarz-loan", Name = "درخواست وام قرض‌الحسنه",
                Nodes =
                [
                    new SimpleNode { Id = "StartEvent_1", Type = "startEvent", Name = "شروع" },
                    new SimpleNode { Id = "Activity_s1", Type = "userTask", Name = "بررسی کارشناس اعتبارات" },
                    new SimpleNode { Id = "EndEvent_1", Type = "endEvent", Name = "پایان" },
                ],
                Flows = [new SimpleFlow { From = "StartEvent_1", To = "Activity_s1" }, new SimpleFlow { From = "Activity_s1", To = "EndEvent_1" }],
            };
            await processes.SaveDraft(admin, b.Process, BpmnWriter.Write(model), default);
        }
        await Db.Exec("""
            insert into bpm.decisions (id, workspace_id, key, name, definition)
            values (@id, @ws, 'legal-deductions', 'کسورات قانونی', '{"inputs":[],"outputs":[],"rules":[]}')
            """, new { id = Guid.NewGuid(), ws = b.Workspace });
    }

    /// <summary>The catalog and directory of the server (a scope's), as the composer's job reads them.</summary>
    public async Task<T> Knowledge<T>(Func<IComposerCatalog, IComposerDirectory, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IComposerCatalog>(), scope.ServiceProvider.GetRequiredService<IComposerDirectory>());
    }

    /// <summary>Takes the directory pickers (ViewDirectory, which everyone has by default) away from a person: a deny.</summary>
    public async Task DenyDirectory(Guid user)
    {
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, effect)
            values (gen_random_uuid(), @root, 'user', @user, @level, 'deny')
            """, new { root = WellKnown.SystemSecurable, user, level = BuiltinLevels.Member.Id });
        Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        Services.GetRequiredService<AccessService>().InvalidateSecurables();
    }

    /// <summary>A person with the Design level on the bank's workspace; with ViewDirectory (everyone's by default)
    /// unless <paramref name="directory"/> is false.</summary>
    public async Task<(Guid User, UserContext Who)> BankDesigner(bool directory = true)
    {
        var name = Name("bankdesigner");
        var user = await CreateUser(name);
        await Grant(Bank.Workspace, user, BuiltinLevels.Design.Id);
        if (!directory) await DenyDirectory(user);
        return (user, Ctx(user, name));
    }
}

public sealed class BankIds
{
    public Guid Workspace { get; set; }
    public Guid Process { get; set; }
    public Dictionary<string, Guid> Units { get; } = [];
    public Dictionary<string, Guid> People { get; } = [];
    public Dictionary<string, Guid> Roles { get; } = [];
    public Dictionary<string, Guid> Groups { get; } = [];
    public Dictionary<string, Guid> Skills { get; } = [];
    public Dictionary<string, Guid> Forms { get; } = [];
}
