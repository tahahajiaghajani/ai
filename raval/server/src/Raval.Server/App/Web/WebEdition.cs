using System.Security.Cryptography;
using System.Text;
using Raval.App;

namespace Raval.App.Web;

/// <summary>
/// The web edition (docs/spec/WEB.md): the same server as a container on Vercel Functions, with its database at Supabase.
/// The image sets <c>RAVAL_WEB</c>; everything else comes from the project's environment variables, and nothing of it is
/// written to a file. What differs from a server of one's own, in one line each:
/// <list type="bullet">
/// <item>the process is paused between requests and may run several times at once: queued work runs inside requests
/// (<see cref="WebWork"/>), caches live for seconds (<see cref="WebCaches"/>), live news is polled (<see cref="LiveFeed"/>);</item>
/// <item>nothing on its disk lasts: files are kept in the database (<see cref="Raval.Core.Storage.BlobContent"/>), the log is
/// the console's;</item>
/// <item>the database is behind a transaction pooler (<see cref="Raval.Core.Data.Db"/>);</item>
/// <item>a request's body is at most 4.5 MB, so larger uploads arrive in parts (<see cref="WebUploads"/>).</item>
/// </list>
/// </summary>
public static class WebEdition
{
    public const string Switch = "RAVAL_WEB";
    public const string DatabaseUrl = "DATABASE_URL", SessionUrl = "DATABASE_SESSION_URL", AppSecret = "APP_SECRET", CronSecret = "CRON_SECRET",
        SetupToken = "SETUP_TOKEN", Port = "PORT";

    /// <summary>Shortest secret taken (characters): what people are told to make is 64 (openssl rand -hex 32).</summary>
    internal const int ShortestSecret = 32, ShortestSetupToken = 12;

    /// <summary>Longest a request may take on the host (Vercel's limit, seconds), and how long work inside one may go on so
    /// that what it did is recorded before the host ends it.</summary>
    public static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(300), WorkLimit = TimeSpan.FromSeconds(240);

    /// <summary>How long a pass over the queue takes up new jobs (<see cref="WebWork"/>), and the longest run of one: the last
    /// it takes up reaches its limit, and the grace after it (<see cref="Core.Jobs.JobLimits.Grace"/>), before the pass ends.
    /// So work that never fits is a failed attempt, dead after the last and told, as on a server of one's own; given back at
    /// the end of the pass it would begin again in every pass, and use up the month's processor time.</summary>
    public static readonly TimeSpan Claiming = TimeSpan.FromSeconds(25), RunLimit = TimeSpan.FromMinutes(3);

    /// <summary>Longest call to a model: it ends before the run that made it does, which then hears that the model did not
    /// answer (and goes on without it) instead of being stopped.</summary>
    public static readonly TimeSpan ModelLimit = TimeSpan.FromSeconds(150);

