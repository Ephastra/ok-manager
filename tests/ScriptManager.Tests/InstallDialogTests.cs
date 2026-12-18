using ScriptManager.App.ViewModels;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class InstallDialogTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public int Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private readonly Clock _clock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ScriptManifest _manifest = new()
    {
        Id = "example",
        InstallDirectory = "installed/example",
        Source = new() { Type = DownloadSourceType.GitHubRelease, Repo = "test/example" },
        ShareLinks = new() { Baidu = "https://pan.baidu.com/s/example?pwd=1234" }
    };

    private InstallDialogViewModel CreateDialog()
    {
        var dialog = new InstallDialogViewModel(_manifest, _cts, false, _clock);
        dialog.SetDownloadSource(_manifest.Source);
        return dialog;
    }

    [Theory]
    [InlineData(19, 0, 5000, false)]
    [InlineData(20, 0, 5000, true)]
    [InlineData(20, 20, 3620, false)]
    [InlineData(20, 20, 3621, true)]
    [InlineData(20, 20, 0, false)]
    [InlineData(20, 5000, 5000, false)]
    public void PromptDependsOnElapsedTimeAndRemainingBytes(int elapsed, long received, long total, bool show)
    {
        var dialog = CreateDialog();
        _clock.Seconds = 80; // Version lookup doesn't count.
        dialog.Report(new("downloading", 0, 0, total, IsDownloading: true));
        _clock.Seconds += elapsed;
        dialog.Report(new("downloading", 1, received, total, IsDownloading: true));
        dialog.CheckDownloadSpeed();
        Assert.Equal(show, dialog.ShowAlternatives);
        Assert.False(_cts.IsCancellationRequested);
    }

    [Fact]
    public void KeepDownloadingDismissesSlowPromptUntilFailure()
    {
        var dialog = CreateDialog();
        Assert.False(dialog.HasMirror);
        Assert.True(dialog.HasBaidu);
        Assert.False(dialog.HasQuark);
        Assert.Equal(_manifest.ShareLinks!.Baidu, dialog.BaiduLink);
        dialog.Report(new("downloading", 1, 10, 1500, IsDownloading: true));
        _clock.Seconds = 20;
        dialog.CheckDownloadSpeed();
        Assert.False(dialog.ShowAlternatives);
        _clock.Seconds = 30;
        dialog.CheckDownloadSpeed();
        Assert.True(dialog.ShowAlternatives);
        dialog.KeepDownloadingCommand.Execute(null);
        _clock.Seconds = 60;
        dialog.CheckDownloadSpeed();
        Assert.False(dialog.ShowAlternatives);
        Assert.False(_cts.IsCancellationRequested);
        dialog.Fail("connection reset");
        Assert.True(dialog.ShowAlternatives);
        Assert.Equal("connection reset", dialog.ErrorMessage);
    }

    [Fact]
    public void GitHubOnlyOrInvalidAlternativesNeverPrompt()
    {
        _manifest.ShareLinks = new() { Baidu = "file:///example", Quark = "invalid" };
        _manifest.Sources = [_manifest.Source, new() { Type = DownloadSourceType.MirrorChyan }];
        var dialog = CreateDialog();
        Assert.False(dialog.HasAlternatives);
        dialog.Report(new("downloading", 0, 0, 5000, IsDownloading: true));
        _clock.Seconds = 60;
        dialog.CheckDownloadSpeed();
        Assert.False(dialog.ShowAlternatives);
        dialog.Fail("network error");
        Assert.False(dialog.ShowAlternatives);
    }

    [Fact]
    public void MirrorAloneIsAnAlternativeForGitHubLookupFailure()
    {
        _manifest.ShareLinks = null;
        _manifest.Sources = [_manifest.Source, new() { Type = DownloadSourceType.MirrorChyan, ResourceId = "demo" }];
        var dialog = CreateDialog();
        dialog.Fail("GitHub unavailable");
        Assert.True(dialog.HasMirror);
        Assert.False(dialog.HasBaidu);
        Assert.False(dialog.HasQuark);
        Assert.True(dialog.ShowAlternatives);
    }

    [Theory]
    [InlineData(DownloadSourceType.MirrorChyan)]
    [InlineData(DownloadSourceType.DirectUrl)]
    public void NonGitHubDownloadsNeverPrompt(DownloadSourceType type)
    {
        var dialog = CreateDialog();
        dialog.SetDownloadSource(new() { Type = type });
        dialog.Report(new("downloading", 0, 0, 5000, IsDownloading: true));
        _clock.Seconds = 60;
        dialog.CheckDownloadSpeed();
        Assert.False(dialog.ShowAlternatives);
        dialog.Fail("network error");
        Assert.False(dialog.ShowAlternatives);
    }

    [Fact]
    public void InstallationFailureAfterDownloadDoesNotOfferAnotherDownload()
    {
        var dialog = CreateDialog();
        dialog.Report(new("downloading", 0, 0, 5000, IsDownloading: true));
        _clock.Seconds = 60;
        dialog.CheckDownloadSpeed();
        Assert.True(dialog.ShowAlternatives);
        dialog.Report(new("downloaded", 70, 5000, 5000));
        Assert.False(dialog.ShowAlternatives);
        dialog.Fail("could not extract");
        Assert.False(dialog.ShowAlternatives);
    }

    [Fact]
    public async Task StalledRequestPromptsBeforeHeadersAndCancelDismissesIt()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            using var logs = new LogHubService(paths);
            using var http = new HttpClient(new StalledHandler());
            using var installer = new InstallerService(paths, logs, http);
            var dialog = CreateDialog();
            var release = new ReleaseInfo
            {
                AssetName = "example.zip", AssetSizeBytes = 5000,
                AssetDownloadUrl = "https://github.com/test/example/releases/download/v1/example.zip"
            };
            var download = installer.InstallAsync(_manifest, release, new ProgressSink(dialog), _cts.Token);
            _clock.Seconds = 20;
            dialog.CheckDownloadSpeed();
            Assert.True(dialog.ShowAlternatives);
            dialog.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
            Assert.False(dialog.ShowAlternatives);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class StalledHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
    }

    private sealed class ProgressSink(InstallDialogViewModel dialog) : IProgress<InstallProgressReport>
    {
        public void Report(InstallProgressReport value) => dialog.Report(value);
    }

    public void Dispose() => _cts.Dispose();
}
