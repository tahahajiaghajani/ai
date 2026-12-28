using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>COMPOSER.md §3.1–3.2: the case form and step forms, fields canonicalised against the catalog, lookups, existing
/// forms reused as is (or copied when the person says so), required only at the start, field states per step.</summary>
public class FormCompileTests
{
    private static ComposerPlan Loan(params PlanField[] fields) =>
        Plan("درخواست وام", [Task("s1", "بررسی کارشناس", Person("احمدی"))], fields);

    private static JsonObject SchemaField(ComposedForm form, string key) =>
        SchemaFields(form.Schema!).FirstOrDefault(f => J.Str(f, "key") == key) ?? throw new Xunit.Sdk.XunitException($"no {key} in the schema");

    [Fact]
    public async Task NewFieldsAreBuiltAsTheFormDesignerBuildsThem()
    {
        var c = await Compile(Loan(
            Field("نام متقاضی", "text", required: true, step: "start"),
            Field("کد ملی", required: true),
            Field("مبلغ وام", "number", required: true),
            Field("نوع وام", "select", false, null, "مسکن", "خودرو", "کالا"),
            Field("جنسیت"),
            Field("نظر کارشناس", "textarea", required: true, step: "s1")));
        Clean(c);
        var form = Assert.Single(c.Forms);
        Assert.Equal(("new", FormRoles.Case, c.ProcessKey + "-case"), (form.Status, form.Role, form.Key));

        // the form designer's AI decides type and sensitivity from the label, and the key
        var national = FieldOf(c, "کد ملی");
        Assert.Equal(("nationalCode", "nationalCode", true), (national.Key, national.Type, national.Sensitive));
        Assert.Equal("last4", J.Str(SchemaField(form, "nationalCode"), "mask"));
        Assert.Equal(FieldTypes.Labels["nationalCode"], national.TypeLabel);
        var amount = FieldOf(c, "مبلغ وام");
        Assert.Equal(("loanAmount", "currency"), (amount.Key, amount.Type));
        Assert.True(J.Bool(SchemaField(form, "loanAmount"), "showWords"));
        // options keep their order; their values are made from their labels, distinct
        var kind = FieldOf(c, "نوع وام");
        Assert.Equal(["مسکن", "خودرو", "کالا"], kind.Options);
        var values = (SchemaField(form, kind.Key)["options"] as JsonArray)!.Select(o => J.Str((JsonObject)o!, "value")).ToList();
        Assert.Equal(3, values.Distinct().Count());
        Assert.Equal("radio", FieldOf(c, "جنسیت").Type);
        Assert.Equal(["مرد", "زن"], FieldOf(c, "جنسیت").Options);
        Assert.All(form.Fields, f => Assert.Matches(FormLinter.KeyRe(), f.Key));
        Assert.Equal(form.Fields.Count, form.Fields.Select(f => f.Key).Distinct().Count());
        // one section: the fields stand at the top of the schema
        Assert.DoesNotContain(form.Schema!["components"]!.AsArray(), x => J.Str((JsonObject)x!, "type") == "section");
        Assert.DoesNotContain(FormLinter.Lint(form.Schema!.DeepClone().AsObject()), i => i.Severity == "error");
        Assert.Equal(new ReuseCounts { NewForms = 1, NewFields = 6 }, c.Reuse, ReuseComparer.Instance);
    }

