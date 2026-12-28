using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Resources;
using Raval.Tests.Composer.Pipeline;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Composer.Knowledge;

/// <summary>
/// The form agent and the process agent by themselves (docs/spec/COMPOSER.md §9) on the sample bank, over the API: each knows the
/// organisation's fields, lists, forms, processes and people as the person asking may see them, makes none of them twice, asks a model
/// only for what the rules cannot read, and works without one.
/// </summary>
public class AgentDraftTests(BankTestApp app) : IClassFixture<BankTestApp>
{
    private BankIds B => app.Bank;

    private static List<string> Texts(JsonNode? list) => [.. (list as JsonArray ?? []).Select(x => x!.GetValue<string>())];

    private static JsonObject Field(JsonNode form, string label) =>
        form["schema"]!["components"]!.AsArray().SelectMany(c => c!["type"]!.GetValue<string>() == "section" ? c["components"]!.AsArray().ToList() : new List<JsonNode?> { c }).Select(c => c!.AsObject()).Single(c => c["label"]!.GetValue<string>() == label);

    private static string S(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";

    private Task<JsonNode> Form(HttpClient c, string description) => c.PostJson("/api/forms/ai/generate", new { workspaceId = B.Workspace, description });

    private static Task<JsonNode> Process(HttpClient c, string description, Guid? workspaceId = null) => c.PostJson("/api/processes/ai/generate", new { description, workspaceId });

    // ================================================================== the form agent

    [DbFact]
    public async Task A_form_that_lists_its_fields_needs_no_model_and_takes_the_organisations_own()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        var form = await Form(d.Client, "فرم درخواست وام مسکن شامل نام متقاضی، کد ملی، مبلغ وام، شماره حساب، شماره همراه، نوع وام از فهرست انواع وام و توضیحات.");
        Assert.Empty(app.Ai.Calls);
        Assert.Equal(("rules", "فرم درخواست وام مسکن"), (form["source"]!.GetValue<string>(), form["title"]!.GetValue<string>()));
        // the organisation's fields, with their keys, types and marks
        Assert.Equal(["کد ملی", "مبلغ وام", "شماره حساب", "شماره همراه", "توضیحات"], Texts(form["reused"]));
        var code = Field(form, "کد ملی");
        Assert.Equal(("nationalCode", "nationalCode", true), (S(code, "key"), S(code, "type"), code["sensitive"]!.GetValue<bool>()));
        Assert.Equal(("accountNumber", "text"), (S(Field(form, "شماره حساب"), "key"), S(Field(form, "شماره حساب"), "type")));
        // its list, not a drop-down of made-up choices
        var kind = Field(form, "نوع وام");
        Assert.Equal(("lookup", "loan-types"), (S(kind, "type"), kind["optionsSource"]!["formKey"]!.GetValue<string>()));
        // a new field is made from its name
        Assert.Equal("text", S(Field(form, "نام متقاضی"), "type"));
        // and the form it has that is like this one is named
        var like = form["similar"]!.AsArray().Select(x => x!.AsObject()).ToList();
        Assert.Equal(["loan-file"], like.Select(x => S(x, "key")));
        Assert.Equal((B.Forms["loan-file"].ToString(), 4), (S(like[0], "id"), like[0]["shared"]!.GetValue<int>()));
    }

    [DbFact]
    public async Task Whoever_may_not_see_the_banks_forms_gets_nothing_of_them()
    {
        app.Reset();
        var d = await app.Designer();
        var form = await d.Client.PostJson("/api/forms/ai/generate", new { workspaceId = d.Workspace, description = "فرم درخواست وام مسکن شامل کد ملی، مبلغ وام، شماره حساب، شماره همراه و نوع وام از فهرست انواع وام" });
        Assert.Empty(Texts(form["reused"]));
        Assert.Empty(form["similar"]!.AsArray());
        Assert.NotEqual("lookup", S(Field(form, "نوع وام"), "type"));
        // a code is as private as it is anywhere
        Assert.True(Field(form, "کد ملی")["sensitive"]!.GetValue<bool>());
        // nobody's workspace is theirs to make forms in
        var (status, _) = await d.Client.Call(HttpMethod.Post, "/api/forms/ai/generate", new { workspaceId = B.Workspace, description = "فرم درخواست وام شامل کد ملی و مبلغ" });
        Assert.Equal(403, status);
    }

