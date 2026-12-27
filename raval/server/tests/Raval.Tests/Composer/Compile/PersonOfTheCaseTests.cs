using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>«مدیر واحد نمره‌ها را وارد می‌کند. کارمند آن‌ها را می‌بیند …»: the employee chosen in the start form does the step and is told, by the engine's rule that
/// reads a person from the case.</summary>
public class PersonOfTheCaseTests
{
    private static readonly PlanField Score = Field("نمره", "number", true, "start");
    private static PlanField Employee(string step = "start") => Field("کارمند", "user", true, step);
    private static PlanStep Told(string id, PlanActor to) => new() { Id = id, Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = to } };

    [Fact]
    public async Task Whoever_is_chosen_in_the_form_does_the_step_and_is_told()
    {
        var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند")), Told("n", Role("کارمند"))], Employee(), Score));
        Clean(c);
        var key = FieldOf(c, "کارمند").Key;
        var rule = Model(c).Nodes["Activity_s1"].Config["assignment"]!.AsObject();
        Assert.Equal(("variable", key), (rule["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>()));
        Assert.Contains("«کارمند»", Step(c, "s1").Actor);
        Assert.Equal(key, Model(c).Nodes["Activity_n"].Config["connector"]!["to"]!.GetValue<string>());
    }

    [Fact]
    public async Task Whoever_a_step_chooses_does_the_next_one()
    {
        // «رئیس اداره کارشناس مسئول را تعیین می‌کند. کارشناس مسئول …»، «… نام جانشین را ثبت می‌کند. جانشین …»
        foreach (var (label, called) in new[] { ("کارشناس مسئول", "کارشناس مسئول"), ("نام جانشین", "جانشین") })
        {
            var c = await Compile(Plan("رسیدگی", [Task("s1", "تعیین " + called, Person("احمدی"), label), Task("s2", "رسیدگی", Role(called))], Score, Field(label, "user", true, "s1")));
            Clean(c);
            var rule = Model(c).Nodes["Activity_s2"].Config["assignment"]!.AsObject();
            Assert.Equal(("variable", FieldOf(c, label).Key), (rule["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>()));
            Assert.Contains($"«{label}»", Step(c, "s2").Actor);
        }
    }

    [Fact]
    public async Task Without_a_person_field_of_that_name_the_person_is_asked()
    {
        // a text of that name is nobody the engine can give work to
        foreach (var field in new[] { Field("کارمند", "text", true, "start"), Field("همکار جایگزین", "user", true, "start") })
        {
            var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], field, Score));
            Assert.Equal("actor:s1", Assert.Single(c.Questions).Id);
        }
    }

    [Fact]
    public async Task A_person_who_is_chosen_later_or_kept_secret_does_no_step()
    {
        var later = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند")), Task("s2", "انتخاب کارمند", Person("احمدی"), "کارمند")], Score, Employee("s2")));
        Assert.Equal("actor:s1", Assert.Single(later.Questions).Id);
        var secret = Employee();
        secret.Sensitive = true;
        var hidden = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], secret, Score));
        Assert.Equal("actor:s1", Assert.Single(hidden.Questions).Id);
    }

    [Fact]
    public async Task An_answer_about_who_it_is_comes_before_the_field()
    {
        var c = await Compile(Plan("ارزیابی", [Task("s1", "دیدن نمره", Role("کارمند"))], Employee(), Score), answers: [Answer("actor:s1", "user:" + Ahmadi)]);
        Clean(c);
        Assert.Equal("user", Model(c).Nodes["Activity_s1"].Config["assignment"]!["rule"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_people_of_the_unit_chosen_in_the_case_do_the_step()
    {
        // «مسئول رسیدگی … به واحد مربوطه ارجاع می‌دهد. واحد مربوط پاسخ می‌دهد»: said one way or another, it is the unit of the field
        foreach (var called in new[] { "واحد مربوطه", "واحد مربوط", "واحد مذکور", "واحد منتخب" })
        {
            var c = await Compile(Plan("رسیدگی", [Task("s1", "تعیین واحد مربوطه", Person("احمدی"), "واحد مربوطه"), Task("s2", "پاسخ", new PlanActor { Text = called, Kind = ActorKinds.Unit, Name = called })],
                Score, Field("واحد مربوطه", "orgUnit", true, "s1")));
            Clean(c);
            var rule = Model(c).Nodes["Activity_s2"].Config["assignment"]!.AsObject();
            Assert.Equal(("variable", FieldOf(c, "واحد مربوطه").Key), (rule["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>()));
            Assert.Contains("«واحد مربوطه»", Step(c, "s2").Actor);
        }
    }

    [Fact]
    public async Task A_unit_that_is_chosen_later_or_only_written_does_no_step()
    {
        foreach (var field in new[] { Field("واحد مربوطه", "text", true, "start"), Field("واحد مربوطه", "orgUnit", true, "s2") })
        {
            var c = await Compile(Plan("رسیدگی", [Task("s1", "پاسخ", new PlanActor { Text = "واحد مربوط", Kind = ActorKinds.Unit, Name = "واحد مربوط" }), Task("s2", "بایگانی", Person("احمدی"), "واحد مربوطه")], field, Score));
            Assert.Contains(c.Questions, q => q.Id == "actor:s1");
        }
    }

    [Fact]
    public async Task A_notice_to_the_unit_of_the_case_reaches_whoever_did_its_step_and_says_so()
    {
        var unit = new PlanActor { Text = "واحد مربوطه", Kind = ActorKinds.Unit, Name = "واحد مربوطه" };
        var c = await Compile(Plan("رسیدگی", [Task("s1", "پاسخ", unit), Told("n", unit)], Score, Field("واحد مربوطه", "orgUnit", true, "start")));
        var to = Model(c).Nodes["Activity_n"].Config["connector"]!["to"]!.GetValue<string>();
        Assert.Contains("Activity_s1", to);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "n");
    }

    [Fact]
    public async Task What_is_late_is_told_to_the_manager_of_the_unit_of_the_case()
    {
        var late = Task("s1", "پاسخ", new PlanActor { Text = "واحد مربوطه", Kind = ActorKinds.Unit, Name = "واحد مربوطه" });
        late.Due = "P3D";
        late.Escalation = new PlanEscalation { Action = "notify", To = new PlanActor { Text = "مدیر آن واحد", Kind = ActorKinds.UnitManager, Name = "واحد مربوط" } };
        var c = await Compile(Plan("رسیدگی", [late], Score, Field("واحد مربوطه", "orgUnit", true, "start")));
        Clean(c);
        var to = Model(c).Nodes["Activity_s1"].Config["sla"]?["escalations"]?[0]?["to"] ?? Model(c).Nodes["Activity_s1"].Config["escalations"]?[0]?["to"];
        Assert.Equal(("unitManager", "variable", FieldOf(c, "واحد مربوطه").Key), (to!["rule"]!.GetValue<string>(), to["unitFrom"]!.GetValue<string>(), to["unitVariable"]!.GetValue<string>()));
    }

    // ================================================================== the manager of whoever is chosen

    /// <summary>«کارشناس منابع انسانی … برای کارمند … . مدیر مستقیم کارمند …», as the rules read it.</summary>
    private static PlanActor Above(string of = "کارمند") => new() { Text = "مدیر مستقیم", Kind = ActorKinds.InitiatorManager, Of = of };

    private static void IsAbove(JsonNode? rule, string key) => Assert.Equal(("personManager", key, true, key),
        (rule!["rule"]!.GetValue<string>(), rule["variable"]!.GetValue<string>(), rule["skipSubject"]!.GetValue<bool>(), rule["subjectVariable"]!.GetValue<string>()));

    [Fact]
    public async Task The_manager_of_whoever_is_chosen_does_the_step_and_never_they_themselves()
    {
        var c = await Compile(Plan("انتقال", [Approval("s1", "تأیید مدیر مستقیم", Above()), Told("n", Above())], Employee(), Score));
        Assert.DoesNotContain(c.Issues, i => i.Severity == ComposerIssue.Error);
        Assert.Empty(c.Questions);
        var key = FieldOf(c, "کارمند").Key;
        IsAbove(Model(c).Nodes["Activity_s1"].Config["assignment"], key);
        Assert.Contains("«کارمند»", Step(c, "s1").Actor);
        // the message connector finds no managers itself: it reaches whoever did the step as that manager
        Assert.Contains("Activity_s1", Model(c).Nodes["Activity_n"].Config["connector"]!["to"]!.GetValue<string>());
    }

    [Fact]
    public async Task What_is_late_is_told_to_the_manager_of_whoever_is_chosen()
    {
        var late = Task("s1", "پاسخ", Role("کارمند"));
        late.Due = "P3D";
        late.Escalation = new PlanEscalation { Action = "notify", To = Above() };
        var c = await Compile(Plan("رسیدگی", [late], Employee(), Score));
        Clean(c);
        IsAbove(Model(c).Nodes["Activity_s1"].Config["sla"]?["escalations"]?[0]?["to"] ?? Model(c).Nodes["Activity_s1"].Config["escalations"]?[0]?["to"], FieldOf(c, "کارمند").Key);
    }

    [Fact]
    public async Task Where_nobody_is_chosen_before_the_step_it_is_the_manager_of_whoever_started_and_that_is_told()
    {
        var secret = Employee();
        secret.Sensitive = true;
        // a text, one chosen later, one kept secret, none
        foreach (var field in new[] { Field("کارمند", "text", true, "start"), Employee("s2"), secret, Field("همکار", "user", true, "start") })
        {
            var c = await Compile(Plan("انتقال", [Approval("s1", "تأیید مدیر مستقیم", Above()), Task("s2", "ثبت", Person("احمدی"), field.Step == "s2" ? [field.Label] : [])], field, Score));
            Assert.Equal("initiatorManager", Model(c).Nodes["Activity_s1"].Config["assignment"]!["rule"]!.GetValue<string>());
            Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "s1" && i.Message.Contains("«کارمند»", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task An_answer_about_who_it_is_comes_before_whose_manager_the_text_says()
    {
        var c = await Compile(Plan("انتقال", [Approval("s1", "تأیید مدیر مستقیم", Above())], Employee(), Score), answers: [Answer("actor:s1", "user:" + Ahmadi)]);
        Assert.Equal("user", Model(c).Nodes["Activity_s1"].Config["assignment"]!["rule"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_manager_of_the_unit_the_form_gives_somebody_new()
    {
        // «مشخصات همکار جدید … نام، واحد و سمت. مدیر واحد …»: they have no account yet, their unit is entered
        var head = new PlanActor { Text = "مدیر واحد", Kind = ActorKinds.UnitManager, Of = "واحد" };
        var c = await Compile(Plan("استخدام", [Task("s1", "خوشامد", head)], Score, Field("واحد", "orgUnit", true, "start")));
        Clean(c);
        var rule = Model(c).Nodes["Activity_s1"].Config["assignment"]!;
        Assert.Equal(("unitManager", "variable", FieldOf(c, "واحد").Key), (rule["rule"]!.GetValue<string>(), rule["unitFrom"]!.GetValue<string>(), rule["unitVariable"]!.GetValue<string>()));
        // «مدیر واحد» alone is of the unit of whoever started, whatever the form holds
        var own = await Compile(Plan("خرید", [Task("s1", "بررسی", new PlanActor { Text = "مدیر واحد", Kind = ActorKinds.UnitManager })], Score, Field("واحد", "orgUnit", true, "start")));
        Assert.NotEqual("variable", Model(own).Nodes["Activity_s1"].Config["assignment"]?["unitFrom"]?.GetValue<string>());
    }

    private static PlanActor Head => new() { Text = "مدیر واحد", Kind = ActorKinds.UnitManager, Name = "مدیر واحد" };
    private static FakeDirectory Heads(string? kind = null)
    {
        var rule = new JsonObject { ["rule"] = "unitManager", ["unitFrom"] = "initiator" };
        if (kind is not null) rule["unitKind"] = kind;
        return Directory().Name("مدیر واحد", rule, "مدیر واحد آغازکننده");
    }

    /// <summary>«مدیر واحد درخواست را بررسی می‌کند» of the head's own request: the engine gives it to the head above. An approval it gives to another by itself (the four-eyes rule).</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("اداره")]
    public async Task The_work_of_the_requesters_head_is_not_their_own_to_do(string? kind)
    {
        var c = await Compile(Plan("خرید", [Task("s1", "بررسی درخواست", Head), Approval("s2", "تأیید مدیر واحد", Head), Told("n", Head)], Score), directory: Heads(kind));
        Clean(c);
        JsonObject Rule(string step) => Model(c).Nodes["Activity_" + step].Config["assignment"]!.AsObject();
        Assert.True(Rule("s1")["skipSubject"]!.GetValue<bool>());
        Assert.Equal(kind, Rule("s1")["unitKind"]?.GetValue<string>());
        Assert.False(Rule("s2").ContainsKey("skipSubject"));
        // (a notice to them is still a notice to whoever did that step)
        Assert.Contains(c.Issues, i => i.Ref == "n" && i.Message.Contains("به انجام‌دهندهٔ «تأیید مدیر واحد» فرستاده می‌شود"));
    }

    /// <summary>«اگر دیر شد به درخواست‌دهنده خبر داده شود»: the engine tells those a step is about nothing of it, so the step is not about them.</summary>
    [Fact]
    public async Task Whoever_asked_still_hears_that_the_work_of_their_head_is_late()
    {
        PlanStep Late(PlanActor to) => new() { Id = "s1", Name = "بررسی درخواست", Kind = StepKinds.Task, Actor = Head, Due = "P2D", Escalation = new PlanEscalation { After = "", Action = "notify", To = to } };
        var told = await Compile(Plan("خرید", [Late(Initiator())], Score), directory: Heads());
        Assert.Null(Model(told).Nodes["Activity_s1"].Config["assignment"]!["skipSubject"]);
        var other = await Compile(Plan("خرید", [Late(Person("احمدی"))], Score), directory: Heads());
        Assert.True(Model(other).Nodes["Activity_s1"].Config["assignment"]!["skipSubject"]!.GetValue<bool>());
    }
}