    /// <summary>Turns the options into the web edition's when the image asks for it (<see cref="Switch"/>).</summary>
    public static void Apply(RavalOptions o, Func<string, string?> env)
    {
        if (Clean(env(Switch)) is not { Length: > 0 } on || on is "0" or "off" or "false") return;
        var web = o.Web = new WebOptions { Enabled = true };

        // the address the host sends requests to: http behind its own TLS
        o.Server.HttpsPort = 0;
        o.Server.HttpPort = int.TryParse(Clean(env(Port)), out var port) && port is > 0 and < 65536 ? port : 80;
        o.Server.ListenAnyIp = true;
        o.Server.TrustedProxies = [];
        // what a server of one's own has and a container does not
        o.Ai.Runtime = "off";
        o.Security.WindowsAuth = false;
        o.Storage.AntivirusCommand = null;
        // one processor and 2 GB, shared by the requests of the moment; the thresholds of memory pressure are a server's,
        // which keeps memory for the database and the models beside it
        o.Resources.Profile = "small";
        o.Resources.MemoryHighPercent = 94;
        o.Resources.MemoryCriticalPercent = 98;

        Database(o, web, Clean(env(DatabaseUrl)), Clean(env(SessionUrl)));

        var secret = Clean(env(AppSecret));
        if (secret is null) web.Problems.Add(new(AppSecret, "یک رمز تصادفی ۶۴ نویسه‌ای بسازید و اینجا بگذارید؛ کلیدهای هوش مصنوعی و رمزهای ذخیره‌شده با آن رمزنگاری می‌شوند."));
        else if (secret.Length < ShortestSecret) web.Problems.Add(new(AppSecret, "این رمز کوتاه است؛ دست‌کم ۳۲ نویسهٔ تصادفی لازم است (پیشنهاد: ۶۴ نویسه)."));
        else o.Security.MasterKey = MasterKeyOf(secret);

        web.CronSecret = Clean(env(CronSecret));
        if (web.CronSecret is null) web.Problems.Add(new(CronSecret, "یک رمز تصادفی دیگر بسازید و اینجا بگذارید؛ زمان‌بند با آن خودش را معرفی می‌کند."));
        else if (web.CronSecret.Length < 16) web.Problems.Add(new(CronSecret, "این رمز کوتاه است؛ دست‌کم ۱۶ نویسهٔ تصادفی لازم است."));

        // needed only until the first administrator exists: a missing one does not stop the server, it keeps the first-run
        // page shut (AuthModule.FirstAdmin), which says what to do
        o.Security.SetupToken = Clean(env(SetupToken)) is { Length: >= ShortestSetupToken } token ? token : null;
    }

    /// <summary>
    /// The 256-bit key the stored secrets are encrypted with, from APP_SECRET: 64 hex digits (<c>openssl rand -hex 32</c>)
    /// and 44 characters of base64 are the key itself, anything else is hashed into one. The same text always gives the
    /// same key, so the variable must never change while the database holds secrets.
    /// </summary>
    internal static string MasterKeyOf(string secret)
    {
        if (secret.Length == 64 && secret.All(Uri.IsHexDigit)) return Convert.ToBase64String(Convert.FromHexString(secret));
        Span<byte> raw = stackalloc byte[32];
        if (secret.Length == 44 && Convert.TryFromBase64String(secret, raw, out var n) && n == 32) return Convert.ToBase64String(raw);
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("raval:web:" + secret)));
    }

    private static void Database(RavalOptions o, WebOptions web, string? url, string? sessionUrl)
    {
        if (url is null)
        {
            web.Problems.Add(new(DatabaseUrl, "نشانی پایگاه داده را بگذارید: در Supabase دکمهٔ Connect، روش Transaction pooler (درگاه ۶۵۴۳)."));
            return;
        }
        if (PostgresUrl.Read(url, out var problem) is not { } u)
        {
            web.Problems.Add(new(DatabaseUrl, problem));
            return;
        }
        (o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password, o.Db.SslMode) = (u.Host, u.Port, u.Database, u.Username, u.Password, u.SslMode ?? "require");
        o.Db.MaxPoolSize = 10;
        // Supabase's pooler: 6543 lends a connection for one transaction, 5432 on the same host gives a whole session
        if (sessionUrl is not null)
        {
            if (PostgresUrl.Read(sessionUrl, out problem) is not { } s)
            {
                web.Problems.Add(new(SessionUrl, problem));
                return;
            }
            (o.Db.Pooled, o.Db.SessionHost, o.Db.SessionPort) = (true, s.Host, s.Port);
        }
        else if (u.Port == PostgresUrl.TransactionPort || u.Host.EndsWith(PostgresUrl.PoolerHosts, StringComparison.OrdinalIgnoreCase))
            (o.Db.Pooled, o.Db.Port, o.Db.SessionHost, o.Db.SessionPort) = (true, PostgresUrl.TransactionPort, u.Host, PostgresUrl.SessionPort);
    }

    /// <summary>A variable's value without the spaces and quotes that come along when one is pasted; null when empty.</summary>
    internal static string? Clean(string? value)
    {
        value = value?.Trim();
        if (value is { Length: >= 2 } && value[0] is '"' or '\'' && value![^1] == value[0]) value = value[1..^1].Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}

