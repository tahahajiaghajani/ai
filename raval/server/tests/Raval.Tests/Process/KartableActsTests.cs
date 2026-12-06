using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>The kartable as banks work it: initials and signatures over the case data read, bulk actions with a result per
/// task, the recall of a forward, the return to any earlier step, the printable case file.</summary>
public class KartableActsTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];
    private static UserContext Ctx(Guid id) => ProcessTestApp.Ctx(id);
    private Task<T> Q<T>(Func<ProcessQueries, Task<T>> f) => app.WithScope(sp => f(sp.GetRequiredService<ProcessQueries>()));
    private static JsonNode J(object o) => KartableTests.J(o);
    private Task<JsonNode> Detail(Guid user, Guid taskId) => Q(async q => J(await q.TaskDetail(Ctx(user), taskId, default)));

    private async Task<Guid> Blob(Guid owner, string name)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("""
            insert into core.blobs (id, sha256, size, content_type, file_name, storage_path, created_by) values (@id, @sha, 10, 'text/plain', @name, 'x', @owner)
            """, new { id, sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(id.ToByteArray())), name, owner });
        return id;
    }

    private static async Task<(int Status, JsonNode? Body)> Post(HttpClient c, string url, object body)
    {
        var r = await c.PostAsJsonAsync(url, body);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    [DbFact]
    public async Task InitialsAndSignaturesBindThePersonTheStepAndTheSealOfWhatTheyRead()
    {
        var clerkName = Uniq("ps_clerk");
        var clerk = await app.CreateUser(clerkName);
        var other = await app.CreateUser(Uniq("ps_other"));
        var init = await app.CreateUser(Uniq("ps_init"));
        var formKey = Uniq("psform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", false, false), ("nationalCode", "کد ملی", "text", false, true));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{B.User("check", B.UserTask(clerk, new { form = new { key = formKey } }), "بررسی مدارک")}}
            {{B.End()}}{{B.Flows("start", "check", "end")}}
            """));
        var r = await app.Start(p, init, new { amount = 5_000_000, nationalCode = "0012345679" });
        var t = await app.OneTask(r.InstanceId, "check");

        var page = await Detail(clerk, t.Id);
        var seal = page["seal"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{64}$", seal);
        Assert.True(page["actions"]!["paraf"]!.GetValue<bool>());
        Assert.True(page["actions"]!["sign"]!.GetValue<bool>());
        Assert.Equal("password", page["signWith"]!.GetValue<string>());
        // the seal is of the data as this person reads it: masked here, so it cannot be used to guess the hidden value
        Assert.Equal("••••5679", page["form"]!["data"]!["nationalCode"]!.GetValue<string>());
        // an own unsent draft is not part of what is sealed
        await app.Engine(e => e.SaveDraft(Ctx(clerk), t.Id, new JsonObject { ["amount"] = 1 }, default));
        Assert.Equal(seal, (await Detail(clerk, t.Id))["seal"]!.GetValue<string>());
        // someone who does not hold the step gets no seal and may not initial it
        Assert.Null((await Detail(init, t.Id))["seal"]);
        var refused = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Paraf(Ctx(other), t.Id, new SealInput(null, null), false, default)));
        Assert.Equal(403, refused.Status);

        var paraf = await app.Engine(e => e.Paraf(Ctx(clerk), t.Id, new SealInput(seal, "مدارک کامل است"), false, default));
        Assert.Equal(seal, paraf.Seal);
        var row = await app.Database.Db.One<(Guid Actor, string? Note, string Data)>(
            "select actor_id, note, data::text from bpm.task_actions where task_id = @id and action = 'paraf'", new { id = t.Id });
        Assert.Equal(clerk, row.Actor);
        Assert.Equal("مدارک کامل است", row.Note);
        var data = JsonNode.Parse(row.Data)!;
        Assert.Equal(seal, data["seal"]!.GetValue<string>());
        Assert.Equal("check", data["nodeId"]!.GetValue<string>());
        Assert.Equal("بررسی مدارک", data["step"]!.GetValue<string>());
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.task_parafed' and object_id = @id)", new { id = t.Id.ToString() }));
        // the same act over the same data once only
        var twice = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Paraf(Ctx(clerk), t.Id, new SealInput(seal, null), false, default)));
        Assert.Equal("already_sealed", twice.Code);

        // a file added after the page was read changes the case: the old seal is refused, the page's new one is accepted
        var blob = await Blob(init, "fish.pdf");
        var blob2 = await Blob(init, "nameh.pdf");
        await app.Engine(e => e.Attach(Ctx(init), r.InstanceId, null, [blob], default));
        var changed = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Paraf(Ctx(clerk), t.Id, new SealInput(seal, null), false, default)));
        Assert.Equal(409, changed.Status);
        Assert.Equal("seal_changed", changed.Code);
        var newSeal = (await Detail(clerk, t.Id))["seal"]!.GetValue<string>();
        Assert.NotEqual(seal, newSeal);

        // signing asks the password again; a wrong one counts toward the lockout and signs nothing
        var wrong = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Sign(Ctx(clerk), t.Id, new SignInput(newSeal, null, "not-the-password", null), default)));
        Assert.Equal("bad_password", wrong.Code);
        Assert.Equal(1, await app.Database.Db.Scalar<int>("select failed_logins from iam.users where id = @clerk", new { clerk }));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'auth.check_failed' and object_id = @id)", new { id = clerk.ToString() }));
        Assert.False(await app.Database.Db.Scalar<bool>("select exists(select 1 from bpm.task_actions where task_id = @id and action = 'sign')", new { id = t.Id }));
        // nobody's password is checked for a step they do not hold
        var notHolder = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Sign(Ctx(other), t.Id, new SignInput(null, null, "not-the-password", null), default)));
        Assert.Equal(403, notHolder.Status);
        Assert.Equal(0, await app.Database.Db.Scalar<int>("select failed_logins from iam.users where id = @other", new { other }));

        // through the API, as the page sends it
        var client = await app.Login(clerkName);
        var (status, body) = await Post(client, $"/api/tasks/{t.Id}/sign", new { seal = newSeal, note = "تأیید نهایی", password = "Test-Pass-12345" });
        Assert.Equal(200, status);
        Assert.Equal(newSeal, body!["seal"]!.GetValue<string>());
        var signed = JsonNode.Parse(await app.Database.Db.Scalar<string>("select data::text from bpm.task_actions where task_id = @id and action = 'sign'", new { id = t.Id }) ?? "null")!;
        Assert.Equal("password", signed["method"]!.GetValue<string>());
        Assert.Equal(0, await app.Database.Db.Scalar<int>("select failed_logins from iam.users where id = @clerk", new { clerk }));

        // the same signature over the same data once only
        var again = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Sign(Ctx(clerk), t.Id, new SignInput(newSeal, null, "Test-Pass-12345", null), default)));
        Assert.Equal("already_sealed", again.Code);

        // with two-step sign-in the authenticator's code is asked instead (and taken once); a new file, a new seal
        await app.Engine(e => e.Attach(Ctx(init), r.InstanceId, null, [blob2], default));
        var secret = Totp.NewSecret();
        await app.Database.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = @s, mfa_last_step = null where id = @clerk",
            new { clerk, s = app.Services.GetRequiredService<SecretProtector>().Protect(secret) });
        Assert.Equal("code", (await Detail(clerk, t.Id))["signWith"]!.GetValue<string>());
        var noCode = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Sign(Ctx(clerk), t.Id, new SignInput(null, null, "Test-Pass-12345", null), default)));
        Assert.Equal("code_required", noCode.Code);
        var code = Totp.Code(secret, DateTime.UtcNow);
        await app.Engine(e => e.Sign(Ctx(clerk), t.Id, new SignInput(null, "با کد", null, code), default));
        Assert.Equal("code", await app.Database.Db.Scalar<string>("select data->>'method' from bpm.task_actions where task_id = @id and action = 'sign' and note = 'با کد'", new { id = t.Id }));

        // the history and the printable case file show who initialled and signed which step, when, over which seal
        var timeline = await Q(q => q.Timeline(r.InstanceId, default));
        Assert.Contains(timeline, x => x["action"]?.GetValue<string>() == "paraf" && x["data"]!["seal"]!.GetValue<string>() == seal);
        var printed = await client.GetAsync($"/api/instances/{r.InstanceId}/print?taskId={t.Id}");
        Assert.Equal(HttpStatusCode.OK, printed.StatusCode);
        var file = JsonNode.Parse(await printed.Content.ReadAsStringAsync());
        var signatures = file!["signatures"]!.AsArray();
        Assert.Equal(["paraf", "sign", "sign"], signatures.Select(s => s!["action"]!.GetValue<string>()));
        Assert.All(signatures, s => Assert.Equal("بررسی مدارک", s!["step"]!.GetValue<string>()));
        Assert.Equal(seal, signatures[0]!["seal"]!.GetValue<string>());
        Assert.Equal("••••5679", file["form"]!["data"]!["nationalCode"]!.GetValue<string>());
        Assert.Equal(["fish.pdf", "nameh.pdf"], file["attachments"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.case_printed' and object_id = @id)", new { id = r.InstanceId.ToString() }));
        // a person who may not see the case gets no file
        var outsiderName = Uniq("ps_out");
        await app.CreateUser(outsiderName);
        var outsider = await app.Login(outsiderName);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/instances/{r.InstanceId}/print")).StatusCode);
    }

    /// <summary>
    /// A signature is the person's own, given in their session: an API token of theirs — an integration scoped to the
    /// kartable — is offered none and refused one before any password is checked (its wrong guesses would lock the person
    /// out, its right ones sign for them). A person whose authenticator is out of reach signs with one of their recovery
    /// codes, as they sign in with it: used up, audited with the step, and told to them.
    /// </summary>
    [DbFact]
    public async Task ASignatureIsGivenInThePersonsSessionWithTheirAppOrOneOfTheirRecoveryCodes()
    {
        var clerkName = Uniq("pr_clerk");
        var clerk = await app.CreateUser(clerkName);
        var init = await app.CreateUser(Uniq("pr_init"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}
            {{B.User("check", B.UserTask(clerk), "بررسی")}}
            {{B.End()}}{{B.Flows("start", "check", "end")}}
            """));
        var r = await app.Start(p, init);
        var t = await app.OneTask(r.InstanceId, "check");
        var seal = (await Detail(clerk, t.Id))["seal"]!.GetValue<string>();
        var session = await app.Login(clerkName);
        async Task<int> Failed() => await app.Database.Db.Scalar<int>("select failed_logins from iam.users where id = @clerk", new { clerk });
        async Task<int> Signed() => await app.Database.Db.Scalar<int>("select count(*)::int from bpm.task_actions where task_id = @id and action = 'sign'", new { id = t.Id });

        var token = "rv_" + Tokens.New();
        await app.Database.Db.Exec("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by)
            values (@id, @clerk, 'kartable', @hash, '{processes}', now() + interval '1 day', @clerk)
            """, new { id = Guid.CreateVersion7(), clerk, hash = Tokens.Sha256(token) });
        var integration = app.App.GetTestClient();
        integration.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var offered = JsonNode.Parse(await integration.GetStringAsync($"/api/tasks/{t.Id}"))!;
        Assert.True(offered["actions"]!["paraf"]!.GetValue<bool>());
        Assert.False(offered["actions"]!["sign"]!.GetValue<bool>());
        Assert.Null(offered["signWith"]);
        foreach (var password in new[] { "not-the-password", "Test-Pass-12345" })
        {
            var (status, body) = await Post(integration, $"/api/tasks/{t.Id}/sign", new { seal, password });
            Assert.Equal((403, "session_required"), (status, body!["code"]!.GetValue<string>()));
        }
        Assert.Equal(0, await Failed());
        Assert.Equal(0, await Signed());
        Assert.Equal(HttpStatusCode.OK, (await session.GetAsync("/api/auth/me")).StatusCode);

        // two-step sign-in, the authenticator out of reach: a recovery code signs once
        var secret = Totp.NewSecret();
        await app.Database.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = @s, mfa_last_step = null where id = @clerk",
            new { clerk, s = app.Services.GetRequiredService<SecretProtector>().Protect(secret) });
        var codes = await app.Database.Db.Tx((c, tx) => RecoveryCodes.Replace(c, tx, clerk, default));
        var wrong = await Post(session, $"/api/tasks/{t.Id}/sign", new { seal, code = "AAAAA-BBBBB-CCCCC" });
        Assert.Equal((400, "bad_code"), (wrong.Status, wrong.Body!["code"]!.GetValue<string>()));
        Assert.Equal(1, await Failed());
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'auth.check_failed' and object_id = @id and details->>'reason' = 'bad_recovery_code')
            """, new { id = clerk.ToString() }));
        // typed as people type it: lower case, spaces for dashes
        var (signedStatus, _) = await Post(session, $"/api/tasks/{t.Id}/sign", new { seal, code = codes[0].ToLowerInvariant().Replace('-', ' '), note = "با کد بازیابی" });
        Assert.Equal(200, signedStatus);
        Assert.Equal("recovery_code", await app.Database.Db.Scalar<string>(
            "select data->>'method' from bpm.task_actions where task_id = @id and action = 'sign' and note = 'با کد بازیابی'", new { id = t.Id }));
        Assert.Equal(0, await Failed());
        Assert.Equal(9, await app.Database.Db.Scalar<int>("select count(*)::int from iam.mfa_recovery_codes where user_id = @clerk and used_at is null", new { clerk }));
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'auth.mfa_recovery_code_used' and object_id = @id and details->>'step' = 'sign')
            """, new { id = clerk.ToString() }));
        Assert.True(await app.Database.Db.Scalar<bool>(
            "select exists(select 1 from core.notifications where user_id = @clerk and kind = @kind)", new { clerk, kind = RecoveryCodes.NoticeKind }));
        // used up: the same code again proves nothing (and signs nothing)
        var again = await Post(session, $"/api/tasks/{t.Id}/sign", new { seal, code = codes[0] });
        Assert.Equal((400, "bad_code"), (again.Status, again.Body!["code"]!.GetValue<string>()));
        Assert.Equal(1, await Signed());
    }

    /// <summary>
    /// The seal goes to everyone who may read the case (the history, the printout), among them people who read masked a
    /// value the signer read in full; they know everything else that was sealed. Keyed by the server, the seal cannot be
    /// recomputed from the data — so it gives nothing of the hidden value away, even to someone who guesses it right.
    /// </summary>
    [DbFact]
    public async Task ASealShownToOthersGivesNothingOfAValueMaskedFromThem()
    {
        var signer = await app.CreateUser(Uniq("sm_head"));
        var monitor = await app.CreateUser(Uniq("sm_mon"));
        var init = await app.CreateUser(Uniq("sm_init"));
        var formKey = Uniq("smform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", false, false), ("nationalCode", "کد ملی", "text", false, true));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{B.User("check", B.UserTask(signer, new { form = new { key = formKey } }), "تأیید رئیس شعبه")}}
            {{B.End()}}{{B.Flows("start", "check", "end")}}
            """));
        await app.Grant(p.SecurableId, "user", monitor, Raval.Core.Access.BuiltinLevels.Monitor.Id);
        var r = await app.Start(p, init, new { amount = 5_000_000, nationalCode = "0012345679" });
        var t = await app.OneTask(r.InstanceId, "check");
        var before = app.Forms.ViewsSensitive;
        app.Forms.ViewsSensitive = who => who.IsSystem || who.User?.Id == signer; // the branch head may read the national code
        try
        {
            var signerPage = await Detail(signer, t.Id);
            var signed = (JsonObject)signerPage["form"]!["data"]!.DeepClone();
            Assert.Equal("0012345679", signed["nationalCode"]!.GetValue<string>());
            var seal = signerPage["seal"]!.GetValue<string>();
            await app.Engine(e => e.Paraf(Ctx(signer), t.Id, new SealInput(seal, null), false, default));

            // the monitor reads the national code masked, and the branch head's seal in the case history and on the printout
            var page = await Detail(monitor, t.Id);
            Assert.Equal("••••5679", page["form"]!["data"]!["nationalCode"]!.GetValue<string>());
            Assert.Equal(seal, page["history"]!.AsArray().Single(x => x!["action"]?.GetValue<string>() == "paraf")!["data"]!["seal"]!.GetValue<string>());
            var file = J(await Q(q => q.CaseFile(Ctx(monitor), r.InstanceId, null, app.Services.GetRequiredService<Raval.Core.Audit.AuditService>(), default)));
            Assert.Equal(seal, file["signatures"]![0]!["seal"]!.GetValue<string>());

            // rebuilt with every other input and even the right national code, an unkeyed hash is not the seal: nobody can
            // test guesses of the hidden digits against it
            foreach (var v in new[] { 1, 2 })
            {
                var doc = new JsonObject
                {
                    ["v"] = v, ["instance"] = r.InstanceId.ToString(), ["number"] = r.Number, ["task"] = t.Id.ToString(), ["node"] = "check",
                    ["data"] = signed.DeepClone(), ["files"] = new JsonArray(),
                };
                var plain = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ProcessEngine.Canonical(doc))));
                Assert.NotEqual(seal, plain);
                // … while the server's key binds it to exactly what the branch head read
                if (v == 2)
                {
                    var key = app.Services.GetRequiredService<SecretProtector>().DeriveKey(ProcessEngine.SealKeyPurpose);
                    Assert.Equal(seal, Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(key,
                        System.Text.Encoding.UTF8.GetBytes(ProcessEngine.Canonical(doc)))));
                }
            }
        }
        finally { app.Forms.ViewsSensitive = before; }
    }

    [DbFact]
    public async Task BulkActionsRunTheSingleActionOnEachTaskWithAResultPerTask()
    {
        var officerName = Uniq("bk_off");
        var officer = await app.CreateUser(officerName);
        var colleague = await app.CreateUser(Uniq("bk_col"));
        var receiver = await app.CreateUser(Uniq("bk_rec"));
        var init = await app.CreateUser(Uniq("bk_init"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("approve", B.UserTask(officer, new { approval = true }))}}{{B.End()}}{{B.Flows("start", "approve", "end")}}"""));
        var mine = new List<Guid>();
        for (var i = 0; i < 4; i++) mine.Add((await app.OneTask((await app.Start(p, init)).InstanceId)).Id);
        var q = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("approve", B.UserTask(colleague, new { approval = true }))}}{{B.End()}}{{B.Flows("start", "approve", "end")}}"""));
        var notMine = (await app.OneTask((await app.Start(q, init)).InstanceId)).Id;
        var client = await app.Login(officerName);

        // the kartable rows carry each step's outcomes: bulk completion offers the ones the selected tasks share
        var rows = (Paged<JsonObject>)await Q(qq => qq.Kartable(Ctx(officer), new KartableQuery("current", null, null, null, null, null, 1, 100), default));
        var row = Assert.Single(rows.Items, x => x["id"]!.GetValue<Guid>() == mine[0]);
        Assert.Equal(["approve", "reject"], row["outcomes"]!.AsArray().Select(o => o!["key"]!.GetValue<string>()));

        // complete two of mine and one that is not: each gets its own answer, the refusal stops nothing
        var (status, body) = await Post(client, "/api/tasks/bulk", new { action = "complete", taskIds = new[] { mine[0], notMine, mine[1] }, outcome = "approve", comment = "تأیید گروهی" });
        Assert.Equal(200, status);
        var results = body!["results"]!.AsArray();
        Assert.Equal([mine[0], notMine, mine[1]], results.Select(x => x!["taskId"]!.GetValue<Guid>()));
        Assert.Equal([true, false, true], results.Select(x => x!["ok"]!.GetValue<bool>()));
        Assert.Equal("forbidden", results[1]!["code"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(results[1]!["error"]!.GetValue<string>()));
        Assert.Equal(2, body["done"]!.GetValue<int>());
        foreach (var id in new[] { mine[0], mine[1] })
            Assert.Equal("approve", await app.Database.Db.Scalar<string>("select outcome from bpm.tasks where id = @id", new { id }));
        Assert.Equal("open", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @notMine", new { notMine }));
        // the single action's audit for each task, and one for the bulk action
        Assert.Equal(2, await app.Database.Db.Scalar<int>("select count(*) from core.audit_log where action = 'process.task_completed' and object_id = any(@ids)",
            new { ids = new[] { mine[0].ToString(), mine[1].ToString() } }));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.tasks_bulk' and actor_id = @officer and details->>'failed' = '1')", new { officer }));

        // an outcome a step does not have is refused per task, with the step's own message
        (status, body) = await Post(client, "/api/tasks/bulk", new { action = "complete", taskIds = new[] { mine[2] }, outcome = "done" });
        Assert.False(body!["results"]![0]!["ok"]!.GetValue<bool>());

        // initial in bulk: recorded per task, marked as bulk
        (status, body) = await Post(client, "/api/tasks/bulk", new { action = "paraf", taskIds = new[] { mine[2], mine[3] } });
        Assert.Equal(2, body!["done"]!.GetValue<int>());
        Assert.Equal(2, await app.Database.Db.Scalar<int>("select count(*) from bpm.task_actions where action = 'paraf' and task_id = any(@ids) and (data->>'bulk')::boolean",
            new { ids = new[] { mine[2], mine[3] } }));

        // forward in bulk with one margin note
        (status, body) = await Post(client, "/api/tasks/bulk", new { action = "forward", taskIds = new[] { mine[2], mine[3] }, targetId = receiver, targetType = "user", note = "لطفاً پیگیری شود" });
        Assert.Equal(2, body!["done"]!.GetValue<int>());
        Assert.Equal(2, await app.Database.Db.Scalar<int>("select count(*) from bpm.tasks where id = any(@ids) and assignee_id = @receiver", new { ids = new[] { mine[2], mine[3] }, receiver }));

        // limits: an unknown action, nothing selected, more than a hundred tasks
        Assert.Equal(400, (await Post(client, "/api/tasks/bulk", new { action = "delete", taskIds = new[] { mine[2] } })).Status);
        Assert.Equal(400, (await Post(client, "/api/tasks/bulk", new { action = "paraf", taskIds = Array.Empty<Guid>() })).Status);
        Assert.Equal(400, (await Post(client, "/api/tasks/bulk", new { action = "paraf", taskIds = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray() })).Status);
        Assert.Equal(422, (await Post(client, "/api/tasks/bulk", new { action = "forward", taskIds = new[] { mine[2] } })).Status);
    }

    [DbFact]
    public async Task AForwardIsRecalledUntilSomeoneItWentToOpensOrClaimsIt()
    {
        var holder = await app.CreateUser(Uniq("rc_holder"));
        var receiver = await app.CreateUser(Uniq("rc_rec"));
        var member = await app.CreateUser(Uniq("rc_member"));
        var stranger = await app.CreateUser(Uniq("rc_str"));
        var team = await app.CreateGroup(Uniq("rc_team"), member);
        var init = await app.CreateUser(Uniq("rc_init"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s1", B.UserTask(holder))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}"""));
        var r = await app.Start(p, init);
        var t = await app.OneTask(r.InstanceId);

        await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(receiver, "user", "بررسی شود"), default));
        // the holder the forward replaced is kept for its recall, not shown in the case history
        Assert.True(await app.Database.Db.Scalar<bool>("select jsonb_exists(data, 'before') from bpm.task_actions where task_id = @id and action = 'forward'", new { id = t.Id }));
        var forwarded = Assert.Single(await Q(q => q.Timeline(r.InstanceId, default)), x => x["action"]?.GetValue<string>() == "forward");
        Assert.Null(forwarded["data"]!["before"]);
        Assert.NotNull(forwarded["data"]!["targetName"]);
        // the forwarder sees it can still be taken back: on the task page and in the follow-up folder
        Assert.True((await Detail(holder, t.Id))["actions"]!["recall"]!.GetValue<bool>());
        var follow = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(holder), new KartableQuery("followup", null, null, null, null, null), default));
        Assert.Equal(t.Id, Assert.Single(follow.Items, i => i["instanceId"]!.GetValue<Guid>() == r.InstanceId)["recallTaskId"]!.GetValue<Guid>());
        // only the forwarder
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Recall(Ctx(stranger), t.Id, default)))).Status);

        await app.Engine(e => e.Recall(Ctx(holder), t.Id, default));
        var back = await app.OneTask(r.InstanceId);
        Assert.Equal(holder, back.AssigneeId);
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @receiver and kind = 'task.recalled')", new { receiver }));
        Assert.Contains(await Q(q => q.Timeline(r.InstanceId, default)), x => x["action"]?.GetValue<string>() == "recall");
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.task_recalled' and object_id = @id)", new { id = t.Id.ToString() }));
        Assert.False((await Detail(holder, t.Id))["actions"]!["recall"]!.GetValue<bool>());

        // once the receiver has opened the task it stays with them
        await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(receiver, "user", null), default));
        await Detail(receiver, t.Id);
        Assert.False((await Detail(holder, t.Id))["actions"]!["recall"]!.GetValue<bool>());
        var opened = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Recall(Ctx(holder), t.Id, default)));
        Assert.Equal("opened", opened.Code);
        Assert.Equal(receiver, (await app.OneTask(r.InstanceId)).AssigneeId);

        // a forward to a group: recalled while nobody claimed or opened it (the queue gives it back to its holder) …
        await app.Engine(e => e.Forward(Ctx(receiver), t.Id, new ForwardInput(team, "group", null), default));
        Assert.Null((await app.OneTask(r.InstanceId)).AssigneeId);
        await app.Engine(e => e.Recall(Ctx(receiver), t.Id, default));
        var restored = await app.OneTask(r.InstanceId);
        Assert.Equal(receiver, restored.AssigneeId);
        Assert.Empty(restored.CandidateGroups);
        // … and not once a member claimed it
        await app.Engine(e => e.Forward(Ctx(receiver), t.Id, new ForwardInput(team, "group", null), default));
        await app.Engine(e => e.Claim(Ctx(member), t.Id, default));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Recall(Ctx(receiver), t.Id, default)))).Status);
        Assert.Equal(member, (await app.OneTask(r.InstanceId)).AssigneeId);
    }

    /// <summary>
    /// The receiver need not open the task page to have the forward in hand: an act on the task from the kartable (a bulk
    /// initial), reading the case anywhere — its page, its printout, its summary — and writing in it (a comment) each stop the
    /// recall, for the receiver and for a member of the queue it went to. The forwarder's own reading and a monitor's do not.
    /// </summary>
    [DbFact]
    public async Task AForwardIsNotRecalledOnceItsReceiverActedOnItOrReadTheCase()
    {
        var holder = await app.CreateUser(Uniq("ro_holder"));
        var receiverName = Uniq("ro_rec");
        var receiver = await app.CreateUser(receiverName);
        var memberName = Uniq("ro_member");
        var member = await app.CreateUser(memberName);
        var team = await app.CreateGroup(Uniq("ro_team"), member);
        var monitor = await app.CreateUser(Uniq("ro_mon"));
        var init = await app.CreateUser(Uniq("ro_init"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s1", B.UserTask(holder))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}"""));
        await app.Grant(p.SecurableId, "user", monitor, Raval.Core.Access.BuiltinLevels.Monitor.Id);
        var rc = await app.Login(receiverName);
        var mc = await app.Login(memberName);

        async Task<TaskRow> Forwarded(Guid to, string type)
        {
            var r = await app.Start(p, init, new { customer = "حساب ۱۲۳" });
            var t = await app.OneTask(r.InstanceId);
            await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(to, type, "بررسی شود"), default));
            await Q(q => q.InstanceDetail(Ctx(holder), r.InstanceId, default));
            await Q(q => q.InstanceDetail(Ctx(monitor), r.InstanceId, default));
            Assert.True((await Detail(holder, t.Id))["actions"]!["recall"]!.GetValue<bool>());
            return t;
        }
        async Task Kept(TaskRow t, Guid? with, string how)
        {
            Assert.False((await Detail(holder, t.Id))["actions"]!["recall"]!.GetValue<bool>(), how);
            var refused = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Recall(Ctx(holder), t.Id, default)));
            Assert.Equal("opened", refused.Code);
            Assert.Equal(with, (await app.OneTask(t.InstanceId)).AssigneeId);
        }

        var bulk = await Forwarded(receiver, "user");
        var (status, body) = await Post(rc, "/api/tasks/bulk", new { action = "paraf", taskIds = new[] { bulk.Id } });
        Assert.Equal(200, status);
        Assert.Equal(1, body!["done"]!.GetValue<int>());
        await Kept(bulk, receiver, "bulk initial");

        var page = await Forwarded(receiver, "user");
        Assert.Equal(HttpStatusCode.OK, (await rc.GetAsync($"/api/instances/{page.InstanceId}")).StatusCode);
        await Kept(page, receiver, "case page");

        var print = await Forwarded(receiver, "user");
        Assert.Equal(HttpStatusCode.OK, (await rc.GetAsync($"/api/instances/{print.InstanceId}/print")).StatusCode);
        await Kept(print, receiver, "printout");

        var summary = await Forwarded(receiver, "user");
        Assert.Equal(HttpStatusCode.OK, (await rc.PostAsJsonAsync($"/api/instances/{summary.InstanceId}/ai/summary", new { })).StatusCode);
        await Kept(summary, receiver, "summary");

        var comment = await Forwarded(receiver, "user");
        await app.Engine(e => e.Comment(Ctx(receiver), comment.InstanceId, null, "مدارک را دیدم", default));
        await Kept(comment, receiver, "comment");

        // a forward to a queue: a member reading the case has it in hand, though nobody claimed it
        var queue = await Forwarded(team, "group");
        Assert.Equal(HttpStatusCode.OK, (await mc.GetAsync($"/api/instances/{queue.InstanceId}")).StatusCode);
        await Kept(queue, null, "queue member's case page");
    }

    /// <summary>
    /// A forward recalled before its receiver saw it leaves them as they were: someone the forward brought into the case no
    /// longer reads it (the case page, the task page, the printout, their case list), and the notice of the recall sends them
    /// to their kartable; someone who did a step of the case before keeps reading it.
    /// </summary>
    [DbFact]
    public async Task ARecalledForwardTakesTheCaseAwayFromAReceiverItBroughtIn()
    {
        var clerk = await app.CreateUser(Uniq("rl_clerk"));
        var holder = await app.CreateUser(Uniq("rl_holder"));
        var receiverName = Uniq("rl_rec");
        var receiver = await app.CreateUser(receiverName);
        var init = await app.CreateUser(Uniq("rl_init"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s0", B.UserTask(clerk), "ثبت")}}{{B.User("s1", B.UserTask(holder), "بررسی")}}{{B.End()}}{{B.Flows("start", "s0", "s1", "end")}}
            """));
        var r = await app.Start(p, init, new { customer = "حساب ۱۲۳" });
        await app.Complete(clerk, (await app.OneTask(r.InstanceId, "s0")).Id);
        var t = await app.OneTask(r.InstanceId, "s1");
        var rc = await app.Login(receiverName);
        var urls = new[] { $"/api/instances/{r.InstanceId}", $"/api/tasks/{t.Id}", $"/api/instances/{r.InstanceId}/print" };

        // forwarded to the wrong person by mistake, taken back before they opened it
        await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(receiver, "user", null), default));
        await app.Engine(e => e.Recall(Ctx(holder), t.Id, default));
        Assert.Equal(holder, (await app.OneTask(r.InstanceId, "s1")).AssigneeId);
        Assert.Equal("/kartable", await app.Database.Db.Scalar<string>("select link from core.notifications where user_id = @receiver and kind = 'task.recalled'", new { receiver }));
        foreach (var url in urls)
            Assert.Equal(HttpStatusCode.NotFound, (await rc.GetAsync(url)).StatusCode);
        var mine = await rc.GetJson("/api/instances?mine=true");
        Assert.DoesNotContain(mine["items"]!.AsArray(), x => x!["id"]!.GetValue<Guid>() == r.InstanceId);

        // forwarded to the clerk, who did the case's first step: recalled, they still read the case
        await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(clerk, "user", null), default));
        await app.Engine(e => e.Recall(Ctx(holder), t.Id, default));
        await Q(q => q.InstanceDetail(Ctx(clerk), r.InstanceId, default));

        // forwarded to the receiver again and opened this time: neither the task nor the case is taken from them
        await app.Engine(e => e.Forward(Ctx(holder), t.Id, new ForwardInput(receiver, "user", null), default));
        Assert.Equal(HttpStatusCode.OK, (await rc.GetAsync($"/api/tasks/{t.Id}")).StatusCode);
        Assert.Equal("opened", (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Recall(Ctx(holder), t.Id, default)))).Code);
        foreach (var url in urls)
            Assert.Equal(HttpStatusCode.OK, (await rc.GetAsync(url)).StatusCode);
    }

    [DbFact]
    public async Task ATaskReturnsToAnyEarlierStepOfTheCasesPath()
    {
        var a = await app.CreateUser(Uniq("rs_a"));
        var b = await app.CreateUser(Uniq("rs_b"));
        var c = await app.CreateUser(Uniq("rs_c"));
        var init = await app.CreateUser(Uniq("rs_i"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s1", B.UserTask(a), "ثبت درخواست")}}{{B.User("s2", B.UserTask(b), "بررسی کارشناس")}}{{B.User("s3", B.UserTask(c), "تأیید رئیس شعبه")}}{{B.End()}}
            {{B.Flows("start", "s1", "s2", "s3", "end")}}
            """));
        var r = await app.Start(p, init);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        await app.Complete(b, (await app.OneTask(r.InstanceId, "s2")).Id);
        var s3 = await app.OneTask(r.InstanceId, "s3");

        var page = await Detail(c, s3.Id);
        Assert.True(page["actions"]!["returnStep"]!.GetValue<bool>());
        var steps = page["returnSteps"]!.AsArray();
        Assert.Equal(["s2", "s1"], steps.Select(x => x!["nodeId"]!.GetValue<string>()));
        Assert.Equal("ثبت درخواست", steps[1]!["name"]!.GetValue<string>());
        Assert.NotNull(steps[1]!["byName"]);
        // a step not done before this one (or this one) is refused
        foreach (var bad in new[] { "s3", "end", "nowhere" })
            await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(c), s3.Id, new ReturnInput("step", "x", bad), default)));
        await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(c), s3.Id, new ReturnInput("step", "x"), default)));

        await app.Engine(e => e.Return(Ctx(c), s3.Id, new ReturnInput("step", "نام متقاضی با مدرک یکی نیست", "s1"), default));
        Assert.Equal("returned", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = s3.Id }));
        var again = await app.OneTask(r.InstanceId, "s1");
        Assert.Equal(a, again.AssigneeId);
        Assert.Equal("نام متقاضی با مدرک یکی نیست", again.ReturnInfo!["reason"]!.GetValue<string>());
        var ret = Assert.Single(await Q(q => q.Timeline(r.InstanceId, default)), x => x["action"]?.GetValue<string>() == "return");
        Assert.Equal("s1", ret["data"]!["nodeId"]!.GetValue<string>());
        Assert.Equal("step", ret["data"]!["to"]!.GetValue<string>());
        // the case goes on from there along its path
        await app.Complete(a, again.Id);
        Assert.Equal(b, (await app.OneTask(r.InstanceId, "s2")).AssigneeId);
    }

    private static List<string> StepIds(JsonNode page) => page["returnSteps"]!.AsArray().Select(x => x!["nodeId"]!.GetValue<string>()).ToList();

    /// <summary>
    /// A step of a side path — the supervisor's reminder a non-interrupting timer starts while the clerk is late — was done
    /// before this step but is not before it on the case's path: sent there, the case would end down that path without the
    /// approval and the payment. Neither the return to a step nor the return to the previous one goes there.
    /// </summary>
    [DbFact]
    public async Task AReturnNeverSendsTheCaseDownASidePathThatEndsIt()
    {
        var a = await app.CreateUser(Uniq("sp_a"));
        var sup = await app.CreateUser(Uniq("sp_sup"));
        var b = await app.CreateUser(Uniq("sp_b"));
        var c = await app.CreateUser(Uniq("sp_c"));
        var init = await app.CreateUser(Uniq("sp_i"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s1", B.UserTask(a), "ثبت درخواست")}}{{B.BoundaryTimer("late", "s1", "PT1H", interrupting: false)}}
            {{B.User("remind", B.UserTask(sup), "پیگیری سرپرست")}}{{B.End("remindEnd")}}
            {{B.User("s2", B.UserTask(b, new { approval = true }), "تأیید رئیس شعبه")}}{{B.User("s3", B.UserTask(c, new { approval = true }), "پرداخت")}}{{B.End()}}
            {{B.Flows("start", "s1", "s2", "s3", "end")}}{{B.Flows("late", "remind", "remindEnd")}}
            """));
        var r = await app.Start(p, init);
        await app.RunJobs(TimeSpan.FromHours(2));
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        // the supervisor finishes the reminder after the clerk: it is the step done last
        await app.Complete(sup, (await app.OneTask(r.InstanceId, "remind")).Id);
        var s2 = await app.OneTask(r.InstanceId, "s2");

        var page = await Detail(b, s2.Id);
        Assert.Equal(["s1"], StepIds(page));
        Assert.False(page["actions"]!["returnPrevious"]!.GetValue<bool>());
        var toStep = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(b), s2.Id, new ReturnInput("step", "پیگیری شود", "remind"), default)));
        Assert.Equal(400, toStep.Status);
        var toPrevious = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(b), s2.Id, new ReturnInput("previous", "پیگیری شود"), default)));
        Assert.Equal(409, toPrevious.Status);
        Assert.Contains("پیگیری سرپرست", toPrevious.Message);
        Assert.Equal("open", (await app.OneTask(r.InstanceId, "s2")).Status);

        // back along the main path, the case comes through the approval and the payment again
        await app.Engine(e => e.Return(Ctx(b), s2.Id, new ReturnInput("step", "مدرک ناقص است", "s1"), default));
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        await app.Complete(b, (await app.OneTask(r.InstanceId, "s2")).Id, "approve");
        await app.Complete(c, (await app.OneTask(r.InstanceId, "s3")).Id, "approve");
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
    }

    /// <summary>
    /// In a rework loop every later step was done in the round before, so it was "done before" this step's task — but it
    /// comes after it: returned «back» there, the case would move on past this step (and the people between) and end. Only the
    /// steps before it on the way forward are offered or accepted.
    /// </summary>
    [DbFact]
    public async Task InALoopAReturnGoesOnlyToTheStepsBeforeThisOne()
    {
        var a = await app.CreateUser(Uniq("lp_a"));
        var b = await app.CreateUser(Uniq("lp_b"));
        var c = await app.CreateUser(Uniq("lp_c"));
        var init = await app.CreateUser(Uniq("lp_i"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}
            {{B.User("s1", B.UserTask(a), "ثبت درخواست")}}
            {{B.User("s2", B.UserTask(b, new { approval = true }), "تأیید رئیس شعبه")}}
            {{B.User("s3", B.UserTask(c, new { approval = true }), "تأیید نهایی و پرداخت")}}
            {{B.Xor("gw", "f_gw_end")}}{{B.End()}}
            {{B.Flows("start", "s1", "s2", "s3", "gw")}}
            {{B.Flow("gw", "s1", "outcome == 'reject'")}}
            {{B.Flow("gw", "end", id: "f_gw_end")}}
            """));
        var r = await app.Start(p, init);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        await app.Complete(b, (await app.OneTask(r.InstanceId, "s2")).Id, "approve");
        await app.Complete(c, (await app.OneTask(r.InstanceId, "s3")).Id, "reject", comment: "مدرک ناقص است");

        // round two's first step: the step done last (the final approval that rejected it) comes after it
        var s1 = await app.OneTask(r.InstanceId, "s1");
        var first = await Detail(a, s1.Id);
        Assert.Empty(StepIds(first));
        Assert.False(first["actions"]!["returnStep"]!.GetValue<bool>());
        Assert.False(first["actions"]!["returnPrevious"]!.GetValue<bool>());
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(a), s1.Id, new ReturnInput("previous", "x"), default)))).Status);
        foreach (var later in new[] { "s2", "s3" })
            Assert.Equal(400, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(a), s1.Id, new ReturnInput("step", "x", later), default)))).Status);
        await app.Complete(a, s1.Id);

        // round two's branch head: back to the clerk, never forward to the final approval
        var s2 = await app.OneTask(r.InstanceId, "s2");
        Assert.Equal(["s1"], StepIds(await Detail(b, s2.Id)));
        var forward = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(b), s2.Id, new ReturnInput("step", "برای تأیید نهایی", "s3"), default)));
        Assert.Equal(400, forward.Status);
        Assert.Equal("open", (await app.OneTask(r.InstanceId, "s2")).Status);

        // the case ends only after both approvals of round two
        await app.Complete(b, s2.Id, "approve");
        await app.Complete(c, (await app.OneTask(r.InstanceId, "s3")).Id, "approve");
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
        Assert.Equal(2L, await app.Database.Db.Scalar<long>("select count(*) from bpm.tasks where instance_id = @id and node_id = 's2' and status = 'completed'", new { id = r.InstanceId }));
    }

    /// <summary>
    /// The engine takes no return to an earlier step from a parallel branch while another branch runs beside it (nor waits for
    /// it at the join), and none at all from one instance of a multi-instance step: the task page offers only the returns the
    /// engine takes, and offers them again once the branches have joined.
    /// </summary>
    [DbFact]
    public async Task TheTaskPageOffersOnlyTheReturnsTheEngineTakes()
    {
        var a = await app.CreateUser(Uniq("pb_a"));
        var b = await app.CreateUser(Uniq("pb_b"));
        var c = await app.CreateUser(Uniq("pb_c"));
        var d = await app.CreateUser(Uniq("pb_d"));
        var init = await app.CreateUser(Uniq("pb_i"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s0", B.UserTask(a), "ثبت")}}{{B.And("split")}}{{B.User("s1", B.UserTask(b), "اعتبارسنجی")}}{{B.User("s2", B.UserTask(c), "بررسی حقوقی")}}
            {{B.And("join")}}{{B.User("s3", B.UserTask(d), "تأیید رئیس شعبه")}}{{B.End()}}
            {{B.Flows("start", "s0", "split")}}{{B.Flows("split", "s1", "join")}}{{B.Flows("split", "s2", "join")}}{{B.Flows("join", "s3", "end")}}
            """));
        var r = await app.Start(p, init);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s0")).Id);
        var s1 = await app.OneTask(r.InstanceId, "s1");

        async Task NoReturnBack(Guid who, TaskRow task)
        {
            var page = await Detail(who, task.Id);
            Assert.False(page["actions"]!["returnStep"]!.GetValue<bool>());
            Assert.False(page["actions"]!["returnPrevious"]!.GetValue<bool>());
            Assert.Empty(StepIds(page));
            Assert.True(page["actions"]!["returnInitiator"]!.GetValue<bool>());
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(who), task.Id, new ReturnInput("step", "x", "s0"), default)))).Status);
            Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(who), task.Id, new ReturnInput("previous", "x"), default)))).Status);
        }
        // beside the legal review still open, and beside it waiting at the join once done
        await NoReturnBack(b, s1);
        await app.Complete(c, (await app.OneTask(r.InstanceId, "s2")).Id);
        await NoReturnBack(b, s1);
        await app.Complete(b, s1.Id);

        // after the join the step before the split is offered (and taken) again; the joined branches are not
        var s3 = await app.OneTask(r.InstanceId, "s3");
        var after = await Detail(d, s3.Id);
        Assert.True(after["actions"]!["returnStep"]!.GetValue<bool>());
        Assert.Equal(["s0"], StepIds(after));
        await app.Engine(e => e.Return(Ctx(d), s3.Id, new ReturnInput("step", "مدارک ثبت ناقص است", "s0"), default));
        Assert.Equal(a, (await app.OneTask(r.InstanceId, "s0")).AssigneeId);

        // one member's vote of a committee: no return of any kind
        var vote = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("s0", B.UserTask(a), "ثبت")}}
            {{B.User("vote", new { assignment = new { rule = "variable", variable = "member" }, approval = true,
                multiInstance = new { collection = "committee", elementVariable = "member" } }, "رأی عضو کمیته", B.Mi(false))}}
            {{B.End()}}{{B.Flows("start", "s0", "vote", "end")}}
            """));
        var rv = await app.Start(vote, init, new { committee = new[] { b.ToString(), c.ToString() } });
        await app.Complete(a, (await app.OneTask(rv.InstanceId, "s0")).Id);
        var mine = (await app.OpenTasks(rv.InstanceId)).Single(t => t.AssigneeId == b);
        var votePage = await Detail(b, mine.Id);
        Assert.True(votePage["canAct"]!.GetValue<bool>());
        foreach (var flag in new[] { "returnStep", "returnPrevious", "returnInitiator" })
            Assert.False(votePage["actions"]![flag]!.GetValue<bool>(), flag);
        Assert.Equal(409, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Return(Ctx(b), mine.Id, new ReturnInput("initiator", "x"), default)))).Status);
    }
}
