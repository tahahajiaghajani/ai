using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Expressions;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// expr-context-cases.json: form expressions with the context ($me, $myUnit, $myRoles, $today), its helpers and the Persian
/// names of helpers, and the defaults and rules of forms that read them — the same cases run in the browser
/// (web/src/lib/expr.context.test.ts), so both evaluators agree.
/// </summary>
public class ExprContextTests
{
    private static readonly Lazy<JsonObject> File = new(() => JsonNode.Parse(System.IO.File.ReadAllText(Locate()))!.AsObject());

    private static string Locate([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "expr-context-cases.json");
        if (System.IO.File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Forms", "expr-context-cases.json");
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && System.IO.File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("expr-context-cases.json not found");
    }

    private readonly ExprRunner _runner = new(new ExpressionEngine());
    private readonly FormValidator _v = new(new ExprRunner(new ExpressionEngine()));

    /// <summary>The file's context, or no person on the same day.</summary>
    private static ExprContext Context(bool person)
    {
        var c = File.Value["context"]!.AsObject();
        var today = c["$today"]!.GetValue<string>();
        return person
            ? new ExprContext(c["$me"]!.DeepClone().AsObject(), c["$myUnit"]!.DeepClone().AsObject(),
                c["$myRoles"]!.AsArray().Select(r => r!.GetValue<string>()).ToList(), today)
            : new ExprContext(null, null, [], today);
    }

    private static string Text(JsonNode? v) => v?.ToJsonString() ?? "null";

    [Fact]
    public void Persian_names_are_the_shared_ones()
    {
        var shared = File.Value["aliases"]!.AsObject().Select(x => (x.Key, x.Value!.GetValue<string>())).OrderBy(x => x.Key, StringComparer.Ordinal);
        Assert.Equal(shared, ExprAliases.Names.Select(x => (x.Key, x.Value)).OrderBy(x => x.Key, StringComparer.Ordinal));
        // each names a helper of both evaluators
        foreach (var helper in ExprAliases.Names.Values) Assert.Equal(helper, ExprRunner.HelperName(helper));
        // the context's helpers came after field keys: a field may still bear their name
        foreach (var helper in ExprRunner.ContextHelpers) Assert.DoesNotContain(helper, ExprRunner.Reserved);
    }

    [Fact]
    public void Expressions_give_the_shared_answers()
    {
        var failures = new List<string>();
        foreach (var c in File.Value["cases"]!.AsArray().Select(x => x!.AsObject()))
        {
            var name = c["name"]!.GetValue<string>();
            var scope = c["vars"] is JsonObject vars ? (JsonObject)vars.DeepClone() : new JsonObject();
            Context(c["person"]?.GetValue<bool>() ?? true).AddTo(scope);
            var source = c["expr"]!.GetValue<string>();
            try
            {
                var actual = _runner.Eval(source, ExprRunner.From(scope));
                if (c["error"]?.GetValue<bool>() == true) failures.Add($"{name}: expected an error, got {Text(actual)}");
                else if (Text(actual) != Text(c["expected"])) failures.Add($"{name}: {source} gave {Text(actual)}, expected {Text(c["expected"])}");
            }
            catch (ExpressionException e)
            {
                if (c["error"]?.GetValue<bool>() != true) failures.Add($"{name}: {source} failed: {e.Message}");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public void Forms_give_the_shared_defaults_and_errors()
    {
        foreach (var f in File.Value["forms"]!.AsArray().Select(x => x!.AsObject()))
        {
            var name = f["name"]!.GetValue<string>();
            var schema = ParsedSchema.Parse((JsonObject)f["schema"]!.DeepClone());
            foreach (var (person, key) in new[] { (true, "defaults"), (false, "defaultsWithoutPerson") })
                if (f[key] is JsonObject expected)
                    Assert.True(JsonNode.DeepEquals(expected, _v.Defaults(schema, Context(person))),
                        $"{name} ({key}): {Text(_v.Defaults(schema, Context(person)))}");
            foreach (var (person, key) in new[] { (true, "errors"), (false, "errorsWithoutPerson") })
                if (f[key] is JsonObject expected)
                {
                    var errors = _v.Validate(schema, f["data"]!.AsObject(), null, null, Context(person));
                    Assert.Equal(expected.Select(x => (x.Key, x.Value!.GetValue<string>())).OrderBy(x => x.Key, StringComparer.Ordinal),
                        errors.Select(x => (x.Key, x.Value[0])).OrderBy(x => x.Key, StringComparer.Ordinal));
                }
        }
    }

    [Fact]
    public void The_sandbox_reads_the_context_it_is_given()
    {
        var engine = new ExpressionEngine();
        // no context: no person, and today() is Tehran's today
        Assert.Null(engine.Evaluate("currentUser()", new Dictionary<string, JsonNode?>()));
        Assert.False(engine.EvaluateBool("hasRole('x')", new Dictionary<string, JsonNode?>()));
        Assert.Equal(ExprContext.TodayText(DateTime.UtcNow), engine.Evaluate("today()", new Dictionary<string, JsonNode?>())!.GetValue<string>());
        // scalars reach it as they are, objects and lists as JSON
        var vars = new Dictionary<string, JsonNode?> { ["s"] = "۱۲", ["n"] = 2.5, ["b"] = true, ["z"] = null, ["o"] = JsonNode.Parse("""{"a":[1,2]}""") };
        Assert.Equal("۱۲|2.5|true|null|2", engine.Evaluate("s + '|' + n + '|' + b + '|' + z + '|' + o.a.length", vars)!.GetValue<string>());
    }

    [Fact]
    public void Only_forms_that_read_the_person_load_them()
    {
        static ParsedSchema S(string json) => ParsedSchema.Parse(JsonNode.Parse(json)!.AsObject());
        Assert.False(FormValidator.NeedsPerson(S("""{"components":[{"type":"date","key":"d","label":"d","defaultExpr":"today()","visibleIf":"age(d) > 1"}]}""")));
        Assert.True(FormValidator.NeedsPerson(S("""{"components":[{"type":"text","key":"t","label":"t","requiredIf":"نقش_دارد('x')"}]}""")));
        Assert.True(FormValidator.NeedsPerson(S("""{"components":[{"type":"user","key":"u","label":"u","defaultExpr":"$me"}]}""")));
        Assert.True(FormValidator.NeedsPerson(S("""
            {"components":[{"type":"grid","key":"g","label":"g","components":[{"type":"text","key":"c","label":"c","calc":"currentUnit().name"}]}]}
            """)));
        Assert.True(FormValidator.NeedsPerson(S("""
            {"components":[{"type":"section","key":"s","label":"s","visibleIf":"$myRoles.length > 0","components":[{"type":"text","key":"t","label":"t"}]}]}
            """)));
    }

    [Fact]
    public void Lint_knows_the_context_and_default_expressions()
    {
        List<LintIssue> Lint(string json) => FormLinter.Lint(JsonNode.Parse(json));
        var clean = Lint("""
            {"components":[
              {"type":"user","key":"applicant","label":"متقاضی","defaultExpr":"currentUser()"},
              {"type":"text","key":"note","label":"یادداشت","visibleIf":"$me != null && hasRole('teller') && $today != '' && len($myRoles) > 0 && $myUnit != null"},
              {"type":"date","key":"birth","label":"تولد","defaultExpr":"addDays(امروز(), -1)"}
            ]}
            """);
        Assert.Empty(clean);

        var issues = Lint("""
            {"components":[
              {"type":"text","key":"a","label":"الف","visibleIf":"$myunit != null"},
              {"type":"number","key":"b","label":"ب","visibleIf":"age > 18"},
              {"type":"text","key":"c","label":"ج","defaultExpr":"currentUser("},
              {"type":"text","key":"d","label":"د","defaultExpr":"فلان()"},
              {"type":"calc","key":"e","label":"ه","calc":"1","defaultExpr":"2"},
              {"type":"number","key":"age","label":"سن"},
              {"type":"grid","key":"g","label":"جدول","components":[{"type":"text","key":"x","label":"x","defaultExpr":"today()"}]}
            ]}
            """);
        string Message(string key, string severity) => Assert.Single(issues, i => i.Key == key && i.Severity == severity).Message;
        Assert.Contains("متغیرها: $me، $myUnit، $myRoles، $today", Message("a", "warning"));
        Assert.DoesNotContain(issues, i => i.Key == "b"); // the form has a field «age»
        Assert.StartsWith("مقدار پیش‌فرض «c»: خطای نگارشی", Message("c", "error"));
        Assert.Contains("تابع «فلان» شناخته نیست", Message("d", "error"));
        Assert.Contains("نادیده گرفته می‌شود", Message("e", "warning"));
        Assert.Contains("هم‌نام تابع age()", Message("age", "warning"));
        Assert.Contains("ستون جدول", Message("x", "warning"));

        var noField = Lint("""{"components":[{"type":"number","key":"n","label":"ن","visibleIf":"age > 18"}]}""");
        Assert.Contains("تابع age() با پرانتز صدا زده می‌شود", Assert.Single(noField).Message);
    }
}

/// <summary>The context through the API: defaults decided by the server for the person who creates the record, conditions and
/// rules read the person, and GET /api/forms/context gives the browser the same values.</summary>
public class ExprContextApiTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Schema = """
        {"components":[
          {"type":"user","key":"applicant","label":"متقاضی","defaultExpr":"currentUser()","readOnlyIf":"true"},
          {"type":"orgUnit","key":"branch","label":"شعبه","defaultExpr":"واحد_من()"},
          {"type":"date","key":"requestDate","label":"تاریخ درخواست","defaultExpr":"امروز()","readOnlyIf":"true"},
          {"type":"hidden","key":"position","label":"سمت","defaultExpr":"$me.title"},
          {"type":"text","key":"subject","label":"موضوع","required":true},
          {"type":"text","key":"approval","label":"نظر رئیس شعبه","requiredIf":"hasRole('ctx_manager')"},
          {"type":"text","key":"stamp","label":"مهر","defaultExpr":"jalali(today()) + ' ' + currentUser().name"}
        ]}
        """;

    [DbFact]
    public async Task Defaults_and_rules_are_decided_for_the_person_by_the_server()
    {
        await app.CreateUser("ctx_admin", admin: true);
        var admin = await app.Login("ctx_admin");
        var unit = Guid.CreateVersion7();
        var role = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.org_units (id, name, code, path) values (@unit, 'شعبهٔ ونک', 'V12', array[@unit])", new { unit });
        await app.Database.Db.Exec("insert into iam.roles (id, code, name) values (@role, 'ctx_manager', 'رئیس شعبه')", new { role });
        var manager = await app.CreateUser("ctx_manager", orgUnitId: unit, displayName: "زهرا کریمی");
        var clerk = await app.CreateUser("ctx_clerk", displayName: "رضا نوری");
        await app.Database.Db.Exec("update iam.users set title = 'رئیس شعبه' where id = @manager", new { manager });
        await app.Database.Db.Exec("insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (gen_random_uuid(), @manager, @role, @unit)", new { manager, role, unit });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();

        var ws = await FormsKit.Workspace(admin, "ctx-forms");
        var formId = await FormsKit.Form(admin, ws, "ctxreq", Schema);
        var sid = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sid, manager, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, sid, clerk, BuiltinLevels.ContributeLevel.Id);
        var today = ExprContext.TodayText(DateTime.UtcNow);

        // the browser's copy of the context
        var m = await app.Login("ctx_manager");
        var ctx = await m.GetJson("/api/forms/context");
        Assert.Equal(manager.ToString(), ctx["$me"]!["id"]!.GetValue<string>());
        Assert.Equal("زهرا کریمی", ctx["$me"]!["name"]!.GetValue<string>());
        Assert.Equal("رئیس شعبه", ctx["$me"]!["title"]!.GetValue<string>());
        Assert.Equal("V12", ctx["$myUnit"]!["code"]!.GetValue<string>());
        Assert.Equal("ctx_manager", Assert.Single(ctx["$myRoles"]!.AsArray())!.GetValue<string>());
        Assert.Equal(today, ctx["$today"]!.GetValue<string>());

        // the role makes «approval» required, for the server as for the browser
        var refused = await m.PostAsJsonAsync($"/api/forms/{formId}/records", new { data = new { subject = "وام" } });
        Assert.Equal(422, (int)refused.StatusCode);
        Assert.Equal("«نظر رئیس شعبه» لازم است.", (await FormsKit.ErrorBody(refused))["errors"]!["approval"]![0]!.GetValue<string>());
        var check = await m.PostJson($"/api/forms/{formId}/validate", new { data = new { subject = "وام" } });
        Assert.False(check["valid"]!.GetValue<bool>());

        // read-only defaults are the server's: a forged applicant or date is replaced, hidden ones are never taken from the browser
        var created = await FormsKit.Create(m, formId, new
        {
            subject = "وام",
            approval = "موافقم",
            applicant = new { type = "user", id = clerk, name = "رضا نوری" },
            requestDate = "2020-01-01",
            position = "مدیرعامل",
        });
        var data = (await m.GetJson($"/api/forms/{formId}/records/{created["id"]!.GetValue<string>()}"))["record"]!["data"]!;
        Assert.Equal(manager.ToString(), data["applicant"]!["id"]!.GetValue<string>());
        Assert.Equal("زهرا کریمی", data["applicant"]!["name"]!.GetValue<string>());
        Assert.Equal(unit.ToString(), data["branch"]!["id"]!.GetValue<string>());
        Assert.Equal(today, data["requestDate"]!.GetValue<string>());
        Assert.Equal("رئیس شعبه", data["position"]!.GetValue<string>());
        Assert.EndsWith(" زهرا کریمی", data["stamp"]!.GetValue<string>());

        // another person: their own defaults; no role, so no approval asked; no unit, so no branch
        var c = await app.Login("ctx_clerk");
        var other = await FormsKit.Create(c, formId, new { subject = "کارت" });
        var otherData = (await c.GetJson($"/api/forms/{formId}/records/{other["id"]!.GetValue<string>()}"))["record"]!["data"]!;
        Assert.Equal(clerk.ToString(), otherData["applicant"]!["id"]!.GetValue<string>());
        Assert.Null(otherData["branch"]);
        Assert.Null(otherData["position"]);

        // a draft is created with its defaults once; submitting it later keeps them (they are not evaluated again)
        var draft = await FormsKit.Create(c, formId, new { subject = "پیش‌نویس" }, status: "draft");
        var did = draft["id"]!.GetValue<string>();
        await app.Database.Db.Exec("update forms.records set data = jsonb_set(data, '{requestDate}', '\"2026-01-01\"') where id = @id", new { id = Guid.Parse(did) });
        var submitted = await c.PutJson($"/api/forms/{formId}/records/{did}", new { data = new { subject = "پیش‌نویس" }, status = "submitted", version = 1 });
        Assert.Equal(2, submitted["version"]!.GetValue<int>());
        var kept = (await c.GetJson($"/api/forms/{formId}/records/{did}"))["record"]!["data"]!;
        Assert.Equal("2026-01-01", kept["requestDate"]!.GetValue<string>());
    }

    /// <summary>«کارهای من» offers «به من بسپار» on the field the record patch lets the person fill, with the rules reading the
    /// person as the patch reads them: a field read-only for those without a role is not offered to them.</summary>
    [DbFact]
    public async Task Assign_to_me_reads_the_person_as_the_patch_does()
    {
        await app.CreateUser("ctxw_admin", admin: true);
        var admin = await app.Login("ctxw_admin");
        var role = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.roles (id, code, name) values (@role, 'ctxw_reviewer', 'بررسی‌کننده')", new { role });
        var reviewer = await app.CreateUser("ctxw_rev", displayName: "بررسی‌کنندهٔ اعتبار");
        var plain = await app.CreateUser("ctxw_plain", displayName: "کارشناس");
        await app.Database.Db.Exec("insert into iam.user_roles (id, user_id, role_id) values (gen_random_uuid(), @reviewer, @role)", new { reviewer, role });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        var ws = await FormsKit.Workspace(admin, "ctx-work");
        var formId = await FormsKit.Form(admin, ws, "ctxwork", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":true,"readOnlyIf":"!hasRole('ctxw_reviewer')"},
              {"type":"users","key":"team","label":"گروه کار","responsible":true}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(admin, formId);
        foreach (var u in new[] { reviewer, plain }) await FormsKit.Grant(admin, sid, u, BuiltinLevels.ContributeLevel.Id);
        var rid = (await FormsKit.Create(admin, formId, new { customer = "شرکت نمونه" }))["id"]!.GetValue<string>();
        await admin.PostJson($"/api/forms/{formId}/records/{rid}/comments", new { body = "@ctxw_rev و @ctxw_plain ببینید." });

        static JsonNode Item(JsonNode list, string id) => list["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == id)!;
        var r = await app.Login("ctxw_rev");
        var p = await app.Login("ctxw_plain");
        Assert.Equal("reviewer", Item(await r.GetJson("/api/me/work?tab=all"), rid)["assign"]!["field"]!.GetValue<string>());
        var offered = Item(await p.GetJson("/api/me/work?tab=all"), rid);
        Assert.Equal("team", offered["assign"]!["field"]!.GetValue<string>());
        var done = await p.PostJson("/api/me/work/assign", new { formId, recordId = rid, expectedVersion = offered["version"]!.GetValue<int>() });
        Assert.Equal("team", done["field"]!.GetValue<string>());
        Assert.Equal(plain.ToString(), Assert.Single(done["record"]!["data"]!["team"]!.AsArray())!["id"]!.GetValue<string>());
    }
}
