using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Services;
using Raval.Tests.Composer.Knowledge;
using Raval.Tests.Composer.Pipeline;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>What a composed process does when a case of it is really run (<see cref="MadeProcess"/>): each step reaches whoever the description says, and a case
/// comes to its end, approved and refused.</summary>
public class MadeProcessTests(BankTestApp app, ITestOutputHelper output) : IClassFixture<BankTestApp>
{
    private static readonly SemaphoreSlim Once = new(1);
    private static readonly HashSet<string> Staffed = [];

    /// <summary>The bank with somebody in every group and a head for every unit, and one of its staff with two managers above them.</summary>
    private async Task<Guid> Staff()
    {
        await Once.WaitAsync();
        try
        {
            if (Staffed.Add(app.Database.Name))
            {
                async Task<Guid> Person(string name, string unit, Guid? manager = null)
                {
                    var id = await app.CreateUser(ComposerTestApp.Name("staff"));
                    await app.Db.Exec("update iam.users set display_name = @name, org_unit_id = @unit, manager_id = @manager where id = @id", new { id, name, unit = app.Bank.Units[unit], manager });
                    return id;
                }
                foreach (var g in app.Bank.Groups) await app.Db.Exec("insert into iam.group_members (group_id, user_id) select @g, @u where not exists (select 1 from iam.group_members where group_id = @g)", new { g = g.Value, u = await Person("عضو " + g.Key, "ستاد مرکزی") });
                foreach (var u in app.Bank.Units)
                    if (await app.Db.Scalar<Guid?>("select manager_id from iam.org_units where id = @id", new { id = u.Value }) is null)
                        await app.Db.Exec("update iam.org_units set manager_id = @m where id = @id", new { id = u.Value, m = await Person("مدیر " + u.Key, u.Key) });
                // the role the bank leaves empty, a published version of its decision table, and something in each of its lists
                await app.Db.Exec("insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (gen_random_uuid(), @u, @r, @o)", new { u = await Person("بازرس نمونه", "ستاد مرکزی"), r = app.Bank.Roles["بازرس"], o = app.Bank.Units["ستاد مرکزی"] });
                await app.Db.Exec("insert into bpm.decision_versions (decision_id, version, definition) select id, version, definition from bpm.decisions on conflict do nothing");
                var admin = await app.AdminCtx();
                foreach (var (list, data) in new[] { ("loan-types", new JsonObject { ["title"] = "قرض‌الحسنه" }), ("branches", new JsonObject { ["branchName"] = "شعبه ونک", ["branchCode"] = "101" }), ("customers", new JsonObject { ["firstName"] = "نمونه", ["lastName"] = "مشتری" }) })
                    await app.WithScope(async sp => await sp.GetRequiredService<RecordStore>().SaveFromApi(admin, await sp.GetRequiredService<FormStore>().Require(app.Bank.Forms[list]), null, new RecordInput(data, null, null)));
                var above = await Person("مدیر بالاتر", "مدیریت امور شعب تهران");
                app.Bank.People["کارمند نمونه"] = await Person("کارمند نمونه", "شعبه ونک", await Person("مدیر کارمند", "شعبه ونک", above));
                // whoever works in the workspace reads its lists
                await app.Grant(app.Bank.Workspace, app.Bank.People["کارمند نمونه"], BuiltinLevels.ContributeLevel.Id);
            }
        }
        finally { Once.Release(); }
        return app.Bank.People["کارمند نمونه"];
    }

    private JsonObject Employee(string name) => MadeProcess.Principal("user", app.Bank.People[name], name);

    [DbFact]
    public async Task The_manager_of_whoever_a_case_is_about_decides_not_the_manager_of_whoever_started_it()
    {
        await Staff();
        var p = await MadeProcess.Of(app, "کارشناس منابع انسانی درخواست انتقال کارمند را با نام کارمند، تاریخ انتقال و دلیل ثبت می‌کند. مدیر مستقیم کارمند تأیید می‌کند. مدیر منابع انسانی حکم را صادر می‌کند. به کارمند و مدیر او اطلاع داده می‌شود.");
        var starter = await app.Db.Scalar<Guid>("select user_id from iam.user_roles where role_id = @r limit 1", new { r = app.Bank.Roles["کارشناس منابع انسانی"] });
        var since = DateTime.UtcNow.AddSeconds(-1);
        var id = await p.Start(starter, MadeProcess.Labels(("نام کارمند", Employee("رضا محمدی"))));
        var first = Assert.Single(await p.Open(id));
        // رضا محمدی works in the finance office, whose head is حسین موسوی; whoever started is of the staff office of مریم رضایی
        Assert.Equal(app.Bank.People["حسین موسوی"], first.AssigneeId);
        Assert.Equal([app.Bank.People["رضا محمدی"]], first.Subjects);
        var done = await p.Play(id);
        Assert.Equal([app.Bank.People["حسین موسوی"], app.Bank.People["مریم رضایی"]], done.Select(d => d.By));
        Assert.Equal("completed", await p.Status(id));
        var told = await p.Told(since);
        Assert.Contains(app.Bank.People["رضا محمدی"], told);
        Assert.Contains(app.Bank.People["حسین موسوی"], told);
    }

