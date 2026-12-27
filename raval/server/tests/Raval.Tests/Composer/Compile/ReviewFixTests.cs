using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>What the adversarial review of the compiler found, each held by a test: what a parallel block guarantees
/// after its join, «… و نیم» after a scale, negative extra outcomes, conditional fields of a reused form, «none of these»,
/// the implicit default branch in the preview, step ids, and names the engine writes into the case.</summary>
public class ReviewFixTests
{
    private static string Expr(Composition c, string stepId) => c.Steps.Single(s => s.Id == stepId).Expression ?? "";

    [Fact]
    public async Task After_a_join_only_what_ran_on_every_path_of_each_branch_counts_as_done()
    {
        // parallel p: branch 1 = decision d (amount high → x fills «نظر ویژه»; otherwise → y), branch 2 = z; then w
        var decision = new PlanStep
        {
            Id = "d", Name = "مبلغ؟", Kind = StepKinds.Decision,
            Branches =
            [
                new PlanBranch { Name = "بزرگ", When = When("مبلغ", "gt", "۵۰۰ میلیون ریال"), Steps = [Task("x", "نظر ویژه", Person("احمدی"), "نظر ویژه")] },
                new PlanBranch { Name = "کوچک", Otherwise = true, Steps = [Task("y", "بررسی عادی", Person("احمدی"))] },
            ],
        };
        var parallel = new PlanStep
        {
            Id = "p", Name = "هم‌زمان", Kind = StepKinds.Parallel,
            Branches = [new PlanBranch { Steps = [decision] }, new PlanBranch { Steps = [Task("z", "بررسی مالی", Person("احمدی"))] }],
        };
        var w = Task("w", "تأیید نهایی", SameAs("x"));
        w.OnlyIf = When("نظر ویژه", "eq", "خوب");
        var c = await Compile(Plan("وام", [Task("s1", "ثبت", Person("احمدی")), parallel, w],
            Field("مبلغ", "currency", true, "start"), Field("نظر ویژه", "text", true, "x")));
        // x did not run on every path: its field is checked for existence, and w may not go to whoever did x
        Assert.Contains("typeof", Expr(c, "w"));
        Assert.Contains(c.Issues, i => i.Code == "same_as_later" && i.Ref == "w");
    }

    [Theory]
    [InlineData("یک میلیون و نیم", 1_500_000)]
    [InlineData("دو میلیارد و نیم ریال", 2_500_000_000)]
    [InlineData("یک و نیم میلیون", 1_500_000)]
    [InlineData("۵۰۰ میلیون", 500_000_000)]
    [InlineData("نیم", 0.5)]
    public void Half_after_a_scale_is_half_of_that_scale(string text, double value)
    {
        Assert.True(PersianAmount.TryParse(text, out var r));
        Assert.Equal((decimal)value, r.Value);
    }

    [Theory]
    [InlineData("۵۰۰ و ۷۰۰")]
    [InlineData("۵۰ و ۷۰ میلیون")]
    [InlineData("پانصد و هفتصد")]
    [InlineData("بیست و سی")]
    [InlineData("پنج و شش")]
    public void Two_numbers_joined_by_and_are_no_amount(string text) => Assert.False(PersianAmount.TryParse(text, out _));

    [Fact]
    public async Task A_negative_extra_outcome_of_an_approval_does_not_go_on_as_approved()
    {
        var a = Approval("a", "تأیید رئیس", Person("احمدی"), "end");
        a.Outcomes = ["تأیید", "رد", "بازگشت برای اصلاح"];
        var c = await Compile(Plan("وام", [a, Task("t", "پرداخت", Person("احمدی"))], Field("مبلغ", "currency", true, "start")));
        var m = Model(c);
        var gate = m.Nodes.Values.Single(n => n.Id == "Gateway_a_outcome");
        var goOn = gate.Outgoing.Select(f => m.Flows[f]).Single(f => f.Name == "تأیید").Expression!;
        Assert.Contains("== \"approve\"", goOn);
        Assert.DoesNotContain("!=", goOn);
        var negative = (c.Steps.Single(s => s.Id == "a"), m.Nodes["Activity_a"].Config["outcomes"]!.AsArray()
            .OfType<JsonObject>().Single(o => o["label"]!.GetValue<string>() == "بازگشت برای اصلاح"));
        Assert.Equal("negative", negative.Item2["type"]!.GetValue<string>());
        Assert.DoesNotContain(negative.Item2["key"]!.GetValue<string>(), goOn);
    }

