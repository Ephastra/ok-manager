using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class EmulatorTests : IDisposable
{
    private readonly string _tempRoot;

    public EmulatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "EmulatorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(@"""C:\Program Files\Netease\MuMuPlayer-12.0\uninstall.exe"" --silent", @"C:\Program Files\Netease\MuMuPlayer-12.0\uninstall.exe")]
    [InlineData(@"D:\LDPlayer\LDPlayer9\dnuninst.exe,0", @"D:\LDPlayer\LDPlayer9\dnuninst.exe")]
    [InlineData(@"E:\Program Files\LDPlayer\LDPlayer9\dnuninst.exe /S", @"E:\Program Files\LDPlayer\LDPlayer9\dnuninst.exe")]
    public void ExtractPathFromCommand_ParsesCommonRegistryValues(string raw, string expected)
    {
        var actual = EmulatorDiscoveryService.ExtractPathFromCommand(raw);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(@"\??\C:\MuMu\MuMuManager.exe", @"C:\MuMu\MuMuManager.exe")]
    [InlineData(@"\\?\D:\LDPlayer\ldconsole.exe", @"D:\LDPlayer\ldconsole.exe")]
    public void NormalizeFsPathCandidate_StripsExtendedPrefixes(string raw, string expected)
    {
        var actual = EmulatorDiscoveryService.NormalizeFsPathCandidate(raw);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ResolveManagerExe_FindsMuMuManagerInNxMainAndShell()
    {
        var installDir = Path.Combine(_tempRoot, "MuMuPlayer-12.0");
        var uninstallExe = Path.Combine(installDir, "uninstall.exe");
        var managerExe = Path.Combine(installDir, "nx_main", "MuMuManager.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(managerExe)!);
        File.WriteAllText(uninstallExe, "");
        File.WriteAllText(managerExe, "");

        var resolved = EmulatorDiscoveryService.ResolveManagerExe(uninstallExe, EmulatorType.MuMu);
        Assert.Equal(managerExe, resolved);
    }

    [Fact]
    public void ResolveManagerExe_FindsLDConsoleNearUninstaller()
    {
        var installDir = Path.Combine(_tempRoot, "LDPlayer9");
        var uninstallExe = Path.Combine(installDir, "dnuninst.exe");
        var consoleExe = Path.Combine(installDir, "ldconsole.exe");
        Directory.CreateDirectory(installDir);
        File.WriteAllText(uninstallExe, "");
        File.WriteAllText(consoleExe, "");

        var resolved = EmulatorDiscoveryService.ResolveManagerExe(uninstallExe, EmulatorType.LDPlayer);
        Assert.Equal(consoleExe, resolved);
    }

    [Fact]
    public void ParseMuMuInstances_HandlesPollutedJsonOutput()
    {
        var emu = new DetectedEmulator("mumu-1", EmulatorType.MuMu, "MuMu模拟器", @"C:\MuMu\shell\MuMuManager.exe");
        const string polluted = """
            add record:{"event":"query","code":0}
            [*** LOG ERROR #0001 ***] failed {bad_weak_ptr}
            {
              "0": {
                "index": 0,
                "name": "MuMu安卓设备",
                "is_android_started": true,
                "is_process_started": true,
                "adb_host_ip": "127.0.0.1",
                "adb_port": 16384
              },
              "1": {
                "index": 1,
                "name": "小号实例",
                "is_android_started": false,
                "is_process_started": false
              }
            }
            """;

        var instances = EmulatorManagerService.ParseMuMuInstances(emu, polluted);

        Assert.Equal(2, instances.Count);
        Assert.Equal("0", instances[0].Index);
        Assert.Equal("MuMu安卓设备", instances[0].Name);
        Assert.Equal(EmulatorInstanceStatus.Online, instances[0].Status);
        Assert.Equal("127.0.0.1:16384", instances[0].AdbAddress);

        Assert.Equal("1", instances[1].Index);
        Assert.Equal("小号实例", instances[1].Name);
        Assert.Equal(EmulatorInstanceStatus.Offline, instances[1].Status);
        Assert.Equal("127.0.0.1:5557", instances[1].AdbAddress);
    }

    [Fact]
    public void ParseLDPlayerList2_ParsesInstancesAndStatuses()
    {
        var emu = new DetectedEmulator("ld-1", EmulatorType.LDPlayer, "雷电模拟器", @"D:\LDPlayer\ldconsole.exe");
        const string output = """
            0,雷电模拟器,12345,12346,1,4000,4001,1280,720,240
            1,雷电模拟器-1,0,0,0,-1,-1,1920,1080,320
            2,雷电模拟器-2,22222,22223,2,5000,5001,1280,720,240
            """;

        var instances = EmulatorManagerService.ParseLDPlayerList2(emu, output);

        Assert.Equal(3, instances.Count);
        Assert.Equal(EmulatorInstanceStatus.Online, instances[0].Status);
        Assert.Equal("emulator-5554", instances[0].AdbAddress);
        Assert.Equal(1280, instances[0].Width);
        Assert.Equal(720, instances[0].Height);

        Assert.Equal(EmulatorInstanceStatus.Offline, instances[1].Status);
        Assert.Equal("emulator-5556", instances[1].AdbAddress);

        Assert.Equal(EmulatorInstanceStatus.Starting, instances[2].Status);
        Assert.Equal("emulator-5558", instances[2].AdbAddress);
    }

    [Fact]
    public void ParseVersions_ExtractsMuMuAndLDPlayerVersions()
    {
        Assert.Equal("6.5.9.0", EmulatorManagerService.ParseMuMuVersion("""{"version": "6.5.9.0"}"""));
        Assert.Equal("14.0.25.1", EmulatorManagerService.ParseLDPlayerVersion("dnplayer v14.0.25.1 Command Line Management Interface\nUsage: ..."));
    }

    [Fact]
    public async Task StartAndStopMuMuInstance_InvokesExpectedCommandsAndPollsStatus()
    {
        var cli = new FakeCliRunner();
        var isRunning = false;
        cli.Handler = (_, args) =>
        {
            var joined = string.Join(' ', args);
            if (joined == "info -v 0")
            {
                var json = $$"""{"index":0,"name":"MuMu安卓设备","is_android_started":{{(isRunning ? "true" : "false")}},"is_process_started":{{(isRunning ? "true" : "false")}},"adb_host_ip":"127.0.0.1","adb_port":16384}""";
                return new ProcessResult(0, json, string.Empty);
            }
            if (joined == "control -v 0 launch")
            {
                isRunning = true;
                return new ProcessResult(0, "ok", string.Empty);
            }
            if (joined == "control -v 0 shutdown")
            {
                isRunning = false;
                return new ProcessResult(0, "ok", string.Empty);
            }
            return new ProcessResult(1, string.Empty, "unexpected command: " + joined);
        };

        var service = new EmulatorManagerService(
            new EmulatorDiscoveryService(),
            cliRunner: cli,
            operationTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(10),
            mumuCloseSettle: TimeSpan.Zero);

        var instance = new EmulatorInstanceInfo(
            "mumu-1", EmulatorType.MuMu, "MuMu模拟器", @"C:\MuMu\MuMuManager.exe",
            "0", "MuMu安卓设备", EmulatorInstanceStatus.Offline, "127.0.0.1:16384");

        var started = await service.StartInstanceAsync(instance);
        Assert.Equal(EmulatorInstanceStatus.Online, started.Status);
        Assert.Contains(cli.Invocations, c => c == "control -v 0 launch");

        var stopped = await service.StopInstanceAsync(started);
        Assert.Equal(EmulatorInstanceStatus.Offline, stopped.Status);
        Assert.Contains(cli.Invocations, c => c == "control -v 0 shutdown");
    }

    [Fact]
    public async Task EmulatorCli_ReturnsManagerOutputWhenChildKeepsPipesOpen()
    {
        var result = await new DefaultEmulatorCliRunner().RunAsync(
            "cmd.exe", ["/D", "/C", "echo MANAGER_OUTPUT & start /B ping -n 7 127.0.0.1 & exit /B 7"],
            _tempRoot, TimeSpan.FromSeconds(4));

        Assert.Equal(7, result.ExitCode);
        Assert.Contains("MANAGER_OUTPUT", result.StdOut);
    }

    [Theory]
    [InlineData(true, false, 1)]  // The initial info query times out before shutdown.
    [InlineData(false, true, 1)]  // Shutdown took effect even though the command timed out.
    [InlineData(false, false, 2)] // Still online after the timeout, retry once.
    public async Task StopMuMuInstance_RecoversFromManagerTimeout(
        bool infoTimeout, bool stoppedOnTimeout, int expectedShutdownCount)
    {
        var cli = new FakeCliRunner();
        var shutdownCount = 0;
        cli.Handler = (_, args) =>
        {
            switch (string.Join(' ', args))
            {
                case "info -v 1":
                    if (infoTimeout && shutdownCount == 0)
                        throw new TimeoutException();
                    var online = shutdownCount == 0 || (!infoTimeout && !stoppedOnTimeout && shutdownCount == 1);
                    var json = $$"""{"index":1,"name":"MuMu","is_android_started":{{(online ? "true" : "false")}}}""";
                    return new ProcessResult(0, json, "");
                case "control -v 1 shutdown":
                    if (++shutdownCount == 1 && !infoTimeout)
                        throw new TimeoutException();
                    return new ProcessResult(0, "ok", "");
                default:
                    throw new InvalidOperationException("Unexpected command");
            }
        };

        var service = new EmulatorManagerService(new EmulatorDiscoveryService(), cliRunner: cli,
            operationTimeout: TimeSpan.FromSeconds(2), pollInterval: TimeSpan.FromMilliseconds(1),
            mumuCloseSettle: TimeSpan.Zero);
        // The queue passes the instance as scanned before it was started.
        var instance = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", @"C:\MuMu\MuMuManager.exe",
            "1", "MuMu", EmulatorInstanceStatus.Offline, "127.0.0.1:16416");

        var stopped = await service.StopInstanceAsync(instance);

        Assert.Equal(EmulatorInstanceStatus.Offline, stopped.Status);
        Assert.Equal(expectedShutdownCount, shutdownCount);
        Assert.All(cli.Invocations, command => Assert.True(command is "info -v 1" or "control -v 1 shutdown"));
        Assert.Equal("info -v 1", cli.Invocations.Last());
    }

    [Fact]
    public async Task StartAndStopLDPlayerInstance_InvokesExpectedCommandsAndPollsStatus()
    {
        var cli = new FakeCliRunner();
        var inAndroid = 0;
        cli.Handler = (_, args) =>
        {
            var joined = string.Join(' ', args);
            if (joined == "list2")
            {
                return new ProcessResult(0, $"0,雷电模拟器,0,0,{inAndroid},100,101,1280,720,240", string.Empty);
            }
            if (joined == "launch --index 0")
            {
                inAndroid = 1;
                return new ProcessResult(0, string.Empty, string.Empty);
            }
            if (joined == "quit --index 0")
            {
                inAndroid = 0;
                return new ProcessResult(0, string.Empty, string.Empty);
            }
            return new ProcessResult(1, string.Empty, "unexpected command: " + joined);
        };

        var service = new EmulatorManagerService(
            new EmulatorDiscoveryService(),
            cliRunner: cli,
            operationTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(10));

        var instance = new EmulatorInstanceInfo(
            "ld-1", EmulatorType.LDPlayer, "雷电模拟器", @"D:\LDPlayer\ldconsole.exe",
            "0", "雷电模拟器", EmulatorInstanceStatus.Offline, "emulator-5554");

        var started = await service.StartInstanceAsync(instance);
        Assert.Equal(EmulatorInstanceStatus.Online, started.Status);
        Assert.Contains(cli.Invocations, c => c == "launch --index 0");

        var stopped = await service.StopInstanceAsync(started);
        Assert.Equal(EmulatorInstanceStatus.Offline, stopped.Status);
        Assert.Contains(cli.Invocations, c => c == "quit --index 0");
    }

    [Fact]
    public async Task StartMuMuInstance_WithHideWindow_CallsHideWindowAfterOnline()
    {
        var cli = new FakeCliRunner();
        var startedFlag = false;
        cli.Handler = (_, args) =>
        {
            var joined = string.Join(' ', args);
            if (joined == "info -v 0")
            {
                var flag = startedFlag ? "true" : "false";
                return new ProcessResult(0, $$"""
                    {
                      "0": {
                        "index": 0,
                        "name": "MuMu",
                        "is_android_started": {{flag}},
                        "is_process_started": {{flag}},
                        "adb_host_ip": "127.0.0.1",
                        "adb_port": 16384
                      }
                    }
                    """, string.Empty);
            }
            if (joined == "control -v 0 launch")
            {
                startedFlag = true;
                return new ProcessResult(0, string.Empty, string.Empty);
            }
            if (joined == "control -v 0 hide_window")
            {
                return new ProcessResult(0, string.Empty, string.Empty);
            }
            return new ProcessResult(1, string.Empty, "unexpected: " + joined);
        };

        var service = new EmulatorManagerService(
            new EmulatorDiscoveryService(),
            cliRunner: cli,
            operationTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(10));

        var instance = new EmulatorInstanceInfo(
            "mumu-1", EmulatorType.MuMu, "MuMu模拟器", @"C:\MuMu\shell\MuMuManager.exe",
            "0", "MuMu", EmulatorInstanceStatus.Offline, "127.0.0.1:16384");

        var started = await service.StartInstanceAsync(instance, hideWindow: true);
        Assert.Equal(EmulatorInstanceStatus.Online, started.Status);
        Assert.Contains(cli.Invocations, c => c == "control -v 0 hide_window");
    }

    [Theory]
    [InlineData("offline", "1", 1, 1)]
    [InlineData("offline", "2", 2, 2)]
    [InlineData("online", "1", 0, 0)]
    [InlineData("starting", "1", 0, 0)]
    public async Task Queue_MaaThenBaah_ReusesOnlyTheSameInstanceAndClosesOnlyOwnLaunches(
        string initial, string nextIndex, int launches, int stops)
    {
        var cli = new FakeCliRunner();
        var running = new HashSet<string>();
        if (initial != "offline") running.Add("1");
        var starting = initial == "starting";
        cli.Handler = (_, args) =>
        {
            var index = args[2];
            if (args[0] == "info")
            {
                var status = starting ? "false" : running.Contains(index) ? "true" : "false";
                var process = running.Contains(index) ? "true" : "false";
                starting = false;
                return new ProcessResult(0, $$"""{"index":{{index}},"name":"MuMu","is_android_started":{{status}},"is_process_started":{{process}},"adb_host_ip":"127.0.0.1","adb_port":16416}""", "");
            }
            if (args[^1] == "launch") running.Add(index);
            if (args[^1] == "shutdown") running.Remove(index);
            return new ProcessResult(0, "", "");
        };
        var manager = new EmulatorManagerService(new EmulatorDiscoveryService(), cliRunner: cli,
            pollInterval: TimeSpan.FromMilliseconds(1), mumuCloseSettle: TimeSpan.Zero);
        var queue = new QueueEmulators(manager, CancellationToken.None);
        var maa = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", @"C:\MuMu\manager.exe",
            "1", "A", EmulatorInstanceStatus.Offline, "");
        var baah = maa with { Index = nextIndex };
        await queue.EnsureOnlineAsync(maa, null, default, false);
        if (queue.TakeForShutdown(maa.InstanceKey, baah.InstanceKey.ToUpperInvariant()) is { } first)
            await manager.StopInstanceAsync(first);
        Assert.Equal(nextIndex == "1", running.Contains("1"));
        var live = await queue.EnsureOnlineAsync(baah, null, default, false);
        Assert.Equal(EmulatorInstanceStatus.Online, live.Status);
        Assert.Equal("127.0.0.1:16416", live.AdbAddress);
        if (queue.TakeForShutdown(baah.InstanceKey, null) is { } final)
            await manager.StopInstanceAsync(final);
        Assert.Empty(queue.RemainingForShutdown);
        Assert.Equal(launches, cli.Invocations.Count(c => c.EndsWith(" launch")));
        Assert.Equal(stops, cli.Invocations.Count(c => c.EndsWith(" shutdown")));
        Assert.Equal(initial != "offline", running.Contains("1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queue_CancelDuringBoot_OnlyExplicitQueueStopLeavesLaunchRunning(bool stopQueue)
    {
        using var cancellation = new CancellationTokenSource();
        var cli = new FakeCliRunner
        {
            Handler = (_, args) =>
            {
                if (args[^1] == "launch") cancellation.Cancel();
                return new ProcessResult(0, """{"index":1,"name":"MuMu","is_android_started":false}""", "");
            }
        };
        var manager = new EmulatorManagerService(new EmulatorDiscoveryService(), cliRunner: cli);
        var queue = new QueueEmulators(manager, stopQueue ? cancellation.Token : CancellationToken.None);
        var device = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", @"C:\MuMu\manager.exe",
            "1", "A", EmulatorInstanceStatus.Offline, "");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            queue.EnsureOnlineAsync(device, null, cancellation.Token, false));
        Assert.Equal(!stopQueue, queue.RemainingForShutdown.Any());
        Assert.Equal(!stopQueue, queue.TakeForShutdown(device.InstanceKey, null) is not null);
        Assert.Empty(queue.RemainingForShutdown);
    }

    private sealed class FakeCliRunner : IEmulatorCliRunner
    {
        public List<string> Invocations { get; } = [];
        public Func<string, IReadOnlyList<string>, ProcessResult>? Handler { get; set; }

        public Task<ProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            Invocations.Add(string.Join(' ', arguments));
            var result = Handler?.Invoke(fileName, arguments) ?? new ProcessResult(0, string.Empty, string.Empty);
            return Task.FromResult(result);
        }
    }
}