    [Fact]
    public async Task OnlyStartFieldsAreRequiredByTheFormLaterOnesByTheirStep()
    {
        var c = await Compile(Loan(
            Field("نام متقاضی", "text", required: true),
            Field("توضیحات", "textarea"),
            Field("نظر کارشناس", "textarea", required: true, step: "s1")));
        Clean(c);
        var form = c.Forms[0];
        Assert.True(J.Bool(SchemaField(form, FieldOf(c, "نام متقاضی").Key), "required"));
        Assert.False(J.Bool(SchemaField(form, FieldOf(c, "توضیحات").Key), "required"));
        // required later: by the state of the step that enters it, never by the form (the start could not be sent)
        var opinion = FieldOf(c, "نظر کارشناس");
        Assert.False(J.Bool(SchemaField(form, opinion.Key), "required"));
        Assert.True(opinion.Required);
        Assert.Equal("s1", opinion.Step);
        Assert.Equal("start", FieldOf(c, "نام متقاضی").Step);

        var m = Model(c);
        var start = States(c, m, "StartEvent_1");
        Assert.Equal("required", start["نام متقاضی"]);
        Assert.Equal("editable", start["توضیحات"]);
        Assert.Equal("hidden", start["نظر کارشناس"]);
        var s1 = States(c, m, "Activity_s1");
        Assert.Equal("readonly", s1["نام متقاضی"]);
        Assert.Equal("required", s1["نظر کارشناس"]);
        Assert.Equal("readonly", m.Node("Activity_s1").Str("defaultFieldState"));
        var preview = Step(c, "s1");
        Assert.Equal(["نظر کارشناس"], preview.Required);
        Assert.Equal(["نام متقاضی", "توضیحات"], preview.ReadOnly);
        Assert.Equal(["نام متقاضی"], Step(c, "start").Required);
        Assert.Equal(["نظر کارشناس"], Step(c, "start").Hidden);
    }

    [Fact]
    public async Task FieldStatesFollowWhoEntersWhatAndWhatAStepHides()
    {
        var plan = Plan("بررسی پرونده",
        [
            Task("s1", "بررسی کارشناس", Person("احمدی"), "نظر کارشناس"),
            new PlanStep
            {
                Id = "d", Name = "نوع بررسی", Kind = StepKinds.Decision,
                Branches =
                [
                    new PlanBranch { Name = "حقوقی", When = When("نوع پرونده", "eq", "حقوقی"), Steps = [Task("a", "بررسی حقوقی", Person("احمدی"), "نظر حقوقی")] },
                    new PlanBranch { Name = "مالی", Otherwise = true, Steps = [Task("b", "بررسی مالی", Person("احمدی"), "نظر مالی")] },
                ],
            },
            new PlanStep { Id = "s3", Name = "تصمیم نهایی", Kind = StepKinds.Approval, Actor = Manager(), Hides = ["کد ملی"] },
        ],
            Field("نوع پرونده", "select", true, null, "حقوقی", "مالی"),
            Field("کد ملی", required: true),
            Field("نظر کارشناس", "textarea"),
            Field("نظر حقوقی", "textarea"),
            Field("نظر مالی", "textarea"));
        var c = await Compile(plan);
        Clean(c);
        var m = Model(c);
        var s1 = States(c, m, "Activity_s1");
        Assert.Equal(("readonly", "editable", "hidden", "hidden"), (s1["کد ملی"], s1["نظر کارشناس"], s1["نظر حقوقی"], s1["نظر مالی"]));
        // a branch never sees what the other branch enters, nor what comes after the decision
        var a = States(c, m, "Activity_a");
        Assert.Equal(("readonly", "editable", "hidden"), (a["نظر کارشناس"], a["نظر حقوقی"], a["نظر مالی"]));
        var b = States(c, m, "Activity_b");
        Assert.Equal(("hidden", "editable"), (b["نظر حقوقی"], b["نظر مالی"]));
        // after the decision, what either branch entered is read-only; what the step hides is hidden
        var s3 = States(c, m, "Activity_s3");
        Assert.Equal(("readonly", "readonly", "readonly", "hidden"), (s3["نظر کارشناس"], s3["نظر حقوقی"], s3["نظر مالی"], s3["کد ملی"]));
        Assert.Contains("کد ملی", Step(c, "s3").Hidden);
    }

