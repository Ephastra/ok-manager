using System.Collections.ObjectModel;
using Avalonia.Threading;
using ScriptManager.Core.Workflows;
using ScriptManager.Win32;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("ScriptManager.Tests")]

namespace ScriptManager.App.ViewModels;

public sealed class WorkflowWorkspace : ViewModelBase
{
    private readonly WorkflowStore _store;
    private readonly WorkflowScheduler? _scheduler;
    private readonly WorkflowEngine _engine;
    private readonly Func<WorkflowBlock,CancellationToken,Task<WorkflowResult>> _execute;
    private static bool IsTerminal(WorkflowBlock block) => block.Kind is WorkflowBlockKind.Exit or WorkflowBlockKind.Shutdown
        or WorkflowBlockKind.Restart or WorkflowBlockKind.Sleep or WorkflowBlockKind.Hibernate;
    private readonly Func<bool> _busy;
    private readonly Action<string> _log;
    private readonly Dictionary<string, CancellationTokenSource> _runs = [];
    private readonly Dictionary<string, string> _status = [];
    private readonly Dictionary<(string, string), string> _steps = [];
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    public ObservableCollection<WorkflowPlan> Plans { get; } = [];
    public ScriptsViewModel Scripts { get; }
    public event Action? Updated;
    internal Func<HashSet<string>>? CompletedProjects { get; init; }
    internal Func<Task>? ReleaseSession { get; init; }
    private readonly bool _keepAwake;
    internal Func<DateTime> LocalNow { get; init; } = () => DateTime.Now;
    private readonly Queue<DateTime> _pendingMinutes = new();
    private bool _releasing;
    public bool IsBusy => _releasing || _runs.Count != 0;
    public bool IsRunning(string id) => _runs.ContainsKey(id);
    public string Status(string id) => _status.GetValueOrDefault(id, "");
    public string BlockStatus(string id, string block) => _steps.GetValueOrDefault((id, block), "");

