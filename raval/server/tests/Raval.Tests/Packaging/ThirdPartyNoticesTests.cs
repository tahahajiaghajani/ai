using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Raval.Tests.Packaging;

/// <summary>
/// packaging/scripts/third-party-notices.mjs (the installer build runs it with the win-x64 publish's assets file) on
/// this build's assets file: every NuGet package compiled into raval.exe gets its licence text and the copyright line
/// its licence asks to keep. A new package without them fails here, before the Windows build, until
/// packaging/licenses/notices.json (or a bundled licence text) covers it.
/// </summary>
public class ThirdPartyNoticesTests
{
    private static string Packaging => EditionTests.PackagingDir();
    private static string Script => Path.Combine(Packaging, "scripts", "third-party-notices.mjs");

    [Fact]
    public void Every_package_compiled_into_raval_exe_has_its_licence_and_copyright_in_the_notices()
    {
        if (Node() is not { } node) return;
        var assets = Path.GetFullPath(Path.Combine(Packaging, "..", "server", "src", "Raval.Server", "obj", "project.assets.json"));
        Assert.True(File.Exists(assets), $"{assets} not found (the server project is restored with the tests)");
        var outDir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (code, output) = Run(node, [Script, "server", "--assets", assets, "--out", outDir]);
            Assert.True(code == 0, output);
            var text = File.ReadAllText(Path.Combine(outDir, "server-packages.txt"));
            var shipped = ShippedPackages(assets);
            Assert.True(shipped.Count >= 20, $"only {shipped.Count} packages in {assets}");
            foreach (var (id, version) in shipped) Assert.Contains($"{id} {version}\r\nLicence: ", text);
            // the licences a binary redistribution must carry, with their copyright lines
            Assert.Contains("Copyright (c) 2013, Sebastien Ros", text); // Jint, BSD-2-Clause
            Assert.Contains("Copyright (c) Adam Simon", text); // Acornima, BSD-3-Clause
            Assert.Contains("The Npgsql Development Team", text); // PostgreSQL licence
            Assert.Contains("Redistribution and use in source and binary forms", text);
            Assert.Contains("Permission is hereby granted, free of charge", text);
            Assert.Contains("TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION", text); // Apache-2.0, once
            Assert.Contains("Contributions made to the original PDFBox and FontBox projects", text); // inside PdfPig
            Assert.Contains("Copyright (c) 2013-2018 Raffael Herrmann", text); // QRCoder, MIT
            Assert.Contains("HarfBuzzSharp.NativeAssets.Win32 8.3.1.5\r\nLicence: MIT", text); // libHarfBuzzSharp.dll beside raval.exe
            // the font of the PDF files raval.exe makes, compiled into it: its licence and copyright line
            Assert.Contains("Files of others built into raval.exe:\r\n  Resources/Fonts/Vazirmatn-Regular.ttf: Vazirmatn Regular", text);
            Assert.Contains("Resources/Fonts/Vazirmatn-Bold.ttf - Vazirmatn Bold", text);
            Assert.Contains("Licence: OFL-1.1\r\nSource: fonts/ttf of the npm package vazirmatn 33.0.3", text);
            Assert.Contains("Copyright 2015 The Vazirmatn Project Authors", text);
            Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", text);
            Assert.DoesNotContain("\r\nLicence: ?", text);
        }
        finally { try { Directory.Delete(outDir, true); } catch { } }
    }

    [Fact]
    public void A_font_built_into_raval_exe_without_its_source_and_licence_fails_the_notices()
    {
        if (Node() is not { } node) return;
        var dir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a server project with one package and the two fonts of its PDF files (listed in notices.json)
            var tiny = Path.Combine(dir, "packages", "tiny", "1.0.0");
            Directory.CreateDirectory(Path.Combine(tiny, "lib", "net10.0"));
            File.WriteAllText(Path.Combine(tiny, "tiny.nuspec"),
                "<?xml version=\"1.0\"?><package><metadata><id>Tiny</id><version>1.0.0</version><authors>someone</authors>" +
                "<copyright>Copyright (c) 2026 Someone</copyright><license type=\"expression\">MIT</license></metadata></package>");
            var project = Path.Combine(dir, "Server");
            var fonts = Path.Combine(project, "Resources", "Fonts");
            Directory.CreateDirectory(fonts);
            foreach (var font in new[] { "Vazirmatn-Regular.ttf", "Vazirmatn-Bold.ttf" }) File.WriteAllBytes(Path.Combine(fonts, font), [0, 1, 0, 0]);
            var assets = new JsonObject
            {
                ["targets"] = new JsonObject { ["net10.0"] = new JsonObject { ["Tiny/1.0.0"] = new JsonObject { ["type"] = "package", ["runtime"] = new JsonObject { ["lib/net10.0/Tiny.dll"] = new JsonObject() } } } },
                ["packageFolders"] = new JsonObject { [Path.Combine(dir, "packages") + Path.DirectorySeparatorChar] = new JsonObject() },
                ["project"] = new JsonObject { ["restore"] = new JsonObject { ["projectPath"] = Path.Combine(project, "Server.csproj") } },
            };
            var file = Path.Combine(dir, "project.assets.json");
            File.WriteAllText(file, assets.ToJsonString());
            var (code, output) = Run(node, [Script, "server", "--assets", file, "--check"]);
            Assert.True(code == 0, output);
            // another font, of no known source
            File.WriteAllBytes(Path.Combine(fonts, "Other.ttf"), [0, 1, 0, 0]);
            (code, output) = Run(node, [Script, "server", "--assets", file, "--check"]);
            Assert.Equal(1, code);
            Assert.Contains("Resources/Fonts/Other.ttf: a font without its source and licence in notices.json 'embedded'", output);
            // nor may a listed one go missing
            File.Delete(Path.Combine(fonts, "Other.ttf"));
            File.Delete(Path.Combine(fonts, "Vazirmatn-Bold.ttf"));
            (code, output) = Run(node, [Script, "server", "--assets", file, "--check"]);
            Assert.Equal(1, code);
            Assert.Contains("Resources/Fonts/Vazirmatn-Bold.ttf: listed in notices.json 'embedded' but not in", output);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_package_whose_licence_needs_a_copyright_line_it_does_not_state_fails_the_notices()
    {
        if (Node() is not { } node) return;
        var dir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a package folder with an MIT package that names no copyright holder
            var package = Path.Combine(dir, "packages", "nameless", "1.0.0");
            Directory.CreateDirectory(Path.Combine(package, "lib", "net10.0"));
            File.WriteAllText(Path.Combine(package, "nameless.nuspec"),
                "<?xml version=\"1.0\"?><package><metadata><id>Nameless</id><version>1.0.0</version><authors>someone</authors>" +
                "<license type=\"expression\">MIT</license></metadata></package>");
            var assets = new JsonObject
            {
                ["targets"] = new JsonObject { ["net10.0"] = new JsonObject { ["Nameless/1.0.0"] = new JsonObject { ["type"] = "package", ["runtime"] = new JsonObject { ["lib/net10.0/Nameless.dll"] = new JsonObject() } } } },
                ["packageFolders"] = new JsonObject { [Path.Combine(dir, "packages") + Path.DirectorySeparatorChar] = new JsonObject() },
            };
            var file = Path.Combine(dir, "project.assets.json");
            File.WriteAllText(file, assets.ToJsonString());
            var (code, output) = Run(node, [Script, "server", "--assets", file, "--check"]);
            Assert.Equal(1, code);
            Assert.Contains("Nameless 1.0.0: its MIT licence asks to keep the copyright notice", output);
            // a copyright line in the package's metadata is enough
            File.WriteAllText(Path.Combine(package, "nameless.nuspec"), File.ReadAllText(Path.Combine(package, "nameless.nuspec"))
                .Replace("</authors>", "</authors><copyright>Copyright (c) 2026 Someone</copyright>"));
            (code, output) = Run(node, [Script, "server", "--assets", file, "--check"]);
            Assert.True(code == 0, output);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Only_the_runtime_packs_of_the_frameworks_the_server_references_go_into_the_notices()
    {
        // On a Windows build machine the SDK also downloads the WindowsDesktop runtime pack (a framework a project
        // reference could bring in), whose NuGet folder carries no licence files. raval.exe does not reference
        // WindowsDesktop, so its pack is neither published nor named in the notices.
        if (Node() is not { } node) return;
        var dir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            var packages = Path.Combine(dir, "packages");
            foreach (var pack in new[] { "microsoft.netcore.app.runtime.win-x64", "microsoft.aspnetcore.app.runtime.win-x64" })
            {
                var folder = Path.Combine(packages, pack, "10.0.15");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "LICENSE.TXT"), $"The MIT License (MIT) of {pack}\nCopyright (c) .NET Foundation and Contributors");
                File.WriteAllText(Path.Combine(folder, "THIRD-PARTY-NOTICES.TXT"), $"third-party notices of {pack}");
            }
            Directory.CreateDirectory(Path.Combine(packages, "microsoft.windowsdesktop.app.runtime.win-x64", "10.0.15", "runtimes"));
            var tiny = Path.Combine(packages, "tiny", "1.0.0");
            Directory.CreateDirectory(Path.Combine(tiny, "lib", "net10.0"));
            File.WriteAllText(Path.Combine(tiny, "tiny.nuspec"),
                "<?xml version=\"1.0\"?><package><metadata><id>Tiny</id><version>1.0.0</version><authors>someone</authors>" +
                "<copyright>Copyright (c) 2026 Someone</copyright><license type=\"expression\">MIT</license></metadata></package>");
            JsonObject Published() => new() { ["Tiny/1.0.0"] = new JsonObject { ["type"] = "package", ["runtime"] = new JsonObject { ["lib/net10.0/Tiny.dll"] = new JsonObject() } } };
            JsonObject Download(string name) => new() { ["name"] = name, ["version"] = "[10.0.15, 10.0.15]" };
            var assets = new JsonObject
            {
                ["targets"] = new JsonObject { ["net10.0"] = Published(), ["net10.0/win-x64"] = Published() },
                ["packageFolders"] = new JsonObject { [packages + Path.DirectorySeparatorChar] = new JsonObject() },
                ["project"] = new JsonObject
                {
                    ["frameworks"] = new JsonObject
                    {
                        ["net10.0"] = new JsonObject
                        {
                            ["frameworkReferences"] = new JsonObject { ["Microsoft.AspNetCore.App"] = new JsonObject(), ["Microsoft.NETCore.App"] = new JsonObject() },
                            ["downloadDependencies"] = new JsonArray(Download("Microsoft.AspNetCore.App.Runtime.win-x64"),
                                Download("Microsoft.NETCore.App.Runtime.win-x64"), Download("Microsoft.WindowsDesktop.App.Runtime.win-x64")),
                        },
                    },
                },
            };
            var file = Path.Combine(dir, "project.assets.json");
            File.WriteAllText(file, assets.ToJsonString());
            var outDir = Path.Combine(dir, "out");
            var (code, output) = Run(node, [Script, "server", "--runtime", "--assets", file, "--out", outDir]);
            Assert.True(code == 0, output);
            Assert.Contains("2 runtime packs", output);
            var text = File.ReadAllText(Path.Combine(outDir, "server-packages.txt"));
            Assert.Contains("Microsoft.NETCore.App.Runtime.win-x64", text);
            Assert.Contains("Microsoft.AspNetCore.App.Runtime.win-x64", text);
            Assert.DoesNotContain("WindowsDesktop", text);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Every_web_package_has_its_licence_in_the_notices()
    {
        // the web app's packages are installed by npm ci (the web build's step): checked where they are
        var web = Path.GetFullPath(Path.Combine(Packaging, "..", "web"));
        if (Node() is not { } node || !Directory.Exists(Path.Combine(web, "node_modules"))) return;
        var outDir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (code, output) = Run(node, [Script, "web", "--lock", Path.Combine(web, "package-lock.json"), "--out", outDir]);
            Assert.True(code == 0, output);
            var text = File.ReadAllText(Path.Combine(outDir, "web-packages.txt"));
            var packages = JsonNode.Parse(File.ReadAllText(Path.Combine(web, "package-lock.json")))!["packages"]!.AsObject()
                .Where(p => p.Key.Length > 0 && p.Value!["dev"] is null && p.Value["devOptional"] is null).ToList();
            Assert.NotEmpty(packages);
            foreach (var (key, value) in packages)
                Assert.Contains($"{key[(key.LastIndexOf("node_modules/", StringComparison.Ordinal) + 13)..]} {value!["version"]}\r\nLicence: ", text);
            // the map of Iran the reports draw (public/maps): Natural Earth's, public domain, with its terms
            Assert.Contains("Data files built into wwwroot:\r\n  maps/iran-provinces.json: Natural Earth", text);
            Assert.Contains("Licence: Public domain\r\nSource: https://github.com/nvkelso/natural-earth-vector", text);
            Assert.Contains("Everything here is public domain.", text);
        }
        finally { try { Directory.Delete(outDir, true); } catch { } }
    }

    [Fact]
    public void A_map_the_web_app_bundles_without_its_source_and_licence_fails_the_notices()
    {
        if (Node() is not { } node) return;
        var dir = Path.Combine(Path.GetTempPath(), "raval-notices-" + Guid.NewGuid().ToString("N"));
        try
        {
            // a web folder with one package and the map of Iran (listed in notices.json)
            var tiny = Path.Combine(dir, "node_modules", "tiny");
            Directory.CreateDirectory(tiny);
            File.WriteAllText(Path.Combine(tiny, "package.json"), """{"name":"tiny","version":"1.0.0","license":"MIT"}""");
            File.WriteAllText(Path.Combine(tiny, "LICENSE"), "MIT License\n\nCopyright (c) 2026 Someone\n\nPermission is hereby granted, free of charge");
            var lockFile = Path.Combine(dir, "package-lock.json");
            File.WriteAllText(lockFile, """{"lockfileVersion":3,"packages":{"":{"name":"web"},"node_modules/tiny":{"version":"1.0.0","license":"MIT"}}}""");
            var maps = Path.Combine(dir, "public", "maps");
            Directory.CreateDirectory(maps);
            File.WriteAllText(Path.Combine(maps, "iran-provinces.json"), "{}");
            var (code, output) = Run(node, [Script, "web", "--lock", lockFile, "--check"]);
            Assert.True(code == 0, output);
            // another map, of no known source
            File.WriteAllText(Path.Combine(maps, "world.json"), "{}");
            (code, output) = Run(node, [Script, "web", "--lock", lockFile, "--check"]);
            Assert.Equal(1, code);
            Assert.Contains("public/maps/world.json: a map without its source and licence in notices.json 'data'", output);
            // nor may a listed one go missing
            File.Delete(Path.Combine(maps, "world.json"));
            File.Delete(Path.Combine(maps, "iran-provinces.json"));
            (code, output) = Run(node, [Script, "web", "--lock", lockFile, "--check"]);
            Assert.Equal(1, code);
            Assert.Contains("public/maps/iran-provinces.json: listed in notices.json but not in", output);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>The packages of the assets file's runtime target whose files are published (not build-only ones).</summary>
    private static List<(string Id, string Version)> ShippedPackages(string assets)
    {
        var targets = JsonNode.Parse(File.ReadAllText(assets))!["targets"]!.AsObject();
        var target = targets.FirstOrDefault(t => t.Key.EndsWith("/win-x64", StringComparison.Ordinal)).Value ?? targets.First().Value!;
        var list = new List<(string, string)>();
        foreach (var (key, entry) in target.AsObject())
        {
            if (entry!["type"]?.GetValue<string>() != "package") continue;
            var files = new[] { "runtime", "native", "runtimeTargets", "resource" }.SelectMany(k => entry[k]?.AsObject().Select(f => f.Key) ?? []);
            if (!files.Any(f => !f.EndsWith("/_._", StringComparison.Ordinal))) continue;
            var parts = key.Split('/');
            list.Add((parts[0], parts[1]));
        }
        return list;
    }

    /// <summary>Node.js (a build prerequisite of the web app and of the notices); the check needs it on CI.</summary>
    private static string? Node()
    {
        var name = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim('"'), name);
            if (File.Exists(candidate)) return candidate;
        }
        Assert.False(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "node is not on PATH: the third-party notices cannot be checked");
        return null;
    }

    private static (int Code, string Output) Run(string file, string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(120_000)) { p.Kill(true); throw new TimeoutException("third-party-notices.mjs did not finish within 2 minutes"); }
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}
