using Raval.App.Install;

namespace Raval.Tests.Packaging;

public class SetupUrlTests
{
    [Theory]
    [InlineData("Raval.Bank.Local", 443, 80, "https://raval.bank.local/")]
    [InlineData("raval.bank.local", 8443, 8080, "https://raval.bank.local:8443/")]
    [InlineData("raval.bank.local", 0, 8080, "http://raval.bank.local:8080/")]
    [InlineData("raval.bank.local", 0, 80, "http://raval.bank.local/")]
    [InlineData("10.0.0.5", 443, 0, "https://10.0.0.5/")]
    [InlineData("fe80::1", 9443, 0, "https://[fe80::1]:9443/")]
    public void Base_address(string host, int https, int http, string expected) => Assert.Equal(expected, SetupUrl.Base(host, https, http));

    [Fact]
    public void First_run_link_carries_the_escaped_token()
    {
        Assert.Equal("https://raval.bank.local:8443/?token=abc_DEF-123", SetupUrl.FirstRun("raval.bank.local", 8443, 8080, "abc_DEF-123"));
        Assert.Equal("https://h/?token=a%2Bb%2Fc%3D", SetupUrl.FirstRun("h", 443, 80, "a+b/c="));
    }

    [Fact]
    public void Both_ports_off_is_an_error() => Assert.Throws<SetupException>(() => SetupUrl.Base("h", 0, 0));

    [Fact]
    public void Health_probe_prefers_http_on_loopback()
    {
        Assert.Equal("http://127.0.0.1:8080", SetupUrl.Local(8443, 8080));
        Assert.Equal("https://127.0.0.1:9443", SetupUrl.Local(9443, 0));
    }
}

/// <summary>The address the server writes into what it makes (a print's verification QR): the «عمومی» settings' address,
/// else the name setup gave it — whatever Host a request names.</summary>
public class SiteUrlTests
{
    [Theory]
    [InlineData("https://raval.bank.ir/", "raval.bank.local", 443, 80, "https://raval.bank.ir")]
    [InlineData(" https://raval.bank.ir/raval/ ", "raval.bank.local", 443, 80, "https://raval.bank.ir/raval")]
    [InlineData(null, "Raval.Bank.Local", 443, 80, "https://raval.bank.local")]
    [InlineData("", "raval.bank.local", 8443, 8080, "https://raval.bank.local:8443")]
    [InlineData(" ", "raval.bank.local", 0, 5080, "http://raval.bank.local:5080")]
    [InlineData(null, "fe80::1", 9443, 0, "https://[fe80::1]:9443")]
    [InlineData(null, "localhost", 0, 0, "http://localhost")]
    [InlineData(null, "", 0, 0, "http://localhost")]
    public void The_public_address_else_the_servers_own_name(string? publicUrl, string host, int https, int http, string expected) =>
        Assert.Equal(expected, new Raval.Core.Settings.GeneralSettings { PublicUrl = publicUrl }
            .SiteUrl(new Raval.App.ServerOptions { HostName = host, HttpsPort = https, HttpPort = http }));
}

