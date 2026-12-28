using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>
/// Prepares a fresh Raval database through its API: the first administrator, org units, groups and people, a
/// workspace open to everyone, a published loan-request form, an approval process (start form + one task for a
/// group), probe processes (a 1-second timer; an AI task), a document library with Persian regulations, a saved
/// report, an automation rule, the mock model server as an OpenAI-compatible provider, and data to work on.
/// </summary>
public static class Seed
{
    public const string FormKey = "loanreq";
    public static readonly Guid ContributeLevel = new("00000000-0000-0000-0001-000000000005");
    public static readonly Guid ApproveLevel = new("00000000-0000-0000-0001-000000000004");
    private static readonly Guid RootOrgUnit = new("00000000-0000-0000-0003-000000000001");

    public static async Task<int> Run(Options o)
    {
        var m = new Metrics();
        var ct = CancellationToken.None;
        var users = o.Int("users", 120);
        var approvers = o.Int("approvers", 40);
        var records = o.Int("records", 1500);
        var cases = o.Int("cases", 200);
        var rng = new Random(o.Seed);
        using var admin = new RavalClient(o.BaseUrl, o.AdminUser, null, m);

        Log("first administrator");
        var first = await admin.Post("seed", "/api/setup/first-admin", new { token = "", username = o.AdminUser, displayName = o.AdminUser, password = o.AdminPassword, orgName = "Test Bank" }, ct);
        Log($"  → {first.Status} {first.Text}");
        Must(await admin.Login(o.AdminUser, o.AdminPassword, ct), "admin sign-in");
        var state = new SeedState { FormKey = FormKey };

        // ---------------------------------------------------------------------------------- settings for a peak-hour test
        Log("queue settings: off-peak window moved away from now (the test is a working-hours peak)");
        var queue = Must(await admin.Get("seed", "/api/admin/settings/queue", ct), "queue settings").Json!.AsObject();
        queue["offPeakStart"] = "03:00";
        queue["offPeakEnd"] = "03:01";
        Must(await admin.Put("seed", "/api/admin/settings/queue", queue, ct), "queue settings save");

        // ---------------------------------------------------------------------------------- org units, groups, people
        Log("org units");
        var unitNames = new[] { ("شعبهٔ تهران مرکزی", "BR-THR", "branch"), ("شعبهٔ ونک", "BR-VNK", "branch"), ("ادارهٔ اعتبارات", "DP-CRD", "department"), ("ادارهٔ عملیات", "DP-OPS", "department") };
        var units = new List<Guid>();
        foreach (var (name, code, kind) in unitNames)
        {
            var r = await admin.Post("seed", "/api/admin/org/units", new { parentId = RootOrgUnit, name, code, kind }, ct);
            units.Add(Json.Guid(Must(r, "org unit " + name).Json?["id"]) ?? throw new InvalidOperationException("org unit id"));
        }

        Log("groups");
        var approversGroup = Json.Guid(Must(await admin.Post("seed", "/api/admin/groups", new { name = "کارشناسان اعتبار", description = "بررسی درخواست‌های تسهیلات", kind = "local" }, ct), "group").Json?["id"])!.Value;
        var staffGroup = Json.Guid(Must(await admin.Post("seed", "/api/admin/groups", new { name = "کارکنان شعب", description = "همهٔ کارکنان آزمون بار", kind = "local" }, ct), "group").Json?["id"])!.Value;
        var managersGroup = Json.Guid(Must(await admin.Post("seed", "/api/admin/groups", new { name = "مدیران", description = "مدیران شعب و ادارات", kind = "local" }, ct), "group").Json?["id"])!.Value;
        state.ApproversGroupId = approversGroup;

        Log($"{users} people (password for all: {o.UserPassword})");
        var sem = new SemaphoreSlim(6);
        var created = new SeedUser[users];
        await Task.WhenAll(Enumerable.Range(0, users).Select(async i =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var username = $"{o.UserPrefix}{i + 1:D3}";
                var r = new Random(o.Seed + i);
                var res = await admin.Post("seed", "/api/admin/users", new
                {
                    username, displayName = Persian.Name(r), password = o.UserPassword, mustChangePassword = false,
                    orgUnitId = units[i % units.Count], title = i < approvers ? "کارشناس اعتبار" : "کارمند شعبه", employeeNo = (10000 + i).ToString(),
                    mobile = Persian.Mobile(r), email = $"{username}@bank.test",
                }, ct);
                var id = Json.Guid(Must(res, "user " + username).Json?["id"])!.Value;
                created[i] = new SeedUser { Id = id, Username = username, Approver = i < approvers };
            }
            finally { sem.Release(); }
        }));
        state.Users = [.. created];
        Must(await admin.Post("seed", $"/api/admin/groups/{approversGroup}/members", new { userIds = created.Where(u => u.Approver).Select(u => u.Id).ToList() }, ct), "approver members");
        Must(await admin.Post("seed", $"/api/admin/groups/{staffGroup}/members", new { userIds = created.Select(u => u.Id).ToList() }, ct), "staff members");
        Must(await admin.Post("seed", $"/api/admin/groups/{managersGroup}/members", new { userIds = created.Where((_, i) => i % 10 == 0).Select(u => u.Id).ToList() }, ct), "managers");

        // ---------------------------------------------------------------------------------- workspace and permissions
        Log("workspace");
        var ws = Json.Guid(Must(await admin.Post("seed", "/api/workspaces", new { key = "load", name = "آزمون بار", description = "فضای کاری آزمون بار" }, ct), "workspace").Json?["id"])!.Value;
        state.WorkspaceId = ws;
        var wsDetail = Must(await admin.Get("seed", $"/api/workspaces/{ws}", ct), "workspace detail").Json!;
        var wsSecurable = Json.Guid(wsDetail["securableId"] ?? wsDetail["workspace"]?["securableId"]) ?? throw new InvalidOperationException("workspace securable: " + wsDetail.ToJsonString());
        Must(await admin.Post("seed", $"/api/securables/{wsSecurable}/permissions", new { principalType = "everyone", principalId = (Guid?)null, permissionLevelId = ContributeLevel, reason = "آزمون بار" }, ct), "grant everyone");
        Must(await admin.Post("seed", $"/api/securables/{wsSecurable}/permissions", new { principalType = "group", principalId = approversGroup, permissionLevelId = ApproveLevel, reason = "آزمون بار" }, ct), "grant approvers");

        // ---------------------------------------------------------------------------------- form
        Log("form (14 fields) and publish");
        var formId = Json.Guid(Must(await admin.Post("seed", "/api/forms", new { workspaceId = ws, key = FormKey, title = "درخواست تسهیلات", kind = "list" }, ct), "form").Json?["id"])!.Value;
        var fd = Must(await admin.Get("seed", $"/api/forms/{formId}", ct), "form detail").Json!;
        Must(await admin.Put("seed", $"/api/forms/{formId}", new { schema = JsonNode.Parse(FormSchema), rev = fd["draftRev"]!.GetValue<int>() }, ct), "form schema");
        Must(await admin.Post("seed", $"/api/forms/{formId}/publish", new { note = "نسخهٔ آزمون بار" }, ct), "form publish");
        state.FormId = formId;

        // ---------------------------------------------------------------------------------- processes
        Log("processes: approval (start form + group task), timer probe, AI task");
        var reviewConfig = JsonSerializer.Serialize(new
        {
            assignment = new { rule = "candidates", principals = new[] { new { type = "group", id = approversGroup } } },
            form = new { key = FormKey },
            fieldStates = new[] { "fullName", "nationalCode", "mobile", "branch", "loanType", "amount", "term", "rate", "requestDate", "purpose", "hasGuarantor" }
                .ToDictionary(k => k, _ => "readonly").Append(KeyValuePair.Create("reviewNote", "required")).ToDictionary(),
            approval = true,
            due = new { duration = "P2D" },
        });
        var startConfig = JsonSerializer.Serialize(new { form = new { key = FormKey } });
        state.ProcessId = await Process(admin, ws, "loanapproval", "تأیید درخواست تسهیلات", Doc($$"""
            {{Start("start", startConfig)}}
            {{UserTask("review", "بررسی کارشناس اعتبار", reviewConfig)}}
            {{End()}}{{Flows("start", "review", "end")}}
            """), ct);
        state.TimerProcessId = await Process(admin, ws, "timerprobe", "پروب موتور (زمان‌سنج یک‌ثانیه‌ای)", Doc($$"""
            {{Start()}}
            <bpmn:intermediateCatchEvent id="wait"><bpmn:timerEventDefinition><bpmn:timeDuration>PT1S</bpmn:timeDuration></bpmn:timerEventDefinition></bpmn:intermediateCatchEvent>
            {{End()}}{{Flows("start", "wait", "end")}}
            """), ct);
        var aiConfig = JsonSerializer.Serialize(new { connector = new { type = "ai", prompt = "این درخواست تسهیلات را در دو جمله خلاصه کن و ریسک آن را بگو.", resultVariable = "summary", retries = 1 } });
        state.AiProcessId = await Process(admin, ws, "aireview", "بررسی هوشمند (کار هوش مصنوعی در فرایند)", Doc($$"""
            {{Start()}}
            {{Service("ask", "خلاصهٔ هوشمند", aiConfig)}}
            {{End()}}{{Flows("start", "ask", "end")}}
            """), ct);

        // ---------------------------------------------------------------------------------- AI provider (the mock)
        Log($"AI provider: mock at {o.MockUrl}/v1 (chat + embed, {o.Int("provider-concurrency", 2)} concurrent)");
        var prov = await admin.Post("seed", "/api/ai/admin/providers", new
        {
            name = "مدل آزمایشی (mock)", baseUrl = o.MockUrl + "/v1", apiKey = "mock-key", models = new { chat = "mock-chat", embed = "mock-embed" },
            enabled = true, priority = 10, maxConcurrency = o.Int("provider-concurrency", 2),
            options = new { external = false, useProxy = false, contextTokens = 8192, jsonSchema = "auto" },
        }, ct);
        state.ProviderId = Json.Guid(Must(prov, "provider").Json?["id"])!.Value;

        // ---------------------------------------------------------------------------------- library and documents
        Log("document library and Persian documents");
        state.LibraryId = Json.Guid(Must(await admin.Post("seed", "/api/libraries", new { workspaceId = ws, key = "regs", name = "مقررات و دستورالعمل‌ها", description = "اسناد آزمون بار" }, ct), "library").Json?["id"])!.Value;
        // summaries of new documents: background AI work on the chat model (the library setting is off by default)
        var libDetail = Must(await admin.Get("seed", $"/api/libraries/{state.LibraryId}", ct), "library detail").Json!;
        var libSettings = (libDetail["library"]?["settings"] ?? libDetail["settings"])?.DeepClone().AsObject() ?? new JsonObject();
        libSettings["autoSummary"] = true;
        Must(await admin.Put("seed", $"/api/libraries/{state.LibraryId}", new { name = "مقررات و دستورالعمل‌ها", description = "اسناد آزمون بار", settings = libSettings }, ct), "library settings");
        // wait until the provider's embedding size is known, so the first documents are embedded
        for (var i = 0; i < 20; i++)
        {
            var st = await admin.Get("seed", "/api/rag/status", ct);
            if (st.Json?["embed"]?.GetValue<bool>() == true) break;
            await Task.Delay(1000, ct);
        }
        foreach (var (title, topic) in Persian.Documents)
        {
            var text = Persian.Document(rng, title, topic, 12);
            Must(await admin.Upload("seed", $"/api/documents/upload?libraryId={state.LibraryId}&publish=true", title.Replace(' ', '_') + ".md", Encoding.UTF8.GetBytes(text), ct), "document " + title);
        }

        // ---------------------------------------------------------------------------------- saved report, automation rule
        Log("saved report and automation rule");
        state.ReportId = Json.Guid(Must(await admin.Post("seed", "/api/reports", new
        {
            workspaceId = ws, title = "تسهیلات به تفکیک شعبه و نوع",
            spec = new { dataset = "form:" + FormKey, dimensions = new object[] { new { field = "branch" }, new { field = "loanType" } }, measures = new object[] { new { agg = "count" }, new { agg = "sum", field = "amount" } } },
        }, ct), "report").Json?["id"])!.Value;
        var rule = await admin.Post("seed", "/api/automation/rules", new
        {
            workspaceId = ws, formId, name = "یادداشت ثبت درخواست", enabled = true,
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "درخواست {{$number}} ثبت شد و در صف بررسی است." } },
        }, ct);
        state.RuleId = Json.Guid(rule.Json?["id"]);
        // the default (1000 runs of a rule per hour) silently skips a busy form's rule for the rest of the hour; the load
        // test measures dispatch lag, so the limit is raised here (--rule-hour-limit 0 keeps the default)
        if (o.Int("rule-hour-limit", 100_000) is > 0 and var hourLimit)
        {
            var auto = Must(await admin.Get("seed", "/api/admin/settings/automation", ct), "automation settings").Json!.AsObject();
            auto["maxRunsPerRulePerHour"] = hourLimit;
            Must(await admin.Put("seed", "/api/admin/settings/automation", auto, ct), "automation settings save");
        }
        Log($"  rule → {rule.Status}");
        state.Save(o.StateFile);

        // ---------------------------------------------------------------------------------- data
        Log($"{records} records and {cases} cases");
        var errors = 0;
        await Task.WhenAll(Enumerable.Range(0, records).Select(async i =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var r = new Random(o.Seed * 3 + i);
                var res = await admin.Post("seed.record", $"/api/forms/{formId}/records", new { data = Persian.LoanData(r) }, ct);
                if (!res.Ok) Interlocked.Increment(ref errors);
            }
            finally { sem.Release(); }
        }));
        // cases are started by the people themselves (so they appear in their follow-up folders)
        var starters = created.Where(u => !u.Approver).Take(20).ToList();
        var clients = new List<RavalClient>();
        for (var i = 0; i < starters.Count; i++)
        {
            var c = new RavalClient(o.BaseUrl, starters[i].Username, RavalClient.LoopbackFor(200 + i), m);
            Must(await c.Login(starters[i].Username, o.UserPassword, ct), "sign-in " + starters[i].Username);
            clients.Add(c);
        }
        await Task.WhenAll(Enumerable.Range(0, cases).Select(async i =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var r = new Random(o.Seed * 5 + i);
                var res = await clients[i % clients.Count].Post("seed.case", $"/api/processes/{state.ProcessId}/start", new { data = Persian.LoanData(r) }, ct);
                if (!res.Ok) { Interlocked.Increment(ref errors); if (errors < 5) Log($"  case start {res.Status} {res.Text}"); }
            }
            finally { sem.Release(); }
        }));
        foreach (var c in clients) c.Dispose();
        Log($"data errors: {errors}");
        Console.WriteLine(m.Table(1));
        state.Save(o.StateFile);
        Log($"state written to {o.StateFile}");
        return 0;
    }

    private static async Task<Guid> Process(RavalClient admin, Guid ws, string key, string name, string xml, CancellationToken ct)
    {
        var id = Json.Guid(Must(await admin.Post("seed", "/api/processes", new { workspaceId = ws, key, name }, ct), "process " + key).Json?["id"])!.Value;
        Must(await admin.Post("seed", $"/api/processes/{id}/publish", new { xml, note = "آزمون بار" }, ct), "publish " + key);
        return id;
    }

    public static ApiResult Must(ApiResult r, string what)
    {
        if (!r.Ok) throw new InvalidOperationException($"{what}: HTTP {r.Label} {r.Text}");
        return r;
    }

    private static void Log(string s) => Console.WriteLine($"[seed {DateTime.UtcNow:HH:mm:ss}] {s}");

    // ------------------------------------------------------------------------------------------------ BPMN

    private static string Doc(string body) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
            xmlns:raval="http://raval.ir/bpmn" id="Defs" targetNamespace="http://raval.ir/loadtest">
          <bpmn:process id="Proc" isExecutable="true">
            {body}
          </bpmn:process>
        </bpmn:definitions>
        """;

    private static string Ext(string? json) => json is null ? "" : $"<bpmn:extensionElements><raval:config>{SecurityElement.Escape(JsonNode.Parse(json)!.ToJsonString())}</raval:config></bpmn:extensionElements>";
    private static string Start(string id = "start", string? config = null) => $"""<bpmn:startEvent id="{id}">{Ext(config)}</bpmn:startEvent>""";
    private static string End(string id = "end") => $"""<bpmn:endEvent id="{id}"/>""";
    private static string UserTask(string id, string name, string config) => $"""<bpmn:userTask id="{id}" name="{SecurityElement.Escape(name)}">{Ext(config)}</bpmn:userTask>""";
    private static string Service(string id, string name, string config) => $"""<bpmn:serviceTask id="{id}" name="{SecurityElement.Escape(name)}">{Ext(config)}</bpmn:serviceTask>""";
    private static string Flows(params string[] chain) =>
        string.Join("\n", chain.Zip(chain.Skip(1)).Select(p => $"""<bpmn:sequenceFlow id="f_{p.First}_{p.Second}" sourceRef="{p.First}" targetRef="{p.Second}"/>"""));

    // ------------------------------------------------------------------------------------------------ form

    private static string Options((string Value, string Label)[] items) =>
        string.Join(",", items.Select(i => $$"""{"value":"{{i.Value}}","label":"{{i.Label}}"}"""));

    public static readonly string FormSchema = $$$"""
        {"components":[
          {"type":"section","key":"applicant","label":"متقاضی","components":[
            {"type":"text","key":"fullName","label":"نام و نام خانوادگی","required":true,"indexed":true},
            {"type":"nationalCode","key":"nationalCode","label":"کد ملی","required":true},
            {"type":"mobile","key":"mobile","label":"تلفن همراه"}]},
          {"type":"select","key":"branch","label":"شعبه","required":true,"indexed":true,"options":[{{{Options(Persian.Branches)}}}]},
          {"type":"select","key":"loanType","label":"نوع تسهیلات","required":true,"indexed":true,"options":[{{{Options(Persian.LoanTypes)}}}]},
          {"type":"currency","key":"amount","label":"مبلغ","required":true,"indexed":true,"validation":{"min":1000000}},
          {"type":"number","key":"term","label":"مدت بازپرداخت (ماه)","validation":{"min":1,"max":120}},
          {"type":"percent","key":"rate","label":"نرخ سود"},
          {"type":"date","key":"requestDate","label":"تاریخ درخواست","indexed":true},
          {"type":"textarea","key":"purpose","label":"شرح و هدف"},
          {"type":"checkbox","key":"hasGuarantor","label":"ضامن دارد"},
          {"type":"textarea","key":"reviewNote","label":"نظر کارشناس"},
          {"type":"select","key":"decision","label":"نتیجهٔ بررسی","options":[{"value":"ok","label":"تأیید"},{"value":"no","label":"رد"}]},
          {"type":"autonumber","key":"trackNo","label":"شمارهٔ پیگیری"}
        ]}
        """;
}
