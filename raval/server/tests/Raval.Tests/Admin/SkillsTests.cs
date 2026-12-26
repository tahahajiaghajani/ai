using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The skills catalogue and people's skills and work profiles («مهارت‌ها و ظرفیت»), which the process engine's
/// skill rule and its availability-aware pickers read.</summary>
public class SkillsTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task SkillsAndWorkProfilesAreKeptByAdministratorsAndAudited()
    {
        var secId = await app.User("sk_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("sk_sec");
        await app.User("sk_help", levels: [BuiltinLevels.HelpDesk]);
        var help = await app.Login("sk_help");
        var aliId = await app.User("sk_ali", displayName: "علی کارشناس");

        // the catalogue: the org-chart administrators keep it
        var credit = (await sec.PostJson("/api/admin/skills", new { code = "credit", name = "تحلیل اعتبار", category = "اعتبارات" })).Str("id");
        Assert.Equal(409, await sec.Status(HttpMethod.Post, "/api/admin/skills", new { code = "credit", name = "دوباره" }));
        Assert.Equal(422, await sec.Status(HttpMethod.Post, "/api/admin/skills", new { code = "با فاصله", name = "x" }));
        Assert.Equal(403, await help.Status(HttpMethod.Post, "/api/admin/skills", new { code = "x1", name = "x" }));
        var english = (await sec.PostJson("/api/admin/skills", new { code = "english", name = "زبان انگلیسی" })).Str("id");
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'org.skill_created' and object_id = @credit)", new { credit }));

        // a person's skills and work profile (Persian digits in the hours are fine)
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/skills/people/{aliId}", new
        {
            skills = new[] { new { skillId = credit, level = 4, note = (string?)"دوره دیده" }, new { skillId = english, level = 2, note = (string?)null } },
            capacity = 8, workDays = new[] { 0, 1, 2, 3, 4 }, workStart = "۰۸:۰۰", workEnd = "16:00",
        }));
        var work = await sec.GetJson($"/api/admin/skills/people/{aliId}");
        Assert.Equal(8, work["capacity"]!.GetValue<int>());
        Assert.Equal("08:00", work.Str("workStart"));
        Assert.Equal(4, work["skills"]!.AsArray().First(s => s.Str("code") == "credit")!["level"]!.GetValue<int>());
        Assert.Contains((await sec.GetJson($"/api/admin/skills/people?skillId={credit}&minLevel=3"))["items"]!.AsArray(), p => p.Str("id") == aliId.ToString());
        Assert.DoesNotContain((await sec.GetJson($"/api/admin/skills/people?skillId={english}&minLevel=3"))["items"]!.AsArray(), p => p.Str("id") == aliId.ToString());
        Assert.Equal(1, (await sec.GetJson("/api/admin/skills")).AsArray().First(s => s.Str("code") == "credit")!["people"]!.GetValue<int>());
        Assert.True(await app.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'org.user_work_changed' and object_id = @id and jsonb_exists(details->'skills', 'credit:4'))
            """, new { id = aliId.ToString() }));

        // bad values are refused with the field named
        var bad = await sec.Send(HttpMethod.Put, $"/api/admin/skills/people/{aliId}", new { skills = new[] { new { skillId = credit, level = 7 } }, workStart = "8", workEnd = "16:00" });
        Assert.Equal(422, bad.Status);
        Assert.NotNull(bad.Body?["errors"]?["workStart"]);
        // nobody sets their own (it steers work to them), and help desk sees nothing here
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/skills/people/{secId}", new { skills = new[] { new { skillId = credit, level = 5 } } }));
        Assert.Equal(403, await help.Status(HttpMethod.Get, $"/api/admin/skills/people/{aliId}"));

        // removing a skill takes it from everyone, and its code is free again
        await sec.DeleteJson($"/api/admin/skills/{english}");
        Assert.Single((await sec.GetJson($"/api/admin/skills/people/{aliId}"))["skills"]!.AsArray());
        Assert.DoesNotContain((await sec.GetJson("/api/admin/skills")).AsArray(), s => s.Str("code") == "english");
        Assert.Equal(200, await sec.Status(HttpMethod.Post, "/api/admin/skills", new { code = "english", name = "زبان انگلیسی" }));
        // an empty profile and no skills leave nothing behind
        await sec.PutJson($"/api/admin/skills/people/{aliId}", new { skills = Array.Empty<object>() });
        Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.work_profiles where user_id = @aliId", new { aliId }));
        Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.user_skills where user_id = @aliId", new { aliId }));
    }
}