    [Fact]
    public async Task A_required_field_of_a_reused_form_shown_only_sometimes_is_checked_for_existence()
    {
        var home = CatalogField("homeValue", "ارزش ملک", "currency", true, new JsonObject { ["visibleIf"] = "loanType == 'home'" });
        var form = CatalogForm("loan-form", "فرم وام", "form", CatalogField("loanType", "نوع وام", "text", true), home);
        var plan = Plan("وام", [Task("s1", "بررسی", Person("احمدی"))]);
        plan.Forms[0].Existing = "loan-form";
        plan.Forms[0].Sections[0].Fields = [Field("نوع وام", "text", true, "start"), Field("ارزش ملک", "currency", true, "start")];
        plan.Steps[0].OnlyIf = When("ارزش ملک", "gt", "۱ میلیارد ریال");
        var c = await Compile(plan, Catalog([form]));
        Assert.Contains("typeof homeValue", Expr(c, "s1"));
    }

    [Fact]
    public async Task None_of_these_compiles_to_a_negated_list()
    {
        var s1 = Task("s1", "بررسی ویژه", Person("احمدی"));
        s1.OnlyIf = When("نوع وام", "neq", null, "مسکن", "خودرو");
        var s2 = Task("s2", "بررسی مبلغ", Person("احمدی"));
        s2.OnlyIf = When("مبلغ", "neq", null, "۱۰۰ میلیون ریال", "۲۰۰ میلیون ریال");
        var c = await Compile(Plan("وام", [s1, s2], Field("نوع وام", "select", true, "start", "مسکن", "خودرو", "کالا"), Field("مبلغ", "currency", true, "start")));
        Clean(c);
        Assert.Contains("!contains([", Expr(c, "s1"));
        Assert.Contains("!(", Expr(c, "s2"));
        Assert.Contains("100000000", Expr(c, "s2"));
        Assert.Contains("200000000", Expr(c, "s2"));
    }

    // ------------------------------------------------------------------ a decision without «در غیر این صورت»

    private static PlanStep Two(PlanCondition one, PlanCondition other) => new()
    {
        Id = "d", Name = "کدام؟", Kind = StepKinds.Decision,
        Branches = [new PlanBranch { When = one, Steps = [Task("a", "کار یکم", Person("احمدی"))] }, new PlanBranch { When = other, Steps = [Task("b", "کار دوم", Person("احمدی"))] }],
    };

    /// <summary>Whether the second way is taken when neither condition holds: its flow is the split's default.</summary>
    private static bool Falls(Composition c)
    {
        var m = Model(c);
        return m.Flows[m.Node(Step(c, "d").NodeId).DefaultFlow!].Target == Step(c, "b").NodeId;
    }

