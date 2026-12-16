using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class QueueOutcomeTests : IDisposable
{
    private readonly AppPaths _paths = new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
    private readonly LogHubService _logs;

    public QueueOutcomeTests() => _logs = new LogHubService(_paths);

    private ScriptManifest Load(string id)
    {
        var file = id + ".json";
        File.Copy(Path.Combine(AppContext.BaseDirectory, "../../../../../scripts", file),
            Path.Combine(_paths.ScriptsDirectory, file));
        return Assert.Single(new ManifestService(_paths).LoadAll().Manifests);
    }

    private sealed class Runner(LogHubService logs, string[] lines, bool stayOpen, bool manual) : IScriptSessionRunner
    {
        public ExecutionSessionMode SessionMode => ExecutionSessionMode.ChildSession;
        public bool IsRunning(string scriptId) => false;
        public Task StopAsync(string scriptId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task<ScriptRunResult> RunAsync(ScriptManifest manifest, string? argumentsOverride = null,
            CancellationToken cancellationToken = default, RunCapture? capture = null)
        {
            foreach (var line in lines)
                logs.Log(manifest.Id, LogLevelKind.StdOut, "child:stdout", line);
            if (stayOpen)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken); }
                catch (OperationCanceledException) { return new(manifest.Id, -1, true, "Terminated in Child Session."); }
                Assert.Fail("The script kept the queue blocked.");
            }
            Assert.False(cancellationToken.IsCancellationRequested);
            logs.Log(manifest.Id, LogLevelKind.StdOut, "child:stdout", "cleanup finished");
            return new(manifest.Id, 0, manual);
        }
    }

    private Task<ScriptRunResult> Run(ScriptManifest manifest, string[] lines, bool stayOpen = false, bool manual = false)
    {
        var runner = new Runner(_logs, lines, stayOpen, manual);
        var coordinator = new ScriptExecutionCoordinator([runner], _logs, _paths,
            () => new RunMonitorOptions(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5)));
        return coordinator.RunAsync(manifest, runner.SessionMode);
    }

    [Theory]
    [InlineData("resolution check failed aspect_ratio_ok=false height=1032 stop_task=true width=1920")]
    [InlineData("警告：分辨率不符合要求！🚨 🚫 任务已强制停止")]
    public async Task MaaEnd_StopsOnTerminalResolutionFailure(string line)
    {
        var result = await Run(ManifestService.CreateQueueRunManifest(Load("maaend")), [line], stayOpen: true);
        Assert.False(result.WasCancelled);
        Assert.Contains(line, result.ErrorMessage);
    }

    [Fact]
    public async Task MaaEnd_IgnoresRecoverableChecks()
    {
        var result = await Run(ManifestService.CreateQueueRunManifest(Load("maaend")),
            ["resolution check failed aspect_ratio_ok=false stop_task=false", "resolution check passed"]);
        Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task OkWw_OnlyTerminalQueueFailureOverridesCleanExit(bool queued, bool failed, bool manual)
    {
        var original = Load("okww");
        var manifest = queued ? ManifestService.CreateQueueRunManifest(original, selectedOkScriptTask: true) : original;
        var result = await Run(manifest, ["wait timeout, retrying", failed
            ? "ERROR TaskExecutor TaskExecutor:📅 Daily Task exception stopped Traceback (most recent call last):"
            : "login succeeded"], manual: manual);
        Assert.Null(original.FailureLogPattern);
        Assert.Equal(manual, result.WasCancelled);
        Assert.Equal(0, result.ExitCode);
        var report = File.ReadAllText(result.ReportPath!);
        Assert.Contains("cleanup finished", report);
        if (queued && failed && !manual)
        {
            Assert.Contains("Daily Task exception stopped", result.ErrorMessage);
            Assert.Contains("运行失败", report);
        }
        else Assert.Null(result.ErrorMessage);
    }

    [Theory]
    [InlineData("INFO TaskExecutor TaskExecutor:start ExecutorJob(1, quit after login timeout, owner=None)", true)]
    [InlineData("INFO TaskExecutor TaskExecutor:submitted ExecutorJob(1, quit after login timeout, owner=None)", false)]
    public async Task OkWw_KeepSelectedTaskLauncherAndDetectActualTimeoutExit(string line, bool failed)
    {
        var manifest = Load("okww");
        manifest.QueueExecutable = "other.exe";
        manifest.QueueArguments = "--other";
        var selected = ManifestService.CreateQueueRunManifest(manifest, selectedOkScriptTask: true);
        Assert.Equal(manifest.Executable, selected.Executable);
        Assert.Equal(manifest.Arguments, selected.Arguments);
        var result = await Run(ManifestService.Clone(selected), [line]);
        Assert.Equal(failed, result.ErrorMessage is not null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReportDistinguishesQueueTimeoutFromUserStop(bool timedOut)
    {
        var runner = new Runner(_logs, [], false, true);
        var coordinator = new ScriptExecutionCoordinator([runner], _logs, _paths,
            () => new RunMonitorOptions(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5)));
        var result = await coordinator.RunAsync(Load("maaend"), runner.SessionMode,
            getTimeoutError: () => timedOut ? "运行超过 90 分钟" : null);
        Assert.Equal(timedOut, result.TimedOut);
        Assert.Equal(!timedOut, result.WasCancelled);
        var report = File.ReadAllText(result.ReportPath!);
        Assert.Contains(timedOut ? "运行超过 90 分钟" : "已手动停止", report);
        Assert.Equal(!timedOut, report.Contains("已手动停止"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Auto", false)]
    [InlineData("Unknown", false)]
    [InlineData("Daily", true)]
    public void BetterGi_OnlyArmGraceStopForKnownNonExitingProfile(string? profile, bool stop)
    {
        var dir = Path.Combine(_paths.BaseDirectory, "User", "OneDragon");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "../config.json"), """{"SelectedOneDragonFlowConfigName":"Daily"}""");
        File.WriteAllText(Path.Combine(dir, "a.json"), """{"Name":"Daily","CompletionAction":""}""");
        File.WriteAllText(Path.Combine(dir, "b.json"), """{"Name":"Auto","CompletionAction":"关闭游戏和软件"}""");
        var catalog = Load("bettergi");
        var run = ManifestService.CreateQueueRunManifest(catalog);
        var warnings = new List<LogEntry>();
        _logs.EntryLogged += warnings.Add;
        BetterGiOneDragonService.PrepareQueueExit(run, _paths.BaseDirectory, profile, _logs);
        Assert.Equal(stop, run.CompletionLogPattern is not null);
        Assert.Equal(stop, warnings.Any(e => e.Level == LogLevelKind.Warning));
        Assert.Null(catalog.CompletionLogPattern);
        Assert.Equal(30, run.QueueCompletionGraceSeconds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BetterGi_ManualStopAndFailureDuringGraceArePreserved(bool manual)
    {
        var run = ManifestService.CreateQueueRunManifest(Load("bettergi"));
        var result = await Run(run, ["[16:23:55 INF] 一条龙和配置组任务结束",
            "检查每日奖励结果：未领取，请手动检查！"], manual: manual);
        Assert.Equal(manual, result.WasCancelled);
        Assert.Equal(!manual, result.ErrorMessage is not null);
    }

    [Theory]
    [InlineData("检查每日奖励结果：未领取，请手动检查！", true, true)]
    [InlineData("检查每日奖励结果：今日奖励已领取", true, false)]
    [InlineData("[16:23:53 ERR] 领取纪行奖励失败：未传送", false, true)]
    [InlineData("OCR 识别失败，重试", false, false)]
    public async Task BetterGi_EndAllowsCleanupAndRetainsFailedSubtasks(string status, bool staysOpen, bool failed)
    {
        var run = ManifestService.CreateQueueRunManifest(Load("bettergi"));
        run.QueueCompletionGraceSeconds = 1;
        var result = await Run(run, [status, "[16:23:55 INF] 一条龙和配置组任务结束"], staysOpen);
        Assert.False(result.WasCancelled);
        Assert.Equal(failed, result.ErrorMessage is not null);
        if (!staysOpen) Assert.Contains("cleanup finished", File.ReadAllText(result.ReportPath!));
    }

    public void Dispose()
    {
        _logs.Dispose();
        Directory.Delete(_paths.BaseDirectory, recursive: true);
    }
}
