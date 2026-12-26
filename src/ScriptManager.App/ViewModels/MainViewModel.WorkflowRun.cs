using System.Security.Cryptography;
using System.Text;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Services.RunAdapters;
using ScriptManager.Core.Workflows;

namespace ScriptManager.App.ViewModels;

public partial class MainViewModel
{
    private bool _workflowOwnsSession;

    private async Task ReleaseWorkflowSessionAsync()
    {
        if (!_workflowOwnsSession || _pipeHost.HasRunningScripts) return;
        _workflowOwnsSession = false;
        if (!_disposed && _childController.IsAgentConnected) await DisconnectChildSessionAsync();
    }

    // Called on the UI thread under the engine's project and location leases. Never borrow
    // the queue's CTS or temporarily change the card's account, task or target selection.
    private async Task<WorkflowResult> RunWorkflowProjectAsync(WorkflowBlock block, CancellationToken token)
    {
        const string source = "工作流";
        WorkflowResult Fail(string error)
        {
            _logHub.LogError(string.IsNullOrWhiteSpace(block.ScriptId) ? "system" : block.ScriptId, error, source);
            return WorkflowResult.Fail(error);
        }

        if (token.IsCancellationRequested) return new(WorkflowStatus.Cancelled);
        using var lease = await _runHistoryStore.EnterRunAsync();
        var script = ScriptsVm.Scripts.FirstOrDefault(s => string.Equals(s.Id, block.ScriptId, StringComparison.OrdinalIgnoreCase));
        if (script is null || !script.IsInstalled) return Fail($"项目未安装或已移除：{block.ScriptId}");
        if (!script.CanStart || _coordinator.IsRunning(script.Id)) return Fail($"项目正在运行或不可用：{script.Name}");

        var started = DateTimeOffset.Now;
        var targetName = block.Location;
        var taskName = block.TaskId;
        var account = string.IsNullOrEmpty(block.AccountId) ? null : block.AccountId;
        var failed = false;
        script.RunState = ScriptRunState.Running;
        try
        {
            ScriptRunResult result;
            try
            {
                token.ThrowIfCancellationRequested();
                var target = await ResolveWorkflowTargetAsync(script, block.Location, token);
                targetName = target.ShortDisplayName;
                var option = await ResolveWorkflowTaskAsync(script, block.FollowCardTask ? script.RunTaskStateValue : block.TaskId, account, token);
                token.ThrowIfCancellationRequested();
                taskName = option.Task?.ClassName ?? option.Instance ?? option.March7thTaskId ?? option.Label;
                var manifest = ManifestService.CreateQueueRunManifest(script.Manifest, option.March7thTaskId,
                    selectedOkScriptTask: option.Task is not null, march7thAccount: account);
                BetterGiOneDragonService.PrepareQueueExit(manifest, script.InstallDirectory, option.Instance, _logHub);
                string? arguments = option.Task is { } task
                    ? OkScriptTaskService.AppendTaskArguments(script.Manifest.Arguments, task,
                        headless: target.SessionMode != ExecutionSessionMode.ChildSession)
                    : option.Instance is not { } instance ? null
                    : BetterGiOneDragonService.SupportsProfiles(script.Manifest)
                        ? BetterGiOneDragonService.AppendProfileArgument(manifest.Arguments, instance)
                        : MaaInstanceService.AppendInstanceArgument(manifest.Arguments, instance);

                script.StatusMessage = $"{taskName} · {targetName}";
                _logHub.LogInfo(script.Id, $"开始运行 {script.Name} · {script.StatusMessage}", source);
                if (target.Kind == ExecutionTargetKind.Emulator)
                {
                    result = await RunEmulatorTargetAsync(script, manifest, target.EmulatorInstance!, arguments,
                        "", taskName, new QueueEmulators(_emulatorManager, token), true, () => null, () => null, token);
                }
                else
                {
                    if (target.SessionMode == ExecutionSessionMode.ChildSession &&
                        !await ConfirmMuMuBeforeChildSessionLogonAsync(isAutomatic: true))
                        throw new InvalidOperationException("子会话登录已取消。");
                    token.ThrowIfCancellationRequested();
                    using var prepared = await _runAdapters.PrepareAsync(manifest, script.InstallDirectory,
                        target, arguments, isQueueRun: true, _logHub, token);
                    token.ThrowIfCancellationRequested();
                    if (target.SessionMode == ExecutionSessionMode.ChildSession &&
                        _childController.ConnectionState == ChildSessionConnectionState.Disconnected)
                        _workflowOwnsSession = true;
                    result = await _coordinator.RunAsync(prepared.Manifest, target.SessionMode, prepared.ArgumentsOverride, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                result = new(script.Id, -1, true);
            }
            catch (Exception ex)
            {
                result = new(script.Id, -1, false, ex.Message);
            }

            var ended = DateTimeOffset.Now;
            var status = result.GetHistoryStatus();
            var error = result.ErrorMessage ?? (status == RunHistoryItemStatus.Failed
                ? Loc.Format("Main_ExitCodeFmt", result.ExitCode) : null);
            failed = status == RunHistoryItemStatus.Failed;
            try { await ScriptsVm.RecordReportAsync(script, result.ReportPath); }
            catch (Exception ex) { _logHub.LogWarning(script.Id, $"保存报告路径失败：{ex.Message}", source); }
            await RecordRunHistoryAsync(true, started, ended, result.WasCancelled, [new RunHistoryItem
            {
                ScriptId = script.Id, ScriptName = script.Name, TargetName = targetName, TaskName = taskName,
                March7thAccountKey = March7thQueueArguments.IsUid(account)
                    ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account!)))[..16] : account,
                StartedAt = started, EndedAt = ended, Status = status, ExitCode = result.ExitCode,
                IssueCount = result.IssueCount, ErrorMessage = error, ReportPath = result.ReportPath
            }]);
            script.StatusMessage = error ?? Loc.Get(result.WasCancelled ? "Main_Stopped" : "Main_CompletedExit0");
            if (result.TimedOut || result.WasCancelled || token.IsCancellationRequested)
            {
                _logHub.LogWarning(script.Id, error ?? "运行已取消。", source);
                return new(result.TimedOut ? WorkflowStatus.TimedOut : WorkflowStatus.Cancelled, error);
            }
            if (failed) return Fail(error ?? Loc.Get("Main_ExecFailed"));
            _logHub.LogInfo(script.Id, $"运行完成：{script.Name} · {targetName}", source);
            return WorkflowResult.Ok();
        }
        finally
        {
            script.RunState = failed ? ScriptRunState.Error : ScriptRunState.Idle;
        }
    }

    private async Task<ExecutionTarget> ResolveWorkflowTargetAsync(ScriptItemViewModel script, string location, CancellationToken token)
    {
        if (location == "desktop" && script.SupportsDesktop) return ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop);
        if (location == "childSession" && script.SupportsChildSession) return ExecutionTarget.Desktop(ExecutionSessionMode.ChildSession);
        const string prefix = "emulator:";
        if (script.SupportsEmulator && location?.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            await EmulatorVm.EnsureScannedAsync().WaitAsync(token);
            var key = location[prefix.Length..];
            var emulator = script.EmulatorTargetOptions.FirstOrDefault(e => string.Equals(e.InstanceKey, key, StringComparison.OrdinalIgnoreCase));
            if (emulator is not null) return ExecutionTarget.Emulator(emulator.Info);
        }
        throw new InvalidOperationException($"{script.Name} 不支持该运行位置或实例已失效：{location}");
    }

    private static async Task<QueueTaskOption> ResolveWorkflowTaskAsync(ScriptItemViewModel script,
        string taskId, string? account, CancellationToken token)
    {
        var directory = script.InstallDirectory;
        if (script.ShowMarch7thAccounts)
        {
            var id = string.IsNullOrEmpty(taskId) ? March7thTaskService.DefaultId : taskId;
            if (id != March7thTaskService.DefaultId &&
                !(await March7thTaskService.LoadAsync(directory).WaitAsync(token)).Any(t => t.Id == id))
                throw new InvalidOperationException($"任务已失效：{id}");
            if (account is not null && !March7thQueueArguments.SupportsAccount(id, account))
                throw new InvalidOperationException(Loc.Get("Scripts_AccountTaskUnsupported"));
            if (account is not (null or March7thQueueArguments.Current))
            {
                var status = await March7thTaskService.LoadAccountsAsync(directory).WaitAsync(token)
                    ?? throw new InvalidOperationException(Loc.Get("Scripts_AccountLoadFailed"));
                if (!status.Enabled || !status.Effective) throw new InvalidOperationException(Loc.Get("Scripts_AccountSetup"));
                if (account == March7thQueueArguments.All ? !status.Accounts.Any(a => a.Rotate) : !status.Accounts.Any(a => a.Uid == account))
                    throw new InvalidOperationException(Loc.Get(account == March7thQueueArguments.All ? "Scripts_AccountNoRotation" : "Scripts_AccountMissing"));
            }
            return new(null, id, March7thTaskId: id);
        }
        if (account is not null) throw new InvalidOperationException(Loc.Get("Scripts_AccountTaskUnsupported"));
        var tasks = OkScriptTaskService.FilterQueueTasks(OkScriptTaskService.LoadTasks(directory));
        if (tasks.Count > 0)
        {
            var task = string.IsNullOrEmpty(taskId)
                ? OkScriptTaskService.SelectDefaultTask(tasks, queueArguments: script.Manifest.QueueArguments)
                : tasks.FirstOrDefault(t => t.ClassName == taskId);
            if (task is not null) return new(task, task.ClassName);
        }
        else if (string.IsNullOrEmpty(taskId))
        {
            return MaaInstanceService.SupportsInstances(script.Manifest) && MaaInstanceService.ResolveDefaultInstance(directory) is { } first
                ? QueueTaskOption.CreateInstance(first) : QueueTaskOption.CreateRunProject();
        }
        else if (taskId.StartsWith(QueueTaskOption.InstanceStatePrefix, StringComparison.Ordinal))
        {
            var name = taskId[QueueTaskOption.InstanceStatePrefix.Length..];
            if ((MaaInstanceService.SupportsInstances(script.Manifest) && MaaInstanceService.LoadInstanceNames(directory).Contains(name)) ||
                (BetterGiOneDragonService.SupportsProfiles(script.Manifest) && BetterGiOneDragonService.LoadProfileNames(directory).Contains(name)))
                return QueueTaskOption.CreateInstance(name);
        }
        throw new InvalidOperationException(Loc.Format("Scripts_MissingTask", taskId));
    }
}
