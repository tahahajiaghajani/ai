using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Primitives;
using Npgsql;
using Raval.Core.Data;

namespace Raval.Core.Http;

/// <summary>display_name → displayName: column names of ad-hoc database rows (Db.Rows). Never a serializer-wide
/// dictionary key policy: dictionary keys are data (form field keys, process variables) and must stay as written.</summary>
public sealed class SnakeToCamel : JsonNamingPolicy
{
    public static readonly SnakeToCamel Instance = new();
    public override string ConvertName(string name)
    {
        if (!name.Contains('_')) return name.Length > 0 && char.IsUpper(name[0]) ? char.ToLowerInvariant(name[0]) + name[1..] : name;
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts[0] + string.Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.NumberHandling = JsonNumberHandling.AllowReadingFromString;
        o.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        return o;
    }
}

/// <summary>
/// An error with a stable machine code and a Persian message for the person. Thrown anywhere in a request;
/// the error handler turns it into application/problem+json { status, code, title, errors? }.
/// </summary>
public class ApiException : Exception
{
    public int Status { get; }
    public string Code { get; }
    public IDictionary<string, string[]>? Errors { get; init; }
    public object? Extra { get; init; }

    public ApiException(int status, string code, string message) : base(message)
    {
        Status = status;
        Code = code;
    }

    public static ApiException BadRequest(string message, string code = "bad_request") => new(400, code, message);
    public static ApiException Validation(IDictionary<string, string[]> errors, string message = "اطلاعات واردشده درست نیست.") =>
        new(422, "validation", message) { Errors = errors };
    public static ApiException Unauthorized(string message = "ابتدا وارد شوید.") => new(401, "unauthorized", message);
    public static ApiException Forbidden(string message = "دسترسی لازم برای این کار را ندارید.") => new(403, "forbidden", message);
    public static ApiException NotFound(string message = "مورد خواسته‌شده پیدا نشد.") => new(404, "not_found", message);
    public static ApiException Conflict(string message, string code = "conflict") => new(409, code, message);
    public static ApiException TooMany(string message, int retryAfterSeconds) =>
        new(429, "too_many", message) { Extra = new { retryAfter = retryAfterSeconds } };
    public static ApiException Unavailable(string message, string code = "unavailable") => new(503, code, message);

    /// <summary>The audit row of this refusal, written by the error handler after the request's transactions ended.</summary>
    public Raval.Core.Audit.AuditedRefusal? Audit { get; private set; }

    /// <summary>Records this refusal in the audit log once the request's transactions have rolled back: a refusal found
    /// inside a transaction cannot write its audit row there, the rollback would take it along
    /// (<see cref="Raval.Core.Audit.AuditedRefusal"/>).</summary>
    public ApiException Audited(Raval.Core.Auth.UserContext who, string action, string? objectType = null, string? objectId = null,
        object? details = null, Guid? workspaceId = null)
    {
        Audit = new Raval.Core.Audit.AuditedRefusal(who, action, objectType, objectId, details, workspaceId);
        return this;
    }
}

/// <summary>
/// The security headers of every answer: pages, API answers and errors alike. An endpoint may change one for its own
/// answer (a document preview shown in a frame, a sandboxed file); an error answer always carries these defaults.
/// </summary>
public static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "font-src 'self' data:; connect-src 'self' ws: wss:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";

    public static void Apply(IHeaderDictionary h)
    {
        h.XContentTypeOptions = "nosniff";
        h.XFrameOptions = "DENY";
        h["Referrer-Policy"] = "same-origin";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        h.ContentSecurityPolicy = ContentSecurityPolicy;
    }

    /// <summary>The middleware: right inside the error handler, so that everything after it answers with the headers.</summary>
    public static Task Middleware(HttpContext ctx, Func<Task> next)
    {
        Apply(ctx.Response.Headers);
        return next();
    }
}

