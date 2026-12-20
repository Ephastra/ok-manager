using System.Text.Json.Nodes;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Services.RunAdapters;

namespace ScriptManager.Tests;

public sealed class BaahTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly string _installDir;

    public BaahTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectoriesExist();
        _installDir = Path.Combine(_tempRoot, "baah");
        Directory.CreateDirectory(Path.Combine(_installDir, BaahRunAdapter.ConfigFolder));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private ScriptManifest LoadBaah()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(repoRoot, "scripts"), "*.json"))
            File.Copy(file, Path.Combine(_paths.ScriptsDirectory, Path.GetFileName(file)), overwrite: true);

        var result = new ManifestService(_paths).LoadAll();
        Assert.Empty(result.Errors);
        return result.Manifests.Single(m => m.Id == "baah");
    }

    private string WriteConfig(string name, bool closeOnFinish, DateTime writtenUtc)
    {
        var path = Path.Combine(_installDir, BaahRunAdapter.ConfigFolder, name);
        File.WriteAllText(path, $$"""
            {
                "TARGET_PORT": 16384,
                "CLOSE_BAAH_FINISH": {{(closeOnFinish ? "true" : "false")}},
                "CLOSE_BAAH_ERROR": true
            }
            """);
        File.SetLastWriteTimeUtc(path, writtenUtc);
        return path;
    }

    private static JsonObject Read(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;

    [Fact]
    public void Baah_DownloadsFullPackage_AndRunsUtf8ThroughTheBaahAdapter()
    {
        var baah = LoadBaah();

        var sources = baah.GetDownloadSources();
        Assert.Equal(new[] { DownloadSourceType.MirrorChyan, DownloadSourceType.GitHubRelease }, sources.Select(s => s.Type));
        Assert.Equal("BAAH", sources[0].ResourceId);

        // Each release has the full package and an update-only one without the runtime.
        var assets = new List<GitHubReleaseService.GitHubAssetDto>
        {
            new() { Name = "BAAH2.5.16_update.zip" },
            new() { Name = "BAAH2.5.16.zip" }
        };
        Assert.Equal("BAAH2.5.16.zip", GitHubReleaseService.SelectBestAsset(assets, sources[1].AssetPattern)!.Name);
        foreach (var version in new[] { "2.5.6", "2.10.3", "2.10.16" })
        {
            var pair = new List<GitHubReleaseService.GitHubAssetDto>
            {
                new() { Name = $"BAAH{version}_update.zip" },
                new() { Name = $"BAAH{version}.zip" }
            };
            Assert.Equal($"BAAH{version}.zip", GitHubReleaseService.SelectBestAsset(pair, sources[1].AssetPattern)!.Name);
        }

        Assert.Equal("BAAH.exe", baah.Executable);
        Assert.Equal(ScriptAppAdapter.Baah, baah.AppAdapter);
        Assert.False(baah.SupportsChildSession);

        // BAAH prints Chinese; without this Python would write the system code page to the pipe.
        baah.InstallDirectory = _installDir;
        var launch = _paths.ResolveLaunch(baah);
        Assert.Equal("utf-8", launch.EnvironmentVariables!["PYTHONIOENCODING"]);
        Assert.Equal("utf-8", baah.OutputEncoding);
    }

    [Fact]
    public async Task QueueRun_UsesLatestUserConfig_ClosesBaahOnFinish_AndRestoresTheConfig()
    {
        var now = DateTime.UtcNow;
        WriteConfig(BaahRunAdapter.ExampleConfig, closeOnFinish: false, now);
        WriteConfig("global.json", closeOnFinish: false, now.AddHours(-2));
        var jp = WriteConfig("jp.json", closeOnFinish: false, now.AddHours(-1));

        var adapter = new BaahRunAdapter();
        var manifest = new ScriptManifest { Id = "baah", Executable = "BAAH.exe", AppAdapter = ScriptAppAdapter.Baah };
        using (var prepared = await adapter.PrepareAsync(manifest, _installDir, ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), null, isQueueRun: true))
        {
            Assert.Equal("\"jp.json\"", prepared.ArgumentsOverride);
            var during = Read(jp);
            Assert.True(during["CLOSE_BAAH_FINISH"]!.GetValue<bool>());
            Assert.False(during["CLOSE_BAAH_ERROR"]!.GetValue<bool>());

            // BAAH may save other settings while it runs; those stay.
            during["TARGET_PORT"] = 5555;
            File.WriteAllText(jp, during.ToJsonString());
        }

        var after = Read(jp);
        Assert.False(after["CLOSE_BAAH_FINISH"]!.GetValue<bool>());
        Assert.True(after["CLOSE_BAAH_ERROR"]!.GetValue<bool>());
        Assert.Equal(5555, after["TARGET_PORT"]!.GetValue<int>());
    }

    [Fact]
    public async Task QueueRun_WithoutUserConfig_FailsWithAHint_AndStartOpensTheGui()
    {
        WriteConfig(BaahRunAdapter.ExampleConfig, closeOnFinish: false, DateTime.UtcNow);
        var adapter = new BaahRunAdapter();
        var manifest = new ScriptManifest { Id = "baah", Executable = "BAAH.exe", AppAdapter = ScriptAppAdapter.Baah };
        var desktop = ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => adapter.PrepareAsync(manifest, _installDir, desktop, null, isQueueRun: true));
        Assert.Contains(BaahRunAdapter.ConfigFolder, ex.Message);

        using var start = await adapter.PrepareAsync(manifest, _installDir, desktop, null, isQueueRun: false);
        Assert.Null(start.ArgumentsOverride);
    }

    private static readonly EmulatorInstanceInfo MuMu = new("mumu", EmulatorType.MuMu, "MuMu", "",
        "1", "A", EmulatorInstanceStatus.Online, "127.0.0.1:16416");

    [Fact]
    public void Target_ReplacesDesktopPersistsAndNeverFallsBackWhenMissing()
    {
        var manifest = LoadBaah();
        var item = new ScriptItemViewModel(manifest, null, _paths);
        Assert.True(item.IsMainDesktopSelected);
        Assert.False(Assert.Single(item.ResolveExecutionTargets()).IsPcClient);
        var other = MuMu with { Index = "2" };
        item.SyncEmulatorInstances([MuMu, other]);
        item.EmulatorTargetOptions[1].IsSelected = true;
        item.EmulatorTargetOptions[0].IsSelected = true;
        Assert.False(item.IsMainDesktopSelected);
        Assert.Equal(MuMu.InstanceKey, Assert.Single(item.SelectedEmulatorInstanceKeys));
        Assert.Equal(MuMu, Assert.Single(item.ResolveExecutionTargets()).EmulatorInstance);
        Assert.Equal(ExecutionSessionMode.MainDesktop, item.OpenUiSessionMode);
        Assert.Equal(QueueEnvironment.Emulator, ParallelQueue.RequiredEnvironments(item.ResolveExecutionTargets()));

        var saved = new InstalledScriptState { DesktopTargetEnabled = true,
            SelectedEmulatorInstanceKeys = item.SelectedEmulatorInstanceKeys.ToList() };
        var restored = new ScriptItemViewModel(manifest, saved, _paths);
        restored.SyncEmulatorInstances([other]);
        Assert.Empty(restored.ResolveExecutionTargets());
        restored.SyncEmulatorInstances([MuMu]);
        Assert.Equal(MuMu, Assert.Single(restored.ResolveExecutionTargets()).EmulatorInstance);
        restored.IsMainDesktopSelected = true;
        Assert.Empty(restored.SelectedEmulatorInstanceKeys);
        Assert.True(restored.IsMainDesktopSelected);
        Assert.False(restored.EmulatorTargetOptions[0].IsSelected);
        foreach (var language in Enum.GetValues<AppLanguage>())
            foreach (var key in new[] { "Baah_Emulator", "Baah_SavedConnection", "Baah_NoConfig",
                "Baah_PcConfig", "Baah_AdbUnavailable", "Emulator_StatusUnavailable" })
                Assert.Contains(key, Loc.GetKeys(language));
    }

    [Fact]
    public async Task SelectedEmulator_WaitsForAdbAndRestoresConnectionAndShutdownKeys()
    {
        var path = WriteConfig("android.json", false, DateTime.UtcNow);
        var original = Read(path);
        original["ADB_PATH"] = "my-adb.exe";
        original["ADB_SEIAL_NUMBER"] = "emulator-5554";
        original["TARGET_EMULATOR_PATH"] = "my-launcher";
        original["CLOSE_EMULATOR_FINISH"] = true;
        original["CLOSE_EMULATOR_ERROR"] = true;
        original["MAX_RESTART_EMULATOR_TIMES"] = 3;
        File.WriteAllText(path, original.ToJsonString());
        var calls = new List<string>();
        var adapter = new BaahRunAdapter(new TestAdb(args =>
        {
            calls.Add(string.Join(' ', args));
            return calls.Count < 4 ? "offline" : "device";
        }));
        var manifest = LoadBaah();
        var target = ExecutionTarget.Emulator(MuMu);
        using (var gui = await adapter.PrepareAsync(manifest, _installDir, target, null, false))
        {
            Assert.Null(gui.ArgumentsOverride);
            Assert.True(JsonNode.DeepEquals(original, Read(path)));
            Assert.Empty(calls);
        }
        using (var run = await adapter.PrepareAsync(manifest, _installDir, target, null, true))
        {
            Assert.Equal(new[] { "connect 127.0.0.1:16416", "-s 127.0.0.1:16416 get-state",
                "connect 127.0.0.1:16416", "-s 127.0.0.1:16416 get-state" }, calls);
            Assert.Equal("\"android.json\"", run.ArgumentsOverride);
            var active = Read(path);
            Assert.True(active["ADB_DIRECT_USE_SERIAL_NUMBER"]!.GetValue<bool>());
            Assert.True(active["ADB_DISABLE_AUTO_DISCONNECT"]!.GetValue<bool>());
            Assert.Equal(MuMu.AdbAddress, active["ADB_SEIAL_NUMBER"]!.GetValue<string>());
            Assert.Equal("my-adb.exe", active["ADB_PATH"]!.GetValue<string>());
            Assert.Equal("", active["TARGET_EMULATOR_PATH"]!.GetValue<string>());
            Assert.False(active["CLOSE_EMULATOR_FINISH"]!.GetValue<bool>());
            Assert.False(active["CLOSE_EMULATOR_ERROR"]!.GetValue<bool>());
            Assert.Equal(0, active["MAX_RESTART_EMULATOR_TIMES"]!.GetValue<int>());
            active["progress"] = 3;
            File.WriteAllText(path, active.ToJsonString());
        }
        original["progress"] = 3;
        Assert.True(JsonNode.DeepEquals(original, Read(path)));
    }

    [Fact]
    public async Task CancellationDuringAdbWait_RestoresConfigAndDoesNotLaunch()
    {
        var path = WriteConfig("android.json", false, DateTime.UtcNow);
        var original = Read(path);
        using var cts = new CancellationTokenSource();
        var adapter = new BaahRunAdapter(new TestAdb(args =>
        {
            Assert.Equal("-s emulator-5554 get-state", string.Join(' ', args));
            cts.Cancel();
            return "offline";
        }));
        var ld = MuMu with { Type = EmulatorType.LDPlayer, AdbAddress = "emulator-5554" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.PrepareAsync(LoadBaah(),
            _installDir, ExecutionTarget.Emulator(ld), null, true, cancellationToken: cts.Token));
        Assert.True(JsonNode.DeepEquals(original, Read(path)));
    }

    [Fact]
    public async Task NoGuessingDeviceOrSwitchingSteamProfileToAndroid()
    {
        var path = WriteConfig("latest.json", false, DateTime.UtcNow);
        var manifest = LoadBaah();
        var adapter = new BaahRunAdapter(new TestAdb(_ => throw new Exception("Unexpected ADB call")));
        foreach (var invalid in new[] { MuMu with { Status = EmulatorInstanceStatus.Starting },
                     MuMu with { AdbAddress = "未知" }, MuMu with { IsAdbAddressInferred = true } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.PrepareAsync(manifest,
                _installDir, ExecutionTarget.Emulator(invalid), null, true));
        const string pc = """{"SERVER_TYPE":"PC_STEAM_EN","CLOSE_EMULATOR_FINISH":true}""";
        File.WriteAllText(path, pc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.PrepareAsync(manifest,
            _installDir, ExecutionTarget.Emulator(MuMu), null, true));
        Assert.Equal(pc, File.ReadAllText(path));
        using (await adapter.PrepareAsync(manifest, _installDir,
            ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), null, true))
        {
            Assert.Equal("PC_STEAM_EN", Read(path)["SERVER_TYPE"]!.GetValue<string>());
            Assert.Null(Read(path)["ADB_DIRECT_USE_SERIAL_NUMBER"]);
        }
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(pc), Read(path)));
    }

    private sealed class TestAdb(Func<IReadOnlyList<string>, string> run) : IEmulatorCliRunner
    {
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(new ProcessResult(0, run(arguments), ""));
    }
}
