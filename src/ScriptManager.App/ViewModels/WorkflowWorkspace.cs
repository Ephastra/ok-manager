using System.Collections.ObjectModel;
using Avalonia.Threading;
using ScriptManager.Core.Workflows;
using ScriptManager.Win32;

namespace ScriptManager.App.ViewModels;

public sealed class WorkflowWorkspace : ViewModelBase
{
    private readonly WorkflowStore _store;
    private readonly WorkflowScheduler? _scheduler;
    private readonly WorkflowEngine _engine;
    private readonly Func<WorkflowBlock,CancellationToken,Task<WorkflowResult>> _execute;
    private static bool IsTerminal(WorkflowBlock block) => block.Kind is WorkflowBlockKind.Exit or WorkflowBlockKind.Shutdown
        or WorkflowBlockKind.Restart or WorkflowBlockKind.Sleep or WorkflowBlockKind.Hibernate;
    private readonly SchedulingViewModel _settings;
    private readonly Func<bool> _busy;
    private readonly Action<string> _log;
    private readonly Dictionary<string, CancellationTokenSource> _runs = [];
    private readonly Dictionary<string, string> _status = [];
    private readonly Dictionary<(string, string), string> _steps = [];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    public ObservableCollection<WorkflowPlan> Plans { get; } = [];
    public ScriptsViewModel Scripts { get; }
    public event Action? Updated;
    internal Func<Task>? ReleaseSession { get; init; }
    private bool _releasing;
    public bool IsBusy => _releasing || _runs.Count != 0;
    public bool IsRunning(string id) => _runs.ContainsKey(id);
    public string Status(string id) => _status.GetValueOrDefault(id, "");
    public string BlockStatus(string id, string block) => _steps.GetValueOrDefault((id, block), "");
    public bool AutoStartWithWindows { get => _settings.AutoStartWithWindows; set => _settings.AutoStartWithWindows = value; }

    internal WorkflowWorkspace(string root, ScriptsViewModel scripts, SchedulingViewModel settings, int resetHour,
        Func<bool> busy, Action<string> log, Func<WorkflowBlock,CancellationToken,Task<WorkflowResult>> execute)
    {
        Scripts = scripts;
        _settings = settings;
        _busy = busy;
        _log = log;
        _store = new(Path.Combine(root, "workflows"));
        _execute = execute;
        _engine = new((block, token) => IsTerminal(block)
            ? Task.FromResult(WorkflowResult.Fail("电源和退出操作只允许放在主计划末尾。"))
            : Dispatcher.UIThread.InvokeAsync(() => execute(block, token)));
        _saveTimer.Tick += (_, _) => Flush();
        try
        {
            var plans = _store.Load();
            _scheduler = new(_store, resetHour);
            foreach (var plan in plans)
            {
                // Only the trigger displayed by the single-choice editor may fire.
                plan.Triggers = plan.Triggers.Where(t => t.Enabled && t.Kind is not (WorkflowTriggerKind.Manual or WorkflowTriggerKind.WindowsLogin)).Take(1).ToList();
                if (plan.Triggers.FirstOrDefault() is { } trigger && trigger.Kind is WorkflowTriggerKind.AppStart or WorkflowTriggerKind.FirstStartOfDay)
                {
                    if (plan.OncePerDay) trigger.Kind = WorkflowTriggerKind.FirstStartOfDay;
                    plan.OncePerDay = false;
                }
                plan.EnsureGroups();
                ApplyStepDefaults(plan.Blocks);
                Plans.Add(plan);
            }
        }
        catch (Exception e) { log($"计划读取失败，已暂停自动保存：{e.Message}"); }
    }

    // Older editors persisted false even when the failure setting was untouched.
    // Never reactivate previously disabled actions during an upgrade.
    private static void ApplyStepDefaults(IEnumerable<WorkflowBlock> steps)
    {
        foreach (var step in steps)
        {
            step.ContinueOnError = true;
            ApplyStepDefaults(step.Children);
        }
    }

