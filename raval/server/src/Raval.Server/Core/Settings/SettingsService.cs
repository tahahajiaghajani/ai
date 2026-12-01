using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Security;

namespace Raval.Core.Settings;

/// <summary>Marks a settings record: its database key and the global permission needed to change it.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SettingsSectionAttribute(string key, Perm manage) : Attribute
{
    public string Key { get; } = key;
    public Perm Manage { get; } = manage;
}

/// <summary>A string property stored encrypted and never returned to the browser (shown as <see cref="SettingsService.Mask"/>).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SecretAttribute : Attribute;

/// <summary>A section that checks what the browser sends before it is saved (throws <c>ApiException.Validation</c>);
/// stored values are loaded unchecked.</summary>
public interface IValidatedSettings
{
    void Validate();
}

/// <summary>
/// Runtime settings: one jsonb row per section in core.settings; defaults are the record's initial values.
/// Sections are plain classes with [SettingsSection]; modules declare their own (e.g. AiSettings).
/// </summary>
public sealed class SettingsService(Db db, IServiceProvider services)
{
    public const string Mask = "••••••••";
    private readonly ConcurrentDictionary<Type, object> _cache = new();
    private SecretProtector? Protector => services.GetService<SecretProtector>();

    public static string KeyOf(Type t) => t.GetCustomAttribute<SettingsSectionAttribute>()?.Key
        ?? throw new InvalidOperationException($"{t.Name} has no [SettingsSection]");

    public static IEnumerable<Type> Sections() =>
        typeof(SettingsService).Assembly.GetTypes().Where(t => t.GetCustomAttribute<SettingsSectionAttribute>() is not null);

    public async Task<T> Get<T>(CancellationToken ct = default) where T : class, new()
    {
        if (_cache.TryGetValue(typeof(T), out var hit)) return (T)hit;
        var json = await db.Scalar<string>("select value::text from core.settings where key = @k", new { k = KeyOf(typeof(T)) }, ct);
        var value = json is null ? new T() : JsonSerializer.Deserialize<T>(json, Json.Options) ?? new T();
        DecryptSecrets(value);
        _cache[typeof(T)] = value;
        return value;
    }

    public async Task Set<T>(T value, Guid? by, CancellationToken ct = default) where T : class, new()
    {
        var copy = JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Json.Options), Json.Options)!;
        EncryptSecrets(copy);
        await db.Exec("""
            insert into core.settings(key, value, updated_at, updated_by) values (@k, @v, now(), @by)
            on conflict (key) do update set value = excluded.value, updated_at = now(), updated_by = excluded.updated_by
            """, new { k = KeyOf(typeof(T)), v = new Jsonb(JsonSerializer.Serialize(copy, Json.Options)), by }, ct);
        _cache.TryRemove(typeof(T), out _);
    }

    public void Invalidate() => _cache.Clear();

    /// <summary>Section as the browser sees it: secrets masked.</summary>
    public async Task<JsonNode> GetForClient(Type t, CancellationToken ct = default)
    {
        var m = typeof(SettingsService).GetMethod(nameof(Get))!.MakeGenericMethod(t);
        var value = await (dynamic)m.Invoke(this, [ct])!;
        var node = JsonSerializer.SerializeToNode((object)value, t, Json.Options)!.AsObject();
        foreach (var p in SecretProps(t))
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(p.Name);
            if (!string.IsNullOrEmpty(p.GetValue(value) as string)) node[name] = Mask;
        }
        return node;
    }

    /// <summary>Saves a section sent by the browser; a secret left as the mask keeps its stored value.</summary>
    public async Task SetFromClient(Type t, JsonNode body, Guid? by, CancellationToken ct = default)
    {
        var current = await (dynamic)typeof(SettingsService).GetMethod(nameof(Get))!.MakeGenericMethod(t).Invoke(this, [ct])!;
        var incoming = body.Deserialize(t, Json.Options) ?? throw ApiException.BadRequest("تنظیمات خالی است.");
        if (incoming is IValidatedSettings validated) validated.Validate();
        foreach (var p in SecretProps(t))
            if (p.GetValue(incoming) as string == Mask) p.SetValue(incoming, p.GetValue((object)current));
        if (incoming is IValidatedSettings v && v.Validate() is { Count: > 0 } errors) throw ApiException.Validation(errors);
        var set = typeof(SettingsService).GetMethod(nameof(Set))!.MakeGenericMethod(t);
        await (Task)set.Invoke(this, [incoming, by, ct])!;
    }

    private static IEnumerable<PropertyInfo> SecretProps(Type t) =>
        t.GetProperties().Where(p => p.PropertyType == typeof(string) && p.GetCustomAttribute<SecretAttribute>() is not null);

    private void EncryptSecrets(object value)
    {
        foreach (var p in SecretProps(value.GetType()))
            if (p.GetValue(value) is string s && s.Length > 0 && !s.StartsWith("v1:", StringComparison.Ordinal))
                p.SetValue(value, Protector?.Protect(s) ?? s);
    }

    private void DecryptSecrets(object value)
    {
        foreach (var p in SecretProps(value.GetType()))
            if (p.GetValue(value) is string s && s.StartsWith("v1:", StringComparison.Ordinal) && Protector is { } pr)
                try { p.SetValue(value, pr.Unprotect(s)); } catch { p.SetValue(value, null); }
    }
}

