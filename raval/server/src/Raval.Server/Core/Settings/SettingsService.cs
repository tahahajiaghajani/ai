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

/// <summary>A property the browser reads but a save of the section does not change: it has its own (audited) action,
/// e.g. pausing a queue lane, and <see cref="SettingsService.SetFromClient"/> keeps the stored value.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class KeptOnSaveAttribute : Attribute;


/// <summary>One field a save changed: its value before and after (as stored), or for a [Secret] only that it changed.</summary>
public sealed record SettingChange(string Field, JsonNode? Before, JsonNode? After, bool Secret = false);

/// <summary>What a save did: the version it recorded in core.settings_history (null: nothing changed) and the changes.</summary>
public sealed record SettingsSaved(Guid? Version, IReadOnlyList<SettingChange> Changes);

/// <summary>
/// Runtime settings: one jsonb row per section in core.settings; defaults are the record's initial values.
/// Sections are plain classes with [SettingsSection]; modules declare their own (e.g. AiSettings).
/// Every save that changes a section — from the browser, an action of its own (a paused queue lane), the first run or a
/// restore — records a version in core.settings_history in the same transaction: the section as saved (secrets never
/// kept: only whether they changed) and the field-by-field changes, which the saving endpoint also writes into its
/// audit event. The history starts with the section as it was before its first recorded change (no changes, no author).
/// </summary>
public sealed class SettingsService(Db db, IServiceProvider services)
{
    public const string Mask = "••••••••";
    private readonly ConcurrentDictionary<Type, object> _cache = new();
    // every save counts up: a read that a save overtook (it read the row before the save and would cache it after) is
    // returned but not cached, so the cache never holds a section older than the last save
    private readonly Lock _sync = new();
    private long _saves;
    private SecretProtector? Protector => services.GetService<SecretProtector>();

    public static string KeyOf(Type t) => t.GetCustomAttribute<SettingsSectionAttribute>()?.Key
        ?? throw new InvalidOperationException($"{t.Name} has no [SettingsSection]");

    public static IEnumerable<Type> Sections() =>
        typeof(SettingsService).Assembly.GetTypes().Where(t => t.GetCustomAttribute<SettingsSectionAttribute>() is not null);

    public async Task<T> Get<T>(CancellationToken ct = default) where T : class, new()
    {
        if (_cache.TryGetValue(typeof(T), out var hit)) return (T)hit;
        var saves = Interlocked.Read(ref _saves);
        var json = await db.Scalar<string>("select value::text from core.settings where key = @k", new { k = KeyOf(typeof(T)) }, ct);
        var value = json is null ? new T() : JsonSerializer.Deserialize<T>(json, Json.Options) ?? new T();
        DecryptSecrets(value);
        // read inside a transaction (on its connection): kept only once it committed, and only if no save overtook it
        db.AfterCommit(() =>
        {
            lock (_sync)
                if (_saves == saves) _cache[typeof(T)] = value;
        });
        return value;
    }

    /// <summary>Replaces a section (a copy of <paramref name="value"/> is stored), recording the version like every save.</summary>
    public Task<SettingsSaved> Set<T>(T value, Guid? by, CancellationToken ct = default) where T : class, new() =>
        ReadChangeWrite(typeof(T), _ => value, by, null, ct);

