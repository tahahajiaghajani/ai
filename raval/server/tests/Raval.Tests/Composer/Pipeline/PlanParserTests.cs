using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// What the parser puts right in a small model's answer before anything is compiled — each seen in the live evaluation
/// with Qwen3-4B: the initiator's filling of the request written as a first step, «متقاضی» given as a person, a person's
/// review called an operation, a condition on «outcome» written as if it were information, fields entered by a
/// notification.
/// </summary>
public class PlanParserTests
{
    private static PlanParser.StructureResult Parse(string json) => PlanParser.Structure(JsonNode.Parse(json));

    [Fact]
    public void The_initiator_filling_the_request_is_the_start_not_a_step()
    {
        var r = Parse("""
            {"name":"وام","steps":[
              {"id":"s1","name":"پرکردن فرم درخواست","kind":"task","actor":{"text":"متقاضی","kind":"person","name":"متقاضی"},"fills":["مبلغ وام"]},
              {"id":"s2","name":"بررسی","kind":"task","actor":{"text":"کارشناس","kind":"role","name":"کارشناس اعتبارات"}},
              {"id":"s3","name":"اصلاح","kind":"task","actor":{"text":"همان متقاضی","kind":"sameAs","step":"s1"}}]}
            """);
        Assert.Equal(["s2", "s3"], r.Steps.Select(s => s.Id));
        Assert.Equal(ActorKinds.Initiator, r.Steps[1].Actor!.Kind);
        Assert.Contains(r.Notes, n => n.Contains("پرکردن فرم درخواست"));
    }

    [Fact]
    public void A_lone_initiator_task_and_a_conditional_one_stay_steps()
    {
        Assert.Single(Parse("""{"steps":[{"id":"s1","name":"ثبت","kind":"task","actor":{"text":"متقاضی","kind":"initiator"}}]}""").Steps);
        var r = Parse("""
            {"steps":[{"id":"s1","name":"ثبت مدارک","kind":"task","actor":{"text":"متقاضی","kind":"initiator"},"onlyIf":{"field":"مبلغ","op":"gt","value":"۱۰"}},
                      {"id":"s2","name":"بررسی","kind":"task","actor":{"text":"رئیس شعبه","kind":"role"}}]}
            """);
        Assert.Equal(2, r.Steps.Count);
    }

    [Theory]
    [InlineData("متقاضی", "person")]
    [InlineData("خود کارمند", "role")]
    [InlineData("همان مشتری", "person")]
    [InlineData("درخواست‌کننده", "unit")]
    public void Applicant_words_are_the_initiator_whatever_kind_the_model_gave(string words, string kind)
    {
        var a = PlanParser.Actor(new JsonObject { ["text"] = words, ["kind"] = kind, ["name"] = words })!;
        Assert.Equal(ActorKinds.Initiator, a.Kind);
        Assert.Null(a.Name);
        // a real name with such a word in it is not
        Assert.Equal(ActorKinds.Role, PlanParser.Actor(new JsonObject { ["text"] = "کارشناس امور مشتریان", ["kind"] = "role" })!.Kind);
    }

    [Fact]
    public void An_operation_a_person_does_is_a_task_a_record_stays_an_operation()
    {
        var r = Parse("""
            {"steps":[
              {"id":"s1","name":"بررسی مدارک","kind":"operation","actor":{"text":"کارشناس اعتبارات","kind":"role"}},
              {"id":"s2","name":"ثبت در فهرست","kind":"operation","actor":{"text":"سامانه","kind":"system"},"operation":{"type":"record","name":"اطلاعات مشتری"}},
              {"id":"s3","name":"استعلام","kind":"operation","actor":{"text":"معاون شعبه","kind":"role"},"operation":{"type":"inquiry","name":"ثبت شرکت‌ها"}}]}
            """);
        Assert.Equal([StepKinds.Task, StepKinds.Operation, StepKinds.Operation], r.Steps.Select(s => s.Kind));
    }

