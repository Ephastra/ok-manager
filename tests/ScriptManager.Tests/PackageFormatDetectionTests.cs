using System.IO.Compression;
using System.Net;
using System.Text;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

/// <summary>
/// Installs follow what a release really ships, so an ok-script project that changes its build output
/// (setup.exe ↔ full.zip, "China" → "Standard", a stale MirrorChyan packageExtension) still installs and updates.
/// </summary>
public sealed class PackageFormatDetectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "okm-format-" + Guid.NewGuid().ToString("N"));

    public PackageFormatDetectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Write(string name, byte[] content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private string Zip(string name)
    {
        var path = Path.Combine(_dir, name);
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("ok-sp/ok-sp.exe").Open());
            w.Write("x");
        }
        return path;
    }

    /// <summary>An "MZ" file with <paramref name="marker"/> at <paramref name="offset"/>, like an installer stub.</summary>
    private string Exe(string name, string? marker, int offset = 4096, int size = 8192)
    {
        var bytes = new byte[Math.Max(size, offset + 64)];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        if (marker is not null)
            Encoding.ASCII.GetBytes(marker).CopyTo(bytes, offset);
        return Write(name, bytes);
    }

    [Fact]
    public void DetectsArchivesMsiAndInstallersByContent()
    {
        Assert.Equal(PackageFormat.Zip, PackageFormatDetector.Detect(Zip("a.7z")));
        Assert.Equal(PackageFormat.SevenZip, PackageFormatDetector.Detect(Write("b.zip", [(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0, 4])));
        Assert.Equal(PackageFormat.Rar, PackageFormatDetector.Detect(Write("c.bin", "Rar!\u001a\u0007\0\0"u8.ToArray())));
        Assert.Equal(PackageFormat.Msi, PackageFormatDetector.Detect(Write("d.exe", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0])));
        Assert.Equal(PackageFormat.Nsis, PackageFormatDetector.Detect(Exe("e.zip", "ï¾­ÞNullsoftInst")));
        Assert.Equal(PackageFormat.InnoSetup, PackageFormatDetector.Detect(Exe("f.exe", "rDlPtS")));
        Assert.Equal(PackageFormat.Executable, PackageFormatDetector.Detect(Exe("g.exe", marker: null)));
        Assert.Equal(PackageFormat.Unknown, PackageFormatDetector.Detect(Write("h.txt", "hello"u8.ToArray())));
    }

    [Fact]
    public void FindsAnInstallerMarkerThatStraddlesTheScanChunks()
    {
        const int chunk = 1024 * 1024;
        var path = Exe("setup.exe", "NullsoftInst", offset: chunk - 5, size: chunk + 1024);

        Assert.Equal(PackageFormat.Nsis, PackageFormatDetector.Detect(path));
    }

    [Theory]
    // A project that moved from an installer to a full archive, and back.
    [InlineData(InstallerType.Nsis, PackageFormat.Zip, InstallerType.Archive)]
    [InlineData(InstallerType.Archive, PackageFormat.Nsis, InstallerType.Nsis)]
    [InlineData(InstallerType.Archive, PackageFormat.InnoSetup, InstallerType.InnoSetup)]
    [InlineData(InstallerType.Nsis, PackageFormat.Msi, InstallerType.Msi)]
    [InlineData(InstallerType.Auto, PackageFormat.Nsis, InstallerType.Nsis)]
    // The same kind of package keeps the catalog's choice, which may carry custom silent arguments.
    [InlineData(InstallerType.Executable, PackageFormat.Nsis, InstallerType.Executable)]
    [InlineData(InstallerType.Nsis, PackageFormat.InnoSetup, InstallerType.Nsis)]
    [InlineData(InstallerType.Archive, PackageFormat.SevenZip, InstallerType.Archive)]
    // A plain executable does not settle it (self-extracting archives, the program itself).
    [InlineData(InstallerType.Archive, PackageFormat.Executable, InstallerType.Archive)]
    [InlineData(InstallerType.Auto, PackageFormat.Executable, InstallerType.Executable)]
    public void ContentOverridesAMismatchedCatalogType(InstallerType configured, PackageFormat detected, InstallerType expected)
    {
        Assert.Equal(expected, InstallerService.ResolveInstallerType(configured, "pkg.exe", detected));
    }

    [Fact]
    public void ResolvesFromTheFileOnDisk()
    {
        Assert.Equal(InstallerType.Archive, InstallerService.ResolveInstallerType(InstallerType.Nsis, Zip("ok-sp-setup.exe")));
        Assert.Equal(InstallerType.Nsis, InstallerService.ResolveInstallerType(InstallerType.Archive, Exe("ok-sp.zip", "NullsoftInst")));
    }

    [Fact]
    public void RenamesADownloadWhoseExtensionDoesNotMatchItsContent()
    {
        // A MirrorChyan resource whose catalog still says ".zip" after the project switched to an NSIS installer.
        var installer = InstallerService.FixPackageExtension(Exe("ok-sp-v0.2.1.zip", "NullsoftInst"));
        Assert.Equal("ok-sp-v0.2.1.exe", Path.GetFileName(installer));
        Assert.True(File.Exists(installer));
        Assert.False(File.Exists(Path.Combine(_dir, "ok-sp-v0.2.1.zip")));

        var archive = InstallerService.FixPackageExtension(Zip("okww-v3.8.31.exe"));
        Assert.Equal("okww-v3.8.31.zip", Path.GetFileName(archive));

        var unchanged = Zip("ok-ww-win32-China-full-v3.8.31.zip");
        Assert.Equal(unchanged, InstallerService.FixPackageExtension(unchanged));
    }

    // ---- GitHub: an ok-script project whose release no longer has the asset the catalog names ----

    private const string SpRelease = """
        {"tag_name":"v0.3.0","prerelease":false,"draft":false,"assets":[
          {"name":"ok-sp-win32-online-setup-0.3.0.exe","browser_download_url":"https://dl/online.exe","size":1},
          {"name":"ok-sp-win32-Standard-update.json","browser_download_url":"https://dl/update.json","size":1},
          {"name":"ok-sp-win32-Standard-setup-0.3.0.exe","browser_download_url":"https://dl/setup.exe","size":1},
          {"name":"ok-sp-win32-Standard-full-v0.3.0.zip","browser_download_url":"https://dl/full.zip","size":7}]}
        """;

    private static ScriptManifest SpManifest(bool isOkScript, string pattern) => new()
    {
        Id = "ok-sp",
        IsOkScript = isOkScript,
        Source = new DownloadSource
        {
            Type = DownloadSourceType.GitHubRelease,
            Repo = "Els00Qan/ok-sp",
            AssetPattern = pattern,
            InstallerType = InstallerType.Nsis
        }
    };

    private static GitHubReleaseService Service(string releaseJson)
    {
        var http = new HttpClient(new FuncHandler(req => req.RequestUri!.AbsolutePath.EndsWith("/releases/latest")
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(releaseJson, Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.NotFound)));
        return new GitHubReleaseService(http);
    }

    [Fact]
    public async Task OkScriptFallsBackToTheConventionalPackageWhenTheCatalogPatternNoLongerMatches()
    {
        using var service = Service(SpRelease);

        // The catalog still names the old China installer; the project now ships a "Standard" build.
        var release = await service.CheckLatestReleaseAsync(SpManifest(isOkScript: true, "ok-sp-win32-China-setup*.exe"));

        Assert.Equal("ok-sp-win32-Standard-full-v0.3.0.zip", release.AssetName);
        Assert.Equal("https://dl/full.zip", release.AssetDownloadUrl);
    }

    [Fact]
    public async Task OtherProjectsStillFailWhenNothingMatches()
    {
        using var service = Service(SpRelease);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CheckLatestReleaseAsync(SpManifest(isOkScript: false, "ok-sp-win32-China-setup*.exe")));

        Assert.Contains("v0.3.0", ex.Message);
    }

    [Fact]
    public async Task TheCatalogPatternStillWinsWhenItMatches()
    {
        using var service = Service(SpRelease);

        var release = await service.CheckLatestReleaseAsync(SpManifest(isOkScript: true, "ok-sp-win32-Standard-setup-*.exe"));

        Assert.Equal("ok-sp-win32-Standard-setup-0.3.0.exe", release.AssetName);
    }

    [Theory]
    [InlineData("ok-gf2-win32-online-setup-v1.3.5.exe|ok-gf2-win32-china-setup-v1.3.5.exe|ok-gf2-win32-v1.3.5.zip", "ok-gf2-win32-china-setup-v1.3.5.exe")]
    [InlineData("ok-nte-win-x86_64-v1.5.24-body.zip|ok-nte-win32-China-setup-1.5.24.exe|ok-nte-win-x86_64-v1.5.24-full.zip", "ok-nte-win-x86_64-v1.5.24-full.zip")]
    [InlineData("ok-ww-win32-Global-full-v3.8.31.zip|ok-ww-win32-China-setup-3.8.31-http-update.exe|ok-ww-win32-China-full-v3.8.31.zip", "ok-ww-win32-China-full-v3.8.31.zip")]
    [InlineData("x-win32-Global-setup-1.0.exe|x-win32-Global-setup-1.0-http-update.exe", "x-win32-Global-setup-1.0-http-update.exe")]
    [InlineData("x-win32-online-setup-1.0.exe|x-win32-China-update.json", null)]
    public void FallbackPatternPrefersFullArchivesAndSkipsOnlineInstallers(string names, string? expected)
    {
        var assets = names.Split('|').Select(n => new GitHubReleaseService.GitHubAssetDto { Name = n }).ToList();

        Assert.Equal(expected, GitHubReleaseService.SelectBestAsset(assets, GitHubReleaseService.OkScriptFallbackAssetPattern)?.Name);
    }

    private sealed class FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