    [Fact]
    public async Task KnownFieldsAreCopiedWithTheirKeyTypeOptionsValidatorsAndSensitivity()
    {
        var catalog = Catalog(fields:
        [
            Known("کد ملی", "nationalId", "nationalCode", new JsonObject
            {
                ["type"] = "nationalCode", ["key"] = "nationalId", ["label"] = "کد ملی", ["sensitive"] = true, ["mask"] = "last4",
                ["help"] = "ده رقم", ["visibleIf"] = "customerType == 'real'",
                ["validation"] = new JsonObject { ["expr"] = "nationalId != ''", ["exprMessage"] = "لازم است" },
            }, "پروندهٔ مشتری"),
            Known("نوع وام", "loanType", "select", new JsonObject
            {
                ["type"] = "select", ["key"] = "loanType", ["label"] = "نوع وام",
                ["options"] = new JsonArray(new JsonObject { ["value"] = "home", ["label"] = "مسکن" }, new JsonObject { ["value"] = "car", ["label"] = "خودرو" }),
            }, "تسهیلات", "وام"),
            Known("مبلغ درخواستی", "requested", "currency", new JsonObject
            {
                ["type"] = "currency", ["key"] = "requested", ["label"] = "مبلغ درخواستی", ["validation"] = new JsonObject { ["min"] = 1000000 },
            }, "تسهیلات"),
            Known("جمع کل", "total", "calc", new JsonObject { ["type"] = "calc", ["key"] = "total", ["label"] = "جمع کل", ["expr"] = "a + b" }, "فاکتور"),
        ]);
        var c = await Compile(Loan(
            Field("کد ملی متقاضی", "nationalCode", required: true),
            Field("نوع وام", "select", false, null, "مسکن", "خودرو"),
            new PlanField { Label = "مبلغ", Type = "currency", Required = true, Existing = "مبلغ درخواستی" },
            Field("جمع کل", "number")), catalog);
        Clean(c);
        var form = c.Forms[0];

        // «کد ملی متقاضی» is the organisation's «کد ملی» (a value that specific): its key, type, mask — no rule of its old form
        var national = FieldOf(c, "کد ملی متقاضی");
        Assert.Equal(("nationalId", "nationalCode", true, "پروندهٔ مشتری", "nationalId"),
            (national.Key, national.Type, national.Sensitive, national.ReusedFromForm, national.ReusedFromKey));
        var def = SchemaField(form, "nationalId");
        Assert.Equal(("last4", "ده رقم", "کد ملی متقاضی"), (J.Str(def, "mask"), J.Str(def, "help"), J.Str(def, "label")));
        Assert.Null(def["visibleIf"]);
        Assert.Null(def["validation"]);
        // a choice keeps the organisation's values
        Assert.Equal("loanType", FieldOf(c, "نوع وام").Key);
        Assert.Equal(["home", "car"], (SchemaField(form, "loanType")["options"] as JsonArray)!.Select(o => J.Str((JsonObject)o!, "value")));
        // the plan may name the known field it means
        Assert.Equal(("requested", "1000000"), (FieldOf(c, "مبلغ").Key, SchemaField(form, "requested")["validation"]!["min"]!.ToJsonString()));
        // a computed field means nothing outside its form: built anew
        var total = FieldOf(c, "جمع کل");
        Assert.Equal("number", total.Type);
        Assert.Null(total.ReusedFromKey);
        Assert.Equal(new ReuseCounts { NewForms = 1, ReusedFields = 3, NewFields = 1 }, c.Reuse, ReuseComparer.Instance);
    }