    [Fact]
    public void A_condition_on_outcome_is_the_outcome_of_the_approval_before_it()
    {
        var r = Parse("""
            {"steps":[
              {"id":"s1","name":"تأیید رئیس","kind":"approval","actor":{"text":"رئیس شعبه","kind":"role"}},
              {"id":"s2","name":"پرداخت","kind":"task","actor":{"text":"مدیر مالی","kind":"role"},"onlyIf":{"field":"outcome","op":"eq","value":"approve"}},
              {"id":"s3","name":"پیامک رد","kind":"notify","notice":{"to":{"text":"متقاضی","kind":"initiator"}},"onlyIf":{"field":"نتیجه","op":"neq","value":"تأیید"}}]}
            """);
        var paid = r.Steps[1].OnlyIf!;
        Assert.Equal(("s1", "approve", (string?)null), (paid.Step, paid.Outcome, paid.Field));
        Assert.Equal(("s1", "reject"), (r.Steps[2].OnlyIf!.Step, r.Steps[2].OnlyIf!.Outcome));
    }

    [Fact]
    public void A_field_a_notification_would_enter_goes_to_the_person_step_before_it_not_required()
    {
        var plan = new ComposerPlan
        {
            Steps =
            [
                new PlanStep { Id = "s1", Name = "بررسی", Kind = StepKinds.Task },
                new PlanStep { Id = "s2", Name = "پیامک", Kind = StepKinds.Notify },
            ],
        };
        var forms = PlanParser.Forms(JsonNode.Parse("""
            {"forms":[{"ref":"case","title":"فرم","role":"case","sections":[{"fields":[
              {"label":"شماره شبا","type":"sheba","required":true,"step":"s2"},
              {"label":"نظر","type":"textarea","required":true,"step":"s1"}]}]}]}
            """), plan);
        var fields = forms.Single().Sections.Single().Fields;
        Assert.Equal(("s1", false), (fields[0].Step, fields[0].Required));
        Assert.Equal(("s1", true), (fields[1].Step, fields[1].Required));
    }

    [Theory]
    [InlineData("مدیر مستقیم کارمند", "role", ActorKinds.InitiatorManager, null)]
    [InlineData("مدیر مستقیم", "person", ActorKinds.InitiatorManager, null)]
    [InlineData("مدیر بالاتر (دو سطح بالاتر)", "role", ActorKinds.ManagerChain, 2)]
    [InlineData("مدیر ۳ سطح بالاتر", "role", ActorKinds.ManagerChain, 3)]
    [InlineData("مدیر مالی", "role", ActorKinds.Role, null)]
    [InlineData("مدیر امور شعب", "role", ActorKinds.Role, null)]
    public void Managers_named_as_roles_are_the_initiators_managers(string words, string kind, string expected, int? levels)
    {
        var a = PlanParser.Actor(new JsonObject { ["text"] = words, ["kind"] = kind, ["name"] = words })!;
        Assert.Equal(expected, a.Kind);
        Assert.Equal(levels, a.Levels);
    }

    [Fact]
    public void A_unit_head_named_as_a_role_and_the_requesting_unit()
    {
        var head = PlanParser.Actor(new JsonObject { ["text"] = "مدیر واحد", ["kind"] = "role", ["name"] = "مدیر واحد" })!;
        Assert.Equal((ActorKinds.UnitManager, (string?)null), (head.Kind, head.Name));
        var named = PlanParser.Actor(new JsonObject { ["text"] = "مدیر واحد حقوقی", ["kind"] = "role" })!;
        Assert.Equal((ActorKinds.UnitManager, "حقوقی"), (named.Kind, named.Name));
        Assert.Equal(ActorKinds.Initiator, PlanParser.Actor(new JsonObject { ["text"] = "واحد درخواست‌کننده", ["kind"] = "unit", ["name"] = "واحد درخواست‌کننده" })!.Kind);
    }

    [Fact]
    public void A_decision_of_one_branch_puts_its_steps_in_the_main_path_under_its_condition()
    {
        var r = Parse("""
            {"steps":[{"id":"s1","name":"ثبت","kind":"task","actor":{"text":"کارشناس","kind":"role"}},
              {"id":"s2","name":"کمیته؟","kind":"decision","onlyIf":{"field":"برآورد قیمت","op":"gt","value":"200000000"},
               "branches":[{"steps":[{"id":"s3","name":"بررسی کمیته","kind":"task","actor":{"text":"کارپردازان","kind":"group"}}]}]},
              {"id":"s4","name":"پایان کار","kind":"task","actor":{"text":"مدیر مالی","kind":"role"}}]}
            """);
        Assert.Equal(["s1", "s3", "s4"], r.Steps.Select(s => s.Id));
        Assert.Equal(("برآورد قیمت", "gt"), (r.Steps[1].OnlyIf!.Field, r.Steps[1].OnlyIf!.Op));
    }