    [DbFact]
    public async Task A_model_is_asked_for_what_the_description_leaves_open_and_nothing_said_is_lost()
    {
        app.Reset();
        app.Ai.Responder = (_, _) => """
            {"title":"معرفی مشتری","sections":[{"title":"مشتری","fields":[
              {"label":"نام و نام خانوادگی مشتری","key":"customerName","type":"text","required":true},
              {"label":"شماره همراه","type":"text"},
              {"label":"شغل مشتری","key":"job","type":"text"}]}]}
            """;
        var d = await app.Designer(B.Workspace);
        var form = await Form(d.Client, "فرم معرفی مشتری: شماره همراه، کد ملی و سطح مشتری (عادی، ویژه). وقتی مشتری ویژه بود معرف هم پرسیده شود.");
        Assert.Equal("ai", form["source"]!.GetValue<string>());
        var call = Assert.Single(app.Ai.Calls);
        Assert.Equal("forms.generate", call.Caller.Feature);
        // the model reads the names of what is there, never what a private field may hold
        var prompt = string.Join('\n', call.Request.Messages.Select(m => m.Content));
        Assert.Contains("فیلد: کد ملی (nationalCode، حساس)", prompt);
        // what the person listed is all there, with their choices; the model's own field is told
        Assert.Equal(["عادی", "ویژه"], Field(form, "سطح مشتری")["options"]!.AsArray().Select(o => S(o!.AsObject(), "label")));
        Assert.Equal("nationalCode", S(Field(form, "کد ملی"), "key"));
        Assert.Equal(("mobile", "mobile"), (S(Field(form, "شماره همراه"), "key"), S(Field(form, "شماره همراه"), "type")));
        Assert.Equal("job", S(Field(form, "شغل مشتری"), "key"));
        Assert.Contains(Texts(form["warnings"]), w => w.Contains("پیشنهاد هوش مصنوعی") && w.Contains("«شغل مشتری»") && !w.Contains("«کد ملی»"));

        // without a model what it lists is made, and what is left is told
        app.Ai.Available = false;
        try
        {
            var plain = await Form(d.Client, "فرم معرفی مشتری: شماره همراه، کد ملی و سطح مشتری (عادی، ویژه). وقتی مشتری ویژه بود معرف هم پرسیده شود.");
            Assert.Equal("rules", plain["source"]!.GetValue<string>());
            Assert.Contains(Texts(plain["warnings"]), w => w.Contains("در فرم نیامده") && w.Contains("معرف"));
            Assert.Equal("nationalCode", S(Field(plain, "کد ملی"), "key"));
            var bare = await Form(d.Client, "فرم درخواست خودرو سازمانی برای مأموریت‌ها");
            Assert.Equal("textarea", S(Field(bare, "شرح درخواست"), "type"));
            Assert.Contains(Texts(bare["warnings"]), w => w.Contains("نمی‌گوید چه اطلاعاتی"));
        }
        finally { app.Ai.Available = true; }
    }

