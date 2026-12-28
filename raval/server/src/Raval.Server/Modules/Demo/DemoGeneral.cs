using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Seed;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Demo;

/// <summary>
/// Two forms of the default workspace «فضای عمومی» (<see cref="Seeder.DefaultWorkspaceId"/>, which everyone may submit to)
/// that every person of the demo fills, so that «فرم‌های من» on anyone's home page is never empty: the help desk
/// «درخواست پشتیبانی فناوری اطلاعات» — a list with a status workflow (ثبت‌شده → در حال بررسی → حل‌شده / بسته, moved by the
/// IT support role and the head of infrastructure) whose default view is a board on that status — and the short form
/// «صندوق پیشنهادها», which the managers read. <see cref="SeedCases"/> adds a few requests in each status and suggestions,
/// each by its own person. The scenario tests (tests/Raval.Tests/Demo/DemoGeneralTests.cs) read the constants here.
/// </summary>
public sealed class DemoGeneral : IDemoWorkspace
{
    /// <summary>The default workspace's key (Core/Seed/Seeder.cs makes it on every installation).</summary>
    public const string WorkspaceKey = "general";

    /// <summary>The help desk list «درخواست پشتیبانی فناوری اطلاعات».</summary>
    public const string HelpDeskKey = "it-support-request";
    /// <summary>The form «صندوق پیشنهادها».</summary>
    public const string SuggestionsKey = "suggestion-box";

    /// <summary>The help desk: its statuses (values of <see cref="StatusField"/>), transitions and board view.</summary>
    public static class HelpDesk
    {
        public const string Name = "درخواست پشتیبانی فناوری اطلاعات";
        public const string StatusField = "status";
        /// <summary>ثبت‌شده: where every request starts.</summary>
        public const string Registered = "registered";
        /// <summary>در حال بررسی: support has taken it.</summary>
        public const string InProgress = "inProgress";
        /// <summary>حل‌شده: done, with what was done (resolution).</summary>
        public const string Resolved = "resolved";
        /// <summary>بسته: closed without a fix (a duplicate, outside IT's remit), with the reason (resolution).</summary>
        public const string Closed = "closed";
        /// <summary>registered → inProgress (naming the expert).</summary>
        public const string StartTransition = "start";
        /// <summary>registered or inProgress → resolved, saying what was done.</summary>
        public const string ResolveTransition = "resolve";
        /// <summary>registered or inProgress → closed, saying why.</summary>
        public const string CloseTransition = "close";
        /// <summary>resolved → inProgress, when the problem comes back.</summary>
        public const string ReopenTransition = "reopen";
        /// <summary>The shared default view: a board whose columns are the statuses.</summary>
        public const string BoardName = "بورد درخواست‌ها";
        /// <summary>Who moves requests: the holders of this business role, and <see cref="Head"/>.</summary>
        public const string SupportRole = "it-support";
        public const string Head = "infra.head";
    }

    public const string SuggestionsName = "صندوق پیشنهادها";

    public int Order => 40;
    public string Key => WorkspaceKey;

