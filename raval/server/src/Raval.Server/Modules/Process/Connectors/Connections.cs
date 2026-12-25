using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Connectors;

public sealed record SecretPair(string? Name, string? Value);
/// <summary>A client certificate as a PFX (PKCS#12, base64) and its password; <c>Remove</c> drops the stored one.</summary>
public sealed record CertificateInput(string? Pfx, string? Password, bool? Remove);
public sealed record ConnectionInput(string? Name, string? Title, string? Description, string? BaseUrl, string? AuthType, string? Username,
    string? Password, string? Token, List<SecretPair>? Headers, List<SecretPair>? Values, CertificateInput? Certificate, string? ServerThumbprint);

public sealed class ConnectionRow
{
    public Guid Id { get; set; }
    public Guid SecurableId { get; set; }
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string BaseUrl { get; set; } = "";
    public string AuthType { get; set; } = "none";
    public string? Username { get; set; }
    public JsonObject Secrets { get; set; } = [];
    public JsonObject? Certificate { get; set; }
    public string? ServerThumbprint { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public const string Columns = "id, securable_id, name, title, description, base_url, auth_type, username, secrets, certificate, server_thumbprint, created_at, updated_at";

    public JsonObject Headers => Secrets["headers"] as JsonObject ?? [];
    public JsonObject Values => Secrets["values"] as JsonObject ?? [];
}

/// <summary>
/// Named connections of service tasks (/api/process-connections): a base URL and the credentials sent to it — basic or
/// bearer authentication, secret headers, secret values for <c>{{secret.name}}</c> placeholders, a client certificate and
/// an optional pinned server certificate. Secrets are encrypted with the server's secret protection, never returned
/// (<see cref="SettingsService.Mask"/> stands for a stored one) and kept only for the destination they were typed for.
/// Integration administrators (ManageIntegrations) create, change and delete connections; a designer puts one in a model
/// with the «طراحی فرایند» right on it (<see cref="DemandUse"/>). Every change and every refused use is audited.
/// </summary>
public sealed partial class ConnectionStore(Db db, AccessService access, Securables securables, AuditService audit, SettingsService settings, IServiceProvider services)
{
    public const string Mask = SettingsService.Mask;
    public static readonly string[] AuthTypes = ["none", "basic", "bearer"];
    private const int MaxSecretChars = 4000;
    private const int MaxPfxBytes = 64 * 1024;