    /// <param name="before">the section as it was (secrets decrypted): the changes are counted against it</param>
    private async Task<SettingsSaved> Save(Type t, object value, object before, Guid? by, Guid? restoredFrom, CancellationToken ct)
    {
        var key = KeyOf(t);
        var changes = Changes(t, before, value);
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(value, t, Json.Options), t, Json.Options)!;
        EncryptSecrets(copy);
        Guid? version = null;
        if (changes.Count > 0)
        {
            // the history starts with the section as it was before its first recorded change
            await db.Exec("""
                insert into core.settings_history (id, key, value, changed_at)
                select @id, @key, @value, coalesce((select updated_at from core.settings where key = @key), now())
                where not exists (select 1 from core.settings_history where key = @key)
                """, new { id = Uuid7.New(), key, value = new Jsonb(HistoryJson(t, before)) }, ct);
            version = Uuid7.New();
            await db.Exec("""
                insert into core.settings_history (id, key, value, changed_at, changed_by, restored_from, changes)
                values (@version, @key, @value, now(), @by, @restoredFrom, @changes)
                """, new
            {
                version, key, by, restoredFrom, value = new Jsonb(HistoryJson(t, value)),
                changes = new Jsonb(JsonSerializer.Serialize(changes, Json.Options)),
            }, ct);
        }
        await db.Exec("""
            insert into core.settings(key, value, updated_at, updated_by) values (@k, @v, now(), @by)
            on conflict (key) do update set value = excluded.value, updated_at = now(), updated_by = excluded.updated_by
            """, new { k = key, v = new Jsonb(JsonSerializer.Serialize(copy, t, Json.Options)), by }, ct);
        Invalidate(t);
        // written inside a transaction: until it commits other requests still read the old value and may cache it
        db.AfterCommit(() => Invalidate(t));
        return new SettingsSaved(version, changes);
    }

    private static string JsonName(PropertyInfo p) => JsonNamingPolicy.CamelCase.ConvertName(p.Name);

    /// <summary>The section as the history keeps it: every value but the secrets (null), which are never kept.</summary>
    private static string HistoryJson(Type t, object value)
    {
        var node = JsonSerializer.SerializeToNode(value, t, Json.Options)!.AsObject();
        foreach (var p in SecretProps(t)) node[JsonName(p)] = null;
        return node.ToJsonString(Json.Options);
    }

    /// <summary>
    /// The fields <paramref name="after"/> changes against <paramref name="before"/> (both plain, secrets decrypted): the
    /// values before and after as stored, and for a secret only that it changed.
    /// </summary>
    public static List<SettingChange> Changes(Type t, object before, object after)
    {
        var secrets = SecretProps(t).ToDictionary(JsonName);
        var a = JsonSerializer.SerializeToNode(before, t, Json.Options)!.AsObject();
        var b = JsonSerializer.SerializeToNode(after, t, Json.Options)!.AsObject();
        var changes = new List<SettingChange>();
        foreach (var name in a.Select(x => x.Key).Union(b.Select(x => x.Key)))
        {
            if (secrets.TryGetValue(name, out var secret))
            {
                if ((secret.GetValue(before) as string ?? "") != (secret.GetValue(after) as string ?? "")) changes.Add(new(name, null, null, Secret: true));
                continue;
            }
            var (x, y) = (a[name], b[name]);
            if (!JsonNode.DeepEquals(x, y)) changes.Add(new(name, x?.DeepClone(), y?.DeepClone()));
        }
        return changes;
    }

    /// <summary>Drops the cached section and counts a save, so that a read that started before it is not cached.</summary>
    private void Invalidate(Type t)
    {
        lock (_sync)
        {
            _saves++;
            _cache.TryRemove(t, out _);
        }
    }

    /// <summary>Changes a copy of the stored section and saves it (never the instance <see cref="Get{T}"/> shares).</summary>
    public Task<SettingsSaved> Update<T>(Action<T> change, Guid? by, CancellationToken ct = default) where T : class, new() =>
        ReadChangeWrite(typeof(T), current =>
        {
            change((T)current);
            return current;
        }, by, null, ct);

    /// <summary>
    /// Read-change-write of one section (<see cref="Update{T}"/>, <see cref="SetFromClient"/>) that never loses a change
    /// made at the same time, by this server or another: the section's row is locked (select … for update) and read as last
    /// committed, changed and written — in the caller's transaction when one is open, so the lock lasts until it commits or
    /// rolls back (a change released before the commit would let another read the older section and overwrite this one),
    /// otherwise in a transaction of its own.
    /// </summary>
    private async Task<SettingsSaved> ReadChangeWrite(Type t, Func<object, object> change, Guid? by, Guid? restoredFrom, CancellationToken ct)
    {
        async Task<SettingsSaved> Run()
        {
            var key = KeyOf(t);
            // a section never saved gets its row first, so two first changes wait for each other as well (an empty value
            // reads as the defaults, and the write below replaces it)
            await db.Exec("insert into core.settings(key, value, updated_by) values (@key, '{}'::jsonb, @by) on conflict (key) do nothing", new { key, by }, ct);
            var json = await db.Scalar<string>("select value::text from core.settings where key = @key for update", new { key }, ct);
            var current = (json is null ? null : JsonSerializer.Deserialize(json, t, Json.Options)) ?? Activator.CreateInstance(t)!;
            DecryptSecrets(current);
            // the change may alter the instance it is given: the changes are counted against a copy taken before
            var before = JsonSerializer.Deserialize(JsonSerializer.Serialize(current, t, Json.Options), t, Json.Options)!;
            return await Save(t, change(current), before, by, restoredFrom, ct);
        }
        if (db.InTransaction) return await Run();
        SettingsSaved saved = null!;
        await db.Tx(async (_, _) => saved = await Run(), ct);
        return saved;
    }

    public void Invalidate()
    {
        lock (_sync)
        {
            _saves++;
            _cache.Clear();
        }
    }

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

    /// <summary>Saves a section sent by the browser; a secret left as the mask and a [KeptOnSave] property keep their
    /// stored values (the form's copy of the section may be older than a change made since through its own action).
    /// Returns the version recorded and the changes (for the caller's audit event, written in the same transaction).</summary>
    /// <param name="restoredFrom">the history version this save restores (<see cref="RestoreBody"/>)</param>
    public async Task<SettingsSaved> SetFromClient(Type t, JsonNode body, Guid? by, CancellationToken ct = default, Guid? restoredFrom = null)
    {
        var incoming = body.Deserialize(t, Json.Options) ?? throw ApiException.BadRequest("تنظیمات خالی است.");
        return await ReadChangeWrite(t, current =>
        {
            foreach (var p in SecretProps(t))
                if (p.GetValue(incoming) as string == Mask) p.SetValue(incoming, p.GetValue(current));
            foreach (var p in t.GetProperties().Where(p => p.CanWrite && p.GetCustomAttribute<KeptOnSaveAttribute>() is not null))
                p.SetValue(incoming, p.GetValue(current));
            if (incoming is IValidatedSettings v && v.Validate() is { Count: > 0 } errors) throw ApiException.Validation(errors);
            return incoming;
        }, by, restoredFrom, ct);
    }

    /// <summary>The versions of a section, newest first: when, by whom, what changed, which version a restore brought back.</summary>
    public Task<List<JsonObject>> History(Type t, CancellationToken ct = default) =>
        db.Rows("""
            select h.id, h.changed_at, h.changed_by, u.display_name as changed_by_name, h.restored_from, h.changes,
                   (h.changes is null) as baseline
            from core.settings_history h left join iam.users u on u.id = h.changed_by
            where h.key = @key order by h.seq desc limit 200
            """, new { key = KeyOf(t) }, ct);

    private async Task<(long Seq, DateTime ChangedAt, JsonObject Value)> Version(Type t, Guid id, CancellationToken ct)
    {
        var v = await db.One<(Guid Id, long Seq, DateTime ChangedAt, string Value)>(
            "select id, seq, changed_at, value::text from core.settings_history where id = @id and key = @key", new { id, key = KeyOf(t) }, ct);
        if (v.Id == Guid.Empty) throw ApiException.NotFound("این نسخه از تنظیمات پیدا نشد.");
        return (v.Seq, v.ChangedAt, JsonNode.Parse(v.Value)!.AsObject());
    }

    /// <summary>
    /// A version beside the section as it is now, field by field (<c>same</c>; <c>missing</c>: the field came after the
    /// version). Secrets show no values: only whether a later version changed them.
    /// </summary>
    public async Task<JsonObject> Compare(Type t, Guid id, CancellationToken ct = default)
    {
        var (seq, at, version) = await Version(t, id, ct);
        var current = (await GetForClient(t, ct)).AsObject();
        var changedSince = (await db.Query<string>("""
            select distinct c->>'field' from core.settings_history h cross join lateral jsonb_array_elements(coalesce(h.changes, '[]'::jsonb)) c
            where h.key = @key and h.seq > @seq and coalesce((c->>'secret')::boolean, false)
            """, new { key = KeyOf(t), seq }, ct)).ToHashSet();
        var secrets = SecretProps(t).Select(JsonName).ToHashSet();
        var fields = new JsonArray();
        foreach (var (name, now) in current)
            fields.Add(secrets.Contains(name)
                ? new JsonObject { ["field"] = name, ["secret"] = true, ["same"] = !changedSince.Contains(name) }
                : new JsonObject
                {
                    ["field"] = name, ["version"] = version[name]?.DeepClone(), ["current"] = now?.DeepClone(),
                    ["same"] = !version.ContainsKey(name) || JsonNode.DeepEquals(version[name], now), ["missing"] = !version.ContainsKey(name),
                });
        return new JsonObject { ["id"] = id, ["changedAt"] = at, ["fields"] = fields };
    }

    /// <summary>
    /// What restoring a version saves, as the browser would send it: the section as it is now with the version's values
    /// over it. Secrets stay as they are (the mask: the history keeps none), and so do fields the version does not have
    /// and [KeptOnSave] ones. The caller runs the section's save guards on it and saves it with
    /// <see cref="SetFromClient"/> (restoredFrom), which validates it like any save.
    /// </summary>
    public async Task<JsonNode> RestoreBody(Type t, Guid id, CancellationToken ct = default)
    {
        var (_, _, version) = await Version(t, id, ct);
        var body = (await GetForClient(t, ct)).AsObject();
        var secrets = SecretProps(t).Select(JsonName).ToHashSet();
        foreach (var (name, value) in version)
            if (!secrets.Contains(name) && body.ContainsKey(name)) body[name] = value?.DeepClone();
        return body;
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
    /// <summary>Public base URL used in emails, notifications and the verification QR of prints (https://raval.bank.local).</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The address people reach the server by, for the links it writes into what it makes (a record print's
    /// verification QR): <see cref="PublicUrl"/>, else the name setup gave the server (<c>server.hostName</c> with its HTTPS port,
    /// else its HTTP one; http://name when it listens on neither, as under tests) — never the Host header of a request, which
    /// whoever sends it chooses. No trailing slash.</summary>
    public string SiteUrl(Raval.App.ServerOptions server)
    {
        if (!string.IsNullOrWhiteSpace(PublicUrl)) return PublicUrl.Trim().TrimEnd('/');
        var host = string.IsNullOrWhiteSpace(server.HostName) ? "localhost" : server.HostName;
        return server.HttpsPort > 0 || server.HttpPort > 0
            ? Raval.App.Install.SetupUrl.Base(host, server.HttpsPort, server.HttpPort).TrimEnd('/')
            : Raval.App.Install.SetupUrl.Base(host, 0, 80).TrimEnd('/');
    }
}

