using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Security;

namespace Raval.Tests.WebHosting;

/// <summary>What the web edition takes from its environment (docs/spec/WEB.md): the addresses, the secrets, and what it says
/// while one of them is missing or wrong.</summary>
public class WebEditionTests
{
    private static RavalOptions With(params (string Name, string? Value)[] variables)
    {
        var all = WebApp.Variables("Host=db.test;Port=5432;Username=raval;Password=raval;Database=raval");
        foreach (var (name, value) in variables) all[name] = value;
        return Container.Configured(all);
    }

    private static string? Problem(RavalOptions o, string variable) => o.Web.Problems.SingleOrDefault(p => p.Variable == variable)?.Message;

    [Fact]
    public void AnAddressOfSupabaseIsReadAsItIsCopied()
    {
        var u = PostgresUrl.Read("postgresql://postgres.abcdefghijkl:p%40ss%2Fword@aws-0-eu-central-1.pooler.supabase.com:6543/postgres", out var problem);
        Assert.Equal("", problem);
        Assert.Equal(new PostgresUrl("postgres.abcdefghijkl", "p@ss/word", "aws-0-eu-central-1.pooler.supabase.com", 6543, "postgres", null), u);
    }

    [Theory]
    // a password pasted as it is, without percent-encoding: the host starts after the last «@»
    [InlineData("postgresql://u:a#b/c?d@e:f@h.test:6543/postgres", "u", "a#b/c?d@e:f", "h.test", 6543, "postgres", null)]
    [InlineData("postgresql://u:50%off@h.test/app", "u", "50%off", "h.test", 5432, "app", null)]
    [InlineData("postgres://u:p@h.test", "u", "p", "h.test", 5432, "postgres", null)]
    [InlineData("POSTGRESQL://u:p@h.test:5433/?pgbouncer=true&sslmode=Disable", "u", "p", "h.test", 5433, "postgres", "disable")]
    [InlineData("postgresql://u:p@[::1]:5433/app", "u", "p", "::1", 5433, "app", null)]
    [InlineData("postgresql://u:p@db.abcdefgh.supabase.co:6543/postgres", "u", "p", "db.abcdefgh.supabase.co", 6543, "postgres", null)]
    public void AddressesOfEveryShape(string text, string user, string password, string host, int port, string database, string? ssl)
    {
        Assert.Equal(new PostgresUrl(user, password, host, port, database, ssl), PostgresUrl.Read(text, out var problem));
        Assert.Equal("", problem);
    }

    [Theory]
    [InlineData("https://abcdefgh.supabase.co", "نشانی پروژهٔ Supabase")]
    [InlineData("Host=h.test;Username=u;Password=p", "postgresql://")]
    [InlineData("postgresql://h.test:6543/postgres", "نام کاربری و رمز")]
    [InlineData("postgresql://u@h.test:6543/postgres", "نام کاربری و رمز")]
    [InlineData("postgresql://postgres.abc:[YOUR-PASSWORD]@h.pooler.supabase.com:6543/postgres", "داخل کروشه")]
    [InlineData("postgresql://u:@h.test:6543/postgres", "رمز پایگاه داده")]
    [InlineData("postgresql://u:p@h.test:65x3/postgres", "درگاه")]
    [InlineData("postgresql://u:p@/postgres", "نام میزبان")]
    [InlineData("postgresql://u:p@h test:6543/postgres", "نام میزبان")]
    [InlineData("postgresql://postgres:p@db.abcdefgh.supabase.co:5432/postgres", "Direct connection")]
    public void WhatIsWrongWithAnAddressIsSaidWithoutItsPassword(string text, string says)
    {
        Assert.Null(PostgresUrl.Read(text, out var problem));
        Assert.Contains(says, problem);
        Assert.DoesNotContain("h.test", problem);
        Assert.Equal(problem, Problem(With((WebEdition.DatabaseUrl, text)), WebEdition.DatabaseUrl));
    }

    [Fact]
    public void OnlyTheImageMakesItTheWebEdition()
    {
        foreach (var off in new[] { null, "", " ", "0", "off", "false" })
        {
            var o = With((WebEdition.Switch, off));
            Assert.False(o.Web.Enabled);
            Assert.False(o.Db.Pooled);
            Assert.Null(o.Security.MasterKey);
        }
        var web = With();
        Assert.True(web.Web.Enabled);
        Assert.Empty(web.Web.Problems);
        Assert.Equal((3000, 0, true, "off", false, "small"),
            (web.Server.HttpPort, web.Server.HttpsPort, web.Server.ListenAnyIp, web.Ai.Runtime, web.Security.WindowsAuth, web.Resources.Profile));
        Assert.Equal(80, With((WebEdition.Port, null)).Server.HttpPort);
        Assert.Equal(80, With((WebEdition.Port, "70000")).Server.HttpPort);
    }

