using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class OkScriptCatalogTests : IDisposable
{
    private readonly string _tempRoot;

    public OkScriptCatalogTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    private static string RepoRoot
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private IReadOnlyList<ScriptManifest> LoadCatalog()
    {
        var scriptsDir = Path.Combine(RepoRoot, "scripts");
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        foreach (var file in Directory.EnumerateFiles(scriptsDir, "*.json"))
            File.Copy(file, Path.Combine(paths.ScriptsDirectory, Path.GetFileName(file)), overwrite: true);

        var result = new ManifestService(paths).LoadAll();
        Assert.Empty(result.Errors);
        return result.Manifests;
    }

    [Fact]
    public void AllOkScriptSiteProjects_ArePresentValidAndMarkedOkScript()
    {
        var expectedIds = new[]
        {
            "okww",
            "ok-nte",
            "ok-end-field",
            "ok-gf2",
            "ok-ap",
            "ok-bd2",
            "ok-kes",
            "ok-sp",
            "ok-star-resonance",
            "ok-onmyoji",
            "ok-duet-night-abyss"
        };

        var catalog = LoadCatalog();
        var byId = catalog.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var id in expectedIds)
        {
            Assert.True(byId.TryGetValue(id, out var manifest), $"Missing manifest '{id}'.");
            Assert.True(manifest!.IsOkScript, $"'{id}' should have isOkScript=true.");
            Assert.True(manifest.SupportsChildSession, $"'{id}' should support child session.");
            Assert.Equal(ExecutionSessionMode.ChildSession, manifest.DefaultSessionMode);
            Assert.Equal("utf-8", manifest.OutputEncoding);
            Assert.False(string.IsNullOrWhiteSpace(manifest.Icon), $"'{id}' should specify an icon.");

            var iconFile = Path.Combine(RepoRoot, "scripts", manifest.Icon!);
            Assert.True(File.Exists(iconFile), $"Missing icon file for '{id}': {iconFile}");
            Assert.True(new FileInfo(iconFile).Length > 0, $"Empty icon file for '{id}': {iconFile}");
        }
    }

    [Theory]
    [InlineData("ok-nte", new[] { "ok-nte-win-x86_64-v1.5.14-body.zip", "ok-nte-win-x86_64-v1.5.14-full.zip", "ok-nte-win32.zip" }, "ok-nte-win-x86_64-v1.5.14-full.zip")]
    [InlineData("ok-end-field", new[] { "ok-ef-win32-China-setup-v2.0.31.exe", "ok-ef-win32-Global-setup-v2.0.31.exe", "ok-ef-win32-online-setup-v2.0.31.exe" }, "ok-ef-win32-China-setup-v2.0.31.exe")]
    [InlineData("ok-gf2", new[] { "ok-gf2-win32-china-setup-v1.3.3.exe", "ok-gf2-win32-global-setup-v1.3.3.exe", "ok-gf2-win32-v1.3.3.zip" }, "ok-gf2-win32-china-setup-v1.3.3.exe")]
    [InlineData("ok-ap", new[] { "ok-ap-win32-China-setup-v0.11.1-http-update.exe", "ok-ap-win32-China-setup-v0.11.1.exe", "ok-ap-win32-Global-full-v0.11.1.zip", "ok-ap-win32-China-full-v0.11.1.zip", "ok-ap-win32-China-update.json" }, "ok-ap-win32-China-full-v0.11.1.zip")]
    [InlineData("ok-bd2", new[] { "ok-bd2-shell-0.3.8-win-x64.zip", "ok-bd2-win32-China-setup-2.2.6.exe", "ok-bd2-win32.zip" }, "ok-bd2-win32-China-setup-2.2.6.exe")]
    [InlineData("ok-kes", new[] { "ok-kes-win32-China-setup.exe", "ok-kes-win32-online-setup.exe" }, "ok-kes-win32-China-setup.exe")]
    [InlineData("ok-sp", new[] { "ok-sp-win32-Standard-setup-0.2.0-http-update.exe", "ok-sp-win32-Standard-setup-0.2.0.exe", "ok-sp-win32-Standard-full-v0.2.0.zip", "ok-sp-win32-Standard-update.json" }, "ok-sp-win32-Standard-full-v0.2.0.zip")]
    [InlineData("ok-star-resonance", new[] { "ok-star-resonance-win32-China-setup.exe", "ok-star-resonance-win32-Global-setup.exe", "ok-star-resonance-win32.zip" }, "ok-star-resonance-win32-China-setup.exe")]
    [InlineData("ok-onmyoji", new[] { "ok-Onmyoji-win32-China-setup.exe", "ok-Onmyoji-win32-Global-setup.exe", "ok-Onmyoji-win32-online-setup.exe" }, "ok-Onmyoji-win32-China-setup.exe")]
    [InlineData("ok-duet-night-abyss", new[] { "ok-dna-win32-China-setup.exe", "ok-dna-win32-Global-setup.exe", "ok-dna-win32.zip" }, "ok-dna-win32-China-setup.exe")]
    public void GitHubAssetPattern_SelectsExpectedReleaseAsset(string id, string[] assetNames, string expectedAsset)
    {
        var manifest = LoadCatalog().Single(m => m.Id == id);
        var github = manifest.GetDownloadSources().Single(s => s.Type == DownloadSourceType.GitHubRelease);
        var assets = assetNames.Select(name => new GitHubReleaseService.GitHubAssetDto { Name = name }).ToList();

        var selected = GitHubReleaseService.SelectBestAsset(assets, github.AssetPattern);

        Assert.NotNull(selected);
        Assert.Equal(expectedAsset, selected!.Name);
    }

    [Fact]
    public void DualSetupReleases_PreferHttpSetupForNsisAndFullZipForArchiveProjects()
    {
        foreach (var manifest in LoadCatalog().Where(m => m.IsOkScript))
        {
            var github = manifest.GetDownloadSources().Single(s => s.Type == DownloadSourceType.GitHubRelease);
            var name = Path.GetFileNameWithoutExtension(manifest.Executable);
            // Projects with a single pyappify profile (e.g. ok-sp's "Standard") have no China/Global pair.
            var primaryProfile = github.AssetPattern.Contains("-win32-Standard", StringComparison.OrdinalIgnoreCase)
                ? "Standard" : "China";
            var china = $"{name}-win32-{primaryProfile}";
            var global = $"{name}-win32-Global";
            string[] names =
            [
                $"{global}-setup-1.2.3.exe", $"{china}-setup-1.2.3.exe", $"{china}-update.json",
                $"{global}-setup-1.2.3-http-update.exe", $"{global}-full-v1.2.3.zip",
                $"{china}-full-v1.2.3.zip", $"{china}-setup-1.2.3-http-update.exe"
            ];
            var expected = github.InstallerType == InstallerType.Archive
                ? $"{china}-full-v1.2.3.zip" : $"{china}-setup-1.2.3-http-update.exe";
            foreach (var order in new[] { names, names.Reverse().ToArray() })
            {
                var assets = order.Select(n => new GitHubReleaseService.GitHubAssetDto { Name = n }).ToList();
                Assert.Equal(expected, GitHubReleaseService.SelectBestAsset(assets, github.AssetPattern)?.Name);
            }
        }
    }

    [Theory]
    [InlineData("ok-nte", "ok-nte-zip", ".zip", InstallerType.Archive)]
    [InlineData("ok-end-field", "ok-end-field", ".exe", InstallerType.Nsis)]
    [InlineData("ok-gf2", "okgf2", ".exe", InstallerType.Nsis)]
    [InlineData("ok-ap", "OK-AzurPromilia", ".zip", InstallerType.Archive)]
    [InlineData("ok-kes", "ok-kes", ".exe", InstallerType.Nsis)]
    [InlineData("ok-sp", "ok-sp", ".zip", InstallerType.Archive)]
    [InlineData("ok-onmyoji", "ok-Onmyoji", ".exe", InstallerType.Nsis)]
    public void MirrorChyanEnabledOkScriptProjects_OfferMirrorChyanThenGitHub(
        string id,
        string expectedRid,
        string expectedExt,
        InstallerType expectedInstaller)
    {
        var manifest = LoadCatalog().Single(m => m.Id == id);
        var sources = manifest.GetDownloadSources();

        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal(expectedRid, sources[0].ResourceId);
        Assert.Equal(expectedExt, sources[0].PackageExtension);
        Assert.Equal(expectedInstaller, sources[0].InstallerType);
    }

    [Fact]
    public async Task OkAp_FullZipOverLegacyInstall_BecomesPackageInstallAndKeepsUserFiles()
    {
        // v0.10.x setups installed a Git-updated pyappify app. From v0.11.0 OK-AP ships a full ZIP
        // with pyappify-package.json, and MirrorChyan serves that ZIP when no os/arch is given.
        var manifest = LoadCatalog().Single(m => m.Id == "ok-ap");
        var paths = new AppPaths(_tempRoot);
        var installDir = paths.ResolveInstallDirectory(manifest);
        var appDir = Path.Combine(installDir, "data", "apps", "ok-ap");
        Directory.CreateDirectory(Path.Combine(appDir, "working", "configs"));
        Directory.CreateDirectory(Path.Combine(appDir, "repo"));
        File.WriteAllText(Path.Combine(appDir, "app.json"), """{"name":"ok-ap","current_version":"v0.10.10"}""");
        File.WriteAllText(Path.Combine(appDir, "working", "main.py"), "v0.10.10");
        File.WriteAllText(Path.Combine(appDir, "working", "configs", "user.json"), "user data");
        File.WriteAllText(Path.Combine(installDir, "ok-ap.exe"), "old launcher");
        Assert.Equal("v0.10.10", PyAppifyUpdateService.FindApp(installDir)!.ReadInstalledVersion());

        var package = Path.Combine(_tempRoot, "OK-AzurPromilia-v0.11.1" + manifest.Source.PackageExtension);
        using (var archive = System.IO.Compression.ZipFile.Open(package, System.IO.Compression.ZipArchiveMode.Create))
        {
            foreach (var (name, content) in new[]
                     {
                         ("ok-ap/ok-ap.exe", "new launcher"),
                         ("ok-ap/data/apps/ok-ap/app.json", """{"name":"ok-ap"}"""),
                         ("ok-ap/data/apps/ok-ap/pyappify-package.json",
                             """{"format":1,"app":"ok-ap","profile":"China","version":"v0.11.1","index_name":"ok-ap-win32-China-update.json","update":{"sources":[{"type":"mirrorchyan","rid":"OK-AzurPromilia"},{"type":"github","repo":"longer-sausage/ok-ap"}]}}"""),
                         ("ok-ap/data/apps/ok-ap/working/main.py", "v0.11.1")
                     })
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        var logs = new LogHubService(paths);
        using var installer = new InstallerService(paths, logs);
        await installer.InstallLocalPackageAsync(manifest, package, installDir);

        var app = PyAppifyUpdateService.FindApp(installDir);
        Assert.NotNull(app);
        Assert.True(app!.IsPackage);
        Assert.Equal("v0.11.1", app.ReadInstalledVersion());
        Assert.Equal("new launcher", File.ReadAllText(paths.ResolveExecutablePath(manifest)));
        Assert.Equal("v0.11.1", File.ReadAllText(Path.Combine(appDir, "working", "main.py")));
        Assert.Equal("user data", File.ReadAllText(Path.Combine(appDir, "working", "configs", "user.json")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