    [Fact]
    public async Task KeysAreUniqueInTheCompositionAndNeverReservedOrTheEnginesNames()
    {
        var catalog = Catalog(fields:
        [
            Known("مقدار", "value", "number", new JsonObject { ["type"] = "number", ["key"] = "value", ["label"] = "مقدار" }, "انبار"),
        ]);
        var c = await Compile(Loan(
            Field("توضیحات", "textarea"),
            Field("توضیح", "textarea"),
            Field("outcome"),
            Field("tasks"),
            Field("data"),
            Field("مقدار", "number")), catalog);
        Clean(c);
        var keys = c.Forms[0].Fields.Select(f => f.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.Equal(["description", "description2"], [FieldOf(c, "توضیحات").Key, FieldOf(c, "توضیح").Key]);
        // case variables are one namespace with the engine's own: a field named like them would be overwritten
        Assert.DoesNotContain("outcome", keys);
        Assert.DoesNotContain("tasks", keys);
        Assert.All(keys, k => Assert.DoesNotContain(k, ExprRunner.Reserved));
        Assert.Equal("value", c.Forms[0].Fields.Single(f => f.Label == "مقدار").ReusedFromKey);
    }

    [Fact]
    public async Task AnExistingFormHoldingEveryFieldIsReusedAsIs()
    {
        var existing = CatalogForm("loan-request", "درخواست تسهیلات", "form",
            CatalogField("applicantName", "نام متقاضی", required: true),
            CatalogField("amount", "مبلغ", "currency"),
            CatalogField("note", "یادداشت", "textarea"));
        var plan = Loan(Field("نام متقاضی", required: true), Field("مبلغ", "currency"));
        plan.Forms[0].Existing = "loan-request";
        var c = await Compile(plan, Catalog(forms: [existing]));
        Clean(c);
        var form = Assert.Single(c.Forms);
        Assert.Equal(("existing", "loan-request", existing.Id, 3, "درخواست تسهیلات"), (form.Status, form.Key, form.ExistingFormId, form.ExistingVersion, form.Title));
        Assert.Null(form.Schema);
        // every field of the form, as the form has it (never changed)
        Assert.Equal(["applicantName", "amount", "note"], form.Fields.Select(f => f.Key));
        Assert.All(form.Fields, f => Assert.Equal("درخواست تسهیلات", f.ReusedFromForm));
        var m = Model(c);
        Assert.Equal("loan-request", m.Node("StartEvent_1").Obj("form")!["key"]!.GetValue<string>());
        Assert.Equal(new ReuseCounts { ExistingForms = 1, ReusedFields = 3 }, c.Reuse, ReuseComparer.Instance);
        Assert.Empty(c.Questions);
    }

    [Fact]
    public async Task AnExistingFormMissingFieldsAsksAndFollowsTheAnswer()
    {
        var existing = CatalogForm("loan-request", "درخواست تسهیلات", "form",
            CatalogField("applicantName", "نام متقاضی", required: true),
            CatalogField("amount", "مبلغ", "currency"));
        ComposerPlan PlanOf()
        {
            var p = Plan("درخواست وام",
            [
                Task("s1", "بررسی کارشناس", Person("احمدی"), "سابقهٔ بانکی"),
                new PlanStep { Id = "s2", Name = "تأیید", Kind = StepKinds.Approval, Actor = Manager(), OnlyIf = When("مبلغ", "gt", "۱۰۰ میلیون") },
            ], Field("نام متقاضی", required: true), Field("مبلغ", "currency"), Field("سابقهٔ بانکی", "textarea"));
            p.Forms[0].Existing = "درخواست تسهیلات"; // by its title
            return p;
        }
        var catalog = Catalog(forms: [existing]);

        // no answer yet: the question, and meanwhile everything described (a new copy)
        var open = await Compile(PlanOf(), catalog);
        var q = Assert.Single(open.Questions);
        Assert.Equal(("form:case", "form", "case", true), (q.Id, q.Kind, q.About, q.Required));
        Assert.Contains("«سابقهٔ بانکی»", q.Text);
        Assert.Equal(["reuse:loan-request", "new"], q.Options.Select(o => o.Value));
        Assert.True(open.HasOpenQuestions);
        Assert.Equal("new", open.Forms[0].Status);
        Assert.Contains(open.Forms[0].Fields, f => f.Label == "سابقهٔ بانکی");

        // «reuse»: the form as is; the step loses what it would have entered (said, not an error)
        var reused = await Compile(PlanOf(), catalog, answers: [Answer("form:case", "reuse:loan-request")]);
        Assert.False(reused.HasErrors, Describe(reused));
        Assert.False(reused.HasOpenQuestions);
        Assert.Equal("reuse:loan-request", reused.Questions.Single().Answer);
        Assert.Equal(("existing", "loan-request"), (reused.Forms[0].Status, reused.Forms[0].Key));
        Assert.DoesNotContain(reused.Forms[0].Fields, f => f.Label == "سابقهٔ بانکی");
        Assert.Contains(reused.Issues, i => i.Severity == ComposerIssue.Info && i.Ref == "s1" && i.Message.Contains("سابقهٔ بانکی"));
        // the condition reads the existing field by its key
        Assert.Contains("amount > 100000000", Step(reused, "s2").Expression);

        // «new»: a new form that copies the existing fields (keys kept) and adds the missing one
        var copied = await Compile(PlanOf(), catalog, answers: [Answer("form:case", "new")]);
        Clean(copied);
        var form = copied.Forms[0];
        Assert.Equal("new", form.Status);
        Assert.NotEqual("loan-request", form.Key);
        Assert.Equal(["applicantName", "amount"], form.Fields.Take(2).Select(f => f.Key));
        Assert.All(form.Fields.Take(2), f => Assert.Equal(("درخواست تسهیلات", true), (f.ReusedFromForm, f.ReusedFromKey is not null)));
        Assert.Equal("سابقهٔ بانکی", form.Fields[2].Label);
        // two sections: the copied fields, then the new ones
        Assert.Equal(2, form.Schema!["components"]!.AsArray().Count(x => J.Str((JsonObject)x!, "type") == "section"));

        // an answer that is not an option leaves the question open
        var odd = await Compile(PlanOf(), catalog, answers: [Answer("form:case", "reuse:other-form")]);
        Assert.True(odd.HasOpenQuestions);
    }

    [Fact]
    public async Task ALookupIsMadeOnlyForOneListOtherwiseAChoice()
    {
        var branches = CatalogForm("branches", "شعب", "list", CatalogField("name", "نام شعبه"));
        var formNotList = CatalogForm("provinces-form", "استان‌ها", "form", CatalogField("name", "نام استان"));
        var customersA = CatalogForm("customers-a", "مشتریان", "list", CatalogField("name", "نام"));
        var customersB = CatalogForm("customers-b", "مشتریان", "list", CatalogField("name", "نام"));
        var catalog = Catalog(forms: [branches, formNotList, customersA, customersB]);
        ComposerPlan PlanOf() => Loan(
            new PlanField { Label = "شعبهٔ پرونده", Type = "lookup", Lookup = "شعب" },
            new PlanField { Label = "استان", Type = "lookup", Lookup = "استان‌ها", Options = ["تهران", "اصفهان"] },
            new PlanField { Label = "مشتری", Type = "lookup", Lookup = "مشتریان" });

        var c = await Compile(PlanOf(), catalog);
        Assert.False(c.HasErrors, Describe(c));
        var form = c.Forms[0];
        var branch = SchemaField(form, FieldOf(c, "شعبهٔ پرونده").Key);
        Assert.Equal("lookup", J.Str(branch, "type"));
        Assert.Equal(("branches", "$number", "$title"),
            (J.Str((JsonObject)branch["optionsSource"]!, "formKey"), J.Str((JsonObject)branch["optionsSource"]!, "valueField"), J.Str((JsonObject)branch["optionsSource"]!, "labelField")));
        // a form that is no list is not a list to pick from: a drop-down with the plan's options, and a note
        var province = FieldOf(c, "استان");
        Assert.Equal("select", province.Type);
        Assert.Equal(["تهران", "اصفهان"], province.Options);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Info && i.Message.Contains("استان‌ها"));
        // two lists by that name: the person may pick one (optional); meanwhile a drop-down
        var q = Assert.Single(c.Questions);
        Assert.Equal(("lookup:" + ComposerText.Norm("مشتری"), false), (q.Id, q.Required));
        Assert.Equal(["customers-a", "customers-b", "select"], q.Options.Select(o => o.Value));
        Assert.NotEqual("lookup", FieldOf(c, "مشتری").Type);
        Assert.False(c.HasOpenQuestions);

        var answered = await Compile(PlanOf(), catalog, answers: [Answer(q.Id, "customers-b")]);
        var customer = SchemaField(answered.Forms[0], FieldOf(answered, "مشتری").Key);
        Assert.Equal(("lookup", "customers-b"), (J.Str(customer, "type"), J.Str((JsonObject)customer["optionsSource"]!, "formKey")));
    }

