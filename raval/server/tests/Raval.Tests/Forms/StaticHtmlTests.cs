using System.Text.Json.Nodes;
using Dapper;
using Raval.Modules.Forms.Model;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>The static HTML of «متن ثابت» components keeps only the allowlist on the server (StaticHtml) as in the browser
/// (web/src/components/forms/tests/sanitize.test.ts), whatever wraps it, when a schema is saved, restored and published.</summary>
public class StaticHtmlTests(TestApp app) : IClassFixture<TestApp>
{
    private static string Wrap(string inner, int n, string tag = "section") =>
        string.Concat(Enumerable.Repeat($"<{tag}>", n)) + inner + string.Concat(Enumerable.Repeat($"</{tag}>", n));

    private const string Nasty = """<img src=x onerror="alert(1)"><div style="position:fixed;inset:0">جعلی</div><b onclick="x()">پررنگ</b>""";

    [Fact]
    public void ContentIsCleanedHoweverDeeplyItIsWrapped()
    {
        foreach (var n in new[] { 1, 5, 6, 12, 40 })
            Assert.Equal("<div>جعلی</div><b>پررنگ</b>", StaticHtml.Sanitize(Wrap(Nasty, n)));
        Assert.Equal("<div><span><u>زیر</u></span></div>", StaticHtml.Sanitize(
            """<article class="x"><div id="a"><main><span style="color:red"><font color="red"><u title="t">زیر</u></font></span></main></div></article>"""));
        // unbalanced markup comes out balanced; deep nesting is bounded
        Assert.Equal("<p><b>باز</b></p>", StaticHtml.Sanitize("<p><b>باز"));
        Assert.Equal("<b>x</b>", StaticHtml.Sanitize("</div></b><b>x</i>"));
        var deep = StaticHtml.Sanitize(Wrap("ته", 5000, "div"));
        Assert.Contains("ته", deep);
        Assert.True(deep.Split("<div>").Length - 1 <= 100);
    }

    [Fact]
    public void ScriptsStylesAndEmbeddedContentAreDroppedWithWhatIsInThem()
    {
        Assert.Equal("<p>الف</p>ج", StaticHtml.Sanitize(
            """<p>الف</p><script>alert(1)</script><style>body{display:none}</style><iframe src="/x"></iframe><svg><a href="/y"><text>ب</text></a></svg><math><mi>x</mi></math><template><b>t</b></template>ج"""));
        Assert.Equal("متن", StaticHtml.Sanitize(Wrap("<script>alert(1)</script>متن", 8)));
        // raw text runs to its own end tag: markup inside a script or a textarea is not read
        Assert.Equal("پس", StaticHtml.Sanitize("""<script>var s = "<b onclick=y>";</script><textarea><img src=x onerror=alert(1)></textarea>پس"""));
        Assert.Equal("", StaticHtml.Sanitize("<SCRIPT>alert(1)</SCRIPT >"));
        Assert.Equal("قبل", StaticHtml.Sanitize("قبل<plaintext><b>x</b>"));
        Assert.Equal("<b>ب</b>", StaticHtml.Sanitize("<svg/><b>ب</b>"));
    }

    [Fact]
    public void OnlySafeLinksAreKeptAndTheyOpenInANewTab()
    {
        Assert.Equal("""<a href="https://bank.ir/x?a=1&amp;b=2" target="_blank" rel="noopener noreferrer">پیوند</a>""",
            StaticHtml.Sanitize("""<a onclick="y()" href="https://bank.ir/x?a=1&amp;b=2" style="z">پیوند</a>"""));
        Assert.Equal("""<a href="/forms/x" target="_blank" rel="noopener noreferrer">داخلی</a><a href="mailto:a@b.ir" target="_blank" rel="noopener noreferrer">نامه</a>""",
            StaticHtml.Sanitize("""<a href='/forms/x'>داخلی</a><a href=mailto:a@b.ir>نامه</a>"""));
        foreach (var href in new[] { "javascript:alert(1)", " JaVaScRiPt:alert(1)", "java\tscript:alert(1)", "&#106;avascript:alert(1)", "&#106avascript:alert(1)", "data:text/html,<b>x</b>", "vbscript:x" })
            Assert.Equal("""<a target="_blank" rel="noopener noreferrer">بد</a>""", StaticHtml.Sanitize($"""<a href="{href}">بد</a>"""));
        // a quoted '>' does not end the tag
        Assert.Equal("""<a target="_blank" rel="noopener noreferrer">x</a>""", StaticHtml.Sanitize("""<a title="a>b" href="javascript:x">x</a>"""));
    }