    // ============================================================================================ Seed
    public async Task Seed(DemoContext ctx, CancellationToken ct)
    {
        // everyone submits to the default workspace already (Seeder); each form keeps who else may do what
        var helpDesk = await ctx.CreateForm(WorkspaceKey, HelpDeskKey, HelpDesk.Name, HelpDeskList(ctx), kind: "list",
            description: "خرابی رایانه، چاپگر و شبکه، نصب نرم‌افزار و درخواست دسترسی", icon: "tool", ct: ct);
        await ctx.Grant(helpDesk.SecurableId, DemoPrincipal.Role(HelpDesk.SupportRole), "edit",
            "پشتیبانی فناوری اطلاعات درخواست‌ها را بررسی و رسیدگی می‌کند", ct: ct);
        await ctx.Grant(helpDesk.SecurableId, DemoPrincipal.Unit("it-infra", includeSubUnits: true), "edit",
            "ادارهٔ زیرساخت و شبکه درخواست‌های پشتیبانی را اداره می‌کند", ct: ct);
        await ctx.With(DemoSeeder.AdminUsername, async (sp, who) =>
        {
            var form = await sp.GetRequiredService<FormStore>().Get(helpDesk.Id, ct) ?? throw new InvalidOperationException($"demo: no form «{HelpDeskKey}»");
            await sp.GetRequiredService<ViewStore>().Create(who, form, new ViewInput(HelpDesk.BoardName, Shared: true, Board(), IsDefault: true), ct);
        });

        var suggestions = await ctx.CreateForm(WorkspaceKey, SuggestionsKey, SuggestionsName, SuggestionForm(),
            description: "پیشنهاد برای بهتر شدن خدمات، روش‌های کار و محیط کار", icon: "bulb", ct: ct);
        await ctx.Grant(suggestions.SecurableId, DemoPrincipal.Group("managers"), "read", "مدیران پیشنهادهای کارکنان را می‌خوانند", ct: ct);
    }

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>The help desk list and its workflow: support (the it-support role and the head of infrastructure) takes a
    /// request, resolves it or closes it saying why, and reopens one whose problem came back; the requester's part is the
    /// request itself (what support writes shows once the request has left «ثبت‌شده»).</summary>
    private static JsonObject HelpDeskList(DemoContext ctx)
    {
        var support = $$"""
            {"type": "role", "id": "{{ctx.Role(HelpDesk.SupportRole)}}", "name": "مسئول تجهیزات و دسترسی‌ها"},
            {"type": "user", "id": "{{ctx.User(HelpDesk.Head)}}", "name": "{{ctx.NameOf(HelpDesk.Head)}}"}
            """;
        return Json("""
            {
              "components": [
                {"type": "text", "key": "subject", "label": "موضوع", "required": true, "width": 16, "validation": {"maxLength": 150}},
                {"type": "select", "key": "category", "label": "نوع درخواست", "required": true, "width": 8,
                 "options": [{"value": "hardware", "label": "رایانه و تجهیزات"}, {"value": "software", "label": "نرم‌افزار و سامانه‌ها"},
                             {"value": "network", "label": "شبکه و اینترنت"}, {"value": "access", "label": "حساب کاربری و دسترسی"},
                             {"value": "printer", "label": "چاپگر و اسکنر"}, {"value": "other", "label": "سایر"}]},
                {"type": "select", "key": "priority", "label": "فوریت", "required": true, "width": 8, "default": "normal",
                 "options": [{"value": "low", "label": "کم"}, {"value": "normal", "label": "عادی"}, {"value": "high", "label": "زیاد"},
                             {"value": "critical", "label": "بحرانی"}]},
                {"type": "text", "key": "phone", "label": "تلفن داخلی", "width": 8,
                 "validation": {"pattern": "^[0-9]{3,5}$", "patternMessage": "تلفن داخلی سه تا پنج رقم است."}},
                {"type": "text", "key": "assetTag", "label": "شمارهٔ اموال دستگاه", "width": 8, "validation": {"maxLength": 30}},
                {"type": "textarea", "key": "description", "label": "شرح مشکل یا درخواست", "required": true, "validation": {"maxLength": 2000}},
                {"type": "file", "key": "screenshot", "label": "تصویر خطا", "accept": ".png,.jpg,.jpeg,.pdf", "maxSizeMb": 5},
                {"type": "select", "key": "status", "label": "وضعیت", "required": true, "width": 8, "default": "registered",
                 "options": [{"value": "registered", "label": "ثبت‌شده"}, {"value": "inProgress", "label": "در حال بررسی"},
                             {"value": "resolved", "label": "حل‌شده"}, {"value": "closed", "label": "بسته"}]},
                {"type": "user", "key": "expert", "label": "کارشناس پشتیبانی", "width": 8, "visibleIf": "status != 'registered'"},
                {"type": "textarea", "key": "resolution", "label": "شرح اقدام یا علت بستن", "visibleIf": "status != 'registered'",
                 "validation": {"maxLength": 2000}}
              ],
              "workflow": {
                "field": "status",
                "initial": "registered",
                "statuses": [
                  {"value": "registered", "category": "todo", "color": "blue"},
                  {"value": "inProgress", "category": "doing", "color": "orange"},
                  {"value": "resolved", "category": "done", "color": "green"},
                  {"value": "closed", "category": "done", "color": "default"}
                ],
                "transitions": [
                  {"id": "start", "label": "شروع بررسی", "from": ["registered"], "to": "inProgress", "who": [__SUPPORT__], "screen": ["expert"]},
                  {"id": "resolve", "label": "حل شد", "from": ["registered", "inProgress"], "to": "resolved", "who": [__SUPPORT__],
                   "screen": ["expert", "resolution"], "require": ["resolution"]},
                  {"id": "close", "label": "بستن درخواست", "from": ["registered", "inProgress"], "to": "closed", "who": [__SUPPORT__],
                   "screen": ["resolution"], "require": ["resolution"]},
                  {"id": "reopen", "label": "بازگشایی", "from": ["resolved"], "to": "inProgress", "who": [__SUPPORT__]}
                ]
              },
              "settings": {"numbering": {"enabled": true, "prefix": "IT", "digits": 4}, "titleTemplate": "{{subject}}"}
            }
            """.Replace("__SUPPORT__", support, StringComparison.Ordinal));
    }

