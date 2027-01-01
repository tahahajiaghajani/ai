using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Security;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The whole server on a fresh database (like <see cref="TestApp"/>) with a fake LDAP directory, plus helpers for
/// users with given global permission levels, signed-in clients, API-token clients and waiting for jobs.
/// </summary>
public class AdminApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public FakeAiGateway Ai { get; } = new();
    public FakeLdap Ldap { get; } = new();
    public IServiceProvider Services => App.Services;
    public RavalOptions Options { get; private set; } = null!;
    public Db Db => Database.Db;

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-admin-test-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = "off" },
            // the tests' SMTP, SMS and service fakes listen on this machine's loopback, which only raval.json opens
            Outbound = { AllowLocal = ["127.0.0.1", "::1"] },
        };
        Configure(Options);
        TestDb.ThroughPooler(Options);
        App = ServerHost.Build([], Options, s =>
        {
            s.RemoveAll<IAiGateway>();
            s.AddSingleton<IAiGateway>(Ai);
            s.RemoveAll<ILdapGateway>();
            s.AddSingleton<ILdapGateway>(Ldap);
            ConfigureServices(s);
        }, b => b.WebHost.UseTestServer());
        await App.StartPatiently();
    }

    /// <summary>What a fixture changes in raval.json before the server is built (nothing here).</summary>
    protected virtual void Configure(RavalOptions options) { }

    /// <summary>Services a fixture adds or replaces (none here).</summary>
    protected virtual void ConfigureServices(IServiceCollection services) { }

    public Task DisposeAsync() => FixtureServer.End(App, Database, Options);

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public HttpClient Client()
    {
        var c = App.GetTestClient();
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        return c;
    }

    /// <summary>An active local user; <paramref name="levels"/> are global permission levels granted on the system root.</summary>
    public async Task<Guid> User(string username, bool admin = false, Guid? orgUnitId = null, string? displayName = null, string password = "Test-Pass-12345",
        params BuiltinLevels.Level[] levels)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Db.OpenAsync();
        await c.ExecuteAsync("""
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, org_unit_id, status)
            values (@id, @username, @dn, @h, @admin, @orgUnitId, 'active')
            """, new { id, username, dn = displayName ?? username, h = PasswordHasher.Hash(password), admin, orgUnitId });
        foreach (var l in admin ? [BuiltinLevels.SystemAdmin, .. levels] : levels)
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = WellKnown.SystemSecurable, id, lvl = l.Id });
        Get<AccessService>().InvalidatePrincipals();
        Get<AccessService>().InvalidateSecurables();
        return id;
    }

    public UserContext Ctx(Guid id, string username = "t", bool admin = false) =>
        UserContext.For(new SessionUser(id, username, username, null, admin, true, false, "test-" + id));

    /// <summary>A client signed in with a session cookie (from <paramref name="from"/>: the address the server sees).</summary>
    public async Task<HttpClient> Login(string username, string password = "Test-Pass-12345", IPAddress? from = null)
    {
        var c = CookieClient(from);
        var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password });
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"login failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    /// <summary>A client that keeps cookies; its requests come from <paramref name="from"/> (none: the test server's
    /// default, no address at all).</summary>
    public HttpClient CookieClient(IPAddress? from = null)
    {
        var handler = from is null ? App.GetTestServer().CreateHandler() : App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = from);
        var cookies = new CookieHandler { InnerHandler = handler };
        var c = new HttpClient(cookies) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        return c;
    }

    /// <summary>A client that calls the API with "Authorization: Bearer rv_…" (from <paramref name="from"/>: the address the
    /// server sees).</summary>
    public HttpClient TokenClient(string token, IPAddress? from = null)
    {
        var c = from is null
            ? App.GetTestClient()
            : new HttpClient(App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = from)) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    /// <summary>Waits until the job is finished (done, failed, dead or cancelled) and returns it.</summary>
    public async Task<JobRow> WaitJob(Guid id, int seconds = 60)
    {
        var queue = Get<JobQueue>();
        for (var i = 0; i < seconds * 10; i++)
        {
            var j = await queue.Get(id);
            if (j is { Status: "done" or "failed" or "dead" or "cancelled" }) return j;
            await Task.Delay(100);
        }
        throw new TimeoutException($"job {id} did not finish");
    }

    /// <summary>Waits for a condition checked against the database.</summary>
    public async Task<bool> Eventually(Func<Task<bool>> check, int seconds = 30)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            if (await check()) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly CookieContainer _jar = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = _jar.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(header)) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var s in set) _jar.SetCookies(request.RequestUri!, s);
            return response;
        }
    }
}