    /// <summary>A big form listed in parentheses with more said after them is still a form: the rules gave up on it after a second and the
    /// agent answered 500.</summary>
    [DbFact]
    public async Task A_long_list_in_parentheses_with_more_after_it_is_a_form_not_an_error()
    {
        app.Reset();
        app.Ai.Available = false;
        try
        {
            var d = await app.Designer(B.Workspace);
            string[] fields =
            [
                "نام", "نام خانوادگی", "نام پدر", "کد ملی", "شماره شناسنامه", "تاریخ تولد", "محل تولد", "جنسیت", "وضعیت تأهل", "شغل", "تحصیلات", "شماره همراه",
                "تلفن ثابت", "نشانی", "کد پستی", "ایمیل", "نوع حساب", "مبلغ افتتاح", "شعبه", "معرف", "نام وکیل", "امضا", "تصویر کارت ملی", "توضیحات",
            ];
            var (status, form) = await d.Client.Call(HttpMethod.Post, "/api/forms/ai/generate",
                new { workspaceId = B.Workspace, description = $"فرم افتتاح حساب ({string.Join("، ", fields)}) که مشتری در شعبه پر می‌کند." });
            Assert.True(status == 200, $"{status}: {form?.ToJsonString()}");
            Assert.Equal("rules", form!["source"]!.GetValue<string>());
            Assert.NotEmpty(form["schema"]!["components"]!.AsArray());
        }
        finally { app.Ai.Available = true; }
    }

    // ================================================================== the process agent