public static class ErrorHandling
{
    /// <summary>Turns exceptions into problem+json. Expected errors (ApiException, 4xx) are not logged as failures.</summary>
    public static void UseRavalErrors(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            try { await next(); }
            catch (Exception ex) when (!ctx.Response.HasStarted)
            {
                var (status, code, title, errors, extra) = Map(ex);
                if (status >= 500 && status != 503)
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Raval.Errors")
                        .LogError(ex, "request failed [{TraceId}] {Method} {Path}", ctx.TraceIdentifier, ctx.Request.Method, ctx.Request.Path);
                else if (status == 503)
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Raval.Errors")
                        .LogWarning("unavailable [{TraceId}] {Path}: {Message}", ctx.TraceIdentifier, ctx.Request.Path, ex.Message);
                else if (ex is PostgresException pg)
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Raval.Errors")
                        .LogWarning("database refused [{TraceId}] {Method} {Path}: {SqlState} {Message}", ctx.TraceIdentifier, ctx.Request.Method, ctx.Request.Path, pg.SqlState, pg.MessageText);
                // a refusal found inside a transaction is audited now: the request's transactions have rolled back
                if (ex is ApiException { Audit: { } refusal })
                {
                    try
                    {
                        await ctx.RequestServices.GetRequiredService<Raval.Core.Audit.AuditService>().Write(refusal.Who, refusal.Action,
                            refusal.ObjectType, refusal.ObjectId, refusal.Details, refusal.WorkspaceId, ct: CancellationToken.None);
                    }
                    catch (Exception e)
                    {
                        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Raval.Errors")
                            .LogError(e, "the audit row of a refusal was not written [{TraceId}] {Action}", ctx.TraceIdentifier, refusal.Action);
                    }
                }
                // Clear() drops what the failing endpoint set for its own answer (a file name, a frame policy for a
                // preview) and every other header with it: the security headers go back on, as the defaults, and the
                // HSTS policy the request already had stays
                var hsts = ctx.Response.Headers.StrictTransportSecurity;
                ctx.Response.Clear();
                SecurityHeaders.Apply(ctx.Response.Headers);
                if (!StringValues.IsNullOrEmpty(hsts)) ctx.Response.Headers.StrictTransportSecurity = hsts;
                ctx.Response.StatusCode = status == 499 ? 400 : status;
                ctx.Response.ContentType = "application/problem+json";
                if (ex is ApiException { Status: 429 or 503, Extra: { } wait }
                    && JsonSerializer.SerializeToElement(wait, Json.Options) is { ValueKind: JsonValueKind.Object } w && w.TryGetProperty("retryAfter", out var retryAfter))
                    ctx.Response.Headers.RetryAfter = retryAfter.ToString();
                // the database was busy (pool timeout, statement timeout): a client may try again shortly
                if (code is "db_unavailable" or "db_timeout") ctx.Response.Headers.RetryAfter = "5";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { status, code, title, errors, extra, traceId = ctx.TraceIdentifier }, Json.Options));
            }
        });
    }

    public static (int, string, string, IDictionary<string, string[]>?, object?) Map(Exception? ex) => ex switch
    {
        ApiException a => (a.Status, a.Code, a.Message, a.Errors, a.Extra),
        BadHttpRequestException b => (b.StatusCode, "bad_request", "درخواست نادرست است.", null, null),
        JsonException => (400, "bad_json", "قالب داده‌های ارسالی درست نیست.", null, null),
        OperationCanceledException => (499, "cancelled", "درخواست لغو شد.", null, null),
        PostgresException { SqlState: "23505" } => (409, "duplicate", "این مقدار تکراری است.", null, null),
        PostgresException { SqlState: "23503" } => (409, "in_use", "این مورد به داده‌های دیگری وابسته است.", null, null),
        PostgresException { SqlState: "40001" or "40P01" } => (409, "retry", "تداخل هم‌زمانی؛ دوباره تلاش کنید.", null, null),
        PostgresException { SqlState: "57014" } => (503, "db_timeout", "پایگاه داده دیر پاسخ داد؛ کمی بعد دوباره تلاش کنید.", null, null),
        // only a busy or unreachable database is "unavailable" (with Retry-After): a request the database refuses for its
        // content is refused again on every try
        NpgsqlException n when DbErrors.Transient(n) => (503, "db_unavailable", "پایگاه داده در دسترس نیست؛ کمی بعد دوباره تلاش کنید.", null, null),
        // a value the database cannot store (a NUL character, a text or number too large, a date that does not exist)
        PostgresException p when p.SqlState.StartsWith("22", StringComparison.Ordinal) => (400, "bad_value", "یکی از مقدارهای ارسالی را پایگاه داده نمی‌پذیرد.", null, null),
        // another rule of the data (a check, a required value, an exclusion): the change does not fit the data as it is
        PostgresException p when p.SqlState.StartsWith("23", StringComparison.Ordinal) => (409, "constraint", "این تغییر با قاعده‌های داده‌ها سازگار نیست.", null, null),
        _ => (500, "server_error", "خطای داخلی سرور. با پشتیبانی تماس بگیرید.", null, null),
    };
}

public sealed record Paged<T>(IReadOnlyList<T> Items, long Total, int Page, int PageSize);

public sealed record PageQuery(int Page = 1, int PageSize = 50)
{
    public int SafePage => Math.Max(1, Page);
    public int SafeSize => Math.Clamp(PageSize, 1, 500);
    public int Offset => (SafePage - 1) * SafeSize;
}