public static class AdminHttp
{
    public static async Task<JsonNode> DeleteJson(this HttpClient c, string url) => await (await c.DeleteAsync(url)).Json();

    /// <summary>The HTTP status of a call (for permission checks).</summary>
    public static async Task<int> Status(this HttpClient c, HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        else if (method != HttpMethod.Get && method != HttpMethod.Delete) req.Content = JsonContent.Create(new { });
        using var r = await c.SendAsync(req);
        return (int)r.StatusCode;
    }

    public static async Task<(int Status, JsonNode? Body)> Send(this HttpClient c, HttpMethod method, string url, object? body = null)
    {
        using var req = new HttpRequestMessage(method, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var r = await c.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text));
    }

    public static string Str(this JsonNode? n, string key) => n?[key]?.GetValue<string>() ?? "";
}

/// <summary>
/// An in-memory directory: entries with attributes, passwords per DN, a service account, a tiny LDAP filter evaluator
/// (and/or/not, equality with * wildcards, presence) and a switch to simulate an unreachable server.
/// </summary>
public sealed class FakeLdap : ILdapGateway
{
    public string ServiceDn { get; set; } = "CN=svc-raval,OU=Service,DC=bank,DC=local";
    public string ServicePassword { get; set; } = "Svc-Pass-1";
    public bool Down { get; set; }
    /// <summary>Some directories let a disabled account bind; Raval must then notice userAccountControl itself.</summary>
    public bool BindDisabledAccounts { get; set; }
    public ConcurrentDictionary<string, LdapEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, string> Passwords { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Binds;

    public LdapEntry AddUser(string sam, string display, string password, string ou = "OU=Staff,DC=bank,DC=local", string? department = null, string? title = null,
        string? mail = null, string? manager = null, string? employeeId = null, bool disabled = false, params string[] memberOf)
    {
        var dn = $"CN={display},{ou}";
        var attrs = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ["top", "person", "organizationalPerson", "user"],
            ["objectCategory"] = ["person"],
            ["sAMAccountName"] = [sam],
            ["userPrincipalName"] = [$"{sam}@bank.local"],
            ["displayName"] = [display],
            ["cn"] = [display],
            ["objectGUID"] = [Guid.NewGuid().ToString()],
            ["userAccountControl"] = [disabled ? "514" : "512"],
            ["distinguishedName"] = [dn],
        };
        if (department is not null) attrs["department"] = [department];
        if (title is not null) attrs["title"] = [title];
        if (mail is not null) attrs["mail"] = [mail];
        if (manager is not null) attrs["manager"] = [manager];
        if (employeeId is not null) attrs["employeeID"] = [employeeId];
        if (memberOf.Length > 0) attrs["memberOf"] = memberOf;
        var e = new LdapEntry(dn, attrs);
        Entries[dn] = e;
        Passwords[dn] = password;
        return e;
    }