/// <summary>A settings section that checks what an administrator saves; <see cref="SettingsService.SetFromClient"/>
/// answers 422 with these errors (field → Persian messages) and stores nothing.</summary>
public interface IValidatedSettings
{
    Dictionary<string, string[]> Validate();
}

// ------------------------------------------------------------------------------------------------ core sections

[SettingsSection("general", Perm.ManageSystem)]
public sealed class GeneralSettings
{
    public string OrgName { get; set; } = "سازمان";
    public string? OrgNameEn { get; set; }
    public Guid? LogoBlobId { get; set; }
    public string? SupportContact { get; set; }
    public string? LoginMessage { get; set; }
    /// <summary>Public base URL used in emails and notifications (https://raval.bank.local).</summary>
    public string? PublicUrl { get; set; }
}

[SettingsSection("security", Perm.ManageSecurity)]
public sealed class SecuritySettings : IValidatedSettings
{
    /// <summary>An unreadable allow-list entry would be skipped at sign-in and could shut out every remote administrator.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        var bad = IpAllowList.Where(e => !Auth.PasswordPolicy.TryParseNetwork(e, out _))
            .Select(e => $"«{e}» نشانی یا بازهٔ شبکهٔ معتبری نیست (مثل 10.1.2.3 یا 10.1.0.0/16).").ToArray();
        if (bad.Length > 0) errors["ipAllowList"] = bad;
        return errors;
    }

    public int PasswordMinLength { get; set; } = 10;
    public bool PasswordRequireUpper { get; set; } = false;
    public bool PasswordRequireDigit { get; set; } = true;
    public bool PasswordRequireSymbol { get; set; } = false;
    public int PasswordMaxAgeDays { get; set; } = 0;
    public int LockoutThreshold { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    public int SessionIdleMinutes { get; set; } = 60;
    public int SessionMaxHours { get; set; } = 12;
    public int MaxSessionsPerUser { get; set; } = 5;
    /// <summary>none | admins | all</summary>
    public string MfaRequired { get; set; } = "none";
    /// <summary>System administrators manage structure and security but read business data only where granted.</summary>
    public bool SeparationOfDuties { get; set; } = false;
    /// <summary>CIDR or single addresses allowed to sign in (empty = any).</summary>
    public List<string> IpAllowList { get; set; } = [];
    public bool AllowLocalLogin { get; set; } = true;
    /// <summary>Process tasks: the person who started a case may not approve it (maker-checker).</summary>
    public bool MakerChecker { get; set; } = true;
}

[SettingsSection("calendar", Perm.ManageSystem)]
public sealed class CalendarSettings
{
    /// <summary>Working days, 0 = Saturday … 6 = Friday.</summary>
    public List<int> WorkDays { get; set; } = [0, 1, 2, 3, 4];
    public string WorkStart { get; set; } = "07:30";
    public string WorkEnd { get; set; } = "15:30";
}

[SettingsSection("notifications", Perm.ManageSystem)]
public sealed class NotificationSettings
{
    public bool EmailEnabled { get; set; }
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 25;
    public bool SmtpSsl { get; set; }
    public string? SmtpUser { get; set; }
    [Secret] public string? SmtpPassword { get; set; }
    public string? FromAddress { get; set; }
    public string FromName { get; set; } = "روال";
    public bool SmsEnabled { get; set; }
    /// <summary>HTTP GET/POST template of the bank's SMS gateway, {mobile} and {text} are replaced.</summary>
    public string? SmsUrlTemplate { get; set; }
    public string SmsMethod { get; set; } = "GET";
    [Secret] public string? SmsApiKey { get; set; }
}

[SettingsSection("storage", Perm.ManageSystem)]
public sealed class StorageSettings
{
    public int MaxUploadMb { get; set; } = 100;
    public List<string> BlockedExtensions { get; set; } = [".exe", ".bat", ".cmd", ".com", ".scr", ".ps1", ".vbs", ".js", ".msi", ".dll", ".hta", ".jar"];
    /// <summary>Command run on every upload; {file} is replaced. Exit code 0 = clean. E.g. the Defender CLI:
    /// "C:\Program Files\Windows Defender\MpCmdRun.exe" -Scan -ScanType 3 -File {file} -DisableRemediation</summary>
    public string? AntivirusCommand { get; set; }
    /// <summary>A scan that takes longer is stopped and the upload refused (nothing is accepted unscanned).</summary>
    public int AntivirusTimeoutSeconds { get; set; } = 120;
}

[SettingsSection("backup", Perm.ManageBackups)]
public sealed class BackupSettings
{
    public bool Enabled { get; set; } = true;
    public string At { get; set; } = "02:00";
    public int KeepDays { get; set; } = 14;
    public string? Path { get; set; }
}

[SettingsSection("retention", Perm.ManageDataRetention)]
public sealed class RetentionSettings
{
    public int JobsDoneDays { get; set; } = 7;
    public int JobsFailedDays { get; set; } = 60;
    public int NotificationsDays { get; set; } = 180;
    public int AiUsageDays { get; set; } = 365;
    /// <summary>0 = keep forever (recommended for banks).</summary>
    public int AuditYears { get; set; } = 0;
}
