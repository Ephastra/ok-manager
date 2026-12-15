using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class ProjectSourceTests : IDisposable
{
    private readonly string _tempRoot;

    public ProjectSourceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    private ScriptManifest LoadOkww()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var paths = new AppPaths(_tempRoot);
        paths.EnsureDirectoriesExist();
        File.Copy(Path.Combine(repoRoot, "scripts", "okww.json"), Path.Combine(paths.ScriptsDirectory, "okww.json"), overwrite: true);

        var result = new ManifestService(paths).LoadAll();
        Assert.Empty(result.Errors);
        return Assert.Single(result.Manifests);
    }

    [Fact]
    public void Okww_OffersMirrorChyanThenGitHub()
    {
        var manifest = LoadOkww();

        var sources = manifest.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal(DownloadSourceType.MirrorChyan, manifest.Source.Type);
        Assert.Equal(InstallerType.Archive, manifest.Source.InstallerType);
        Assert.Equal(".zip", manifest.Source.PackageExtension);
        Assert.True(string.IsNullOrEmpty(manifest.Source.Os));
        Assert.True(string.IsNullOrEmpty(manifest.Source.Arch));
    }

    [Fact]
    public void Okww_GitHubPattern_PicksChinaPackage()
    {
        var github = LoadOkww().GetDownloadSources().Single(s => s.Type == DownloadSourceType.GitHubRelease);
        // A release holds setups for git installs and a full zip per profile for portable installs.
        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "ok-ww-win32-China-setup-3.8.22.exe" },
            new() { Name = "ok-ww-win32-China-update.json" },
            new() { Name = "ok-ww-win32-China-full-v3.8.22.zip" },
            new() { Name = "ok-ww-win32-Global-full-v3.8.22.zip" }
        };

        Assert.Equal("ok-ww-win32-China-full-v3.8.22.zip", GitHubReleaseService.SelectBestAsset(assets, github.AssetPattern)!.Name);
    }

    [Fact]
    public void EffectiveManifest_UsesChosenSource_WithoutChangingCatalog()
    {
        var catalog = LoadOkww();

        var github = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.GitHubRelease, null);
        var fallback = ManifestService.CreateEffectiveManifest(catalog, sourceType: null, localDirectory: null);

        Assert.Equal(DownloadSourceType.GitHubRelease, github.Source.Type);
        Assert.Equal("ok-oldking/ok-wuthering-waves", github.Source.Repo);
        Assert.Equal(DownloadSourceType.MirrorChyan, fallback.Source.Type);
        Assert.Equal(DownloadSourceType.MirrorChyan, catalog.Source.Type);
    }

    [Fact]
    public void EffectiveManifest_Local_PointsInstallDirectoryAtFolder()
    {
        var catalog = LoadOkww();
        var localDir = Path.Combine(_tempRoot, "my-okww");

        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, localDir);
        var paths = new AppPaths(_tempRoot);

        Assert.Equal(DownloadSourceType.Local, local.Source.Type);
        Assert.Equal(Path.Combine(localDir, "ok-ww.cmd"), paths.ResolveExecutablePath(local));
    }

    [Fact]
    public void FindLocalInstallDirectory_AcceptsFolderOrItsParent()
    {
        var catalog = LoadOkww();
        var parent = Path.Combine(_tempRoot, "games");
        var install = Path.Combine(parent, "ok-ww");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "ok-ww.cmd"), "@echo off");
        var empty = Path.Combine(_tempRoot, "empty");
        Directory.CreateDirectory(empty);

        Assert.Equal(install, ManifestService.FindLocalInstallDirectory(catalog, install));
        Assert.Equal(install, ManifestService.FindLocalInstallDirectory(catalog, parent));
        Assert.Null(ManifestService.FindLocalInstallDirectory(catalog, empty));
    }

    [Fact]
    public void Okww_SupportsSetupExeLauncher_ForLocalInstallAndIncrementalUpdate()
    {
        var catalog = LoadOkww();
        Assert.Contains("ok-ww.exe", catalog.AlternateExecutables, StringComparer.OrdinalIgnoreCase);

        var setupDir = Path.Combine(_tempRoot, "ok-ww-setup");
        var appDir = Path.Combine(setupDir, "data", "apps", "ok-ww");
        Directory.CreateDirectory(Path.Combine(appDir, "working"));
        File.WriteAllText(Path.Combine(setupDir, "ok-ww.exe"), string.Empty);
        File.WriteAllText(Path.Combine(appDir, "app.json"), """
            {
              "current_version": "v3.9.0",
              "current_profile": "China",
              "profiles": [
                { "name": "China", "git_url": "https://example.invalid/ok-ww.git", "requirements": "requirements.txt", "pip_args": "" }
              ]
            }
            """);

        Assert.Equal(setupDir, ManifestService.FindLocalInstallDirectory(catalog, setupDir));

        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, setupDir);
        var paths = new AppPaths(_tempRoot);
        Assert.Equal(Path.Combine(setupDir, "ok-ww.exe"), paths.ResolveExecutablePath(local));

        var logs = new LogHubService(paths);
        using var github = new GitHubReleaseService();
        using var mirror = new MirrorChyanService(() => null);
        var resolver = new ReleaseResolverService(github, mirror, new GitCheckoutService(logs), new PyAppifyUpdateService(logs), paths);

        Assert.NotNull(resolver.FindIncrementalApp(local));
        Assert.Equal("v3.9.0", resolver.TryReadLocalInstalledVersion(local));
    }

    [Fact]
    public void ResolveLaunch_OkScriptPyAppify_RunsBundledPythonDirectly()
    {
        var catalog = LoadOkww();
        var setupDir = Path.Combine(_tempRoot, "ok-ww-pyappify");
        var appDir = Path.Combine(setupDir, "data", "apps", "ok-ww");
        var workingDir = Path.Combine(appDir, "working");
        var pythonDir = Path.Combine(appDir, "python");
        Directory.CreateDirectory(workingDir);
        Directory.CreateDirectory(pythonDir);
        var exeLauncher = Path.Combine(setupDir, "ok-ww.exe");
        var pythonExe = Path.Combine(pythonDir, "python.exe");
        File.WriteAllText(exeLauncher, string.Empty);
        File.WriteAllText(pythonExe, string.Empty);
        File.WriteAllText(Path.Combine(workingDir, "entry.py"), "print('ok')\n");
        File.WriteAllText(Path.Combine(appDir, "app.json"), """
            {
              "current_version": "v3.9.1",
              "current_profile": "Global",
              "profiles": [
                { "name": "China", "git_url": "https://example.invalid/ok-ww.git", "main_script": "entry.py" },
                { "name": "Global", "git_url": "https://github.com/ok-oldking/ok-wuthering-waves.git" }
              ]
            }
            """);

        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, setupDir);
        var paths = new AppPaths(_tempRoot);

        var guiLaunch = paths.ResolveLaunch(local);
        Assert.Equal(pythonExe, guiLaunch.ExecutablePath);
        Assert.Equal("-X utf8 -u \"entry.py\"", guiLaunch.Arguments);
        Assert.Equal(workingDir, guiLaunch.WorkingDirectory);
        Assert.NotNull(guiLaunch.EnvironmentVariables);
        Assert.Equal("1", guiLaunch.EnvironmentVariables!["PYTHONNOUSERSITE"]);
        Assert.Equal("1", guiLaunch.EnvironmentVariables["OK_DISABLE_PYAPPIFY"]);
        Assert.Equal("0", guiLaunch.EnvironmentVariables["PYAPPIFY_VERSION"]);
        Assert.False(guiLaunch.EnvironmentVariables.ContainsKey("PYAPPIFY_EXECUTABLE"));
        Assert.False(guiLaunch.EnvironmentVariables.ContainsKey("PYAPPIFY_APP_VERSION"));
        Assert.False(guiLaunch.EnvironmentVariables.ContainsKey("PYAPPIFY_APP_STARTING_VERSION"));
        Assert.False(guiLaunch.EnvironmentVariables.ContainsKey("PYAPPIFY_APP_PROFILE"));

        var taskLaunch = paths.ResolveLaunch(local, "-t 1 -e --headless");
        Assert.Equal(pythonExe, taskLaunch.ExecutablePath);
        Assert.Equal("-X utf8 -u \"entry.py\" -t 1 -e --headless", taskLaunch.Arguments);
        Assert.Equal(workingDir, taskLaunch.WorkingDirectory);
    }

    [Fact]
    public void ResolveLaunch_OkScriptWithoutBundledPython_FallsBackToExeOrCmd()
    {
        var catalog = LoadOkww();
        var setupDir = Path.Combine(_tempRoot, "ok-ww-exe-only");
        Directory.CreateDirectory(setupDir);
        var exeLauncher = Path.Combine(setupDir, "ok-ww.exe");
        File.WriteAllText(exeLauncher, string.Empty);

        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, setupDir);
        var paths = new AppPaths(_tempRoot);

        var launch = paths.ResolveLaunch(local, "-t 2 -e --headless");
        Assert.Equal(exeLauncher, launch.ExecutablePath);
        Assert.Equal("-t 2 -e --headless", launch.Arguments);
        Assert.Equal(setupDir, launch.WorkingDirectory);
        Assert.Null(launch.EnvironmentVariables);
    }

    [Fact]
    public void Manifest_CannotListLocalAsDownloadSource()
    {
        var manifest = new ScriptManifest
        {
            Id = "x",
            Name = "x",
            Executable = "x.exe",
            Sources = { new DownloadSource { Type = DownloadSourceType.Local } }
        };
        manifest.Source = manifest.Sources[0];

        Assert.NotNull(ManifestService.Validate(manifest));
    }

    [Fact]
    public void ReleaseResolver_LocalPyAppify_FindsIncrementalAppAndReadsVersion()
    {
        var catalog = LoadOkww();
        var localDir = Path.Combine(_tempRoot, "local-okww");
        var appDir = Path.Combine(localDir, "data", "apps", "ok-ww");
        Directory.CreateDirectory(Path.Combine(appDir, "working"));
        File.WriteAllText(Path.Combine(localDir, "ok-ww.cmd"), "@echo off");
        File.WriteAllText(Path.Combine(appDir, "app.json"), """
            {
              "current_version": "v3.8.18",
              "current_profile": "China",
              "profiles": [
                { "name": "China", "git_url": "https://example.invalid/ok-ww.git", "requirements": "requirements.txt", "pip_args": "" }
              ]
            }
            """);

        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, localDir);
        var paths = new AppPaths(_tempRoot);
        var logs = new LogHubService(paths);
        using var github = new GitHubReleaseService();
        using var mirror = new MirrorChyanService(() => null);
        var resolver = new ReleaseResolverService(github, mirror, new GitCheckoutService(logs), new PyAppifyUpdateService(logs), paths);

        var app = resolver.FindIncrementalApp(local);
        Assert.NotNull(app);
        Assert.Equal("v3.8.18", resolver.TryReadLocalInstalledVersion(local));
    }

    [Fact]
    public async Task PortablePackage_UsesInstalledProfileIndexAndVersionWithoutGitOrRunningPython()
    {
        var root = Path.Combine(_tempRoot, "portable");
        var dir = Path.Combine(root, "data", "apps", "ok-ww");
        var working = Path.Combine(dir, "working");
        Directory.CreateDirectory(Path.Combine(working, "pyappify"));
        Directory.CreateDirectory(Path.Combine(dir, "python"));
        File.WriteAllText(Path.Combine(root, "ok-ww.exe"), "");
        File.WriteAllText(Path.Combine(root, "ok-ww.cmd"), "");
        File.WriteAllText(Path.Combine(dir, "python", "python.exe"), "");
        File.WriteAllText(Path.Combine(working, "pyappify", "package_update.py"), "");
        File.WriteAllText(Path.Combine(working, "main.py"), "");
        File.WriteAllText(Path.Combine(dir, "app.json"), """
            {"current_version":"v1.1.18","profiles":[{"main_script":"main.py","git_url":"https://example.invalid/stale.git"}]}
            """);
        File.WriteAllText(Path.Combine(dir, "pyappify-package.json"), """
            {"version":"v1.1.19","profile":"Global","index_name":"ok-ww-win32-Global-update.json",
             "update":{"sources":[{"type":"github","repo":"example/portable"}]},"files":{}}
            """);
        var manifest = ManifestService.CreateEffectiveManifest(LoadOkww(), DownloadSourceType.Local, root);
        var paths = new AppPaths(_tempRoot);
        using var logs = new LogHubService(paths);
        using var http = new HttpClient(new PackageReleaseHandler());
        using var github = new GitHubReleaseService(http);
        using var mirror = new MirrorChyanService(() => null);
        var resolver = new ReleaseResolverService(github, mirror, new GitCheckoutService(logs), new PyAppifyUpdateService(logs, http), paths);

        var app = Assert.IsType<PyAppifyApp>(resolver.FindUpdatableApp(manifest));
        Assert.True(app.IsPortable);
        Assert.Null(app.ManagedLauncher);
        Assert.Null(resolver.FindGitUpdatableApp(manifest));
        Assert.Equal("v1.1.19", resolver.TryReadLocalInstalledVersion(manifest));
        var launch = paths.ResolveLaunch(manifest, "--headless");
        Assert.Equal(app.PythonExe, launch.ExecutablePath);
        Assert.Equal("Global", launch.EnvironmentVariables!["PYAPPIFY_APP_PROFILE"]);
        Assert.Equal("v1.1.19", launch.EnvironmentVariables["PYAPPIFY_APP_VERSION"]);
        Assert.Equal("1", launch.EnvironmentVariables["OK_DISABLE_PYAPPIFY"]);
        var release = await resolver.CheckLatestReleaseAsync(manifest);
        Assert.Equal("pyappify-package", release.AssetName);
        Assert.Equal("v1.1.20", release.TagName);
        Assert.Empty(release.AssetDownloadUrl);
        Assert.False(Directory.Exists(app.RepoDir));

        File.WriteAllText(app.PackagePath, """
            {"version":"v1.1.19","profile":"Global","index_name":"ok-ww-win32-Global-update.json",
             "update":{"sources":[{"type":"http","url":"https://example.invalid/releases/"}]}}
            """);
        var httpRelease = await resolver.CheckLatestReleaseAsync(manifest);
        Assert.Equal("v1.1.21", httpRelease.TagName);
        Assert.Equal("pyappify-package", httpRelease.AssetName);
        Assert.Empty(httpRelease.AssetDownloadUrl);
        Assert.NotNull(resolver.FindUpdatableApp(manifest));

        File.Delete(Path.Combine(working, "pyappify", "package_update.py"));
        Assert.Null(resolver.FindUpdatableApp(manifest));
        Assert.Null(resolver.FindGitUpdatableApp(manifest));
    }

    [Theory]
    [InlineData(DownloadSourceType.Local, null, null)]
    [InlineData(DownloadSourceType.MirrorChyan, null, null)]
    [InlineData(DownloadSourceType.MirrorChyan, "win", "x86_64")]
    public async Task HttpSetup_UsesPackageZipRouteAndChecksWithoutSpendingCdk(
        DownloadSourceType type, string? os, string? arch)
    {
        var root = Path.Combine(_tempRoot, "ok-ww-http-update");
        var dir = Path.Combine(root, "data", "apps", "ok-ww");
        var client = Directory.CreateDirectory(Path.Combine(dir, "working", "pyappify"));
        Directory.CreateDirectory(Path.Combine(dir, "python"));
        File.WriteAllText(Path.Combine(root, "ok-ww.exe"), "");
        File.WriteAllText(Path.Combine(dir, "python", "python.exe"), "");
        File.WriteAllText(Path.Combine(client.FullName, "package_update.py"), "");
        File.WriteAllText(Path.Combine(dir, "app.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "pyappify-http-setup.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "pyappify-package.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            version = "v1.1.19", profile = "China", index_name = "ok-ww-win32-China-update.json",
            update = new { sources = new object[] { new { type = "mirrorchyan", rid = "okww", os, arch },
                new { type = "github", repo = "example/portable" } } }
        }));
        var manifest = ManifestService.CreateEffectiveManifest(LoadOkww(), type, root);
        manifest.InstallDirectory = root;
        manifest.Source = new DownloadSource
        {
            Type = type, ResourceId = "setup-only", Os = "win", Arch = "x64",
            InstallerType = InstallerType.Nsis, PackageExtension = ".exe"
        };
        var paths = new AppPaths(_tempRoot);
        using var logs = new LogHubService(paths);
        var handler = new MirrorVersionHandler();
        using var http = new HttpClient(handler);
        using var mirror = new MirrorChyanService(() => "private-key", http);
        using var github = new GitHubReleaseService(http);
        var resolver = new ReleaseResolverService(github, mirror, new GitCheckoutService(logs), new PyAppifyUpdateService(logs), paths);
        var app = Assert.IsType<PyAppifyApp>(resolver.FindUpdatableApp(manifest));
        Assert.Null(app.ManagedLauncher);
        Assert.Null(resolver.FindGitUpdatableApp(manifest));
        var release = await resolver.CheckLatestReleaseAsync(manifest);
        Assert.Equal("pyappify-package", release.AssetName);
        Assert.Equal("v1.1.21", release.TagName);
        Assert.Empty(release.AssetDownloadUrl);
        Assert.Equal(".zip", release.ResolvedSource?.PackageExtension);
        Assert.Equal(InstallerType.Archive, release.ResolvedSource?.InstallerType);
        Assert.Equal("/api/resources/okww/latest", handler.Request!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(handler.Request.Query);
        Assert.Equal("", query["cdk"]);
        Assert.Equal("v1.1.19", query["current_version"]);
        Assert.Equal(os, query["os"]);
        Assert.Equal(arch, query["arch"]);
    }

    private sealed class MirrorVersionHandler : HttpMessageHandler
    {
        public Uri? Request { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"code":0,"data":{"version_name":"v1.1.21"}}""")
            });
        }
    }

    private sealed class PackageReleaseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "example.invalid")
            {
                Assert.Equal("/releases/ok-ww-win32-Global-update.json", request.RequestUri.AbsolutePath);
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent("""{"version":"v1.1.21","profile":"Global","app":"ok-ww"}""")
                });
            }
            Assert.Equal("/repos/example/portable/releases/latest", request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""
                    {"tag_name":"v1.1.20","assets":[{"name":"ok-ww-win32-Global-update.json",
                      "browser_download_url":"https://example.invalid/index.json"}]}
                    """)
            });
        }
    }

    [Fact]
    public void ReleaseResolver_CreateInstallManifest_ForLocal_UsesDownloadSourceAndPreservesLocalDirectory()
    {
        var catalog = LoadOkww();
        var localDir = Path.Combine(_tempRoot, "my-local-okww");
        var local = ManifestService.CreateEffectiveManifest(catalog, DownloadSourceType.Local, localDir);
        var paths = new AppPaths(_tempRoot);
        var logs = new LogHubService(paths);
        using var github = new GitHubReleaseService();
        using var mirror = new MirrorChyanService(() => null);
        var resolver = new ReleaseResolverService(github, mirror, new GitCheckoutService(logs), new PyAppifyUpdateService(logs), paths);

        var release = new ReleaseInfo { TagName = "v3.9.0", Version = "3.9.0", AssetName = "ok-ww.7z", AssetDownloadUrl = "https://example.invalid/ok-ww.7z" };
        var installManifest = resolver.CreateInstallManifest(local, release);

        Assert.Equal(DownloadSourceType.GitHubRelease, installManifest.Source.Type);
        Assert.Equal(Path.GetFullPath(localDir), installManifest.InstallDirectory);
        Assert.Equal(DownloadSourceType.Local, local.Source.Type);
    }

    [Theory]
    [InlineData(null, "v1.5.18", true)]
    [InlineData("v1.5.18", "v1.5.18", false)]
    [InlineData("v1.5.18", "v1.5.19", true)]    // the app updated itself
    [InlineData("v1.5.19", "v1.5.18", false)]   // stale app.json after a package install (#45)
    [InlineData("main@abc123", "main@def456", true)]
    [InlineData("v1.5.19", "", false)]
    public void ShouldAdoptLocalVersion_OnlyMovesForward(string? recorded, string local, bool expected)
        => Assert.Equal(expected, ReleaseResolverService.ShouldAdoptLocalVersion(recorded, local));

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
