using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Modules.Automation.Model;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Workspaces;
using Raval.Tests.Automation;
using Raval.Tests.Bpm;
using Raval.Tests.Documents;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Workspaces;

/// <summary>
/// A workspace's life as its managers see it from the web: its settings (name, description), archive and restore. An
/// archived workspace is frozen: it leaves the lists, nothing is written into its forms and records or its document
/// libraries, its processes start no cases (by hand, message, timer or call) and its rules run nothing — refused with
/// 409 workspace_archived or skipped —
/// while what it holds stays readable at its address; restoring it gives everything back.
/// </summary>
public class WorkspaceLifecycleTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private const string Schema = """
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"currency","key":"amount","label":"مبلغ"},
          {"type":"textarea","key":"note","label":"یادداشت"}
        ]}
        """;

    private sealed record Space(Guid Id, Guid Securable, string Key, string Name)
    {
        public string Tag => Key[^6..];
    }

    /// <summary>A workspace of the test's own: the designer designs in it, the clerk contributes, only the admin manages it.</summary>
    private async Task<Space> NewSpace(AutomationWorld w, string prefix)
    {
        var key = $"{prefix}_{Guid.NewGuid().ToString("N")[..6]}";
        var id = await FormsKit.Workspace(w.Admin, key);
        var securable = Guid.Parse((await w.Admin.GetJson($"/api/workspaces/{id}"))["securableId"]!.GetValue<string>());
        await app.Grant(securable, w.DesignerId, BuiltinLevels.Design.Id);
        await app.Grant(securable, w.ClerkId, BuiltinLevels.ContributeLevel.Id);
        return new Space(id, securable, key, "فضای " + key);
    }

    private static Task<HttpResponseMessage> Archive(HttpClient c, Guid id, bool restore = false) =>
        c.PostAsync($"/api/workspaces/{id}/archive{(restore ? "?restore=true" : "")}", null);

    /// <summary>A write refused because the workspace is archived: 409 workspace_archived with its name in the Persian title.</summary>
    private static async Task Frozen(Task<HttpResponseMessage> request, Space s, string what)
    {
        var r = await request;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.Conflict, $"{what}: {(int)r.StatusCode} {text}");
        var body = JsonNode.Parse(text)!;
        Assert.Equal(WorkspaceGuard.Code, body["code"]!.GetValue<string>());
        Assert.Contains($"«{s.Name}»", body["title"]!.GetValue<string>());
    }

    private Task<Guid> Process(AutomationWorld w, Guid workspaceId, string key, string xml) => app.WithScope(async sp =>
    {
        var defs = sp.GetRequiredService<ProcessDefinitions>();
        var who = AutomationWorld.Ctx(w.AdminId, "a_admin", admin: true);
        var id = await defs.Create(who, new ProcessInput(workspaceId, key, "فرایند " + key, null, null, null, null), default);
        await defs.Publish(who, id, new PublishInput(xml, "test"), default);
        return id;
    });

    private static string Review(AutomationWorld w) =>
        B.Doc($$"""{{B.Start()}}{{B.User("review", B.UserTask(w.AdminId))}}{{B.End()}}{{B.Flows("start", "review", "end")}}""");

    private static string[] Ids(JsonNode? list) => list!.AsArray().Select(x => x!["id"]!.GetValue<string>()).ToArray();

    private Task<long> Cases(Guid process) => app.Count("select count(*) from bpm.instances where process_id = @process", new { process });

    private sealed class JobRow
    {
        public Guid Id { get; set; }
        public JsonObject Payload { get; set; } = [];
    }

    private async Task<JobRow> QueuedTimerStart(Guid process) =>
        (await app.Database.Db.One<JobRow>(
            "select id, payload from core.jobs where kind = 'bpm.timer.start' and status = 'queued' and payload->>'processId' = @pid order by created_at desc limit 1",
            new { pid = process.ToString() }))!;

    // ------------------------------------------------------------------------------------------ settings

    [DbFact]
    public async Task SettingsRenameAndDescribeAWorkspaceForItsManagersAndAreAudited()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "settings");
        var change = new { key = s.Key, name = "  اعتبارات شرکتی ", description = "پرونده‌های اعتباری شرکت‌ها" };

        // designing in a workspace is not managing it
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Designer.PutAsJsonAsync($"/api/workspaces/{s.Id}", change)).StatusCode);
        await w.Admin.PutJson($"/api/workspaces/{s.Id}", change);
        var ws = await w.Admin.GetJson($"/api/workspaces/{s.Id}");
        Assert.Equal("اعتبارات شرکتی", ws["name"]!.GetValue<string>());
        Assert.Equal("پرونده‌های اعتباری شرکت‌ها", ws["description"]!.GetValue<string>());
        // the permissions panel and the access reports name it by its new name
        Assert.Equal("اعتبارات شرکتی", await app.Database.Db.Scalar<string>("select title from iam.securables where id = @id", new { id = s.Securable }));
        var audit = (await app.Database.Db.Row(
            "select actor_id, workspace_id, details from core.audit_log where action = 'workspace.updated' and object_id = @id", new { id = s.Id.ToString() }))!;
        Assert.Equal(w.AdminId.ToString(), audit["actorId"]!.GetValue<string>());
        Assert.Equal(s.Id.ToString(), audit["workspaceId"]!.GetValue<string>());
        Assert.Equal("اعتبارات شرکتی", audit["details"]!["name"]!.GetValue<string>());

        // a name is needed, and the key stays what it was made with (MODULES.md §0): another one, free or taken, is refused
        var nameless = await w.Admin.PutAsJsonAsync($"/api/workspaces/{s.Id}", new { key = s.Key, name = " " });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nameless.StatusCode);
        Assert.NotNull((await FormsKit.ErrorBody(nameless))["errors"]!["name"]);
        var other = await NewSpace(w, "settings");
        foreach (var key in new[] { other.Key, "renamed_" + s.Tag })
        {
            var rekeyed = await w.Admin.PutAsJsonAsync($"/api/workspaces/{s.Id}", new { key, name = "دیگر" });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, rekeyed.StatusCode);
            Assert.NotNull((await FormsKit.ErrorBody(rekeyed))["errors"]!["key"]);
        }
        var kept = await w.Admin.GetJson($"/api/workspaces/{s.Id}");
        Assert.Equal((s.Key, "اعتبارات شرکتی"), (kept["key"]!.GetValue<string>(), kept["name"]!.GetValue<string>()));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'workspace.updated' and object_id = @id", new { id = s.Id.ToString() }));
        // the settings need not send the key at all
        await w.Admin.PutJson($"/api/workspaces/{s.Id}", new { name = "اعتبارات شرکت‌ها" });
        kept = await w.Admin.GetJson($"/api/workspaces/{s.Id}");
        Assert.Equal((s.Key, "اعتبارات شرکت‌ها"), (kept["key"]!.GetValue<string>(), kept["name"]!.GetValue<string>()));
    }

    // ------------------------------------------------------------------------------------------ archive

    [DbFact]
    public async Task AnArchivedWorkspaceLeavesTheListsKeepsItsDataReadableAndRefusesEveryWriteUntilRestored()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "frozen");
        var open = await NewSpace(w, "open");
        var form = await FormsKit.Form(w.Admin, s.Id, "frozen_" + s.Tag, Schema);
        var outside = await FormsKit.Form(w.Admin, open.Id, "open_" + open.Tag, Schema);
        var record = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت آلفا", amount = 1_000_000 });
        var there = await AutomationWorld.Record(w.Clerk, outside, new { customer = "شرکت بتا" });
        var comment = Guid.Parse((await w.Clerk.PostJson($"/api/forms/{form}/records/{record}/comments", new { body = "پیش از بایگانی" }))["id"]!.GetValue<string>());
        var link = Guid.Parse((await w.Clerk.PostJson($"/api/forms/{form}/records/{record}/links", new { kind = "relates", targetId = there }))["id"]!.GetValue<string>());
        var scan = await FormsKit.Upload(w.Clerk, "scan.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 نمونه"), "application/pdf");
        await w.Clerk.PostJson($"/api/forms/{form}/records/{record}/attachments", new { blobIds = new[] { scan } });
        var attachment = (await w.Clerk.GetJson($"/api/forms/{form}/records/{record}/attachments")).AsArray().Single()!["id"]!.GetValue<string>();
        var process = await Process(w, s.Id, "frozenp_" + s.Tag, Review(w));
        var decisionKey = "frozend_" + s.Tag;
        var decision = Guid.Parse((await w.Designer.PostJson("/api/decisions", new
        {
            workspaceId = s.Id, key = decisionKey, name = "جدول " + s.Tag, definition = DmnTests.AuthorityMatrix().ToJson(),
        }))["id"]!.GetValue<string>());
        var version = (await w.Clerk.GetJson($"/api/forms/{form}/records/{record}"))["record"]!["version"]!.GetValue<int>();
        Assert.Contains(form.ToString(), Ids((await w.Clerk.GetJson("/api/forms/mine"))["forms"]));

        // only a manager of the workspace archives it
        Assert.Equal(HttpStatusCode.Forbidden, (await Archive(w.Designer, s.Id)).StatusCode);
        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'workspace.archived' and object_id = @id and workspace_id = @ws",
            new { id = s.Id.ToString(), ws = s.Id }));

        // it leaves the lists: workspaces (but «بایگانی‌شده»), forms, «فرم‌های من», processes, what may be started, decision tables
        Assert.DoesNotContain(s.Id.ToString(), Ids(await w.Clerk.GetJson("/api/workspaces")));
        var shelved = (await w.Clerk.GetJson("/api/workspaces?archived=true")).AsArray().Single(x => x!["id"]!.GetValue<string>() == s.Id.ToString())!;
        Assert.NotNull(shelved["archivedAt"]);
        Assert.DoesNotContain(form.ToString(), Ids(await w.Clerk.GetJson("/api/forms")));
        var mine = await w.Clerk.GetJson("/api/forms/mine");
        Assert.DoesNotContain(form.ToString(), Ids(mine["forms"]));
        Assert.DoesNotContain(record.ToString(), Ids(mine["recent"]));
        Assert.DoesNotContain(process.ToString(), Ids(await w.Clerk.GetJson("/api/processes")));
        Assert.DoesNotContain(process.ToString(), Ids(await w.Clerk.GetJson("/api/processes/startable")));
        Assert.DoesNotContain(decision.ToString(), Ids(await w.Designer.GetJson("/api/decisions")));
        // … but opened from the archive what it holds is there to read, read-only
        Assert.Contains(form.ToString(), Ids(await w.Clerk.GetJson($"/api/forms?workspaceId={s.Id}")));
        Assert.Contains(process.ToString(), Ids(await w.Clerk.GetJson($"/api/processes?workspaceId={s.Id}")));
        var page = await w.Clerk.GetJson($"/api/forms/{form}/records/{record}");
        Assert.Equal("شرکت آلفا", page["record"]!["data"]!["customer"]!.GetValue<string>());
        Assert.True(page["form"]!["archived"]!.GetValue<bool>());
        foreach (var action in new[] { "edit", "delete", "comment", "attach" }) Assert.False(page["permissions"]![action]!.GetValue<bool>(), action);
        Assert.False((await w.Clerk.GetJson($"/api/forms/{form}/records/{record}/links"))["canEdit"]!.GetValue<bool>());
        Assert.Single((await w.Clerk.GetJson($"/api/forms/{form}/records/{record}/comments")).AsArray());

        // every write is refused
        await Frozen(FormsKit.TryCreate(w.Clerk, form, new { customer = "شرکت گاما" }), s, "new record");
        await Frozen(w.Clerk.PutAsJsonAsync($"/api/forms/{form}/records/{record}", new { data = new { customer = "تغییر" }, version }), s, "save");
        await Frozen(w.Clerk.PatchAsJsonAsync($"/api/forms/{form}/records/{record}", new { set = new { amount = 2_000_000 }, expectedVersion = version }), s, "board move");
        await Frozen(w.Clerk.DeleteAsync($"/api/forms/{form}/records/{record}"), s, "delete");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{form}/records/bulk", new { action = "delete", records = new[] { new { id = record, version } } }), s,
            "bulk change");
        Assert.Equal(0, await app.Count("select count(*) from forms.bulk_ops where form_id = @form", new { form }));
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{form}/records/{record}/comments", new { body = "پس از بایگانی" }), s, "comment");
        await Frozen(w.Clerk.DeleteAsync($"/api/forms/{form}/records/{record}/comments/{comment}"), s, "comment removal");
        await Frozen(w.Clerk.PutAsJsonAsync($"/api/forms/{form}/records/{record}/comments/{comment}", new { body = "ویرایش پس از بایگانی" }), s, "comment edit");
        var late = await FormsKit.Upload(w.Clerk, "late.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 دیر"), "application/pdf");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{form}/records/{record}/attachments", new { blobIds = new[] { late } }), s, "attachment");
        await Frozen(w.Clerk.DeleteAsync($"/api/forms/{form}/records/{record}/attachments/{attachment}"), s, "attachment removal");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{outside}/records/{there}/links", new { kind = "blocks", targetId = record }), s, "link from outside");
        await Frozen(w.Clerk.DeleteAsync($"/api/forms/{outside}/records/{there}/links/{link}"), s, "link removal from outside");
        var csv = await FormsKit.Upload(w.Clerk, "loans.csv", Encoding.UTF8.GetBytes("مشتری,مبلغ\nشرکت دلتا,5000\n"), "text/csv");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{form}/import/preview", new { blobId = csv }), s, "import preview");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/forms/{form}/import", new { blobId = csv, commit = true, skipInvalid = true }), s, "import");
        await Frozen(w.Designer.PostAsJsonAsync($"/api/forms/{form}/publish", new { note = "نسخهٔ تازه" }), s, "form publish");
        await Frozen(w.Designer.PostAsJsonAsync("/api/forms", new { workspaceId = s.Id, key = "late_" + s.Tag, title = "دیر" }), s, "new form");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/processes/{process}/start", new { data = new { } }), s, "process start");
        await Frozen(w.Designer.PostAsJsonAsync($"/api/processes/{process}/publish", new { xml = Review(w), note = "دوباره" }), s, "process publish");
        await Frozen(w.Designer.DeleteAsync($"/api/decisions/{decision}"), s, "decision removal");
        await Frozen(w.Designer.PutAsJsonAsync($"/api/decisions/{decision}", new
        {
            key = decisionKey, name = "جدول " + s.Tag, definition = DmnTests.AuthorityMatrix().ToJson(),
        }), s, "decision draft");
        await Frozen(w.Designer.PostAsJsonAsync($"/api/decisions/{decision}/publish", new { }), s, "decision publish");
        await Frozen(w.Designer.DeleteAsync($"/api/decisions/{decision}/draft"), s, "decision draft removal");
        // nothing was written
        Assert.Equal(1, await app.Count("select count(*) from forms.records where form_id = @form", new { form }));
        Assert.Equal(version, (await app.RecordMeta(record)).Version);
        Assert.Equal(1, await app.Count("select count(*) from forms.record_comments where record_id = @record and deleted_at is null", new { record }));
        Assert.Equal(0, await app.Count("select count(*) from forms.comment_edits where comment_id = @comment", new { comment }));
        Assert.Equal(1, await app.Count("select count(*) from forms.record_attachments where record_id = @record and removed_at is null", new { record }));
        Assert.Equal(1, await app.Count("select count(*) from forms.record_links where id = @link and removed_at is null", new { link }));
        Assert.Equal(0, await Cases(process));
        Assert.Equal(1, await app.Count("select count(*) from bpm.process_versions where process_id = @process", new { process }));
        Assert.Equal(1, await app.Count("select count(*) from bpm.decisions where id = @decision and deleted_at is null", new { decision }));

        // restored, it is back in the lists and takes writes again
        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'workspace.restored' and object_id = @id", new { id = s.Id.ToString() }));
        Assert.Contains(s.Id.ToString(), Ids(await w.Clerk.GetJson("/api/workspaces")));
        Assert.Contains(form.ToString(), Ids((await w.Clerk.GetJson("/api/forms/mine"))["forms"]));
        Assert.True((await w.Clerk.GetJson($"/api/forms/{form}/records/{record}"))["permissions"]!["edit"]!.GetValue<bool>());
        await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت گاما" });
        await AutomationWorld.Comment(w.Clerk, form, record, "پس از بازگردانی");
        await w.Clerk.PostJson($"/api/processes/{process}/start", new { data = new { } });
        Assert.Equal(1, await Cases(process));
    }

    /// <summary>The document libraries of an archived workspace are frozen with it: nothing is uploaded, versioned,
    /// locked or unlocked, published, renamed, moved, summarised, deleted, restored or purged in them, their folders and
    /// settings stay and no library is made in it — refused with 409 workspace_archived (a file of an upload from
    /// /api/files names the refusal on its line) — while their documents stay readable at their address and in the
    /// workspace's own list; the global list of libraries leaves them out, and permissions stay open.</summary>
    [DbFact]
    public async Task AnArchivedWorkspacesLibrariesKeepTheirDocumentsReadableAndRefuseEveryWriteUntilRestored()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "shelf");
        var libName = "کتابخانهٔ shelf-" + s.Tag;
        var lib = await DocsApi.Library(w.Admin, s.Id, "shelf-" + s.Tag);
        var folder = (await w.Clerk.PostJson($"/api/libraries/{lib}/folders", new { name = "قراردادها" }))["id"]!.GetValue<Guid>();
        var doc = await DocsApi.UploadId(w.Clerk, lib, "contract.txt", "متن قرارداد", folder);
        (await DocsApi.NewVersion(w.Clerk, doc, "contract.txt", TestFiles.Utf8("متن دوم قرارداد"))).EnsureSuccessStatusCode();
        var current = await DocsApi.CurrentVersion(w.Admin, doc);
        var old = (await w.Admin.GetJson($"/api/documents/{doc}/versions")).AsArray()
            .Single(v => !v!["isCurrent"]!.GetValue<bool>())!["id"]!.GetValue<Guid>();
        var locked = await DocsApi.UploadId(w.Clerk, lib, "note.txt", "یادداشت");
        (await w.Clerk.PostAsync($"/api/documents/{locked}/checkout", null)).EnsureSuccessStatusCode();
        var binned = await DocsApi.UploadId(w.Admin, lib, "old.txt", "کهنه");
        (await w.Admin.DeleteAsync($"/api/documents/{binned}")).EnsureSuccessStatusCode();
        var blob = await FormsKit.Upload(w.Clerk, "late.txt", TestFiles.Utf8("دیر رسید"), "text/plain");
        var bin = new { items = new[] { new { type = "document", id = binned } } };
        // the workspace's bin, the second stage: a document the library's bin emptied, and a deleted library
        var emptied = await DocsApi.UploadId(w.Admin, lib, "older.txt", "کهنه‌تر");
        (await w.Admin.DeleteAsync($"/api/documents/{emptied}")).EnsureSuccessStatusCode();
        var emptiedItem = new { items = new[] { new { type = "document", id = emptied } } };
        (await w.Admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", emptiedItem)).EnsureSuccessStatusCode();
        var gone = await DocsApi.Library(w.Admin, s.Id, "gone-" + s.Tag);
        (await w.Admin.DeleteAsync($"/api/libraries/{gone}?confirm=" + Uri.EscapeDataString("کتابخانهٔ gone-" + s.Tag))).EnsureSuccessStatusCode();
        var goneItem = new { items = new[] { new { type = "library", id = gone } } };

        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();

        // readable at their address and in the workspace's own list; the global list leaves them out
        Assert.Contains(lib.ToString(), Ids(await w.Clerk.GetJson($"/api/libraries?workspaceId={s.Id}")));
        Assert.DoesNotContain(lib.ToString(), Ids(await w.Clerk.GetJson("/api/libraries")));
        Assert.Equal("contract.txt", (await w.Clerk.GetJson($"/api/documents/{doc}"))["name"]!.GetValue<string>());
        Assert.Contains(doc.ToString(), Ids((await w.Clerk.GetJson($"/api/documents?libraryId={lib}&recursive=true"))["items"]));
        (await w.Admin.GetAsync($"/api/documents/{doc}/download")).EnsureSuccessStatusCode();
        Assert.Single((await w.Admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray());
        // … and their pages offer nothing that would change them: the rights that write are left out, permissions stay
        static List<string> Rights(JsonNode? n) => n!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        static bool Writes(string code) => Raval.Modules.Documents.DocAccess.WriteCodes.Contains(code);
        var libJson = await w.Admin.GetJson($"/api/libraries/{lib}");
        Assert.True(libJson["workspaceArchived"]!.GetValue<bool>());
        Assert.Contains("manage_permissions", Rights(libJson["permissions"]));
        Assert.DoesNotContain(Rights(libJson["permissions"]), Writes);
        var listed = (await w.Admin.GetJson($"/api/libraries?workspaceId={s.Id}")).AsArray().Single(x => x!["id"]!.GetValue<Guid>() == lib)!;
        Assert.DoesNotContain(Rights(listed["permissions"]), Writes);
        var docJson = await w.Clerk.GetJson($"/api/documents/{doc}");
        Assert.True(docJson["library"]!["workspaceArchived"]!.GetValue<bool>());
        Assert.Contains("view", Rights(docJson["permissions"]));
        Assert.DoesNotContain(Rights(docJson["permissions"]), Writes);
        var row = (await w.Clerk.GetJson($"/api/documents?libraryId={lib}&recursive=true"))["items"]!.AsArray().Single(x => x!["id"]!.GetValue<Guid>() == doc)!;
        Assert.DoesNotContain(Rights(row["permissions"]), Writes);

        // every write is refused
        await Frozen(DocsApi.UploadRaw(w.Clerk, lib, "late.txt", TestFiles.Utf8("دیر رسید"), folder), s, "upload");
        await Frozen(DocsApi.UploadRaw(w.Clerk, lib, "late.zip", TestFiles.Utf8("PK"), path: "upload-zip"), s, "zip upload");
        var fromFiles = (await (await w.Clerk.PostAsJsonAsync("/api/documents", new { libraryId = lib, blobIds = new[] { blob } })).Json()).AsArray().Single()!;
        Assert.Equal("error", fromFiles["outcome"]!.GetValue<string>());
        Assert.Contains($"«{s.Name}»", fromFiles["error"]!.GetValue<string>());
        await Frozen(DocsApi.NewVersion(w.Clerk, doc, "contract.txt", TestFiles.Utf8("متن سوم")), s, "new version");
        await Frozen(w.Clerk.PutAsJsonAsync($"/api/documents/{doc}", new { name = "renamed" }), s, "rename");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/documents/{doc}/move", new { folderId = (Guid?)null }), s, "move");
        await Frozen(w.Clerk.PostAsync($"/api/documents/{doc}/checkout", null), s, "check-out");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/documents/{locked}/checkin", new { comment = "تمام" }), s, "check-in");
        await Frozen(w.Clerk.PostAsync($"/api/documents/{locked}/discard-checkout", null), s, "lock release");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/documents/{doc}/submit", new { versionId = current }), s, "submit");
        await Frozen(w.Admin.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = current }), s, "approve");
        await Frozen(w.Admin.PostAsync($"/api/documents/{doc}/versions/{old}/restore", null), s, "version restore");
        await Frozen(w.Admin.DeleteAsync($"/api/documents/{doc}/versions/{old}"), s, "version removal");
        await Frozen(w.Clerk.PostAsync($"/api/documents/{doc}/summarize", null), s, "summary");
        await Frozen(w.Clerk.DeleteAsync($"/api/documents/{doc}"), s, "delete");
        await Frozen(w.Clerk.PostAsJsonAsync($"/api/libraries/{lib}/folders", new { name = "تازه" }), s, "new folder");
        await Frozen(w.Clerk.PutAsJsonAsync($"/api/libraries/{lib}/folders/{folder}", new { name = "نام تازه" }), s, "folder rename");
        await Frozen(w.Admin.DeleteAsync($"/api/libraries/{lib}/folders/{folder}"), s, "folder removal");
        await Frozen(w.Admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", bin), s, "restore from the recycle bin");
        await Frozen(w.Admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", bin), s, "purge");
        await Frozen(w.Admin.PutAsJsonAsync($"/api/libraries/{lib}", new { name = "کتابخانهٔ دیگر" }), s, "library settings");
        await Frozen(w.Admin.DeleteAsync($"/api/libraries/{lib}?confirm=" + Uri.EscapeDataString(libName)), s, "library removal");
        await Frozen(w.Admin.DeleteAsync($"/api/libraries/{lib}"), s, "library removal without its name");
        await Frozen(w.Admin.PostAsJsonAsync("/api/libraries/recycle-bin/restore", emptiedItem), s, "restore from the workspace's bin");
        await Frozen(w.Admin.PostAsJsonAsync("/api/libraries/recycle-bin/purge", emptiedItem), s, "purge from the workspace's bin");
        await Frozen(w.Admin.PostAsJsonAsync("/api/libraries/recycle-bin/restore", goneItem), s, "restore of a deleted library");
        await Frozen(w.Admin.PostAsJsonAsync("/api/libraries/recycle-bin/purge", goneItem), s, "purge of a deleted library");
        await Frozen(w.Admin.PostAsJsonAsync("/api/libraries", new { workspaceId = s.Id, key = "late-" + s.Tag, name = "دیر" }), s, "new library");
        // … what is the reader's own, permissions, stays open
        (await w.Admin.PostAsync($"/api/documents/{doc}/securable", null)).EnsureSuccessStatusCode();
        // nothing was written
        Assert.Equal(2, await app.Count("select count(*) from docs.document_versions where document_id = @doc", new { doc }));
        Assert.Equal(1, await app.Count("""
            select count(*) from docs.documents
            where id = @doc and name = 'contract.txt' and folder_id = @folder and deleted_at is null and checked_out_by is null and current_version_id = @current
            """, new { doc, folder, current }));
        Assert.Equal(1, await app.Count("select count(*) from docs.documents where id = @locked and checked_out_by = @clerk", new { locked, clerk = w.ClerkId }));
        Assert.Equal(1, await app.Count("select count(*) from docs.documents where id = @binned and deleted_at is not null", new { binned }));
        Assert.Equal(0, await app.Count("select count(*) from docs.documents where library_id = @lib and name = 'late.txt'", new { lib }));
        Assert.Equal(1, await app.Count("select count(*) from docs.folders where library_id = @lib", new { lib }));
        Assert.Equal(1, await app.Count("select count(*) from docs.folders where id = @folder and name = 'قراردادها' and deleted_at is null", new { folder }));
        Assert.Equal(2, await app.Count("select count(*) from docs.libraries where workspace_id = @ws", new { ws = s.Id }));
        Assert.Equal(1, await app.Count("select count(*) from docs.documents where id = @emptied and deleted_at is not null and purged_at is not null", new { emptied }));
        Assert.Equal(1, await app.Count("select count(*) from docs.libraries where id = @gone and deleted_at is not null and purge_requested_at is null", new { gone }));
        Assert.Equal(0, await app.Count("select count(*) from core.jobs where kind = 'docs.library_purge' and payload->>'libraryId' = @gone", new { gone = gone.ToString() }));
        Assert.Equal(1, await app.Count("select count(*) from docs.libraries where id = @lib and name = @libName and deleted_at is null", new { lib, libName }));
        Assert.Equal(0, await app.Count("select count(*) from core.jobs where kind = 'docs.summarize' and payload->>'documentId' = @doc", new { doc = doc.ToString() }));

        // restored, they take writes again
        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        Assert.Contains(lib.ToString(), Ids(await w.Clerk.GetJson("/api/libraries")));
        Assert.Contains("add", Rights((await w.Admin.GetJson($"/api/libraries/{lib}"))["permissions"]));
        Assert.Contains("edit", Rights((await w.Clerk.GetJson($"/api/documents/{doc}"))["permissions"]));
        await DocsApi.UploadId(w.Clerk, lib, "late.txt", "دیر رسید", folder);
        (await w.Clerk.PutAsJsonAsync($"/api/documents/{doc}", new { name = "renamed" })).EnsureSuccessStatusCode();
        (await w.Clerk.PostAsJsonAsync($"/api/documents/{locked}/checkin", new { comment = "تمام" })).EnsureSuccessStatusCode();
        (await w.Admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", bin)).EnsureSuccessStatusCode();
        Assert.Equal(1, await app.Count("select count(*) from docs.documents where id = @binned and deleted_at is null", new { binned }));
    }

    [DbFact]
    public async Task AWorkspaceIsArchivedOnlyOnceTheCasesOfItsProcessesHaveEnded()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "cases");
        var process = await Process(w, s.Id, "casesp_" + s.Tag, Review(w));
        var started = await w.Admin.PostJson($"/api/processes/{process}/start", new { data = new { } });

        var refused = await Archive(w.Admin, s.Id);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await FormsKit.ErrorBody(refused);
        Assert.Equal("in_use", body["code"]!.GetValue<string>());
        Assert.Contains("۱ پروندهٔ در جریان", body["title"]!.GetValue<string>());
        Assert.Null(await app.Database.Db.Scalar<DateTime?>("select archived_at from core.workspaces where id = @id", new { id = s.Id }));

        await w.Admin.PostJson($"/api/tasks/{started["taskId"]!.GetValue<string>()}/complete", new { data = new { } });
        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();
        // archiving an archived workspace changes nothing (it keeps when it was archived), restoring a restored one neither
        var at = await app.Database.Db.Scalar<DateTime>("select archived_at from core.workspaces where id = @id", new { id = s.Id });
        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();
        Assert.Equal(at, await app.Database.Db.Scalar<DateTime>("select archived_at from core.workspaces where id = @id", new { id = s.Id }));
        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'workspace.archived' and object_id = @id", new { id = s.Id.ToString() }));
        Assert.Equal(1, await app.Count("select count(*) from core.audit_log where action = 'workspace.restored' and object_id = @id", new { id = s.Id.ToString() }));
    }

    /// <summary>A form's key is unique across workspaces, so another workspace's process may show it at a step or save
    /// records in it: archiving waits for those cases too, or they would be left with a step nobody may complete.</summary>
    [DbFact]
    public async Task AWorkspaceIsArchivedOnlyOnceOtherWorkspacesCasesThatWorkWithItsFormsHaveEnded()
    {
        var w = await AutomationWorld.Of(app);
        var forms = await NewSpace(w, "shared");
        var caller = await NewSpace(w, "caller");
        var stepForm = "sharedstep_" + forms.Tag;
        var recordForm = "sharedrec_" + forms.Tag;
        await FormsKit.Form(w.Admin, forms.Id, stepForm, Schema);
        var target = await FormsKit.Form(w.Admin, forms.Id, recordForm, Schema);
        // one case of the other workspace waits at a step that shows the form …
        var fills = await Process(w, caller.Id, "callfill_" + caller.Tag, B.Doc($$"""
            {{B.Start()}}{{B.User("fill", B.UserTask(w.AdminId, new { form = new { key = stepForm } }))}}{{B.End()}}{{B.Flows("start", "fill", "end")}}
            """));
        var fill = (await w.Admin.PostJson($"/api/processes/{fills}/start", new { data = new { } }))["taskId"]!.GetValue<string>();
        // … another one will save a record in the other form once its step without a form is done
        var saves = await Process(w, caller.Id, "callsave_" + caller.Tag, B.Doc($$"""
            {{B.Start()}}{{B.User("review", B.UserTask(w.AdminId))}}{{B.Service("save", new { connector = new { type = "formRecord", formKey = recordForm, mapping = new { customer = "'شرکت بتا'" } } })}}{{B.End()}}{{B.Flows("start", "review", "save", "end")}}
            """));
        var review = (await w.Admin.PostJson($"/api/processes/{saves}/start", new { data = new { } }))["taskId"]!.GetValue<string>();

        var refused = await Archive(w.Admin, forms.Id);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var body = await FormsKit.ErrorBody(refused);
        Assert.Equal("in_use", body["code"]!.GetValue<string>());
        Assert.Contains("۲ پروندهٔ در جریان", body["title"]!.GetValue<string>());
        Assert.Contains("فضاهای کاری دیگر", body["title"]!.GetValue<string>());
        Assert.Null(await app.Database.Db.Scalar<DateTime?>("select archived_at from core.workspaces where id = @id", new { id = forms.Id }));

        // the step is completed into the form's workspace, which is not frozen
        await w.Admin.PostJson($"/api/tasks/{fill}/complete", new { data = new { customer = "شرکت آلفا" } });
        var still = await FormsKit.ErrorBody(await Archive(w.Admin, forms.Id));
        Assert.Contains("۱ پروندهٔ در جریان", still["title"]!.GetValue<string>());
        await w.Admin.PostJson($"/api/tasks/{review}/complete", new { data = new { } });
        Assert.Equal(1, await app.Count("select count(*) from forms.records where form_id = @target and data->>'customer' = 'شرکت بتا'", new { target }));
        (await Archive(w.Admin, forms.Id)).EnsureSuccessStatusCode();
    }

    [DbFact]
    public async Task AnArchivedWorkspacesProcessesStartNoCaseByMessageTimerOrCallAndDoAgainOnceRestored()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "starts");
        var caller = await NewSpace(w, "caller");
        var message = "frozen-msg-" + s.Tag;
        var byMessage = await Process(w, s.Id, "msgp_" + s.Tag, B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:messageEventDefinition messageRef="m1"/></bpmn:startEvent>{{B.User("intake", B.UserTask(w.AdminId))}}{{B.End()}}{{B.Flows("start", "intake", "end")}}
            """, defs: B.Message("m1", message)));
        var byTimer = await Process(w, s.Id, "timerp_" + s.Tag, B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:timerEventDefinition><bpmn:timeCycle>R3/PT1H</bpmn:timeCycle></bpmn:timerEventDefinition></bpmn:startEvent>
            {{B.User("report", B.UserTask(w.AdminId))}}{{B.End()}}{{B.Flows("start", "report", "end")}}
            """));
        var calledKey = "calledp_" + s.Tag;
        var called = await Process(w, s.Id, calledKey, Review(w));
        var parent = await Process(w, caller.Id, "callerp_" + s.Tag, B.Doc($$"""{{B.Start()}}{{B.Call("call", calledKey)}}{{B.End()}}{{B.Flows("start", "call", "end")}}"""));
        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();

        // a message that would start a case finds no process to start
        Assert.Equal(HttpStatusCode.NotFound, (await w.Admin.PostAsJsonAsync("/api/processes/messages", new { name = message })).StatusCode);
        Assert.Equal(0, await Cases(byMessage));
        // a timer start's occurrence passes without a case; the next one stays due, and running the job again changes nothing
        var due = await QueuedTimerStart(byTimer);
        var skipped = await app.WithScope(sp => sp.GetRequiredService<ProcessEngine>().TimerStartJob(due.Id, due.Payload, default));
        Assert.Equal("workspace archived", skipped.Result!["result"]!.GetValue<string>());
        Assert.Equal(0, await Cases(byTimer));
        await app.WithScope(sp => sp.GetRequiredService<ProcessEngine>().TimerStartJob(due.Id, due.Payload, default));
        await app.Database.Db.Exec("update core.jobs set status = 'done' where id = @id", new { id = due.Id });
        var next = await QueuedTimerStart(byTimer);
        Assert.NotEqual(due.Id, next.Id);
        Assert.Equal(1, await app.Count("select count(*) from core.jobs where kind = 'bpm.timer.start' and status = 'queued' and payload->>'processId' = @pid",
            new { pid = byTimer.ToString() }));
        // a process of another workspace calling one of its processes stops at the call with an incident that says why
        var started = await w.Admin.PostJson($"/api/processes/{parent}/start", new { data = new { } });
        var instance = Guid.Parse(started["instanceId"]!.GetValue<string>());
        var incident = await app.Database.Db.Scalar<string>("select error from bpm.incidents where instance_id = @instance and resolved_at is null", new { instance });
        Assert.Contains($"«{s.Name}»", incident);
        Assert.Equal(0, await Cases(called));

        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        Assert.Equal("started", (await w.Admin.PostJson("/api/processes/messages", new { name = message }))["status"]!.GetValue<string>());
        Assert.Equal(1, await Cases(byMessage));
        var occurrence = await app.WithScope(sp => sp.GetRequiredService<ProcessEngine>().TimerStartJob(next.Id, next.Payload, default));
        Assert.NotNull(occurrence.Result!["instanceId"]);
        Assert.Equal(1, await Cases(byTimer));
        var admin = AutomationWorld.Ctx(w.AdminId, "a_admin", admin: true);
        Assert.Equal(1, await app.WithScope(sp => sp.GetRequiredService<ProcessEngine>().RetryIncidents(admin, instance, null, default)));
        Assert.Equal(1, await Cases(called));
    }

    // ------------------------------------------------------------------------------------------ automation

    [DbFact]
    public async Task RulesOfAnArchivedWorkspaceAreSkippedAndRunAgainOnceRestored()
    {
        var w = await AutomationWorld.Of(app);
        var s = await NewSpace(w, "rules");
        var form = await FormsKit.Form(w.Admin, s.Id, "rulesf_" + s.Tag, Schema);
        var onCreate = await Rules.Create(w.Designer, new
        {
            workspaceId = s.Id, formId = form, name = "یادداشت ثبت",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "setField", field = "note", mode = "value", value = "دیده شد" } },
        });
        var daily = await Rules.Create(w.Designer, new
        {
            workspaceId = s.Id, formId = form, name = "یادآوری روزانه",
            trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
            actions = new object[] { new { type = "notify", special = new[] { "owner" }, title = "یادآوری {{customer}}" } },
        });
        Task<long> Notices() => app.Count("select count(*) from core.notifications where user_id = @clerk and kind = 'automation' and link like @prefix",
            new { clerk = w.ClerkId, prefix = $"/forms/{form}/%" });

        // one record's run was queued before the archive, another record's event is read after it
        var queued = await AutomationWorld.Record(w.Clerk, form, new { customer = "پیش از بایگانی" });
        await app.Dispatch();
        var late = await AutomationWorld.Record(w.Clerk, form, new { customer = "هم‌زمان با بایگانی" });
        (await Archive(w.Admin, s.Id)).EnsureSuccessStatusCode();
        await app.Automate();
        var runs = await app.Runs(onCreate);
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(("skipped", SkipCodes.WorkspaceArchived), (r.Status, r.SkipCode)));
        Assert.All(runs, r => Assert.Contains("بایگانی", r.Error));
        Assert.Null((await app.Record(queued))["note"]);
        Assert.Null((await app.Record(late))["note"]);
        // a schedule's occurrence passes: nothing selected, nobody told, the next occurrence set and the reason on the rule
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @daily", new { daily });
        Assert.Equal(0, await app.Schedule());
        var after = await app.Database.Db.One<(DateTime Next, string? Error)>("select next_run_at, last_error from auto.rules where id = @daily", new { daily });
        Assert.True(after.Next > DateTime.UtcNow);
        Assert.Contains("بایگانی", after.Error);
        Assert.Empty(await app.Runs(daily));
        Assert.Equal(0, await Notices());

        (await Archive(w.Admin, s.Id, restore: true)).EnsureSuccessStatusCode();
        var fresh = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از بازگردانی" });
        await app.Automate();
        Assert.Equal("دیده شد", (await app.Record(fresh))["note"]!.GetValue<string>());
        Assert.Equal(2, (await app.Runs(onCreate)).Count(r => r.SkipCode == SkipCodes.WorkspaceArchived)); // the skipped ones stay skipped
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @daily", new { daily });
        Assert.Equal(3, await app.Schedule());
        await app.RunJobs();
        Assert.All(await app.Runs(daily), r => Assert.Equal("ok", r.Status));
        Assert.Equal(3, await Notices());
    }
}