    [DbFact]
    public async Task A_draft_gives_each_step_to_whom_the_description_names_and_uses_the_banks_form()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        var draft = await Process(d.Client, "کارمند درخواست مرخصی را ثبت می‌کند. مدیر مستقیم او تأیید می‌کند. سپس خانم سارا کریمی مدارک را بررسی می‌کند. در پایان گروه کارپردازان ظرف ۲ روز کاری مرخصی را ثبت می‌کند.", B.Workspace);
        Assert.False(draft["ai"]!.GetValue<bool>());
        Assert.Empty(app.Ai.Calls);
        Assert.DoesNotContain(draft["issues"]!.AsArray(), i => i!["severity"]!.GetValue<string>() == "error");
        var xml = draft["xml"]!.GetValue<string>();
        Assert.Contains("initiatorManager", xml);
        Assert.Contains(B.People["سارا کریمی"].ToString(), xml);
        Assert.Contains(B.Groups["کارپردازان"].ToString(), xml);
        Assert.Contains("P2D", xml);
        // the bank's leave request form is the case's; nothing refers to a form that does not exist
        Assert.Contains("leave-request", xml);
        Assert.DoesNotContain("-case", xml);
        Assert.Contains(Texts(draft["notes"]), n => n.Contains("فرم‌های موجود سازمان به کار رفتند") && n.Contains("درخواست مرخصی"));
    }

    [DbFact]
    public async Task What_no_form_holds_yet_is_told_with_the_processes_like_it()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        var draft = await Process(d.Client, "کارمند درخواست وام قرض‌الحسنه را با مبلغ درخواستی و علت درخواست ثبت می‌کند. رئیس شعبه تأیید می‌کند. اگر مبلغ درخواستی بیش از ۵۰۰ میلیون ریال باشد آقای محمدی هم تأیید می‌کند.", B.Workspace);
        Assert.Equal([("مبلغ درخواستی", "currency"), ("علت درخواست", "textarea")], draft["variables"]!.AsArray().Select(v => (S(v!.AsObject(), "label"), S(v.AsObject(), "type"))));
        var xml = draft["xml"]!.GetValue<string>();
        Assert.Contains("500000000", xml);
        Assert.DoesNotContain("\"form\"", xml.Replace("&quot;", "\""));
        var notes = Texts(draft["notes"]);
        Assert.Contains(notes, n => n.Contains("هنوز در فرمی نیست") && n.Contains("«مبلغ درخواستی»"));
        // two people are called so: the step is left open and said
        Assert.Contains(notes, n => n.Contains("محمدی") && n.Contains("کدام شخص"));
        Assert.Contains(notes, n => n.Contains("فرایندی مانند این هست") && n.Contains("درخواست وام قرض‌الحسنه"));
        Assert.Contains(draft["similar"]!.AsArray(), p => S(p!.AsObject(), "key") == "qarz-loan");
    }

    [DbFact]
    public async Task A_model_reads_what_the_rules_do_not_and_no_name_of_the_directory_reaches_it()
    {
        app.Reset();
        app.Ai.Responder = (_, _) => """
            {"name":"بازدید شعب","steps":[
              {"id":"s1","name":"بررسی گزارش","kind":"task","actor":{"text":"رئیس شعبه","kind":"role","name":"رئیس شعبه"}},
              {"id":"s2","name":"تأیید مدیر مالی","kind":"approval","actor":{"text":"مدیر مالی","kind":"role","name":"مدیر مالی"},"due":"P9D"}]}
            """;
        var d = await app.Designer(B.Workspace);
        const string text = "گزارش بازدید شعب که رسید، رئیس شعبه پای کار می‌آید و بعدش اگر حال و روزش خوب بود می‌رود زیر دست مدیر مالی که آخر خط است.";
        var draft = await Process(d.Client, text, B.Workspace);
        var call = Assert.Single(app.Ai.Calls);
        Assert.Equal("process.generate", call.Caller.Feature);
        var prompt = string.Join('\n', call.Request.Messages.Select(m => m.Content));
        Assert.Contains("سمت: رئیس شعبه", prompt);
        foreach (var person in B.People.Keys) Assert.DoesNotContain(person, prompt);
        // whichever plan fits the words better, nothing the person did not say is in the draft
        Assert.DoesNotContain("P9D", draft["xml"]!.GetValue<string>());
        Assert.Contains("userTask", draft["xml"]!.GetValue<string>());
    }

    /// <summary>A description too long for one question to the model is drafted by the rules, saying so, and is known to be before the
    /// directory is searched for the names it mentions (what the question would have held).</summary>
    [DbFact]
    public async Task A_description_too_long_for_a_question_is_drafted_by_the_rules_without_a_model()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        const string sentence = "گزارش بازدید شعب که رسید، رئیس شعبه پای کار می‌آید و بعدش اگر حال و روزش خوب بود می‌رود زیر دست مدیر مالی که آخر خط است. ";
        var draft = await Process(d.Client, string.Concat(Enumerable.Repeat(sentence, 7000 / sentence.Length)), B.Workspace);
        Assert.Empty(app.Ai.Calls);
        Assert.Contains(Texts(draft["notes"]), n => n == Raval.Modules.Composer.Drafts.ProcessDrafts.TooLong);
        Assert.Contains("userTask", draft["xml"]!.GetValue<string>());
    }

    /// <summary>A description of more steps than a plan holds is drafted to as many as a model's plan may have, and says that the rest is
    /// not in it: every step costs the compiler lookups in the directory, and a sentence said over and over made hundreds of them.</summary>
    [DbFact]
    public async Task A_description_of_more_steps_than_a_plan_holds_is_drafted_to_that_many_and_says_so()
    {
        app.Reset();
        app.Ai.Available = false;
        try
        {
            var d = await app.Designer(B.Workspace);
            var text = "کارمند درخواست را با شرح درخواست ثبت می‌کند. " + string.Concat(Enumerable.Repeat("رئیس شعبه تأیید می‌کند. ", 60));
            var draft = await Process(d.Client, text, B.Workspace);
            var tasks = draft["xml"]!.GetValue<string>().Split("<bpmn:userTask").Length - 1;
            Assert.InRange(tasks, 30, Raval.Modules.Composer.Pipeline.PlanParser.MaxSteps);
            Assert.Contains(Texts(draft["notes"]), n => n.Contains("فقط ۴۰ مرحلهٔ نخست ساخته شد", StringComparison.Ordinal));
        }
        finally { app.Ai.Available = true; }
    }

    [DbFact]
    public async Task Without_the_directory_and_with_a_token_no_person_is_found()
    {
        app.Reset();
        const string text = "کارمند درخواست را با شرح درخواست ثبت می‌کند. سپس خانم سارا کریمی مدارک را بررسی می‌کند.";
        var d = await app.Designer(B.Workspace);
        Assert.Contains(B.People["سارا کریمی"].ToString(), (await Process(d.Client, text, B.Workspace))["xml"]!.GetValue<string>());
        var token = await (await app.TokenClient(d.User)).Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace });
        Assert.Equal(200, token.Status);
        Assert.DoesNotContain(B.People["سارا کریمی"].ToString(), token.Body!.ToJsonString());
        var blind = await app.Designer(B.Workspace);
        await app.DenyDirectory(blind.User);
        Assert.DoesNotContain(B.People["سارا کریمی"].ToString(), (await Process(blind.Client, text, B.Workspace)).ToJsonString());
    }

    /// <summary>
    /// What a token is answered for a name of the directory is what it is answered for a name nobody has, as for a person without the
    /// directory: a person named in full, a group, part of a group's name and a unit. Otherwise a service account would list the bank's
    /// staff, groups and units one guess at a time, which its scope does not reach.
    /// </summary>
    [DbFact]
    public async Task A_token_tells_a_name_of_the_directory_from_a_made_up_one_no_better_than_a_person_without_it()
    {
        app.Reset();
        app.Ai.Available = false;
        try
        {
            var d = await app.Designer(B.Workspace);
            var token = await app.TokenClient(d.User);
            var blind = await app.Designer(B.Workspace);
            await app.DenyDirectory(blind.User);
            static string Text(string name) => $"کارمند درخواست را با شرح درخواست ثبت می‌کند. سپس {name} مدارک را بررسی می‌کند.";
            // the notes with the name taken out of them, and how many steps people do
            async Task<string> Shape(HttpClient c, string name)
            {
                var (status, body) = await c.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = Text(name), workspaceId = B.Workspace });
                Assert.True(status == 200, $"{status}: {body?.ToJsonString()}");
                var tasks = body!["xml"]!.GetValue<string>().Split("<bpmn:userTask").Length - 1;
                return $"{tasks} | {string.Join(" | ", Texts(body["notes"]).Select(n => n.Replace(name, "…")))}";
            }
            foreach (var (real, made) in new[] { ("سارا کریمی", "سارا کریمیان"), ("کارپردازان", "کارگزاران"), ("میز خدمت", "میز خبر"), ("کارکنان شعبه تجریش", "کارکنان شعبه تهرانپارس") })
            {
                // (whoever may browse the directory is answered otherwise for the name that is in it)
                Assert.NotEqual(await Shape(d.Client, made), await Shape(d.Client, real));
                Assert.Equal(await Shape(blind.Client, made), await Shape(blind.Client, real));
                Assert.Equal(await Shape(token, made), await Shape(token, real));
            }
        }
        finally { app.Ai.Available = true; }

        // nor does the model's prompt tell a token the directory's groups and units, or who holds a role
        app.Reset();
        app.Ai.Responder = (_, _) => """{"name":"بازدید شعب","steps":[{"id":"s1","name":"بررسی گزارش","kind":"task","actor":{"text":"رئیس شعبه","kind":"role","name":"رئیس شعبه"}}]}""";
        const string loose = "گزارش بازدید شعبه ونک که رسید، رئیس شعبه پای کار می‌آید و بعدش اگر حال و روزش خوب بود کمیته اعتبار نگاهی می‌اندازد و می‌رود زیر دست مدیر مالی که آخر خط است.";
        var designer = await app.Designer(B.Workspace);
        await Process(designer.Client, loose, B.Workspace);
        var seen = string.Join('\n', Assert.Single(app.Ai.Calls).Request.Messages.Select(m => m.Content));
        Assert.Contains("گروه: کمیته اعتباری", seen);
        Assert.Contains("واحد: شعبه ونک", seen);
        app.Reset();
        app.Ai.Responder = (_, _) => """{"name":"بازدید شعب","steps":[{"id":"s1","name":"بررسی گزارش","kind":"task","actor":{"text":"رئیس شعبه","kind":"role","name":"رئیس شعبه"}}]}""";
        var (status, _) = await (await app.TokenClient(designer.User)).Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = loose, workspaceId = B.Workspace });
        Assert.Equal(200, status);
        var told = string.Join('\n', Assert.Single(app.Ai.Calls).Request.Messages.Select(m => m.Content));
        Assert.Contains("سمت: رئیس شعبه", told);
        Assert.DoesNotContain(told.Split('\n'), line => line.StartsWith("گروه:", StringComparison.Ordinal) || line.StartsWith("واحد:", StringComparison.Ordinal));
        foreach (var directory in new[] { "در چند واحد", "در یک واحد", "کسی ندارد" })
            Assert.DoesNotContain(directory, told);
    }

    [DbFact]
    public async Task A_description_too_short_or_too_long_is_refused_not_cut()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        foreach (var text in new[] { "تأیید", string.Concat(Enumerable.Repeat("رئیس شعبه درخواست را تأیید می‌کند. ", 300)) })
        {
            var (status, body) = await d.Client.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace });
            Assert.Equal(422, status);
            Assert.NotNull(body!["errors"]!["description"]);
        }
    }

    /// <summary>
    /// A draft is for whoever may design the process it is for — the one being designed, or one made in the workspace — as a form's is for
    /// whoever may design forms there: nobody else has the bank's catalog and directory read for them, nor the server's processors kept
    /// busy, and each draft is audited (its length and whether a model answered, never the words).
    /// </summary>
    [DbFact]
    public async Task Only_whoever_may_design_the_process_has_it_drafted_and_each_draft_is_audited()
    {
        app.Reset();
        const string text = "کارمند درخواست را با شرح درخواست ثبت می‌کند. سپس رئیس شعبه آن را تأیید می‌کند.";
        var other = await app.Designer();
        foreach (var (body, refused) in new (object, int)[]
        {
            (new { description = text, workspaceId = B.Workspace }, 403),
            (new { description = text, processId = B.Process }, 404),
            (new { description = text, workspaceId = other.Workspace, processId = B.Process }, 404),
            (new { description = text }, 422),
        })
            Assert.Equal(refused, (await other.Client.Call(HttpMethod.Post, "/api/processes/ai/generate", body)).Status);
        Assert.Equal(403, (await (await app.TokenClient(other.User)).Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace })).Status);
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'process.ai_generate' and actor_id = @u", new { u = other.User }));

        var d = await app.Designer(B.Workspace);
        Assert.Equal(200, (await d.Client.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace })).Status);
        Assert.Equal(200, (await d.Client.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, processId = B.Process })).Status);
        Assert.Equal(200, (await (await app.TokenClient(d.User)).Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace })).Status);
        var audited = await app.Db.Query<(string ObjectType, string ObjectId, string Details)>(
            "select object_type, object_id, details::text from core.audit_log where action = 'process.ai_generate' and actor_id = @u order by id", new { u = d.User });
        Assert.Equal([("workspace", B.Workspace.ToString()), ("process", B.Process.ToString()), ("workspace", B.Workspace.ToString())], audited.Select(a => (a.ObjectType, a.ObjectId)));
        Assert.All(audited, a => Assert.Contains($"\"length\": {text.Length}", a.Details));
        Assert.DoesNotContain(audited, a => a.Details.Contains("رئیس شعبه"));
    }

    /// <summary>The process being designed is not «a process like this one» in its own draft: it was named as one to look at before making
    /// another.</summary>
    [DbFact]
    public async Task The_process_being_designed_is_not_one_like_itself()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        const string text = "کارمند درخواست وام قرض‌الحسنه را با مبلغ درخواستی و علت درخواست ثبت می‌کند. رئیس شعبه تأیید می‌کند.";
        var made = await d.Client.PostJson("/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace });
        Assert.Contains(made["similar"]!.AsArray(), p => S(p!.AsObject(), "key") == "qarz-loan");
        Assert.Contains(Texts(made["notes"]), n => n.Contains("فرایندی مانند این هست") && n.Contains("درخواست وام قرض‌الحسنه"));
        var own = await d.Client.PostJson("/api/processes/ai/generate", new { description = text, workspaceId = B.Workspace, processId = B.Process });
        Assert.DoesNotContain(own["similar"]!.AsArray(), p => S(p!.AsObject(), "key") == "qarz-loan");
        Assert.DoesNotContain(Texts(own["notes"]), n => n.Contains("فرایندی مانند این هست"));
    }

    /// <summary>
    /// A draft waiting for a model keeps no place in the server's line of drafts, and one person has two drafts in hand at most (their
    /// sessions and tokens together): as many people as the line works on at once, each waiting for the model, hold up neither a form the
    /// rules read whole nor a third person, and one person's third draft is refused at once. Nobody signed out takes a place to wait in.
    /// </summary>
    [DbFact]
    public async Task A_draft_waiting_for_a_model_keeps_no_place_in_the_line_and_one_person_has_two_in_hand_at_most()
    {
        app.Reset();
        app.Rules = false;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Ai.Delay = (caller, ct) => caller.Feature == "process.generate" ? answer.Task.WaitAsync(ct) : Task.CompletedTask;
        var limit = TimeSpan.FromSeconds(60);
        int Asked() => app.Ai.Calls.Count(c => c.Caller.Feature == "process.generate");
        async Task Until(int asked)
        {
            for (var i = 0; i < 1200 && Asked() < asked; i++) await Task.Delay(50);
            Assert.Equal(asked, Asked());
        }
        Task<(int Status, JsonNode? Body)> Draft(HttpClient c) =>
            c.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = Answers.Description, workspaceId = B.Workspace });
        var waiting = new List<Task<(int Status, JsonNode? Body)>>();
        var one = await app.Designer(B.Workspace);
        try
        {
            var places = app.Services.GetRequiredService<HardwareProfile>().HeavyRequests;
            for (var i = 0; i < places; i++) waiting.Add(Draft((await app.Designer(B.Workspace)).Client));
            await Until(places);
            // a form the rules read whole is made all the same, without a model
            var maker = await app.Designer(B.Workspace);
            var form = await Form(maker.Client, "فرم درخواست وام مسکن شامل نام متقاضی، کد ملی، مبلغ وام، شماره حساب و شماره همراه.").WaitAsync(limit);
            Assert.Equal("rules", form["source"]!.GetValue<string>());
            // nobody signed out waits in the line
            var anonymous = app.App.GetTestClient();
            anonymous.DefaultRequestHeaders.Add("X-Raval-Request", "1");
            Assert.Equal(401, (await Draft(anonymous).WaitAsync(limit)).Status);

            // one person: their second draft waits for the model as well, a third is refused at once, from a token of theirs too
            for (var i = 0; i < DraftLine.PerPerson; i++) waiting.Add(Draft(one.Client));
            await Until(places + DraftLine.PerPerson);
            foreach (var c in new[] { one.Client, await app.TokenClient(one.User) })
            {
                var (status, body) = await Draft(c).WaitAsync(limit);
                Assert.Equal((429, "busy"), (status, body.Code()));
                Assert.Equal(DraftLine.Yours, body!["title"]!.GetValue<string>());
            }
            Assert.Equal(429, (await one.Client.Call(HttpMethod.Post, "/api/forms/ai/generate", new { workspaceId = B.Workspace, description = "فرم مرخصی شامل تاریخ شروع و تعداد روز" }).WaitAsync(limit)).Status);
        }
        finally
        {
            answer.TrySetResult();
            app.Rules = true;
        }
        foreach (var (status, body) in await Task.WhenAll(waiting).WaitAsync(limit))
            Assert.True(status == 200, $"{status}: {body?.ToJsonString()}");
        // and once they are made, the person's hands are free
        Assert.Equal(200, (await Draft(one.Client)).Status);
    }
}
