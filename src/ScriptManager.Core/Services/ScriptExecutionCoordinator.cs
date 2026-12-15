using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public sealed class ScriptExecutionCoordinator
{
    private readonly Dictionary<ExecutionSessionMode, IScriptSessionRunner> _runners;
    private readonly LogHubService _logs;
    private readonly AppPaths? _paths;
    private readonly Func<RunMonitorOptions?>? _reportOptions;

    /// <param name="paths">Where run reports go (logs/reports); null = no reports.</param>
    /// <param name="reportOptions">Current run report settings, read at the start of each run; null result = off.</param>
    public ScriptExecutionCoordinator(
        IEnumerable<IScriptSessionRunner> runners,
        LogHubService logs,
        AppPaths? paths = null,
        Func<RunMonitorOptions?>? reportOptions = null)
    {
        _runners = runners.ToDictionary(r => r.SessionMode);
        _logs = logs;
        _paths = paths;
        _reportOptions = reportOptions;
    }

    public bool IsRunning(string scriptId)
        => _runners.Values.Any(r => r.IsRunning(scriptId));

    public async Task<ScriptRunResult> RunAsync(
        ScriptManifest manifest,
        ExecutionSessionMode mode,
        string? argumentsOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (mode == ExecutionSessionMode.ChildSession && !manifest.SupportsChildSession)
        {
            var err = $"脚本「{manifest.Name}」不支持在子会话中运行。";
            _logs.LogError(manifest.Id, err, "调度器");
            return new ScriptRunResult(manifest.Id, -1, false, err);
        }

        if (!_runners.TryGetValue(mode, out var runner))
        {
            var err = $"未注册「{mode}」模式对应的执行器。";
            _logs.LogError(manifest.Id, err, "调度器");
            return new ScriptRunResult(manifest.Id, -1, false, err);
        }

        var monitor = StartMonitor(manifest, mode, argumentsOverride);
        using var completion = CompletionWatcher.TryStart(manifest, runner, _logs);
        ScriptRunResult result;
        try
        {
            result = await runner.RunAsync(manifest, argumentsOverride, cancellationToken, monitor?.Capture).ConfigureAwait(false);
        }
        catch
        {
            monitor?.Dispose();
            throw;
        }

        if (completion is { FailureLine: { } failureLine } && !cancellationToken.IsCancellationRequested)
        {
            if (manifest.QueueWaitForExitOnFailure)
            {
                // Keep the real exit code and any runner error. A manual stop during cleanup takes priority.
                if (!result.WasCancelled && result.ErrorMessage is null)
                {
                    var error = $"脚本报告任务失败：{failureLine}";
                    _logs.LogError(manifest.Id, error, "调度器");
                    result = result with { ErrorMessage = error };
                }
            }
            else
            {
                var error = $"脚本报告无法开始任务，已结束脚本：{failureLine}";
                _logs.LogError(manifest.Id, error, "调度器");
                result = result with { ExitCode = result.ExitCode == 0 ? -1 : result.ExitCode, WasCancelled = false, ErrorMessage = error };
            }
        }
        else if (completion is { Matched: true } && result.WasCancelled && !cancellationToken.IsCancellationRequested)
        {
            _logs.LogInfo(manifest.Id, "已按完成标志结束脚本，本次运行视为成功。", "调度器");
            result = result with { ExitCode = 0, WasCancelled = false, ErrorMessage = null };
        }

        return monitor is null ? result : FinishMonitor(monitor, manifest, result);
    }

    /// <summary>
    /// Watches for completion or failure in script output. Most matches stop an idle program immediately.
    /// Scripts that exit on their own can request time to clean up after a terminal failure.
    /// </summary>
    private sealed class CompletionWatcher : IDisposable
    {
        private readonly ScriptManifest _manifest;
        private readonly IScriptSessionRunner _runner;
        private readonly LogHubService _logs;
        private readonly System.Text.RegularExpressions.Regex? _pattern;
        private readonly System.Text.RegularExpressions.Regex? _failurePattern;
        private int _matched;
        private string? _failureLine;

        private CompletionWatcher(
            ScriptManifest manifest,
            IScriptSessionRunner runner,
            LogHubService logs,
            System.Text.RegularExpressions.Regex? pattern,
            System.Text.RegularExpressions.Regex? failurePattern)
        {
            _manifest = manifest;
            _runner = runner;
            _logs = logs;
            _pattern = pattern;
            _failurePattern = failurePattern;
            _logs.EntryLogged += OnEntry;
        }

        /// <summary>A line matched the completion pattern (and none the failure pattern before it).</summary>
        public bool Matched => Volatile.Read(ref _matched) == 1 && FailureLine is null;

        /// <summary>The output line that matched the failure pattern, if one did first.</summary>
        public string? FailureLine => Volatile.Read(ref _failureLine);

        public static CompletionWatcher? TryStart(ScriptManifest manifest, IScriptSessionRunner runner, LogHubService logs)
        {
            var pattern = TryCreate(manifest, manifest.CompletionLogPattern, "完成标志", logs);
            var failurePattern = TryCreate(manifest, manifest.FailureLogPattern, "失败标志", logs);
            return pattern is null && failurePattern is null
                ? null
                : new CompletionWatcher(manifest, runner, logs, pattern, failurePattern);
        }

        private static System.Text.RegularExpressions.Regex? TryCreate(ScriptManifest manifest, string? pattern, string label, LogHubService logs)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return null;
            try
            {
                return new System.Text.RegularExpressions.Regex(
                    pattern,
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                logs.LogWarning(manifest.Id, $"{label}「{pattern}」不是有效的正则表达式：{ex.Message}", "调度器");
                return null;
            }
        }

        private static bool IsMatch(System.Text.RegularExpressions.Regex? pattern, string line)
        {
            if (pattern is null) return false;
            try { return pattern.IsMatch(line); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
        }

        private void OnEntry(LogEntry entry)
        {
            if (Volatile.Read(ref _matched) == 1 || entry.Level is not (LogLevelKind.StdOut or LogLevelKind.StdErr) ||
                !string.Equals(entry.ScriptId, _manifest.Id, StringComparison.OrdinalIgnoreCase))
                return;

            var failed = IsMatch(_failurePattern, entry.Message);
            if (!failed && !IsMatch(_pattern, entry.Message)) return;
            if (Interlocked.Exchange(ref _matched, 1) == 1) return;
            if (failed)
            {
                Volatile.Write(ref _failureLine, entry.Message.Trim());
                if (_manifest.QueueWaitForExitOnFailure) return;
            }

            _logs.LogInfo(_manifest.Id, failed
                ? "检测到失败标志，脚本不会执行任何任务，正在结束脚本..."
                : "检测到完成标志，所有到期任务已执行完毕，正在结束脚本...", "调度器");
            _ = Task.Run(async () =>
            {
                try { await _runner.StopAsync(_manifest.Id).ConfigureAwait(false); }
                catch (Exception ex) { _logs.LogWarning(_manifest.Id, $"结束脚本失败: {ex.Message}", "调度器"); }
            });
        }

        public void Dispose() => _logs.EntryLogged -= OnEntry;
    }

    private RunMonitor? StartMonitor(ScriptManifest manifest, ExecutionSessionMode mode, string? argumentsOverride)
    {
        if (_paths is null || _reportOptions?.Invoke() is not { } options) return null;

        // Another run of the same project is refused by the runner; do not let it write a report.
        if (IsRunning(manifest.Id)) return null;

        try
        {
            var launch = _paths.ResolveLaunch(manifest, argumentsOverride);
            var command = $"\"{launch.ExecutablePath}\" {launch.Arguments}".TrimEnd();
            var dir = RunMonitor.NewReportDirectory(_paths, manifest.Id, DateTimeOffset.Now);
            return new RunMonitor(manifest, mode, command, dir, options, _logs);
        }
        catch (Exception ex)
        {
            _logs.LogWarning(manifest.Id, $"无法开始记录运行报告: {ex.Message}", RunMonitor.LogSource);
            return null;
        }
    }

    private ScriptRunResult FinishMonitor(RunMonitor monitor, ScriptManifest manifest, ScriptRunResult result)
    {
        try
        {
            var path = monitor.Finish(result);
            var issues = monitor.Issues;
            var summary = issues.Count == 0 ? "未发现问题" : $"发现 {issues.Count} 个问题";
            _logs.LogInfo(manifest.Id, $"运行报告（{summary}）: {path}", RunMonitor.LogSource);
            RunMonitor.PruneOldReports(_paths!, manifest.Id, _reportOptions?.Invoke()?.KeepReports ?? 20);
            RunMonitor.DeleteExpiredReports(_paths!);
            return result with { ReportPath = path, IssueCount = issues.Count };
        }
        catch (Exception ex)
        {
            _logs.LogWarning(manifest.Id, $"生成运行报告失败: {ex.Message}", RunMonitor.LogSource);
            return result;
        }
        finally
        {
            monitor.Dispose();
        }
    }

    public async Task StopAsync(string scriptId, CancellationToken cancellationToken = default)
    {
        foreach (var runner in _runners.Values)
        {
            if (runner.IsRunning(scriptId))
            {
                await runner.StopAsync(scriptId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var runner in _runners.Values)
        {
            await runner.StopAllAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