    /// <summary>
    /// «نوع وام» whose kinds the text tells («وام ضروری … وام مسکن …»), where the organisation takes it from a list of its own in another form: a condition cannot look into that list, so the
    /// form asks for one of the kinds. Without them it is the organisation's list.
    /// </summary>
    [Fact]
    public async Task WhatThePlanChoosesBetweenIsNoRowOfAnotherList()
    {
        var types = CatalogForm("loan-types", "انواع وام", "list", CatalogField("name", "نام"));
        JsonObject Row() => new() { ["type"] = "lookup", ["key"] = "loanType", ["label"] = "نوع وام", ["optionsSource"] = new JsonObject { ["formKey"] = "loan-types", ["valueField"] = "$number", ["labelField"] = "$title" } };
        var catalog = Catalog(forms: [types], fields: [Known("نوع وام", "loanType", "lookup", Row(), "پروندهٔ وام")]);
        var decision = new PlanStep { Id = "d", Name = "نوع وام؟", Kind = StepKinds.Decision };
        decision.Branches.Add(new PlanBranch { Name = "ضروری", When = When("نوع وام", "eq", "ضروری"), Steps = [Approval("s1", "تأیید رئیس", Person("احمدی"))] });
        decision.Branches.Add(new PlanBranch { Otherwise = true, Name = "وگرنه", Steps = [Approval("s2", "تأیید مدیر", Person("احمدی"))] });
        var c = await Compile(Plan("وام", [decision], Field("نوع وام", "select", true, null, "ضروری", "مسکن")), catalog);
        Assert.False(c.HasErrors, Describe(c));
        Assert.Equal("select", FieldOf(c, "نوع وام").Type);
        Assert.Equal(["ضروری", "مسکن"], FieldOf(c, "نوع وام").Options);
        // (nothing goes by it)
        var plain = await Compile(Plan("وام", [Approval("s1", "تأیید", Person("احمدی"))], Field("نوع وام", "text", true)), catalog);
        Assert.Equal("lookup", FieldOf(plain, "نوع وام").Type);
    }