    public LdapEntry AddGroup(string cn, string ou = "OU=Groups,DC=bank,DC=local", params string[] members)
    {
        var dn = $"CN={cn},{ou}";
        var e = new LdapEntry(dn, new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectClass"] = ["top", "group"],
            ["cn"] = [cn],
            ["objectGUID"] = [Guid.NewGuid().ToString()],
            ["member"] = members,
            ["distinguishedName"] = [dn],
        });
        Entries[dn] = e;
        return e;
    }

    public void SetAttribute(string dn, string name, params string[] values)
    {
        var e = Entries[dn];
        var attrs = new Dictionary<string, string[]>(e.Attributes, StringComparer.OrdinalIgnoreCase) { [name] = values };
        Entries[dn] = new LdapEntry(dn, attrs);
    }

    /// <summary>Domain controllers (host names) that cannot be reached; <see cref="Down"/>: none can.</summary>
    public ConcurrentDictionary<string, bool> DownHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Every bind as "host:port", in order (failover tests).</summary>
    public ConcurrentQueue<string> Attempts { get; } = new();
    /// <summary>Told whose password is being looked at, before the answer.</summary>
    public Action<string>? Binding { get; set; }

    public ILdapSession Bind(DirectorySettings settings, LdapServer server, string user, string password)
    {
        Interlocked.Increment(ref Binds);
        Attempts.Enqueue(server.ToString());
        Binding?.Invoke(user);
        if (Down || DownHosts.ContainsKey(server.Host)) throw new LdapUnavailableException($"سرور دامنه {server.Host} در دسترس نیست (آزمایشی).");
        if (string.IsNullOrEmpty(user)) return new Session(this);
        if (string.IsNullOrEmpty(password)) throw new LdapBindException("گذرواژه خالی است.");
        if (string.Equals(user, ServiceDn, StringComparison.OrdinalIgnoreCase))
            return password == ServicePassword ? new Session(this) : throw new LdapBindException("حساب سرویس رد شد.");
        var entry = Entries.Values.FirstOrDefault(e => string.Equals(e.Dn, user, StringComparison.OrdinalIgnoreCase)
            || string.Equals(e.First("userPrincipalName"), user, StringComparison.OrdinalIgnoreCase)
            || (user.Contains('\\') && string.Equals(e.First("sAMAccountName"), user[(user.IndexOf('\\') + 1)..], StringComparison.OrdinalIgnoreCase)));
        if (entry is null || !Passwords.TryGetValue(entry.Dn, out var pw) || pw != password) throw new LdapBindException("نام کاربری یا گذرواژه در دامنه درست نیست.");
        if (entry.First("userAccountControl") == "514" && !BindDisabledAccounts) throw new LdapBindException("حساب در دامنه غیرفعال است.", "disabled");
        return new Session(this);
    }

    private sealed class Session(FakeLdap ldap) : ILdapSession
    {
        public IEnumerable<LdapEntry> Search(string baseDn, string filter, IReadOnlyCollection<string> attributes, int sizeLimit = 0)
        {
            if (ldap.Down) throw new LdapUnavailableException("down");
            var pos = 0;
            var f = Filter.Parse(filter, ref pos);
            var n = 0;
            foreach (var e in ldap.Entries.Values.OrderBy(e => e.Dn))
            {
                if (baseDn.Length > 0 && !e.Dn.EndsWith(baseDn, StringComparison.OrdinalIgnoreCase)) continue;
                if (!f(e)) continue;
                yield return e;
                if (sizeLimit > 0 && ++n >= sizeLimit) yield break;
            }
        }

        public void Dispose() { }
    }

    private static class Filter
    {
        public static Func<LdapEntry, bool> Parse(string s, ref int i)
        {
            if (s[i] != '(') throw new FormatException("filter");
            i++;
            Func<LdapEntry, bool> result;
            if (s[i] is '&' or '|')
            {
                var and = s[i] == '&';
                i++;
                var parts = new List<Func<LdapEntry, bool>>();
                while (s[i] == '(') parts.Add(Parse(s, ref i));
                result = and ? e => parts.All(p => p(e)) : e => parts.Any(p => p(e));
            }
            else if (s[i] == '!')
            {
                i++;
                var inner = Parse(s, ref i);
                result = e => !inner(e);
            }
            else
            {
                var end = s.IndexOf(')', i);
                var item = s[i..end];
                i = end;
                var eq = item.IndexOf('=');
                var name = item[..eq];
                var value = Unescape(item[(eq + 1)..]);
                result = e =>
                {
                    var values = name.Equals("distinguishedName", StringComparison.OrdinalIgnoreCase) ? [e.Dn] : e.All(name);
                    if (value == "*") return values.Length > 0;
                    var pattern = "^" + string.Join(".*", value.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "$";
                    return values.Any(v => System.Text.RegularExpressions.Regex.IsMatch(v, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                };
            }
            if (s[i] != ')') throw new FormatException("filter");
            i++;
            return result;
        }

        private static string Unescape(string v) =>
            v.Replace(@"\2a", "\u0001").Replace(@"\28", "(").Replace(@"\29", ")").Replace(@"\5c", "\\").Replace(@"\00", "\0")
             .Replace("\u0001", "*" /* an escaped star is literal; the fake treats it like any other star */);
    }
}

/// <summary>A minimal SMTP server that accepts everything (AUTH PLAIN/LOGIN too) and keeps the messages; "reject" in an address gets a 550.</summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public ConcurrentQueue<(string From, List<string> To, string Data)> Messages { get; } = new();

    public FakeSmtpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Accept();
    }

    private async Task Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Handle(client);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake.bank.local ESMTP");
            string from = "";
            var to = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
            {
                var cmd = line.ToUpperInvariant();
                if (cmd.StartsWith("EHLO")) { await writer.WriteLineAsync("250-fake.bank.local"); await writer.WriteLineAsync("250-8BITMIME"); await writer.WriteLineAsync("250 AUTH PLAIN LOGIN"); }
                else if (cmd.StartsWith("HELO")) await writer.WriteLineAsync("250 fake.bank.local");
                else if (cmd.StartsWith("AUTH PLAIN")) { if (line.Trim().Length <= 10) { await writer.WriteLineAsync("334 "); await reader.ReadLineAsync(); } await writer.WriteLineAsync("235 2.7.0 ok"); }
                else if (cmd.StartsWith("AUTH LOGIN")) { await writer.WriteLineAsync("334 VXNlcm5hbWU6"); await reader.ReadLineAsync(); await writer.WriteLineAsync("334 UGFzc3dvcmQ6"); await reader.ReadLineAsync(); await writer.WriteLineAsync("235 2.7.0 ok"); }
                else if (cmd.StartsWith("MAIL FROM")) { from = line[10..].Trim(); to.Clear(); await writer.WriteLineAsync("250 2.1.0 ok"); }
                else if (cmd.StartsWith("RCPT TO"))
                {
                    if (cmd.Contains("REJECT")) await writer.WriteLineAsync("550 5.1.1 no such user");
                    else { to.Add(line[8..].Trim().Trim('<', '>')); await writer.WriteLineAsync("250 2.1.5 ok"); }
                }
                else if (cmd == "DATA")
                {
                    await writer.WriteLineAsync("354 end with <CRLF>.<CRLF>");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } l && l != ".") data.Append(l.StartsWith("..") ? l[1..] : l).Append("\r\n");
                    Messages.Enqueue((from, [.. to], data.ToString()));
                    await writer.WriteLineAsync("250 2.0.0 queued");
                }
                else if (cmd == "QUIT") { await writer.WriteLineAsync("221 bye"); return; }
                else await writer.WriteLineAsync("250 ok");
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A minimal HTTP endpoint standing in for the bank's SMS gateway; keeps request lines and bodies.</summary>
public sealed class FakeSmsGateway : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public ConcurrentQueue<(string RequestLine, string Body)> Requests { get; } = new();
    public string Answer { get; set; } = "OK";
    public int StatusCode { get; set; } = 200;

    public FakeSmsGateway()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Accept();
    }

    private async Task Accept()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _ = Handle(client);
        }
    }

    private async Task Handle(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            // the head up to the blank line, then exactly Content-Length bytes (a Persian body is multi-byte UTF-8)
            var received = new List<byte>();
            var one = new byte[1];
            while (!(received.Count >= 4 && received[^4] == '\r' && received[^3] == '\n' && received[^2] == '\r' && received[^1] == '\n'))
            {
                if (await stream.ReadAsync(one) == 0) break;
                received.Add(one[0]);
            }
            var lines = Encoding.ASCII.GetString([.. received]).Split("\r\n");
            var requestLine = lines[0];
            var length = 0;
            foreach (var h in lines.Skip(1))
                if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(h[15..].Trim());
            var body = new byte[length];
            var read = 0;
            while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read, length - read)); if (n == 0) break; read += n; }
            Requests.Enqueue((requestLine, Encoding.UTF8.GetString(body, 0, read)));
            var bytes = Encoding.UTF8.GetBytes(Answer);
            var head = $"HTTP/1.1 {StatusCode} X\r\nContent-Type: text/plain\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(bytes);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
