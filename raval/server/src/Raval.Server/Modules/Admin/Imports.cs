using System.Buffers;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>A package uploaded for «بازگردانی از فایل» (<c>&lt;data&gt;/restore/incoming/&lt;id&gt;.json</c> beside it).</summary>
public sealed record ImportedPackage(Guid Id, string FileName, long Size, string Sha256, DateTime UploadedAt, RestorePerson UploadedBy,
    PackageManifest Manifest, string Source = "upload");

/// <summary>What confirms a restore: the word «بازگردانی», the person's password or second-factor code, and — for a package
/// written with another master key — that key's escrow file (its text) and passphrase.</summary>
public sealed record PackageRestoreInput(string? Confirm, string? Password, string? Code, string? Escrow, string? Passphrase);

/// <summary>
/// «بازگردانی از فایل» of the Operations page. The package is streamed to disk (<c>&lt;data&gt;/restore/incoming</c>, never held
/// in memory, at most <see cref="BackupSettings.MaxImportGb"/>), checked (<see cref="BackupPackage.Verify"/>) and described:
/// what it holds, whether it was written with this server's master key, and whether this version can restore it (a newer
/// version's is refused). The restore itself is confirmed with the word «بازگردانی» and the person's password or code,
/// recorded for the next start (<see cref="StagedRestore.Request"/>) and the server stops (<see cref="ServerRestart"/>):
/// the restore is applied before anything uses the database again.
/// </summary>
public sealed class ImportService(RavalOptions options, SettingsService settings, AuditService audit, ILogger<ImportService> log)
{
    /// <summary>Uploads older than this are removed (one that a restore waits for stays).</summary>
    internal static TimeSpan KeepUploads { get; set; } = TimeSpan.FromDays(2);

    private string Incoming => StagedRestore.IncomingFolder(options);
    private string PackageFile(Guid id) => Path.Combine(Incoming, $"{id:N}{BackupPackage.Extension}");
    private string InfoFile(Guid id) => Path.Combine(Incoming, $"{id:N}.json");

    private static RestorePerson Person(SessionUser u) => new(u.Id, u.Username, u.DisplayName);

