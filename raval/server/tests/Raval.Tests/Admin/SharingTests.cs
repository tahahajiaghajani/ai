using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Sharing (SharePoint «Share»): a holder of «share» on an item who does not manage its permissions shares it within their
/// own rights under the organisation's sharing policy, sees and takes back what they shared, and nothing else of the ACL.
/// </summary>
public class SharingTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly object Defaults = new
    {
        enabled = true, sharersGroupId = (Guid?)null, allowEveryone = false, maxGroupSize = 2, defaultDays = 90, maxDays = 365,
        blockedSensitivities = new[] { "secret" },
    };

    [DbFact]
    public async Task ContributorsShareItemsWithinTheirRightsUnderThePolicy()
    {
        var sysId = await app.User("sh_sys", admin: true);
        var editorId = await app.User("sh_editor", displayName: "ویرایشگر");
        var colleagueId = await app.User("sh_colleague", displayName: "همکار");
        var outsiderId = await app.User("sh_outsider");
        var sys = await app.Login("sh_sys");
        var editor = await app.Login("sh_editor");
        Guid small = Guid.CreateVersion7(), large = Guid.CreateVersion7();
        await app.Db.Exec("""
            insert into iam.groups (id, name, kind) values (@small, 'تیم کوچک', 'local'), (@large, 'تیم بزرگ', 'local');
            insert into iam.group_members (group_id, user_id) values (@small, @colleague), (@large, @colleague), (@large, @outsider), (@large, @sys);
            """, new { small, large, colleague = colleagueId, outsider = outsiderId, sys = sysId });
        var securables = app.Get<Securables>();
        Guid ws = default, form = default, record = default;
        await app.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "sh-ws", sysId, null);
            form = await securables.Create(tx, "form", ws, "sh-form", sysId, ws);
            record = await securables.Create(tx, "record", form, "پروندهٔ وام ۱۲", sysId, ws);
        });
        app.Get<AccessService>().InvalidateSecurables();
        app.Get<AccessService>().InvalidatePrincipals();
        await sys.PostJson($"/api/securables/{ws}/permissions", new { principalType = "user", principalId = editorId, permissionLevelId = BuiltinLevels.Edit.Id });
        await sys.PutJson("/api/admin/settings/sharing", Defaults);

        // the panel of a sharer: the share form (levels within their own rights, the policy), none of the ACL
        var panel = await editor.GetJson($"/api/securables/{record}/permissions");
        Assert.False(panel["canManage"]!.GetValue<bool>());
        Assert.True(panel["canShare"]!.GetValue<bool>());
        Assert.Empty(panel["assignments"]!.AsArray());
        var levels = panel["shareLevels"]!.AsArray().Select(l => l!.Str("code")).ToList();
        Assert.Contains("read", levels);
        Assert.Contains("edit", levels);
        Assert.DoesNotContain("full_control", levels);
        Assert.DoesNotContain("approve", levels);
        Assert.False(panel["sharing"]!["allowEveryone"]!.GetValue<bool>());
        Assert.Equal(90, panel["sharing"]!["defaultDays"]!.GetValue<int>());
        // a container is not shared: its panel offers nothing
        Assert.False((await editor.GetJson($"/api/securables/{form}/permissions"))["canShare"]!.GetValue<bool>());

        // a share without an end gets the default one
        var shared = (await editor.PostJson($"/api/securables/{record}/permissions",
            new { principalType = "user", principalId = colleagueId, permissionLevelId = BuiltinLevels.ReadLevel.Id, breakInheritance = true })).Str("id");
        var mine = (await editor.GetJson($"/api/securables/{record}/permissions"))["assignments"]!.AsArray();
        var row = Assert.Single(mine)!;
        Assert.Equal(shared, row.Str("id"));
        Assert.True(row["shared"]!.GetValue<bool>());
        var ends = row["validTo"]!.GetValue<DateTime>();
        Assert.InRange(ends, DateTime.UtcNow.AddDays(89), DateTime.UtcNow.AddDays(91));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'permissions.shared' and object_id = @r)", new { r = record.ToString() }));

        // never with everyone, never with a group larger than the policy allows, never longer than its limit
        var (status, body) = await editor.Send(HttpMethod.Post, $"/api/securables/{record}/permissions",
            new { principalType = "everyone", permissionLevelId = BuiltinLevels.ReadLevel.Id, breakInheritance = true });
        Assert.Equal(403, status);
        Assert.Contains("همه", body.Str("title"));
        (status, body) = await editor.Send(HttpMethod.Post, $"/api/securables/{record}/permissions",
            new { principalType = "group", principalId = large, permissionLevelId = BuiltinLevels.ReadLevel.Id, breakInheritance = true });
        Assert.Equal(403, status);
        Assert.Contains("۳ نفر", body.Str("title"));
        Assert.Equal(400, await editor.Status(HttpMethod.Post, $"/api/securables/{record}/permissions",
            new { principalType = "user", principalId = outsiderId, permissionLevelId = BuiltinLevels.ReadLevel.Id, validTo = DateTime.UtcNow.AddDays(400), breakInheritance = true }));
        var toGroup = (await editor.PostJson($"/api/securables/{record}/permissions",
            new { principalType = "group", principalId = small, permissionLevelId = BuiltinLevels.ContributeLevel.Id, validTo = DateTime.UtcNow.AddDays(30), breakInheritance = true })).Str("id");
        // a level beyond their own rights is still refused
        Assert.Equal(403, await editor.Status(HttpMethod.Post, $"/api/securables/{record}/permissions",
            new { principalType = "user", principalId = outsiderId, permissionLevelId = BuiltinLevels.FullControl.Id, breakInheritance = true }));

        // they take back their own shares, never a grant someone else made (the editor's own grant, copied onto the item)
        var copied = await app.Db.Scalar<Guid>("select id from iam.role_assignments where securable_id = @record and not shared and principal_id = @editorId",
            new { record, editorId });
        Assert.Equal(403, await editor.Status(HttpMethod.Delete, $"/api/securables/{record}/permissions/{copied}"));
        await editor.DeleteJson($"/api/securables/{record}/permissions/{shared}");
        var revoked = JsonNode.Parse((await app.Db.Scalar<string>(
            "select details::text from core.audit_log where action = 'permissions.share_revoked' and object_id = @r", new { r = record.ToString() }))!)!;
        Assert.Equal(colleagueId.ToString(), revoked.Str("principalId"));
        Assert.Equal("read", revoked.Str("level"));

        // «my shares»: what is left, with the item it opens
        var list = (await editor.GetJson("/api/sharing/mine")).AsArray();
        var left = Assert.Single(list)!;
        Assert.Equal(toGroup, left.Str("id"));
        Assert.Equal("پروندهٔ وام ۱۲", left.Str("title"));
        Assert.Equal("تیم کوچک", left["principal"]!.Str("name"));

        // whoever manages the item is not bound by the sharing policy
        await sys.PostJson($"/api/securables/{record}/permissions", new { principalType = "everyone", permissionLevelId = BuiltinLevels.ViewOnly.Id });
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'permissions.granted' and object_id = @r and details->>'principalType' = 'everyone')",
            new { r = record.ToString() }));

        // only the sharers' group shares
        await sys.PutJson("/api/admin/settings/sharing", new
        {
            enabled = true, sharersGroupId = large, allowEveryone = false, maxGroupSize = 2, defaultDays = 90, maxDays = 365, blockedSensitivities = new[] { "secret" },
        });
        panel = await editor.GetJson($"/api/securables/{record}/permissions");
        Assert.False(panel["canShare"]!.GetValue<bool>());
        Assert.Contains("تیم بزرگ", panel.Str("shareRefusal"));
        Assert.Single(panel["assignments"]!.AsArray()); // still sees, and may take back, what they shared
        await sys.PutJson("/api/admin/settings/sharing", Defaults);

        // a secret workspace keeps its items unshared; only whoever manages a securable classifies it
        Assert.Equal(403, await editor.Status(HttpMethod.Put, $"/api/securables/{record}/sensitivity", new { sensitivity = "public" }));
        Assert.Equal(400, await sys.Status(HttpMethod.Put, $"/api/securables/{ws}/sensitivity", new { sensitivity = "top" }));
        await sys.PutJson($"/api/securables/{ws}/sensitivity", new { sensitivity = "secret" });
        panel = await editor.GetJson($"/api/securables/{record}/permissions");
        Assert.Equal("secret", panel.Str("effectiveSensitivity"));
        Assert.False(panel["canShare"]!.GetValue<bool>());
        Assert.Contains("سری", panel.Str("shareRefusal"));
        Assert.Equal(403, await editor.Status(HttpMethod.Post, $"/api/securables/{record}/permissions",
            new { principalType = "user", principalId = outsiderId, permissionLevelId = BuiltinLevels.ReadLevel.Id, breakInheritance = true }));
        var classified = JsonNode.Parse((await app.Db.Scalar<string>(
            "select details::text from core.audit_log where action = 'permissions.sensitivity_changed' and object_id = @ws", new { ws = ws.ToString() }))!)!;
        Assert.Equal("internal", classified.Str("before"));
        Assert.Equal("secret", classified.Str("after"));
        // what they shared before stays theirs to take back
        await editor.DeleteJson($"/api/securables/{record}/permissions/{toGroup}");
        Assert.Empty((await editor.GetJson("/api/sharing/mine")).AsArray());
    }

    /// <summary>
    /// A share carries no end and no condition of the sharer's: one that reaches the sharer (themselves, a group they are
    /// in, everyone) would keep their own access past its end or outside its condition. It may give them only what they
    /// hold for good; with others they share as before.
    /// </summary>
    [DbFact]
    public async Task AShareReachingTheSharerGivesThemNothingBeyondWhatTheyHoldForGood()
    {
        var sysId = await app.User("ss_sys", admin: true);
        var sys = await app.Login("ss_sys");
        var tempId = await app.User("ss_temp", displayName: "ویرایشگر تا فردا");
        var onCallId = await app.User("ss_oncall", displayName: "ویرایشگر کشیک");
        var visitorId = await app.User("ss_visitor", displayName: "ویرایشگر مهمان");
        var deskId = await app.User("ss_desk", displayName: "ویرایشگر میز پرونده‌ها");
        var steadyId = await app.User("ss_steady", displayName: "ویرایشگر ثابت");
        var colleagueId = await app.User("ss_colleague", displayName: "همکار پرونده‌ها");
        Guid team = Guid.CreateVersion7(), editors = Guid.CreateVersion7(), visitors = Guid.CreateVersion7();
        await app.Db.Exec("""
            insert into iam.groups (id, name, kind) values (@team, 'تیم پرونده‌ها', 'local'), (@editors, 'ویرایشگران ثابت', 'local'), (@visitors, 'ویرایشگران مهمان', 'local');
            insert into iam.group_members (group_id, user_id) values
              (@team, @temp), (@team, @oncall), (@team, @visitor), (@team, @desk), (@team, @steady), (@team, @colleague), (@editors, @steady);
            insert into iam.group_members (group_id, user_id, expires_at) values (@visitors, @visitor, now() + interval '7 days');
            update iam.users set attributes = '{"onDuty":"yes"}'::jsonb where id = @oncall;
            update iam.users set attributes = '{"desk":"files"}'::jsonb where id = @desk;
            """, new { team, editors, visitors, temp = tempId, oncall = onCallId, visitor = visitorId, desk = deskId, steady = steadyId, colleague = colleagueId });
        var securables = app.Get<Securables>();
        var access = app.Get<AccessService>();
        Guid ws = default, record = default;
        await app.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "ss-ws", sysId, null);
            var form = await securables.Create(tx, "form", ws, "ss-form", sysId, ws);
            record = await securables.Create(tx, "record", form, "پروندهٔ ۷", sysId, ws);
        });
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        await sys.PutJson("/api/admin/settings/sharing", new
        {
            enabled = true, sharersGroupId = (Guid?)null, allowEveryone = true, maxGroupSize = 10, defaultDays = 90, maxDays = 365, blockedSensitivities = new[] { "secret" },
        });
        // «ویرایش» on the workspace: until tomorrow, while on duty, through a membership that ends, through a dynamic
        // group's rule, and for good (through a membership without an end)
        var desks = (await sys.PostJson("/api/admin/groups", new { name = "میز پرونده‌ها (پویا)", kind = "dynamic", rule = JsonNode.Parse("""{"field":"user.attributes.desk","op":"eq","value":"files"}""") })).Str("id");
        object Grant(string type, object id, object? validTo = null, JsonNode? condition = null) =>
            new { principalType = type, principalId = id, permissionLevelId = BuiltinLevels.Edit.Id, validTo, condition };
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("user", tempId, validTo: DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd"))));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions",
            Grant("user", onCallId, condition: JsonNode.Parse("""{"field":"user.attributes.onDuty","op":"eq","value":"yes"}"""))));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", visitors)));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", desks)));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/securables/{ws}/permissions", Grant("group", editors)));
        access.InvalidatePrincipals();
        var far = DateTime.UtcNow.AddDays(300).ToString("yyyy-MM-dd");
        object Share(string type, Guid? id, Guid level, string? validTo = null) =>
            new { principalType = type, principalId = id, permissionLevelId = level, validTo, breakInheritance = true };

        // nobody shares with themselves: the self-share would outlive the grant ending tomorrow
        var temp = await app.Login("ss_temp");
        Assert.True((await access.EffectiveFor(tempId, record, null)).Has(Perm.ShareItems));
        var (status, body) = await temp.Send(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("user", tempId, BuiltinLevels.Edit.Id, far));
        Assert.True(status == 403, $"{status} {body?.ToJsonString()}");
        Assert.Contains("خودتان", body.Str("title"));
        var steady = await app.Login("ss_steady");
        Assert.Equal(403, await steady.Status(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("user", steadyId, BuiltinLevels.Edit.Id)));

        // a team they are in, or everyone: refused to whoever holds the level only for a while or under a condition
        foreach (var (who, why) in new[] { ("ss_temp", "until tomorrow"), ("ss_oncall", "on duty"), ("ss_visitor", "a membership that ends"), ("ss_desk", "a dynamic group") })
        {
            var sharer = await app.Login(who);
            (status, body) = await sharer.Send(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("group", team, BuiltinLevels.Edit.Id));
            Assert.True(status == 403, $"{why}: {status} {body?.ToJsonString()}");
            Assert.Contains("خودتان را هم در بر می‌گیرد", body.Str("title"));
            Assert.Equal(403, await sharer.Status(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("everyone", null, BuiltinLevels.ReadLevel.Id)));
            // with someone else they share as before
            Assert.Equal(200, await sharer.Status(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("user", colleagueId, BuiltinLevels.ReadLevel.Id)));
        }
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where shared and principal_type <> 'user')"));

        // once the grant has ended and the duty is over, nothing of theirs is left on the item
        await app.Db.Exec("update iam.role_assignments set valid_to = now() - interval '1 minute' where principal_type = 'user' and principal_id = @tempId and not shared", new { tempId });
        await app.Db.Exec("update iam.users set attributes = '{\"onDuty\":\"no\"}'::jsonb where id = @onCallId", new { onCallId });
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        Assert.False((await access.EffectiveFor(tempId, record, null)).Has(Perm.EditItems));
        Assert.False((await access.EffectiveFor(onCallId, record, null)).Has(Perm.EditItems));

        // whoever holds the level for good shares it with a team they are in, or everyone: it gives them nothing new
        Assert.Equal(200, await steady.Status(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("group", team, BuiltinLevels.Edit.Id)));
        Assert.Equal(200, await steady.Status(HttpMethod.Post, $"/api/securables/{record}/permissions", Share("everyone", null, BuiltinLevels.ReadLevel.Id)));
    }
}