[SettingsSection("security", Perm.ManageSecurity)]
public sealed class SecuritySettings : IValidatedSettings
{
    /// <summary>
    /// What sign-in and sessions can use: a session that may idle no minute (or live no hour) ends as it starts, a
    /// password of no characters, a lockout that never comes, a two-step requirement written in no known way (read as
    /// «none»), an unreadable allow-list entry (it names no network, which could shut out every remote administrator) and
    /// a network rule without a name, the people it names or a readable network are refused, within the limits of the
    /// page (web/src/modules/admin/pages/Security.tsx). What would shut out the administrator who saves it, and a rule
    /// naming a person, group, role or unit that does not exist, are <see cref="Security.SecuritySettingsGuard"/>'s to refuse.
    /// </summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        SettingsRules.Range(errors, "passwordMinLength", PasswordMinLength, 8, 64, "کمترین طول گذرواژه", "نویسه");
        SettingsRules.Range(errors, "passwordMaxAgeDays", PasswordMaxAgeDays, 0, 3650, "عمر گذرواژه", "روز");
        SettingsRules.Range(errors, "passwordMinAgeDays", PasswordMinAgeDays, 0, 30, "کمترین عمر گذرواژه", "روز");
        if (PasswordMaxAgeDays > 0 && PasswordMinAgeDays >= PasswordMaxAgeDays)
            SettingsRules.Add(errors, "passwordMinAgeDays", "کمترین عمر گذرواژه باید از عمر گذرواژه کمتر باشد؛ وگرنه گذرواژه پیش از آنکه بتوان عوضش کرد منقضی می‌شود.");
        SettingsRules.Range(errors, "passwordHistoryCount", PasswordHistoryCount, 0, 24, "گذرواژه‌های پیشین که دوباره پذیرفته نمی‌شوند");
        SettingsRules.Range(errors, "passwordExpiryWarningDays", PasswordExpiryWarningDays, 0, 90, "هشدار پیش از پایان عمر گذرواژه", "روز");
        if (PasswordBannedWords.Count > 500) SettingsRules.Add(errors, "passwordBannedWords", "واژه‌های ممنوع نباید بیش از ۵۰۰ باشد.");
        foreach (var w in PasswordBannedWords.Where(w => (w ?? "").Trim().Length is < 3 or > 64))
            SettingsRules.Add(errors, "passwordBannedWords", $"«{w}»: هر واژهٔ ممنوع باید ۳ تا ۶۴ نویسه باشد.");
        SettingsRules.Range(errors, "lockoutThreshold", LockoutThreshold, 3, 20, "قفل پس از چند تلاش ناموفق");
        SettingsRules.Range(errors, "lockoutMinutes", LockoutMinutes, 1, 1440, "مدت قفل", "دقیقه");
        SettingsRules.Range(errors, "sessionIdleMinutes", SessionIdleMinutes, 5, 1440, "پایان نشست پس از بی‌کاری", "دقیقه");
        SettingsRules.Range(errors, "sessionMaxHours", SessionMaxHours, 1, 168, "بیشترین عمر نشست", "ساعت");
        SettingsRules.Range(errors, "maxSessionsPerUser", MaxSessionsPerUser, 1, 50, "نشست هم‌زمان هر نفر");
        SettingsRules.Range(errors, "emergencySessionMinutes", EmergencySessionMinutes, 5, 240, "عمر نشست حساب اضطراری", "دقیقه");
        SettingsRules.OneOf(errors, "mfaRequired", MfaRequired, "ورود دومرحله‌ای", "none", "admins", "all");
        var bad = IpAllowList.Where(e => !Security.Networks.TryParse(e, out _)).Select(Unreadable).ToArray();
        if (bad.Length > 0) errors["ipAllowList"] = bad;
        if (NetworkRules.Count > MaxRules) SettingsRules.Add(errors, "networkRules", $"قاعده‌های شبکه نباید بیش از {Fa(MaxRules)} باشد.");
        for (var i = 0; i < NetworkRules.Count; i++)
        {
            var r = NetworkRules[i] ?? new NetworkRule();
            var name = r.Name?.Trim() ?? "";
            var label = name.Length > 0 ? $"«{name}»" : $"قاعدهٔ {Fa(i + 1)}";
            if (name.Length is 0 or > 100) SettingsRules.Add(errors, "networkRules", $"{label}: نام قاعده لازم است (تا ۱۰۰ نویسه).");
            if (!NetworkRule.Types.Contains(r.PrincipalType)) SettingsRules.Add(errors, "networkRules", $"{label}: معلوم نیست قاعده دربارهٔ چه کسانی است.");
            else if (r.PrincipalType != "admins" && r.PrincipalId is null) SettingsRules.Add(errors, "networkRules", $"{label}: کاربر، گروه، سمت یا واحد قاعده را انتخاب کنید.");
            if (r.Networks.Count == 0) SettingsRules.Add(errors, "networkRules", $"{label}: دست‌کم یک نشانی یا شبکه لازم است؛ قاعدهٔ بی‌شبکه کسی را راه نمی‌دهد.");
            else if (r.Networks.Count > MaxNetworks) SettingsRules.Add(errors, "networkRules", $"{label}: بیش از {Fa(MaxNetworks)} شبکه دارد.");
            foreach (var e in r.Networks.Where(e => !Security.Networks.TryParse(e, out _))) SettingsRules.Add(errors, "networkRules", $"{label}: {Unreadable(e)}");
        }
        return errors;
    }

    private const int MaxNetworks = 200, MaxRules = 50;
    private static string Fa(int n) => Persian.PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
    private static string Unreadable(string? e) => $"«{e}» نشانی یا بازهٔ شبکهٔ معتبری نیست (مثل 10.1.2.3 یا 10.1.0.0/16).";

    public int PasswordMinLength { get; set; } = 10;
    public bool PasswordRequireUpper { get; set; } = false;
    public bool PasswordRequireLower { get; set; } = false;
    public bool PasswordRequireDigit { get; set; } = true;
    public bool PasswordRequireSymbol { get; set; } = false;
    /// <summary>Local accounts must change a password older than this (0 = passwords do not expire).</summary>
    public int PasswordMaxAgeDays { get; set; } = 0;
    /// <summary>A person changes their own password again only this many days after the last change (0 = at once); a
    /// password they must change (reset, expired) is never held back.</summary>
    public int PasswordMinAgeDays { get; set; } = 0;
    /// <summary>Earlier passwords of an account that a new one may not repeat (besides the current one).</summary>
    public int PasswordHistoryCount { get; set; } = 5;
    /// <summary>With a maximum age: people are told this many days before their password expires (0 = not told).</summary>
    public int PasswordExpiryWarningDays { get; set; } = 14;
    /// <summary>Words no password may contain, in any case or keyboard layout (the bank's name, its brands), besides the
    /// built-in list of common passwords (<see cref="Auth.BannedPasswords"/>).</summary>
    public List<string> PasswordBannedWords { get; set => field = value ?? []; } = [];
    public int LockoutThreshold { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    public int SessionIdleMinutes { get; set; } = 60;
    public int SessionMaxHours { get; set; } = 12;
    public int MaxSessionsPerUser { get; set; } = 5;
    /// <summary>How long a session of an emergency account lasts (<see cref="Auth.EmergencyAccess"/>), at most
    /// <see cref="SessionMaxHours"/>: emergency access ends by itself.</summary>
    public int EmergencySessionMinutes { get; set; } = 60;
    /// <summary>none | admins | all</summary>
    public string MfaRequired { get; set; } = "none";
    /// <summary>An API token made in a session that checked a second factor counts as having passed two-step sign-in for
    /// an owner the policy demands it of; off: such owners' tokens are refused. A token made without one never counts.</summary>
    public bool ApiTokensCarryMfa { get; set; } = true;
    /// <summary>System administrators manage structure and security but read business data only where granted.</summary>
    public bool SeparationOfDuties { get; set; } = false;
    /// <summary>CIDR or single addresses (<see cref="Security.Networks"/>) everyone signs in and works from — checked at
    /// sign-in and on every request of a session or an API token (<see cref="Security.NetworkPolicy"/>); empty = any. A
    /// JSON null (an API client) is the list left out: empty.</summary>
    public List<string> IpAllowList { get; set => field = value ?? []; } = [];
    /// <summary>Narrower networks for some people, on top of <see cref="IpAllowList"/> (<see cref="NetworkRule"/>).</summary>
    public List<NetworkRule> NetworkRules { get; set => field = value ?? []; } = [];
    public bool AllowLocalLogin { get; set; } = true;
    /// <summary>Process tasks: the person who started a case may not approve it (maker-checker).</summary>
    public bool MakerChecker { get; set; } = true;
}

