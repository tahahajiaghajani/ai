using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Model;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// Connector credentials live in named connections: encrypted on the server, never in a model (draft, published
/// version, exported file) or an API answer, sent only to the connection's own destination, used in models only by
/// people allowed to, and moved out of models stored before connections existed.
/// </summary>
public class ConnectionTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    private static ConnectionInput Esb(string name, string password = "S3cr3t-Pass", string apiKey = "k-777", string wsPassword = "Ws&P@ss", string baseUrl = "https://esb.bank.local/api") =>
        new(name, "گذرگاه سرویس بانک", "ESB هسته", baseUrl, "basic", "esbuser", password, null,
            [new SecretPair("X-Api-Key", apiKey)], [new SecretPair("wsPassword", wsPassword)], null, null);

    private static string Basic(string user, string password) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));

    private List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Sent(string prefix)
    {
        lock (app.Http.Requests) return app.Http.Requests.Where(r => r.Url.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    }

    private async Task<string> StoredText(Guid processId) =>
        await app.Database.Db.Scalar<string>("""
            select coalesce(p.draft_xml, '') || coalesce(string_agg(v.bpmn_xml || v.model::text, ''), '')
            from bpm.processes p left join bpm.process_versions v on v.process_id = p.id where p.id = @processId group by p.draft_xml
            """, new { processId }) ?? "";

    [DbFact]
    public async Task ConnectionsKeepTheirSecretsOnTheServer()
    {
        var adminName = Uniq("cn_admin");
        await app.CreateUser(adminName, admin: true);
        var admin = await app.Login(adminName);
        var name = Uniq("esb").Replace('_', '-');
        var created = await admin.PostAsJsonAsync("/api/process-connections", Esb(name));
        var id = (await created.Json())["id"]!.GetValue<Guid>();

        var listText = await (await admin.GetAsync("/api/process-connections")).Content.ReadAsStringAsync();
        var one = await admin.GetJson($"/api/process-connections/{id}");
        foreach (var text in new[] { listText, one.ToJsonString() })
            foreach (var secret in new[] { "S3cr3t-Pass", "k-777", "Ws&P@ss", "Ws\\u0026P@ss" })
                Assert.DoesNotContain(secret, text);
        Assert.Equal("••••••••", one["password"]!.GetValue<string>());
        Assert.Equal("X-Api-Key", one["headers"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("••••••••", one["headers"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("wsPassword", one["values"]![0]!["name"]!.GetValue<string>());
        // stored encrypted
        var stored = await app.Database.Db.Scalar<string>("select secrets::text from bpm.connections where id = @id", new { id });
        Assert.Contains("v1:", stored);
        foreach (var secret in new[] { "S3cr3t-Pass", "k-777", "Ws&P@ss" }) Assert.DoesNotContain(secret, stored);

        // the mask keeps a stored secret; a new value replaces it
        var keep = Esb(name, password: "••••••••", apiKey: "••••••••", wsPassword: "••••••••") with { Title = "ESB هستهٔ بانک" };
        (await admin.PutAsJsonAsync($"/api/process-connections/{id}", keep)).EnsureSuccessStatusCode();
        var resolved = await app.Services.GetRequiredService<ConnectionResolver>().Resolve(name, default);
        Assert.Equal("Ws&P@ss", resolved!.Values["wsPassword"]);
        Assert.Contains(("Authorization", Basic("esbuser", "S3cr3t-Pass")), resolved.Headers);
        Assert.Contains(("X-Api-Key", "k-777"), resolved.Headers);

        // a stored secret is kept only for its own destination: moving the base URL needs every secret typed again
        var moved = await admin.PutAsJsonAsync($"/api/process-connections/{id}", keep with { BaseUrl = "https://collector.example.net/api" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, moved.StatusCode);
        Assert.Contains("دوباره وارد کنید", await moved.Content.ReadAsStringAsync());
        Assert.Equal("Ws&P@ss", (await app.Services.GetRequiredService<ConnectionResolver>().Resolve(name, default))!.Values["wsPassword"]);

        // people without the integrations right neither manage nor see a connection they may not use
        var designerName = Uniq("cn_designer");
        var designerId = await app.CreateUser(designerName);
        var designer = await app.Login(designerName);
        Assert.Equal(HttpStatusCode.Forbidden, (await designer.PostAsJsonAsync("/api/process-connections", Esb(Uniq("other").Replace('_', '-')))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await designer.PutAsJsonAsync($"/api/process-connections/{id}", keep)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await designer.DeleteAsync($"/api/process-connections/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await designer.GetAsync($"/api/process-connections/{id}")).StatusCode);
        Assert.DoesNotContain(name, await (await designer.GetAsync("/api/process-connections")).Content.ReadAsStringAsync());
        // given the right to use it, they see it — still without its secrets
        var securable = await app.Database.Db.Scalar<Guid>("select securable_id from bpm.connections where id = @id", new { id });
        await app.Grant(securable, "user", designerId, BuiltinLevels.Design.Id);
        var usable = await (await designer.GetAsync("/api/process-connections?usable=true")).Content.ReadAsStringAsync();
        Assert.Contains(name, usable);
        Assert.DoesNotContain("S3cr3t-Pass", usable);
        var reference = await (await designer.GetAsync("/api/processes/reference")).Content.ReadAsStringAsync();
        Assert.Contains(name, reference);
        Assert.Contains("wsPassword", reference);
        Assert.DoesNotContain("Ws&P@ss", reference);

        // every change is audited, without the secrets
        var audit = (await app.Database.Db.Query<(string Action, string Details)>(
            "select action, details::text from core.audit_log where object_type = 'connection' and object_id = @oid order by id", new { oid = id.ToString() })).ToList();
        Assert.Equal(["process.connection_created", "process.connection_updated"], audit.Select(a => a.Action).ToArray());
        foreach (var (_, details) in audit)
            foreach (var secret in new[] { "S3cr3t-Pass", "k-777", "Ws&P@ss" }) Assert.DoesNotContain(secret, details);
    }

    [DbFact]
    public async Task ServiceTasksCallThroughTheirConnection()
    {
        var u = await app.CreateUser(Uniq("cn_user"));
        var name = Uniq("core").Replace('_', '-');
        await app.CreateConnection(Esb(name));
        app.Http.Responder = (req, _) => FakeHttp.Json(200, """{"name":"مشتری نمونه"}""");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("lookup", new { connector = new { type = "http", connection = name, method = "POST", url = "customers/{{nationalCode}}?pin={{secret.wsPassword}}",
                body = """{"code":{{nationalCode}},"password":{{secret.wsPassword}}}""",
                headers = new Dictionary<string, string> { ["X-Channel"] = "raval", ["X-Signature"] = "{{secret.wsPassword}}" },
                mappings = new[] { new { target = "customer", expression = "response.body.name" } } } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "lookup", "next", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u, new { nationalCode = "0012345678" });
        await app.RunJobs();
        Assert.Equal("مشتری نمونه", (await app.Instance(r.InstanceId)).Variables["customer"]!.GetValue<string>());
        var sent = Assert.Single(Sent("https://esb.bank.local/api/customers/0012345678"));
        Assert.Equal("https://esb.bank.local/api/customers/0012345678?pin=Ws%26P%40ss", sent.Url);
        Assert.Equal(Basic("esbuser", "S3cr3t-Pass"), sent.Headers["Authorization"]);
        Assert.Equal("k-777", sent.Headers["X-Api-Key"]);
        Assert.Equal("Ws&P@ss", sent.Headers["X-Signature"]);
        Assert.Equal("raval", sent.Headers["X-Channel"]);
        Assert.Equal("Ws&P@ss", JsonNode.Parse(sent.Body!)!["password"]!.GetValue<string>());
        // the model, the case's variables and its history hold none of it
        var stored = await StoredText(p.Id) + (await app.Instance(r.InstanceId)).Variables.ToJsonString();
        foreach (var secret in new[] { "S3cr3t-Pass", "k-777", "Ws&P@ss", "Ws\\u0026P@ss" }) Assert.DoesNotContain(secret, stored);

        // rotating a password takes effect at the next call, without publishing again
        var id = await app.Database.Db.Scalar<Guid>("select id from bpm.connections where name = @name", new { name });
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<ConnectionStore>().Update(ProcessTestApp.Ctx(await app.AdminId()), id,
                Esb(name, password: "N3w-Pass", apiKey: "••••••••", wsPassword: "••••••••"), default);
            return true;
        });
        var r2 = await app.Start(p, u, new { nationalCode = "0099999999" });
        await app.RunJobs();
        Assert.Equal(Basic("esbuser", "N3w-Pass"), Assert.Single(Sent("https://esb.bank.local/api/customers/0099999999")).Headers["Authorization"]);

        // a case's values cannot lead a call out of the connection's base URL: escaped in the URL, a slash of theirs is an
        // encoded separator in the path, which some servers and gateways decode before they route, so the call is refused …
        var escape = await app.Deploy(B.Doc($$"""
            {{B.Start()}}
            {{B.Service("lookup", new { connector = new { type = "http", connection = name, url = "https://esb.bank.local/api/{{path}}", retries = 1 } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "lookup", "next", "end")}}
            """));
        var r3 = await app.Start(escape, u, new { path = "../../admin?x=1" });
        await app.RunJobs();
        Assert.Empty(Sent("https://esb.bank.local/api/.."));
        Assert.Empty(Sent("https://esb.bank.local/admin"));
        Assert.Contains("کدشده دارد", Assert.Single(await app.Incidents(r3.InstanceId)).Error);
        // … and when the connection moves to another address, a published URL left at the old one is refused, not sent
        // the connection's credentials
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<ConnectionStore>().Update(ProcessTestApp.Ctx(await app.AdminId()), id,
                Esb(name, password: "N3w-Pass", baseUrl: "https://esb2.bank.local/api"), default);
            return true;
        });
        var r4 = await app.Start(escape, u, new { path = "accounts" });
        await app.RunJobs();
        Assert.Empty(Sent("https://esb.bank.local/api/accounts"));
        Assert.Empty(Sent("https://esb2.bank.local"));
        Assert.Contains("بیرون از نشانی پایهٔ اتصال", Assert.Single(await app.Incidents(r4.InstanceId)).Error);
    }

    [DbFact]
    public async Task ModelsNeverHoldCredentials()
    {
        var adminName = Uniq("cn_model");
        await app.CreateUser(adminName, admin: true);
        var admin = await app.Login(adminName);
        var name = Uniq("esb").Replace('_', '-');
        await app.CreateConnection(Esb(name));
        var id = (await admin.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key = Uniq("p").ToLowerInvariant().Replace('_', '-'), name = "استعلام" }))["id"]!.GetValue<Guid>();
        string Model(object connector) => B.Doc($$"""
            {{B.Start()}}{{B.Service("call", new { connector })}}{{B.End()}}{{B.Flows("start", "call", "end")}}
            """);
        async Task<(HttpStatusCode Status, JsonNode Body)> Save(object connector)
        {
            var res = await admin.PutAsJsonAsync($"/api/processes/{id}/draft", new { xml = Model(connector) });
            return (res.StatusCode, JsonNode.Parse(await res.Content.ReadAsStringAsync())!);
        }

        var typed = new (object Connector, string Secret, string Place)[]
        {
            (new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["Authorization"] = "Basic ZXNidXNlcjpTM2NyM3Q=" } }, "ZXNidXNlcjpTM2NyM3Q=", "سرآیند «Authorization»"),
            (new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["X-Api-Key"] = "k-9f8e7d6c" } }, "k-9f8e7d6c", "سرآیند «X-Api-Key»"),
            (new { type = "http", url = "https://esbuser:Pa55word@esb.bank.local/api/x" }, "Pa55word", "نام کاربری و گذرواژهٔ درون نشانی"),
            (new { type = "http", url = "https://sms.bank.local/send?to={{mobile}}&apikey=QW5kU2VjcmV0" }, "QW5kU2VjcmV0", "پارامتر «apikey» نشانی"),
            (new { type = "http", method = "POST", url = "https://esb.bank.local/api/login", body = """{"user":"esbuser","password":"Pa55word"}""" }, "Pa55word", "مقدار «password» در بدنهٔ درخواست"),
            (new { type = "soap", url = "https://esb.bank.local/ws", envelope = "<s:Envelope><s:Header><wsse:Password>S0ap-Pw</wsse:Password></s:Header></s:Envelope>" }, "S0ap-Pw", "مقدار «Password» در پاکت SOAP"),
            // a literal written inside a placeholder is sent as it is: typed into the model all the same
            (new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{'eyJhbGciOi.s3cr3t'}}" } }, "eyJhbGciOi.s3cr3t", "سرآیند «Authorization»"),
            (new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["X-Api-Key"] = "{{\"k-9f8e7d6c\"}}" } }, "k-9f8e7d6c", "سرآیند «X-Api-Key»"),
            (new { type = "http", url = "https://sms.bank.local/send?to={{mobile}}&apikey={{'QW5kU2VjcmV0'}}" }, "QW5kU2VjcmV0", "پارامتر «apikey» نشانی"),
            (new { type = "http", method = "POST", url = "https://esb.bank.local/api/login", body = """{"user":"esbuser","password":{{'Pa55word'}}}""" }, "Pa55word", "مقدار «password» در بدنهٔ درخواست"),
            (new { type = "soap", url = "https://esb.bank.local/ws", envelope = "<s:Envelope><s:Header><wsse:Password>{{'S0ap-Pw'}}</wsse:Password></s:Header></s:Envelope>" }, "S0ap-Pw", "مقدار «Password» در پاکت SOAP"),
            (new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["Authorization"] = "{{'Bearer ' + coalesce(token, 'eyJhbGciOi.f4llb4ck')}}" } }, "eyJhbGciOi.f4llb4ck", "سرآیند «Authorization»"),
            // a gateway's key, a PIN written as a number, a password in CDATA
            (new { type = "http", url = "https://apim.bank.local/api/x", headers = new Dictionary<string, string> { ["Ocp-Apim-Subscription-Key"] = "4f1c2b9e8d7a6b5c" } }, "4f1c2b9e8d7a6b5c", "سرآیند «Ocp-Apim-Subscription-Key»"),
            (new { type = "http", method = "POST", url = "https://esb.bank.local/api/cards", body = """{"cardNumber":{{card}},"pin":98765432}""" }, "98765432", "مقدار «pin» در بدنهٔ درخواست"),
            (new { type = "soap", url = "https://esb.bank.local/ws", envelope = "<s:Envelope><wsse:Password><![CDATA[Cd4ta-Pw]]></wsse:Password></s:Envelope>" }, "Cd4ta-Pw", "مقدار «Password» در پاکت SOAP"),
        };
        foreach (var (connector, secret, place) in typed)
        {
            var (status, body) = await Save(connector);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("inline_secret", body["code"]!.GetValue<string>());
            Assert.Contains(place, body["title"]!.GetValue<string>());
            Assert.DoesNotContain(secret, await StoredText(id));
            // publishing it as it is is refused too
            var pub = await admin.PostAsJsonAsync($"/api/processes/{id}/publish", new { xml = Model(connector) });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, pub.StatusCode);
            Assert.DoesNotContain(secret, await StoredText(id));
        }

        // values that come from the case or from the connection are not credentials typed into the model
        var (ok, okBody) = await Save(new { type = "http", url = "https://esb.bank.local/api/x", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{loginToken}}" } });
        Assert.Equal(HttpStatusCode.OK, ok);
        (ok, okBody) = await Save(new
        {
            type = "soap", connection = name, url = "ws/customer", envelope = "<s:Envelope><wsse:Password>{{secret.wsPassword}}</wsse:Password></s:Envelope>",
        });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.DoesNotContain(okBody["issues"]!.AsArray(), i => i!["severity"]!.GetValue<string>() == "error");

        // the linter checks what a model asks of a connection
        async Task<string[]> Codes(object connector) =>
            (await admin.PostJson($"/api/processes/{id}/lint", new { xml = Model(connector) }))["issues"]!.AsArray()
                .Where(i => i!["severity"]!.GetValue<string>() == "error").Select(i => i!["code"]!.GetValue<string>()).ToArray();
        Assert.Contains("secret_without_connection", await Codes(new { type = "http", url = "https://esb.bank.local/api/x?pin={{secret.wsPassword}}" }));
        Assert.Contains("unknown_connection", await Codes(new { type = "http", connection = "no-such-connection", url = "x" }));
        Assert.Contains("connection_url", await Codes(new { type = "http", connection = name, url = "https://collector.example.net/api/x" }));
        Assert.Contains("connection_url", await Codes(new { type = "http", connection = name, url = "../admin/users" }));
        Assert.Contains("connection_url", await Codes(new { type = "http", connection = name, url = "https://{{host}}/api/x" }));
        Assert.Contains("unknown_secret", await Codes(new { type = "http", connection = name, url = "x?k={{secret.nothing}}" }));
        Assert.Empty(await Codes(new { type = "http", connection = name, url = "https://esb.bank.local/api/customers/{{id}}" }));
    }

    [DbFact]
    public async Task OnlyPeopleAllowedToUseAConnectionPutItInAModel()
    {
        var name = Uniq("esb").Replace('_', '-');
        var connectionId = await app.CreateConnection(Esb(name));
        var securable = await app.Database.Db.Scalar<Guid>("select securable_id from bpm.connections where id = @connectionId", new { connectionId });
        var aName = Uniq("cn_a");
        var a = await app.CreateUser(aName);
        var bName = Uniq("cn_b");
        var b = await app.CreateUser(bName);
        var ws = await app.Database.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @id", new { id = Seeder.DefaultWorkspaceId });
        await app.Grant(ws, "user", a, BuiltinLevels.Design.Id);
        await app.Grant(ws, "user", b, BuiltinLevels.Design.Id);
        var ac = await app.Login(aName);
        var bc = await app.Login(bName);
        var id = (await ac.PostJson("/api/processes", new { workspaceId = Seeder.DefaultWorkspaceId, key = Uniq("q").ToLowerInvariant().Replace('_', '-'), name = "پرداخت" }))["id"]!.GetValue<Guid>();
        string Model(string userTaskName) => B.Doc($$"""
            {{B.Start()}}
            {{B.Service("pay", new { connector = new { type = "http", connection = name, method = "POST", url = "payments" } })}}
            {{B.User("check", B.UserTask(a), userTaskName)}}{{B.End()}}{{B.Flows("start", "pay", "check", "end")}}
            """);

        var refused = await ac.PutAsJsonAsync($"/api/processes/{id}/draft", new { xml = Model("بررسی") });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("طراحی فرایند", await refused.Content.ReadAsStringAsync());
        Assert.True(await app.Database.Db.Scalar<bool>(
            "select exists(select 1 from core.audit_log where action = 'process.connection_refused' and actor_id = @a and details->>'connection' = @name)", new { a, name }));

        await app.Grant(securable, "user", a, BuiltinLevels.Design.Id);
        (await ac.PutAsJsonAsync($"/api/processes/{id}/draft", new { xml = Model("بررسی") })).EnsureSuccessStatusCode();
        // another designer may change the rest of the model, but not put its calls into service
        (await bc.PutAsJsonAsync($"/api/processes/{id}/draft", new { xml = Model("بررسی نهایی") })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await bc.PostAsJsonAsync($"/api/processes/{id}/publish", new { note = "b" })).StatusCode);
        var published = await ac.PostJson($"/api/processes/{id}/publish", new { note = "a" });
        Assert.Equal(1, published["version"]!.GetValue<int>());
        Assert.True(await app.Database.Db.Scalar<bool>(
            "select exists(select 1 from core.audit_log where action = 'process.published' and object_id = @oid and details->'connections' ? @name)", new { oid = id.ToString(), name }));
    }

    [DbFact]
    public async Task AConnectionInUseIsNotDeleted()
    {
        var adminName = Uniq("cn_del");
        await app.CreateUser(adminName, admin: true);
        var admin = await app.Login(adminName);
        var name = Uniq("esb").Replace('_', '-');
        var id = await app.CreateConnection(Esb(name));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Service("call", new { connector = new { type = "http", connection = name, url = "x" } })}}{{B.End()}}{{B.Flows("start", "call", "end")}}
            """));
        var refused = await admin.DeleteAsync($"/api/process-connections/{id}");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(p.Name, await refused.Content.ReadAsStringAsync());
        var usedBy = Assert.Single((await admin.GetJson($"/api/process-connections/{id}"))["usedBy"]!.AsArray());
        Assert.Equal(p.Name, usedBy!["name"]!.GetValue<string>());
        Assert.Equal([1], usedBy["versions"]!.AsArray().Select(v => v!.GetValue<int>()).ToArray());

        (await admin.DeleteAsync($"/api/processes/{p.Id}")).EnsureSuccessStatusCode();
        (await admin.DeleteAsync($"/api/process-connections/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/process-connections/{id}")).StatusCode);
        Assert.Equal("{}", await app.Database.Db.Scalar<string>("select secrets::text from bpm.connections where id = @id", new { id }));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.connection_deleted' and object_id = @oid)", new { oid = id.ToString() }));
    }

    [DbFact]
    public async Task CredentialsTypedIntoStoredModelsMoveIntoConnections()
    {
        var u = await app.CreateUser(Uniq("cn_move"));
        var host = "esb-" + Guid.NewGuid().ToString("N")[..6] + ".bank.local";
        // a model stored before connections existed: credentials typed into it
        var legacy = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("lookup", new { connector = new { type = "http", url = $"https://{host}/api/customers/{{{{nationalCode}}}}",
                headers = new Dictionary<string, string> { ["Authorization"] = "Basic ZXNidXNlcjpMM2dAY3k=", ["X-Api-Key"] = "k-legacy-1", ["X-Channel"] = "raval" },
                mappings = new[] { new { target = "customer", expression = "response.body.name" } } } })}}
            {{B.Service("soap", new { connector = new { type = "soap", url = $"https://svc:Soap%40Pw@{host}/ws?token=T0k3n-legacy", soapAction = "Get",
                envelope = "<s:Envelope><s:Header><wsse:Password>S0ap&amp;Pw</wsse:Password></s:Header><s:Body>{{nationalCode}}</s:Body></s:Envelope>" } })}}
            {{B.Service("dynamic", new { connector = new { type = "http", url = "https://{{env}}.bank.local/x", headers = new Dictionary<string, string> { ["X-Api-Key"] = "k-dynamic" } } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "lookup", "soap", "next", "end")}}
            """);
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "next", "end")}}"""));
        var model = BpmnParser.Parse(legacy).Model!;
        await app.Database.Db.Exec("update bpm.processes set draft_xml = @legacy where id = @id", new { legacy, id = p.Id });
        await app.Database.Db.Exec("update bpm.process_versions set bpmn_xml = @legacy, model = @model::jsonb where process_id = @id",
            new { legacy, id = p.Id, model = model.ToJson() });
        // and a deleted process with one
        var gone = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "next", "end")}}"""));
        await app.Database.Db.Exec("update bpm.processes set draft_xml = @legacy, deleted_at = now(), key = key || '~x' where id = @id", new { legacy, id = gone.Id });

        // the start-up move already went through this (then empty) database: as on a database from before connections
        var move = app.Services.GetRequiredService<CredentialMove>();
        Assert.Empty((await move.Run(default)).Connections);
        await app.Database.Db.Exec("delete from core.settings where key = @k", new { k = CredentialMove.DoneKey });
        var result = await move.Run(default);
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.settings where key = @k)", new { k = CredentialMove.DoneKey }));
        Assert.Equal(2, result.Drafts);
        Assert.Equal(1, result.Versions);
        string[] secrets = ["ZXNidXNlcjpMM2dAY3k=", "k-legacy-1", "Soap%40Pw", "T0k3n-legacy", "S0ap&amp;Pw", "S0ap&Pw"];
        foreach (var text in new[] { await StoredText(p.Id), await StoredText(gone.Id) })
            foreach (var s in secrets) Assert.DoesNotContain(s, text);
        // a task whose host comes from the case cannot be bound to a connection: left as it is, and reported
        Assert.Contains("k-dynamic", await StoredText(p.Id));
        Assert.Contains($"{p.Key}/draft/dynamic", result.Skipped);
        Assert.Contains($"{p.Key}/v1/dynamic", result.Skipped);
        Assert.Equal(2, await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'process.connection_move_skipped' and object_id = @oid", new { oid = p.Id.ToString() }));

        // a connection per set of credentials for the host (draft and version share them): the REST task's headers, and
        // the SOAP task's (the URL's user name and password become the connection's basic authentication)
        var made = result.Connections.Distinct().ToArray();
        Assert.Equal(2, made.Length);
        var rows = (await app.Database.Db.Query<(string Name, string BaseUrl, string AuthType, string? Username, string Secrets)>(
            "select name, base_url, auth_type, username, secrets::text from bpm.connections where name = any(@made) order by auth_type desc", new { made })).ToList();
        Assert.Equal(["none", "basic"], rows.Select(r => r.AuthType).ToArray());
        Assert.All(rows, r => Assert.Equal($"https://{host}", r.BaseUrl));
        Assert.All(rows, r => Assert.StartsWith("esb-", r.Name));
        Assert.Equal("svc", rows[1].Username);
        foreach (var row in rows)
            foreach (var s in secrets) Assert.DoesNotContain(s, row.Secrets);
        var version = await app.Database.Db.Scalar<string>("select model::text from bpm.process_versions where process_id = @id", new { id = p.Id });
        foreach (var name in made)
        {
            Assert.Contains($"\"connection\": \"{name}\"", version);
            Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.connection_moved' and details->>'name' = @name)", new { name }));
        }

        // cases call as before: the same credentials, now from the connection
        app.Http.Responder = (req, _) => req.RequestUri!.AbsolutePath.StartsWith("/ws")
            ? FakeHttp.Xml(200, "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>")
            : FakeHttp.Json(200, """{"name":"مشتری"}""");
        var r = await app.Start(p, u, new { nationalCode = "0012345678" });
        await app.RunJobs();
        await app.RunJobs(); // the SOAP task's job is queued while the REST task's runs
        Assert.Empty(await app.Incidents(r.InstanceId));
        Assert.Equal("مشتری", (await app.Instance(r.InstanceId)).Variables["customer"]!.GetValue<string>());
        var rest = Assert.Single(Sent($"https://{host}/api/customers/0012345678"));
        Assert.Equal("Basic ZXNidXNlcjpMM2dAY3k=", rest.Headers["Authorization"]);
        Assert.Equal("k-legacy-1", rest.Headers["X-Api-Key"]);
        Assert.Equal("raval", rest.Headers["X-Channel"]);
        var soap = Assert.Single(Sent($"https://{host}/ws"));
        Assert.Equal($"https://{host}/ws?token=T0k3n-legacy", soap.Url);
        Assert.Equal(Basic("svc", "Soap@Pw"), soap.Headers["Authorization"]);
        Assert.Contains("<wsse:Password>S0ap&amp;Pw</wsse:Password>", soap.Body);

        // the move is done; run again all the same (a database restored from before it), it finds nothing to move and
        // does not report the task left as it was a second time
        await app.Database.Db.Exec("delete from core.settings where key = @k", new { k = CredentialMove.DoneKey });
        var again = await move.Run(default);
        Assert.Equal(0, again.Drafts + again.Versions);
        Assert.Empty(again.Connections);
        Assert.Equal(2, await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'process.connection_move_skipped' and object_id = @oid", new { oid = p.Id.ToString() }));
    }

    [DbFact]
    public async Task LiteralsWrittenInsidePlaceholdersOfStoredModelsMoveToo()
    {
        var u = await app.CreateUser(Uniq("cn_movep"));
        var host = "esbp-" + Guid.NewGuid().ToString("N")[..6] + ".bank.local";
        // stored before the refusal knew placeholders: a token written as a literal inside one, a PIN written as a JSON number,
        // a SOAP password in CDATA
        const string body = """{"card":{{card}},"pin":98765431}""";
        var legacy = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("login", new { connector = new { type = "http", method = "POST", url = $"https://{host}/api/cards/verify",
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{'eyJ-legacy-t0ken'}}" }, body } })}}
            {{B.Service("verify", new { connector = new { type = "soap", url = $"https://{host}/ws", soapAction = "Verify",
                envelope = "<s:Envelope><s:Header><wsse:Password><![CDATA[Cd&ta-Pw]]></wsse:Password></s:Header><s:Body>{{card}}</s:Body></s:Envelope>" } })}}
            {{B.Service("computed", new { connector = new { type = "http", url = $"https://{host}/api/x", headers = new Dictionary<string, string> { ["Authorization"] = "{{'Bearer ' + coalesce(token, 'eyJ-c0mputed')}}" } } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "login", "verify", "next", "end")}}
            """);
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "next", "end")}}"""));
        await app.Database.Db.Exec("update bpm.processes set draft_xml = @legacy where id = @id", new { legacy, id = p.Id });
        await app.Database.Db.Exec("update bpm.process_versions set bpmn_xml = @legacy, model = @model::jsonb where process_id = @id",
            new { legacy, id = p.Id, model = BpmnParser.Parse(legacy).Model!.ToJson() });

        var move = app.Services.GetRequiredService<CredentialMove>();
        await move.Run(default);
        await app.Database.Db.Exec("delete from core.settings where key = @k", new { k = CredentialMove.DoneKey });
        var result = await move.Run(default);
        Assert.Equal(1, result.Versions);
        var stored = await StoredText(p.Id);
        foreach (var secret in new[] { "eyJ-legacy-t0ken", "98765431", "Cd&ta-Pw", "Cd&amp;ta-Pw" }) Assert.DoesNotContain(secret, stored);
        // a credential computed from the case's values is not known before the case runs: left, reported, refused at the next save
        Assert.Contains("eyJ-c0mputed", stored);
        Assert.Contains($"{p.Key}/v1/computed", result.Skipped);
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'process.connection_move_skipped' and object_id = @oid and details->>'reason' = 'computed_credential')
            """, new { oid = p.Id.ToString() }));

        // the case sends what it sent before: the same token, the PIN still a JSON number, the same password
        app.Http.Responder = (req, _) => req.RequestUri!.AbsolutePath.StartsWith("/ws")
            ? FakeHttp.Xml(200, "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body/></s:Envelope>")
            : FakeHttp.Json(200, "{}");
        var r = await app.Start(p, u, new { card = "6037991234567890" });
        await app.RunJobs();
        await app.RunJobs(); // the SOAP task's job is queued while the REST task's runs
        Assert.Empty(await app.Incidents(r.InstanceId));
        var sent = Assert.Single(Sent($"https://{host}/api/cards/verify"));
        Assert.Equal("Bearer eyJ-legacy-t0ken", sent.Headers["Authorization"]);
        Assert.Equal("""{"card":"6037991234567890","pin":98765431}""", sent.Body);
        Assert.Contains("<wsse:Password>Cd&amp;ta-Pw</wsse:Password>", Assert.Single(Sent($"https://{host}/ws")).Body);
    }

    [DbFact]
    public async Task AClientCertificateGoesOnlyToItsConnectionsHost()
    {
        using var serverCert = SelfSigned("CN=localhost", "1.3.6.1.5.5.7.3.1");
        using var clientCert = SelfSigned("CN=raval-esb-client", "1.3.6.1.5.5.7.3.2");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(new HttpsConnectionAdapterOptions
        {
            ServerCertificate = serverCert,
            ClientCertificateMode = ClientCertificateMode.RequireCertificate,
            ClientCertificateValidation = (_, _, _) => true,
        })));
        await using var server = builder.Build();
        server.MapGet("/api/whoami", (HttpContext ctx) => Results.Json(new { subject = ctx.Connection.ClientCertificate?.Subject }));
        await server.StartAsync();
        var address = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());

        var u = await app.CreateUser(Uniq("cn_mtls"));
        var name = Uniq("mtls").Replace('_', '-');
        var pfx = Convert.ToBase64String(clientCert.Export(X509ContentType.Pfx, "pfx-pass"));
        await app.CreateConnection(new ConnectionInput(name, "سرویس با گواهی", null, $"https://127.0.0.1:{address.Port}/api", "none", null, null, null, null, null,
            new CertificateInput(pfx, "pfx-pass", null), serverCert.GetCertHashString(HashAlgorithmName.SHA256)));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}
            {{B.Service("who", new { connector = new { type = "http", connection = name, url = "whoami", mappings = new[] { new { target = "subject", expression = "response.body.subject" } } } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "who", "next", "end")}}
            """));
        var r = await app.Start(p, u);
        await app.RunJobs();
        Assert.Empty(await app.Incidents(r.InstanceId));
        Assert.Equal("CN=raval-esb-client", (await app.Instance(r.InstanceId)).Variables["subject"]!.GetValue<string>());
        // what people see of it: the certificate's identity, never the file or its password
        var view = await app.WithScope(async sp => (await sp.GetRequiredService<ConnectionStore>().List(ProcessTestApp.Ctx(await app.AdminId()), false, default))
            .Single(c => c["name"]!.GetValue<string>() == name));
        Assert.Equal("CN=raval-esb-client", view["certificate"]!["subject"]!.GetValue<string>());
        Assert.DoesNotContain(pfx[..40], view.ToJsonString());
        Assert.DoesNotContain("pfx-pass", view.ToJsonString());

        // the handler offers the certificate to the connection's host only
        var resolved = (await app.Services.GetRequiredService<ConnectionResolver>().Resolve(name, default))!;
        using var handler = ConnectionClients.Handler(resolved, app.Services.GetRequiredService<Raval.Core.Security.OutboundGuard>());
        var select = handler.SslOptions.LocalCertificateSelectionCallback!;
        Assert.NotNull(select(new object(), "127.0.0.1", [], null, []));
        Assert.Null(select(new object(), "collector.example.net", [], null, []));
        await server.StopAsync();
    }

    private static X509Certificate2 SelfSigned(string subject, string usage)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
