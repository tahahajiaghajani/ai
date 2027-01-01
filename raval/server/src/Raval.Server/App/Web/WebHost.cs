using System.Net;
using System.Text;
using Raval.App;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Storage;
using Raval.Modules.Admin;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Bpm.Connectors;

namespace Raval.App.Web;

/// <summary>How <see cref="ServerHost"/> is built for the web edition (docs/spec/WEB.md): its services, which of the modules'
/// loops run, the middlewares of its own, and the page shown while its environment is not complete.</summary>
public static class WebHost
{
    /// <summary>Loops that do not run here, with what does their work. A process that is paused between requests would leave
    /// each in the middle of its turn, and the database would be asked every second of every instance.</summary>
    internal static readonly IReadOnlyDictionary<Type, string> Off = new Dictionary<Type, string>
    {
        [typeof(StartupTasks)] = "WebStart: the first requests wait for the migrations instead of the process's start",
        [typeof(JobWorker)] = "WebWork: passes over the queue inside requests",
        [typeof(AuditSealer)] = "WebWork: at the end of each pass",
        [typeof(LiveConnections)] = "LiveFeed: there is no hub, browsers ask for the news",
        [typeof(SessionListener)] = "WebCaches: changes are read from the database before a request",
        [typeof(HealthAlertService)] = "WebWork: the alerts' round is upkeep of a pass",
        [typeof(LlamaRuntime)] = "no model runs in the container",
        [typeof(ProxyWatch)] = "requests come from the host's own proxy, which names the client",
        [typeof(CredentialMoveAtStart)] = "process models older than the web edition: its database has none",
    };

    /// <summary>Loops that run while the process does: they touch the database seldom and nothing is lost when they stop
    /// half-way.</summary>
    internal static readonly IReadOnlyDictionary<Type, string> On = new Dictionary<Type, string>
    {
        [typeof(ResourceGovernor)] = "memory and processor, sampled in the process",
        [typeof(AiBackground)] = "the AI scheduler's clock: calls wait in it only while requests do",
        [typeof(AiUsageRecorder)] = "flushed at the end of each request as well (IWebFlush)",
        [typeof(DbLimitsRefresher)] = "the settings' limits; WebCaches reads them at once after a change",
    };

    /// <summary>The service a hosted service's registration makes: its type, also of one registered with a factory.</summary>
    internal static Type? HostedType(ServiceDescriptor d) =>
        d.ServiceType != typeof(IHostedService) ? null
        : d.ImplementationType ?? d.ImplementationInstance?.GetType()
          ?? (d.ImplementationFactory?.GetType().GenericTypeArguments is [_, var made] ? made : null);

    /// <summary>After every module has registered its services: the loops that do not run here are taken out again.</summary>
    internal static void ConfigureServices(IServiceCollection s)
    {
        foreach (var d in s.Where(d => HostedType(d) is { } t && Off.ContainsKey(t)).ToList()) s.Remove(d);
        s.AddSingleton<BlobContent>();
        s.AddSingleton<LiveFeed>();
        s.AddSingleton<WebUploads>();
        s.AddSingleton<WebCaches>();
        s.AddSingleton<WebStart>();
        s.AddSingleton<WebWork>();
        s.AddSingleton<IWebUpkeep>(sp => sp.GetRequiredService<HealthAlertService>());
    }

    // ------------------------------------------------------------------------------ middlewares

    /// <summary>
    /// The client as the host's proxy names it. The proxy writes these headers itself and overwrites what a client sent, and
    /// the container is reached through it only, so they are believed without a list of proxies; a request without them is
    /// never taken for one from the server's own console.
    /// </summary>
    internal static Task Client(HttpContext ctx, RequestDelegate next)
    {
        var h = ctx.Request.Headers;
        var ip = Address(h["X-Vercel-Forwarded-For"]) ?? Address(h["X-Real-IP"]) ?? Address(h["X-Forwarded-For"]) ?? ctx.Connection.RemoteIpAddress;
        ctx.Connection.RemoteIpAddress = ip is null || IPAddress.IsLoopback(ip) ? IPAddress.Any : ip;
        if (string.Equals(First(h["X-Forwarded-Proto"]), "https", StringComparison.OrdinalIgnoreCase)) ctx.Request.Scheme = "https";
        return next(ctx);

        static string? First(Microsoft.Extensions.Primitives.StringValues v) => v.ToString().Split(',')[0].Trim() is { Length: > 0 } s ? s : null;
        static IPAddress? Address(Microsoft.Extensions.Primitives.StringValues v) => IPAddress.TryParse(First(v), out var ip) ? ip : null;
    }

    /// <summary>A file of the web app may be kept by the host's network (CDN) for as long as this release is the one served.</summary>
    internal const string StaticFiles = "public, max-age=3600, s-maxage=86400";

    /// <summary>An answer larger than the host sends whole (4.5 MB) is sent as a stream: without its length, which makes it
    /// chunked.</summary>
    internal static Task Streamed(HttpContext ctx, RequestDelegate next)
    {
        ctx.Response.OnStarting(() =>
        {
            if (ctx.Response.ContentLength > 4_000_000) ctx.Response.ContentLength = null;
            return Task.CompletedTask;
        });
        return next(ctx);
    }

