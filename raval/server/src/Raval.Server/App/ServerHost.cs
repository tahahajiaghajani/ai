using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Serilog;

namespace Raval.App;

/// <summary>Builds and runs the web server: Kestrel (HTTP/HTTPS), the API of every module, the live hub, the
/// background services and the web app (SPA) from wwwroot.</summary>
public static class ServerHost
{
    public static WebApplication Build(string[] args, RavalOptions options, Action<IServiceCollection>? configure = null, Action<WebApplicationBuilder>? builderHook = null)
    {
        // the web edition (App/Web/WebHost.cs): the same server, paused between requests, on a host and a database of others
        var web = options.Web.Enabled;
        Directory.CreateDirectory(options.DataDir);
        if (!web) Directory.CreateDirectory(options.LogsDir);
        // a restore asked on the Operations page («بازگردانی از فایل») is applied before anything is built: the database it
        // replaces is not opened yet, and a master key it adopts is the one every service starts with
        if (!web && Raval.Modules.Admin.StagedRestore.HasPending(options)) Raval.Modules.Admin.StagedRestore.ApplyPending(options).GetAwaiter().GetResult();
        var webRoot = options.Server.WebRoot ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Directory.Exists(webRoot) ? webRoot : null,
        });
        builder.Host.UseWindowsService(o => o.ServiceName = AppInfo.ServiceName);
        builder.Host.UseSerilog((_, cfg) => ServerLog.Configure(cfg, web ? null : options.LogsDir));

        ConfigureKestrel(builder, options);
        builderHook?.Invoke(builder);

        var hardware = HardwareInfo.Detect(options.DataDir);
        var profile = HardwareProfile.From(hardware, options);
        var s = builder.Services;
        // first: hosted services start in order, and everything else needs the migrated schema
        s.AddHostedService<StartupTasks>();
        s.AddSingleton(options);
        s.AddSingleton(hardware);
        s.AddSingleton(profile);
        s.AddSingleton(sp => new Db(options, profile, sp.GetRequiredService<ILogger<Db>>(), limited: true));
        s.AddSingleton<SettingsService>();
        if (!string.IsNullOrWhiteSpace(options.Security.MasterKey)) s.AddSingleton<SecretProtector>();
        s.AddSingleton<AccessService>();
        s.AddSingleton<Securables>();
        s.AddSingleton<AuditService>();
        s.AddSingleton<AuditSealer>();
        s.AddHostedService(sp => sp.GetRequiredService<AuditSealer>());
        s.AddSingleton<Backlog>();
        s.AddSingleton<DraftLine>();
        s.AddSingleton<JobQueue>();
        s.AddSingleton<JobRegistry>();
        s.AddSingleton<JobWorker>();
        s.AddHostedService(sp => sp.GetRequiredService<JobWorker>());
        s.AddSingleton<ResourceGovernor>();
        s.AddHostedService(sp => sp.GetRequiredService<ResourceGovernor>());
        s.AddSingleton<ExpressionEngine>();
        s.AddSingleton<BlobStore>();
        s.AddScoped<IBlobAccess, UploaderBlobAccess>();
        s.AddSingleton<LiveEvents>();
        s.AddSingleton<LiveConnections>();
        s.AddHostedService(sp => sp.GetRequiredService<LiveConnections>());
        s.AddScoped<Notifier>();
        s.AddSingleton<SessionStore>();
        s.AddScoped<UserContext>();
        var keys = s.AddDataProtection().SetApplicationName("raval").PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(options.DataDir, "keys")));
        if (OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi(protectToLocalMachine: true);
        s.AddSignalR();
        s.AddHttpClient();
        s.Configure<JsonOptions>(o => Json.Configure(o.SerializerOptions));
        s.AddProblemDetails();
        s.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
            o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json", "application/problem+json", "image/svg+xml"]);
        });
        s.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
        var auth = s.AddAuthentication(SessionAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthHandler>(SessionAuthHandler.SchemeName, null);
        if (options.Security.WindowsAuth) auth.AddNegotiate();
        s.AddAuthorization(o =>
        {
            o.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(SessionAuthHandler.SchemeName).RequireAuthenticatedUser().Build();
        });
        s.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.OnRejected = (ctx, ct) => RateLimited(ctx.HttpContext, ctx.Lease, ct);
            // per client address (behind a configured reverse proxy: the address it forwards; IPv6: per /64, see ClientKey);
            // a branch behind one NAT address signs in through it, so the budget is a branch's morning, and two-step codes
            // have their own
            var logins = Math.Max(1, options.Server.LoginsPerAddressPerMinute);
            foreach (var policy in new[] { "login", "mfa" })
                o.AddPolicy(policy, ctx => RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx.Connection.RemoteIpAddress),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = logins, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // server-wide lines for requests that hold the CPU and the database for long (HeavyWork), sized by the profile
            o.AddPolicy(HeavyWork.Files, _ => RateLimitPartition.GetConcurrencyLimiter(HeavyWork.Files, _ => HeavyWork.FilesLine(profile)));
            o.AddPolicy(HeavyWork.Reports, _ => RateLimitPartition.GetConcurrencyLimiter(HeavyWork.Reports, _ => HeavyWork.ReportsLine(profile)));
            // per person: generous bursts, protects the server from runaway scripts (the live hub's requests too: each
            // connection that opens is checked against the database)
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hubs")
                    ? RateLimitPartition.GetTokenBucketLimiter(ctx.User.FindFirst("sub")?.Value ?? ClientKey(ctx.Connection.RemoteIpAddress),
                        _ => new TokenBucketRateLimiterOptions { TokenLimit = 200, TokensPerPeriod = 60, ReplenishmentPeriod = TimeSpan.FromSeconds(1), QueueLimit = 20 })
                    : RateLimitPartition.GetNoLimiter("static"));
        });
        var modules = ModuleLoader.Discover();
        foreach (var m in modules) m.ConfigureServices(s, options);
        s.TryAddSingleton<IAiGateway, NullAiGateway>();
        if (web) Raval.App.Web.WebHost.ConfigureServices(s);
        configure?.Invoke(s);

        var app = builder.Build();
        app.UseRavalErrors();
        if (web)
        {
            app.Use(Raval.App.Web.WebHost.Client);
            app.Use(Raval.App.Web.WebHost.Streamed);
        }
        else if (TrustedProxies(options.Server.TrustedProxies) is { } forwarded) app.UseForwardedHeaders(forwarded);
        app.UseResponseCompression();
        app.Use(SecurityHeaders.Middleware);
        if (options.Server.HttpsPort > 0)
        {
            app.UseHsts();
            app.Use(async (ctx, next) =>
            {
                if (!ctx.Request.IsHttps && !ctx.Request.Path.StartsWithSegments("/api/health"))
                {
                    var host = ctx.Request.Host.Host;
                    var port = options.Server.HttpsPort == 443 ? "" : ":" + options.Server.HttpsPort;
                    ctx.Response.Redirect($"https://{host}{port}{ctx.Request.PathBase}{ctx.Request.Path}{ctx.Request.QueryString}", permanent: false);
                    return;
                }
                await next();
            });
        }
        if (app.Environment.WebRootPath is not null)
        {
            app.UseDefaultFiles();
            app.UseStaticFiles(new StaticFileOptions
            {
                OnPrepareResponse = c =>
                {
                    // hashed assets are immutable; index.html must always be revalidated
                    c.Context.Response.Headers.CacheControl = c.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
                        ? "no-cache" : c.Context.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable"
                        : web ? Raval.App.Web.WebHost.StaticFiles : "public, max-age=3600";
                },
            });
        }
        if (web)
        {
            // the pages are served at once; the API waits for the database to be ready, and no request is answered from what
            // another process has changed since
            app.Use(app.Services.GetRequiredService<Raval.App.Web.WebStart>().Gate);
            app.Use(app.Services.GetRequiredService<Raval.App.Web.WebWork>().Timer);
            app.Use(app.Services.GetRequiredService<Raval.App.Web.WebCaches>().Middleware);
            app.Use(app.Services.GetRequiredService<Raval.App.Web.WebWork>().Middleware);
        }
        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<ActiveRequestMiddleware>();
        app.UseMiddleware<DbPathMiddleware>();
        app.UseMiddleware<RequestGuardMiddleware>();
        if (web)
        {
            app.Use(Raval.App.Web.WebHost.Here);
            app.Use(app.Services.GetRequiredService<Raval.App.Web.WebUploads>().Middleware);
        }
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseMiddleware<NotifierFlushMiddleware>();

        var api = app.MapGroup("/api");
        foreach (var m in modules) m.MapEndpoints(api);
        // a connection held open would keep the web edition's process running all day: its browsers ask for the news
        if (!web) app.MapHub<LiveHub>(LiveHub.Path);
        app.MapFallback(async ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hubs"))
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsJsonAsync(new { status = 404, code = "not_found", title = "نشانی پیدا نشد." });
                return;
            }
            var index = app.Environment.WebRootPath is { } root ? Path.Combine(root, "index.html") : null;
            if (index is null || !File.Exists(index))
            {
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"{AppInfo.NameEn} {AppInfo.Version}: web app not found (wwwroot).");
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(index);
        });
        return app;
    }

    /// <summary>The HTTPS certificate among the keyed services.</summary>
    internal const string CertificateKey = "raval.https-certificate";

    private static void ConfigureKestrel(WebApplicationBuilder builder, RavalOptions options)
    {
        // owned by the host, which disposes it when the service stops: disposing deletes the copy of the private key
        // that MachineKeySet puts into the machine key store, otherwise one more stays there after every start
        if (options.Server.HttpsPort > 0) builder.Services.AddKeyedSingleton(CertificateKey, (_, _) => LoadCertificate(options));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = options.Server.MaxUploadBytes;
            k.Limits.MaxConcurrentConnections = 10_000;
            k.Limits.MaxConcurrentUpgradedConnections = 10_000;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            void Listen(int port, Action<ListenOptions>? cfg = null)
            {
                if (options.Server.ListenAnyIp) k.ListenAnyIP(port, o => cfg?.Invoke(o));
                else k.ListenLocalhost(port, o => cfg?.Invoke(o));
            }
            if (options.Server.HttpPort > 0) Listen(options.Server.HttpPort);
            if (options.Server.HttpsPort > 0)
            {
                var cert = k.ApplicationServices.GetRequiredKeyedService<X509Certificate2>(CertificateKey);
                Listen(options.Server.HttpsPort, o =>
                {
                    o.Protocols = HttpProtocols.Http1AndHttp2;
                    o.UseHttps(h =>
                    {
                        h.ServerCertificate = cert;
                        h.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
                    });
                });
            }
        });
    }

    private static X509Certificate2 LoadCertificate(RavalOptions options)
    {
        var path = options.Server.CertificatePath ?? Path.Combine(options.DataDir, "tls", "raval.pfx");
        if (!File.Exists(path)) throw new InvalidOperationException($"HTTPS certificate not found: {path} (run `raval setup` or set server.certificatePath).");
        var password = options.Server.CertificatePassword;
        if (password is not null && password.StartsWith("v1:", StringComparison.Ordinal) && !string.IsNullOrEmpty(options.Security.MasterKey))
            password = new SecretProtector(options).Unprotect(password);
        return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.MachineKeySet);
    }

    /// <summary>X-Forwarded-For/-Proto are taken only from the configured reverse proxies (never from any client, which
    /// could then pick its own address for the sign-in limit and the IP allow list); null when none is configured.
    /// The header is read from the right, one hop at a time, while the hop it came from is a configured proxy: the client
    /// is the first address that is not one. With a load balancer and a reverse proxy both listed ("client, LB" from the
    /// reverse proxy) that is the client, not the load balancer; entries a client wrote into the header itself are left of
    /// its own and never reached. No limit on the hops: the configured proxies are what stops the walk.</summary>
    internal static ForwardedHeadersOptions? TrustedProxies(IEnumerable<string> proxies)
    {
        var o = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto, ForwardLimit = null };
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();
        foreach (var p in proxies.Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            if (p.Contains('/') && System.Net.IPNetwork.TryParse(p, out var network)) o.KnownIPNetworks.Add(network);
            else if (System.Net.IPAddress.TryParse(p, out var address)) o.KnownProxies.Add(address);
            else throw new InvalidOperationException($"server.trustedProxies: \"{p}\" is not an IP address or CIDR range.");
        }
        return o.KnownProxies.Count + o.KnownIPNetworks.Count == 0 ? null : o;
    }

    /// <summary>
    /// What a client's sign-in budget (and an anonymous request's share of the API limit) is kept under: an IPv4 address,
    /// also when a dual-stack listener reports it IPv4-mapped; for IPv6 the address's /64. One machine owns its /64 and
    /// picks any number of addresses in it (privacy addresses, or link-local ones on the server's segment): per address it
    /// would get a fresh budget with each, and password spraying from it would never be limited. The full address is
    /// still what the IP allow list, sessions and audit see.
    /// </summary>
    internal static string ClientKey(System.Net.IPAddress? address)
    {
        if (address is null) return "?";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes(); // the scope id of a link-local address is not part of it
        Array.Clear(bytes, 8, 8);
        return new System.Net.IPAddress(bytes) + "/64";
    }

    /// <summary>A refusal of the rate limiter as every 429 of the API: problem+json with a Persian title and Retry-After.</summary>
    private static async ValueTask RateLimited(HttpContext http, RateLimitLease lease, CancellationToken ct)
    {
        // the person's request rate tells when it has room again; a line of heavy work (a concurrency limiter) does not
        var timed = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait);
        var line = http.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName;
        var heavy = !timed && HeavyWork.IsLine(line);
        var retry = timed ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : heavy ? HeavyWork.RetryAfterSeconds : 60;
        var signIn = http.Request.Path.StartsWithSegments("/api/auth") || http.Request.Path.StartsWithSegments("/api/setup");
        var title = signIn
            ? $"تلاش‌های ورود از این نشانی شبکه بیش از حد است؛ {Raval.Core.Persian.PersianText.ToPersianDigits(retry.ToString())} ثانیهٔ دیگر دوباره تلاش کنید."
            : heavy ? HeavyWork.Refusal(line!, retry)
            : $"درخواست‌ها بیش از حد زیاد است؛ {Raval.Core.Persian.PersianText.ToPersianDigits(retry.ToString())} ثانیهٔ دیگر دوباره تلاش کنید.";
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
        http.Response.ContentType = "application/problem+json";
        await http.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(
            new { status = 429, code = heavy ? "busy" : "too_many", title, errors = (object?)null, extra = new { retryAfter = retry }, traceId = http.TraceIdentifier }, Json.Options), ct);
    }
}

/// <summary>Migrations and seed data before the server takes traffic; background services start after it. The migrations of
/// an upgrade `raval setup` has not finished are its own (<see cref="SetupPending"/>): the server does not start with
/// them pending.</summary>
public sealed class StartupTasks(Db db, AccessService access, HardwareProfile profile, RavalOptions options, ILogger<StartupTasks> log) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        // the sizing every capacity decision comes from (override: raval.json resources.profile, queue settings per lane)
        log.LogInformation("{Profile}", profile.Describe());
        if (await SetupPending.Refusal(options.DataDir, db.Source, ct) is { } refused)
        {
            log.LogCritical("{Refusal}", refused);
            throw new InvalidOperationException(refused);
        }
        await Migrator.MigrateAsync(db.Source, m => log.LogInformation("{Message}", m), ct);
        await Seeder.Run(db, log, ct);
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