    /// <summary>
    /// The help desk's default view: a board on the status (columns: its four statuses), cards coloured by urgency. A card
    /// shows the request's number under its title of itself, so its fields leave the number out.
    /// </summary>
    private static JsonObject Board() => Json("""
        {
          "layout": "board",
          "columns": ["$number", "subject", "category", "priority", "status", "expert", "$createdBy", "$createdAt"],
          "sort": [{"field": "$createdAt", "dir": "desc"}],
          "pageSize": 50,
          "board": {"field": "status", "cardFields": ["category", "$createdBy", "expert"], "colorField": "priority"}
        }
        """);

    private static JsonObject SuggestionForm() => Json("""
        {
          "components": [
            {"type": "text", "key": "title", "label": "عنوان پیشنهاد", "required": true, "width": 16, "validation": {"maxLength": 150}},
            {"type": "select", "key": "area", "label": "حوزهٔ پیشنهاد", "required": true, "width": 8,
             "options": [{"value": "customers", "label": "خدمات به مشتریان"}, {"value": "processes", "label": "فرایندها و روش‌های کار"},
                         {"value": "technology", "label": "فناوری و سامانه‌ها"}, {"value": "costs", "label": "کاهش هزینه‌ها"},
                         {"value": "workplace", "label": "رفاه و محیط کار"}, {"value": "other", "label": "سایر"}]},
            {"type": "textarea", "key": "current", "label": "وضع موجود", "validation": {"maxLength": 1000}},
            {"type": "textarea", "key": "proposal", "label": "شرح پیشنهاد", "required": true, "validation": {"maxLength": 2000}},
            {"type": "textarea", "key": "benefits", "label": "نتیجه و سود مورد انتظار", "validation": {"maxLength": 1000}},
            {"type": "file", "key": "attachment", "label": "پیوست", "accept": ".pdf,.docx,.xlsx,.png,.jpg,.jpeg", "maxSizeMb": 10}
          ],
          "settings": {"numbering": {"enabled": true, "prefix": "SG", "digits": 4}, "titleTemplate": "{{title}}"}
        }
        """);

    // ============================================================================================ sample data
    public async Task SeedCases(DemoContext ctx, CancellationToken ct)
    {
        await HelpDeskRequests(ctx, ct);
        await Suggestions(ctx, ct);
    }

    /// <summary>Requests by different people over the last two weeks, moved along the workflow by the head of infrastructure
    /// (who holds the it-support role) within hours or a day: one in each status, one of them resolved straight from
    /// «ثبت‌شده».</summary>
    private static async Task HelpDeskRequests(DemoContext ctx, CancellationToken ct)
    {
        const string head = HelpDesk.Head;
        await ctx.At(-9, "08:20", ct);
        var slow = await Request(ctx, "dev.ghasemi", "کندی شدید رایانه پس از به‌روزرسانی ویندوز", "hardware", "high", "2241", "PC-1404-0311",
            "از دیروز پس از نصب به‌روزرسانی‌ها، باز شدن محیط توسعه چند دقیقه طول می‌کشد و رایانه مدام هنگ می‌کند.", ct);
        await ctx.At(-9, "09:05", ct);
        var v = await Move(ctx, head, slow, new JsonObject { ["expert"] = ctx.UserValue(head) }, HelpDesk.InProgress, ct);
        await ctx.At(-8, "14:30", ct);
        await Move(ctx, head, slow with { Version = v }, new JsonObject
        {
            ["resolution"] = "دیسک سخت رایانه رو به خرابی بود؛ با دیسک SSD جایگزین و سیستم‌عامل و ابزارها دوباره نصب شد.",
        }, HelpDesk.Resolved, ct);

        await ctx.At(-6, "10:40", ct);
        var share = await Request(ctx, "pm.hosseini", "دسترسی به پوشهٔ مشترک پروژهٔ بانکداری باز", "access", "normal", "2318", null,
            "برای دو کارشناس تازهٔ پروژه دسترسی خواندن و نوشتن به پوشهٔ مشترک پروژهٔ PRJ-101 لازم است.", ct);
        await ctx.At(-6, "13:15", ct);
        await Move(ctx, head, share, new JsonObject { ["expert"] = ctx.UserValue(head) }, HelpDesk.InProgress, ct);

        await ctx.At(-3, "11:20", ct);
        await Request(ctx, "hr.expert", "گیر کردن کاغذ در چاپگر طبقهٔ دوم", "printer", "normal", "2107", "PR-1402-0045",
            "چاپگر مشترک امور کارکنان در هر چاپ چندبرگی کاغذ را گیر می‌اندازد.", ct);

        await ctx.At(-2, "09:30", ct);
        var software = await Request(ctx, "fin.acc", "نصب نرم‌افزار صورت‌های مالی روی رایانهٔ شخصی", "software", "low", "2412", null,
            "نسخهٔ آزمایشی یک نرم‌افزار تهیهٔ صورت‌های مالی برای مقایسه با سامانهٔ فعلی لازم است.", ct);
        await ctx.At(-1, "10:10", ct);
        await Move(ctx, head, software, new JsonObject
        {
            ["resolution"] = "این نرم‌افزار در فهرست نرم‌افزارهای مجاز بانک نیست؛ درخواست ارزیابی آن از مسیر معاونت مالی به کمیتهٔ فناوری فرستاده شود.",
        }, HelpDesk.Closed, ct);

        await ctx.At(-1, "08:15", ct);
        var scanner = await Request(ctx, "sec.archive", "قطع شدن اسکنر دبیرخانه از شبکه", "network", "critical", "2011", "SC-1401-0007",
            "اسکنر دبیرخانه هر چند دقیقه از شبکه جدا می‌شود و ثبت نامه‌های وارده متوقف شده است.", ct);
        await ctx.At(-1, "09:40", ct);
        await Move(ctx, head, scanner, new JsonObject
        {
            ["expert"] = ctx.UserValue(head), ["resolution"] = "نشانی IP اسکنر با دستگاه دیگری تداخل داشت؛ نشانی ثابت تازه داده شد.",
        }, HelpDesk.Resolved, ct);
    }