    /// <summary>Administration of a machine of one's own: there is none here (the pages leave these out: `edition` of
    /// /api/meta).</summary>
    private static readonly (string Path, string Instead)[] NotHere =
    [
        ("/api/admin/backups", "در نسخهٔ وب، پشتیبان از پایگاه دادهٔ Supabase گرفته می‌شود (راهنمای راه‌اندازی، بخش پشتیبان)."),
        ("/api/admin/hardware", "نسخهٔ وب روی Vercel اجرا می‌شود و سخت‌افزاری برای تنظیم ندارد."),
        ("/api/admin/key-escrow", "در نسخهٔ وب، کلید اصلی همان متغیر APP_SECRET در Vercel است؛ نسخه‌ای از آن را جای امنی نگه دارید."),
        ("/api/admin/antivirus", "نسخهٔ وب ضدویروس محلی ندارد."),
        ("/api/admin/directory", "نسخهٔ وب به Active Directory شبکهٔ داخلی دسترسی ندارد."),
        ("/api/ai/admin/runtime", "در نسخهٔ وب مدل محلی اجرا نمی‌شود؛ سرویس هوش مصنوعی را در «هوش مصنوعی ← Google AI Studio» وصل کنید."),
        ("/api/ai/admin/models", "در نسخهٔ وب مدل محلی اجرا نمی‌شود؛ سرویس هوش مصنوعی را در «هوش مصنوعی ← Google AI Studio» وصل کنید."),
    ];

    internal static Task Here(HttpContext ctx, RequestDelegate next)
    {
        foreach (var (path, instead) in NotHere)
            if (ctx.Request.Path.StartsWithSegments(path)) throw ApiException.Conflict(instead, "not_in_web_edition");
        return next(ctx);
    }

    // ------------------------------------------------------------------------------ not configured yet

    /// <summary>
    /// The server while its environment is not complete: no database, no module, one answer. Whoever is setting it up sees
    /// which variables are missing or wrong, never a value.
    /// </summary>
    public static WebApplication NotConfigured(RavalOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.ListenAnyIP(options.Server.HttpPort);
        });
        var app = builder.Build();
        app.Logger.LogError("not configured: {Variables}", string.Join(", ", options.Web.Problems.Select(p => p.Variable)));
        app.Run(ctx =>
        {
            SecurityHeaders.Apply(ctx.Response.Headers);
            if (ctx.Request.Path.StartsWithSegments("/api"))
                return WebStart.Refuse(ctx, "not_configured", "متغیرهای محیطی نسخهٔ وب کامل نیست؛ صفحهٔ اصلی سایت را ببینید.",
                    new { variables = options.Web.Problems.Select(p => new { name = p.Variable, todo = p.Message }) });
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.ContentType = "text/html; charset=utf-8";
            return ctx.Response.WriteAsync(Page(options));
        });
        return app;
    }

    internal static string Page(RavalOptions options)
    {
        var problems = options.Web.Problems.ToLookup(p => p.Variable, p => p.Message);
        var rows = new StringBuilder();
        foreach (var name in new[] { WebEdition.DatabaseUrl, WebEdition.SessionUrl, WebEdition.AppSecret, WebEdition.CronSecret, WebEdition.SetupToken })
        {
            var todo = problems[name].FirstOrDefault()
                ?? (name == WebEdition.SetupToken && options.Security.SetupToken is null ? "یک کد دلخواه (دست‌کم ۱۲ نویسه) بگذارید؛ برای ساخت نخستین مدیر لازم است." : null);
            // the second address is asked of nobody: it is listed only when it was given and is wrong
            if (todo is null && name == WebEdition.SessionUrl) continue;
            rows.Append($"<li class=\"{(todo is null ? "ok" : "todo")}\"><code>{name}</code><span>{WebUtility.HtmlEncode(todo ?? "تنظیم شده است.")}</span></li>");
        }
        return $$"""
            <!doctype html>
            <html lang="fa" dir="rtl"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex">
            <title>{{AppInfo.Name}} — تنظیم نشده</title>
            <style>
            body{margin:0;min-height:100vh;display:grid;place-items:center;background:#f4f5fb;color:#1c1f33;font:16px/1.9 Vazirmatn,Tahoma,sans-serif}
            main{max-width:640px;margin:24px;padding:28px 32px;background:#fff;border-radius:16px;box-shadow:0 8px 32px #1c1f3314}
            h1{font-size:20px;margin:0 0 4px}p{margin:8px 0;color:#4a4f6a}ul{list-style:none;margin:16px 0;padding:0}
            li{display:grid;gap:2px;padding:10px 14px;margin:8px 0;border-radius:10px;background:#eef8f1;border-inline-start:4px solid #2f9e5b}
            li.todo{background:#fff4e8;border-inline-start-color:#e08a1e}code{direction:ltr;unicode-bidi:isolate;justify-self:start;font-weight:600}
            </style></head><body><main>
            <h1>{{AppInfo.Name}} هنوز تنظیم نشده است</h1>
            <p>در Vercel، بخش Settings و سپس Environment Variables این متغیرها را بگذارید (فقط برای Production):</p>
            <ul>{{rows}}</ul>
            <p>بعد از ذخیره، در بخش Deployments آخرین نسخه را دوباره منتشر کنید (Redeploy)؛ متغیرها فقط با انتشار تازه خوانده می‌شوند.</p>
            </main></body></html>
            """;
    }
}