    [Fact]
    public void Tomans_the_model_left_out_come_back_from_the_description()
    {
        var steps = new List<PlanStep> { new() { Id = "s1", OnlyIf = new PlanCondition { Field = "برآورد قیمت", Op = "gt", Value = "200000000" } },
            new() { Id = "s2", OnlyIf = new PlanCondition { Field = "مبلغ", Op = "gt", Value = "۵۰۰ میلیون ریال" } } };
        PlanParser.Currency(steps, "اگر برآورد قیمت بیشتر از ۲۰۰ میلیون تومان باشد به کمیته می‌رود و اگر مبلغ بیش از ۵۰۰ میلیون ریال بود رئیس تأیید می‌کند.");
        Assert.Equal("200000000 تومان", steps[0].OnlyIf!.Value);
        Assert.Equal("۵۰۰ میلیون ریال", steps[1].OnlyIf!.Value);
        Assert.Equal([2_000_000_000m / 10], PlanParser.TomanAmounts("بیش از دویست میلیون تومان"));
    }

    [Fact]
    public void What_only_the_directory_reads_is_in_no_plan_a_model_gets()
    {
        // «مدیر مالی احمد احمدی»: the words after a role, of whoever of several does it
        var plan = new ComposerPlan { Name = "وام" };
        plan.Steps.Add(new PlanStep
        {
            Id = "s1", Name = "تأیید", Kind = StepKinds.Approval,
            Actor = new PlanActor { Text = "رئیس شعبه", Kind = ActorKinds.Role, Name = "رئیس شعبه", After = "کریم کریمی", Or = [new PlanActor { Text = "معاون شعبه", Kind = ActorKinds.Role, Name = "معاون شعبه", After = "سلیم سلیمی" }] },
        });
        var said = PlanParser.StructureJson(plan).ToJsonString(ComposerJson.Options);
        Assert.Contains("معاون شعبه", said, StringComparison.Ordinal);
        Assert.DoesNotContain("کریم کریمی", said, StringComparison.Ordinal);
        Assert.DoesNotContain("سلیم سلیمی", said, StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_model_has_no_words_for_stays_in_a_plan_it_revised()
    {
        PlanStep Step(string id, string kind, string who, string? reject = null) => new() { Id = id, Name = id, Kind = kind, OnReject = reject, Actor = new PlanActor { Text = who, Kind = ActorKinds.Role, Name = who } };
        var before = new ComposerPlan { Steps = { Step("s1", StepKinds.Approval, "رئیس شعبه"), Step("s2", StepKinds.Task, "کارشناس حقوقی"), Step("s3", StepKinds.Approval, "مدیر مالی", "previous") } };
        before.Steps[0].Actor!.Or = [new PlanActor { Text = "معاون شعبه", Kind = ActorKinds.Role, Name = "معاون شعبه" }];
        before.Steps[2].RejectTo = "s1";
        // the model answers the same steps, and one more
        var same = new ComposerPlan { Steps = { Step("s1", StepKinds.Approval, "رييس شعبه"), Step("s2", StepKinds.Task, "کارشناس حقوقی"), Step("s4", StepKinds.Task, "اداره مالی"), Step("s3", StepKinds.Approval, "مدیر مالی", "previous") } };
        PlanParser.Keep(before.Steps, same.Steps);
        Assert.Equal("معاون شعبه", Assert.Single(same.Steps[0].Actor!.Or!).Name);
        Assert.Equal("s1", same.Steps[3].RejectTo);
        // …and somebody else for the first, which a refusal ends now
        var other = new ComposerPlan { Steps = { Step("s1", StepKinds.Approval, "مدیر امور شعب"), Step("s3", StepKinds.Approval, "مدیر مالی", "end") } };
        PlanParser.Keep(before.Steps, other.Steps);
        Assert.Null(other.Steps[0].Actor!.Or);
        Assert.Null(other.Steps[1].RejectTo);
    }

    /// <summary>A deadline, a wait and the time of the whole case are a length of time or a day the case knows, however a model writes them.</summary>
    [Theory]
    [InlineData("P3D", "P3D")]
    [InlineData("۳ روز کاری", "P3D")]
    [InlineData("[تاریخ تحویل]", "[تاریخ تحویل]")]
    [InlineData(" [ تاریخ سفر ] - p3d", "[تاریخ سفر] - P3D")]
    [InlineData("[تاریخ سفر] – ۳ روز", "[تاریخ سفر] - P3D")]
    [InlineData("[تاریخ سفر] + یک هفته", "[تاریخ سفر] + P1W")]
    [InlineData("[تاریخ سفر] - P0D", "[تاریخ سفر]")]
    // (what is none of them stays as it is written, for the compiler to say so)
    [InlineData("تا تاریخ تحویل", "تا تاریخ تحویل")]
    public void A_time_is_a_length_or_a_day_the_case_knows(string written, string read)
    {
        var r = Parse(new JsonObject
        {
            ["caseDue"] = written,
            ["steps"] = new JsonArray(
                new JsonObject { ["id"] = "s1", ["name"] = "خرید", ["kind"] = "task", ["actor"] = new JsonObject { ["text"] = "مدیر مالی", ["kind"] = "role" }, ["due"] = written },
                new JsonObject { ["id"] = "s2", ["name"] = "انتظار", ["kind"] = "wait", ["wait"] = written }),
        }.ToJsonString());
        Assert.Equal((read, read, read), (r.CaseDue, r.Steps[0].Due, r.Steps[1].Wait));
        Assert.Equal(read, new ComposerPlan { Steps = { r.Steps[0] } } is var plan ? PlanParser.StructureJson(plan)["steps"]![0]!["due"]!.GetValue<string>() : null);
    }

    [Theory]
    [InlineData("""{"action":"end"}""", "P2D", "end", "")]
    [InlineData("""{"after":"","action":"continue"}""", "P2D", "continue", "")]
    [InlineData("""{"after":"P1D","action":"reassign"}""", null, "reassign", "P1D")]
    [InlineData("""{"after":"P1D"}""", "P2D", "remind", "P1D")]
    // neither a deadline nor a time: nothing can come of it
    [InlineData("""{"action":"notify"}""", null, null, null)]
    [InlineData("""{"after":""}""", "P2D", null, null)]
    public void What_comes_of_a_late_step_is_as_the_deadline_passes_where_no_time_is_said(string escalation, string? due, string? action, string? after)
    {
        var step = new JsonObject { ["id"] = "s1", ["name"] = "خرید", ["kind"] = "task", ["escalation"] = JsonNode.Parse(escalation) };
        if (due is not null) step["due"] = due;
        var late = Assert.Single(Parse(new JsonObject { ["steps"] = new JsonArray(step) }.ToJsonString()).Steps).Escalation;
        Assert.Equal((action, after), (late?.Action, late?.After));
    }

    /// <summary>Who is reminded while a step waits: the agents' JSON has no place for it, and it stays with the step a model leaves.</summary>
    [Fact]
    public void Reminders_are_kept_for_the_steps_a_model_leaves()
    {
        PlanStep Step(string id) => new() { Id = id, Name = id, Kind = StepKinds.Task, Due = "P5D" };
        var before = new ComposerPlan { Steps = { Step("s1"), Step("s2") } };
        before.Steps[0].Reminders.Add(new PlanReminder { At = "[مهلت] - P1D" });
        Assert.DoesNotContain("reminders", PlanParser.StructureJson(before).ToJsonString(), StringComparison.Ordinal);
        var now = new ComposerPlan { Steps = { Step("s1"), Step("s3") } };
        PlanParser.Keep(before.Steps, now.Steps);
        Assert.Equal("[مهلت] - P1D", Assert.Single(now.Steps[0].Reminders).At);
        Assert.Empty(now.Steps[1].Reminders);
    }

    /// <summary>What only a condition names is entered at the start, in a type it can be compared in.</summary>
    [Theory]
    [InlineData("میانگین نمره", ConditionOps.Lt, "۳", "number")]
    [InlineData("جمع سفارش", ConditionOps.Gte, "۲ میلیون تومان", "currency")]
    [InlineData("حال پرونده", ConditionOps.Eq, "باز", "text")]
    public void A_field_only_a_condition_names_can_be_compared(string field, string op, string value, string type)
    {
        var plan = new ComposerPlan { Name = "نمونه", Steps = [new PlanStep { Id = "s1", Name = "تأیید", Kind = StepKinds.Approval, OnlyIf = new PlanCondition { Field = field, Op = op, Value = value } }] };
        PlanParser.EnsureForms(plan, fillGaps: true);
        var made = PlanParser.FindField(plan, field)!;
        Assert.Equal((type, "start", true), (made.Type, made.Step, made.Required));
    }

    /// <summary>A model that writes the forms anew leaves out what the text says of a field beside its name: that is put back, over the labels the model used.</summary>
    [Fact]
    public void What_the_text_says_of_a_field_outlives_a_models_forms()
    {
        static PlanForm Form(params PlanField[] fields) => new() { Ref = "case", Title = "فرم", Role = FormRoles.Case, Sections = [new PlanSection { Fields = [.. fields] }] };
        var told = Form(
            new PlanField { Label = "تعداد", Type = "number", Min = 1 }, new PlanField { Label = "قیمت واحد", Type = "currency" }, new PlanField { Label = "مبلغ کل", Type = "currency", Formula = "[تعداد] * [قیمت واحد]" },
            new PlanField { Label = "دلیل", Type = "textarea", MinLength = 50 }, new PlanField { Label = "فوریت", Type = "select", Options = ["عادی", "فوری"], Default = "عادی" },
            new PlanField { Label = "تاریخ پایان", Type = "date", Check = ">= [تاریخ شروع]" }, new PlanField { Label = "مالیات", Type = "currency", Formula = "[نرخ] * [قیمت واحد]" });
        var now = Form(
            new PlanField { Label = "تعداد", Type = "number", Max = 10 }, new PlanField { Label = "قیمت  واحد", Type = "currency" }, new PlanField { Label = "مبلغ کل", Type = "currency", Required = true },
            new PlanField { Label = "دلیل", Type = "textarea" }, new PlanField { Label = "فوریت", Type = "select", Options = ["عادی", "فوری"] }, new PlanField { Label = "تاریخ شروع", Type = "date" },
            new PlanField { Label = "تاریخ پایان", Type = "date" }, new PlanField { Label = "مالیات", Type = "currency", Required = true });
        PlanParser.KeepSettings([told], [now]);
        var f = now.Sections[0].Fields.ToDictionary(x => x.Label);
        // (a limit the model gave stands as it gave it)
        Assert.Equal((null, 10m), (f["تعداد"].Min, f["تعداد"].Max));
        Assert.Equal(("[تعداد] * [قیمت  واحد]", false), (f["مبلغ کل"].Formula, f["مبلغ کل"].Required));
        Assert.Equal(50, f["دلیل"].MinLength);
        Assert.Equal("عادی", f["فوریت"].Default);
        Assert.Equal(">= [تاریخ شروع]", f["تاریخ پایان"].Check);
        // «نرخ» is in no form of the model's: whoever is asked enters it
        Assert.Equal((null, true), (f["مالیات"].Formula, f["مالیات"].Required));
    }

    /// <summary>The text's table outlives a model's forms: what it wrote as a line is a table again, one it left out is put back, and the columns it asked for one by one beside it go.</summary>
    [Fact]
    public void A_table_of_the_text_outlives_a_models_forms()
    {
        static PlanForm Form(params PlanField[] fields) => new() { Ref = "case", Title = "فرم", Role = FormRoles.Case, Sections = [new PlanSection { Fields = [.. fields] }] };
        static PlanField Table(string label, params string[] columns) => new() { Label = label, Type = "grid", Step = "start", Columns = [.. columns.Select(c => new PlanField { Label = c, Type = c is "مبلغ" ? "currency" : "text" })] };
        var told = Form(new PlanField { Label = "شهر مقصد", Step = "start" }, Table("جدول هزینه‌ها", "تاریخ", "شرح هزینه", "مبلغ"), Table("همراهان", "نام", "نسبت"),
            new PlanField { Label = "جمع کل هزینه‌ها", Type = "currency", Step = "start", Formula = "[جدول هزینه‌ها › مبلغ]" });
        var now = Form(new PlanField { Label = "شهر مقصد", Step = "start" }, new PlanField { Label = "جدول  هزینه‌ها", Type = "textarea", Step = "start" }, new PlanField { Label = "شرح هزینه", Step = "start" }, new PlanField { Label = "مبلغ", Type = "currency", Step = "start" },
            new PlanField { Label = "جمع کل هزینه‌ها", Type = "currency", Required = true, Step = "start" });
        PlanParser.KeepSettings([told], [now]);
        var f = now.Sections[0].Fields;
        Assert.Equal(["شهر مقصد", "جدول  هزینه‌ها", "جمع کل هزینه‌ها", "همراهان"], f.Select(x => x.Label));
        Assert.Equal(("grid", 3), (f[1].Type, f[1].Columns.Count));
        Assert.Equal(("[جدول  هزینه‌ها › مبلغ]", false), (f[2].Formula, f[2].Required));
        Assert.Equal(["نام", "نسبت"], f[3].Columns.Select(c => c.Label));
    }

    [Fact]
    public void A_table_is_read_from_a_models_answer_and_one_without_columns_is_a_long_text()
    {
        var plan = new ComposerPlan();
        plan.Forms = PlanParser.Forms(JsonNode.Parse("""
            {"forms":[{"ref":"case","title":"فرم","role":"case","sections":[{"fields":[
              {"label":"اقلام","type":"grid","columns":[{"label":"نام کالا","type":"text","required":true},{"label":"تعداد","type":"number","min":1},{"label":"تعداد","type":"number"},
                {"label":"زیر","type":"grid","columns":[{"label":"الف"}]},{"label":"مبلغ ردیف","type":"currency","formula":"[تعداد] * [قیمت]"}]},
              {"label":"قطعات","type":"table"}]}]}]}
            """), plan);
        foreach (var read in new[] { plan.Forms, PlanParser.Forms(PlanParser.FormsJson(plan), plan) })
        {
            var f = read[0].Sections[0].Fields;
            Assert.Equal("grid", f[0].Type);
            // (each column once; a row holds no table of its own)
            Assert.Equal(["نام کالا:text", "تعداد:number", "زیر:textarea", "مبلغ ردیف:currency"], f[0].Columns.Select(c => $"{c.Label}:{c.Type}"));
            Assert.Equal((1m, "[تعداد] * [قیمت]", true), (f[0].Columns[1].Min, f[0].Columns[3].Formula, f[0].Columns[0].Required));
            Assert.Equal(("textarea", 0), (f[1].Type, f[1].Columns.Count));
        }
    }

    /// <summary>The settings of a field pass through the plan's own JSON, which a model reads and answers with.</summary>
    [Fact]
    public void The_settings_of_a_field_are_read_from_a_models_answer()
    {
        var plan = new ComposerPlan();
        var forms = PlanParser.Forms(JsonNode.Parse("""
            {"forms":[{"ref":"case","title":"فرم","role":"case","sections":[{"fields":[
              {"label":"کد","type":"text","minLength":6,"maxLength":6},{"label":"نسخه","type":"number","default":"۱"},{"label":"تعداد","type":"number"},
              {"label":"جمع","type":"number","formula":"[نسخه] * [تعداد]"},{"label":"تعداد تأییدشده","type":"number","check":"<= [تعداد]"}]}]}]}
            """), plan);
        plan.Forms = forms;
        foreach (var read in new[] { forms, PlanParser.Forms(PlanParser.FormsJson(plan), plan) })
        {
            var f = read[0].Sections[0].Fields.ToDictionary(x => x.Label);
            Assert.Equal((6, 6), (f["کد"].MinLength, f["کد"].MaxLength));
            Assert.Equal(("۱", "[نسخه] * [تعداد]", "<= [تعداد]"), (f["نسخه"].Default, f["جمع"].Formula, f["تعداد تأییدشده"].Check));
        }
    }
}