    public void Save()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    internal void Flush()
    {
        if (!_saveTimer.IsEnabled) return;
        _saveTimer.Stop();
        if (_scheduler is null) { _log("计划文件异常，未覆盖原文件。"); return; }
        try { _store.Save(Plans); }
        catch (Exception e) { _log($"计划保存失败：{e.Message}"); }
    }

    internal void Poll()
    {
        if (_scheduler is null || _busy()) return;
        try
        {
            foreach (var plan in _scheduler.TakeDue(Plans, DateTime.Now, SystemIdleService.GetIdleTime()))
                _ = StartAsync(plan, null, true);
        }
        catch (Exception e) { _log($"自动触发检查失败：{e.Message}"); }
    }

    public void Stop(string id) => _runs.GetValueOrDefault(id)?.Cancel();
    internal void StopAll()
    {
        Flush();
        foreach (var run in _runs.Values.ToArray()) run.Cancel();
    }

    public Task RunAsync(WorkflowPlan plan, WorkflowBlock? only = null) => StartAsync(plan, only, false);

    private async Task StartAsync(WorkflowPlan plan, WorkflowBlock? only, bool automatic)
    {
        var id = plan.Id;
        using var cts = new CancellationTokenSource();
        if (_busy() || _releasing || !_runs.TryAdd(id, cts))
        {
            if (automatic) _scheduler?.Complete(id, false, DateTime.Now);
            _log($"{plan.Name}：已有任务运行，本次未启动。");
            return;
        }
        var result = WorkflowResult.Fail("未执行");
        try
        {
            Flush();
            foreach (var key in _steps.Keys.Where(k => k.Item1 == id).ToList()) _steps.Remove(key);
            _status[id] = "运行中";
            Updated?.Invoke();
            var root = only is null ? plan : new WorkflowPlan { Id = id, Name = plan.Name, Blocks = [only] };
            WorkflowBlock? terminal = null;
            if (only is null && root.Blocks.LastOrDefault(b => b.Enabled) is { } last && IsTerminal(last))
            {
                terminal = last.Duplicate();
                root = new WorkflowPlan { Id = id, Name = plan.Name, Blocks = plan.Blocks.Where(b => b != last).ToList() };
            }
            var progress = new Progress<WorkflowProgress>(p =>
            {
                if (_runs.TryGetValue(id, out var current) && current != cts) return;
                _steps[(id, p.BlockId)] = Label(p.Status);
                Updated?.Invoke();
            });
            _log($"{plan.Name}：{(automatic ? "自动" : "手动")}执行");
            result = await _engine.RunAsync(root, Plans, progress, cts.Token);
            if (terminal != null && result.Success && !cts.IsCancellationRequested)
                result = _runs.Count == 1 ? await _execute(terminal, cts.Token)
                    : WorkflowResult.Fail("还有其他计划运行，已跳过结束操作。");
        }
        catch (Exception e) { result = WorkflowResult.Fail(e.Message); }
        finally
        {
            _runs.Remove(id);
            if (_runs.Count == 0 && ReleaseSession != null)
            {
                _releasing = true;
                try { await ReleaseSession(); }
                catch (Exception e) { _log($"释放子会话失败：{e.Message}"); }
                finally { _releasing = false; }
            }
            if (automatic)
            {
                try { _scheduler?.Complete(id, result.Success, DateTime.Now); }
                catch (Exception e) { _log($"保存执行记录失败：{e.Message}"); }
            }
            _status[id] = $"{Label(result.Status)} {result.Message}".Trim();
            _log($"{plan.Name}：{_status[id]}");
            Updated?.Invoke();
        }
    }

    private static string Label(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Waiting => "等待中", WorkflowStatus.Running => "运行中", WorkflowStatus.Retrying => "重试中",
        WorkflowStatus.Succeeded => "已完成", WorkflowStatus.Failed => "失败", WorkflowStatus.TimedOut => "超时",
        WorkflowStatus.Cancelled => "已取消", _ => "已跳过"
    };
}
