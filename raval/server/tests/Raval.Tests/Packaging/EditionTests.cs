using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.App;
using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>packaging/edition.json, packaging/deps.json and the installer script agree with the code.</summary>
public partial class EditionTests
{
    /// <summary>raval/packaging, found upwards from the test assembly.</summary>
    internal static string PackagingDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "packaging", "edition.json");
            if (File.Exists(p)) return Path.GetDirectoryName(p)!;
        }
        throw new InvalidOperationException("packaging/edition.json not found above " + AppContext.BaseDirectory);
    }

    private static JsonObject Json(string file) => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(PackagingDir(), file)))!;

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256();

    [Fact]
    public void Built_in_names_equal_edition_json()
    {
        var fromFile = InstallNames.FromJson(Json("edition.json"));
        var builtIn = new InstallNames();
        foreach (var p in typeof(InstallNames).GetProperties().Where(p => p.GetIndexParameters().Length == 0 && p.Name != nameof(InstallNames.Current)))
        {
            var a = p.GetValue(builtIn);
            var b = p.GetValue(fromFile);
            if (a is IEnumerable<string> la && b is IEnumerable<string> lb) Assert.True(la.SequenceEqual(lb), $"{p.Name}: [{string.Join(",", la)}] vs [{string.Join(",", lb)}]");
            else Assert.True(Equals(a, b), $"{p.Name}: '{a}' (InstallNames.cs) vs '{b}' (edition.json)");
        }
        Assert.Equal(AppInfo.ServiceName, fromFile.AppService);
        Assert.Equal(AppInfo.DbServiceName, fromFile.DbService);
        Assert.Equal(AppInfo.NameEn, fromFile.Product);
        Assert.Equal(AppInfo.Name, fromFile.ProductFa);
    }

    [Fact]
    public void Edition_ids_are_stable_and_netsh_safe()
    {
        var e = Json("edition.json");
        Assert.Matches("^\\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\\}$", e["appId"]!.GetValue<string>());
        Assert.Equal("{16394A07-5290-48D3-B712-77258F311E6B}", e["appId"]!.GetValue<string>()); // never change: upgrades find the installed product by it
        Assert.DoesNotMatch("[,()\"]", e["firewallRule"]!.GetValue<string>());
        Assert.Matches("^[A-Za-z][A-Za-z0-9]*$", e["services"]!["app"]!["name"]!.GetValue<string>());
        Assert.Matches("^[A-Za-z][A-Za-z0-9]*$", e["services"]!["db"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Every_pin_has_a_hash_and_an_https_url()
    {
        var d = Json("deps.json");
        void Pin(JsonNode? n, string what)
        {
            Assert.NotNull(n);
            Assert.StartsWith("https://", n!["url"]!.GetValue<string>());
            Assert.Matches(Sha256(), n["sha256"]!.GetValue<string>());
        }
        Pin(d["postgresql"], "postgresql");
        Pin(d["postgresql"]!["copyright"], "postgresql copyright");
        Assert.StartsWith("17.", d["postgresql"]!["version"]!.GetValue<string>());
        Pin(d["llamacpp"]!["variants"]!["cpu"], "llama.cpp cpu");
        Pin(d["llamacpp"]!["variants"]!["vulkan"], "llama.cpp vulkan");
        Pin(d["llamacpp"]!["license"], "llama.cpp licence");
        Pin(d["innosetup"], "Inno Setup");
        Pin(d["innosetup"]!["farsi"], "Inno Setup Farsi");
        Assert.StartsWith("6.", d["innosetup"]!["version"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{40}$", d["pgvector"]!["commit"]!.GetValue<string>());
        Assert.Matches("^v\\d+\\.\\d+\\.\\d+$", d["pgvector"]!["tag"]!.GetValue<string>());
        Assert.Matches("^[0-9a-f]{40}$", d["llamacpp"]!["commit"]!.GetValue<string>());
        foreach (var url in new[] { d["llamacpp"]!["variants"]!["cpu"]!["url"], d["llamacpp"]!["variants"]!["vulkan"]!["url"] })
            Assert.Contains("/" + d["llamacpp"]!["build"]!.GetValue<string>() + "/", url!.GetValue<string>());
    }

    [Fact]
    public void Model_pack_entries_fit_the_manifest()
    {
        var models = Json("deps.json")["models"]!;
        var items = models["items"]!.AsArray();
        Assert.NotEmpty(items);
        foreach (var m in items)
        {
            Assert.Equal(ModelsManifest.NormalizeRole(m!["role"]!.GetValue<string>()), m["role"]!.GetValue<string>());
            Assert.Matches(Sha256(), m["sha256"]!.GetValue<string>());
            Assert.StartsWith("https://huggingface.co/", m["url"]!.GetValue<string>());
            Assert.Contains("/resolve/", m["url"]!.GetValue<string>()); // pinned to a repository revision
            Assert.EndsWith(m["file"]!.GetValue<string>(), m["url"]!.GetValue<string>());
            Assert.Contains(m["license"]!.GetValue<string>(), new[] { "Apache-2.0", "MIT" });
            Assert.True(m["sizeBytes"]!.GetValue<long>() > 100_000_000);
            Assert.True(m["contextLength"]!.GetValue<long>() >= 8192);
        }
        var names = items.Select(m => m!["name"]!.GetValue<string>()).ToHashSet();
        foreach (var (pack, list) in models["packs"]!.AsObject())
            foreach (var n in list!.AsArray()) Assert.True(names.Contains(n!.GetValue<string>()), $"pack {pack}: {n}");
        Assert.Contains(items, m => m!["role"]!.GetValue<string>() == "embed");
        Assert.Contains(items, m => m!["tier"]!.GetValue<string>() == "lite");
    }

    [Fact]
    public void Installer_script_uses_the_edition_and_runs_setup()
    {
        var iss = File.ReadAllText(Path.Combine(PackagingDir(), "windows", "raval.iss"));
        Assert.Contains("AppId={#AppId}", iss);
        Assert.Contains("#define AppId \"{{\" + AppGuid + \"}\"", iss);
        // the script's own default (an ISCC run by hand) is edition.json's appId
        var appId = Json("edition.json")["appId"]!.GetValue<string>();
        Assert.Contains($"#define AppGuid \"{appId.Trim('{', '}')}\"", iss);
        Assert.Contains("PrivilegesRequired=admin", iss);
        Assert.Contains("ArchitecturesInstallIn64BitMode=x64compatible", iss);
        Assert.Contains("Compression=lzma2", iss);
        Assert.Contains("'setup --silent", iss);
        Assert.Contains("'uninstall", iss);
        Assert.Contains("'service stop'", iss);
        Assert.Contains("--models-from", iss);
        Assert.Contains("RAVAL_SETUP_CERT_PASSWORD", iss);
        Assert.Contains(SetupOptions.CertPasswordVariable, iss);
        Assert.Contains("[CustomMessages]", iss);
        // every custom message exists in both languages
        var messages = iss.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("en.") || l.StartsWith("fa.")).Select(l => l[..l.IndexOf('=')]).ToList();
        var en = messages.Where(m => m.StartsWith("en.")).Select(m => m[3..]).ToHashSet();
        var fa = messages.Where(m => m.StartsWith("fa.")).Select(m => m[3..]).ToHashSet();
        Assert.NotEmpty(en);
        Assert.True(en.SetEquals(fa), "only in one language: " + string.Join(", ", en.Except(fa).Concat(fa.Except(en))));
        foreach (var used in System.Text.RegularExpressions.Regex.Matches(iss, @"CustomMessage\('(\w+)'\)|\{cm:(\w+)\}").Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value))
            Assert.True(en.Contains(used), $"custom message {used} is used but not defined");
        // the script is read by the compiler as UTF-8 (Persian texts)
        var bytes = File.ReadAllBytes(Path.Combine(PackagingDir(), "windows", "raval.iss"));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
    }

    private static string Iss() => File.ReadAllText(Path.Combine(PackagingDir(), "windows", "raval.iss"));

    /// <summary>A procedure or function of the installer's [Code], from its header to the next one.</summary>
    private static string CodeBlock(string iss, string header)
    {
        var start = iss.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, header + " not found in raval.iss");
        var next = Regex.Match(iss[(start + header.Length)..], "^(procedure|function) ", RegexOptions.Multiline);
        return next.Success ? iss.Substring(start, header.Length + next.Index) : iss[start..];
    }

    [Fact]
    public void Installer_compares_the_choices_with_what_its_pages_first_showed()
    {
        var iss = Iss();
        // Setup rewrites its own previous data (RegisterPreviousData) during the installation, before ssPostInstall:
        // read there, it holds this run's choice, so a profile chosen on the page never reached raval setup
        var post = CodeBlock(iss, "procedure RunRavalSetup;");
        Assert.DoesNotContain("GetPreviousData(", post);
        Assert.Contains("AiPage.SelectedValueIndex <> ShownAi", post);
        var init = CodeBlock(iss, "procedure InitializeWizard;");
        Assert.Contains("ShownAi := AiPage.SelectedValueIndex", init);
        // an upgrade passes host and ports only when given or changed: raval.json keeps what a later raval setup changed
        Assert.Contains("Chosen('HOST'", post);
        foreach (var port in new[] { "HTTPSPORT", "HTTPPORT", "PGPORT" }) Assert.Contains($"'{port}'", post);
        // and shows the installation's values, which every raval setup records (ConfigMerge.InstallerValues)
        foreach (var value in ConfigMerge.InstallerValues(new RavalOptions()).Keys)
            Assert.Contains($"InstalledValue('{value}'", init);
    }

    [Fact]
    public void The_certificate_password_never_comes_from_Setups_command_line()
    {
        var iss = Iss();
        // Setup logs its whole command line ("Setup command line: ...", SetupLogging=yes): /CERTPASSWORD= is refused
        // before anything is installed, and the password reaches raval.exe only through the environment
        Assert.Contains("SetupLogging=yes", iss);
        var init = CodeBlock(iss, "function InitializeSetup: Boolean;");
        Assert.Contains("ParamValue('CERTPASSWORD', '') <> ''", init);
        Assert.Contains("Result := False", init);
        Assert.Single(Regex.Matches(iss, @"ParamValue\('CERTPASSWORD'"));
        Assert.DoesNotContain("/CERTPASSWORD=...", iss);
        Assert.Contains("SetEnvironmentVariable('RAVAL_SETUP_CERT_PASSWORD', CertPage.Values[1])", CodeBlock(iss, "procedure RunRavalSetup;"));
    }

    [Fact]
    public void Installer_and_uninstaller_find_the_data_folder_of_the_installation()
    {
        var iss = Iss();
        // after an uninstallation that kept the data, Setup's previous data went with its uninstall key: raval setup's
        // record names the folder, else a reinstallation silently started a new, empty one in C:\ProgramData\Raval
        Assert.Contains("ParamValue('DATADIR', InstalledValue('DataDir',", CodeBlock(iss, "procedure InitializeWizard;"));
        // raval setup records it before anything can fail; a setup that failed even earlier had the wizard's folder
        Assert.Contains("InstalledValue('DataDir', PreviousSetupValue('DataDir'))", CodeBlock(iss, "procedure CurUninstallStepChanged("));
        Assert.Contains("'Inno Setup CodeFile: '", CodeBlock(iss, "function PreviousSetupValue("));
    }
}
