using ScriptManager.Core.Services;
using System.Globalization;

namespace ScriptManager.Core.Workflows;

/// <summary>One instance per application launch. Poll with all plans and local time.</summary>
public sealed class WorkflowScheduler(WorkflowStore store, int resetHour = DailyResetSchedule.DefaultResetHour)
{
    private readonly object _gate = new();
    private Dictionary<string, DateOnly> _history = store.LoadHistory();
    private readonly HashSet<string> _running = [];
    private readonly HashSet<(string Plan, string Trigger)> _idle = [];
    private bool _firstPoll = true;

    public List<WorkflowPlan> TakeDue(IEnumerable<WorkflowPlan> plans, DateTime now, TimeSpan idle)
    {
        lock (_gate)
        {
            var today = DateOnly.FromDateTime(now);
            var minute = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            var history = _history;
            var due = new List<WorkflowPlan>();
            var idleNow = new HashSet<(string, string)>();
            foreach (var plan in plans)
            {
                if (!plan.Enabled) continue;
                bool fired = false;
                // Consume all simultaneous edges, including those suppressed by an active run.
                foreach (var trigger in plan.Triggers)
                {
                    if (!trigger.Enabled) continue;
                    switch (trigger.Kind)
                    {
                        case WorkflowTriggerKind.FirstStartOfDay when _firstPoll:
                            var day = DailyResetSchedule.GetLogicalDate(now, resetHour);
                            var startupKey = "first-start:" + plan.Id;
                            if (history.GetValueOrDefault(startupKey) == day) break;
                            if (history == _history) history = new(_history);
                            history[startupKey] = day;
                            fired = true;
                            break;
                        case WorkflowTriggerKind.AppStart:
                            fired |= _firstPoll;
                            break;
                        case WorkflowTriggerKind.Daily when trigger.Time == minute:
                            var key = $"daily:{plan.Id}:{minute}";
                            if (history.GetValueOrDefault(key) == today) break;
                            if (history == _history) history = new(_history);
                            history[key] = today;
                            fired = true;
                            break;
                        case WorkflowTriggerKind.Idle when trigger.IdleMinutes > 0 && idle.TotalMinutes >= trigger.IdleMinutes:
                            var edge = (plan.Id, trigger.Id);
                            idleNow.Add(edge);
                            fired |= !_idle.Contains(edge);
                            break;
                    }
                }
                if (fired && !_running.Contains(plan.Id) &&
                    (!plan.OncePerDay || history.GetValueOrDefault("success:" + plan.Id) != today))
                    due.Add(plan);
            }
            if (history != _history)
            {
                store.SaveHistory(history);
                _history = history;
            }
            _firstPoll = false;
            _idle.Clear();
            _idle.UnionWith(idleNow);
            return due.Where(plan => _running.Add(plan.Id)).ToList();
        }
    }

    public void Complete(string planId, bool success, DateTime now)
    {
        lock (_gate)
        {
            if (!_running.Remove(planId) || !success) return;
            _history["success:" + planId] = DateOnly.FromDateTime(now);
            store.SaveHistory(_history);
        }
    }
}
