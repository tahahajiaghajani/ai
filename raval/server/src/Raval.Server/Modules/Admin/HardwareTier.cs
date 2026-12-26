using System.Globalization;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting.WindowsServices;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

public sealed record HardwareProfileInput(string? Profile, bool Restart);

/// <summary>
/// The hardware tier of this server on the Operations page («سخت‌افزار»): what was detected (a laptop or not, and why),
/// the tier in use and how it was chosen, what auto and server would give, and what each tier sizes. A system
/// administrator changes raval.json's resources.profile here — audited (<c>system.hardware_profile_changed</c>), refused
/// when PostgreSQL's max_connections (set by `raval setup` for the tier it chose) cannot hold the new pool — and the
/// change applies at the next start: as a Windows service Raval stops with exit code 3011 (ERROR_SUCCESS_RESTART_REQUIRED)
/// on request, so that Windows' service recovery starts it again.
/// </summary>
public sealed class HardwareTierService(RavalOptions options, HardwareProfile profile, Db db, AuditService audit,
    IHostApplicationLifetime lifetime, IServiceProvider services, ILogger<HardwareTierService> log)
{
    /// <summary>The environment variable that overrides resources.profile (RavalConfig.ApplyEnvironment).</summary>
    public const string EnvironmentVariable = "RAVAL_RESOURCES__PROFILE";

    /// <summary>ERROR_SUCCESS_RESTART_REQUIRED: "changes will not be effective until the service is restarted".</summary>
    public const int RestartExitCode = 3011;

    private static readonly Dictionary<string, string> TierNames = new()
    {
        ["laptop"] = "لپ‌تاپ یا آزمایشی", ["small"] = "سرور کوچک", ["medium"] = "سرور متوسط", ["large"] = "سرور بزرگ", ["xlarge"] = "سرور خیلی بزرگ",
    };

    /// <summary>Runs as a Windows service, whose recovery actions (raval setup: restart after 5 s, 15 s, then every
    /// minute) start it again after a stop with an error code.</summary>
    public static bool CanRestart => OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();

    public async Task<object> Status(UserContext who, AccessService access, CancellationToken ct)
    {
        await access.DemandAny(who, ct, Perm.ManageSystem, Perm.ViewSystemHealth);
        var hw = profile.Hardware;
        var max = await MaxConnections(ct);
        var saved = Saved();
        var environment = Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } env ? env : null;
        return new
        {
            machine = hw.Machine,
            tier = profile.Tier,
            configured = profile.Configured,
            source = profile.SourcePersian,
            saved,
            pending = environment is null && saved is not null && saved != profile.Configured,
            environment,
            auto = HardwareProfile.Classify(hw),
            server = HardwareProfile.Classify(hw, server: true),
            canRestart = CanRestart,
            mayChange = (await access.Global(who, ct)).Has(Perm.ManageSystem),
            maxConnections = max,
            chassis = MachineKind.ChassisPersian(hw.Chassis),
            hardware = hw,
            tiers = HardwareProfile.Tiers.Select(t =>
            {
                var p = Sized(t);
                var pool = Pool(p);
                return new
                {
                    tier = t,
                    dbPoolSize = pool,
                    workers = p.LaneConcurrency.Values.Sum(),
                    p.AiSlots,
                    p.AiContext,
                    p.AiThreads,
                    p.ModelTier,
                    fits = max is not { } m || PgConfig.MaxConnections(pool) <= m,
                };
            }).ToList(),
        };
    }

    /// <summary>Writes resources.profile into raval.json and, when asked and possible, restarts the service.</summary>
    public async Task<object> Change(UserContext who, AccessService access, HardwareProfileInput input, CancellationToken ct)
    {
        await access.DemandGlobal(who, Perm.ManageSystem, ct);
        var choice = input.Profile?.Trim().ToLowerInvariant();
        if (choice is null || !HardwareProfile.Choices.Contains(choice))
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["profile"] = ["یکی از گزینه‌ها را انتخاب کنید: خودکار، سرور، یا یکی از رده‌ها."],
            });
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } env)
            throw ApiException.Conflict(
                $"رده سخت‌افزار را متغیر محیطی {EnvironmentVariable} (با مقدار «{env}») تعیین می‌کند و تا وقتی هست تغییر raval.json اثری ندارد.",
                "profile_from_environment");
        if (!File.Exists(options.ConfigFile))
            throw ApiException.Conflict("raval.json در پوشهٔ داده نیست؛ رده را روی خود سرور با «raval setup --profile» تعیین کنید.", "no_config_file");
        var next = Sized(choice);
        var pool = Pool(next);
        if (await MaxConnections(ct) is { } max && PgConfig.MaxConnections(pool) > max)
            throw ApiException.Conflict(
                $"PostgreSQL این سرور برای {Fa(max)} اتصال تنظیم شده و رده «{TierNames[next.Tier]}» به {Fa(PgConfig.MaxConnections(pool))} اتصال نیاز دارد؛ " +
                $"این رده را روی خود سرور با «raval setup --profile {choice}» انتخاب کنید تا PostgreSQL هم برای آن تنظیم شود.",
                "database_too_small");
        var before = Saved() ?? "auto";
        try { Write(options.ConfigFile, choice); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            throw ApiException.Conflict($"raval.json نوشته نشد ({e.Message})؛ رده را روی خود سرور با «raval setup --profile {choice}» تغییر دهید.", "config_not_written");
        }
        var restart = input.Restart && CanRestart && choice != profile.Configured;
        await audit.Write(who, "system.hardware_profile_changed", "server", profile.Hardware.Machine,
            new { from = before, to = choice, tier = next.Tier, running = profile.Tier, restart }, ct: ct);
        if (restart) Restart(who);
        return new { profile = choice, tier = next.Tier, pending = choice != profile.Configured && !restart, restarting = restart };
    }

    /// <summary>What the tier would size on this hardware with resources.profile = <paramref name="choice"/>.</summary>
    private HardwareProfile Sized(string choice) => HardwareProfile.From(profile.Hardware, new RavalOptions { Resources = { Profile = choice } });

    /// <summary>The pool the server opens with that sizing (raval.json db.maxPoolSize wins, as in Db).</summary>
    private int Pool(HardwareProfile p) => options.Db.MaxPoolSize > 0 ? options.Db.MaxPoolSize : Math.Max(p.DbPoolSize, 10);

    private async Task<int?> MaxConnections(CancellationToken ct)
    {
        try { return await db.Scalar<int>("select current_setting('max_connections')::int", ct: ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "max_connections could not be read");
            return null;
        }
    }

    /// <summary>raval.json's resources.profile now (null when there is no file or it cannot be read).</summary>
    private string? Saved()
    {
        try
        {
            if (!File.Exists(options.ConfigFile)) return null;
            var root = JsonNode.Parse(File.ReadAllText(options.ConfigFile), documentOptions: FileOptions) as JsonObject;
            return HardwareProfile.Choice((root?["resources"] as JsonObject)?["profile"]?.GetValue<string>());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static readonly JsonDocumentOptions FileOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Sets resources.profile and nothing else: every other value of the file stays as written (environment
    /// overrides are not written into it), through a temporary file so a reader never sees half of it.</summary>
    internal static void Write(string file, string choice)
    {
        var root = JsonNode.Parse(File.ReadAllText(file), documentOptions: FileOptions) as JsonObject
                   ?? throw new InvalidOperationException("raval.json is not a JSON object");
        if (root["resources"] is not JsonObject resources)
        {
            resources = new JsonObject();
            root["resources"] = resources;
        }
        resources["profile"] = choice;
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>Stops the service with <see cref="RestartExitCode"/> once the answer is on its way; Windows' recovery
    /// starts it again with the new tier.</summary>
    private void Restart(UserContext who)
    {
        if (!OperatingSystem.IsWindows() || services.GetService<IHostLifetime>() is not ServiceBase service) return;
        log.LogWarning("{User} changed the hardware tier on the Operations page: the service stops with exit code {Code} so that Windows' service " +
                       "recovery starts it again with the new tier.", who.User?.Username, RestartExitCode);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            service.ExitCode = RestartExitCode;
            lifetime.StopApplication();
        });
    }

    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/hardware", "admin");
        g.MapGet("/", async (UserContext who, AccessService access, HardwareTierService tiers, CancellationToken ct) =>
            Results.Ok(await tiers.Status(who, access, ct)));
        g.MapPut("/profile", async (HardwareProfileInput input, UserContext who, AccessService access, HardwareTierService tiers, CancellationToken ct) =>
            Results.Ok(await tiers.Change(who, access, input, ct)));
    }
}