    [Theory]
    // every choice, yes and no, a whole range: the last way is the rest
    [InlineData("نوع", "eq", "خرید", "eq", "خدمات", 2, true, null)]
    [InlineData("مبلغ", "lte", "۵۰۰ میلیون ریال", "gt", "۵۰۰ میلیون ریال", 2, true, null)]
    // a third choice is neither: nothing of it is done, and it is named
    [InlineData("نوع", "eq", "خرید", "eq", "خدمات", 3, false, "برای «اجاره» راهی گذاشته نشد")]
    // the amount itself, forgotten between «کمتر از» and «بیشتر از»: somebody does it, and the preview says who
    [InlineData("مبلغ", "lt", "۵۰۰ میلیون ریال", "gt", "۵۰۰ میلیون ریال", 2, true, "درست «۵۰۰ میلیون ریال»")]
    // a hole in the middle is told
    [InlineData("مبلغ", "lte", "۵۰۰ میلیون ریال", "gt", "۱ میلیارد ریال", 2, false, "بین «۵۰۰ میلیون ریال» و «۱ میلیارد ریال»")]
    // «زیر ۱۰ میلیون …، ۱۰ تا ۵۰ میلیون …»: more than that is nobody's
    [InlineData("مبلغ", "lt", "۱۰ میلیون ریال", "eq", "۱۰ میلیون ریال", 2, false, null)]
    public async Task What_no_condition_of_a_decision_holds_for_goes_past_it(string field, string op, string value, string op2, string value2, int choices, bool last, string? told)
    {
        var fields = new[] { Field("مبلغ", "currency", true, "start"), Field("نوع", "select", true, "start", [.. new[] { "خرید", "خدمات", "اجاره" }.Take(choices)]) };
        var c = await Compile(Plan("وام", [Two(When(field, op, value), When(field, op2, value2)), Task("z", "بایگانی", Person("احمدی"))], fields));
        Assert.Equal(last, Falls(c));
        Assert.Equal(told is not null, c.Issues.Any(i => i.Ref == "d" && i.Severity == ComposerIssue.Warning));
        if (told is not null) Assert.Contains(c.Issues, i => i.Ref == "d" && i.Message.Contains(told));
        if (!last) Assert.Contains(c.Issues, i => i.Ref == "d" && i.Message.Contains("انجام نمی‌شود"));
    }

    /// <summary>«درخواست‌ها چهار نوع است …» with nobody for some of them: each is named, also where a way is of several or of all but some.</summary>
    [Theory]
    [InlineData("eq", "برقی", "eq", "مکانیکی", "«ساختمانی» یا «تأسیساتی»")]
    [InlineData("in", "برقی|ساختمانی", "eq", "مکانیکی", "«تأسیساتی»")]
    [InlineData("neq", "برقی", "eq", "مکانیکی", "«برقی»")]
    public async Task A_kind_no_way_is_given_is_named(string op, string first, string op2, string second, string left)
    {
        static PlanCondition Of(string op, string value) => value.Split('|') is { Length: > 1 } several ? When("نوع درخواست", op, null, several) : When("نوع درخواست", op, value);
        var c = await Compile(Plan("تعمیرات", [Two(Of(op, first), Of(op2, second))], Field("نوع درخواست", "select", true, "start", "برقی", "مکانیکی", "ساختمانی", "تأسیساتی")));
        Clean(c);
        Assert.Contains(c.Issues, i => i.Ref == "d" && i.Severity == ComposerIssue.Warning && i.Message.Contains($"برای {left} راهی گذاشته نشد"));
    }

    /// <summary>A kind with a step of its own beside the decision has somebody: only the other is named.</summary>
    [Fact]
    public async Task A_kind_with_a_step_of_its_own_beside_the_decision_is_not_named()
    {
        var own = Task("c", "بازدید محل", Person("احمدی"));
        own.OnlyIf = When("نوع درخواست", "eq", "ساختمانی");
        var c = await Compile(Plan("تعمیرات", [own, Two(When("نوع درخواست", "eq", "برقی"), When("نوع درخواست", "eq", "مکانیکی"))], Field("نوع درخواست", "select", true, "start", "برقی", "مکانیکی", "ساختمانی", "تأسیساتی")));
        Clean(c);
        Assert.Contains("برای «تأسیساتی» راهی", Assert.Single(c.Issues, i => i.Ref == "d" && i.Severity == ComposerIssue.Warning).Message);
    }

    [Fact]
    public async Task A_made_up_id_never_takes_another_steps_own_id()
    {
        // two steps «a», then a step whose own id is «a_2»: references to a_2 reach the third
        var third = Task("a_2", "سوم", SameAs("a_2"));
        var later = Task("t", "پایانی", SameAs("a_2"));
        var c = await Compile(Plan("روال", [Task("a", "یکم", Person("احمدی")), Task("a", "دوم", Person("احمدی")), Task("a_2", "سوم", Person("احمدی")), later]));
        var t = c.Steps.Single(s => s.Name == "پایانی");
        var target = c.Steps.Single(s => s.Name == "سوم");
        Assert.Equal(target.NodeId, t.Assignment!["nodeId"]!.GetValue<string>());
        Assert.Equal("a_2", target.Id);
        _ = third;
    }

