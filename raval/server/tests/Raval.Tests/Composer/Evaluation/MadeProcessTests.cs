using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Composer;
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
public partial class MadeProcessTests(BankTestApp app, ITestOutputHelper output) : IClassFixture<BankTestApp>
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

    /// <summary>«رئیس اداره» where the branches are in no «اداره»: who is meant is asked, and a request of a branch gets an answer from whoever is chosen — one of the jobs, or the head of
    /// the branch itself.</summary>
    [DbTheory]
    [InlineData("کارمند درخواست مساعده را با مبلغ و علت ثبت می‌کند. مدیر اداره تأیید می‌کند. اداره مالی مبلغ را واریز می‌کند.", null)]
    [InlineData("درخواست مأموریت: کارمند مقصد، نوع مأموریت (داخلی، خارجی) و تاریخ رفت را ثبت می‌کند. اگر مأموریت خارجی بود شماره پاسپورت را هم وارد می‌کند. رئیس اداره تأیید می‌کند. مدیر منابع انسانی حکم را صادر می‌کند.", "unitManager")]
    public async Task A_head_of_an_office_is_asked_where_whoever_starts_has_none_above_them(string description, string? answer)
    {
        var starter = await Staff();
        var asked = new List<ComposerQuestion>();
        var p = await MadeProcess.Of(app, description, q => { asked.Add(q); return answer ?? q.Options.FirstOrDefault()?.Value; });
        Assert.Contains("«شعبه ونک»", Assert.Single(asked).Text);
        var id = await p.Start(starter);
        var done = await p.Play(id);
        Assert.Equal("completed", await p.Status(id));
        if (answer is not null) Assert.Equal(await app.Db.Scalar<Guid>("select manager_id from iam.org_units where id = @id", new { id = app.Bank.Units["شعبه ونک"] }), done[0].By);
    }

    /// <summary>«مدیر بخش درخواست را بررسی می‌کند» of a request of that head: the head above reviews it, as an approval goes to them by the four-eyes rule.</summary>
    [DbFact]
    public async Task The_head_of_the_unit_does_not_review_their_own_request()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند درخواست خرید را با شرح کالا ثبت می‌کند. مدیر بخش درخواست را بررسی می‌کند و نظر خود را می‌نویسد. مسئول تدارکات خرید را انجام می‌دهد.");
        async Task<Guid> Head(string unit) => await app.Db.Scalar<Guid>("select manager_id from iam.org_units where id = @id", new { id = app.Bank.Units[unit] });
        var head = app.Bank.People["حسین موسوی"];
        Assert.Equal(await Head("ستاد مرکزی"), Assert.Single(await p.Open(await p.Start(head))).AssigneeId);
        Assert.Equal(head, Assert.Single(await p.Open(await p.Start(app.Bank.People["رضا محمدی"]))).AssigneeId);
        // (whoever works in a branch: its own head)
        Assert.Equal(await Head("شعبه ونک"), Assert.Single(await p.Open(await p.Start(starter))).AssigneeId);
    }

    /// <summary>«تا ۵۰ میلیون تومان خرید جزئی است و بالاتر از آن عمده»: the amount says which it is, and whoever asks cannot send a large purchase to whoever approves the small ones.</summary>
    [DbFact]
    public async Task Kinds_that_are_amounts_go_by_the_amount_and_nobody_chooses_them()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند درخواست خرید را با مبلغ و شرح ثبت می‌کند. تا ۵۰ میلیون تومان خرید جزئی است و بالاتر از آن عمده. خرید جزئی را مدیر منابع انسانی تأیید می‌کند و خرید عمده را مدیر مالی.");
        async Task<List<Guid>> Run(long rials) => [.. (await p.Play(await p.Start(starter, MadeProcess.Labels(("مبلغ", rials))))).Select(d => d.By)];
        Assert.DoesNotContain(app.Bank.People["حسین موسوی"], await Run(400_000_000));
        Assert.Equal([app.Bank.People["حسین موسوی"]], await Run(5_000_000_000));
    }

    /// <summary>The start told after what follows it: the first form asks what whoever starts enters, and nobody approves or decides over what is not there yet.</summary>
    [DbTheory]
    [InlineData("مدیر مستقیم درخواست مأموریت را تأیید می‌کند. سپس کارشناس منابع انسانی حکم مأموریت را صادر می‌کند. درخواست را خود کارمند با مقصد و تاریخ شروع مأموریت ثبت می‌کند.", "مقصد", 2)]
    [InlineData("مدیر مستقیم درخواست مرخصی را تأیید می‌کند و کارشناس منابع انسانی آن را ثبت می‌کند. کارمند درخواست مرخصی را با تاریخ شروع و تاریخ پایان ثبت می‌کند.", "تاریخ پایان", 2)]
    [InlineData("ثبت درخواست تنخواه توسط کارمند با مبلغ و شرح هزینه است. مدیر مستقیم او تأیید می‌کند. مدیر مالی مبلغ را پرداخت می‌کند.", "مبلغ", 2)]
    public async Task A_start_told_last_asks_first_what_it_enters(string description, string entered, int steps)
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, description);
        var asked = false;
        var id = await p.Start(starter, f => { asked |= f.Label == entered; return (false, null); });
        Assert.True(asked, entered);
        var done = await p.Play(id);
        Assert.Equal("completed", await p.Status(id));
        Assert.Equal(steps, done.Count);
        Assert.DoesNotContain(starter, done.Select(d => d.By));
    }

    /// <summary>«اگر مبلغ خرید بیشتر از … باشد مدیر مالی تأیید می‌کند وگرنه رئیس شعبه. کارمند شعبه … مبلغ خرید را ثبت می‌کند»: what is decided first in the text is decided on what was entered.</summary>
    [DbFact]
    public async Task A_decision_told_before_whoever_enters_the_amount_is_made_on_it()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "اگر مبلغ خرید بیشتر از ۱۰ میلیون تومان باشد مدیر مالی تأیید می‌کند وگرنه رئیس شعبه. کارمند شعبه شرح خرید و مبلغ خرید را ثبت می‌کند.");
        async Task<List<Guid>> Run(long rials) => [.. (await p.Play(await p.Start(starter, MadeProcess.Labels(("مبلغ خرید", rials))))).Select(d => d.By)];
        Assert.Equal([app.Bank.People["حسین موسوی"]], await Run(500_000_000));
        Assert.Equal([app.Bank.People["علی محمدی"]], await Run(50_000_000));
    }

    /// <summary>«وام ضروری: رئیس شعبه تأیید می‌کند. / وام مسکن: مدیر مالی تأیید می‌کند.»: one of them for each case, and not both one after the other.</summary>
    [DbFact]
    public async Task Kinds_told_a_line_each_are_the_ways_of_one_decision()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند درخواست وام را با نوع وام ثبت می‌کند.\nوام ضروری: رئیس شعبه تأیید می‌کند.\nوام مسکن: مدیر مالی تأیید می‌کند.\nسپس کارشناس حقوقی قرارداد را تنظیم می‌کند.");
        async Task<List<Guid>> Run(string kind) => [.. (await p.Play(await p.Start(starter, f => f.Label == "نوع وام" ? (true, (JsonNode?)f.Options!.First(o => o.Label == kind).Value) : (false, null)))).Select(d => d.By)];
        Assert.Equal([app.Bank.People["علی محمدی"], app.Bank.People["سارا کریمی"]], await Run("ضروری"));
        Assert.Equal([app.Bank.People["حسین موسوی"], app.Bank.People["سارا کریمی"]], await Run("مسکن"));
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

    /// <summary>«بیش از ۱۰ میلیون با مدیر مالی، وگرنه با رئیس شعبه» told before who writes the amount down: nobody decides on an amount nobody has entered. Where it is not understood that the
    /// applicant begins, the person is asked who enters it before.</summary>
    [DbFact]
    public async Task A_decision_told_before_what_it_is_about_is_entered_goes_by_what_was_entered()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "اگر مبلغ خرید بیشتر از ۱۰ میلیون تومان باشد مدیر مالی تأیید می‌کند وگرنه رئیس شعبه. کارمند شعبه شرح خرید و مبلغ خرید را ثبت می‌کند.",
            q => q.Id == "entered:مبلغ خرید" ? "start" : null);
        async Task<Guid> First(long rials) => (await p.Play(await p.Start(starter, MadeProcess.Labels(("مبلغ خرید", rials)))))[0].By;
        Assert.Equal(app.Bank.People["حسین موسوی"], await First(500_000_000));
        Assert.Equal(app.Bank.People["علی محمدی"], await First(50_000_000));
    }

    /// <summary>«درخواست‌ها سه نوع است: برقی، مکانیکی و ساختمانی» with nobody for one of them: such a request would end with nobody having done anything, and the draft names the kind.</summary>
    [DbFact]
    public async Task A_kind_nobody_is_named_for_is_told_before_the_process_is_made()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند درخواست تعمیرات را ثبت می‌کند. درخواست‌ها سه نوع است: برقی، مکانیکی و ساختمانی. برقی را کارشناس فناوری اطلاعات ظرف یک روز انجام می‌دهد. مکانیکی را مسئول تدارکات ظرف سه روز انجام می‌دهد.");
        var told = Assert.Single(p.Made.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«ساختمانی»"));
        Assert.DoesNotContain("«برقی»", told.Message);
        async Task<int> Done(string kind) => (await p.Play(await p.Start(starter, f => f.Label == "نوع درخواست" ? (true, (JsonNode?)f.Options!.First(o => o.Label == kind).Value) : (false, null)))).Count;
        Assert.Equal((1, 1, 0), (await Done("برقی"), await Done("مکانیکی"), await Done("ساختمانی")));
    }

    // ================================================================== time

    private Task<int> Engine(Func<ProcessEngine, Task> work) => app.WithScope(async sp => { await work(sp.GetRequiredService<ProcessEngine>()); return 0; });

    /// <summary>The timers a case waits for, with when they come.</summary>
    private async Task<List<(Guid Id, string Node, DateTime At)>> Timers(Guid instance) =>
        [.. await app.Db.Query<(Guid, string, DateTime)>("select id, node_id, due_at from bpm.timers where instance_id = @instance and status = 'waiting' order by due_at, id", new { instance })];

    /// <summary>What of its deadline is still to come of a task: «warn», «due», «remind0», «esc0» …, with when.</summary>
    private async Task<Dictionary<string, DateTime>> Ahead(Guid task) =>
        (await app.Db.Query<(string Key, DateTime At)>("select dedupe_key, run_at from core.jobs where kind = 'bpm.sla' and status = 'queued' and dedupe_key like @p", new { p = $"bpm:sla:{task}:%" }))
            .ToDictionary(x => x.Key.Split(':')[3], x => x.At);

    /// <summary>«تا سه روز قبل از تاریخ سفر تأیید می‌کند»، «در تاریخ سفر …»: the deadline and the wait are the day that was entered, not a length of time.</summary>
    [DbFact]
    public async Task A_deadline_and_a_wait_are_the_day_that_was_entered()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند عنوان سفر و تاریخ سفر را ثبت می‌کند. مدیر مستقیم او تا سه روز قبل از تاریخ سفر تأیید می‌کند. در تاریخ سفر کارشناس منابع انسانی حکم را چاپ می‌کند.");
        var travel = Jalali.ToTehran(DateTime.UtcNow).Date.AddDays(20);
        var id = await p.Start(starter, MadeProcess.Labels(("تاریخ سفر", travel.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))));
        var approval = Assert.Single(await p.Open(id));
        Assert.Equal(Jalali.FromTehran(travel.AddDays(-3).AddHours(23).AddMinutes(59)), approval.DueAt);
        await p.Do(approval);
        Assert.Empty(await p.Open(id));
        var wait = Assert.Single(await Timers(id));
        Assert.Equal(Jalali.FromTehran(travel), wait.At);
        await Engine(e => e.FireTimer(wait.Id, default));
        await p.Do(Assert.Single(await p.Open(id)));
        Assert.Equal("completed", await p.Status(id));
    }

    /// <summary>«اگر تا ۵ روز تأیید نکرد درخواست خودکار رد شود»: with nobody answering, the task is taken back and the case is over; one who answers in time stops the clock.</summary>
    [DbFact]
    public async Task A_case_nobody_answers_ends_by_itself()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند موضوع خرید و مبلغ را ثبت می‌کند. مدیر مالی ظرف ۵ روز تأیید می‌کند. اگر تا ۵ روز تأیید نکرد درخواست خودکار رد شود. کارپرداز خرید می‌کند.");
        var late = await p.Start(starter);
        var waiting = Assert.Single(await p.Open(late));
        var timer = Assert.Single(await Timers(late));
        // (the timer comes as the deadline does)
        Assert.Equal(waiting.DueAt!.Value, timer.At, TimeSpan.FromSeconds(1));
        await Engine(e => e.FireTimer(timer.Id, default));
        Assert.Empty(await p.Open(late));
        Assert.Equal("completed", await p.Status(late));
        Assert.Equal("cancelled", await app.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = waiting.Id }));

        var answered = await p.Start(starter);
        Assert.Equal(2, (await p.Play(answered)).Count);
        Assert.Empty(await Timers(answered));
        Assert.Equal("completed", await p.Status(answered));
    }

    /// <summary>«اگر تا ۲ روز نظر نداد بدون نظر او ادامه پیدا کند»: the case goes on to who comes next, and what was not entered is missed by nobody.</summary>
    [DbFact]
    public async Task A_case_goes_on_without_whoever_did_not_answer()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند موضوع خرید را ثبت می‌کند. کارشناس حقوقی ظرف ۲ روز نظر حقوقی را ثبت می‌کند. اگر تا ۲ روز نظر نداد، بدون نظر او به مرحله بعد برود. مدیر مالی تأیید می‌کند.");
        var id = await p.Start(starter);
        var opinion = Assert.Single(await p.Open(id));
        await Engine(async e => await e.FireTimer(Assert.Single(await Timers(id)).Id, default));
        var next = Assert.Single(await p.Open(id));
        Assert.True(next.Approval && next.NodeId != opinion.NodeId);
        Assert.Single(await p.Play(id));
        Assert.Equal("completed", await p.Status(id));
    }

    /// <summary>«اگر تا ۲ روز پاسخ نداد تأیید شده تلقی شود», where the text says what a yes and what a no lead to: silence is a yes, so the way of a yes opens and the refusal's is not taken;
    /// and whoever answers in time is heard as ever.</summary>
    [DbTheory]
    [InlineData("کارمند درخواست مرخصی را با تاریخ شروع ثبت می‌کند. مدیر مستقیم ظرف یک روز تأیید یا رد می‌کند. اگر تا یک روز پاسخ نداد تأیید شده تلقی شود. در صورت تأیید کارشناس منابع انسانی مرخصی را ثبت می‌کند و در صورت رد به کارمند اطلاع داده می‌شود.", "ثبت مرخصی")]
    [InlineData("کارمند درخواست خرید را ثبت می‌کند. مدیر مالی ظرف ۲ روز تأیید می‌کند. اگر تا ۲ روز تأیید نکرد، تأیید شده تلقی شود. اگر مدیر مالی تأیید کرد کارپرداز خرید می‌کند و اگر رد کرد به کارمند اطلاع داده شود.", "خرید توسط کارپرداز")]
    [InlineData("کارمند درخواست خرید را ثبت می‌کند. مدیر مالی ظرف ۲ روز تأیید می‌کند. اگر تا ۲ روز پاسخ نداد خودکار تأیید شود. اگر تأیید کرد کارپرداز خرید می‌کند وگرنه به کارمند اطلاع داده می‌شود.", "خرید توسط کارپرداز")]
    [InlineData("کارمند درخواست مرخصی میده با تاریخ شروع. مدیر مستقیم ظرف یک روز تایید یا رد میکنه. اگه تا یک روز جواب نداد تایید شده حساب میشه. اگه تایید شد کارشناس منابع انسانی مرخصی رو ثبت میکنه و اگه رد شد به کارمند خبر میدیم.", "ثبت مرخصی")]
    public async Task A_case_nobody_answers_in_time_goes_on_as_approved(string text, string next)
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, text);
        var id = await p.Start(starter);
        var approval = Assert.Single(await p.Open(id));
        Assert.True(approval.Approval);
        var timer = Assert.Single(await Timers(id));
        await Engine(e => e.FireTimer(timer.Id, default));
        Assert.Equal(next, Assert.Single(await p.Open(id)).Name);
        Assert.Equal("active", await p.Status(id));
        // nobody refused: the notice of a refusal is never reached
        var refusal = p.Made.Steps.Single(s => s.Kind == StepKinds.Notify).NodeId;
        Task<IEnumerable<string>> Passed(Guid of) => app.Db.Query<string>("select node_id from bpm.activity_log where instance_id = @of", new { of });
        Assert.DoesNotContain(refusal, await Passed(id));
        Assert.Single(await p.Play(id));
        Assert.Equal("completed", await p.Status(id));
        Assert.DoesNotContain(refusal, await Passed(id));

        var refused = await p.Start(starter);
        Assert.Single(await p.Play(refused, (_, _) => true));
        Assert.Contains(refusal, await Passed(refused));
        var approved = await p.Play(await p.Start(starter));
        Assert.Equal([approval.Name, next], approved.Select(d => d.Name));
    }

    /// <summary>A deadline that is as many days as whoever asks enters (a plan no wording of the rules gives, a model's may), and what the case does by itself then: the task opens, and its timer comes
    /// as the deadline does.</summary>
    [DbTheory]
    [InlineData("end")]
    [InlineData("continue")]
    public async Task A_deadline_of_so_many_days_and_its_timer_come_together(string action)
    {
        var starter = await Staff();
        var admin = await app.AdminCtx();
        PlanStep Of(string id, string name) => new() { Id = id, Name = name, Kind = StepKinds.Task, Actor = new PlanActor { Text = "مدیر مالی", Name = "مدیر مالی", Kind = ActorKinds.Role } };
        var work = Of("s1", "تحویل کالا");
        (work.Due, work.Escalation) = ("[مهلت تحویل]", new PlanEscalation { Action = action });
        var plan = new ComposerPlan
        {
            Name = "تحویل کالا", Steps = [work, Of("s2", "پرداخت")],
            Forms = [new PlanForm { Ref = "case", Title = "تحویل کالا", Sections = [new PlanSection { Fields = [new PlanField { Label = "مهلت تحویل", Type = "number", Required = true, Step = "start" }] }] }],
        };
        var (row, key) = await app.WithScope(async sp =>
        {
            var catalog = await sp.GetRequiredService<IComposerCatalog>().Load(admin, app.Bank.Workspace, default);
            var made = await sp.GetRequiredService<IPlanCompiler>().Compile(admin, plan, catalog, [], new CompileOptions { ProcessOnly = true });
            Assert.False(made.HasErrors || made.HasOpenQuestions);
            var defs = sp.GetRequiredService<ProcessDefinitions>();
            var id = await defs.Create(admin, new ProcessInput(app.Bank.Workspace, "days-" + action, "تحویل کالا " + action, null, null, null, null), default);
            await defs.Publish(admin, id, new Raval.Modules.Bpm.Api.PublishInput(made.Xml, "test"), default);
            return (await defs.Get(id, default), made.Forms[0].Fields[0].Key);
        });
        var instance = await app.WithScope(async sp => (await sp.GetRequiredService<ProcessEngine>().Start(BankTestApp.Ctx(starter, "starter"), row, new StartInput(new JsonObject { [key] = 3 }), default)).InstanceId);
        Task<IEnumerable<(string Name, DateTime? Due)>> Open() => app.Db.Query<(string, DateTime?)>("select name, due_at from bpm.tasks where instance_id = @instance and status in ('open', 'waiting')", new { instance });
        Assert.Empty(await app.Db.Query<string>("select error from bpm.incidents where instance_id = @instance and resolved_at is null", new { instance }));
        var open = Assert.Single(await Open());
        var timer = Assert.Single(await Timers(instance));
        Assert.Equal(open.Due!.Value, timer.At, TimeSpan.FromSeconds(1));
        var cal = await app.WithScope(sp => sp.GetRequiredService<BusinessCalendar>().Snapshot());
        Assert.InRange(cal.Between(DateTime.UtcNow, timer.At), TimeSpan.FromHours(15.9), TimeSpan.FromHours(24));
        await Engine(e => e.FireTimer(timer.Id, default));
        Assert.Equal(action == "end" ? [] : ["پرداخت"], (await Open()).Select(t => t.Name));
    }

    /// <summary>«یک روز قبل از پایان مهلت به او یادآوری شود، اگر دیر شد به مدیرش خبر داده شود و بعد از ۲ روز دیگر به معاون سپرده شود»: each in its time, to whom the text means — the
    /// manager of whoever is late, not of whoever asked.</summary>
    [DbFact]
    public async Task Whoever_is_late_is_reminded_their_own_manager_told_and_the_work_handed_over_in_turn()
    {
        var starter = await Staff();
        var p = await MadeProcess.Of(app, "کارمند موضوع خرید را ثبت می‌کند. مدیر مالی ظرف ۵ روز تأیید می‌کند. یک روز قبل از پایان مهلت به او یادآوری شود. اگر دیر شد به مدیرش خبر داده شود و بعد از ۲ روز دیگر به مدیر منابع انسانی ارجاع شود.");
        var id = await p.Start(starter);
        var task = Assert.Single(await p.Open(id));
        var cal = await app.WithScope(sp => sp.GetRequiredService<BusinessCalendar>().Snapshot());
        var ahead = await Ahead(task.Id);
        // (a day before the deadline; the manager as it passes; the work two working days later)
        Assert.Equal(TimeSpan.FromHours(8), cal.Between(ahead["warn"], ahead["due"]));
        var levels = ahead.Where(x => x.Key.StartsWith("esc", StringComparison.Ordinal)).OrderBy(x => x.Value).ToList();
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromHours(16)], levels.Select(l => cal.Between(ahead["due"], l.Value)));

        var holder = task.AssigneeId ?? (await p.Takers(task)).Single();
        // (their manager is set for this case only: nobody else's test finds them with another)
        var (was, boss) = (await app.Db.Scalar<Guid?>("select manager_id from iam.users where id = @id", new { id = holder }), app.Bank.People["علی محمدی"]);
        await app.Db.Exec("update iam.users set manager_id = @boss where id = @id", new { id = holder, boss });
        async Task<List<(Guid User, string Title)>> Fired(string kind, int index = 0)
        {
            var since = await app.Db.Scalar<DateTime>("select clock_timestamp()");
            await Engine(e => e.SlaJob(new JsonObject { ["taskId"] = task.Id.ToString(), ["kind"] = kind, ["index"] = index, ["round"] = 1 }, default));
            return [.. await app.Db.Query<(Guid, string)>("select user_id, title from core.notifications where created_at >= @since and title like '%' || @name || '%' order by created_at, id", new { since, name = task.Name })];
        }
        Assert.Contains(await Fired("warn"), n => n.User == holder && n.Title.Contains("رو به پایان"));
        await Fired("due");
        try { Assert.Equal([boss], (await Fired("escalate", int.Parse(levels[0].Key[3..], CultureInfo.InvariantCulture))).Select(n => n.User)); }
        finally { await app.Db.Exec("update iam.users set manager_id = @was where id = @id", new { id = holder, was }); }
        await Fired("escalate", int.Parse(levels[1].Key[3..], CultureInfo.InvariantCulture));
        // the work is now whoever's it was handed to, and they end the case
        var over = Assert.Single(await p.Open(id));
        Assert.DoesNotContain(holder, await p.Takers(over));
        Assert.Single(await p.Play(id));
        Assert.Equal("completed", await p.Status(id));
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