    [Fact]
    public void SupabasesPoolerIsKnownByItsAddress()
    {
        const string host = "aws-0-eu-central-1.pooler.supabase.com";
        // whichever of its two ports was copied: statements go through the transaction mode, sessions through the other
        foreach (var port in new[] { 6543, 5432 })
        {
            var o = With((WebEdition.DatabaseUrl, $" \"postgresql://postgres.abc:p@{host}:{port}/postgres\" "), (WebEdition.SessionUrl, null));
            Assert.Empty(o.Web.Problems);
            Assert.Equal((true, host, 6543, "require"), (o.Db.Pooled, o.Db.Host, o.Db.Port, o.Db.SslMode));
            Assert.Equal((host, 5432), o.Db.SessionAddress());
        }
        // any other PostgreSQL is reached as it is
        var own = With((WebEdition.DatabaseUrl, "postgresql://u:p@db.test/app?sslmode=verify-full"), (WebEdition.SessionUrl, null));
        Assert.Equal((false, "verify-full", ("db.test", 5432)), (own.Db.Pooled, own.Db.SslMode, own.Db.SessionAddress()));
        // a pooler of another kind, with its second address beside it
        var given = With((WebEdition.DatabaseUrl, "postgresql://u:p@bouncer.test:7000/app"), (WebEdition.SessionUrl, "postgresql://u:p@db.test:5433/app"));
        Assert.Equal((true, "bouncer.test", 7000, ("db.test", 5433)), (given.Db.Pooled, given.Db.Host, given.Db.Port, given.Db.SessionAddress()));
        Assert.NotNull(Problem(With((WebEdition.SessionUrl, "db.test")), WebEdition.SessionUrl));
    }

    [Fact]
    public void EverySecretIsAskedForByItsNameAndItsLength()
    {
        var none = With((WebEdition.DatabaseUrl, null), (WebEdition.SessionUrl, null), (WebEdition.AppSecret, " "), (WebEdition.CronSecret, "''"), (WebEdition.SetupToken, null));
        Assert.Equal([WebEdition.DatabaseUrl, WebEdition.AppSecret, WebEdition.CronSecret], none.Web.Problems.Select(p => p.Variable));
        Assert.Contains("کوتاه", Problem(With((WebEdition.AppSecret, new string('a', 31))), WebEdition.AppSecret));
        Assert.Contains("کوتاه", Problem(With((WebEdition.CronSecret, new string('a', 15))), WebEdition.CronSecret));
        Assert.Empty(With((WebEdition.AppSecret, new string('a', 32)), (WebEdition.CronSecret, new string('a', 16))).Web.Problems);
        // the code of the first run is needed for a minute only: without one (or with one too short) the server runs, and
        // the first-run page stays shut
        foreach (var token in new[] { null, "short" })
        {
            var o = With((WebEdition.SetupToken, token));
            Assert.Empty(o.Web.Problems);
            Assert.Null(o.Security.SetupToken);
        }
        Assert.Equal("a code of mine", With((WebEdition.SetupToken, " a code of mine ")).Security.SetupToken);
    }

    [Fact]
    public void TheSameSecretIsAlwaysTheSameKey()
    {
        var hex = string.Concat(Enumerable.Repeat("00ff10a5", 8));
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(hex)), WebEdition.MasterKeyOf(hex));
        var key = SecretProtector.NewKey();
        Assert.Equal(key, WebEdition.MasterKeyOf(key));
        // any other text is hashed into a key: this value may never change, or the stored secrets could not be read any more
        Assert.Equal("xnYXzN+gb+2MTQ4Dv+hL1AwqPY2TlBqKaDTNPPCRCnE=", WebEdition.MasterKeyOf("یک رمز دلخواه که خودم نوشتم و طولانی است"));
        foreach (var secret in new[] { hex, key, new string('x', 64), new string('a', 44) })
        {
            var o = With((WebEdition.AppSecret, secret));
            var protector = new SecretProtector(o);
            Assert.Equal("رمز", protector.Unprotect(protector.Protect("رمز")));
        }
    }

    [Fact]
    public void ThePageOfAnUnfinishedSetupNamesWhatIsMissingAndNoValue()
    {
        var o = With((WebEdition.DatabaseUrl, "postgresql://u:the-password@db.abcdefgh.supabase.co:5432/postgres"), (WebEdition.SessionUrl, null),
            (WebEdition.AppSecret, "the-short-secret"), (WebEdition.SetupToken, "a-token-of-mine"));
        var page = WebHost.Page(o);
        foreach (var said in new[] { "DATABASE_URL", "Direct connection", "APP_SECRET", "این رمز کوتاه است", "CRON_SECRET", "SETUP_TOKEN", "تنظیم شده است", "Redeploy" })
            Assert.Contains(said, page);
        foreach (var kept in new[] { "the-password", "abcdefgh", "the-short-secret", "a-token-of-mine", WebApp.CronSecret, WebEdition.SessionUrl })
            Assert.DoesNotContain(kept, page);
        Assert.Contains(WebEdition.SessionUrl, WebHost.Page(With((WebEdition.SessionUrl, "db.test"))));
    }

    [Fact]
    public async Task AnUnfinishedSetupAnswersEveryRequestWithWhatIsMissing()
    {
        var o = With((WebEdition.AppSecret, null));
        o.Server.HttpPort = 0; // a free one
        await using var app = WebHost.NotConfigured(o);
        await app.StartAsync();
        using var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{new Uri(app.Urls.First().Replace("[::]", "127.0.0.1")).Port}") };
        using var page = await c.GetAsync("/admin/ai");
        Assert.Equal((503, "text/html", "no-store"), ((int)page.StatusCode, page.Content.Headers.ContentType?.MediaType, page.Headers.CacheControl?.ToString()));
        Assert.Contains("APP_SECRET", await page.Content.ReadAsStringAsync());
        Assert.True(page.Headers.Contains("X-Content-Type-Options"));
        using var api = await c.GetAsync("/api/meta");
        var said = JsonNode.Parse(await api.Content.ReadAsStringAsync())!;
        Assert.Equal((503, "not_configured"), ((int)api.StatusCode, said["code"]!.GetValue<string>()));
        Assert.Equal(["APP_SECRET"], said["extra"]!["variables"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()));
        await app.StopAsync();
    }
}