    [Fact]
    public async Task A_reused_form_keyed_as_the_engine_writes_into_the_case_is_an_error()
    {
        var form = CatalogForm("old-form", "فرم قدیمی", "form", CatalogField("recordId", "شناسهٔ رکورد"), CatalogField("amount", "مبلغ", "currency", true));
        var plan = Plan("روال", [Task("s1", "بررسی", Person("احمدی"))]);
        plan.Forms[0].Existing = "old-form";
        plan.Forms[0].Sections[0].Fields = [Field("مبلغ", "currency", true, "start")];
        var c = await Compile(plan, Catalog([form]));
        Assert.Contains("key_collision", Errors(c));
    }

    [Fact]
    public async Task A_case_form_like_a_published_one_reuses_it_even_unasked()
    {
        var leave = CatalogForm("leave-request", "درخواست مرخصی", "form",
            CatalogField("leaveType", "نوع مرخصی"), CatalogField("fromDate", "از تاریخ", "date"), CatalogField("days", "تعداد روز", "number"));
        var plan = Plan("درخواست مرخصی", [Task("s1", "ثبت", Person("احمدی"))],
            Field("نوع مرخصی", "text", true, "start"), Field("از تاریخ", "date", true, "start"), Field("تعداد روز", "number", true, "start"));
        var c = await Compile(plan, Catalog([leave]));
        Assert.Equal(("existing", "leave-request"), (c.Forms[0].Status, c.Forms[0].Key));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("فرم موجود"));
        // a field it lacks: the person is asked
        plan.Forms[0].Sections[0].Fields.Add(Field("علت", "textarea", true, "start"));
        var asked = await Compile(plan, Catalog([leave]));
        Assert.Contains(asked.Questions, q => q.Id == "form:case");
        // every one of its fields under another title: the same form
        var renamed = Plan("پرونده مرخصی", [Task("s1", "ثبت", Person("احمدی"))],
            Field("نوع مرخصی", "text", true, "start"), Field("از تاریخ", "date", true, "start"), Field("تعداد روز", "number", true, "start"));
        Assert.Equal("existing", (await Compile(renamed, Catalog([leave]))).Forms[0].Status);
        // another title: a new form
        var other = Plan("درخواست مأموریت", [Task("s1", "ثبت", Person("احمدی"))], Field("از تاریخ", "date", true, "start"), Field("تعداد روز", "number", true, "start"));
        Assert.Equal("new", (await Compile(other, Catalog([leave]))).Forms[0].Status);
    }

    [Fact]
    public async Task A_fill_by_part_of_a_label_and_a_text_the_conditions_read_as_yes_no_or_a_number()
    {
        var s1 = Task("s1", "تطبیق مدارک", Person("احمدی"), "شناسه ملی");
        var s2 = Task("s2", "بررسی حقوقی", Person("احمدی"), "مطابقت قوانین", "سقف");
        var s3 = Task("s3", "تأیید", Person("احمدی"));
        s3.OnlyIf = new PlanCondition { All = [When("مطابقت قوانین", "isTrue"), When("سقف", "gt", "۱۰")] };
        var c = await Compile(Plan("حساب", [s1, s2, s3],
            Field("شناسه ملی شرکت", "text", false, "s1"), Field("مطابقت قوانین", "text", false, "s2"), Field("سقف", "text", false, "s2")));
        Assert.DoesNotContain("unknown_fill", Errors(c));
        Assert.Contains("شناسه ملی شرکت", c.Steps.Single(x => x.Id == "s1").Editable);
        Assert.Equal("checkbox", FieldOf(c, "مطابقت قوانین").Type);
        Assert.Equal("number", FieldOf(c, "سقف").Type);
        Assert.False(c.HasErrors, Describe(c));
    }
}
