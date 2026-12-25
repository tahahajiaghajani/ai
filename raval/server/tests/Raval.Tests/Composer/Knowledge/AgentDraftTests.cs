using System.Text.Json.Nodes;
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

    [DbFact]
    public async Task Without_the_directory_and_with_a_token_no_person_is_found()
    {
        app.Reset();
        const string text = "کارمند درخواست را با شرح درخواست ثبت می‌کند. سپس خانم سارا کریمی مدارک را بررسی می‌کند.";
        var d = await app.Designer(B.Workspace);
        Assert.Contains(B.People["سارا کریمی"].ToString(), (await Process(d.Client, text))["xml"]!.GetValue<string>());
        var token = await (await app.TokenClient(d.User)).Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text });
        Assert.Equal(200, token.Status);
        Assert.DoesNotContain(B.People["سارا کریمی"].ToString(), token.Body!.ToJsonString());
        var blind = await app.Designer(B.Workspace);
        await app.DenyDirectory(blind.User);
        Assert.DoesNotContain(B.People["سارا کریمی"].ToString(), (await Process(blind.Client, text)).ToJsonString());
    }

    [DbFact]
    public async Task A_description_too_short_or_too_long_is_refused_not_cut()
    {
        app.Reset();
        var d = await app.Designer(B.Workspace);
        foreach (var text in new[] { "تأیید", string.Concat(Enumerable.Repeat("رئیس شعبه درخواست را تأیید می‌کند. ", 300)) })
            Assert.Equal(422, (await d.Client.Call(HttpMethod.Post, "/api/processes/ai/generate", new { description = text })).Status);
    }
}
