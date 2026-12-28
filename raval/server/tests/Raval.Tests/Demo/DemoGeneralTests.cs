using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using HelpDesk = Raval.Modules.Demo.DemoGeneral.HelpDesk;

namespace Raval.Tests.Demo;

/// <summary>
/// The two general forms of «فضای عمومی» (docs/DEMO_FA.md): everyone finds them in «فرم‌های من» on the home page; a
/// help-desk request moves along its board — its requester submits it, IT support moves it to «حل‌شده» on the board with
/// what was done, the requester sees it resolved and cannot move it himself —; the board opens on the four statuses with
/// sample requests in each; the managers read the suggestion box, everyone else their own suggestions.
/// </summary>
public sealed class DemoGeneralTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    private Task<Guid> FormId(string key) =>
        Db.Scalar<Guid>("select id from forms.forms where key = @key and deleted_at is null", new { key });

    [DbFact]
    public async Task EveryoneFindsTheGeneralFormsOnTheirHomePage()
    {
        foreach (var account in DemoScenario.Accounts)
        {
            var mine = await (await S.As(account)).GetJson("/api/forms/mine");
            var keys = (mine["forms"] as JsonArray ?? []).Select(f => f!["key"]!.GetValue<string>()).ToList();
            // the home page's widget shows the first six (MyFormsWidget), also to whoever may fill many more
            var shown = keys.Take(6).ToList();
            Assert.True(shown.Contains(DemoGeneral.HelpDeskKey) && shown.Contains(DemoGeneral.SuggestionsKey), $"{account}'s «فرم‌های من»: {string.Join(", ", keys)}");
        }
    }

    [DbFact]
    public async Task ARequestMovesAlongTheHelpDeskBoardAndItsRequesterSeesItResolved()
    {
        var form = await FormId(DemoGeneral.HelpDeskKey);
        var requester = await S.As("dev.ghasemi");
        var created = (await requester.PostJson($"/api/forms/{form}/records", new
        {
            data = new
            {
                subject = "خطای ورود به سامانهٔ حقوق و دستمزد", category = "software", priority = "high", phone = "2241",
                description = "پس از تغییر گذرواژه، ورود به سامانهٔ حقوق و دستمزد با پیام «حساب قفل است» رد می‌شود.",
            },
        })).AsObject();
        var id = created["id"]!.GetValue<Guid>();
        output.WriteLine($"request {created["number"]} by dev.ghasemi");

        // IT support opens the list on its board, finds the request in «ثبت‌شده» and may resolve it from there
        var support = await S.As(HelpDesk.Head);
        var views = (await support.GetJson($"/api/forms/{form}/views")).AsArray();
        var board = views.Single(v => v!["isDefault"]!.GetValue<bool>())!;
        Assert.Equal(HelpDesk.BoardName, board["name"]!.GetValue<string>());
        Assert.Equal("board", board["definition"]!["layout"]!.GetValue<string>());
        Assert.Equal(HelpDesk.StatusField, board["definition"]!["board"]!["field"]!.GetValue<string>());
        // a card shows the request's number under its title (web CardBody), so its fields do not show it a second time
        var cardFields = (board["definition"]!["board"]!["cardFields"] as JsonArray ?? []).Select(f => f!.GetValue<string>()).ToList();
        Assert.NotEmpty(cardFields);
        Assert.DoesNotContain("$number", cardFields);
        var page = await support.PostJson($"/api/forms/{form}/records/query", new { viewId = board["id"]!.GetValue<Guid>(), group = new { field = HelpDesk.StatusField } });
        var registered = Column(page, HelpDesk.Registered);
        var card = (registered["records"] as JsonArray ?? []).SingleOrDefault(c => c!["id"]!.GetValue<Guid>() == id)
                   ?? throw new Xunit.Sdk.XunitException($"the new request is not in «ثبت‌شده»: {registered.ToJsonString()}");
        var moves = (card["transitions"] as JsonArray ?? []).Select(t => t!["id"]!.GetValue<string>()).ToList();
        Assert.Contains(HelpDesk.ResolveTransition, moves);
        Assert.Contains(HelpDesk.StartTransition, moves);

        // … and moves it to «حل‌شده» with what was done
        const string resolution = "حساب کاربری در Active Directory از قفل درآمد و گذرواژهٔ تازه همگام شد.";
        var r = await support.PatchAsJsonAsync($"/api/forms/{form}/records/{id}", new
        {
            set = new JsonObject
            {
                [HelpDesk.StatusField] = HelpDesk.Resolved, ["resolution"] = resolution,
                ["expert"] = new JsonObject { ["type"] = "user", ["id"] = (await S.UserId(HelpDesk.Head)).ToString() },
            },
            expectedVersion = created["version"]!.GetValue<int>(),
        });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var resolved = Column(await support.PostJson($"/api/forms/{form}/records/query", new { viewId = board["id"]!.GetValue<Guid>(), group = new { field = HelpDesk.StatusField } }),
            HelpDesk.Resolved);
        Assert.Contains(resolved["records"]!.AsArray(), c => c!["id"]!.GetValue<Guid>() == id);

        // the requester sees it resolved, with the resolution, and has no move of his own
        var view = await requester.GetJson($"/api/forms/{form}/records/{id}");
        Assert.Equal(HelpDesk.Resolved, view["record"]!["data"]![HelpDesk.StatusField]!.GetValue<string>());
        Assert.Equal(resolution, view["record"]!["data"]!["resolution"]!.GetValue<string>());
        Assert.False(view["permissions"]!["edit"]!.GetValue<bool>());
        Assert.Empty(view["workflow"]?["transitions"] as JsonArray ?? []);
        var mine = await requester.GetJson("/api/forms/mine");
        Assert.Contains(mine["recent"]!.AsArray(), x => x!["id"]!.GetValue<Guid>() == id);
        var reopen = await requester.PatchAsJsonAsync($"/api/forms/{form}/records/{id}", new
        {
            set = new JsonObject { [HelpDesk.StatusField] = HelpDesk.InProgress },
            expectedVersion = view["record"]!["version"]!.GetValue<int>(),
        });
        Assert.False(reopen.IsSuccessStatusCode, $"the requester moved his own request: {(int)reopen.StatusCode}");
        Assert.Equal(HelpDesk.Resolved, await Db.Scalar<string>("select data->>'status' from forms.records where id = @id", new { id }));
    }

    /// <summary>The sample requests fill every column of the board, each by its own person, and a requester's list holds his
    /// own requests only.</summary>
    [DbFact]
    public async Task TheHelpDeskBoardHasSampleRequestsInEveryStatus()
    {
        var form = await FormId(DemoGeneral.HelpDeskKey);
        var page = await (await S.As(HelpDesk.Head)).PostJson($"/api/forms/{form}/records/query", new { group = new { field = HelpDesk.StatusField } });
        foreach (var status in new[] { HelpDesk.Registered, HelpDesk.InProgress, HelpDesk.Resolved, HelpDesk.Closed })
            Assert.True(Column(page, status)["count"]!.GetValue<int>() >= 1, $"no sample request in «{status}»");
        var owners = await Db.Scalar<long>("select count(distinct owner_id) from forms.records where form_id = @form and deleted_at is null", new { form });
        Assert.True(owners >= 4, $"the sample requests come from {owners} people");

        var own = await (await S.As("hr.expert")).PostJson($"/api/forms/{form}/records/query", new { page = 1, pageSize = 50 });
        var me = await S.UserId("hr.expert");
        Assert.NotEmpty(own["items"]!.AsArray());
        Assert.All(own["items"]!.AsArray(), x => Assert.Equal(me, x!["ownerId"]!.GetValue<Guid>()));
    }

    [DbFact]
    public async Task TheManagersReadTheSuggestionBoxAndEveryoneElseTheirOwn()
    {
        var form = await FormId(DemoGeneral.SuggestionsKey);
        var manager = await (await S.As("fin.deputy")).PostJson($"/api/forms/{form}/records/query", new { page = 1, pageSize = 50 });
        Assert.True(manager["total"]!.GetValue<int>() >= 3, manager.ToJsonString());
        var expert = await (await S.As("dev.ghasemi")).PostJson($"/api/forms/{form}/records/query", new { page = 1, pageSize = 50 });
        var me = await S.UserId("dev.ghasemi");
        Assert.Single(expert["items"]!.AsArray());
        Assert.Equal(me, expert["items"]![0]!["ownerId"]!.GetValue<Guid>());
    }

    private static JsonNode Column(JsonNode page, string status) =>
        (page["groups"] as JsonArray ?? []).FirstOrDefault(g => g!["value"]?.GetValue<string>() == status)
        ?? throw new Xunit.Sdk.XunitException($"no column «{status}» on the board: {page.ToJsonString()}");
}