    [GeneratedRegex("^[a-z][a-z0-9_-]{1,60}$")]
    public static partial Regex NamePattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,59}$")]
    private static partial Regex HeaderPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,39}$")]
    private static partial Regex ValuePattern();

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "content-type", "transfer-encoding", "connection", "soapaction",
    };

    private SecretProtector? Protector => services.GetService<SecretProtector>();

    // ------------------------------------------------------------------------------------------ reading

    public async Task<List<JsonObject>> List(UserContext who, bool usableOnly, CancellationToken ct)
    {
        var manage = (await access.Global(who, ct)).Has(Perm.ManageIntegrations);
        var result = new List<JsonObject>();
        foreach (var r in await db.Query<ConnectionRow>($"select {ConnectionRow.Columns} from bpm.connections where deleted_at is null order by title", ct: ct))
        {
            var use = await access.Has(who, r.SecurableId, Perm.DesignProcess, ct);
            if (usableOnly ? !use : !use && !manage) continue;
            result.Add(View(r, manage, use));
        }
        return result;
    }

    public async Task<JsonObject> Get(UserContext who, Guid id, CancellationToken ct)
    {
        var r = await Row(id, ct);
        var manage = (await access.Global(who, ct)).Has(Perm.ManageIntegrations);
        var use = await access.Has(who, r.SecurableId, Perm.DesignProcess, ct);
        if (!manage && !use) throw ApiException.NotFound("اتصال پیدا نشد.");
        var view = View(r, manage, use);
        if (manage) view["usedBy"] = new JsonArray((await Uses(r.Name, ct)).Select(u => (JsonNode?)u).ToArray());
        return view;
    }

    private async Task<ConnectionRow> Row(Guid id, CancellationToken ct) =>
        await db.One<ConnectionRow>($"select {ConnectionRow.Columns} from bpm.connections where id = @id and deleted_at is null", new { id }, ct)
        ?? throw ApiException.NotFound("اتصال پیدا نشد.");

    /// <summary>A connection as people see it: the names of its secrets, never their values.</summary>
    private static JsonObject View(ConnectionRow r, bool manage, bool use)
    {
        static JsonArray Masked(JsonObject o) => new(o.Select(kv => (JsonNode?)new JsonObject { ["name"] = kv.Key, ["value"] = Mask }).ToArray());
        return new JsonObject
        {
            ["id"] = r.Id, ["securableId"] = r.SecurableId, ["name"] = r.Name, ["title"] = r.Title, ["description"] = r.Description,
            ["baseUrl"] = r.BaseUrl, ["authType"] = r.AuthType, ["username"] = r.Username,
            ["password"] = r.Secrets["password"] is null ? null : Mask,
            ["token"] = r.Secrets["token"] is null ? null : Mask,
            ["headers"] = Masked(r.Headers),
            ["values"] = Masked(r.Values),
            ["certificate"] = r.Certificate?.DeepClone(),
            ["serverThumbprint"] = r.ServerThumbprint,
            ["createdAt"] = r.CreatedAt, ["updatedAt"] = r.UpdatedAt,
            ["canManage"] = manage, ["canUse"] = use,
        };
    }

    // ------------------------------------------------------------------------------------------ changing

    public async Task<Guid> Create(UserContext who, ConnectionInput input, CancellationToken ct)
    {
        await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
        var name = input.Name?.Trim() ?? "";
        var errors = new Dictionary<string, List<string>>();
        if (!NamePattern().IsMatch(name)) Add(errors, "name", "نام باید با حرف کوچک لاتین شروع شود و فقط حرف کوچک، عدد، - و _ داشته باشد.");
        var built = await Build(input, null, errors, ct);
        Throw(errors);
        if (await db.Scalar<bool>("select exists(select 1 from bpm.connections where name = @name and deleted_at is null)", new { name }, ct))
            throw ApiException.Conflict("اتصالی با این نام وجود دارد.", "duplicate");
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            var sid = await securables.Create(tx, "connection", WellKnown.SystemSecurable, built.Title, who.Id, null, ct: ct);
            // its own ACL (the system root's grants are global): the creator gets full control and gives others the right to use it
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = @sid where id = @sid", new { sid }, ct));
            if (who.User is not null)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, granted_by, reason)
                    values (gen_random_uuid(), @sid, 'user', @uid, @lvl, @uid, 'سازندهٔ اتصال')
                    """, new { sid, uid = who.Id, lvl = BuiltinLevels.FullControl.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.connections (id, securable_id, name, title, description, base_url, auth_type, username, secrets, certificate, server_thumbprint, created_by, updated_by)
                values (@id, @sid, @name, @Title, @Description, @BaseUrl, @AuthType, @Username, @secrets, @certificate, @ServerThumbprint, @by, @by)
                """, new
            {
                id, sid, name, built.Title, built.Description, built.BaseUrl, built.AuthType, built.Username, secrets = new Jsonb(built.Secrets),
                certificate = new Jsonb(built.Certificate), built.ServerThumbprint, by = who.Id,
            }, ct));
            await audit.Write(who, "process.connection_created", "connection", id.ToString(), Summary(name, built, null), null, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task Update(UserContext who, Guid id, ConnectionInput input, CancellationToken ct)
    {
        await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
        var row = await Row(id, ct);
        if (!string.IsNullOrWhiteSpace(input.Name) && input.Name.Trim() != row.Name)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام اتصال پس از ساخت تغییر نمی‌کند؛ مدل‌ها با این نام به آن اشاره می‌کنند."] });
        var errors = new Dictionary<string, List<string>>();
        var built = await Build(input, row, errors, ct);
        Throw(errors);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.connections set title = @Title, description = @Description, base_url = @BaseUrl, auth_type = @AuthType, username = @Username,
                  secrets = @secrets, certificate = @certificate, server_thumbprint = @ServerThumbprint, updated_by = @by, updated_at = now()
                where id = @id
                """, new
            {
                id, built.Title, built.Description, built.BaseUrl, built.AuthType, built.Username, secrets = new Jsonb(built.Secrets),
                certificate = new Jsonb(built.Certificate), built.ServerThumbprint, by = who.Id,
            }, ct));
            await securables.Rename(tx, row.SecurableId, built.Title, ct);
            await audit.Write(who, "process.connection_updated", "connection", id.ToString(), Summary(row.Name, built, row), null, tx, ct);
        }, ct);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
        var row = await Row(id, ct);
        var uses = await Uses(row.Name, ct);
        if (uses.Count > 0)
            throw ApiException.Conflict($"این اتصال در فرایند {string.Join("، ", uses.Select(u => "«" + u["name"]!.GetValue<string>() + "»").Distinct())} به کار رفته است؛ پیش از حذف، آن را از مدل‌ها بردارید.", "in_use");
        await db.Tx(async (c, tx) =>
        {
            // the encrypted secrets go with it; the row stays for the audit trail
            await c.ExecuteAsync(tx.Cmd("update bpm.connections set deleted_at = now(), secrets = '{}'::jsonb, updated_by = @by, updated_at = now() where id = @id",
                new { id, by = who.Id }, ct));
            await audit.Write(who, "process.connection_deleted", "connection", id.ToString(), new { row.Name, row.Title, row.BaseUrl }, null, tx, ct);
        }, ct);
    }

    /// <summary>Processes whose draft or one of whose published versions calls through the connection.</summary>
    public async Task<List<JsonObject>> Uses(string name, CancellationToken ct)
    {
        var result = new List<JsonObject>();
        var versions = await db.Query<(Guid Id, string Name, int Version)>("""
            select p.id, p.name, v.version from bpm.process_versions v join bpm.processes p on p.id = v.process_id
            where p.deleted_at is null and jsonb_path_exists(v.model, '$.nodes.*.config.connector ? (@.connection == $n)', jsonb_build_object('n', @name::text))
            order by p.name, v.version
            """, new { name }, ct);
        var drafts = await db.Query<(Guid Id, string Name, string? Xml)>("""
            select id, name, draft_xml from bpm.processes where deleted_at is null and position(@name in coalesce(draft_xml, '')) > 0
            """, new { name }, ct);
        var inDraft = drafts.Where(d => ConnectionNames(BpmnParser.Parse(d.Xml).Model).Contains(name)).Select(d => d.Id).ToHashSet();
        foreach (var g in versions.GroupBy(v => (v.Id, v.Name)))
            result.Add(new JsonObject
            {
                ["processId"] = g.Key.Id, ["name"] = g.Key.Name, ["draft"] = inDraft.Remove(g.Key.Id),
                ["versions"] = new JsonArray(g.Select(v => (JsonNode?)v.Version).ToArray()),
            });
        foreach (var d in drafts.Where(d => inDraft.Contains(d.Id)))
            result.Add(new JsonObject { ["processId"] = d.Id, ["name"] = d.Name, ["draft"] = true, ["versions"] = new JsonArray() });
        return result;
    }

    /// <summary>The connections a model calls through.</summary>
    public static SortedSet<string> ConnectionNames(ProcessModel? model)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var n in (IEnumerable<FlowNode>?)model?.Nodes.Values ?? [])
            if (n.Obj("connector")?["connection"].S() is { Length: > 0 } name) names.Add(name);
        return names;
    }

    // ------------------------------------------------------------------------------------------ use in models

    /// <summary>
    /// A designer puts a connection in a model only with «طراحی فرایند» on it: when saving a draft, for each service task
    /// whose call changed or is new (<paramref name="before"/> = the stored draft); when publishing, for every call the
    /// version makes. The refusal is audited.
    /// </summary>
    public async Task DemandUse(UserContext who, ProcessRow process, ProcessModel? before, ProcessModel after, string action, CancellationToken ct)
    {
        if (who.IsSystem) return;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var n in after.Nodes.Values)
        {
            if (n.Obj("connector") is not { } con || con["connection"].S() is not { Length: > 0 } name) continue;
            var old = before is not null && before.Nodes.TryGetValue(n.Id, out var o) ? o.Obj("connector") : null;
            if (before is null || old is null || !JsonNode.DeepEquals(old, con)) names.Add(name);
        }
        foreach (var name in names)
        {
            var row = await db.One<(Guid Id, Guid SecurableId, string Title)>("select id, securable_id, title from bpm.connections where name = @name and deleted_at is null", new { name }, ct);
            if (row.Id == Guid.Empty) continue; // unknown: the linter says so (and blocks publishing)
            if (await access.Has(who, row.SecurableId, Perm.DesignProcess, ct)) continue;
            await audit.Write(who, "process.connection_refused", "process", process.Id.ToString(), new { connection = name, action }, process.WorkspaceId, ct: ct);
            throw ApiException.Forbidden($"استفاده از اتصال «{row.Title}» ({name}) در مدل فرایندها به شما سپرده نشده است؛ مدیر یکپارچه‌سازی باید دسترسی «طراحی فرایند» آن را به شما بدهد.");
        }
    }

    // ------------------------------------------------------------------------------------------ validation

    private sealed record Built(string Title, string? Description, string BaseUrl, string AuthType, string? Username, JsonObject Secrets,
        JsonObject? Certificate, string? ServerThumbprint, List<string> Rotated);

    private static void Add(Dictionary<string, List<string>> errors, string key, string message)
    {
        if (!errors.TryGetValue(key, out var list)) errors[key] = list = [];
        list.Add(message);
    }

    private static void Throw(Dictionary<string, List<string>> errors)
    {
        if (errors.Count > 0) throw ApiException.Validation(errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }

    /// <summary>The same scheme, host and port: a stored secret is kept only for the destination it was typed for.</summary>
    public static bool SameOrigin(string? a, string? b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && string.Equals(x.Scheme, y.Scheme, StringComparison.OrdinalIgnoreCase) && string.Equals(x.IdnHost, y.IdnHost, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port;

    private async Task<Built> Build(ConnectionInput input, ConnectionRow? current, Dictionary<string, List<string>> errors, CancellationToken ct)
    {
        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0) Add(errors, "title", "عنوان اتصال لازم است.");
        else if (title.Length > 200) Add(errors, "title", "عنوان اتصال حداکثر ۲۰۰ نویسه است.");
        var baseUrl = input.BaseUrl?.Trim().TrimEnd('/') ?? "";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var b) || b.Scheme is not ("http" or "https"))
            Add(errors, "baseUrl", "نشانی پایه باید یک نشانی کامل http یا https باشد (مانند https://esb.bank.local/api).");
        else if (!string.IsNullOrEmpty(b.UserInfo)) Add(errors, "baseUrl", "نام کاربری و گذرواژه در نشانی پذیرفته نیست؛ احراز هویت اتصال را به کار ببرید.");
        else if (!string.IsNullOrEmpty(b.Query) || !string.IsNullOrEmpty(b.Fragment)) Add(errors, "baseUrl", "نشانی پایه پارامتر (?) یا # ندارد.");
        else if (ExternalConnectors.CheckUrl(baseUrl, await settings.Get<ProcessSettings>(ct)) is { } bad) Add(errors, "baseUrl", bad);
        var authType = string.IsNullOrWhiteSpace(input.AuthType) ? "none" : input.AuthType.Trim();
        if (!AuthTypes.Contains(authType)) Add(errors, "authType", "نوع احراز هویت شناخته نیست.");
        var keep = current is not null && SameOrigin(current.BaseUrl, baseUrl);
        var moved = current is not null && !keep;
        var protector = Protector;
        var secrets = new JsonObject();
        var rotated = new List<string>();

        // a secret typed now is encrypted; the mask keeps the stored one — only for the same destination
        string? Secret(string field, string label, string? typed, string? stored, bool required)
        {
            if (typed == Mask)
            {
                if (stored is null) { Add(errors, field, $"{label} را وارد کنید."); return null; }
                if (moved) { Add(errors, field, $"نشانی پایه به میزبان دیگری رفته است؛ {label} را دوباره وارد کنید."); return null; }
                return stored;
            }
            if (string.IsNullOrEmpty(typed))
            {
                if (required) Add(errors, field, $"{label} لازم است.");
                return null;
            }
            if (typed.Length > MaxSecretChars) { Add(errors, field, $"{label} حداکثر {PersianText.FormatNumber(MaxSecretChars)} نویسه است."); return null; }
            if (protector is null) { Add(errors, field, "کلید رمزنگاری سامانه تنظیم نشده است؛ اعتبارنامه ذخیره نمی‌شود."); return null; }
            rotated.Add(label);
            return protector.Protect(typed);
        }

        string? username = null;
        if (authType == "basic")
        {
            username = input.Username?.Trim();
            if (string.IsNullOrEmpty(username)) Add(errors, "username", "نام کاربری لازم است.");
            else if (username.Contains(':')) Add(errors, "username", "نام کاربری نباید «:» داشته باشد.");
            if (Secret("password", "گذرواژه", input.Password, current?.Secrets["password"].S(), true) is { } p) secrets["password"] = p;
        }
        if (authType == "bearer" && Secret("token", "توکن", input.Token, current?.Secrets["token"].S(), true) is { } t) secrets["token"] = t;

        var headers = new JsonObject();
        foreach (var h in input.Headers ?? [])
        {
            var name = h.Name?.Trim() ?? "";
            if (!HeaderPattern().IsMatch(name) || ReservedHeaders.Contains(name)) { Add(errors, "headers", $"نام سرآیند «{name}» پذیرفته نیست."); continue; }
            if (headers.Any(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase))) { Add(errors, "headers", $"سرآیند «{name}» تکراری است."); continue; }
            if (authType != "none" && name.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
            {
                Add(errors, "headers", "سرآیند Authorization را احراز هویت اتصال می‌سازد؛ آن را جداگانه ننویسید.");
                continue;
            }
            var stored = current?.Headers.FirstOrDefault(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase)).Value.S();
            if (Secret("headers", $"مقدار سرآیند «{name}»", h.Value, stored, true) is { } v) headers[name] = v;
        }
        if (headers.Count > 0) secrets["headers"] = headers;

        var values = new JsonObject();
        foreach (var x in input.Values ?? [])
        {
            var name = x.Name?.Trim() ?? "";
            if (!ValuePattern().IsMatch(name)) { Add(errors, "values", $"نام مقدار محرمانهٔ «{name}» باید با حرف لاتین شروع شود و فقط حرف، عدد و _ داشته باشد."); continue; }
            if (values.ContainsKey(name)) { Add(errors, "values", $"مقدار محرمانهٔ «{name}» تکراری است."); continue; }
            if (Secret("values", $"مقدار محرمانهٔ «{name}»", x.Value, current?.Values[name].S(), true) is { } v) values[name] = v;
        }
        if (values.Count > 0) secrets["values"] = values;

        JsonObject? certificate = null;
        if (input.Certificate is { Remove: true }) { }
        else if (input.Certificate is { Pfx: { Length: > 0 } pfx } cert)
        {
            byte[] bytes = [];
            try { bytes = Convert.FromBase64String(pfx); }
            catch (FormatException) { Add(errors, "certificate", "فایل گواهی خوانا نیست."); }
            if (bytes.Length > MaxPfxBytes) Add(errors, "certificate", "فایل گواهی بیش از ۶۴ کیلوبایت است.");
            else if (bytes.Length > 0 && Describe(bytes, cert.Password, errors) is { } info)
            {
                if (protector is null) Add(errors, "certificate", "کلید رمزنگاری سامانه تنظیم نشده است؛ گواهی ذخیره نمی‌شود.");
                else
                {
                    secrets["certificate"] = protector.Protect(pfx);
                    if (!string.IsNullOrEmpty(cert.Password)) secrets["certificatePassword"] = protector.Protect(cert.Password);
                    certificate = info;
                    rotated.Add("گواهی کارخواه");
                }
            }
        }
        else if (current?.Secrets["certificate"] is not null)
        {
            if (moved) Add(errors, "certificate", "نشانی پایه به میزبان دیگری رفته است؛ گواهی کارخواه را دوباره بارگذاری کنید.");
            else
            {
                secrets["certificate"] = current.Secrets["certificate"]!.DeepClone();
                if (current.Secrets["certificatePassword"] is { } cp) secrets["certificatePassword"] = cp.DeepClone();
                certificate = (JsonObject?)current.Certificate?.DeepClone();
            }
        }

        string? pin = null;
        if (!string.IsNullOrWhiteSpace(input.ServerThumbprint))
        {
            pin = Regex.Replace(input.ServerThumbprint, @"[\s:]", "").ToUpperInvariant();
            if (!Regex.IsMatch(pin, "^[0-9A-F]{64}$")) Add(errors, "serverThumbprint", "اثر انگشت گواهی سرور باید SHA-256 (۶۴ رقم شانزده‌شانزدهی) باشد.");
        }
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        return new Built(title, description, baseUrl, authType, username, secrets, certificate, pin, rotated);
    }

    /// <summary>What people see of a client certificate; null (with an error) when it cannot be used.</summary>
    private static JsonObject? Describe(byte[] pfx, string? password, Dictionary<string, List<string>> errors)
    {
        X509Certificate2 cert;
        try { cert = ConnectionClients.Load(pfx, password); }
        catch (CryptographicException) { Add(errors, "certificate", "فایل گواهی یا گذرواژهٔ آن درست نیست."); return null; }
        using (cert)
        {
            if (!cert.HasPrivateKey) { Add(errors, "certificate", "این گواهی کلید خصوصی ندارد؛ فایل PFX همراه کلید خصوصی لازم است."); return null; }
            if (cert.NotAfter.ToUniversalTime() <= DateTime.UtcNow) { Add(errors, "certificate", "این گواهی منقضی شده است."); return null; }
            return new JsonObject
            {
                ["subject"] = cert.Subject, ["issuer"] = cert.Issuer, ["thumbprint"] = cert.GetCertHashString(HashAlgorithmName.SHA256),
                ["notAfter"] = cert.NotAfter.ToUniversalTime(),
            };
        }
    }

    /// <summary>What the audit trail keeps of a change: names and destinations, never a secret.</summary>
    private static object Summary(string name, Built b, ConnectionRow? before) => new
    {
        name, title = b.Title, baseUrl = b.BaseUrl, authType = b.AuthType, username = b.Username,
        headers = (b.Secrets["headers"] as JsonObject ?? []).Select(h => h.Key).ToArray(),
        values = (b.Secrets["values"] as JsonObject ?? []).Select(v => v.Key).ToArray(),
        certificate = b.Certificate?["thumbprint"].S(), serverThumbprint = b.ServerThumbprint,
        rotated = b.Rotated,
        previousBaseUrl = before is not null && before.BaseUrl != b.BaseUrl ? before.BaseUrl : null,
    };
}

/// <summary>A connection with its secrets in the clear, for one call (never stored, logged or returned).</summary>
public sealed record ResolvedConnection(Guid Id, string Name, Uri Base, List<(string Name, string Value)> Headers, Dictionary<string, string> Values,
    byte[]? Certificate, string? CertificatePassword, string? ServerThumbprint, long Stamp);

/// <summary>Loads a connection by name for a call and decrypts its secrets.</summary>
public sealed class ConnectionResolver(Db db, IServiceProvider services)
{
    public async Task<ResolvedConnection?> Resolve(string name, CancellationToken ct)
    {
        var r = await db.One<ConnectionRow>($"select {ConnectionRow.Columns} from bpm.connections where name = @name and deleted_at is null", new { name }, ct);
        if (r is null) return null;
        var protector = services.GetService<SecretProtector>();
        string Open(JsonNode? stored)
        {
            var s = stored.S();
            if (string.IsNullOrEmpty(s)) return "";
            if (protector is null) throw new InvalidOperationException("کلید رمزنگاری سامانه تنظیم نشده است؛ اعتبارنامه‌های اتصال خوانده نمی‌شوند.");
            try { return protector.Unprotect(s); }
            catch (CryptographicException) { throw new InvalidOperationException($"اعتبارنامه‌های اتصال «{r.Name}» با کلید رمزنگاری کنونی خوانده نمی‌شوند؛ آن‌ها را دوباره وارد کنید."); }
        }
        var headers = new List<(string, string)>();
        if (r.AuthType == "basic")
            headers.Add(("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{r.Username}:{Open(r.Secrets["password"])}"))));
        else if (r.AuthType == "bearer") headers.Add(("Authorization", "Bearer " + Open(r.Secrets["token"])));
        foreach (var (k, v) in r.Headers) headers.Add((k, Open(v)));
        var values = r.Values.ToDictionary(kv => kv.Key, kv => Open(kv.Value), StringComparer.Ordinal);
        byte[]? pfx = r.Secrets["certificate"] is { } c ? Convert.FromBase64String(Open(c)) : null;
        var pfxPassword = r.Secrets["certificatePassword"] is { } cp ? Open(cp) : null;
        return new ResolvedConnection(r.Id, r.Name, new Uri(r.BaseUrl), headers, values, pfx, pfxPassword, r.ServerThumbprint, r.UpdatedAt.Ticks);
    }
}

/// <summary>
/// HTTP clients of calls through connections. A connection with a client certificate or a pinned server certificate
/// gets its own handler (rebuilt when the connection changes): the certificate is offered only to the connection's
/// host, the pin is accepted only for it; every other call uses the connectors' client (no redirects followed).
/// </summary>
public sealed class ConnectionClients(IHttpClientFactory http, Raval.Core.Security.OutboundGuard guard) : IDisposable
{
    private readonly ConcurrentDictionary<Guid, (long Stamp, HttpClient Client)> _clients = new();

    public static X509Certificate2 Load(byte[] pfx, string? password) =>
        X509CertificateLoader.LoadPkcs12(pfx, password, OperatingSystem.IsWindows() ? X509KeyStorageFlags.MachineKeySet : X509KeyStorageFlags.EphemeralKeySet);

    public HttpClient For(ResolvedConnection? c)
    {
        if (c is null || c.Certificate is null && c.ServerThumbprint is null) return http.CreateClient(ExternalConnectors.HttpClientName);
        while (true)
        {
            if (_clients.TryGetValue(c.Id, out var e) && e.Stamp == c.Stamp) return e.Client;
            var fresh = (c.Stamp, new HttpClient(Handler(c, guard), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan });
            if (e.Client is null ? _clients.TryAdd(c.Id, fresh) : _clients.TryUpdate(c.Id, fresh, e))
            {
                // calls still running on the replaced client finish first
                if (e.Client is { } old) _ = Task.Delay(TimeSpan.FromMinutes(15)).ContinueWith(_ => old.Dispose(), TaskScheduler.Default);
                return fresh.Item2;
            }
            fresh.Item2.Dispose();
        }
    }

    public static SocketsHttpHandler Handler(ResolvedConnection c, Raval.Core.Security.OutboundGuard guard)
    {
        var host = c.Base.IdnHost;
        var cert = c.Certificate is { } pfx ? Load(pfx, c.CertificatePassword) : null;
        var pin = c.ServerThumbprint;
        bool Ours(object sender, string? targetHost) =>
            string.Equals(targetHost ?? (sender as SslStream)?.TargetHostName, host, StringComparison.OrdinalIgnoreCase);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = guard.ConnectCallback,
            SslOptions = new SslClientAuthenticationOptions
            {
                LocalCertificateSelectionCallback = cert is null ? null : (sender, targetHost, _, _, _) => Ours(sender, targetHost) ? cert : null!,
                RemoteCertificateValidationCallback = (sender, remote, _, errors) =>
                    errors == SslPolicyErrors.None
                    || pin is not null && remote is not null && Ours(sender, null)
                       && string.Equals(remote.GetCertHashString(HashAlgorithmName.SHA256), pin, StringComparison.OrdinalIgnoreCase),
            },
        };
    }

    public void Dispose()
    {
        foreach (var (_, e) in _clients) e.Client.Dispose();
        _clients.Clear();
    }
}

/// <summary>/api/process-connections — named connections of service tasks.</summary>
public static class ConnectionEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/process-connections", "process-connections");

        g.MapGet("/", async (bool? usable, UserContext who, ConnectionStore store, CancellationToken ct) =>
            Results.Ok(await store.List(who, usable == true, ct)));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ConnectionStore store, CancellationToken ct) =>
            Results.Ok(await store.Get(who, id, ct)));

        g.MapPost("/", async (ConnectionInput input, UserContext who, ConnectionStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.Create(who, input, ct) }));

        g.MapPut("/{id:guid}", async (Guid id, ConnectionInput input, UserContext who, ConnectionStore store, CancellationToken ct) =>
        {
            await store.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, ConnectionStore store, CancellationToken ct) =>
        {
            await store.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