public class ServiceSidTests
{
    // the SIDs Windows documents for these services' virtual accounts ("sc showsid")
    [Theory]
    [InlineData("TrustedInstaller", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")]
    [InlineData("MSSQLSERVER", "S-1-5-80-3880718306-3832830129-1677859214-2598158968-1052248003")]
    [InlineData("mssqlserver", "S-1-5-80-3880718306-3832830129-1677859214-2598158968-1052248003")]
    public void Virtual_account_sid(string service, string sid) => Assert.Equal(sid, ServiceSid.Of(service));

    [Fact]
    public void Raval_services_have_distinct_sids()
    {
        Assert.StartsWith("S-1-5-80-", ServiceSid.Of("Raval"));
        Assert.NotEqual(ServiceSid.Of("Raval"), ServiceSid.Of("RavalDB"));
    }
}

public class InstallPathsTests
{
    private static readonly string Root = Path.GetPathRoot(Path.GetTempPath())!;
    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    [Fact]
    public void Data_folder_rules()
    {
        var system = new[] { P("Windows"), P("ProgramData"), P("Program Files"), P("Users", "admin") };
        Assert.Contains("drive root", InstallPaths.DataDirProblem(Root, system, true, false, false));
        Assert.Contains("system folder", InstallPaths.DataDirProblem(P("ProgramData"), system, true, false, false));
        Assert.Contains("system folder", InstallPaths.DataDirProblem(P("Users"), system, true, false, false)); // contains a profile
        Assert.Contains("Windows folder", InstallPaths.DataDirProblem(P("Windows", "Temp", "raval"), system, true, true, false));
        Assert.Contains("other files", InstallPaths.DataDirProblem(P("Shared"), system, true, false, false));
        Assert.Null(InstallPaths.DataDirProblem(P("ProgramData", "Raval"), system, true, false, true));
        Assert.Null(InstallPaths.DataDirProblem(P("RavalData"), system, false, true, false));
        Assert.Null(InstallPaths.DataDirProblem(P("RavalData"), system, true, true, false));
    }

    [Fact]
    public void Program_folder_rules()
    {
        // setup gives the program folder its own permissions: never to a drive root or a folder others share
        var system = new[] { P("Windows"), P("ProgramData"), P("Program Files"), P("Users", "admin") };
        Assert.Contains("drive root", InstallPaths.ProgramDirProblem(Root, system));
        Assert.Contains("system folder", InstallPaths.ProgramDirProblem(P("ProgramData"), system));
        Assert.Contains("system folder", InstallPaths.ProgramDirProblem(P("Program Files"), system));
        Assert.Contains("system folder", InstallPaths.ProgramDirProblem(P("Users"), system));
        Assert.Contains("Windows folder", InstallPaths.ProgramDirProblem(P("Windows", "Raval"), system));
        Assert.Null(InstallPaths.ProgramDirProblem(P("Program Files", "Raval"), system));
        Assert.Null(InstallPaths.ProgramDirProblem(P("Raval"), system));
        Assert.Null(InstallPaths.ProgramDirProblem(P("ProgramData", "Raval"), system));
    }

    [Fact]
    public void Paths_are_normalised()
    {
        var full = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "raval-data"));
        Assert.Equal(full, InstallPaths.Normalize("\"" + full + Path.DirectorySeparatorChar + "\""));
        Assert.Equal(full, InstallPaths.Normalize(full + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar));
        Assert.Equal(Root, InstallPaths.Normalize(Root));
        Assert.Throws<UsageException>(() => InstallPaths.Normalize("  "));
    }

