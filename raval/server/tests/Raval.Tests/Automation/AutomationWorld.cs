using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Automation;

/// <summary>
/// The people and the workspace automation tests share (one per fixture): a system administrator, a designer
/// (Design on the workspace — manages rules), a clerk of a branch (Contribute), the branch manager (Read) and an
/// outsider. Each test makes its own forms, so rules of one test never see records of another.
/// </summary>
public sealed record AutomationWorld(
    HttpClient Admin, Guid AdminId,
    HttpClient Designer, Guid DesignerId,
    HttpClient Clerk, Guid ClerkId,
    HttpClient Manager, Guid ManagerId,
    HttpClient Outsider, Guid OutsiderId,
    Guid UnitId, Guid Workspace, Guid WorkspaceSecurable)
{
    private static readonly Dictionary<AutomationTestApp, AutomationWorld> Worlds = [];
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public const string LoanSchema = """
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"currency","key":"amount","label":"مبلغ"},
          {"type":"select","key":"status","label":"وضعیت","options":[
            {"value":"registered","label":"ثبت‌شده"},{"value":"needs_approval","label":"نیاز به تأیید"},
            {"value":"approved","label":"تأییدشده"},{"value":"rejected","label":"ردشده"}]},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
          {"type":"user","key":"reviewer","label":"کارشناس"},
          {"type":"textarea","key":"note","label":"یادداشت"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
          {"type":"date","key":"due","label":"سررسید"},
          {"type":"number","key":"counter","label":"شمارنده"}
        ]}
        """;

    public const string LogSchema = """
        {"components":[
          {"type":"text","key":"title","label":"عنوان","required":true},
          {"type":"currency","key":"amount","label":"مبلغ"},
          {"type":"text","key":"source","label":"منبع"}
        ]}
        """;

    public static async Task<AutomationWorld> Of(AutomationTestApp app)
    {
        await Gate.WaitAsync();
        try
        {
            if (Worlds.TryGetValue(app, out var w)) return w;
            var adminId = await app.CreateUser("a_admin", admin: true, displayName: "مدیر سامانه");
            var managerId = await app.CreateUser("a_mgr", displayName: "مدیر شعبه");
            var unit = await app.CreateUnit("شعبهٔ مرکزی", managerId);
            await app.Database.Db.Exec("update iam.users set org_unit_id = @unit where id = @managerId", new { unit, managerId });
            var clerkId = await app.CreateUser("a_clerk", orgUnitId: unit, displayName: "کارمند شعبه");
            var designerId = await app.CreateUser("a_designer", displayName: "طراح");
            var outsiderId = await app.CreateUser("a_out", displayName: "بیرونی");
            var admin = await app.Login("a_admin");
            var ws = await FormsKit.Workspace(admin, "auto");
            var wsSecurable = Guid.Parse((await admin.GetJson($"/api/workspaces/{ws}"))["securableId"]!.GetValue<string>());
            await app.Grant(wsSecurable, designerId, BuiltinLevels.Design.Id);
            await app.Grant(wsSecurable, clerkId, BuiltinLevels.ContributeLevel.Id);
            await app.Grant(wsSecurable, managerId, BuiltinLevels.ReadLevel.Id);
            w = new AutomationWorld(admin, adminId, await app.Login("a_designer"), designerId, await app.Login("a_clerk"), clerkId,
                await app.Login("a_mgr"), managerId, await app.Login("a_out"), outsiderId, unit, ws, wsSecurable);
            Worlds[app] = w;
            return w;
        }
        finally { Gate.Release(); }
    }

    private static int _forms;

    /// <summary>A fresh published loan form in the shared workspace.</summary>
    public async Task<Guid> Loan(string prefix = "loan") =>
        await FormsKit.Form(Admin, Workspace, $"{prefix}_{Interlocked.Increment(ref _forms)}_{Guid.NewGuid().ToString("N")[..4]}", LoanSchema);

    public async Task<Guid> Log() =>
        await FormsKit.Form(Admin, Workspace, $"log_{Interlocked.Increment(ref _forms)}_{Guid.NewGuid().ToString("N")[..4]}", LogSchema);

    public static async Task<Guid> Record(HttpClient c, Guid form, object data, string? status = null) =>
        Guid.Parse((await FormsKit.Create(c, form, data, status))["id"]!.GetValue<string>());

    public static async Task Update(HttpClient c, Guid form, Guid record, object data, string? status = null)
    {
        var r = await c.PutAsJsonAsync($"/api/forms/{form}/records/{record}", new { data, status });
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"update failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
    }

    public static async Task Comment(HttpClient c, Guid form, Guid record, string body) =>
        await c.PostJson($"/api/forms/{form}/records/{record}/comments", new { body });

    public static UserContext Ctx(Guid userId, string name = "u", bool admin = false) =>
        UserContext.For(new SessionUser(userId, name, name, null, admin, true, false, "test"));
}