    [Fact]
    public void TextEntitiesAndCommentsStaySafe()
    {
        Assert.Equal("۱ &lt; ۲ &amp; <b>۳</b> &gt; ۲", StaticHtml.Sanitize("۱ &lt; ۲ &amp; <b>۳</b> > ۲<!-- <img src=x onerror=alert(1)> -->"));
        Assert.Equal("a &amp; b &nbsp;c &#1600; &lt; 3 &lt;ب", StaticHtml.Sanitize("a & b &nbsp;c &#1600; < 3 <ب"));
        Assert.Equal("پیش", StaticHtml.Sanitize("پیش<!-- باز <script>"));
        Assert.Equal("", StaticHtml.Sanitize("<b onclick=\"x"));
        Assert.Equal("", StaticHtml.Sanitize(null));
    }

    [Fact]
    public void EveryHtmlComponentOfASchemaIsCleaned()
    {
        var schema = JsonNode.Parse($$"""
            {"components":[
              {"type":"html","key":"intro","content":{{JsonValue.Create(Wrap(Nasty, 6))!.ToJsonString()}}},
              {"type":"text","key":"name","label":"<b onclick=x>نام</b>","content":"<i onclick=y>نه</i>"},
              {"type":"tabs","key":"t","tabs":[{"key":"a","label":"الف","components":[
                {"type":"columns","key":"c","columns":[{"components":[{"type":"html","key":"deep","content":"<p style=\"x\">عمیق</p>"}]}]}]}]}
            ]}
            """)!;
        Assert.True(StaticHtml.CleanSchema(schema));
        Assert.Equal("<div>جعلی</div><b>پررنگ</b>", schema["components"]![0]!["content"]!.GetValue<string>());
        Assert.Equal("<p>عمیق</p>", schema["components"]![2]!["tabs"]![0]!["components"]![0]!["columns"]![0]!["components"]![0]!["content"]!.GetValue<string>());
        // only html components carry HTML: other text is shown as text and stays as typed
        Assert.Equal("<b onclick=x>نام</b>", schema["components"]![1]!["label"]!.GetValue<string>());
        Assert.Equal("<i onclick=y>نه</i>", schema["components"]![1]!["content"]!.GetValue<string>());
        Assert.False(StaticHtml.CleanSchema(schema));
    }

    [DbFact]
    public async Task SavingPublishingAndRestoringKeepOnlyTheAllowlist()
    {
        try { await app.CreateUser("html_admin", admin: true); } catch (Npgsql.PostgresException) { }
        var admin = await app.Login("html_admin");
        var ws = await FormsKit.Workspace(admin, "html-ws");
        var content = JsonValue.Create(Wrap(Nasty, 6))!.ToJsonString();
        var formId = await FormsKit.Form(admin, ws, "html-form", $$"""{"components":[{"type":"html","key":"intro","content":{{content}}},{"type":"text","key":"name","label":"نام"}]}""", publish: false);

        // saved: the draft keeps only the allowlist
        var detail = await admin.GetJson($"/api/forms/{formId}");
        Assert.Equal("<div>جعلی</div><b>پررنگ</b>", detail["draftSchema"]!["components"]![0]!["content"]!.GetValue<string>());

        // a draft stored before the server cleaned it is cleaned when it is published
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("""
                update forms.forms set draft_schema = jsonb_set(draft_schema, '{components,0,content}', to_jsonb(@raw::text)) where id = @formId
                """, new { formId, raw = Wrap(Nasty, 7) });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "اول" });
        await using (var c = await app.Database.Db.OpenAsync())
        {
            var stored = await c.ExecuteScalarAsync<string>("select schema->'components'->0->>'content' from forms.form_versions where form_id = @formId and version = 1", new { formId });
            Assert.Equal("<div>جعلی</div><b>پررنگ</b>", stored);
            // a version published before the fix: served cleaned, restored into the draft cleaned
            await c.ExecuteAsync("""
                insert into forms.form_versions (form_id, version, schema, published_by, note)
                select form_id, 2, jsonb_set(schema, '{components,0,content}', to_jsonb(@raw::text)), published_by, 'قدیمی' from forms.form_versions where form_id = @formId and version = 1
                """, new { formId, raw = Wrap(Nasty, 9) });
        }
        var v2 = await admin.GetJson($"/api/forms/{formId}/schema?version=2");
        Assert.Equal("<div>جعلی</div><b>پررنگ</b>", v2["schema"]!["components"]![0]!["content"]!.GetValue<string>());
        await admin.PostJson($"/api/forms/{formId}/versions/2/restore", new { });
        detail = await admin.GetJson($"/api/forms/{formId}");
        Assert.Equal("<div>جعلی</div><b>پررنگ</b>", detail["draftSchema"]!["components"]![0]!["content"]!.GetValue<string>());
    }
}