    [Fact]
    public async Task AStepFormHoldsTheDataOfItsStepOnly()
    {
        var plan = Plan("طرح در کمیته",
        [
            Task("s1", "بررسی کارشناس", Person("احمدی"), "نظر کارشناس"),
            new PlanStep { Id = "s2", Name = "تصمیم کمیته", Kind = StepKinds.Task, Actor = Role("کارشناس اعتبارات") },
            Task("s3", "اطلاع به متقاضی", Initiator()),
        ], Field("موضوع", required: true), Field("نظر کارشناس", "textarea"));
        plan.Forms.Add(new PlanForm
        {
            Ref = "minutes", Title = "صورت‌جلسهٔ کمیته", Role = FormRoles.Step, Step = "s2",
            Sections = [new PlanSection { Fields = [Field("متن صورت‌جلسه", "textarea", required: true), Field("تاریخ جلسه", "date")] }],
        });
        var c = await Compile(plan);
        Clean(c);
        Assert.Equal(2, c.Forms.Count);
        var minutes = c.Forms.Single(f => f.Ref == "minutes");
        Assert.Equal((FormRoles.Step, "new", c.ProcessKey + "-minutes"), (minutes.Role, minutes.Status, minutes.Key));
        // required by the step's state, not by the form
        Assert.False(J.Bool(SchemaField(minutes, FieldOf(c, "متن صورت‌جلسه").Key), "required"));
        Assert.All(minutes.Fields, f => Assert.Equal("s2", f.Step));

        var m = Model(c);
        var s2 = m.Node("Activity_s2");
        Assert.Equal((minutes.Key, "task"), (s2.Obj("form")!["key"]!.GetValue<string>(), s2.Obj("form")!["mode"]!.GetValue<string>()));
        var states = States(c, m, "Activity_s2");
        Assert.Equal(["متن صورت‌جلسه", "تاریخ جلسه"], states.Keys);
        Assert.Equal(("required", "editable"), (states["متن صورت‌جلسه"], states["تاریخ جلسه"]));
        Assert.Equal(("minutes", "task"), (Step(c, "s2").FormRef, Step(c, "s2").FormMode));
        // the other steps show the case form; the step form's fields are not case fields
        Assert.Equal(c.Forms[0].Key, m.Node("Activity_s3").Obj("form")!["key"]!.GetValue<string>());
        Assert.Null(m.Node("Activity_s3").Obj("form")!["mode"]);
        Assert.DoesNotContain("متن صورت‌جلسه", States(c, m, "Activity_s3").Keys);
    }

