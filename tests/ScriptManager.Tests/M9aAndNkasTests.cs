using ScriptManager.Core.Services.RunAdapters;
using System.Text.Json.Nodes;
using System.Diagnostics;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class M9aAndNkasTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly LogHubService _logs;

    public M9aAndNkasTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
        _logs = new LogHubService(_paths);
    }

    private IReadOnlyList<ScriptManifest> LoadCatalog()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "scripts"), "*.json"))
            File.Copy(file, Path.Combine(_paths.ScriptsDirectory, Path.GetFileName(file)), overwrite: true);

        var result = new ManifestService(_paths).LoadAll();
        Assert.Empty(result.Errors);
        return result.Manifests;
    }

    [Fact]
    public void M9a_DownloadsMfaaPackage_AndQueueAutoStartsThenQuits()
    {
        var m9a = LoadCatalog().Single(m => m.Id == "m9a");

        var sources = m9a.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("M9A", sources[0].ResourceId);
        Assert.Equal("win", sources[0].Os);
        Assert.Equal("x86_64", sources[0].Arch);

        // The release ships MFAA and MXU GUIs for several platforms plus Android apks: pick Windows x64 MFAA,
        // whose m9a.exe (MFAAvalonia) understands --autostart / --quit-after-run.
        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "M9A-android-universal-v4.15.1.apk" },
            new() { Name = "M9A-win-aarch64-v4.15.1-MFAA.zip" },
            new() { Name = "M9A-win-x86_64-v4.15.1-MXU.zip" },
            new() { Name = "M9A-win-x86_64-v4.15.1-MFAA.zip" },
            new() { Name = "M9A-linux-x86_64-v4.15.1-MFAA.tar.gz" }
        };
        Assert.Equal("M9A-win-x86_64-v4.15.1-MFAA.zip", GitHubReleaseService.SelectBestAsset(assets, sources[1].AssetPattern)!.Name);

        Assert.Equal("m9a.exe", m9a.Executable);
        var queued = ManifestService.CreateQueueRunManifest(m9a);
        Assert.Equal("m9a.exe", queued.Executable);
        Assert.Equal("--autostart --quit-after-run", queued.Arguments);
        Assert.Null(queued.CompletionLogPattern);

        // M9A runs against the emulator instance selected on the project card (e.g. MuMu #0); without
        // supportsEmulator the card had no emulator instances to check.
        Assert.Equal(ScriptAppAdapter.M9a, queued.AppAdapter);
        Assert.True(m9a.SupportsDesktop);
        Assert.True(m9a.SupportsEmulator);
        Assert.False(m9a.DesktopTargetEnabledByDefault);
    }

    [Fact]
    public async Task M9a_MatchesEachEmulatorBySerialAndPinsProfileIdWithoutEditingSettings()
    {
        var manifest = ManifestService.CreateQueueRunManifest(LoadCatalog().Single(m => m.Id == "m9a"));
        var dir = Directory.CreateDirectory(Path.Combine(_tempRoot, "config", "instances"));
        var first = Path.Combine(dir.FullName, "first.json");
        const string saved = """{"InstanceName":"Daily","AdbDevice":{"AdbSerial":"127.0.0.1:16384"}}""";
        File.WriteAllText(first, saved);
        File.WriteAllText(Path.Combine(dir.FullName, "second.json"),
            """{"InstanceName":"Daily 2","AdbDevice":{"AdbSerial":"127.0.0.1:16416"}}""");
        var registry = new ScriptRunAdapterRegistry();
        var emulator = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", "", "0", "A",
            EmulatorInstanceStatus.Online, "127.0.0.1:16384");
        var a = ExecutionTarget.Emulator(emulator);
        var b = ExecutionTarget.Emulator(emulator with { Index = "1", AdbAddress = "127.0.0.1:16416" });
        var selected = MaaInstanceService.AppendInstanceArgument(manifest.Arguments, "Daily");

        var unknown = ExecutionTarget.Emulator(emulator with { AdbAddress = "未知" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.PrepareAsync(manifest, _tempRoot, unknown, null, true));
        using var runA = await registry.PrepareAsync(manifest, _tempRoot, a, null, true);
        using var runB = await registry.PrepareAsync(manifest, _tempRoot, b, null, true);
        Assert.Equal("--autostart --quit-after-run -i \"first\"", runA.ArgumentsOverride);
        Assert.Equal("--autostart --quit-after-run -i \"second\"", runB.ArgumentsOverride);
        Assert.Equal(saved, File.ReadAllText(first));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.PrepareAsync(manifest, _tempRoot, b, selected, true));

        File.WriteAllText(Path.Combine(dir.FullName, "extra.json"), saved.Replace("Daily", "Other"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.PrepareAsync(manifest, _tempRoot, a, null, true));
        using var explicitRun = await registry.PrepareAsync(manifest, _tempRoot, a, selected, true);
        Assert.Equal(runA.ArgumentsOverride, explicitRun.ArgumentsOverride);
        using var desktop = await registry.PrepareAsync(manifest, _tempRoot, ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), selected, true);
        Assert.Equal(selected, desktop.ArgumentsOverride);
    }

    [Fact]
    public void Nkas_DownloadsFullPackage_AndQueueRunsSchedulerUntilIdle()
    {
        var nkas = LoadCatalog().Single(m => m.Id == "nkas");

        var sources = nkas.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("NIKKEAutoScript", sources[0].ResourceId);
        Assert.Equal(".7z", sources[0].PackageExtension);

        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "nkas-desktop.json" },
            new() { Name = "nkas-win-x64.exe" },
            new() { Name = "NKAS_v1.2.0.7z" },
            new() { Name = "NKAS_v1.2.0_full-cn.7z" }
        };
        Assert.Equal("NKAS_v1.2.0_full-cn.7z", GitHubReleaseService.SelectBestAsset(assets, sources[1].AssetPattern)!.Name);

        // Start opens the desktop app; the button run never stops on the idle log line.
        Assert.Equal("nkas.exe", nkas.Executable);
        Assert.Null(nkas.CompletionLogPattern);

        var queued = ManifestService.CreateQueueRunManifest(nkas);
        Assert.Equal("toolkit/python.exe", queued.Executable);
        Assert.Equal("-u main.py", queued.Arguments);
        Assert.NotNull(queued.CompletionLogPattern);

        // main.py runs from the install root, not from toolkit\.
        var installDir = _paths.ResolveInstallDirectory(queued);
        Assert.Equal(installDir, _paths.ResolveWorkingDirectory(queued));

        var pattern = new System.Text.RegularExpressions.Regex(queued.CompletionLogPattern!);
        Assert.Matches(pattern, "2026-12-06 13:00:00.123 │ Wait until 2026-12-07 04:00:00 for task `Daily`");
        Assert.DoesNotMatch(pattern, "2026-12-06 13:00:00.123 │ Scheduler: Start task `Daily`");
    }

    [Fact]
    public async Task Alas_TargetOnlyOverridesDeviceAndKeepsSchedulerProgress()
    {
        var manifest = LoadCatalog().Single(m => m.Id == "alas");
        var queued = ManifestService.CreateQueueRunManifest(manifest);
        var registry = new ScriptRunAdapterRegistry();
        var device = ExecutionTarget.Emulator(new EmulatorInstanceInfo("mumu", EmulatorType.MuMu,
            "MuMu", "", "3", "Test", EmulatorInstanceStatus.Online, "127.0.0.1:16480"));
        var configDir = Directory.CreateDirectory(Path.Combine(_tempRoot, "config")).FullName;
        var path = Path.Combine(configDir, "alas.json");
        using var gui = await registry.PrepareAsync(manifest, _tempRoot, device, null, false);
        Assert.Equal("Alas.exe", gui.Manifest.Executable);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.PrepareAsync(queued, _tempRoot, device, null, true));
        Assert.False(File.Exists(path));

        const string original = """{"Alas":{"Emulator":{"Serial":"auto"}},"Progress":1}""";
        File.WriteAllText(path, original);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.PrepareAsync(queued, _tempRoot, ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), null, true));
        Assert.Equal(original, File.ReadAllText(path));

        using (var run = await registry.PrepareAsync(queued, _tempRoot, device, null, true))
        {
            Assert.NotNull(run.Manifest.CompletionLogPattern);
            var active = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.Equal("127.0.0.1:16480", active["Alas"]!["Emulator"]!["Serial"]!.GetValue<string>());
            active["Progress"] = 2;
            File.WriteAllText(path, active.ToJsonString());
        }
        var restored = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal("auto", restored["Alas"]!["Emulator"]!["Serial"]!.GetValue<string>());
        Assert.Equal(2, restored["Progress"]!.GetValue<int>());
    }

    [Fact]
    public void Alas_DownloadsCnFullPackage_AndQueueRunsSchedulerUntilIdle()
    {
        var alas = LoadCatalog().Single(m => m.Id == "alas");

        var sources = alas.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("LmeSzinc/AzurLaneAutoScript", sources[0].Repo);

        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "AlasApp_0.4.13_full.7z" },
            new() { Name = "AlasApp_0.4.13_fullcn.7z" }
        };
        Assert.Equal("AlasApp_0.4.13_fullcn.7z", GitHubReleaseService.SelectBestAsset(assets, sources[0].AssetPattern)!.Name);
        Assert.Equal("AlasApp_0.4.13_full.7z", GitHubReleaseService.SelectBestAsset(assets.Take(1).ToList(), sources[0].AssetPattern)!.Name);

        // Start opens the Alas GUI; the button run never stops on the idle log line.
        Assert.Equal("Alas.exe", alas.Executable);
        Assert.Null(alas.CompletionLogPattern);
        Assert.False(alas.SupportsChildSession);
        Assert.True(alas.SupportsEmulator);
        Assert.False(alas.SupportsDesktop);
        Assert.Equal(ScriptAppAdapter.Alas, alas.AppAdapter);

        var queued = ManifestService.CreateQueueRunManifest(alas);
        Assert.Equal("toolkit/python.exe", queued.Executable);
        Assert.Equal("-u alas.py", queued.Arguments);
        Assert.NotNull(queued.CompletionLogPattern);

        // alas.py runs from the install root, not from toolkit\.
        var installDir = _paths.ResolveInstallDirectory(queued);
        Assert.Equal(installDir, _paths.ResolveWorkingDirectory(queued));

        var pattern = new System.Text.RegularExpressions.Regex(queued.CompletionLogPattern!);
        Assert.Matches(pattern, "2026-12-06 13:00:00.123 | INFO | Wait until 2026-12-07 00:00:00 for task `Commission`");
        Assert.DoesNotMatch(pattern, "2026-12-06 13:00:00.123 | INFO | Scheduler: Start task `Commission`");
    }

    [Fact]
    public void Aalc_Downloads7zPackage_AndQueueStartsTasksThenExitsGameAndAalc()
    {
        var aalc = LoadCatalog().Single(m => m.Id == "aalc");

        var sources = aalc.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("AALC", sources[0].ResourceId);
        Assert.Equal(".7z", sources[0].PackageExtension);
        Assert.Equal("KIYI671/AhabAssistantLimbusCompany", sources[1].Repo);

        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "Source code.zip" },
            new() { Name = "AALC_V1.6.2.7z" }
        };
        Assert.Equal("AALC_V1.6.2.7z", GitHubReleaseService.SelectBestAsset(assets, sources[1].AssetPattern)!.Name);

        // AALC.exe asks for elevation itself and relaunches when it lacks it, which would end the queued
        // process at once; the game is started through Steam, so Child Session uses SteamChildSessionHandoff (#13).
        Assert.True(aalc.RequiresAdmin);
        Assert.True(aalc.SupportsChildSession);
        Assert.True(aalc.UsesSteam);
        Assert.Equal(ExecutionSessionMode.MainDesktop, aalc.DefaultSessionMode);
        Assert.Equal("LimbusCompany.exe", aalc.GameWindow!.Process);

        // "start" runs the selected tasks; "--exit 6" closes the game and AALC once they finish.
        Assert.Equal("AALC.exe", aalc.Executable);
        var queued = ManifestService.CreateQueueRunManifest(aalc);
        Assert.Equal("AALC.exe", queued.Executable);
        Assert.Equal("start --exit 6", queued.Arguments);
        Assert.Null(queued.CompletionLogPattern);
    }

    [Fact]
    public async Task Coordinator_StopsRunOnCompletionLine_AndCountsItAsSuccess()
    {
        using var runner = new MainDesktopScriptRunner(_paths, _logs, new Win32ProcessJobFactory());
        var coordinator = new ScriptExecutionCoordinator(new IScriptSessionRunner[] { runner }, _logs);
        var manifest = new ScriptManifest
        {
            Id = "idle-demo",
            Name = "Idle demo",
            InstallDirectory = Environment.SystemDirectory,
            Executable = "cmd.exe",
            QueueArguments = "/c echo working & echo Wait until 2026-12-07 04:00:00 for task Daily & ping -n 60 127.0.0.1 >nul & exit /b 3",
            QueueCompletionPattern = @"Wait until \d{4}-\d{2}-\d{2}"
        };

        var watch = Stopwatch.StartNew();
        var result = await coordinator.RunAsync(ManifestService.CreateQueueRunManifest(manifest), ExecutionSessionMode.MainDesktop);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        Assert.False(result.WasCancelled);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Coordinator_StopsRunOnFailureLine_AndCountsItAsFailed()
    {
        using var runner = new MainDesktopScriptRunner(_paths, _logs, new Win32ProcessJobFactory());
        var coordinator = new ScriptExecutionCoordinator(new IScriptSessionRunner[] { runner }, _logs);
        var manifest = new ScriptManifest
        {
            Id = "mxu-demo",
            Name = "MXU demo",
            InstallDirectory = Environment.SystemDirectory,
            Executable = "cmd.exe",
            // MXU keeps running after refusing to start, so without the failure pattern the queue would wait (#56).
            QueueArguments = "/c echo Failed to start tasks: No enabled tasks & ping -n 60 127.0.0.1 >nul & exit /b 0",
            QueueFailurePattern = "任务启动失败|任務啟動失敗|Failed to start tasks"
        };

        var watch = Stopwatch.StartNew();
        var result = await coordinator.RunAsync(ManifestService.CreateQueueRunManifest(manifest), ExecutionSessionMode.MainDesktop);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"took {watch.Elapsed}");
        Assert.False(result.WasCancelled);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("No enabled tasks", result.ErrorMessage);
    }

    [Theory]
    [InlineData("maaend")]
    [InlineData("maafgo")]
    [InlineData("m9a")]
    [InlineData("maapetit")]
    [InlineData("mra")]
    [InlineData("maa-auto-naruto")]
    public void MxuManifests_FailOnMxuStartFailure(string id)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        File.Copy(Path.Combine(repoRoot, "scripts", id + ".json"), Path.Combine(_paths.ScriptsDirectory, id + ".json"), overwrite: true);
        var manifest = new ManifestService(_paths).LoadAll().Manifests.Single(m => m.Id == id);
        var pattern = new System.Text.RegularExpressions.Regex(manifest.QueueFailurePattern!);
        Assert.Matches(pattern, "[2026-12-12 11:06:51.727] 任务启动失败: 没有启用的任务");
        Assert.Equal(manifest.QueueFailurePattern, ManifestService.CreateQueueRunManifest(manifest).FailureLogPattern);
    }

    [Fact]
    public async Task Coordinator_StopWithoutCompletionLine_StaysCancelled()
    {
        using var runner = new MainDesktopScriptRunner(_paths, _logs, new Win32ProcessJobFactory());
        var coordinator = new ScriptExecutionCoordinator(new IScriptSessionRunner[] { runner }, _logs);
        var manifest = new ScriptManifest
        {
            Id = "busy-demo",
            Name = "Busy demo",
            InstallDirectory = Environment.SystemDirectory,
            Executable = "cmd.exe",
            QueueArguments = "/c echo still working & ping -n 60 127.0.0.1 >nul",
            QueueCompletionPattern = @"Wait until \d{4}-\d{2}-\d{2}"
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await coordinator.RunAsync(ManifestService.CreateQueueRunManifest(manifest), ExecutionSessionMode.MainDesktop, cancellationToken: cts.Token);

        Assert.True(result.WasCancelled);
    }

    public void Dispose()
    {
        _logs.Dispose();
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }
}