    [DbFact]
    public async Task A_larger_amount_asks_one_more_and_a_refusal_goes_back_to_whoever_asked()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند درخواست وام را با مبلغ وام و علت ثبت می‌کند. مدیر مستقیم او تأیید می‌کند و اگر رد کرد برای اصلاح به کارمند برمی‌گردد. اگر مبلغ وام بیشتر از ۵۰ میلیون تومان باشد مدیر مالی هم باید تأیید کند. کارشناس حقوقی شماره قرارداد را ثبت می‌کند. به کارمند اطلاع داده می‌شود.");
        async Task<List<string>> Run(long rials, int refusals = 0)
        {
            var id = await p.Start(starter, MadeProcess.Labels(("مبلغ وام", rials)));
            var done = await p.Play(id, (step, before) => step == p.Made.Steps.First(x => x.Kind == StepKinds.Approval).Id && before < refusals);
            Assert.Equal("completed", await p.Status(id));
            return [.. done.Select(d => app.Bank.People.FirstOrDefault(x => x.Value == d.By).Key ?? "دیگری")];
        }
        Assert.Equal(["دیگری", "سارا کریمی"], await Run(400_000_000));
        Assert.Equal(["دیگری", "حسین موسوی", "سارا کریمی"], await Run(600_000_000));
        Assert.Equal(["دیگری", "کارمند نمونه", "دیگری", "سارا کریمی"], await Run(500_000_000, refusals: 1));
    }

    /// <summary>«مبلغ کل = تعداد × قیمت واحد»، «مجموع امتیاز»: nobody enters them, the form works them out where the last of their parts is entered, and the
    /// conditions of the process read them.</summary>
    [DbFact]
    public async Task What_the_form_works_out_decides_where_a_case_goes()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند نام کالا، تعداد و قیمت واحد را ثبت می‌کند و مبلغ کل از ضرب تعداد در قیمت واحد به دست می‌آید. کارشناس اعتبارات امتیاز فنی و امتیاز مالی را ثبت می‌کند. اگر مبلغ کل بیشتر از ۵۰ میلیون تومان باشد مدیر مالی تأیید می‌کند. اگر مجموع امتیاز کمتر از ۶۰ بود کارشناس حقوقی بررسی می‌کند. سارا کریمی خرید را انجام می‌دهد.");
        async Task<List<string>> Run(int count, long price, int first, int second)
        {
            var id = await p.Start(starter, MadeProcess.Labels(("تعداد", count), ("قیمت واحد", price)));
            var done = await p.Play(id, told: MadeProcess.Labels(("امتیاز فنی", first), ("امتیاز مالی", second)));
            Assert.Equal("completed", await p.Status(id));
            return [.. done.Select(d => p.Made.Steps.First(s => s.Id == d.Step).Name)];
        }
        string Name(string words) => p.Made.Steps.Select(s => s.Name).First(n => n.Contains(words));
        var (marks, money, law, buys) = (Name("امتیاز"), Name("مدیر مالی"), Name("حقوقی"), p.Made.Steps[^1].Name);
        Assert.Equal([marks, buys], await Run(10, 50_000_000, 30, 30));
        Assert.Equal([marks, money, buys], await Run(11, 50_000_000, 30, 30));
        Assert.Equal([marks, law, buys], await Run(2, 50_000_000, 29, 30));
        Assert.Equal([marks, money, law, buys], await Run(2, 5_000_000_000, 0, 59));
    }

    /// <summary>«اگر نوع مرخصی بدون حقوق باشد یا بیشتر از ده روز شود»: either of them asks one more, and nobody enters the days: they are counted from the first and
    /// the last.</summary>
    [DbFact]
    public async Task Either_of_two_things_asks_one_more_and_the_days_are_counted_from_two_dates()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند نوع مرخصی (استحقاقی، بدون حقوق)، تاریخ شروع و تاریخ پایان را ثبت می‌کند. مدیر مستقیم او تأیید می‌کند. اگر نوع مرخصی بدون حقوق باشد یا بیشتر از ده روز شود، مدیر مالی هم تأیید می‌کند.");
        async Task<List<Guid>> Run(string kind, string last)
        {
            var dates = MadeProcess.Labels(("تاریخ شروع", "2026-03-01"), ("تاریخ پایان", last));
            var id = await p.Start(starter, f => f.Label == "نوع مرخصی" ? (true, (JsonNode?)f.Options!.First(o => o.Label == kind).Value) : dates(f));
            var done = await p.Play(id);
            Assert.Equal("completed", await p.Status(id));
            return [.. done.Skip(1).Select(d => d.By)];
        }
        var finance = app.Bank.People["حسین موسوی"];
        Assert.Empty(await Run("استحقاقی", "2026-03-10"));
        Assert.Equal([finance], await Run("استحقاقی", "2026-03-11"));
        Assert.Equal([finance], await Run("بدون حقوق", "2026-03-02"));
        Assert.Equal([finance], await Run("بدون حقوق", "2026-03-20"));
    }

    /// <summary>A table of the form: whoever asks fills its rows, the form works out what each comes to and what all of them do, and that decides where the case goes.</summary>
    [DbFact]
    public async Task The_total_of_a_table_whoever_asks_fills_decides_where_a_case_goes()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند موضوع و اقلام (نام کالا، تعداد، قیمت واحد) را ثبت می‌کند. جمع کل خودکار حساب شود. مدیر مستقیم او تأیید می‌کند. اگر جمع کل بیشتر از ۵۰ میلیون ریال بود مدیر مالی هم تأیید می‌کند.");
        async Task<(List<Guid> By, JsonObject Data)> Run(params (int Many, int Price)[] rows)
        {
            var id = await p.Start(starter, f =>
            {
                if (f.Label != "اقلام") return (false, null);
                string Key(string label) => f.Components!.Single(c => c.Label == label).Key;
                return (true, new JsonArray([.. rows.Select(r => (JsonNode)new JsonObject { [Key("نام کالا")] = "کاغذ", [Key("تعداد")] = r.Many, [Key("قیمت واحد")] = r.Price })]));
            });
            var done = await p.Play(id);
            Assert.Equal("completed", await p.Status(id));
            var data = JsonNode.Parse((await app.Db.Scalar<string?>("select data::text from forms.records where id = (select record_id from bpm.instances where id = @id)", new { id }))!)!.AsObject();
            return ([.. done.Skip(1).Select(d => d.By)], data);
        }
        var finance = app.Bank.People["حسین موسوی"];
        var (small, kept) = await Run((2, 10_000_000), (3, 10_000_000));
        Assert.Empty(small);
        // (the record keeps what was worked out: 20 and 30 million, 50 in all)
        Assert.Contains(kept, x => x.Value is JsonValue v && v.TryGetValue<double>(out var all) && all == 50_000_000);
        Assert.Equal([20_000_000d, 30_000_000d], kept.Select(x => x.Value).OfType<JsonArray>().Single().Select(r => r!.AsObject().Select(c => c.Value).OfType<JsonValue>().Select(v => v.TryGetValue<double>(out var n) ? n : 0).Max()));
        Assert.Equal([finance], (await Run((2, 10_000_000), (3, 10_000_001))).By);
    }

    public static IEnumerable<object[]> Names() => Scenario.All().Select(s => new object[] { s.Name });

    /// <summary>Every process of the scenarios, made without a model, is played every way its plan can go (<see cref="MadeProcess.Compare"/>): each side of
    /// each condition, and each approval refused once.</summary>
    [DbTheory]
    [MemberData(nameof(Names))]
    public async Task Every_process_of_the_scenarios_does_in_the_engine_what_its_plan_says(string name)
    {
        var starter = await Staff();
        var s = Scenario.All().Single(x => x.Name == name);
        var p = await MadeProcess.Of(app, s.Description, q => ScenarioRunner.Reply(app.Bank, s, q) ?? q.Options.FirstOrDefault()?.Value);
        var (cases, people, wrong) = await p.Compare(starter, output.WriteLine);
        output.WriteLine($"{cases} cases, {people} steps whose people were looked up");
        Assert.True(cases > 0);
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// The same for descriptions put together from ordinary wordings (<see cref="GrammarTexts"/>): what each says is known by construction, and every step
    /// goes to whoever it says, whatever the conditions, the ladders and the ways at the same time around it. RAVAL_COMPOSER_PLAYED: how many of each.
    /// </summary>
    [DbTheory]
    [InlineData("in order", 7)]
    [InlineData("structures", 7)]
    [InlineData("ladders", 7)]
    public async Task Processes_of_ordinary_wordings_do_in_the_engine_what_they_say(string grammar, int seed)
    {
        var starter = await Staff();
        var count = int.TryParse(Environment.GetEnvironmentVariable("RAVAL_COMPOSER_PLAYED"), out var n) ? n : 8;
        var texts = new GrammarTexts(seed);
        var (cases, people, wrong) = (0, 0, new List<string>());
        for (var i = 0; i < count; i++)
        {
            var c = grammar switch { "in order" => texts.InOrder(), "structures" => texts.Structured(), _ => texts.Ladder() };
            try
            {
                var p = await MadeProcess.Of(app, c.Description, q => q.Options.FirstOrDefault()?.Value ?? "user:" + app.Bank.People["احمد احمدی"]);
                var played = await p.Compare(starter);
                (cases, people) = (cases + played.Cases, people + played.People);
                wrong.AddRange(played.Wrong.Select(w => $"{c.Description}\n    {w}"));
            }
            catch (Exception e) when (e is InvalidOperationException or ApiException or Xunit.Sdk.XunitException) { wrong.Add($"{c.Description}\n    {e.Message}"); }
        }
        output.WriteLine($"{grammar} {seed}: {count} processes, {cases} cases, {people} steps whose people were looked up, {wrong.Count} wrong");
        Assert.True(wrong.Count == 0, string.Join("\n\n", wrong.Take(12)));
    }
}
