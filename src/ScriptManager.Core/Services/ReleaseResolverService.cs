using System.Text.Json.Nodes;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>Routes "latest release" lookups to the right backend for each manifest's source type.</summary>
public sealed class ReleaseResolverService
{
    private readonly GitHubReleaseService _gitHub;
    private readonly MirrorChyanService _mirrorChyan;
    private readonly GitCheckoutService _gitCheckout;
    private readonly PyAppifyUpdateService _pyAppify;
    private readonly AppPaths _paths;

    public ReleaseResolverService(
        GitHubReleaseService gitHub,
        MirrorChyanService mirrorChyan,
        GitCheckoutService gitCheckout,
        PyAppifyUpdateService pyAppify,
        AppPaths paths)
    {
        _gitHub = gitHub;
        _mirrorChyan = mirrorChyan;
        _gitCheckout = gitCheckout;
        _pyAppify = pyAppify;
        _paths = paths;
    }

    /// <summary>
    /// PyAppify installs added locally or through GitHub. Explicit MirrorChyan installs
    /// keep using the manager's configured download source and CDK.
    /// </summary>
    public PyAppifyApp? FindIncrementalApp(ScriptManifest manifest)
    {
        if (manifest.Source.Type is not (DownloadSourceType.GitHubRelease or DownloadSourceType.Local)) return null;
        var installDir = _paths.ResolveInstallDirectory(manifest);
        return File.Exists(_paths.ResolveExecutablePath(manifest)) ? PyAppifyUpdateService.FindApp(installDir) : null;
    }

    /// <summary>
    /// Package archives can include Git profiles from the build. Checking out one of
    /// those profiles would leave the package manifest and bundled dependencies stale.
    /// </summary>
    public PyAppifyApp? FindGitUpdatableApp(ScriptManifest manifest)
        => GitCli.IsAvailable() && FindIncrementalApp(manifest) is { IsPackage: false } app ? app : null;

    public PyAppifyApp? FindUpdatableApp(ScriptManifest manifest)
    {
        var app = FindIncrementalApp(manifest);
        if (app is null) return null;
        if (app.IsPackage) return PackageSource(app) is null ? null : app;
        return GitCli.IsAvailable() || app.ManagedLauncher is not null ? app : null;
    }