    private sealed record Saved(Guid Id, int Version);

    private static async Task<Saved> Request(DemoContext ctx, string username, string subject, string category, string priority, string phone,
        string? assetTag, string description, CancellationToken ct)
    {
        var data = new JsonObject
        {
            ["subject"] = subject, ["category"] = category, ["priority"] = priority, ["phone"] = phone, ["description"] = description,
        };
        if (assetTag is not null) data["assetTag"] = assetTag;
        var r = await ctx.AddRecord(username, HelpDeskKey, data, ct: ct);
        return new Saved(r.RecordId, r.Version);
    }

    /// <summary>Moves a request to <paramref name="status"/> as a board does (<see cref="DemoPmoHelpers.ChangeRecord"/>: the
    /// workflow decides who may), with what the transition's screen fills.</summary>
    private static Task<int> Move(DemoContext ctx, string username, Saved request, JsonObject set, string status, CancellationToken ct)
    {
        set[HelpDesk.StatusField] = status;
        return ctx.ChangeRecord(username, HelpDeskKey, request.Id, request.Version, set, ct);
    }

    /// <summary>Three suggestions over the last three weeks.</summary>
    private static async Task Suggestions(DemoContext ctx, CancellationToken ct)
    {
        await ctx.At(-15, "12:40", ct);
        await ctx.AddRecord("hr.training", SuggestionsKey, new JsonObject
        {
            ["title"] = "کلاس‌های کوتاه آنلاین پیش از شروع ساعت کاری", ["area"] = "workplace",
            ["current"] = "دوره‌های آموزشی حضوری‌اند و کارکنان شعب برای شرکت در آن‌ها باید ساعت‌ها از کار دور باشند.",
            ["proposal"] = "دوره‌های کوتاه سی‌دقیقه‌ای به‌صورت آنلاین و پیش از شروع ساعت کاری برگزار شود و ضبط آن‌ها در دسترس بماند.",
            ["benefits"] = "پوشش آموزشی بیشتر بدون تعطیلی باجه‌ها و کاهش هزینهٔ رفت‌وآمد",
        }, ct: ct);
        await ctx.At(-8, "10:05", ct);
        await ctx.AddRecord("dev.ghasemi", SuggestionsKey, new JsonObject
        {
            ["title"] = "نوبت‌دهی اینترنتی برای خدمات حضوری شعب", ["area"] = "customers",
            ["current"] = "مشتریان برای خدمات حضوری مانند افتتاح حساب یا صدور دسته‌چک گاه بیش از یک ساعت در صف می‌مانند.",
            ["proposal"] = "در همراه‌بانک نوبت حضوری با انتخاب شعبه و ساعت گرفته شود و پیامک یادآوری فرستاده شود.",
            ["benefits"] = "کاهش زمان انتظار، پخش بار شعب در طول روز و رضایت بیشتر مشتریان",
        }, ct: ct);
        await ctx.At(-4, "13:45", ct);
        await ctx.AddRecord("fin.treasury", SuggestionsKey, new JsonObject
        {
            ["title"] = "حذف چاپ رسید کاغذی تراکنش‌های داخلی", ["area"] = "costs",
            ["proposal"] = "رسید تراکنش‌های داخلی میان واحدها به‌جای چاپ، به‌صورت فایل در پروندهٔ الکترونیکی هر تراکنش نگهداری شود.",
            ["benefits"] = "صرفه‌جویی در کاغذ و جوهر و بایگانی ساده‌تر",
        }, ct: ct);
    }
}