    internal WorkflowWorkspace(string root, ScriptsViewModel scripts, int resetHour,
        Func<bool> busy, Action<string> log, Func<WorkflowBlock,CancellationToken,Task<WorkflowResult>> execute, ScriptManager.Core.Models.AppState state)
    {
        Scripts = scripts;
        _keepAwake = state.Scheduling.KeepAwakeWhileRunning;
        _wakeLead = Math.Clamp(state.Scheduling.WakeLeadMinutes, 0, 60);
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
            var plans = _store.LoadOrImport(state, Path.Combine(root, "state.json"));
            _scheduler = new(_store, resetHour);
            foreach (var plan in plans)
            {
                // Preserve multiple daily slots imported from previous versions.
                plan.Triggers = plan.Triggers.Where(t => t.Kind is not (WorkflowTriggerKind.Manual or WorkflowTriggerKind.WindowsLogin)).ToList();
                if (plan.Triggers.FirstOrDefault(t => t.Enabled) is { } trigger && trigger.Kind is WorkflowTriggerKind.AppStart or WorkflowTriggerKind.FirstStartOfDay)
                {
                    if (plan.OncePerDay) trigger.Kind = WorkflowTriggerKind.FirstStartOfDay;
                    plan.OncePerDay = false;
                }
                plan.EnsureGroups();
                ApplyStepDefaults(plan.Blocks);
                Plans.Add(plan);
            }
            if (Plans.Count > 0 && Plans.Count(p => p.IsDefault) != 1)
                SetDefault(Plans[0]);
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

    public void SetDefault(WorkflowPlan? selected)
    {
        selected ??= Plans.FirstOrDefault();
        foreach (var plan in Plans) plan.IsDefault = plan == selected;
        Save(); Flush();
    }

    private KeepAwakeHold? _preRunKeepAwake;
    private readonly int _wakeLead;
    internal IEnumerable<ScriptManager.Core.Models.ScheduledRunTime> DailySlots() => Plans.Where(p => p.Enabled)
        .SelectMany(p => p.Triggers).Where(t => t.Enabled && t.Kind == WorkflowTriggerKind.Daily)
        .Select(t => new ScriptManager.Core.Models.ScheduledRunTime { Time = t.Time, Days = [.. t.Days] });

    private bool _deferred;
    private readonly HashSet<WorkflowPlan> _startupRequests = [];
    internal void DeferFirstPoll() => _deferred = true;
    internal void BeginPolling()
    {
        _deferred = false;
        Poll();
    }

    internal void RunRequested(string? name)
    {
        var plan = WorkflowPlan.ResolveRequest(Plans, name, out var error);
        if (plan == null) { _log(error); return; }
        if (IsRunning(plan.Id)) { _log($"{plan.Name}：计划正在运行。"); return; }
        _startupRequests.Add(plan);
        if (!_deferred) Poll();
    }

    internal void Poll()
    {
        if (_deferred || _scheduler is null || _busy()) return;
        var now = LocalNow();
        if (_releasing)
        {
            // Do not consume trigger history until the previous child session is gone.
            var minute = now.Date.AddHours(now.Hour).AddMinutes(now.Minute);
            if (_pendingMinutes.Count == 0 || _pendingMinutes.Last() != minute) _pendingMinutes.Enqueue(minute);
            return;
        }
        while (_pendingMinutes.TryDequeue(out var missed))
        {
            if (missed.Date == now.Date && missed.Hour == now.Hour && missed.Minute == now.Minute) continue;
            Dispatch(missed, TimeSpan.Zero, [], dailyOnly: true);
            if (_releasing) return;
        }
        if (_keepAwake && ScriptManager.Core.Services.ScheduledRunPlanner.IsAwaitingRun(
                ScriptManager.Core.Services.ScheduledRunPlanner.NextRun(DailySlots(), now), now, TimeSpan.FromMinutes(_wakeLead + 1)))
            _preRunKeepAwake ??= new KeepAwakeHold("workflow:waiting", keepDisplayOn: false);
        else
        {
            _preRunKeepAwake?.Dispose();
            _preRunKeepAwake = null;
        }
        var requested = _startupRequests.ToArray();
        _startupRequests.Clear();
        Dispatch(now, SystemIdleService.GetIdleTime(), requested);
    }

    private void Dispatch(DateTime now, TimeSpan idle, WorkflowPlan[] requested, bool dailyOnly = false)
    {
        List<WorkflowPlan> batch;
        try { batch = _scheduler!.TakeDue(Plans, now, idle, requested, dailyOnly); }
        catch (Exception e)
        {
            _log($"自动触发检查失败：{e.Message}");
            foreach (var plan in requested) _ = RunAsync(plan);
            return;
        }
        for (int i = 0; i < batch.Count; i++)
            _ = StartAsync(batch[i], null, true, requested.Contains(batch[i]), i == batch.Count - 1);
    }
    public void Stop(string id) => _runs.GetValueOrDefault(id)?.Cancel();
    internal void StopAll()
    {
        Flush();
        _preRunKeepAwake?.Dispose();
        _preRunKeepAwake = null;
        foreach (var run in _runs.Values.ToArray()) run.Cancel();
    }

    public Task RunAsync(WorkflowPlan plan, WorkflowBlock? only = null) => StartAsync(plan, only, false);

    private async Task StartAsync(WorkflowPlan plan, WorkflowBlock? only, bool automatic, bool explicitRequest = false, bool lastInBatch = true)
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
            using var awake = _keepAwake ? new KeepAwakeHold("workflow", keepDisplayOn: false) : null;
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
            if (automatic && !explicitRequest && plan.SkipCompleted && CompletedProjects != null)
                root = root.ExcludeCompleted(CompletedProjects());
            var progress = new Progress<WorkflowProgress>(p =>
            {
                if (_runs.TryGetValue(id, out var current) && current != cts) return;
                _steps[(id, p.BlockId)] = Label(p.Status);
                Updated?.Invoke();
            });
            _log($"{plan.Name}：{(automatic && !explicitRequest ? "自动" : "手动")}执行");
            result = await _engine.RunAsync(root, Plans, progress, cts.Token);
            if (terminal != null && result.Success && !cts.IsCancellationRequested)
                result = _runs.Count == 1 ? await _execute(terminal, cts.Token)
                    : WorkflowResult.Fail("还有其他计划运行，已跳过结束操作。");
        }
        catch (Exception e) { result = WorkflowResult.Fail(e.Message); }
        finally
        {
            _runs.Remove(id);
            var repoll = false;
            if (lastInBatch && _runs.Count == 0 && ReleaseSession != null)
            {
                _releasing = true;
                try
                {
                    var release = ReleaseSession();
                    repoll = !release.IsCompleted;
                    await release;
                }
                catch (Exception e) { _log($"释放子会话失败：{e.Message}"); }
                finally { _releasing = false; }
            }
            if (automatic)
            {
                try { _scheduler?.Complete(id, result.Success, LocalNow()); }
                catch (Exception e) { _log($"保存执行记录失败：{e.Message}"); }
            }
            _status[id] = $"{Label(result.Status)} {result.Message}".Trim();
            _log($"{plan.Name}：{_status[id]}");
            Updated?.Invoke();
            if (repoll || _pendingMinutes.Count > 0) Poll();
        }
    }

    private static string Label(WorkflowStatus status) => status switch
    {
        WorkflowStatus.Waiting => "等待中", WorkflowStatus.Running => "运行中", WorkflowStatus.Retrying => "重试中",
        WorkflowStatus.Succeeded => "已完成", WorkflowStatus.Failed => "失败", WorkflowStatus.TimedOut => "超时",
        WorkflowStatus.Cancelled => "已取消", _ => "已跳过"
    };
}
