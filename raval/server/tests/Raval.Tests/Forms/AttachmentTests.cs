using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Files attached to a record without a file field (the record page's «پیوست‌ها»: dropped, chosen or pasted) and to its
/// comments (docs/spec/WORK.md §D): attaching needs EditItems or what writing a comment needs, the file must be the
/// attacher's own upload and pass the blob store's checks under today's settings, removing one is audited and stays in the
/// record's history, watchers hear of both, and records (and internal comments) a person may not read keep their files
/// from them.
/// </summary>
public class AttachmentTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(
        HttpClient Admin, HttpClient Clerk, HttpClient Sub, HttpClient Reader, HttpClient Viewer, HttpClient Outsider,
        Guid ClerkId, Guid SubId, Guid ReaderId, Guid ViewerId, Guid FormId, Guid WorkspaceId);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        await app.CreateUser("at_admin", admin: true, displayName: "سرپرست پیوست‌ها");
        var clerkId = await app.CreateUser("at_clerk", displayName: "کارشناس اعتبارات");
        var subId = await app.CreateUser("at_sub", displayName: "متقاضی تسهیلات");
        var readerId = await app.CreateUser("at_reader", displayName: "خوانندهٔ پرونده‌ها");
        var viewerId = await app.CreateUser("at_view", displayName: "ناظر بی‌نظر");
        await app.CreateUser("at_out", displayName: "همکار بیرونی");
        var admin = await app.Login("at_admin");
        var ws = await FormsKit.Workspace(admin, "attachments");
        var formId = await FormsKit.Form(admin, ws, "at_loans", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true},{"type":"text","key":"branch","label":"شعبه"}],
             "settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sid, clerkId, BuiltinLevels.ContributeLevel.Id);
        // writes requests and reads only its own: the person who submitted a record
        await FormsKit.Grant(admin, sid, subId, BuiltinLevels.Submit.Id);
        // reads and comments
        await FormsKit.Grant(admin, sid, readerId, BuiltinLevels.ReadLevel.Id);
        // reads every record, may neither comment nor edit
        await FormsKit.Grant(admin, sid, viewerId, BuiltinLevels.ViewOnly.Id);
        var s = new Setup(admin, await app.Login("at_clerk"), await app.Login("at_sub"), await app.Login("at_reader"), await app.Login("at_view"),
            await app.Login("at_out"), clerkId, subId, readerId, viewerId, formId, ws);
        Setups[app] = s;
        return s;
    }

    private static string Url(Setup s, string rid, string tail = "") => $"/api/forms/{s.FormId}/records/{rid}{tail}";

    /// <summary>A request the submitter wrote (they own it and watch it), its creation already announced.</summary>
    private async Task<string> Request(Setup s, string customer, HttpClient? by = null)
    {
        var id = (await FormsKit.Create(by ?? s.Sub, s.FormId, new { customer }))["id"]!.GetValue<string>();
        await SendDue();
        return id;
    }

    private static Task<Guid> Upload(HttpClient c, string name, string text = "%PDF-1.4 نمونه", string type = "application/pdf") =>
        FormsKit.Upload(c, name, System.Text.Encoding.UTF8.GetBytes(text), type);

    private static Task<HttpResponseMessage> Attach(HttpClient c, Setup s, string rid, params Guid[] blobIds) =>
        c.PostAsJsonAsync(Url(s, rid, "/attachments"), new { blobIds });

    private static Task<JsonNode> Attachments(HttpClient c, Setup s, string rid) => c.GetJson(Url(s, rid, "/attachments"));

    private static string[] Names(JsonNode list) => list.AsArray().Select(a => a!["name"]!.GetValue<string>()).ToArray();

    private static JsonNode Named(JsonNode list, string name) => list.AsArray().Single(a => a!["name"]!.GetValue<string>() == name)!;

    private static async Task<string> Title(HttpResponseMessage r) => (await FormsKit.ErrorBody(r))["title"]!.GetValue<string>();

    private async Task<int> File(HttpClient c, Guid blobId)
    {
        using var r = await c.GetAsync($"/api/files/{blobId}");
        return (int)r.StatusCode;
    }

    /// <summary>What the watcher job does, with the clock past the debounce.</summary>
    private async Task SendDue()
    {
        using var scope = app.Services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        await app.Services.GetRequiredService<Collaboration>().SendDue(notifier, DateTime.UtcNow + Collaboration.Debounce + TimeSpan.FromSeconds(5));
        await notifier.Flush();
    }

    private async Task<List<(string Title, string Body)>> Notes(Guid userId, string recordId) =>
        (await app.Database.Db.Query<(string Title, string Body)>("""
            select title, coalesce(body, '') from core.notifications where user_id = @userId and kind = 'forms.watch' and data->>'recordId' = @recordId order by created_at, id
            """, new { userId, recordId })).ToList();

    private async Task<string[]> Audited(string action, string recordId, string detail) =>
        (await app.Database.Db.Query<string>("select details->>@detail from core.audit_log where action = @action and object_id = @recordId order by id",
            new { action, recordId, detail })).ToArray();

    // a file name with Latin letters inside a Persian line of a notification reads in its own direction (FSI … PDI)
    private static string Q(string name) => "«" + (char)0x2068 + name + (char)0x2069 + "»";

    // ------------------------------------------------------------------ attaching

    [DbFact]
    public async Task AttachingNeedsEditItemsOrWhatACommentNeeds()
    {
        var s = await Init();
        var rid = await Request(s, "وام خرید مسکن");
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });

        // the submitter adds a scanned letter to their own request (they may comment on it), the clerk a screenshot
        var scan = await Upload(s.Sub, "نامهٔ ضمانت.pdf");
        var attached = await (await Attach(s.Sub, s, rid, scan)).Json();
        Assert.Equal(1, attached["attached"]!.GetValue<int>());
        var shot = await Upload(s.Clerk, "screenshot.png", "png", "image/png");
        Assert.Equal(200, await Attach(s.Clerk, s, rid, shot).Status());

        // someone who reads the record but may neither comment on it nor edit it may not; someone who may not read it does
        // not find it
        var r = await Attach(s.Viewer, s, rid, await Upload(s.Viewer, "نظر ناظر.pdf"));
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("اجازهٔ پیوست فایل به این رکورد را ندارید.", await Title(r));
        Assert.Equal(404, await Attach(s.Outsider, s, rid, await Upload(s.Outsider, "بیرونی.pdf")).Status());
        // a file is attached by the person who uploaded it: no one attaches another's upload, nor one that does not exist
        r = await Attach(s.Reader, s, rid, scan);
        Assert.Equal(400, (int)r.StatusCode);
        Assert.Equal("فایل پیدا نشد؛ دوباره بارگذاری کنید.", await Title(r));
        Assert.Equal(400, await Attach(s.Reader, s, rid, Guid.CreateVersion7()).Status());
        // the same file twice is one attachment
        Assert.Equal(0, (await (await Attach(s.Clerk, s, rid, shot)).Json())["attached"]!.GetValue<int>());

        // every reader of the record sees its files and who added them; each may remove their own, the clerk (EditItems) any
        var seen = await Attachments(s.Viewer, s, rid);
        Assert.Equal(["نامهٔ ضمانت.pdf", "screenshot.png"], Names(seen));
        Assert.Equal("متقاضی تسهیلات", Named(seen, "نامهٔ ضمانت.pdf")["addedByName"]!.GetValue<string>());
        Assert.Equal("image/png", Named(seen, "screenshot.png")["contentType"]!.GetValue<string>());
        Assert.All(seen.AsArray(), a => Assert.False(a!["canRemove"]!.GetValue<bool>()));
        var mine = await Attachments(s.Sub, s, rid);
        Assert.True(Named(mine, "نامهٔ ضمانت.pdf")["canRemove"]!.GetValue<bool>());
        Assert.False(Named(mine, "screenshot.png")["canRemove"]!.GetValue<bool>());
        Assert.All((await Attachments(s.Clerk, s, rid)).AsArray(), a => Assert.True(a!["canRemove"]!.GetValue<bool>()));
        // the record page says who may attach
        Assert.True((await s.Sub.GetJson(Url(s, rid)))["permissions"]!["attach"]!.GetValue<bool>());
        Assert.False((await s.Viewer.GetJson(Url(s, rid)))["permissions"]!["attach"]!.GetValue<bool>());

        // the files are served to the record's readers only
        Assert.Equal(200, await File(s.Viewer, shot));
        Assert.Equal(200, await File(s.Reader, scan));
        Assert.Equal(403, await File(s.Outsider, shot));

        // each attaching is a row of the record's history and of the audit
        var history = (await s.Admin.GetJson(Url(s, rid, "/history"))).AsArray();
        var latest = history[0]!;
        Assert.Equal("attach", latest["action"]!.GetValue<string>());
        Assert.Equal("کارشناس اعتبارات", latest["changedByName"]!.GetValue<string>());
        var change = latest["changes"]![RecordStore.AttachmentsKey]!;
        Assert.Equal("پیوست‌ها", change["label"]!.GetValue<string>());
        Assert.Equal("files", change["type"]!.GetValue<string>());
        Assert.Equal("screenshot.png", change["to"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(["نامهٔ ضمانت.pdf", "screenshot.png"], (await Audited("record.attachment_added", rid, "files")).Select(f => JsonNode.Parse(f)![0]!.GetValue<string>()).ToArray());

        // watchers hear of others' files: the reader of both, the submitter of the clerk's only
        await SendDue();
        var told = Assert.Single(await Notes(s.ReaderId, rid));
        Assert.Equal("۲ تغییر در «وام خرید مسکن»", told.Title);
        Assert.Equal($"متقاضی تسهیلات {Q("نامهٔ ضمانت.pdf")} را پیوست کرد.\nکارشناس اعتبارات {Q("screenshot.png")} را پیوست کرد.", told.Body);
        var owner = Assert.Single(await Notes(s.SubId, rid));
        Assert.Equal("پیوست تازه در «وام خرید مسکن»", owner.Title);
        Assert.Equal($"کارشناس اعتبارات {Q("screenshot.png")} را پیوست کرد.", owner.Body);
    }

    [DbFact]
    public async Task ACommentRightForSomeRecordsIsNoneOnTheOthers()
    {
        var s = await Init();
        var sid = await FormsKit.SecurableOf(s.Admin, s.FormId);
        // a branch employee views every request, and reads and comments on those of their own branch only (Read: a row filter)
        var branchId = await app.CreateUser("at_branch", displayName: "کارمند شعبهٔ شمال");
        await FormsKit.Grant(s.Admin, sid, branchId, BuiltinLevels.ViewOnly.Id);
        await FormsKit.Grant(s.Admin, sid, branchId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"شمال"}""");
        var branch = await app.Login("at_branch");
        var north = (await FormsKit.Create(s.Clerk, s.FormId, new { customer = "مشتری شمال", branch = "شمال" }))["id"]!.GetValue<string>();
        var south = (await FormsKit.Create(s.Clerk, s.FormId, new { customer = "مشتری جنوب", branch = "جنوب" }))["id"]!.GetValue<string>();

        // their branch's request: they comment (with a file), attach, remove their own file, are suggested colleagues
        var permissions = (await branch.GetJson(Url(s, north)))["permissions"]!;
        Assert.True(permissions["comment"]!.GetValue<bool>());
        Assert.True(permissions["attach"]!.GetValue<bool>());
        Assert.Equal(200, await Attach(branch, s, north, await Upload(branch, "مدارک شمال.pdf")).Status());
        var cid = (await branch.PostJson(Url(s, north, "/comments"), new { body = "مدارک کامل است", attachments = new[] { await Upload(branch, "رسید.pdf") } }))["id"]!.GetValue<string>();
        Assert.True(Named(await Attachments(branch, s, north), "مدارک شمال.pdf")["canRemove"]!.GetValue<bool>());
        Assert.Equal(200, await branch.GetAsync(Url(s, north, "/mentions?q=")).Status());
        Assert.Equal(200, await branch.GetAsync(Url(s, north, "/mention-groups?q=")).Status());

        // another branch's request, which they only view: nothing is written, and the page offers nothing
        permissions = (await branch.GetJson(Url(s, south)))["permissions"]!;
        Assert.False(permissions["edit"]!.GetValue<bool>());
        Assert.False(permissions["comment"]!.GetValue<bool>());
        Assert.False(permissions["attach"]!.GetValue<bool>());
        var r = await Attach(branch, s, south, await Upload(branch, "مدارک جنوب.pdf"));
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("اجازهٔ پیوست فایل به این رکورد را ندارید.", await Title(r));
        r = await branch.PostAsJsonAsync(Url(s, south, "/comments"), new { body = "نظر بیرون از شعبه" });
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("اجازهٔ نوشتن نظر را ندارید.", await Title(r));
        Assert.Equal(403, await branch.PostAsJsonAsync(Url(s, south, "/comments"), new { body = "", attachments = new[] { await Upload(branch, "تصویر.png", "png", "image/png") } }).Status());
        Assert.Equal(403, await branch.GetAsync(Url(s, south, "/mentions?q=")).Status());
        Assert.Equal(403, await branch.GetAsync(Url(s, south, "/mention-groups?q=")).Status());
        Assert.Empty((await Attachments(s.Clerk, s, south)).AsArray());
        Assert.Empty((await s.Clerk.GetJson(Url(s, south, "/comments"))).AsArray());

        // the north request moves to the south: what they wrote stays, but they no longer change their comment nor remove
        // their file
        Assert.Equal(200, await s.Clerk.PutAsJsonAsync(Url(s, north), new { data = new { customer = "مشتری شمال", branch = "جنوب" }, version = 1 }).Status());
        Assert.False((await branch.GetJson(Url(s, north)))["permissions"]!["comment"]!.GetValue<bool>());
        Assert.Equal(403, await branch.PutAsJsonAsync(Url(s, north, $"/comments/{cid}"), new { body = "مدارک کامل نیست" }).Status());
        var theirs = Named(await Attachments(branch, s, north), "مدارک شمال.pdf");
        Assert.False(theirs["canRemove"]!.GetValue<bool>());
        Assert.Equal(403, await branch.DeleteAsync(Url(s, north, $"/attachments/{theirs["id"]!.GetValue<string>()}")).Status());
        Assert.Equal(["مدارک شمال.pdf", "رسید.pdf"], Names(await Attachments(s.Clerk, s, north)));

        // a rule its author writes comments with comments only where the author may: Comment on that record, row filters and all
        var levels = (await s.Admin.PostJson("/api/permission-levels", new { code = "at_rules_only", name = "طراحی قاعده بدون نظر (آزمون)", permissions = new[] { "browse", "manage_lists" } }))["id"]!;
        var designerId = await app.CreateUser("at_rules", displayName: "طراح قاعده‌های شعبه");
        await FormsKit.Grant(s.Admin, sid, designerId, Guid.Parse(levels.GetValue<string>()));
        await FormsKit.Grant(s.Admin, sid, designerId, BuiltinLevels.ViewOnly.Id);
        await FormsKit.Grant(s.Admin, sid, designerId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"شمال"}""");
        var designer = await app.Login("at_rules");
        var northAgain = (await FormsKit.Create(s.Clerk, s.FormId, new { customer = "مشتری دیگر شمال", branch = "شمال" }))["id"]!.GetValue<string>();
        var rule = new
        {
            workspaceId = s.WorkspaceId, formId = s.FormId, name = "یادآوری مدارک",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "مدارک را بفرستید" } },
        };
        var dry = await designer.PostJson("/api/automation/dry-run", new { rule, recordId = northAgain });
        Assert.True(dry["valid"]!.GetValue<bool>());
        Assert.Null(dry["error"]);
        dry = await designer.PostJson("/api/automation/dry-run", new { rule, recordId = south });
        Assert.Equal("با این خطا هیچ تغییری ذخیره نمی‌شد: نویسندهٔ قاعده اجازهٔ نوشتن نظر روی این رکورد را ندارد.", dry["error"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ removing

    [DbFact]
    public async Task RemovingAFileIsAuditedAndStaysInTheHistory()
    {
        var s = await Init();
        var rid = await Request(s, "وام سرمایه در گردش");
        // the viewer may not read the history: they are told how the files now stand
        await s.Viewer.PostJson(Url(s, rid, "/watch"), new { });
        var balance = await Upload(s.Sub, "ترازنامه.pdf");
        var visit = await Upload(s.Clerk, "گزارش بازدید.pdf");
        var note = await Upload(s.Reader, "یادداشت.txt", "یادداشت", "text/plain");
        foreach (var (c, f) in new[] { (s.Sub, balance), (s.Clerk, visit), (s.Reader, note) })
            Assert.Equal(200, await Attach(c, s, rid, f).Status());
        await SendDue();
        Assert.Equal($"پیوست تازه: {Q("ترازنامه.pdf")}، {Q("گزارش بازدید.pdf")}، {Q("یادداشت.txt")}", Assert.Single(await Notes(s.ViewerId, rid)).Body);

        var ids = (await Attachments(s.Admin, s, rid)).AsArray().ToDictionary(a => a!["name"]!.GetValue<string>(), a => a!["id"]!.GetValue<string>());
        // a reader removes their own file and no one else's; the submitter likewise; the clerk, who may edit the record, any
        var r = await s.Reader.DeleteAsync(Url(s, rid, $"/attachments/{ids["ترازنامه.pdf"]}"));
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("فقط کسی که فایل را پیوست کرده یا ویرایشگر رکورد می‌تواند آن را بردارد.", await Title(r));
        Assert.Equal(200, (int)(await s.Reader.DeleteAsync(Url(s, rid, $"/attachments/{ids["یادداشت.txt"]}"))).StatusCode);
        Assert.Equal(403, (int)(await s.Sub.DeleteAsync(Url(s, rid, $"/attachments/{ids["گزارش بازدید.pdf"]}"))).StatusCode);
        Assert.Equal(404, (int)(await s.Viewer.DeleteAsync(Url(s, rid, $"/attachments/{Guid.CreateVersion7()}"))).StatusCode);
        Assert.Equal(200, (int)(await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{ids["ترازنامه.pdf"]}"))).StatusCode);
        Assert.Equal(404, (int)(await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{ids["ترازنامه.pdf"]}"))).StatusCode);

        // a removed file leaves the list and is no longer served
        Assert.Equal(["گزارش بازدید.pdf"], Names(await Attachments(s.Viewer, s, rid)));
        Assert.Equal(403, await File(s.Viewer, balance));
        Assert.Equal(403, await File(s.Clerk, balance));
        Assert.Equal(200, await File(s.Viewer, visit));

        // the history keeps each removal with the file's name, and so does the audit
        var removals = (await s.Admin.GetJson(Url(s, rid, "/history"))).AsArray().Where(h => h!["action"]!.GetValue<string>() == "detach").ToList();
        Assert.Equal(2, removals.Count);
        Assert.Equal("کارشناس اعتبارات", removals[0]!["changedByName"]!.GetValue<string>());
        Assert.Equal("ترازنامه.pdf", removals[0]!["changes"]![RecordStore.AttachmentsKey]!["from"]![0]!["name"]!.GetValue<string>());
        Assert.Null(removals[0]!["changes"]![RecordStore.AttachmentsKey]!["to"]);
        Assert.Equal(["یادداشت.txt", "ترازنامه.pdf"], await Audited("record.attachment_removed", rid, "file"));

        // watchers hear of it: the owner who reads the history who removed what, the viewer how the files now stand
        await SendDue();
        Assert.Equal($"خوانندهٔ پرونده‌ها پیوست {Q("یادداشت.txt")} را برداشت.\nکارشناس اعتبارات پیوست {Q("ترازنامه.pdf")} را برداشت.",
            (await Notes(s.SubId, rid))[^1].Body);
        Assert.Equal($"پیوست برداشته شد: {Q("یادداشت.txt")}، {Q("ترازنامه.pdf")}", (await Notes(s.ViewerId, rid))[^1].Body);
    }

    // ------------------------------------------------------------------ the blob store's checks

    [DbFact]
    public async Task TheBlobStoresChecksHoldWhenAFileIsAttached()
    {
        var s = await Init();
        var rid = await Request(s, "وام کالای ایرانی");
        var settings = app.Services.GetRequiredService<SettingsService>();
        var note = await Upload(s.Clerk, "note.txt", "یادداشت", "text/plain");
        var big = await Upload(s.Clerk, "big.pdf", new string('x', 1_100_000));
        var letter = await Upload(s.Clerk, "letter.pdf");
        try
        {
            // a type the administrator blocked after the upload (written in capitals) is not attached — nor is anything sent
            // with it
            await settings.Set(new StorageSettings { BlockedExtensions = [".TXT"] }, null);
            var r = await Attach(s.Clerk, s, rid, letter, note);
            Assert.Equal(400, (int)r.StatusCode);
            Assert.Equal("پیوست فایل‌های «.txt» مجاز نیست: «note.txt».", await Title(r));
            Assert.Empty((await Attachments(s.Clerk, s, rid)).AsArray());
            // nor is a file above a size limit lowered since
            await settings.Set(new StorageSettings { MaxUploadMb = 1 }, null);
            r = await Attach(s.Clerk, s, rid, big);
            Assert.Equal(400, (int)r.StatusCode);
            Assert.Equal("حجم «big.pdf» بیش از ۱ مگابایت است.", await Title(r));
        }
        finally
        {
            await settings.Set(new StorageSettings(), null);
        }
        // nor a file the antivirus has since found infected
        await app.Database.Db.Exec("update core.blobs set scan_status = 'infected' where id = @letter", new { letter });
        var refused = await Attach(s.Clerk, s, rid, letter);
        Assert.Equal(400, (int)refused.StatusCode);
        Assert.Equal("ضدویروس «letter.pdf» را آلوده تشخیص داده است.", await Title(refused));

        // the files of one request and of one record are counted
        var none = await s.Clerk.PostAsJsonAsync(Url(s, rid, "/attachments"), new { blobIds = Array.Empty<Guid>() });
        Assert.Equal(422, (int)none.StatusCode);
        Assert.Equal("فایلی انتخاب نشده است.", (await FormsKit.ErrorBody(none))["errors"]!["blobIds"]![0]!.GetValue<string>());
        var many = await s.Clerk.PostAsJsonAsync(Url(s, rid, "/attachments"), new { blobIds = Enumerable.Range(0, 21).Select(_ => Guid.CreateVersion7()).ToArray() });
        Assert.Equal(422, (int)many.StatusCode);
        Assert.Equal("در هر بار حداکثر ۲۰ فایل پیوست می‌شود.", (await FormsKit.ErrorBody(many))["errors"]!["blobIds"]![0]!.GetValue<string>());

        // under the settings again the same files are attached
        Assert.Equal(2, (await (await Attach(s.Clerk, s, rid, note, big)).Json())["attached"]!.GetValue<int>());
    }

    [DbFact]
    public async Task ABlockedTypeStaysBlockedWithATrailingDotOrSpace()
    {
        var s = await Init();
        var rid = await Request(s, "وام نوع مسدود");
        var settings = app.Services.GetRequiredService<SettingsService>();
        await settings.Set(new StorageSettings(), null);
        Assert.Contains(".exe", (await settings.Get<StorageSettings>()).BlockedExtensions);
        // Windows saves «setup.exe.» or «setup.exe » as setup.exe: refused like it, under the name Windows gives it
        foreach (var name in new[] { "setup.exe", "setup.exe.", "setup.exe ", "setup.exe . .", "SETUP.EXE.." })
        {
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent("MZ"u8.ToArray()), "file", name);
            var r = await s.Clerk.PostAsync("/api/files", content);
            Assert.True((int)r.StatusCode == 400, $"«{name}»: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
            Assert.Equal("بارگذاری فایل‌های «.exe» مجاز نیست.", await Title(r));
        }
        // a file stored under such a name before is not attached either, to the record nor by a comment
        var old = await Upload(s.Clerk, "setup.pdf");
        await app.Database.Db.Exec("update core.blobs set file_name = 'setup.exe. ' where id = @old", new { old });
        var refused = await Attach(s.Clerk, s, rid, old);
        Assert.Equal(400, (int)refused.StatusCode);
        Assert.Equal("پیوست فایل‌های «.exe» مجاز نیست: «setup.exe. ».", await Title(refused));
        Assert.Equal(400, await s.Clerk.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = "", attachments = new[] { old } }).Status());
        Assert.Empty((await Attachments(s.Clerk, s, rid)).AsArray());
        Assert.Empty((await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray());
        // a name with its dots inside is the type its last one says
        var report = await Upload(s.Clerk, "گزارش.exe.pdf. ");
        Assert.Equal("گزارش.exe.pdf", await app.Database.Db.Scalar<string>("select file_name from core.blobs where id = @report", new { report }));
        Assert.Equal(200, await Attach(s.Clerk, s, rid, report).Status());
    }

    [DbFact]
    public async Task AFileAttachedSinceIsNoEventOfARule()
    {
        var s = await Init();
        var rid = await Request(s, "وام خودرو");
        Assert.Equal(200, await Attach(s.Clerk, s, rid, await Upload(s.Clerk, "پیش‌فاکتور.pdf")).Status());
        // a rule on records being created, tried on this record: its creation is the event, not the file attached since
        var rule = new
        {
            workspaceId = s.WorkspaceId, formId = s.FormId, name = "ثبت وام",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "ثبت شد" } },
        };
        var dry = await s.Admin.PostJson("/api/automation/dry-run", new { rule, recordId = rid });
        Assert.True(dry["triggerMatched"]!.GetValue<bool>());
        Assert.True(dry["wouldRun"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task AFileAlreadyAttachedIsNotCarriedByAComment()
    {
        var s = await Init();
        var rid = await Request(s, "وام پیوست تکراری");
        var letter = await Upload(s.Clerk, "letter.pdf");
        Assert.Equal(200, await Attach(s.Clerk, s, rid, letter).Status());
        async Task<string> Refused(object comment)
        {
            var r = await s.Clerk.PostAsJsonAsync(Url(s, rid, "/comments"), comment);
            Assert.Equal(422, (int)r.StatusCode);
            return (await FormsKit.ErrorBody(r))["errors"]!["attachments"]![0]!.GetValue<string>();
        }

        // a file is attached to a record once: a comment of it alone would be stored with no text and no file, one with a
        // text without it — both refused, with nothing written
        Assert.Equal("«letter.pdf» پیش‌تر به این رکورد پیوست شده است؛ آن را از نظر بردارید.", await Refused(new { body = "", attachments = new[] { letter } }));
        var memo = await Upload(s.Clerk, "memo.pdf");
        Assert.Equal("«letter.pdf» پیش‌تر به این رکورد پیوست شده است؛ آن را از نظر بردارید.",
            await Refused(new { body = "نامه و یادداشت", attachments = new[] { memo, letter } }));
        Assert.Empty((await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray());
        Assert.Equal(["letter.pdf"], Names(await Attachments(s.Clerk, s, rid)));

        // a comment sent again (its answer lost on the way): the second is refused, not stored without its files
        var shot = await Upload(s.Clerk, "image.png", "png", "image/png");
        Assert.Equal(200, await s.Clerk.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = "", attachments = new[] { shot, memo } }).Status());
        Assert.Equal("«image.png»، «memo.pdf» پیش‌تر به این رکورد پیوست شده‌اند؛ آن‌ها را از نظر بردارید.",
            await Refused(new { body = "", attachments = new[] { shot, memo } }));
        var comment = Assert.Single((await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray())!;
        Assert.Equal(2, comment["attachments"]!.AsArray().Count);

        // once removed from the record, the file may go with a comment
        var aid = Named(await Attachments(s.Clerk, s, rid), "letter.pdf")["id"]!.GetValue<string>();
        Assert.Equal(200, await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{aid}")).Status());
        Assert.Equal(200, await s.Clerk.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = "نامه دوباره", attachments = new[] { letter } }).Status());
        Assert.Equal(["image.png", "letter.pdf", "memo.pdf"], Names(await Attachments(s.Clerk, s, rid)).Order(StringComparer.Ordinal).ToArray());
    }

    [DbFact]
    public async Task AProcessCasesRecordsFilesAreRemovedByWhoMayEditIt()
    {
        var s = await Init();
        // a level that edits records without commenting: it attaches as the record's editor
        var level = (await s.Admin.PostJson("/api/permission-levels", new { code = "at_edit_only", name = "ویرایش بدون نظر (آزمون)", permissions = new[] { "browse", "view", "edit" } }))["id"]!;
        var editorId = await app.CreateUser("at_editor", displayName: "ویراستار پرونده‌ها");
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, s.FormId), editorId, Guid.Parse(level.GetValue<string>()));
        var editor = await app.Login("at_editor");
        var rid = await Request(s, "وام پرونده‌دار");
        Assert.Equal(200, await Attach(s.Sub, s, rid, await Upload(s.Sub, "contract.pdf")).Status());
        Assert.Equal(200, await Attach(s.Clerk, s, rid, await Upload(s.Clerk, "note.pdf")).Status());
        Assert.Equal(200, await Attach(editor, s, rid, await Upload(editor, "draft.pdf")).Status());
        Assert.All((await Attachments(s.Clerk, s, rid)).AsArray(), a => Assert.True(a!["canRemove"]!.GetValue<bool>()));
        string Id(JsonNode files, string name) => Named(files, name)["id"]!.GetValue<string>();

        // the record becomes a process case's (what starting a process with its form does): it is edited from the kartable,
        // on the record page only by people who manage the list — the clerk (EditItems) no longer edits it, and no longer
        // removes the files others attached; their own they remove while they may attach (as a commenter)
        await app.Database.Db.Exec("update forms.records set process_instance_id = gen_random_uuid() where id = @rid::uuid", new { rid });
        var page = await s.Clerk.GetJson(Url(s, rid));
        Assert.False(page["permissions"]!["edit"]!.GetValue<bool>());
        Assert.True(page["permissions"]!["attach"]!.GetValue<bool>());
        var files = await Attachments(s.Clerk, s, rid);
        Assert.False(Named(files, "contract.pdf")["canRemove"]!.GetValue<bool>());
        Assert.False(Named(files, "draft.pdf")["canRemove"]!.GetValue<bool>());
        Assert.True(Named(files, "note.pdf")["canRemove"]!.GetValue<bool>());
        var r = await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{Id(files, "contract.pdf")}"));
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("فقط کسی که فایل را پیوست کرده یا ویرایشگر رکورد می‌تواند آن را بردارد.", await Title(r));
        Assert.Equal(200, await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{Id(files, "note.pdf")}")).Status());

        // whose only right to attach was editing the record neither attaches now nor removes even their own file
        Assert.False((await editor.GetJson(Url(s, rid)))["permissions"]!["attach"]!.GetValue<bool>());
        Assert.All((await Attachments(editor, s, rid)).AsArray(), a => Assert.False(a!["canRemove"]!.GetValue<bool>()));
        Assert.Equal(403, await Attach(editor, s, rid, await Upload(editor, "draft2.pdf")).Status());
        Assert.Equal(403, await editor.DeleteAsync(Url(s, rid, $"/attachments/{Id(files, "draft.pdf")}")).Status());

        // the submitter removes their own (they may still comment), the list's designer any
        Assert.Equal(200, await s.Sub.DeleteAsync(Url(s, rid, $"/attachments/{Id(files, "contract.pdf")}")).Status());
        Assert.True(Named(await Attachments(s.Admin, s, rid), "draft.pdf")["canRemove"]!.GetValue<bool>());
        Assert.Equal(200, await s.Admin.DeleteAsync(Url(s, rid, $"/attachments/{Id(files, "draft.pdf")}")).Status());
        Assert.Empty((await Attachments(s.Admin, s, rid)).AsArray());
    }

    // ------------------------------------------------------------------ hidden records

    [DbFact]
    public async Task RecordsAPersonMayNotReadKeepTheirFiles()
    {
        var s = await Init();
        var rid = await Request(s, "پروندهٔ محرمانه");
        var audit = await Upload(s.Clerk, "گزارش حسابرسی.pdf");
        Assert.Equal(200, await Attach(s.Clerk, s, rid, audit).Status());
        Assert.Equal(200, await File(s.Reader, audit));
        var attachmentId = (await Attachments(s.Clerk, s, rid))[0]!["id"]!.GetValue<string>();

        // the record gets permissions of its own without the reader: its files, their list and the record are gone for them
        var sid = (await s.Admin.PostJson(Url(s, rid, "/securable"), new { }))["securableId"]!.GetValue<string>();
        await s.Admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
        await FormsKit.Grant(s.Admin, Guid.Parse(sid), s.ClerkId, BuiltinLevels.ContributeLevel.Id);
        Assert.Equal(404, await s.Reader.GetAsync(Url(s, rid, "/attachments")).Status());
        Assert.Equal(404, await Attach(s.Reader, s, rid, await Upload(s.Reader, "پاسخ.pdf")).Status());
        Assert.Equal(404, await s.Reader.DeleteAsync(Url(s, rid, $"/attachments/{attachmentId}")).Status());
        Assert.Equal(403, await File(s.Reader, audit));
        Assert.Equal(200, await File(s.Clerk, audit));

        // a submitter reads their own requests only, and the files of no other
        var other = await Request(s, "درخواست همکار", s.Clerk);
        var memo = await Upload(s.Clerk, "صورت‌جلسه.pdf");
        Assert.Equal(200, await Attach(s.Clerk, s, other, memo).Status());
        Assert.Equal(404, await s.Sub.GetAsync(Url(s, other, "/attachments")).Status());
        Assert.Equal(403, await File(s.Sub, memo));
        Assert.Equal(200, await File(s.Reader, memo));

        // a record in the recycle bin serves no files (its uploader aside, as any upload of theirs for a day) and takes none
        Assert.Equal(200, await s.Admin.DeleteAsync(Url(s, other)).Status());
        Assert.Equal(403, await File(s.Reader, memo));
        Assert.Equal(404, await Attach(s.Clerk, s, other, await Upload(s.Clerk, "دیرهنگام.pdf")).Status());
    }

    // ------------------------------------------------------------------ files of comments

    [DbFact]
    public async Task ACommentsFilesGoWithTheComment()
    {
        var s = await Init();
        var rid = await Request(s, "وام ازدواج");

        // the submitter pastes a screenshot into a comment and writes nothing
        var shot = await Upload(s.Sub, "image.png", "png", "image/png");
        var cid = (await s.Sub.PostJson(Url(s, rid, "/comments"), new { body = "", attachments = new[] { shot } }))["id"]!.GetValue<string>();
        // without a file a comment still needs a text, and it carries only its writer's uploads
        var empty = await s.Sub.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = " " });
        Assert.Equal(422, (int)empty.StatusCode);
        Assert.Equal("متن نظر خالی است.", (await FormsKit.ErrorBody(empty))["errors"]!["body"]![0]!.GetValue<string>());
        var foreign = await s.Sub.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = "این هم مدرک", attachments = new[] { await Upload(s.Clerk, "مدرک.pdf") } });
        Assert.Equal(400, (int)foreign.StatusCode);
        Assert.Single((await s.Sub.GetJson(Url(s, rid, "/comments"))).AsArray());

        // the clerk's internal comment carries a memo the submitter never sees
        var memo = await Upload(s.Clerk, "یادداشت داخلی.pdf");
        var internalId = (await s.Clerk.PostJson(Url(s, rid, "/comments"), new { body = "سابقه بررسی شد.", visibility = "internal", attachments = new[] { memo } }))["id"]!.GetValue<string>();
        var theirs = (await s.Sub.GetJson(Url(s, rid, "/comments"))).AsArray();
        var pasted = Assert.Single(theirs)!;
        Assert.Equal("", pasted["body"]!.GetValue<string>());
        Assert.Equal("image.png", pasted["attachments"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(shot.ToString(), pasted["attachments"]![0]!["blobId"]!.GetValue<string>());
        var listed = await Attachments(s.Sub, s, rid);
        Assert.Equal(["image.png"], Names(listed));
        Assert.Equal(cid, listed[0]!["commentId"]!.GetValue<string>());
        Assert.Equal(403, await File(s.Sub, memo));
        Assert.Equal(200, await File(s.Reader, memo));
        Assert.Equal(200, await File(s.Viewer, shot));
        var staff = await Attachments(s.Reader, s, rid);
        Assert.Equal(["image.png", "یادداشت داخلی.pdf"], Names(staff));
        Assert.True(Named(staff, "یادداشت داخلی.pdf")["internal"]!.GetValue<bool>());

        // the text of a comment with a file may be added later
        Assert.True((await s.Sub.PutJson(Url(s, rid, $"/comments/{cid}"), new { body = "صفحهٔ خطای سامانه" }))["ok"]!.GetValue<bool>());

        // a comment's file is not removed on its own: it goes when the comment is deleted, and is no longer served
        var memoAttachment = Named(staff, "یادداشت داخلی.pdf")["id"]!.GetValue<string>();
        var alone = await s.Clerk.DeleteAsync(Url(s, rid, $"/attachments/{memoAttachment}"));
        Assert.Equal(403, (int)alone.StatusCode);
        Assert.Equal("فایل یک نظر با حذف همان نظر برداشته می‌شود.", await Title(alone));
        Assert.Equal(200, await s.Clerk.DeleteAsync(Url(s, rid, $"/comments/{internalId}")).Status());
        Assert.Equal(403, await File(s.Reader, memo));
        Assert.Equal(["image.png"], Names(await Attachments(s.Reader, s, rid)));
        Assert.Equal(["1"], await Audited("record.comment_deleted", rid, "files"));

        // the clerk, a watcher since writing, hears of the submitter's comment and its file
        await SendDue();
        Assert.Contains("نظر متقاضی تسهیلات: «صفحهٔ خطای سامانه» (۱ پیوست)", Assert.Single(await Notes(s.ClerkId, rid)).Body);
    }
}