/// <summary>
/// Networks the people a rule names sign in and work from, besides the security policy's allow list: a person, the
/// members of a group (nested and dynamic ones too), the holders of a business role, the people of a unit and of the
/// units below it, or every administrator (<see cref="Auth.Administrators"/>). Rules only narrow: someone several rules
/// name works from where all of them allow (<see cref="Security.NetworkPolicy"/>).
/// </summary>
public sealed class NetworkRule
{
    public static readonly string[] Types = ["user", "group", "role", "org_unit", "admins"];

    public string Name { get; set; } = "";
    /// <summary>user | group | role | org_unit | admins</summary>
    public string PrincipalType { get; set; } = "group";
    /// <summary>The person, group, role or unit (none for «admins»).</summary>
    public Guid? PrincipalId { get; set; }
    /// <summary>Its name when the rule was saved, for the page; the id decides.</summary>
    public string? PrincipalName { get; set; }
    public List<string> Networks { get; set => field = value ?? []; } = [];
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
    // the antivirus command is not a setting: it is machine configuration (raval.json storage.antivirusCommand,
    // StorageOptions), so that nothing the database holds chooses a program the service runs. The key an earlier version
    // stored here is never read (AntivirusConfig.Earlier tells the page and the health check it is there)
    /// <summary>A scan that takes longer is stopped and the upload refused (nothing is accepted unscanned).</summary>
    public int AntivirusTimeoutSeconds { get; set; } = 120;
}