/// <summary>A PostgreSQL address as Supabase and others write it: postgresql://user:password@host:port/database?sslmode=….</summary>
internal sealed record PostgresUrl(string Username, string Password, string Host, int Port, string Database, string? SslMode)
{
    /// <summary>Supabase's pooler: the port of its transaction mode, the one of its session mode, and its hosts' domain.</summary>
    public const int TransactionPort = 6543, SessionPort = 5432;
    public const string PoolerHosts = ".pooler.supabase.com";

    /// <summary>
    /// Reads an address by hand, not as a <see cref="Uri"/>: a password pasted without percent-encoding (with «#», «/», «?» or
    /// «@» in it) still reads right — the host starts after the last «@» —, and what is wrong is said in Persian.
    /// </summary>
    public static PostgresUrl? Read(string text, out string problem)
    {
        problem = "";
        var scheme = text.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase) ? 13 : text.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ? 11 : 0;
        if (scheme == 0)
        {
            problem = text.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? "این نشانی پروژهٔ Supabase است، نه نشانی پایگاه داده؛ نشانی‌ای را بگذارید که با postgresql:// شروع می‌شود."
                : "نشانی باید با postgresql:// شروع شود؛ آن را کامل از Supabase (دکمهٔ Connect) کپی کنید.";
            return null;
        }
        var rest = text[scheme..];
        var at = rest.LastIndexOf('@');
        var colon = rest.IndexOf(':');
        if (at <= 0 || colon <= 0 || colon > at)
        {
            problem = "نام کاربری و رمز در نشانی نیست؛ شکل درست: postgresql://نام:رمز@میزبان:۶۵۴۳/postgres.";
            return null;
        }
        var (user, password, tail) = (Uri.UnescapeDataString(rest[..colon]), rest[(colon + 1)..at], rest[(at + 1)..]);
        if (password.Length == 0 || password.Contains("YOUR-", StringComparison.OrdinalIgnoreCase) || (password.StartsWith('[') && password.EndsWith(']')))
        {
            problem = "به‌جای عبارت داخل کروشه، رمز پایگاه داده را بگذارید (همان رمزی که هنگام ساخت پروژه گرفتید).";
            return null;
        }
        password = Uri.UnescapeDataString(password);
        string? ssl = null;
        if (tail.IndexOf('?') is >= 0 and var q)
        {
            foreach (var pair in tail[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                if (pair.StartsWith("sslmode=", StringComparison.OrdinalIgnoreCase)) ssl = pair[8..].ToLowerInvariant();
            tail = tail[..q];
        }
        var slash = tail.IndexOf('/');
        var database = slash < 0 ? "" : Uri.UnescapeDataString(tail[(slash + 1)..]).Trim('/');
        var address = slash < 0 ? tail : tail[..slash];
        var port = SessionPort;
        if (address.LastIndexOf(':') is > 0 and var p && !address.EndsWith(']'))
        {
            if (!int.TryParse(address[(p + 1)..], out port) || port is < 1 or > 65535)
            {
                problem = "درگاه (عدد بعد از نام میزبان) درست نیست؛ برای Transaction pooler عدد ۶۵۴۳ است.";
                return null;
            }
            address = address[..p];
        }
        address = address.Trim('[', ']');
        if (address.Length == 0 || address.Any(char.IsWhiteSpace))
        {
            problem = "نام میزبان در نشانی درست نیست؛ آن را کامل از Supabase (دکمهٔ Connect) کپی کنید.";
            return null;
        }
        // the direct address answers on IPv6 only (without a paid add-on), which the host does not speak
        if (address.StartsWith("db.", StringComparison.OrdinalIgnoreCase) && address.EndsWith(".supabase.co", StringComparison.OrdinalIgnoreCase) && port != TransactionPort)
        {
            problem = "این نشانی Direct connection است و از Vercel باز نمی‌شود؛ در پنجرهٔ Connect روش Transaction pooler را انتخاب کنید (درگاه ۶۵۴۳).";
            return null;
        }
        return new(user, password, address, port, database.Length == 0 ? "postgres" : database, ssl);
    }
}