    // Background checks only read metadata. The bundled Python runs on explicit update.
    private static DownloadSource? PackageSource(PyAppifyApp app)
    {
        if (!app.HasPackageUpdater) return null;
        var package = app.ReadPackage();
        var sources = package.Update?["sources"] as JsonArray;
        var github = sources?.OfType<JsonObject>()
            .FirstOrDefault(s => string.Equals((string?)s["type"] ?? "github", "github", StringComparison.OrdinalIgnoreCase));
        if (sources is { Count: > 0 } && github is null) return null;
        var repo = (string?)github?["repo"] ?? package.Repository;
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(package.IndexName)) return null;
        return new DownloadSource
        {
            Type = DownloadSourceType.GitHubRelease,
            Repo = repo,
            AssetPattern = package.IndexName,
            AssetReleaseLookback = 10
        };
    }

    /// <summary>
    /// Reads the installed version from the install's own files: MAA's assembly version, a pyappify
    /// app.json, a MaaFramework interface.json (MaaEnd, MXU projects) or March7th's version.txt.
    /// Without it an install that was not installed by OK-Manager (auto-detected, or updated by itself)
    /// has no known version, and every release counts as an update.
    /// </summary>
    public string? TryReadLocalInstalledVersion(ScriptManifest manifest)
    {
        var installDir = _paths.ResolveInstallDirectory(manifest);
        if (manifest.AppAdapter == ScriptAppAdapter.Maa)
            return TryReadMaaVersion(installDir);

        // Any pyappify app (ok-script projects) updates itself, whichever source installed it.
        var app = File.Exists(_paths.ResolveExecutablePath(manifest)) ? PyAppifyUpdateService.FindApp(installDir) : null;
        if (app is not null)
        {
            try
            {
                var version = app.ReadInstalledVersion();
                return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
            }
            catch
            {
                return null;
            }
        }

        return TryReadInstallFileVersion(installDir, manifest.VersionFile);
    }

    /// <summary>
    /// The version a packaged install writes into its own files: the manifest's <paramref name="versionFile"/>,
    /// <c>interface.json</c> of a MaaFramework project (its release CI stamps the release tag there) or
    /// <c>assets/config/version.txt</c> (March7thAssistant, AALC). Placeholder versions of untagged builds
    /// are ignored.
    /// </summary>
    public static string? TryReadInstallFileVersion(string installDir, string? versionFile = null)
    {
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir)) return null;

        if (!string.IsNullOrWhiteSpace(versionFile))
            return Normalize(TryReadVersionFile(Path.Combine(installDir, versionFile)));

        if (Normalize(RunAdapters.MaaFrameworkInterfaceReader.TryRead(installDir)?.Version) is { } interfaceVersion)
            return interfaceVersion;

        return Normalize(TryReadVersionFile(Path.Combine(installDir, "assets", "config", "version.txt")));

        static string? Normalize(string? version)
        {
            version = version?.Trim().Trim('"', '\'').Trim();
            if (string.IsNullOrEmpty(version)) return null;
            // A version that does not parse, or the 0.0.x / 0.1.0 placeholders of local builds, says nothing.
            if (AppUpdateService.CompareVersions(version, null) <= 0) return null;
            var bare = version.TrimStart('v', 'V');
            return bare is "0.0.0" or "0.0.1" or "0.1.0" ? null : version;
        }
    }

    private static string? TryReadVersionFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".exe":
                case ".dll":
                {
                    var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
                    var plus = version?.IndexOf('+') ?? -1;
                    return plus >= 0 ? version![..plus] : version;
                }
                case ".py":
                {
                    var match = System.Text.RegularExpressions.Regex.Match(
                        File.ReadAllText(path), @"__version__\s*=\s*['""]([^'""]+)['""]");
                    return match.Success ? match.Groups[1].Value : null;
                }
                case ".json":
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path), new System.Text.Json.JsonDocumentOptions
                    {
                        CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                           && doc.RootElement.TryGetProperty("version", out var v)
                           && v.ValueKind == System.Text.Json.JsonValueKind.String
                        ? v.GetString()
                        : null;
                }
                default:
                    return File.ReadLines(path).FirstOrDefault();
            }
        }
        catch
        {
            return null; // Unreadable file: no version.
        }
    }

    /// <summary>
    /// Whether the version an install reports on disk (<see cref="TryReadLocalInstalledVersion"/>) should replace
    /// the recorded <paramref name="recordedVersion"/>. Apps that update themselves only move forward, so an older
    /// on-disk version is stale, not a downgrade: OK-NTE packages from v1.5.19 on keep the previous version in
    /// app.json, and adopting it offered the same 380 MB update again after every install (#45). Versions that do
    /// not parse (commit hashes) are adopted whenever they differ, as before.
    /// </summary>
    public static bool ShouldAdoptLocalVersion(string? recordedVersion, string localVersion)
    {
        if (string.IsNullOrWhiteSpace(localVersion)) return false;
        if (string.IsNullOrWhiteSpace(recordedVersion)) return true;
        if (string.Equals(localVersion, recordedVersion, StringComparison.Ordinal)) return false;

        var compare = AppUpdateService.CompareVersions(localVersion, recordedVersion);
        var bothParse = AppUpdateService.CompareVersions(localVersion, null) > 0
                        && AppUpdateService.CompareVersions(recordedVersion, null) > 0;
        return !bothParse || compare > 0;
    }

    /// <summary>
    /// The version of an MAA install as its own files report it. MAA updates itself, so the version
    /// recorded when OK-Manager installed it goes stale. MAA.dll (the WPF GUI assembly) carries the
    /// full release tag as its product version; MAA.exe is a native stub with only the numeric part.
    /// </summary>
    public static string? TryReadMaaVersion(string installDir)
    {
        foreach (var file in new[] { "MAA.dll", "MAA.exe" })
        {
            var path = Path.Combine(installDir, file);
            if (!File.Exists(path)) continue;
            try
            {
                var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductVersion;
                if (string.IsNullOrWhiteSpace(version)) continue;
                var plus = version.IndexOf('+');
                if (plus >= 0) version = version[..plus];
                version = version.Trim();
                // 0.0.1 is the placeholder of a local, untagged build.
                if (version.Length == 0 || version.TrimStart('v', 'V') == "0.0.1") continue;
                return version;
            }
            catch
            {
                // Unreadable version resource: try the next file.
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the manifest to pass to <see cref="InstallerService.InstallAsync"/> for a release.
    /// For <see cref="DownloadSourceType.Local"/> installs, substitutes the resolved download source
    /// while preserving the local <see cref="ScriptManifest.InstallDirectory"/>.
    /// </summary>
    public ScriptManifest CreateInstallManifest(ScriptManifest manifest, ReleaseInfo release)
    {
        if (manifest.Source.Type != DownloadSourceType.Local)
            return manifest;

        var source = release.ResolvedSource
                     ?? SelectLocalDownloadSources(manifest).FirstOrDefault()
                     ?? throw new InvalidOperationException("该项目没有配置可用的在线更新源。");

        return CloneWithSource(manifest, source);
    }

    public Task<ReleaseInfo> CheckLatestReleaseAsync(
        ScriptManifest manifest,
        CancellationToken cancellationToken = default)
        => manifest.Source.Type switch
        {
            DownloadSourceType.MirrorChyan => _mirrorChyan.CheckLatestReleaseAsync(manifest, currentVersion: null, cancellationToken),
            DownloadSourceType.GitCheckout => _gitCheckout.CheckLatestAsync(manifest, cancellationToken),
            DownloadSourceType.GitHubRelease or DownloadSourceType.Local when FindIncrementalApp(manifest) is { IsPackage: true } package
                && PackageSource(package) is { } source => CheckPackageReleaseAsync(package, source, cancellationToken),
            DownloadSourceType.GitHubRelease or DownloadSourceType.Local when FindGitUpdatableApp(manifest) is { } app
                => _pyAppify.CheckLatestAsync(manifest, app, cancellationToken),
            DownloadSourceType.Local => CheckLocalLatestReleaseAsync(manifest, cancellationToken),
            _ => _gitHub.CheckLatestReleaseAsync(manifest, cancellationToken)
        };

    private async Task<ReleaseInfo> CheckPackageReleaseAsync(PyAppifyApp app, DownloadSource source, CancellationToken ct)
    {
        var release = await _gitHub.CheckLatestReleaseAsync(new ScriptManifest { Source = source }, ct).ConfigureAwait(false);
        // The matching asset is an update index. It must never be installed as an archive.
        return new ReleaseInfo
        {
            TagName = release.TagName, Version = release.Version, Name = release.Name,
            HtmlUrl = release.HtmlUrl, PublishedAt = release.PublishedAt, AssetName = app.UpdateAssetName
        };
    }

    /// <summary>
    /// For a project installed from MirrorChyan, asks MirrorChyan for an incremental package from
    /// <paramref name="installedVersion"/> to the latest version. Returns null when MirrorChyan only
    /// has the full package (not every update has an incremental one), the project does not come
    /// from MirrorChyan, or the request fails; the caller then downloads the full package.
    /// </summary>
    public async Task<ReleaseInfo?> TryCheckIncrementalReleaseAsync(
        ScriptManifest manifest,
        string? installedVersion,
        CancellationToken cancellationToken = default,
        ReleaseInfo? knownRelease = null)
    {
        if (string.IsNullOrWhiteSpace(installedVersion))
            return null;

        var effectiveManifest = manifest.Source.Type == DownloadSourceType.Local && knownRelease is not null
            ? CreateInstallManifest(manifest, knownRelease)
            : manifest;

        if (effectiveManifest.Source.Type != DownloadSourceType.MirrorChyan)
            return null;

        try
        {
            var release = await _mirrorChyan.CheckLatestReleaseAsync(effectiveManifest, installedVersion, cancellationToken).ConfigureAwait(false);
            if (!release.IsIncremental)
                return null;

            if (manifest.Source.Type == DownloadSourceType.Local)
                release.ResolvedSource = effectiveManifest.Source;
            return release;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<ReleaseInfo> CheckLocalLatestReleaseAsync(
        ScriptManifest manifest,
        CancellationToken cancellationToken)
    {
        var candidates = SelectLocalDownloadSources(manifest);
        if (candidates.Count == 0)
            throw new InvalidOperationException("该项目没有配置可用的在线更新源。");

        Exception? lastError = null;
        foreach (var source in candidates)
        {
            var effective = CloneWithSource(manifest, source);
            try
            {
                var release = source.Type == DownloadSourceType.MirrorChyan
                    ? await _mirrorChyan.CheckLatestReleaseAsync(effective, currentVersion: null, cancellationToken).ConfigureAwait(false)
                    : await _gitHub.CheckLatestReleaseAsync(effective, cancellationToken).ConfigureAwait(false);
                release.ResolvedSource = source;
                return release;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidOperationException("该项目没有配置可用的在线更新源。");
    }

    private IReadOnlyList<DownloadSource> SelectLocalDownloadSources(ScriptManifest manifest)
    {
        var downloadable = manifest.GetDownloadSources()
            .Where(s => s.Type is not (DownloadSourceType.Local or DownloadSourceType.GitCheckout))
            .ToList();

        if (_mirrorChyan.HasCdk)
            return downloadable;

        var nonMirror = downloadable.Where(s => s.Type != DownloadSourceType.MirrorChyan).ToList();
        return nonMirror.Count > 0 ? nonMirror : downloadable;
    }

    private static ScriptManifest CloneWithSource(ScriptManifest manifest, DownloadSource source)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<ScriptManifest>(
            System.Text.Json.JsonSerializer.Serialize(manifest, ManifestService.JsonOptions),
            ManifestService.JsonOptions)!;
        copy.ManifestPath = manifest.ManifestPath;
        copy.Source = source;
        return copy;
    }
}