[SettingsSection("backup", Perm.ManageBackups)]
public sealed class BackupSettings : IValidatedSettings
{
    /// <summary>A time the scheduler cannot read skips every nightly backup without a word (JobWorker), a folder that is
    /// not a full path lands wherever the service happens to start (on Windows: System32), and keeping no day of dumps
    /// is not a choice the page offers (web: Operations.tsx).</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (!SettingsRules.IsClockTime(At)) SettingsRules.Add(errors, "at", "ساعت پشتیبان‌گیری را به شکل ۰۲:۰۰ (ساعت:دقیقه) بنویسید.");
        SettingsRules.Range(errors, "keepDays", KeepDays, 1, 3650, "نگهداری پشتیبان‌ها", "روز");
        SettingsRules.Range(errors, "maxImportGb", MaxImportGb, 1, 10240, "بیشترین اندازهٔ فایل بازگردانی", "گیگابایت");
        if (!string.IsNullOrWhiteSpace(Path) && !System.IO.Path.IsPathFullyQualified(Path.Trim()))
            SettingsRules.Add(errors, "path", @"پوشهٔ پشتیبان باید مسیر کامل باشد (مثل D:\RavalBackups یا \\nas\backups).");
        return errors;
    }

    public bool Enabled { get; set; } = true;
    public string At { get; set; } = "02:00";
    public int KeepDays { get; set; } = 14;
    public string? Path { get; set; }
    /// <summary>The largest package (.ravbak) «بازگردانی از فایل» takes, in GB: the upload streams to disk and stops there.</summary>
    public int MaxImportGb { get; set; } = 50;
}