    [Fact]
    public void Our_folder_is_recognised_by_its_marker_or_configuration()
    {
        var names = new InstallNames();
        var dir = Path.Combine(Path.GetTempPath(), "raval-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.True(InstallPaths.IsEmptyDir(dir));
            Assert.False(InstallPaths.IsOurs(dir, names));
            File.WriteAllText(Path.Combine(dir, names.DataMarker), "x");
            Assert.True(InstallPaths.IsOurs(dir, names));
            Assert.False(InstallPaths.IsEmptyDir(dir));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class SetupOptionsTests
{
    [Fact]
    public void Windows_options()
    {
        var o = SetupOptions.Parse(["--data-dir", @"D:\RavalData", "--host=Raval.Bank.Local", "--https-port", "auto", "--http-port", "0", "--pg-port", "5544",
            "--profile", "server", "--ai", "off", "--models-from", @"E:\models", "--silent", "--no-backup"]);
        Assert.Equal(@"D:\RavalData", o.DataDir);
        Assert.Equal("raval.bank.local", o.Host);
        Assert.Equal(PortMode.Auto, o.HttpsPort.Mode);
        Assert.Equal(PortMode.Disabled, o.HttpPort.Mode);
        Assert.Equal(PortRequest.Of(5544), o.PgPort);
        Assert.Equal("server", o.Profile); // the installer's "server" choice: a tier from memory and processors, never the laptop tier
        Assert.Equal("off", o.Ai);
        Assert.True(o.Silent && o.NoBackup && !o.NoService && !o.Dev);
        Assert.True(o.HttpsGiven);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--profile", "huge")]
    [InlineData("--ai", "maybe")]
    [InlineData("--host", "bad host")]
    [InlineData("--db-user", "raval")]
    [InlineData("--https-port")]
    [InlineData("positional")]
    public void Wrong_usage_is_refused(params string[] args) => Assert.Throws<UsageException>(() => SetupOptions.Parse(args));

    [Fact]
    public void Dev_options()
    {
        var o = SetupOptions.Parse(["--dev", "--db-user", "raval", "--db-password", "raval", "--db-name", "raval_dev", "--db-port", "5433"]);
        Assert.True(o.Dev);
        Assert.Equal(("raval", "raval", "raval_dev"), (o.DbUser, o.DbPassword, o.DbName));
        Assert.Equal(5433, o.PgPort.Port);
        Assert.False(o.HttpsGiven);
    }

    [Fact]
    public void The_description_holds_no_password()
    {
        var o = SetupOptions.Parse(["--dev", "--db-user", "u", "--db-password", "secret-db-password", "--cert", "c.pfx", "--cert-password", "secret-pfx-password"]);
        Assert.DoesNotContain("secret", o.ToString());
    }
}

public class UninstallLogTests
{
    [Fact]
    public void The_log_is_where_the_installer_says()
    {
        var data = Path.Combine(Path.GetTempPath(), "raval-unlog-" + Guid.NewGuid().ToString("N"));
        var temp = Path.Combine(Path.GetTempPath(), "raval-temp");
        try
        {
            // the installer names the file in its failure message, so it passes it
            var given = Path.Combine(temp, "given.log");
            Assert.Equal(given, UninstallCommand.LogFile(["--data-dir", data, "--log", given, "--purge"], data, purge: true, temp));
            // --purge deletes the data folder: the log goes to the temporary folder
            Directory.CreateDirectory(Path.Combine(data, "logs"));
            Assert.Equal(Path.Combine(temp, "raval-uninstall.log"), UninstallCommand.LogFile(["--purge"], data, purge: true, temp));
            Assert.Equal(Path.Combine(data, "logs", "uninstall.log"), UninstallCommand.LogFile([], data, purge: false, temp));
            Directory.Delete(Path.Combine(data, "logs"));
            Assert.Equal(Path.Combine(temp, "raval-uninstall.log"), UninstallCommand.LogFile([], data, purge: false, temp));
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }

    [Fact]
    public void The_uninstallers_failure_message_names_the_log_raval_uninstall_writes()
    {
        var iss = File.ReadAllText(Path.Combine(EditionTests.PackagingDir(), "windows", "raval.iss"));
        Assert.Contains("--log \"' + LogFile + '\"", iss);
        Assert.Contains("[IntToStr(ResultCode), LogFile]", iss);
        Assert.DoesNotContain("Data + '\\logs\\uninstall.log']", iss);
    }
}

public class InstallLogTests
{
    [Fact]
    public void Secrets_and_tokens_never_reach_the_log()
    {
        using var log = new InstallLog();
        log.Secret("a-generated-password-of-32-chars!");
        log.Secret("short");
        Assert.Equal("password ******** set", log.Mask("password a-generated-password-of-32-chars! set"));
        Assert.Equal("https://h:8443/?token=******** opened", log.Mask("https://h:8443/?token=abc_DEF-123 opened"));
        Assert.Equal("raval short", log.Mask("raval short")); // short values are not secrets worth blanking words for
    }

    [Fact]
    public void The_log_file_gets_the_lines_written_before_it_was_opened()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var log = new InstallLog())
            {
                log.Secret("a-generated-password-of-32-chars!");
                log.Info("early line a-generated-password-of-32-chars!");
                log.Open(Path.Combine(dir, "logs", "setup.log"), "header");
                log.Step("a step");
                log.Warn("a warning");
                Assert.Equal(1, log.Warnings);
            }
            var text = File.ReadAllText(Path.Combine(dir, "logs", "setup.log"));
            Assert.Contains("===== header =====", text);
            Assert.Contains("early line ********", text);
            Assert.Contains("[STEP] ==> a step", text);
            Assert.DoesNotContain("a-generated-password", text);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}

public class InitdbLocaleTests
{
    [Fact]
    public void PersianFriendlyLocalesComeFirst()
    {
        var w = PgServer.LocaleAttempts(windows: true);
        Assert.Equal(3, w.Count);
        Assert.Contains("--icu-locale=fa-IR", w[0].Args);
        Assert.Contains("--lc-ctype=en-US", w[0].Args);
        Assert.DoesNotContain(w[1].Args, a => a.StartsWith("--icu"));
        Assert.Equal(["--locale=C"], w[2].Args);
        Assert.Contains("--lc-ctype=C.UTF-8", PgServer.LocaleAttempts(windows: false)[0].Args);
    }
}