/// <summary>Processes made in a bank whose units mostly have no head (<see cref="MadeProcessTests"/> gives each of them one), and whose forms are changed.</summary>
public class MadeInTheBankAsItIsTests(BankTestApp app) : IClassFixture<BankTestApp>
{
    /// <summary>«اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند» on the organisation's own form, which asks everybody and requires nobody: an annual leave needs no doctor's note.</summary>
    [DbFact]
    public async Task A_reused_form_does_not_ask_a_sick_note_of_an_annual_leave()
    {
        var admin = await app.AdminCtx();
        await app.WithScope(async sp =>
        {
            var forms = sp.GetRequiredService<FormStore>();
            var form = await forms.Require(app.Bank.Forms["leave-request"]);
            var schema = (JsonObject)form.DraftSchema.DeepClone();
            ((JsonArray)schema["components"]!).Add(new JsonObject { ["key"] = "cert", ["label"] = "گواهی پزشک", ["type"] = "file" });
            await forms.Update(admin, form.Id, new FormUpdate(null, null, null, null, null, schema, null));
            await forms.Publish(admin, form.Id, "گواهی");
            return 0;
        });
        var p = await MadeProcess.Of(app, "کارمند درخواست مرخصی را با نوع مرخصی، از تاریخ و تا تاریخ ثبت می‌کند. اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند. مدیر مستقیم تأیید می‌کند.");
        Assert.Contains(p.Made.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("«گواهی پزشک»"));
        MadeProcess.Entry annual = f => f.Label == "نوع مرخصی" ? (true, (JsonNode?)f.Options!.First(o => o.Label == "استحقاقی").Value) : f.Label == "گواهی پزشک" ? (true, null) : (false, null);
        var id = await p.Start(app.Bank.People["رضا محمدی"], annual);
        await p.Play(id, told: annual);
        Assert.Equal("completed", await p.Status(id));
    }

    [DbFact]
    public async Task A_head_of_the_requesters_unit_that_is_nobody_is_told_in_the_draft()
    {
        var p = await MadeProcess.Of(app, "کارمند درخواست خرید را با شرح کالا ثبت می‌کند. مدیر بخش تأیید می‌کند. مسئول تدارکات خرید را انجام می‌دهد. مدیر بخش رسید را بررسی می‌کند.");
        // (once, though two steps are the head's)
        var told = Assert.Single(p.Made.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("مدیری"));
        Assert.Contains("«اداره اعتبارات»", told.Message);
        Assert.Contains("واحد دیگر", told.Message);
        // a request of somebody of such a unit does stop, and one of a unit with a head does not
        var stopped = await p.Start(app.Bank.People["علی محمدی"]);
        await Assert.ThrowsAnyAsync<Exception>(() => p.Play(stopped));
        Assert.Empty(await p.Open(stopped));
        var id = await p.Start(app.Bank.People["رضا محمدی"]);
        await p.Play(id);
        Assert.Equal("completed", await p.Status(id));
    }
}