[SettingsSection("retention", Perm.ManageDataRetention)]
public sealed class RetentionSettings : IValidatedSettings
{
    /// <summary>A negative number of days or years fails the nightly clean-up's SQL; 0 keeps everything of its kind.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        SettingsRules.Range(errors, "jobsDoneDays", JobsDoneDays, 0, 3650, "کارهای انجام‌شدهٔ صف", "روز");
        SettingsRules.Range(errors, "jobsFailedDays", JobsFailedDays, 0, 3650, "کارهای ناموفق صف", "روز");
        SettingsRules.Range(errors, "notificationsDays", NotificationsDays, 0, 3650, "اعلان‌ها", "روز");
        SettingsRules.Range(errors, "aiUsageDays", AiUsageDays, 0, 3650, "سابقهٔ مصرف هوش مصنوعی", "روز");
        SettingsRules.Range(errors, "auditYears", AuditYears, 0, 50, "رویدادنگار", "سال");
        return errors;
    }

    public int JobsDoneDays { get; set; } = 7;
    public int JobsFailedDays { get; set; } = 60;
    public int NotificationsDays { get; set; } = 180;
    public int AiUsageDays { get; set; } = 365;
    /// <summary>0 = keep forever (recommended for banks).</summary>
    public int AuditYears { get; set; } = 0;
}
