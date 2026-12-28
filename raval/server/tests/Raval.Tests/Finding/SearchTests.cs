using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Search;
using Raval.Tests.Documents;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Finding;

/// <summary>
/// The header search (GET /api/search, docs/spec/WORK.md §E): records found by exact number across forms and by their
/// words, each form's row-level security inside the query — row filters, «own records only», unique permissions, forms
/// the person may not browse — sensitive values and fields hidden from someone never searchable, titles masked; cases by
/// number among those the person may see; documents through their read scope; forms and workspaces they may browse.
/// </summary>
public class SearchTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(
        HttpClient Admin, HttpClient Clerk, HttpClient Branch, HttpClient Outsider, Guid AdminId, Guid ClerkId, Guid BranchId, Guid OutsiderId,
        Guid Workspace, Guid Loans, Guid Claims, Guid Vault, Guid Requests,
        string L1, string L1Number, string L2, string C1, string C1Number, string V1, string V1Number);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("sr_admin", admin: true, displayName: "مدیر سامانه");
        var clerkId = await app.CreateUser("sr_clerk", displayName: "کارشناس اعتبارات");
        var branchId = await app.CreateUser("sr_branch", displayName: "کارشناس شعبهٔ ب");
        var outsiderId = await app.CreateUser("sr_out", displayName: "همکار بیرونی");
        var admin = await app.Login("sr_admin");
        var ws = await FormsKit.Workspace(admin, "srch");
        // three forms that number their records alike: one number names a record in each
        var loans = await FormsKit.Form(admin, ws, "srch_loans", $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
              {"type":"textarea","key":"note","label":"یادداشت داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{branchId}}}","name":"branch"}]}}
            ],"settings":{"numbering":{"prefix":"SX-","digits":4},"titleTemplate":"{{customer}} {{nationalCode}}"}}
            """);
        var claims = await FormsKit.Form(admin, ws, "srch_claims", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],
             "settings":{"numbering":{"prefix":"SX-","digits":4},"titleTemplate":"{{customer}}"}}
            """);
        var vault = await FormsKit.Form(admin, ws, "srch_vault", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],
             "settings":{"numbering":{"prefix":"SX-","digits":4},"titleTemplate":"{{customer}}"}}
            """);
        // a list whose readers read their own records only
        var requests = await FormsKit.Form(admin, ws, "srch_requests", """
            {"components":[{"type":"text","key":"subject","label":"موضوع","required":true}],
             "settings":{"numbering":{"prefix":"RQ-","digits":4},"titleTemplate":"{{subject}}","itemLevel":{"read":"own","edit":"own"}}}
            """);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, loans), clerkId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, claims), clerkId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, loans), branchId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        var requestsSid = await FormsKit.SecurableOf(admin, requests);
        await FormsKit.Grant(admin, requestsSid, clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, requestsSid, branchId, BuiltinLevels.ContributeLevel.Id);

        var l1 = await FormsKit.Create(admin, loans, new { customer = "پارسا صنعت الف", branch = "A", nationalCode = "0499370899", note = "یادداشت‌رازآلود" });
        var l2 = await FormsKit.Create(admin, loans, new { customer = "پارسا صنعت ب", branch = "B", nationalCode = "0012345679" });
        var c1 = await FormsKit.Create(admin, claims, new { customer = "پارسا بیمه" });
        var v1 = await FormsKit.Create(admin, vault, new { customer = "پارسا محرمانه" });
        var s = new Setup(admin, await app.Login("sr_clerk"), await app.Login("sr_branch"), await app.Login("sr_out"), adminId, clerkId, branchId, outsiderId,
            ws, loans, claims, vault, requests,
            Id(l1), Num(l1), Id(l2), Id(c1), Num(c1), Id(v1), Num(v1));
        Setups[app] = s;
        return s;
    }

    private static string Id(JsonNode r) => r["id"]!.GetValue<string>();
    private static string Num(JsonNode r) => r["number"]!.GetValue<string>();

    private static Task<JsonNode> Search(HttpClient c, string q, int? limit = null) =>
        c.GetJson($"/api/search?q={Uri.EscapeDataString(q)}" + (limit is { } l ? $"&limit={l}" : ""));

    private static JsonNode Group(JsonNode result, string kind) => result["groups"]!.AsArray().Single(g => g!["kind"]!.GetValue<string>() == kind)!;

    private static List<string> Ids(JsonNode result, string kind) =>
        Group(result, kind)["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToList();

    // ------------------------------------------------------------------ records

    [DbFact]
    public async Task ANumberFindsItsRecordInEveryFormThePersonReads()
    {
        var s = await Init();
        // the three forms number alike: the same number names a record in each
        Assert.Equal(s.L1Number, s.C1Number);
        Assert.Equal(s.L1Number, s.V1Number);
        // typed as people type it: Persian digits, lower case
        var typed = PersianText.ToPersianDigits(s.L1Number.ToLowerInvariant());
        var clerk = await Search(s.Clerk, typed);
        Assert.Equal(new[] { s.L1, s.C1 }.Order(), Ids(clerk, "records").Order());
        Assert.All(Group(clerk, "records")["items"]!.AsArray(), i =>
        {
            Assert.True(i!["exact"]!.GetValue<bool>());
            Assert.Equal(s.L1Number, i["number"]!.GetValue<string>());
            Assert.Equal($"/forms/{i["formId"]!.GetValue<string>()}/records/{i["id"]!.GetValue<string>()}", i["link"]!.GetValue<string>());
        });
        Assert.Equal(new[] { "فرم srch_claims", "فرم srch_loans" },
            Group(clerk, "records")["items"]!.AsArray().Select(i => i!["formTitle"]!.GetValue<string>()).Order());
        // a group with an exact number comes first
        Assert.Equal("records", clerk["groups"]![0]!["kind"]!.GetValue<string>());
        // the vault's record only for who reads the vault
        Assert.Equal(new[] { s.L1, s.C1, s.V1 }.Order(), Ids(await Search(s.Admin, s.L1Number), "records").Order());
        // a person who reads none of them finds none
        Assert.Empty(Ids(await Search(s.Outsider, s.L1Number), "records"));
    }

    [DbFact]
    public async Task ANumberCopiedWithItsBidiMarksFindsItsRecordAndCase()
    {
        var s = await Init();
        var (p, v) = await Process(s, "srch_marks");
        var own = await Case(p, v, "PRC-1405-000041", "پروندهٔ نشانه‌دار", s.ClerkId);
        foreach (var mark in SearchTextTests.BidiControls)
        {
            var name = $"U+{(int)mark[0]:X4}";
            var record = Group(await Search(s.Clerk, mark + s.L1Number + mark), "records")["items"]!.AsArray()
                .SingleOrDefault(i => i!["id"]!.GetValue<string>() == s.L1);
            Assert.True(record?["exact"]?.GetValue<bool>() == true, name);
            Assert.True(Ids(await Search(s.Clerk, mark + "PRC-1405-000041" + mark), "cases") is [var found] && found == own.ToString(), name);
        }
    }

    [DbFact]
    public async Task WordsFindOnlyTheRecordsTheRowFiltersAdmit()
    {
        var s = await Init();
        Assert.Equal(new[] { s.L1, s.L2, s.C1 }.Order(), Ids(await Search(s.Clerk, "پارسا"), "records").Order());
        // the branch reader's row filter admits branch B only
        var branch = await Search(s.Branch, "پارسا");
        Assert.Equal([s.L2], Ids(branch, "records"));
        Assert.False(Group(branch, "records")["more"]!.GetValue<bool>());
        // nor does the number of a record outside the filter find it
        Assert.Empty(Ids(await Search(s.Branch, s.L1Number), "records"));
        Assert.Equal(new[] { s.L1, s.L2, s.C1, s.V1 }.Order(), Ids(await Search(s.Admin, "پارسا"), "records").Order());
        Assert.Empty(Ids(await Search(s.Outsider, "پارسا"), "records"));
        // prefix of the last word, Arabic letters as Persian
        Assert.Equal(new[] { s.L1, s.L2 }.Order(), Ids(await Search(s.Clerk, "پارسا صنع"), "records").Order());
    }

    [DbFact]
    public async Task CappedWithMoreAndRankedByExactNumber()
    {
        var s = await Init();
        var capped = await Search(s.Admin, "پارسا", limit: 2);
        Assert.Equal(2, Ids(capped, "records").Count);
        Assert.True(Group(capped, "records")["more"]!.GetValue<bool>());
        // a record whose words hold another's number comes after the record with that number (plain numbers: the words of
        // «SX-1405-0001» are not «1405» and «0001» but «-1405» and «-0001», as PostgreSQL reads them)
        var seq = await FormsKit.Form(s.Admin, s.Workspace, "srch_seq", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],
             "settings":{"numbering":{"prefix":"","yearly":false,"digits":6},"titleTemplate":"{{customer}}"}}
            """);
        var numbered = await FormsKit.Create(s.Admin, seq, new { customer = "شرکت شماره‌دار" });
        var mention = Id(await FormsKit.Create(s.Admin, s.Claims, new { customer = "پیرو " + Num(numbered) }));
        var hits = Group(await Search(s.Admin, Num(numbered)), "records")["items"]!.AsArray();
        Assert.Equal([Id(numbered), mention], hits.Select(h => h!["id"]!.GetValue<string>()));
        Assert.Equal([true, false], hits.Select(h => h!["exact"]!.GetValue<bool>()));
        // too short: nothing is searched
        var shortOne = await Search(s.Admin, "پ");
        Assert.All(shortOne["groups"]!.AsArray(), g => Assert.Empty(g!["items"]!.AsArray()));
    }

    [DbFact]
    public async Task SensitiveAndHiddenValuesAreNotSearchableAndTitlesAreMasked()
    {
        var s = await Init();
        // the national code is sensitive: no one finds a record by it, those who may read it neither
        foreach (var c in new[] { s.Admin, s.Clerk, s.Branch })
            Assert.Empty(Ids(await Search(c, "0499370899"), "records"));
        // a field hidden from someone is not searchable by anyone
        foreach (var c in new[] { s.Admin, s.Clerk })
            Assert.Empty(Ids(await Search(c, "یادداشت‌رازآلود"), "records"));
        // the title holds the masked value, never the value
        var l1 = Group(await Search(s.Clerk, s.L1Number), "records")["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == s.L1)!;
        Assert.Equal("پارسا صنعت الف ••••0899", l1["title"]!.GetValue<string>());
        Assert.DoesNotContain("0499370899", (await Search(s.Admin, "پارسا")).ToJsonString());
    }

    [DbFact]
    public async Task OwnRecordsOnlyListsGiveEachTheirOwn()
    {
        var s = await Init();
        var mine = Id(await FormsKit.Create(s.Clerk, s.Requests, new { subject = "درخواست‌آزمونی کارشناس" }));
        var theirs = Id(await FormsKit.Create(s.Branch, s.Requests, new { subject = "درخواست‌آزمونی شعبه" }));
        Assert.Equal([mine], Ids(await Search(s.Clerk, "درخواست‌آزمونی"), "records"));
        Assert.Equal([theirs], Ids(await Search(s.Branch, "درخواست‌آزمونی"), "records"));
        Assert.Equal(new[] { mine, theirs }.Order(), Ids(await Search(s.Admin, "درخواست‌آزمونی"), "records").Order());
    }

    [DbFact]
    public async Task UniquePermissionsDecideARecordWhereverItIsFound()
    {
        var s = await Init();
        var created = await FormsKit.Create(s.Admin, s.Loans, new { customer = "شرکت یکتاآزما", branch = "B" });
        var (rid, number) = (Id(created), Num(created));
        Assert.Equal([rid], Ids(await Search(s.Clerk, "یکتاآزما"), "records"));
        Assert.Equal([rid], Ids(await Search(s.Branch, "یکتاآزما"), "records"));
        // its own securable, still inheriting the form's permissions: nothing changes
        var sid = Guid.Parse((await s.Admin.PostJson($"/api/forms/{s.Loans}/records/{rid}/securable", new { }))["securableId"]!.GetValue<string>());
        Assert.Equal([rid], Ids(await Search(s.Clerk, "یکتاآزما"), "records"));
        // unique permissions that hold no one: neither its words nor its number find it (a system administrator holds all)
        await s.Admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
        Assert.Empty(Ids(await Search(s.Clerk, "یکتاآزما"), "records"));
        Assert.DoesNotContain(rid, Ids(await Search(s.Clerk, number), "records"));
        Assert.Empty(Ids(await Search(s.Branch, "یکتاآزما"), "records"));
        Assert.Equal([rid], Ids(await Search(s.Admin, "یکتاآزما"), "records"));
        // shared with the clerk: found again, by words and by number; with the branch reader for branch A records only: not;
        // with someone who may not browse the form: not, as the record's page is not theirs either
        await FormsKit.Grant(s.Admin, sid, s.ClerkId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(s.Admin, sid, s.BranchId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"A"}""");
        await FormsKit.Grant(s.Admin, sid, s.OutsiderId, BuiltinLevels.ReadLevel.Id);
        Assert.Equal([rid], Ids(await Search(s.Clerk, "یکتاآزما"), "records"));
        Assert.Contains(rid, Ids(await Search(s.Clerk, number), "records"));
        Assert.Empty(Ids(await Search(s.Branch, "یکتاآزما"), "records"));
        Assert.Empty(Ids(await Search(s.Outsider, "یکتاآزما"), "records"));
        // a deny ends it at once
        await DocsApi.Grant(s.Admin, sid, s.ClerkId, BuiltinLevels.ReadLevel.Id, effect: "deny");
        Assert.Empty(Ids(await Search(s.Clerk, "یکتاآزما"), "records"));
        Assert.DoesNotContain(rid, Ids(await Search(s.Clerk, number), "records"));
    }

    // ------------------------------------------------------------------ excerpts

    private static JsonNode? Hit(JsonNode result, string kind, string id) =>
        Group(result, kind)["items"]!.AsArray().SingleOrDefault(i => i!["id"]!.GetValue<string>() == id);

    /// <summary>An item's excerpt: its text and the words it marks.</summary>
    private static (string Text, string[] Marked) ExcerptOf(JsonNode item)
    {
        var e = item["excerpt"] ?? throw new Xunit.Sdk.XunitException("no excerpt: " + Readable(item));
        var text = e["text"]!.GetValue<string>();
        return (text, e["marks"]!.AsArray().Select(m => text[m![0]!.GetValue<int>()..m[1]!.GetValue<int>()]).ToArray());
    }

    private static readonly System.Text.Json.JsonSerializerOptions ReadableJson =
        new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>JSON with its Persian letters as they are (the default writer escapes them, so a search for a word in it
    /// would find nothing whatever it holds).</summary>
    private static string Readable(JsonNode n) => n.ToJsonString(ReadableJson);

    /// <summary>What the groups of an answer hold, readable (the answer's <c>q</c> repeats the text searched).</summary>
    private static string Groups(JsonNode result) => Readable(result["groups"]!);

    private static async Task Republish(HttpClient admin, Guid formId, string schema)
    {
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(schema), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "نسخهٔ تازه" });
    }

    /// <summary>
    /// A record found by words its title does not show comes with an excerpt of the value that holds them, the words marked
    /// as they are written (a ZWNJ phrase, a hamza, Persian digits) — taken only from what its search text holds: no
    /// sensitive value, masked or not, no field hidden from anyone and no comment, internal or not, for anyone. The
    /// sensitive and the hidden field come first and hold the same words, so an excerpt that read them would show them.
    /// </summary>
    [DbFact]
    public async Task AnExcerptShowsTheWordsARecordWasFoundByAndNothingTheSearchDoesNotRead()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_records", $$$"""
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"text","key":"secret","label":"رمز پرونده","sensitive":true,"mask":"all"},
              {"type":"nationalCode","key":"nid","label":"کد ملی","sensitive":true,"mask":"last4"},
              {"type":"textarea","key":"hiddenNote","label":"یادداشت محرمانه","access":{"hiddenFor":[{"type":"user","id":"{{{s.BranchId}}}","name":"branch"}]}},
              {"type":"textarea","key":"details","label":"شرح"},
              {"type":"number","key":"amount","label":"مبلغ"}
            ],"settings":{"numbering":{"prefix":"EX-","digits":4},"titleTemplate":"{{subject}} {{nid}}"}}
            """);
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, form), s.ClerkId, BuiltinLevels.ReadLevel.Id);
        var rid = Id(await FormsKit.Create(s.Admin, form, new
        {
            subject = "پروندهٔ نمونه",
            secret = "یشم‌گون کلیدواژهٔ ۹۸۷۶",
            nid = "0499370899",
            hiddenNote = "یشم‌گون پنهانی‌ترین یادداشت",
            details = "پرداخت صورت‌حساب‌های معوق شعبهٔ مرکزی با رنگ یشم‌گون",
            amount = 1500000,
        }));
        await s.Admin.PostJson($"/api/forms/{form}/records/{rid}/comments", new { body = "یشم‌گون داخلی‌ترین نکته", visibility = "internal" });
        await s.Admin.PostJson($"/api/forms/{form}/records/{rid}/comments", new { body = "یشم‌گون همگانی‌ترین نکته" });

        // a ZWNJ phrase: the value it is in, after its label, the phrase marked as it is written
        var phrase = ExcerptOf(Hit(await Search(s.Clerk, "صورت‌حساب‌های معوق"), "records", rid)!);
        Assert.Equal("شرح: پرداخت صورت‌حساب‌های معوق شعبهٔ مرکزی با رنگ یشم‌گون", phrase.Text);
        Assert.Equal(["صورت‌حساب‌های", "معوق"], phrase.Marked);
        // typed otherwise: spaces for the ZWNJs, Arabic letters, no hamza
        Assert.Equal(["صورت‌حساب‌های", "معوق", "شعبهٔ"], ExcerptOf(Hit(await Search(s.Clerk, "صورت حساب هاي معوق شعبه"), "records", rid)!).Marked);

        foreach (var c in new[] { s.Admin, s.Clerk })
        {
            var result = await Search(c, "یشم‌گون");
            var (text, marked) = ExcerptOf(Hit(result, "records", rid)!);
            Assert.Equal("شرح: پرداخت صورت‌حساب‌های معوق شعبهٔ مرکزی با رنگ یشم‌گون", text);
            Assert.Equal(["یشم‌گون"], marked);
            // nothing of the sensitive, masked or hidden values nor of the comments, in the excerpt or anywhere else
            var groups = Groups(result);
            foreach (var never in new[] { "کلیدواژه", "۹۸۷۶", "0499370899", "پنهانی‌ترین", "داخلی‌ترین", "همگانی‌ترین" })
                Assert.DoesNotContain(never, groups);
            Assert.DoesNotContain("0899", text);
            Assert.DoesNotContain("•", text);
        }
        // the comments' words find no record, the sensitive and the hidden values' neither
        foreach (var word in new[] { "داخلی‌ترین", "همگانی‌ترین", "کلیدواژهٔ", "پنهانی‌ترین" })
            Assert.Null(Hit(await Search(s.Admin, word), "records", rid));

        // an amount reads in Persian digits, its digits marked
        var amount = ExcerptOf(Hit(await Search(s.Clerk, "۱۵۰۰۰۰۰"), "records", rid)!);
        Assert.Equal("مبلغ: ۱۵۰۰۰۰۰", amount.Text);
        Assert.Equal(["۱۵۰۰۰۰۰"], amount.Marked);
        // what the title shows needs no excerpt
        Assert.Null(Hit(await Search(s.Clerk, "پروندهٔ نمونه"), "records", rid)!["excerpt"]);

        // a value of half a megabyte: the database sends its first characters, the excerpt is cut from them
        var longer = Id(await FormsKit.Create(s.Admin, form, new
        {
            subject = "پروندهٔ بلند",
            details = "گزارش فیروزه‌فام شعبه " + string.Concat(Enumerable.Repeat("متن پیوسته‌ی گزارش ", 30_000)),
        }));
        var cut = ExcerptOf(Hit(await Search(s.Clerk, "فیروزه‌فام"), "records", longer)!);
        Assert.StartsWith("شرح: گزارش فیروزه‌فام شعبه", cut.Text);
        Assert.Equal(["فیروزه‌فام"], cut.Marked);
        Assert.True(cut.Text.Length < 200, cut.Text);
    }

    /// <summary>
    /// A record is excerpted by the form as it is now: a field a later version made sensitive stays out of the excerpts of
    /// the records saved before — also while such a record's search text still holds it, before <c>forms.retitle</c>
    /// rewrites it.
    /// </summary>
    [DbFact]
    public async Task AnExcerptLeavesOutAFieldMadeSensitiveSinceTheRecordWasSaved()
    {
        var s = await Init();
        string Schema(string later) => $$$"""
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"textarea","key":"details","label":"شرح"{{{later}}}},
              {"type":"textarea","key":"remarks","label":"ملاحظات"}
            ],"settings":{"numbering":{"prefix":"EV-","digits":4},"titleTemplate":"{{subject}}"}}
            """;
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_versions", Schema(""));
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, form), s.ClerkId, BuiltinLevels.ReadLevel.Id);
        var rid = Id(await FormsKit.Create(s.Admin, form, new { subject = "پروندهٔ دگرگون", details = "لاجوردین نهفته در شرح", remarks = "لاجوردین پیدا در ملاحظات" }));
        Assert.Equal("شرح: لاجوردین نهفته در شرح", ExcerptOf(Hit(await Search(s.Clerk, "لاجوردین"), "records", rid)!).Text);

        await Republish(s.Admin, form, Schema(""","sensitive":true,"mask":"all" """));
        await FormsKit.WaitJobs(app, "forms.retitle", TimeSpan.FromSeconds(60));
        Assert.Null(Hit(await Search(s.Clerk, "نهفته"), "records", rid));
        // the record's search text as it was before it was rewritten
        await app.Database.Db.Exec("update forms.records set search = core.fa_tsv(@text) where id = @id",
            new { text = "پروندهٔ دگرگون لاجوردین نهفته در شرح لاجوردین پیدا در ملاحظات", id = Guid.Parse(rid) });
        foreach (var c in new[] { s.Admin, s.Clerk })
        {
            var (text, marked) = ExcerptOf(Hit(await Search(c, "لاجوردین"), "records", rid)!);
            Assert.Equal("ملاحظات: لاجوردین پیدا در ملاحظات", text);
            Assert.Equal(["لاجوردین"], marked);
            // found by its old words, it shows none of them
            var hit = Hit(await Search(c, "نهفته"), "records", rid)!;
            Assert.Null(hit["excerpt"]);
            Assert.DoesNotContain("نهفته", Groups(await Search(c, "لاجوردین")));
        }
    }

    // ------------------------------------------------------------------ excerpts: one snapshot, bounded, within the time

    private static readonly AsyncLocal<bool> Hooked = new();

    /// <summary>A search in this process as <paramref name="who"/>, running <paramref name="afterHits"/> once the statement
    /// that finds the records is done, before anything the search does after it (Npgsql's activities of this flow only, as
    /// <see cref="SearchScaleTests"/> counts them).</summary>
    private async Task<JsonObject> SearchWithHook(UserContext who, string q, Action afterHits, SearchLimits? limits = null)
    {
        var started = new ConcurrentDictionary<Activity, bool>();
        var ran = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Hooked.Value ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = a =>
            {
                if (Hooked.Value) started.TryAdd(a, true);
            },
            ActivityStopped = a =>
            {
                if (!started.TryRemove(a, out _)) return;
                var text = (a.GetTagItem("db.query.text") ?? a.GetTagItem("db.statement"))?.ToString() ?? "";
                if (text.Contains("r.search @@ core.fa_tsquery(", StringComparison.Ordinal) && Interlocked.Exchange(ref ran, 1) == 0) afterHits();
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var scope = app.Services.CreateScope();
        Hooked.Value = true;
        try
        {
            var result = await ActivatorUtilities.CreateInstance<SearchService>(scope.ServiceProvider, limits ?? SearchLimits.Default)
                .Search(who, q, null, CancellationToken.None);
            Assert.Equal(1, ran);
            // as a client reads it
            return JsonNode.Parse(result.ToJsonString())!.AsObject();
        }
        finally { Hooked.Value = false; }
    }

    private static readonly AsyncLocal<Watched?> Watching = new();

    /// <summary>What a search in this process ran (<see cref="SearchWatched"/>): its statements, Npgsql's activities of its
    /// flow, and the cancellations thrown in its flow — the database's (57014) and the client's — in the order they came.</summary>
    private sealed class Watched
    {
        public sealed record Ran(string Text, long From, long To, TimeSpan Start, TimeSpan Stop);

        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long order;
        private readonly ConcurrentDictionary<Activity, (long Order, TimeSpan At)> open = new();
        private readonly ConcurrentQueue<Ran> ran = new();
        private readonly ConcurrentQueue<(long Order, bool ByDatabase)> cancelled = new();

        public void Started(Activity a) => open.TryAdd(a, (Interlocked.Increment(ref order), clock.Elapsed));

        public void Stopped(Activity a)
        {
            if (!open.TryRemove(a, out var start)) return;
            var text = (a.GetTagItem("db.query.text") ?? a.GetTagItem("db.statement"))?.ToString() ?? "";
            ran.Enqueue(new Ran(text, start.Order, Interlocked.Increment(ref order), start.At, clock.Elapsed));
        }

        public void Thrown(Exception e)
        {
            if (e is Npgsql.PostgresException { SqlState: "57014" } or OperationCanceledException)
                cancelled.Enqueue((Interlocked.Increment(ref order), e is Npgsql.PostgresException));
        }

        /// <summary>The statement whose text holds <paramref name="part"/>.</summary>
        public Ran? Statement(string part) => ran.LastOrDefault(r => r.Text.Contains(part, StringComparison.Ordinal));

        /// <summary>How many statements whose text holds <paramref name="part"/> ran.</summary>
        public int Count(string part) => ran.Count(r => r.Text.Contains(part, StringComparison.Ordinal));

        /// <summary>Whether <paramref name="statement"/> was cancelled while it ran: by the database (cut short as it ran
        /// there), or else at all.</summary>
        public bool Cancelled(Ran statement, bool byDatabase) =>
            cancelled.Any(c => c.Order > statement.From && c.Order < statement.To && (c.ByDatabase || !byDatabase));

        public override string ToString() => string.Join(", ", ran.Select(r =>
            $"{r.Start.TotalMilliseconds:0}–{r.Stop.TotalMilliseconds:0} ms «{string.Join(' ', r.Text.Split((char[]?)null, 6, StringSplitOptions.RemoveEmptyEntries).Take(5))}…»"));
    }

    /// <summary>A search in this process as <paramref name="who"/> within <paramref name="limits"/>, of as many records as
    /// it answers, watched (<see cref="Watched"/>); its answer as a client reads it.</summary>
    private async Task<(JsonNode Result, Watched Ran)> SearchWatched(UserContext who, string q, SearchLimits limits)
    {
        var ran = new Watched();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Watching.Value == ran ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStarted = a =>
            {
                if (Watching.Value == ran) ran.Started(a);
            },
            ActivityStopped = ran.Stopped,
        };
        ActivitySource.AddActivityListener(listener);
        void Thrown(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (Watching.Value == ran) ran.Thrown(e.Exception);
        }
        AppDomain.CurrentDomain.FirstChanceException += Thrown;
        using var scope = app.Services.CreateScope();
        Watching.Value = ran;
        try
        {
            var result = await ActivatorUtilities.CreateInstance<SearchService>(scope.ServiceProvider, limits)
                .Search(who, q, SearchService.MaxLimit, CancellationToken.None);
            return (JsonNode.Parse(result.ToJsonString())!, ran);
        }
        finally
        {
            Watching.Value = null;
            AppDomain.CurrentDomain.FirstChanceException -= Thrown;
        }
    }

    private static UserContext As(Guid id, string username, bool admin = false) =>
        UserContext.For(new SessionUser(id, username, username, null, admin, true, false, "t"));

    /// <summary>
    /// A record's excerpt is of the record as the search found and admitted it — read in the statement that finds it, in
    /// its snapshot: a change committed once the record was found (here it moves to a branch the reader may not read, with
    /// a text of that branch) never shows in its excerpt.
    /// </summary>
    [DbFact]
    public async Task AnExcerptIsOfTheRecordAsTheSearchFoundAndAdmittedIt()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_snapshot", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"textarea","key":"details","label":"شرح"}
            ],"settings":{"numbering":{"prefix":"ES-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, form), s.BranchId, BuiltinLevels.ReadLevel.Id,
            """{"field":"branch","op":"eq","value":"B"}""");
        var rid = Id(await FormsKit.Create(s.Admin, form, new { subject = "پروندهٔ شعبه", branch = "B", details = "گزارش زمردین شعبهٔ ب" }));

        var result = await SearchWithHook(As(s.BranchId, "sr_branch"), "زمردین", () => Task.Run(() => app.Database.Db.Exec("""
            update forms.records set data = data || jsonb_build_object('branch', 'A', 'details', 'زمردین: رمز گاوصندوق شعبهٔ الف ۷۷۳۱')
            where id = @id
            """, new { id = Guid.Parse(rid) })).GetAwaiter().GetResult());
        var (text, marked) = ExcerptOf(Hit(result, "records", rid) ?? throw new Xunit.Sdk.XunitException("not found: " + Groups(result)));
        Assert.Equal("شرح: گزارش زمردین شعبهٔ ب", text);
        Assert.Equal(["زمردین"], marked);
        Assert.DoesNotContain("گاوصندوق", Groups(result));
        // the record as it is now is not the reader's
        Assert.Null(Hit(await Search(s.Branch, "زمردین"), "records", rid));
    }

    /// <summary>The records found are answered when the group's time runs out after they were read: without their excerpts,
    /// never dropped for them.</summary>
    [DbFact]
    public async Task TheRecordsFoundComeWithoutExcerptsWhenTheTimeRunsOutAfterThem()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_late", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"textarea","key":"details","label":"شرح"}
            ],"settings":{"numbering":{"prefix":"EL-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        var rid = Id(await FormsKit.Create(s.Admin, form, new { subject = "پروندهٔ دیرهنگام", details = "گزارش بنفش‌گون شعبه" }));

        // the group's second runs out right after the records were found
        var result = await SearchWithHook(As(s.AdminId, "sr_admin", admin: true), "بنفش‌گون", () => Thread.Sleep(1500),
            new SearchLimits(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1)));
        Assert.False(Group(result, "records")["timedOut"]!.GetValue<bool>(), Groups(result));
        var hit = Hit(result, "records", rid) ?? throw new Xunit.Sdk.XunitException("not found: " + Groups(result));
        Assert.Null(hit["excerpt"]);
        Assert.Equal("پروندهٔ دیرهنگام", hit["title"]!.GetValue<string>());
        // with time, its excerpt
        Assert.Equal("شرح: گزارش بنفش‌گون شعبه", ExcerptOf(Hit(await Search(s.Admin, "بنفش‌گون"), "records", rid)!).Text);
    }

    /// <summary>
    /// What an excerpt reads of a value is bounded whatever the value is: a grid of thousands of rows is sent only as far as
    /// its first <see cref="SearchService.ExcerptChars"/> characters — its first rows — and its text is cut there too.
    /// </summary>
    [DbFact]
    public async Task AGridOfThousandsOfRowsIsReadOnlyAsFarAsAnExcerptReads()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_grid", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"name","label":"کالا"},
                {"type":"textarea","key":"note","label":"شرح"}
              ]}
            ],"settings":{"numbering":{"prefix":"EG-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        var rid = Guid.Parse(Id(await FormsKit.Create(s.Admin, form, new
        {
            subject = "سیاههٔ بلند",
            items = new[] { new { name = "کالای سرخابی نخست", note = "ردیف نخست" } },
        })));
        // grown past what any form page would send: 20 000 rows of about 300 characters, one of 300 000 in the middle
        await app.Database.Db.Exec("""
            update forms.records set data = jsonb_set(data, '{items}', data->'items' || (
              select jsonb_agg(jsonb_build_object('name', 'کالای شمارهٔ ' || i, 'note', case when i = 10000 then repeat('ث', 300000) else repeat('ج', 300) end) order by i)
              from generate_series(2, 20000) i))
            where id = @rid
            """, new { rid });

        var reads = new Jsonb("""{"subject": {"t": "text"}, "items": {"t": "grid", "c": [{"k": "name", "t": "text"}, {"k": "note", "t": "text"}]}}""");
        var sent = await app.Database.Db.Scalar<string>($"select {SearchService.ExcerptValues("r.data", "@reads")}::text from forms.records r where r.id = @rid",
            new { rid, reads, chars = SearchService.ExcerptChars });
        Assert.InRange(sent!.Length, SearchService.ExcerptChars / 2, 2 * SearchService.ExcerptChars);
        var items = JsonNode.Parse(sent)!["items"]!.AsArray();
        Assert.Equal("کالای سرخابی نخست", items[0]!["name"]!.GetValue<string>());
        Assert.InRange(items.Count, 100, 1000);
        // a text deep inside is cut as one at the top: a single row of a whole megabyte is not sent whole either
        await app.Database.Db.Exec("""
            update forms.records set data = jsonb_set(data, '{items}', jsonb_build_array(jsonb_build_object('name', 'کالای سرخابی نخست', 'note', repeat('ح', 1000000))))
            where id = @rid
            """, new { rid });
        sent = await app.Database.Db.Scalar<string>($"select {SearchService.ExcerptValues("r.data", "@reads")}::text from forms.records r where r.id = @rid",
            new { rid, reads, chars = SearchService.ExcerptChars });
        Assert.InRange(sent!.Length, SearchService.ExcerptChars / 2, 2 * SearchService.ExcerptChars);

        // the search finds it by its first row, the excerpt from there
        var (text, marked) = ExcerptOf(Hit(await Search(s.Admin, "سرخابی"), "records", rid.ToString())!);
        Assert.StartsWith("اقلام: کالای سرخابی نخست", text);
        Assert.Equal(["سرخابی"], marked);
    }

    /// <summary>
    /// A grid is sent to an excerpt as far as the characters of the columns its text reads: not its JSON's keys and
    /// punctuation, nor a sensitive column, which the excerpt never reads. Before, the cut counted those, and of a grid of
    /// 2 000 items beside notes of 300 characters only the first 300 or so rows were sent: a word in the thousandth item's
    /// name found the record and showed no excerpt.
    /// </summary>
    [DbFact]
    public async Task AWordDeepInAGridBesideLongSensitiveNotesHasItsExcerpt()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_grid_notes", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"name","label":"کالا"},
                {"type":"textarea","key":"note","label":"یادداشت محرمانه","sensitive":true}
              ]}
            ],"settings":{"numbering":{"prefix":"EN-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        var rid = Id(await FormsKit.Create(s.Admin, form, new
        {
            subject = "سیاههٔ انبار",
            items = Enumerable.Range(1, 2000).Select(i => new
            {
                name = i == 1000 ? "کالای شنگرفی ویژه" : $"کالای {i}",
                note = "یادداشت‌پنهان " + new string('ن', 286),
            }).ToArray(),
        }));

        var hit = Hit(await Search(s.Admin, "شنگرفی"), "records", rid) ?? throw new Xunit.Sdk.XunitException("not found");
        var (text, marked) = ExcerptOf(hit);
        Assert.StartsWith("اقلام: …", text);
        Assert.Contains("کالای شنگرفی ویژه", text);
        Assert.Equal(["شنگرفی"], marked);
        Assert.DoesNotContain("یادداشت‌پنهان", hit.ToJsonString());
        // what the database sends of the grid: its names, to the thousandth row and past it, and no note
        var sent = JsonNode.Parse((await app.Database.Db.Scalar<string>(
            $"select {SearchService.ExcerptValues("r.data", "@reads")}::text from forms.records r where r.id = @rid",
            new { rid = Guid.Parse(rid), reads = new Jsonb("""{"subject": {"t": "text"}, "items": {"t": "grid", "c": [{"k": "name", "t": "text"}]}}"""),
                chars = SearchService.ExcerptChars }))!)!;
        var rows = sent["items"]!.AsArray();
        Assert.Equal(2000, rows.Count);
        Assert.All(rows, r => Assert.Equal(["name"], r!.AsObject().Select(p => p.Key)));
    }

    /// <summary>
    /// A name deep in a grid of people, files and choices has its excerpt, and so has one deep in a list of people: the
    /// database counts what the excerpt reads of each value — a person's or a file's name, a choice's label, a check box's
    /// «بله», the names of a list — and sends only that, not its JSON. Before, forms.excerpt_grid counted a person's cell by
    /// its {type, id, name}, a file's by its id, size and type too, a choice's by its stored code, and a list of people
    /// outside a grid was cut by its JSON: of 1 500 attendees the 1 400th, well inside the characters an excerpt reads, was
    /// found and shown with no excerpt.
    /// </summary>
    [DbFact]
    public async Task ANameDeepInAGridOfPeopleAndFilesOrInAListOfPeopleHasItsExcerpt()
    {
        var s = await Init();
        var member = await app.CreateUser("xg_member", displayName: "عضو هیئت");
        var rare = await app.CreateUser("xg_rare", displayName: "بهرام یگانه‌تبار");
        var listed = await app.CreateUser("xg_listed", displayName: "کاوه نیک‌سرشت");
        var minutes = await FormsKit.Upload(s.Admin, "صورتجلسه.txt", "صورتجلسه"u8.ToArray(), "text/plain");
        var rareMinutes = await FormsKit.Upload(s.Admin, "پیوست ارغوانی نهایی.txt", "پیوست"u8.ToArray(), "text/plain");
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_members", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"users","key":"invited","label":"دعوت‌شدگان"},
              {"type":"grid","key":"members","label":"اعضا","components":[
                {"type":"user","key":"who","label":"عضو"},
                {"type":"select","key":"role","label":"نقش","options":[
                  {"value":"member-of-the-board-of-directors","label":"عضو"},
                  {"value":"chair-of-the-board-of-directors","label":"رئیس"}]},
                {"type":"file","key":"minutes","label":"پیوست"},
                {"type":"checkbox","key":"present","label":"حاضر"}
              ]}
            ],"settings":{"numbering":{"prefix":"EM-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        static object Person(Guid id) => new { type = "user", id };
        var rid = Id(await FormsKit.Create(s.Admin, form, new
        {
            subject = "فهرست حاضران جلسه",
            invited = Enumerable.Range(1, 2000).Select(i => Person(i == 1900 ? listed : member)).ToArray(),
            members = Enumerable.Range(1, 1500).Select(i => new
            {
                who = Person(i == 1400 ? rare : member),
                role = i == 1 ? "chair-of-the-board-of-directors" : "member-of-the-board-of-directors",
                minutes = new { id = i == 1400 ? rareMinutes : minutes },
                present = true,
            }).ToArray(),
        }));

        foreach (var (word, shown, field) in new[]
        {
            ("یگانه‌تبار", "صورتجلسه.txt بله بهرام یگانه‌تبار عضو پیوست ارغوانی نهایی.txt بله", "اعضا"),
            ("ارغوانی", "بهرام یگانه‌تبار عضو پیوست ارغوانی نهایی.txt بله", "اعضا"),
            ("نیک‌سرشت", "عضو هیئت، کاوه نیک‌سرشت، عضو هیئت", "دعوت‌شدگان"),
        })
        {
            var hit = Hit(await Search(s.Admin, word), "records", rid) ?? throw new Xunit.Sdk.XunitException($"{word}: not found");
            var (text, marked) = ExcerptOf(hit);
            Assert.StartsWith($"{field}: …", text);
            Assert.Contains(shown, text);
            Assert.Equal([word], marked);
        }
        // what the database sends: every row of the grid and every member of the list, each person and file by its name
        // alone, a choice by its code, the check box as it is
        var sent = JsonNode.Parse((await app.Database.Db.Scalar<string>(
            $"select {SearchService.ExcerptValues("r.data", "@reads")}::text from forms.records r where r.id = @rid",
            new
            {
                rid = Guid.Parse(rid),
                reads = new Jsonb("""
                    {"subject": {"t": "text"}, "invited": {"t": "names"},
                     "members": {"t": "grid", "c": [{"k": "who", "t": "name"},
                       {"k": "role", "t": "option", "o": {"member-of-the-board-of-directors": 3, "chair-of-the-board-of-directors": 4}},
                       {"k": "minutes", "t": "name"}, {"k": "present", "t": "flag"}]}}
                    """),
                chars = SearchService.ExcerptChars,
            }))!)!;
        var rows = sent["members"]!.AsArray();
        Assert.Equal(1500, rows.Count);
        var row = rows[1399]!.AsObject();
        Assert.Equal(["who", "role", "minutes", "present"], row.Select(p => p.Key));
        Assert.Equal("بهرام یگانه‌تبار", row["who"]!.GetValue<string>());
        Assert.Equal("member-of-the-board-of-directors", row["role"]!.GetValue<string>());
        Assert.Equal("پیوست ارغوانی نهایی.txt", row["minutes"]!.GetValue<string>());
        Assert.True(row["present"]!.GetValue<bool>());
        var invited = sent["invited"]!.AsArray();
        Assert.Equal(2000, invited.Count);
        Assert.Equal("کاوه نیک‌سرشت", invited[1899]!.GetValue<string>());
        Assert.DoesNotContain(minutes.ToString(), sent.ToJsonString());
        Assert.DoesNotContain(member.ToString(), sent.ToJsonString());
    }

    /// <summary>
    /// What the database sends of a grid or a list reads as the whole value reads, as far as the characters asked for,
    /// whatever its cells hold: each kind of value — a text, a number, a check box, a date, a time, a choice and several,
    /// a person and people, a file and files — is counted never longer than its text (forms.excerpt_grid,
    /// forms.excerpt_list, by what <see cref="SearchService.Reads"/> says of each), also a blank text, a code of no option,
    /// a number with a long fraction, a person without a name or a list in a text column.
    /// </summary>
    [DbFact]
    public async Task AGridOrAListIsSentAsFarAsItsTextIsReadWhateverItsCellsHold()
    {
        var schema = Raval.Modules.Forms.Model.ParsedSchema.Parse(JsonNode.Parse("""
            {"components":[
              {"type":"users","key":"people","label":"افراد"},
              {"type":"checkboxes","key":"tags","label":"برچسب‌ها","options":[{"value":"a","label":"الف"},{"value":"b","label":"بِ بلند"}]},
              {"type":"grid","key":"g","label":"جدول","components":[
                {"type":"text","key":"l","label":"شرح"},
                {"type":"text","key":"t","label":"متن"},
                {"type":"currency","key":"n","label":"مبلغ"},
                {"type":"checkbox","key":"c","label":"تیک"},
                {"type":"date","key":"d","label":"روز"},
                {"type":"datetime","key":"dt","label":"زمان"},
                {"type":"select","key":"s","label":"گزینه","options":[{"value":"a","label":"الف"},{"value":"b","label":"بِ بلند"},{"value":"a","label":"دوباره"}]},
                {"type":"multiselect","key":"m","label":"گزینه‌ها","options":[{"value":"a","label":"الف"},{"value":"b","label":"بِ بلند"}]},
                {"type":"user","key":"u","label":"شخص"},
                {"type":"users","key":"us","label":"اشخاص"},
                {"type":"file","key":"f","label":"فایل"},
                {"type":"files","key":"fs","label":"فایل‌ها"}
              ]}
            ]}
            """)!.AsObject());
        var grid = schema.Field("g")!;
        var reads = SearchService.Reads(schema, schema);
        var cols = reads["g"]!["c"]!.ToJsonString();
        var variants = new Dictionary<string, string[]>
        {
            ["t"] = ["\"متن کوتاه\"", "\"   \"", "\"\"", "12", "true", """{"label": "برچسب"}""", """{"a": 1, "b": "دو"}""", """[1, "دو"]"""],
            ["n"] = ["12.50", "-0.5", "0.30000000000000004", "1234567890123", "1e20", "\"1,000\"", "\"0012\"", "true", "-7"],
            ["c"] = ["true", "false", "1", "0", "\"yes\"", "\"1\"", "\"شاید\""],
            ["d"] = ["\"2024-03-20\"", "\"1403/01/01\"", "\"bad\"", "20240320"],
            ["dt"] = ["\"2024-03-20T10:30:00Z\"", "\"2024-03-20T10:30\"", "\"nope\""],
            ["s"] = ["\"a\"", "\"b\"", "\"unknown-code\"", "5", """{"x": 1}"""],
            ["m"] = ["""["a", "b"]""", """["a", "zz"]""", "\"a\"", """[{"x": 1}, "b"]""", "[]"],
            ["u"] = ["""{"type": "user", "id": "0198f0a8-0000-7000-8000-000000000001", "name": "علی رضایی"}""", """{"id": "x"}""", "\"نام\"", "7", """[{"name": "علی"}]""", """{"name": 5}"""],
            ["us"] = ["""[{"type": "user", "id": "x", "name": "علی"}, {"id": "y"}, {"name": "رضا"}]""", """["متن"]""", "\"تنها\"", """{"name": "یک"}"""],
            ["f"] = ["""{"id": "x", "name": "نامه.pdf", "size": 10, "contentType": "application/pdf"}""", """{"id": "y"}"""],
            ["fs"] = ["""[{"id": "x", "name": "a.pdf"}, {"id": "y", "name": "ب.pdf"}]""", """[{"id": "z"}]"""],
        };
        // a line of text in every row: the JSON of a row stays within four times its text (the cut's bound of JSON)
        var line = "شرح ردیف برای سنجش آنچه خوانده می‌شود ۱۲";
        async Task<JsonNode> Db(string sql, object args) => JsonNode.Parse((await app.Database.Db.Scalar<string>(sql, args))!)!;
        async Task Same(string rows, params int[] rooms)
        {
            // the grid as the database holds it (its keys in jsonb's order), and what it sends
            var whole = await Db("select @v::jsonb::text", new { v = rows });
            foreach (var room in rooms)
            {
                var sent = await Db("select forms.excerpt_grid(@v::jsonb, @cols::jsonb, @room)::text", new { v = rows, cols, room });
                Assert.True(ValueText.GridText(grid, whole, null, room) == ValueText.GridText(grid, sent, null, room),
                    $"{room} characters of {rows[..Math.Min(rows.Length, 300)]}: {Readable(sent)[..Math.Min(Readable(sent).Length, 600)]}");
            }
        }
        // each kind of cell beside the line, in every row
        foreach (var (key, values) in variants)
            foreach (var value in values)
                await Same("[" + string.Join(", ", Enumerable.Repeat($$"""{"l": "{{line}}", "{{key}}": {{value}}}""", 300)) + "]", 1, 13, 100, 1000, 5000);
        // all of them in each row, a different mix from row to row
        await Same("[" + string.Join(", ", Enumerable.Range(0, 400).Select(i => "{" + string.Join(", ",
            variants.Select((v, k) => $"\"{v.Key}\": {v.Value[(i + k) % v.Value.Length]}").Prepend($"\"l\": \"{line}\"")) + "}")) + "]",
            50, 500, 5000, 20000, 100_000);

        // a list outside a grid: people by their names, options by their labels
        var lists = new (string Field, string Members)[]
        {
            ("people", """{"type": "user", "id": "x", "name": "علی رضایی"}, {"id": "y"}, "متن", {"name": 5}, {"type": "user", "id": "z", "name": "کاوه نیک‌سرشت"}"""),
            ("tags", "\"a\", \"b\", \"zz\", {\"x\": 1}, 5"),
        };
        foreach (var (field, members) in lists)
        {
            var f = schema.Field(field)!;
            var v = "[" + string.Join(", ", Enumerable.Repeat(members, 300)) + "]";
            var whole = await Db("select @v::jsonb::text", new { v });
            var text = ValueText.Display(f, whole);
            foreach (var room in new[] { 1, 10, 100, 1000, 100_000 })
            {
                var sent = await Db("select row_to_json(forms.excerpt_list(@v::jsonb, @how::jsonb, @room))::text", new { v, how = reads[field]!.ToJsonString(), room });
                var shown = ValueText.Display(f, sent["kept"]);
                Assert.Equal(text[..Math.Min(room, text.Length)], shown[..Math.Min(room, shown.Length)]);
                Assert.InRange(sent["chars"]!.GetValue<int>(), Math.Min(room, text.Length), text.Length);
            }
        }
    }

    /// <summary>
    /// The records found are answered when reading their excerpts' values is what runs out of the group's time: the values
    /// are read by a statement of their own (in the snapshot of the one that found the records), and only it is cut short.
    /// Before, they were read in the statement that found the records, which the time limit cancelled whole: records whose
    /// grids hold thousands of rows were never answered, however often searched again, though finding them takes
    /// milliseconds.
    /// <para>
    /// The group's time is a share of the time the values took in a search with time just before, and a try counts only when
    /// the database cut that statement short (57014 in the search's own flow while it ran). A busy machine (the suite's
    /// classes run together) may stall finding the records past the group's time, or the cut may come before the database
    /// read the values or once it read them all: such a try proves nothing either way, and is made again, the times measured
    /// afresh and the share widened or narrowed. Before, the time was only widened, while finding the records ran out of
    /// it, up to half of what the whole search had taken — which the same stall had stretched — so once the stall passed,
    /// the values were read within it and the test failed on every excerpt answered, though nothing was wrong.
    /// </para>
    /// </summary>
    [DbFact]
    public async Task TheRecordsFoundAreAnsweredWhenReadingTheirExcerptsRunsOutOfTime()
    {
        var s = await Init();
        var form = await FormsKit.Form(s.Admin, s.Workspace, "xcp_slow", """
            {"components":[
              {"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"textarea","key":"details","label":"شرح"},
              {"type":"grid","key":"lines","label":"گردش حساب","components":[
                {"type":"text","key":"a","label":"شرح ردیف"},
                {"type":"number","key":"b","label":"مبلغ"}
              ]}
            ],"settings":{"numbering":{"prefix":"EW-","digits":4},"titleTemplate":"{{subject}}"}}
            """);
        var ids = new List<string>();
        for (var i = 1; i <= SearchService.MaxLimit; i++)
            ids.Add(Id(await FormsKit.Create(s.Admin, form, new { subject = $"صورت‌حساب {i}", details = $"صورت‌حساب فیروزه‌فام شمارهٔ {i}" })));
        // statements of account imported into their grids: tens of thousands of short rows each, so an excerpt reads
        // over twenty thousand of them (its 100 000 characters, as far as four times that of JSON)
        await app.Database.Db.Exec("""
            update forms.records set data = jsonb_set(data, '{lines}', (
              select jsonb_agg(jsonb_build_object('a', 'ر', 'b', i % 10) order by i) from generate_series(1, 25000) i))
            where form_id = @form
            """, new { form });
        var who = As(s.AdminId, "sr_admin", admin: true);
        var withTime = new SearchLimits(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
        void Excerpted(JsonNode result)
        {
            Assert.Equal(ids.Order(), Ids(result, "records").Order());
            Assert.All(ids, id => Assert.StartsWith("شرح: صورت‌حساب فیروزه‌فام", ExcerptOf(Hit(result, "records", id)!).Text));
        }
        // the statement that reads the excerpts' values (the values of each record found, as the search asks for them)
        var reading = SearchService.ExcerptValues("r.data", "s.value");
        // the group's time: a share of the time the values took in the search with time just before — a third at first,
        // more while finding the records runs out of it, less while the values are read within it
        var share = 1.0 / 3;
        const int tries = 8;
        var tried = new List<string>();
        for (var attempt = 1; ; attempt++)
        {
            // with time, every record with its excerpt, its values read by a statement of their own
            var (whole, wholeRan) = await SearchWatched(who, "فیروزه‌فام", withTime);
            Excerpted(whole);
            var values = wholeRan.Statement(reading)
                ?? throw new Xunit.Sdk.XunitException("no statement of their own read the excerpts' values: " + wholeRan);
            var took = values.Stop - values.Start;
            var budget = took * share;
            var (cut, cutRan) = await SearchWatched(who, "فیروزه‌فام", new SearchLimits(TimeSpan.FromSeconds(60), budget));
            var timedOut = Group(cut, "records")["timedOut"]!.GetValue<bool>();
            var cutValues = cutRan.Statement(reading);
            if (cutValues is not null)
            {
                // the values are asked for once: a search that read them again after the cut would hide the statement the
                // database cut short from this test, which would then blame the machine
                Assert.True(cutRan.Count(reading) == 1, $"the excerpts' values were read {cutRan.Count(reading)} times in one search: {cutRan}");
                // the records were found, and their values asked for: however reading them ended, every record found is answered
                Assert.False(timedOut, $"the excerpts' values were asked for, and the records found were not answered: {Groups(cut)}");
                Assert.Equal(ids.Order(), Ids(cut, "records").Order());
                if (cutRan.Cancelled(cutValues, byDatabase: true))
                {
                    // reading the values ran out of the group's time: none with an excerpt
                    Assert.All(ids, id => Assert.Null(Hit(cut, "records", id)!["excerpt"]));
                    break;
                }
            }
            // nothing proven either way: finding the records stalled past the group's time, or the cut came before the
            // database read the values, or once it had read them all — tried again, the share widened or narrowed
            var tooShort = cutValues is null || cutRan.Cancelled(cutValues, byDatabase: false);
            tried.Add($"{budget.TotalMilliseconds:0} ms ({share:P0} of {took.TotalMilliseconds:0}): " + (
                timedOut ? "finding the records ran out of it"
                : cutValues is null ? "it ran out before the values were asked for"
                : tooShort ? "it ran out as the values were asked for, before the database read them"
                : $"the values were read whole in {(cutValues.Stop - cutValues.Start).TotalMilliseconds:0} ms, "
                  + $"{Group(cut, "records")["items"]!.AsArray().Count(i => i!["excerpt"] is not null)} excerpts answered"));
            share = tooShort ? Math.Min(share * 1.5, 0.75) : Math.Max(share / 2, 1.0 / 24);
            Assert.True(attempt < tries, $"in none of {tries} tries did the group's time cut short reading the excerpts' "
                + $"values of the records found — {string.Join("; ", tried)}: the machine is too busy for this test, or the "
                + "values are no longer read within the group's time");
        }
        // the connection the cut statement ran on is whole again: searched with time, every record with its excerpt
        Excerpted((await SearchWatched(who, "فیروزه‌فام", withTime)).Result);
    }

    /// <summary>
    /// A document's excerpt comes from the version the person reads: a reader of the published version sees its passage,
    /// never the newer draft's text nor a summary made of the draft, which those who read the draft see; a document of a
    /// library they may not read is neither found nor shown; a word written with a ZWNJ is marked whole when typed without it.
    /// </summary>
    [DbFact]
    public async Task ADocumentsExcerptComesFromTheVersionThePersonReads()
    {
        var s = await Init();
        var lib = await DocsApi.Library(s.Admin, s.Workspace, "xcp_lib", new { versioning = "major_minor" });
        var closed = await DocsApi.Library(s.Admin, s.Workspace, "xcp_closed");
        var lsid = (await s.Admin.GetJson($"/api/libraries/{lib}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(s.Admin, lsid, s.ClerkId, BuiltinLevels.ReadLevel.Id);
        const string published = "متن مصوب: مصوبهٔ زرین‌فام هیئت مدیره دربارهٔ ضمانت‌نامه‌های ارزی";
        const string drafted = "پیش‌نویس رازدار: مصوبهٔ زرین‌فام با بند پنهان";
        var doc = (await DocsApi.Upload(s.Admin, lib, "مصوبه-هیئت.txt", TestFiles.Utf8(published), query: "&publish=true"))["documentId"]!.GetValue<Guid>();
        (await DocsApi.NewVersion(s.Admin, doc, "مصوبه-هیئت.txt", TestFiles.Utf8(drafted))).EnsureSuccessStatusCode();
        var other = await DocsApi.UploadId(s.Admin, closed, "یادداشت-بسته.txt", "زرین‌فام محرمانه‌ترین سطر");
        await DocsApi.WaitJobs(app);
        var id = doc.ToString();

        var clerk = await Search(s.Clerk, "زرین‌فام");
        Assert.Equal([id], Ids(clerk, "documents"));
        var (text, marked) = ExcerptOf(Hit(clerk, "documents", id)!);
        Assert.Equal(published, text);
        Assert.Equal(["زرین‌فام"], marked);
        foreach (var never in new[] { "رازدار", "پنهان", "محرمانه‌ترین" })
            Assert.DoesNotContain(never, Groups(clerk));
        Assert.Empty(Ids(await Search(s.Clerk, "رازدار"), "documents"));
        // typed without its ZWNJs, the word is marked as it is written
        Assert.Equal(["ضمانت‌نامه‌های"], ExcerptOf(Hit(await Search(s.Clerk, "ضمانتنامه"), "documents", id)!).Marked);

        // the draft's reader sees the draft
        var admin = await Search(s.Admin, "زرین‌فام");
        Assert.Equal(new[] { id, other.ToString() }.Order(), Ids(admin, "documents").Order());
        var ofDraft = ExcerptOf(Hit(admin, "documents", id)!);
        Assert.Equal(drafted, ofDraft.Text);
        Assert.Equal(["زرین‌فام"], ofDraft.Marked);
        Assert.Equal(["رازدار"], ExcerptOf(Hit(await Search(s.Admin, "رازدار"), "documents", id)!).Marked);

        // a summary made of the draft: for the draft's readers only
        var draft = await DocsApi.CurrentVersion(s.Admin, doc);
        await app.Database.Db.Exec("update docs.documents set summary = @summary, summary_version_id = @draft where id = @doc",
            new { summary = "خلاصهٔ پیش‌نویس: زرین‌فام و شرط نهانی‌ترین", draft, doc });
        clerk = await Search(s.Clerk, "زرین‌فام");
        Assert.Equal(published, ExcerptOf(Hit(clerk, "documents", id)!).Text);
        Assert.DoesNotContain("نهانی‌ترین", Groups(clerk));
        Assert.Empty(Ids(await Search(s.Clerk, "نهانی‌ترین"), "documents"));
        var summary = ExcerptOf(Hit(await Search(s.Admin, "زرین‌فام"), "documents", id)!);
        Assert.Equal("خلاصه: خلاصهٔ پیش‌نویس: زرین‌فام و شرط نهانی‌ترین", summary.Text);
        Assert.Equal(["زرین‌فام"], summary.Marked);
    }

    // ------------------------------------------------------------------ cases, documents, forms, workspaces

    private async Task<(Guid Process, Guid Version)> Process(Setup s, string key)
    {
        var db = app.Database.Db;
        var securables = app.Services.GetRequiredService<Securables>();
        var wsSid = Guid.Parse((await s.Admin.GetJson($"/api/workspaces/{s.Workspace}"))["securableId"]!.GetValue<string>());
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            var sid = await securables.Create(tx, "process", wsSid, key, s.AdminId, s.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, status, current_version) values (@id, @ws, @sid, @key, @name, 'published', 1)
                """, new { id, ws = s.Workspace, sid, key, name = "فرایند " + key }));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.process_versions (id, process_id, version, bpmn_xml, model) values (@version, @id, 1, '<definitions/>', @model)",
                new { version, id, model = new Jsonb(JsonNode.Parse("""{"nodes":[],"flows":[]}""")) }));
        });
        app.Services.GetRequiredService<AccessService>().InvalidateSecurables();
        return (id, version);
    }

    private async Task<Guid> Case(Guid process, Guid version, string number, string title, Guid? participant)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("""
            insert into bpm.instances (id, process_id, version_id, number, title, status, started_at) values (@id, @process, @version, @number, @title, 'active', now());
            insert into bpm.participants (instance_id, user_id, role) select @id, @participant, 'initiator' where @participant::uuid is not null;
            """, new { id, process, version, number, title, participant });
        return id;
    }

    [DbFact]
    public async Task CasesByNumberAmongThoseThePersonMaySee()
    {
        var s = await Init();
        var (p, v) = await Process(s, "srch_proc");
        var own = await Case(p, v, "PRC-1405-000031", "پروندهٔ وام آزمون", s.ClerkId);
        var other = await Case(p, v, "PRC-1405-000032", "پروندهٔ وام آزمون", null);
        // exact number, Persian digits
        var hit = Group(await Search(s.Clerk, "prc-۱۴۰۵-۰۰۰۰۳۱"), "cases")["items"]!.AsArray().Single()!;
        Assert.Equal(own.ToString(), hit["id"]!.GetValue<string>());
        Assert.True(hit["exact"]!.GetValue<bool>());
        Assert.Equal($"/instances/{own}", hit["link"]!.GetValue<string>());
        Assert.Equal("فرایند srch_proc", hit["processName"]!.GetValue<string>());
        // a case they are no participant of is not found, by number nor by title
        Assert.Empty(Ids(await Search(s.Clerk, "PRC-1405-000032"), "cases"));
        Assert.Equal([own.ToString()], Ids(await Search(s.Clerk, "وام آزمون"), "cases"));
        // monitoring rights see every case of the process
        Assert.Equal(new[] { own.ToString(), other.ToString() }.Order(), Ids(await Search(s.Admin, "وام آزمون"), "cases").Order());
        Assert.Empty(Ids(await Search(s.Outsider, "PRC-1405-000031"), "cases"));
    }

    [DbFact]
    public async Task DocumentsThroughTheirReadScope()
    {
        var s = await Init();
        var open = await DocsApi.Library(s.Admin, s.Workspace, "srch_open");
        var closed = await DocsApi.Library(s.Admin, s.Workspace, "srch_closed");
        var lsid = (await s.Admin.GetJson($"/api/libraries/{open}"))["securableId"]!.GetValue<Guid>();
        await DocsApi.Grant(s.Admin, lsid, s.ClerkId, BuiltinLevels.ReadLevel.Id);
        var readable = await DocsApi.UploadId(s.Admin, open, "گزارش-کهربا.txt", "متن نخست");
        var secret = await DocsApi.UploadId(s.Admin, closed, "کهربا-محرمانه.txt", "متن دوم");
        var clerk = Group(await Search(s.Clerk, "کهربا"), "documents")["items"]!.AsArray();
        var doc = Assert.Single(clerk)!;
        Assert.Equal(readable.ToString(), doc["id"]!.GetValue<string>());
        Assert.Equal($"/documents/{readable}", doc["link"]!.GetValue<string>());
        Assert.Equal(new[] { readable.ToString(), secret.ToString() }.Order(), Ids(await Search(s.Admin, "کهربا"), "documents").Order());
        Assert.Empty(Ids(await Search(s.Outsider, "کهربا"), "documents"));
        // the content of the version the person reads
        await DocsApi.WaitJobs(app);
        var byContent = Ids(await Search(s.Clerk, "نخست"), "documents");
        Assert.Equal([readable.ToString()], byContent);
        Assert.Empty(Ids(await Search(s.Clerk, "دوم"), "documents"));
    }

    /// <summary>
    /// What reaches across workspaces — the header search, a question of every library — leaves an archived workspace's
    /// documents out; they are read at their own address, and found where a question names their workspace or library,
    /// still, and everywhere again once it is restored (docs/spec/MODULES.md).
    /// </summary>
    [DbFact]
    public async Task AnArchivedWorkspacesDocumentsAreFoundOnlyWhereTheyAreNamedUntilItIsRestored()
    {
        var s = await Init();
        var ws = await FormsKit.Workspace(s.Admin, "bayegani");
        var lib = await DocsApi.Library(s.Admin, ws, "bayegani_lib");
        var doc = (await DocsApi.UploadId(s.Admin, lib, "فیروزه-نهایی.txt", "مصوبه لاجوردی هیئت مدیره")).ToString();
        await DocsApi.WaitJobs(app);
        async Task<List<string>> Asked(string scope = "") =>
            (await s.Admin.GetJson("/api/rag/search?q=" + Uri.EscapeDataString("لاجوردی") + scope))["results"]!.AsArray()
                .Select(r => r!["documentId"]!.GetValue<string>()).Distinct().ToList();
        Assert.Equal([doc], Ids(await Search(s.Admin, "فیروزه"), "documents"));
        Assert.Equal([doc], await Asked());

        (await s.Admin.PostAsync($"/api/workspaces/{ws}/archive", null)).EnsureSuccessStatusCode();
        Assert.Empty(Ids(await Search(s.Admin, "فیروزه"), "documents"));
        Assert.Empty(await Asked());
        Assert.Equal([doc], await Asked($"&workspaceId={ws}"));
        Assert.Equal([doc], await Asked($"&libraryIds={lib}"));
        Assert.Equal(200, await s.Admin.GetAsync($"/api/documents/{doc}").Status());

        (await s.Admin.PostAsync($"/api/workspaces/{ws}/archive?restore=true", null)).EnsureSuccessStatusCode();
        Assert.Equal([doc], Ids(await Search(s.Admin, "فیروزه"), "documents"));
        Assert.Equal([doc], await Asked());
    }

    [DbFact]
    public async Task FormsAndWorkspacesThePersonMayBrowse()
    {
        var s = await Init();
        var forms = Group(await Search(s.Clerk, "srch"), "forms")["items"]!.AsArray();
        Assert.Equal(new[] { "srch_claims", "srch_loans", "srch_requests" }, forms.Select(f => f!["key"]!.GetValue<string>()).Order());
        Assert.Equal($"/forms/{s.Loans}/records", forms.Single(f => f!["key"]!.GetValue<string>() == "srch_loans")!["link"]!.GetValue<string>());
        // the clerk may browse none of the workspace itself
        Assert.Empty(Ids(await Search(s.Clerk, "srch"), "workspaces"));
        var ws = Group(await Search(s.Admin, "فضای srch"), "workspaces")["items"]!.AsArray().Single()!;
        Assert.Equal($"/workspaces/{s.Workspace}", ws["link"]!.GetValue<string>());
        Assert.Contains(s.Vault.ToString(), Ids(await Search(s.Admin, "srch_vault"), "forms"));
        Assert.Empty(Ids(await Search(s.Outsider, "srch"), "forms"));
    }

    [DbFact]
    public async Task SignedInOnly()
    {
        var anonymous = app.Client();
        Assert.Equal(401, await anonymous.GetAsync("/api/search?q=test").Status());
    }
}

/// <summary>The text the header search searches (<see cref="SearchService.Clean"/>).</summary>
public class SearchTextTests
{
    /// <summary>Every Bidi_Control character of Unicode — ALM, LRM, RLM, LRE…RLO, LRI…PDI: a number copied from a
    /// right-to-left page, or from a message that isolates it, carries some of them.</summary>
    public static readonly string[] BidiControls =
        ["؜", "‎", "‏", "‪", "‫", "‬", "‭", "‮", "⁦", "⁧", "⁨", "⁩"];

    [Fact]
    public void EveryBidiControlIsDroppedAndNothingElse()
    {
        foreach (var mark in BidiControls)
            Assert.True(SearchService.Clean($" {mark}SX-0001{mark} ") == "SX-0001", $"U+{(int)mark[0]:X4}");
        // a Persian word's half-space is no bidi control: it stays (the search reads it as a space)
        Assert.Equal("می‌خواهم", SearchService.Clean("می‌خواهم"));
    }
}