    [Fact]
    public async Task FormMistakesAreRepairableErrors()
    {
        var plan = Plan("درخواست",
        [
            new PlanStep { Id = "s1", Name = "بررسی", Kind = StepKinds.Task, Actor = Person("احمدی"), Fills = ["سابقهٔ کاری"] },
            new PlanStep { Id = "n1", Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = Initiator() } },
        ],
            Field("نام", required: true),
            Field("نام"),
            Field(""),
            Field("رنگ", "colour"),
            Field("نتیجهٔ بازدید", "textarea", step: "s9"),
            Field("پیام", "textarea", step: "n1"));
        var c = await Compile(plan);
        var errors = Errors(c);
        Assert.Contains("duplicate_field", errors);
        Assert.Contains("bad_field", errors);
        Assert.Contains("unknown_fill", errors);
        Assert.All(c.Issues.Where(i => i.Severity == ComposerIssue.Error), i => Assert.True(i.Code is not null && ComposerIssue.RepairableCodes.Contains(i.Code), i.Code));
        Assert.Contains(c.Issues, i => i.Code == "unknown_fill" && i.Ref == "s1" && i.Message.Contains("سابقهٔ کاری"));
        // an unknown type becomes short text, said
        Assert.Equal("text", FieldOf(c, "رنگ").Type);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("colour"));
        // a field given to a step that is not in the plan, or that nobody does, is entered at the start
        Assert.Equal("start", FieldOf(c, "نتیجهٔ بازدید").Step);
        Assert.Equal("start", FieldOf(c, "پیام").Step);

        var empty = await Compile(Plan("خالی", [Task("s1", "بررسی", Person("احمدی"))]));
        Assert.Contains("no_fields", Errors(empty));
    }

    private sealed class ReuseComparer : IEqualityComparer<ReuseCounts>
    {
        public static readonly ReuseComparer Instance = new();
        public bool Equals(ReuseCounts? a, ReuseCounts? b) =>
            a is not null && b is not null && (a.ExistingForms, a.NewForms, a.ReusedFields, a.NewFields) == (b.ExistingForms, b.NewForms, b.ReusedFields, b.NewFields);
        public int GetHashCode(ReuseCounts r) => HashCode.Combine(r.ExistingForms, r.NewForms, r.ReusedFields, r.NewFields);
    }
}
