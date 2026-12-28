using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Http;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The engine evaluates a dynamic group's rule each time it loads a person — with their groups by membership only and no
/// network address — and an assignment's condition on each request, with its address; both whenever that is. The
/// measures that keep an administrator who is not a system administrator from handing out (or taking) rights through a
/// profile change or a rule edit, and from touching an account that holds more than they do, must read the rules the
/// same way, at every moment: not once, now, with the address of the request that makes the change.
/// </summary>
public class RulesAtEveryMomentTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    private static JsonNode Rule(string field, string op, JsonNode value) => new JsonObject { ["field"] = field, ["op"] = op, ["value"] = value };

    private static JsonObject All(params JsonNode[] rules) => new() { ["all"] = new JsonArray(rules) };

    private static JsonObject Any(params JsonNode[] rules) => new() { ["any"] = new JsonArray(rules) };

    /// <summary>A moment that has not come yet (tomorrow), as a rule compares env.now with it.</summary>
    private static readonly DateTime Tomorrow = DateTime.UtcNow.AddDays(1);

    private async Task<(HttpClient Sys, HttpClient Sec, Guid SecId)> Admins(string prefix)
    {
        await app.User(prefix + "_sys", admin: true);
        var secId = await app.User(prefix + "_sec", levels: [BuiltinLevels.SecurityAdmin]);
        return (await app.Login(prefix + "_sys"), await app.Login(prefix + "_sec"), secId);
    }

    private static async Task Grant(HttpClient sys, Guid securable, string type, string id, Guid level, JsonNode? condition = null, string effect = "allow")
    {
        var r = await sys.Send(HttpMethod.Post, $"/api/securables/{securable}/permissions",
            new { principalType = type, principalId = id, permissionLevelId = level, condition, effect });
        Assert.True(r.Status == 200, $"grant: {r.Status} {r.Body?.ToJsonString()}");
    }

    private async Task<Guid> Workspace(HttpClient sys, string key, string name)
    {
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key, name })).Str("id"));
        return await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
    }

    private static async Task<string> Dynamic(HttpClient sys, string name, JsonNode rule) =>
        (await sys.PostJson("/api/admin/groups", new { name, kind = "dynamic", rule })).Str("id");

    /// <summary>The person as the engine loads them now.</summary>
    private async Task<PrincipalSet> Loaded(Guid userId)
    {
        var access = app.Get<AccessService>();
        access.InvalidatePrincipals(userId);
        return await access.Principals(userId);
    }

    /// <summary>
    /// A condition that reads the changed attribute and the network: before, it was evaluated once with no address, which
    /// it never holds for, and so not counted.
    /// </summary>
    [DbFact]
    public async Task AProfileChangeCountsConditionsThatAlsoReadTheNetwork()
    {
        var (sys, sec, secId) = await Admins("ma");
        var access = app.Get<AccessService>();
        var ws = await Workspace(sys, "ma-vault", "خزانه (شبکهٔ بانک)");
        var team = (await sys.PostJson("/api/admin/groups", new { name = "تیم امنیت (شبکهٔ بانک)" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{team}/members", new { userIds = new[] { secId } });
        // full control for the team's seniors, from the bank's network
        await Grant(sys, ws, "group", team, BuiltinLevels.FullControl.Id, All(Rule("user.attributes.grade", "eq", "ارشد"), Rule("env.ip", "startsWith", "10.")));

        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = "ارشد" } }));
        Assert.False((await access.EffectiveFor(secId, ws, "10.0.0.7")).Has(Perm.ManagePermissions));
        // a grade the condition does not name is theirs to set, and the grant is real: set by a system administrator,
        // the grade gives full control from the bank's network
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = "پایه" } }));
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = "ارشد" } }));
        access.InvalidatePrincipals(secId);
        Assert.True((await access.EffectiveFor(secId, ws, "10.0.0.7")).Has(Perm.ManagePermissions));
        Assert.False((await access.EffectiveFor(secId, ws, "192.0.2.1")).Has(Perm.ManagePermissions));
    }

    /// <summary>
    /// A dynamic rule that reads the changed attribute and the time: before, it was evaluated once, now, when it answers
    /// the same either way, although it takes the person in from tomorrow on.
    /// </summary>
    [DbFact]
    public async Task AProfileChangeCountsDynamicRulesThatAlsoReadTheTime()
    {
        var (sys, sec, _) = await Admins("mt");
        var clerkId = await app.User("mt_clerk");
        var rule = All(Rule("user.attributes.grade", "eq", "ارشد"), Rule("env.now", "gt", Tomorrow.ToString("O")));
        var seniors = await Dynamic(sys, "ارشدها (از فردا)", rule);
        await Grant(sys, Root, "group", seniors, BuiltinLevels.AiAdmin.Id);

        // the security administrator holds no AI administration to give
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{clerkId}/attributes", new { attributes = new { grade = "ارشد" } }));
        // a grade no rule names, with the time or without it, is theirs to set
        var branch = await Dynamic(sys, "شعبهٔ ویژه (از فردا)", All(Rule("user.attributes.branch", "eq", "ویژه"), Rule("env.now", "gt", Tomorrow.ToString("O"))));
        await Grant(sys, Root, "group", branch, BuiltinLevels.AiAdmin.Id);
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{clerkId}/attributes", new { attributes = new { grade = "پایه" } }));

        // the rule is real: with the grade, the engine takes the clerk in once tomorrow comes (as it reads the rule)
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/admin/users/{clerkId}/attributes", new { attributes = new { grade = "ارشد" } }));
        var clerk = await Loaded(clerkId);
        Assert.DoesNotContain(Guid.Parse(seniors), clerk.Groups);
        Assert.True(ConditionEvaluator.Evaluate(rule, _ => null, clerk.RuleContext(Tomorrow.AddMinutes(1))));
    }

    /// <summary>
    /// A rule edit that takes the acting administrator in as the engine reads it — no network address — although not with
    /// the address of the request that edits it.
    /// </summary>
    [DbFact]
    public async Task ARuleThatTakesTheActorInWithoutAnAddressCountsForThem()
    {
        var (sys, _, secId) = await Admins("mn");
        var access = app.Get<AccessService>();
        var ws = await Workspace(sys, "mn-vault", "خزانه (بی‌نشانی)");
        var keepers = await Dynamic(sys, "نگهبانان (بی‌نشانی)", Rule("user.attributes.post", "eq", "نگهبان"));
        await Grant(sys, ws, "group", keepers, BuiltinLevels.FullControl.Id);
        var rule = Any(Rule("user.attributes.post", "eq", "نگهبان"),
            All(Rule("user.id", "eq", secId.ToString()), new JsonObject { ["field"] = "env.ip", ["op"] = "empty" }));

        // as a real request from the bank's network carries an address (TestServer requests carry none)
        using (var scope = app.Services.CreateScope())
        {
            var who = UserContext.For(new SessionUser(secId, "mn_sec", "mn_sec", null, false, true, false, "test"), "10.0.0.7");
            var groups = scope.ServiceProvider.GetRequiredService<GroupService>();
            // a rule that takes in others only is theirs to write (the group carries no global right)
            await groups.Update(who, Guid.Parse(keepers), new GroupInput("نگهبانان (بی‌نشانی)", null, null, Rule("user.attributes.post", "eq", "نگهبان ارشد"), null), default);
            var e = await Assert.ThrowsAsync<ApiException>(() =>
                groups.Update(who, Guid.Parse(keepers), new GroupInput("نگهبانان (بی‌نشانی)", null, null, rule, null), default));
            Assert.Equal(403, e.Status);
        }
        Assert.False((await access.EffectiveFor(secId, ws, "10.0.0.7")).Has(Perm.ManagePermissions));

        // the rule is real: set by a system administrator, it takes the security administrator in
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/admin/groups/{keepers}", new { name = "نگهبانان (بی‌نشانی)", rule }));
        Assert.Contains(Guid.Parse(keepers), (await Loaded(secId)).Groups);
    }

    /// <summary>A rule edit that takes the acting administrator in from tomorrow on.</summary>
    [DbFact]
    public async Task ARuleThatTakesTheActorInLaterCountsForThem()
    {
        var (sys, sec, secId) = await Admins("ml");
        var ws = await Workspace(sys, "ml-vault", "خزانه (از فردا)");
        var keepers = await Dynamic(sys, "نگهبانان (از فردا)", Rule("user.attributes.post", "eq", "نگهبان"));
        await Grant(sys, ws, "group", keepers, BuiltinLevels.FullControl.Id);
        JsonNode From(Guid who) => Any(Rule("user.attributes.post", "eq", "نگهبان"),
            All(Rule("user.id", "eq", who.ToString()), Rule("env.now", "gt", Tomorrow.ToString("O"))));

        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{keepers}", new { name = "نگهبانان (از فردا)", rule = From(secId) }));
        // the same for someone else concerns only what the group carries globally (nothing here)
        var otherId = await app.User("ml_other");
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{keepers}", new { name = "نگهبانان (از فردا)", rule = From(otherId) }));
        Assert.True(ConditionEvaluator.Evaluate(From(otherId), _ => null, (await Loaded(otherId)).RuleContext(Tomorrow.AddMinutes(1))));
    }

    /// <summary>
    /// Dynamic rules see no dynamic group (the engine evaluates them on the groups by membership): a rule "not in that
    /// dynamic group" takes in its members too. Measured with the actor's dynamic groups, it seemed to leave them out.
    /// </summary>
    [DbFact]
    public async Task ARuleIsMeasuredOnTheGroupsDynamicRulesSee()
    {
        var (sys, sec, secId) = await Admins("mg");
        var ws = await Workspace(sys, "mg-vault", "خزانه (گروه پویا)");
        var named = await Dynamic(sys, "نام‌برده‌ها (گروه پویا)", Rule("user.id", "eq", secId.ToString()));
        var keepers = await Dynamic(sys, "نگهبانان (گروه پویا)", Rule("user.attributes.post", "eq", "نگهبان"));
        await Grant(sys, ws, "group", keepers, BuiltinLevels.FullControl.Id);
        Assert.Contains(Guid.Parse(named), (await Loaded(secId)).Groups);
        var rule = Any(Rule("user.attributes.post", "eq", "نگهبان"),
            All(Rule("user.id", "eq", secId.ToString()), new JsonObject { ["not"] = Rule("user.groups", "contains", named) }));

        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{keepers}", new { name = "نگهبانان (گروه پویا)", rule }));
        // the rule is real: set by a system administrator, it takes the security administrator in
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/admin/groups/{keepers}", new { name = "نگهبانان (گروه پویا)", rule }));
        Assert.Contains(Guid.Parse(keepers), (await Loaded(secId)).Groups);
    }

    /// <summary>
    /// An account that a dynamic group makes an AI administrator from tomorrow on holds more than a security administrator:
    /// its password is not theirs to reset today either (they would sign in as it tomorrow).
    /// </summary>
    [DbFact]
    public async Task AnAccountThatHoldsMoreAtAnotherMomentIsNotOthersToTouch()
    {
        var (sys, sec, _) = await Admins("mp");
        var laterId = await app.User("mp_later");
        var plainId = await app.User("mp_plain");
        var admins = await Dynamic(sys, "مدیران هوش مصنوعی (از فردا)", All(Rule("user.id", "eq", laterId.ToString()), Rule("env.now", "gt", Tomorrow.ToString("O"))));
        await Grant(sys, Root, "group", admins, BuiltinLevels.AiAdmin.Id);

        Assert.DoesNotContain(Guid.Parse(admins), (await Loaded(laterId)).Groups);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/users/{laterId}/reset-password", new { }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/users/{laterId}/disable", new { }));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/users/{plainId}/reset-password", new { }));
    }

    /// <summary>
    /// A dynamic group that denies the acting administrator a workspace from tomorrow on concerns them today: deleting it
    /// would take away a deny that names them.
    /// </summary>
    [DbFact]
    public async Task AGroupThatTakesTheActorInAtAnotherMomentConcernsThem()
    {
        var (sys, sec, secId) = await Admins("md");
        var ws = await Workspace(sys, "md-vault", "خزانه (منع از فردا)");
        var barred = await Dynamic(sys, "منع‌شده‌ها (از فردا)", All(Rule("user.id", "eq", secId.ToString()), Rule("env.now", "gt", Tomorrow.ToString("O"))));
        await Grant(sys, ws, "group", barred, BuiltinLevels.ReadLevel.Id, effect: "deny");
        var othersBarred = await Dynamic(sys, "منع‌شدهٔ دیگر (از فردا)",
            All(Rule("user.id", "eq", (await app.User("md_other")).ToString()), Rule("env.now", "gt", Tomorrow.ToString("O"))));
        await Grant(sys, ws, "group", othersBarred, BuiltinLevels.ReadLevel.Id, effect: "deny");

        Assert.Equal(403, await sec.Status(HttpMethod.Delete, $"/api/admin/groups/{barred}"));
        // one that never takes them in is theirs to delete
        Assert.Equal(200, await sec.Status(HttpMethod.Delete, $"/api/admin/groups/{othersBarred}"));
    }
}
