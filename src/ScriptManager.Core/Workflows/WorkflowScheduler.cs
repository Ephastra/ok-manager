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
    private DateTime? _started;
    private bool _firstPoll = true;

    public List<WorkflowPlan> TakeDue(IEnumerable<WorkflowPlan> plans, DateTime now, TimeSpan idle, IEnumerable<WorkflowPlan>? requested = null, bool dailyOnly = false)
    {
        lock (_gate)
        {
            _started ??= now;
            var commands = requested?.ToHashSet() ?? [];
            var today = DateOnly.FromDateTime(now);
            var logicalDay = DailyResetSchedule.GetLogicalDate(now, resetHour);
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
                    if (!trigger.Enabled || (dailyOnly && trigger.Kind != WorkflowTriggerKind.Daily)) continue;
                    switch (trigger.Kind)
                    {
                        case WorkflowTriggerKind.FirstStartOfDay when _firstPoll || trigger.StartDelayMinutes > 0:
                            if (trigger.StartDelayMinutes > 0 && !commands.Contains(plan) &&
                                (now - _started.Value).TotalMinutes < trigger.StartDelayMinutes) break;
                            if (!_firstPoll && DailyResetSchedule.GetLogicalDate(_started.Value, resetHour) != DailyResetSchedule.GetLogicalDate(now, resetHour)) break;
                            var day = logicalDay;
                            var startupKey = "first-start:" + plan.Id;
                            if (history.GetValueOrDefault(startupKey) == day || plan.LastLegacyRunDay == day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) break;
                            if (history == _history) history = new(_history);
                            history[startupKey] = day;
                            fired = true;
                            break;
                        case WorkflowTriggerKind.AppStart:
                            fired |= _firstPoll;
                            break;
                        case WorkflowTriggerKind.Daily when trigger.Time == minute && trigger.Days.Contains(now.DayOfWeek):
                            if (trigger.LastFiredSlot == ScheduledRunPlanner.FormatSlot(now)) break;
                            var key = $"daily:{plan.Id}:{minute}";
                            if (history.GetValueOrDefault(key) == today) break;
                            if (history == _history) history = new(_history);
                            history[key] = today;
                            fired = true;
                            break;
                        case WorkflowTriggerKind.Idle when trigger.IdleMinutes > 0 && idle.TotalMinutes >= trigger.IdleMinutes:
                            if (plan.LastLegacyRunDay == DailyResetSchedule.GetLogicalDate(now, resetHour).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) break;
                            var edge = (plan.Id, trigger.Id);
                            idleNow.Add(edge);
                            fired |= !_idle.Contains(edge);
                            break;
                    }
                }
                if (fired && !_running.Contains(plan.Id) &&
                    (!plan.OncePerDay || history.GetValueOrDefault("success:" + plan.Id) != logicalDay))
                    due.Add(plan);
            }
            if (history != _history)
            {
                store.SaveHistory(history);
                _history = history;
            }
            if (!dailyOnly)
            {
                _firstPoll = false;
                _idle.Clear();
                _idle.UnionWith(idleNow);
            }
            return commands.Concat(due).Where(plan => _running.Add(plan.Id)).ToList();
        }
    }

    public void Complete(string planId, bool success, DateTime now)
    {
        lock (_gate)
        {
            if (!_running.Remove(planId) || !success) return;
            _history["success:" + planId] = DailyResetSchedule.GetLogicalDate(now, resetHour);
            store.SaveHistory(_history);
        }
    }
}