    public async Task<JsonObject> Upload(HttpContext http, string? fileName, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        var s = await settings.Get<BackupSettings>(ct);
        var max = (long)Math.Clamp(s.MaxImportGb, 1, 10240) << 30;
        // packages are gigabytes: the server's request limit is lifted to the setting's for this request only
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = max;
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/').Trim());
        if (name.Length == 0) name = "package" + BackupPackage.Extension;
        if (!name.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest("فقط فایل بستهٔ روال (‎.ravbak‎) پذیرفته می‌شود.", "not_a_package");
        if (http.Request.ContentLength is long declared && declared > max) throw TooLarge(s.MaxImportGb);
        Directory.CreateDirectory(Incoming);
        PruneIncoming();
        if (http.Request.ContentLength is long length && FreeBytes(Incoming) is long free && free < length + (1L << 30))
            throw new ApiException(507, "disk_full", "فضای خالی دیسک پوشهٔ داده برای این فایل کافی نیست.");

        var id = Uuid7.New();
        var file = PackageFile(id);
        var partial = file + ".partial";
        try
        {
            long total = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
            try
            {
                await using var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
                int n;
                while ((n = await http.Request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    total += n;
                    if (total > max) throw TooLarge(s.MaxImportGb);
                    hash.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            if (total == 0) throw ApiException.BadRequest("فایلی فرستاده نشد.", "empty");
            File.Move(partial, file);
            var info = await Describe(file, id, name, total, Convert.ToHexStringLower(hash.GetHashAndReset()), Person(u), "upload", ct);
            await audit.Log(who, "backup.import_uploaded", "backup", id.ToString(), new
            {
                file = name, size = total, info.Sha256, info.Manifest.Kind, info.Manifest.Version, info.Manifest.KeyId, info.Manifest.CreatedAt,
            }, ct: ct);
            return await Answer(info, who, sp, ct);
        }
        catch
        {
            BackupPackage.TryDelete(partial);
            BackupPackage.TryDelete(file);
            BackupPackage.TryDelete(InfoFile(id));
            throw;
        }
    }

    /// <summary>Checks a package put in the incoming folder and records what it is; a newer version's is refused.</summary>
    private async Task<ImportedPackage> Describe(string file, Guid id, string name, long size, string sha, RestorePerson by, string source, CancellationToken ct)
    {
        var manifest = await BackupPackage.Verify(file, ct);
        if (StagedRestore.Newer(manifest.Version))
            throw ApiException.BadRequest($"این بسته از نسخهٔ {manifest.Version} روال است و این سرور نسخهٔ {AppInfo.Version} را دارد؛ ابتدا نسخهٔ {manifest.Version} را نصب کنید.", "newer_version");
        // a package of a newer PostgreSQL: refused now, not after the server has stopped for it
        if (PgVersions.Refusal(manifest.PgVersion, await PgVersions.Server(options, ct), await PgVersions.Restore(options, ct)) is { } newerPostgres)
            throw ApiException.BadRequest(newerPostgres, "newer_postgres");
        var info = new ImportedPackage(id, name, size, sha, DateTime.UtcNow, by, manifest, source);
        StagedRestore.WriteJson(InfoFile(id), info);
        return info;
    }

    private static ApiException TooLarge(int gb) =>
        new(413, "too_large", $"فایل از بیشترین اندازهٔ بازگردانی ({PersianText.FormatNumber(gb)} گیگابایت، تنظیم پشتیبان‌گیری) بزرگ‌تر است.");

    private static long? FreeBytes(string folder)
    {
        try { return Volumes.Measure(folder).Free; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The answer the page shows before the restore is confirmed: the package, the master key and how the person
    /// proves it is them.</summary>
    private async Task<JsonObject> Answer(ImportedPackage info, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var current = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
        var same = info.Manifest.KeyId is not null && info.Manifest.KeyId == current;
        return new JsonObject
        {
            ["id"] = info.Id,
            ["fileName"] = info.FileName,
            ["size"] = info.Size,
            ["sha256"] = info.Sha256,
            ["uploadedAt"] = info.UploadedAt,
            ["source"] = info.Source,
            ["manifest"] = JsonSerializer.SerializeToNode(info.Manifest, Json.Options),
            ["key"] = new JsonObject { ["situation"] = same ? "sameKey" : "otherKey", ["packageKeyId"] = info.Manifest.KeyId, ["serverKeyId"] = current },
            ["version"] = new JsonObject { ["package"] = info.Manifest.Version, ["server"] = AppInfo.Version, ["ok"] = !StagedRestore.Newer(info.Manifest.Version) },
            ["reauth"] = await AuthModule.ReauthenticateWith(who.Id, sp, ct),
            ["confirmWord"] = StagedRestore.ConfirmWord,
            ["automaticRestart"] = sp.GetRequiredService<ServerRestart>().Automatic,
        };
    }

    private ImportedPackage Find(Guid id)
    {
        var info = StagedRestore.ReadJson<ImportedPackage>(InfoFile(id));
        if (info is null || info.Id != id || !File.Exists(PackageFile(id))) throw ApiException.NotFound("این فایل بارگذاری‌شده دیگر در سرور نیست؛ دوباره بارگذاری کنید.");
        return info;
    }

    public async Task<JsonObject> Get(Guid id, UserContext who, IServiceProvider sp, CancellationToken ct) => await Answer(Find(id), who, sp, ct);

    /// <summary>
    /// Records the restore for the next start once the person confirmed it (the word, then their password or code — the
    /// order a person answers in) and decides the master key: the package's is the server's (<c>same</c>), an escrow of it
    /// was given (<c>adopt</c>, kept encrypted with the server's key until the start) or neither (<c>foreign</c>: the stored
    /// secrets stay unreadable and the package's audit rows are set aside).
    /// </summary>
    public async Task<RestoreRequest> Request(Guid id, PackageRestoreInput input, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        if ((input.Confirm ?? "").Trim() != StagedRestore.ConfirmWord)
            throw ApiException.BadRequest($"برای بازگردانی واژهٔ «{StagedRestore.ConfirmWord}» را بنویسید.", "confirm_required");
        var info = Find(id);
        // refused at the next start all the same (StagedRestore.Prepare): the server is not stopped for nothing
        if (await StagedRestore.AccountProblem(options, ct) is { } refusal) throw ApiException.Conflict(refusal, "restore_account");
        var method = await AuthModule.Reauthenticate(who, input.Password, input.Code, sp, ct);

        var current = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
        var package = info.Manifest.KeyId;
        OpenedEscrow? escrow = null;
        if (!string.IsNullOrWhiteSpace(input.Escrow))
        {
            if (input.Escrow.Length > MasterKeyEscrow.MaxFileBytes) throw ApiException.BadRequest("این فایل، فایل امانی کلید نیست.", "escrow_invalid");
            try { escrow = MasterKeyEscrow.Open(input.Escrow, input.Passphrase ?? ""); }
            catch (KeyEscrowException e) { throw ApiException.BadRequest(e.Persian, "escrow_" + e.Code); }
            if (escrow.KeyId != package)
                throw ApiException.BadRequest($"فایل امانی کلید {escrow.KeyId} را دارد، اما این بسته با کلید {package ?? "نامعلوم"} نوشته شده است.", "escrow_mismatch");
        }
        var decided = RestoreKeys.Decide(options.Security.MasterKey, package, escrow is not null && escrow.KeyId != current ? escrow.MasterKey : null, null, keepKey: escrow is null);
        if (decided.Refusal is not null) throw ApiException.BadRequest("کلید اصلی این بسته با این سرور جور نمی‌شود.", "key_refused");
        string plan;
        string? adopt = null;
        if (package is not null && package == current) plan = "same";
        else if (escrow is not null)
        {
            if (string.IsNullOrWhiteSpace(options.Security.MasterKey))
                throw ApiException.Conflict("این سرور کلید اصلی ندارد (security.masterKey در raval.json)؛ کلید بسته را با raval restore --key-file بدهید.");
            plan = "adopt";
            adopt = new SecretProtector(options).Protect(escrow.MasterKey);
        }
        else plan = "foreign";
        var request = new RestoreRequest(info.Id, PackageFile(id), info.FileName, info.Sha256, DateTime.UtcNow, Person(u), plan, current, package,
            decided.Reason, decided.Warning, adopt,
            escrow is null ? null : new RestoreEscrow(escrow.Id, escrow.KeyId, escrow.Source, escrow.CreatedUtc, escrow.Machine, escrow.Note));
        StagedRestore.Request(options, request);
        await audit.Log(who, "backup.restore_requested", "backup", info.Id.ToString(), new
        {
            file = info.FileName, info.Sha256, info.Manifest.Kind, info.Manifest.Version, info.Manifest.CreatedAt, packageKeyId = package, plan, proof = method,
            escrowId = escrow?.Id,
        }, ct: ct);
        log.LogWarning("{User} asked to restore {File} ({Kind}, version {Version}, key plan {Plan}): the server stops and applies it at its next start",
            u.Username, info.FileName, info.Manifest.Kind, info.Manifest.Version, plan);
        return request;
    }

    public async Task Delete(Guid id, UserContext who, CancellationToken ct)
    {
        var info = Find(id);
        if (StagedRestore.Pending(options) is { } p && p.Id == id) throw ApiException.Conflict("بازگردانی همین فایل در انتظار راه‌اندازی دوبارهٔ سرور است.");
        BackupPackage.TryDelete(PackageFile(id));
        BackupPackage.TryDelete(InfoFile(id));
        await audit.Log(who, "backup.import_removed", "backup", id.ToString(), new { file = info.FileName }, ct: ct);
    }

    /// <summary>Uploads older than <see cref="KeepUploads"/> and abandoned partial ones go; the one a restore waits for stays.</summary>
    private void PruneIncoming()
    {
        try
        {
            var keep = StagedRestore.Pending(options)?.File is { } f ? Path.GetFileNameWithoutExtension(f) : null;
            foreach (var file in Directory.EnumerateFiles(Incoming))
            {
                var stem = Path.GetFileName(file).Split('.')[0];
                if (stem == keep) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > KeepUploads) BackupPackage.TryDelete(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogWarning(e, "old uploads were not removed"); }
    }

    // ------------------------------------------------------------------ first run

    /// <summary>A demo package (kind <c>demo</c>) downloaded next to the server: <c>&lt;data&gt;/demo/*.ravbak</c> or beside
    /// raval.exe (the installer's <c>Raval-Demo-&lt;version&gt;.ravbak</c>); the newest this version can restore.</summary>
    internal (string File, PackageManifest Manifest)? FindDemo()
    {
        var found = new List<(string, PackageManifest)>();
        foreach (var dir in new[] { Path.Combine(options.DataDir, "demo"), AppContext.BaseDirectory })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*" + BackupPackage.Extension).Take(20))
            {
                try
                {
                    var m = BackupPackage.Inspect(file);
                    if (m.Kind == "demo" && !StagedRestore.Newer(m.Version)) found.Add((file, m));
                }
                catch (ApiException) { /* not a package this server reads */ }
            }
        }
        return found.Count == 0 ? null : found.OrderByDescending(f => f.Item2.CreatedAt).First();
    }

    /// <summary>The demo package put among the uploads, as if it had been uploaded.</summary>
    public async Task<JsonObject> StageDemo(UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        var demo = FindDemo() ?? throw ApiException.NotFound("بستهٔ نمایشی در سرور پیدا نشد.");
        Directory.CreateDirectory(Incoming);
        PruneIncoming();
        var id = Uuid7.New();
        var file = PackageFile(id);
        try
        {
            await using (var from = File.OpenRead(demo.File))
            await using (var to = new FileStream(file + ".partial", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                await from.CopyToAsync(to, 1 << 20, ct);
            File.Move(file + ".partial", file);
            var info = await Describe(file, id, Path.GetFileName(demo.File), new FileInfo(file).Length, await BackupPackage.Sha256(file, ct), Person(u), "demo", ct);
            await audit.Log(who, "backup.import_uploaded", "backup", id.ToString(), new
            {
                file = info.FileName, size = info.Size, info.Sha256, info.Manifest.Kind, info.Manifest.Version, info.Manifest.KeyId, source = "demo",
            }, ct: ct);
            return await Answer(info, who, sp, ct);
        }
        catch
        {
            BackupPackage.TryDelete(file + ".partial");
            BackupPackage.TryDelete(file);
            BackupPackage.TryDelete(InfoFile(id));
            throw;
        }
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/backups", "admin");
        g.MapPost("/import", async (HttpContext http, string? fileName, UserContext who, AccessService access, ImportService imports, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            return Results.Ok(await imports.Upload(http, fileName, who, http.RequestServices, ct));
        }).RequireRateLimiting(HeavyWork.Files).DisableAntiforgery();

        g.MapPost("/import/demo", async (HttpContext http, UserContext who, AccessService access, ImportService imports, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            return Results.Ok(await imports.StageDemo(who, http.RequestServices, ct));
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapGet("/import/{id:guid}", async (Guid id, HttpContext http, UserContext who, AccessService access, ImportService imports, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            return Results.Ok(await imports.Get(id, who, http.RequestServices, ct));
        });

        g.MapDelete("/import/{id:guid}", async (Guid id, UserContext who, AccessService access, ImportService imports, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            await imports.Delete(id, who, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/import/{id:guid}/restore", async (Guid id, PackageRestoreInput input, HttpContext http, UserContext who, AccessService access,
            ImportService imports, ServerRestart restart, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            var request = await imports.Request(id, input, who, http.RequestServices, ct);
            // the answer goes out first; then the server stops and applies the restore when it starts again
            http.Response.OnCompleted(() =>
            {
                restart.Stop($"the restore of {request.FileName} asked by {request.RequestedBy.Username}");
                return Task.CompletedTask;
            });
            return Results.Json(new
            {
                restarting = true,
                automatic = restart.Automatic,
                message = restart.Automatic
                    ? "سرور برای بازگردانی دوباره راه‌اندازی می‌شود؛ چند دقیقه بعد دوباره وارد شوید."
                    : "سرور برای بازگردانی می‌ایستد؛ آن را دوباره راه‌اندازی کنید تا بازگردانی انجام شود، سپس دوباره وارد شوید.",
            }, statusCode: StatusCodes.Status202Accepted);
        });

        g.MapGet("/restore/last", async (UserContext who, AccessService access, RavalOptions options, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageBackups, Perm.ViewSystemHealth);
            var last = StagedRestore.Last(options);
            var pending = StagedRestore.Pending(options);
            return Results.Ok(new
            {
                last,
                pending = pending is null ? null : new { pending.Id, pending.FileName, pending.RequestedAt, requestedBy = pending.RequestedBy.Name },
            });
        });

        g.MapGet("/quick-start", async (UserContext who, AccessService access, Db db, ImportService imports, CancellationToken ct) =>
        {
            // the home page asks only for a system administrator who manages backups; one who manages backups and may not
            // restore (not a system administrator, a token) is told there is no card
            var u = who.Require();
            await access.DemandGlobal(who, Perm.ManageBackups, ct);
            if (!u.IsSystemAdmin || u.IsApiToken) return Results.Ok(new { show = false });
            var own = await db.Scalar<bool>("""
                select exists(select 1 from forms.forms where deleted_at is null) or exists(select 1 from bpm.processes where deleted_at is null)
                """, ct: ct);
            var demo = imports.FindDemo();
            return Results.Ok(new
            {
                show = !own,
                demo = demo is { } d ? new { fileName = Path.GetFileName(d.File), d.Manifest.Version, d.Manifest.CreatedAt, d.Manifest.Counts, d.Manifest.Organization } : null,
            });
        });
    }
}

/// <summary>
/// Stops the server for a restore that is applied at the next start. The process ends with
/// <see cref="HardwareTierService.RestartExitCode"/> (3011): as a Windows service, its recovery actions start it again;
/// elsewhere whoever runs it starts it again (<see cref="Automatic"/> false: the page says so). Tests replace it.
/// </summary>
public class ServerRestart(IHostApplicationLifetime lifetime, IServiceProvider services, ILogger<ServerRestart> log)
{
    /// <summary>The exit code a stop the server asked for carries (<c>raval serve</c> returns it), null when none was asked.</summary>
    public static int? RequestedExitCode { get; private set; }

    /// <summary>Whether something starts the server again by itself (a Windows service with recovery actions).</summary>
    public virtual bool Automatic => HardwareTierService.CanRestart;

    public virtual void Stop(string reason)
    {
        log.LogWarning("the server stops with exit code {Code} for {Reason}; the restore is applied when it starts again", HardwareTierService.RestartExitCode, reason);
        RequestedExitCode = HardwareTierService.RestartExitCode;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            if (OperatingSystem.IsWindows() && services.GetService<IHostLifetime>() is ServiceBase service) service.ExitCode = HardwareTierService.RestartExitCode;
            lifetime.StopApplication();
        });
    }
}
