using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>Plans triggered in the same local minute share a queue and cancellation token.</summary>
public sealed record ScheduledBatch(DateTime Slot, IReadOnlyList<ScheduleGroup> Groups)
{
    public string Names => string.Join(" · ", Groups.Select(g => g.Name).Distinct());

    public IReadOnlyList<PlanFlow> BuildFlows(Func<string, bool> completedToday, Func<string, bool> available)
    {
        var flows = new List<PlanFlow>();
        var claimed = new HashSet<PlannedProject>();
        // For identical timeline tasks, an unconditional run must win over a conditional one.
        foreach (var plan in Groups.OrderBy(g => g.SkipCompleted))
        {
            var rows = new List<IReadOnlyList<PlannedProject>>();
            IEnumerable<PlanTasks> steps = plan.Mode switch
            {
                PlanMode.Sequence => plan.Steps,
                PlanMode.Timeline => plan.ActiveTimes().Where(t => t.ActiveTimeOfDay == Slot.TimeOfDay && t.Days.Contains(Slot.DayOfWeek)
                    && t.LastFiredSlot != ScheduledRunPlanner.FormatSlot(Slot))
                    .Select(t => t.Tasks),
                _ => plan.ProjectIds.Select(id => new PlanTasks { Projects = { [id] = null } })
            };
            var simultaneous = new List<PlannedProject>();
            foreach (var step in steps)
            {
                var row = new List<PlannedProject>();
                foreach (var (id, option) in step.Projects)
                {
                    if (!available(id) || (plan.SkipCompleted && completedToday(id))) continue;
                    if (plan.Mode == PlanMode.Timeline)
                    {
                        var task = new PlannedProject(id, option);
                        if (claimed.Add(task)) simultaneous.Add(task);
                    }
                    else row.Add(new(id, option));
                }
                if (row.Count > 0) rows.Add(row);
            }
            if (simultaneous.Count > 0) rows.Add(simultaneous);
            if (rows.Count > 0) flows.Add(new(plan.Name, rows, plan.SkipCompleted));
        }
        return flows;
    }

    public HashSet<string> SelectProjects(Func<string, bool> completedToday) =>
        BuildFlows(completedToday, _ => true).SelectMany(flow => flow.Projects)
            .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void MarkFired()
    {
        foreach (var time in Groups.SelectMany(g => g.ActiveTimes()).Where(t => t.ActiveTimeOfDay == Slot.TimeOfDay))
            time.LastFiredSlot = ScheduledRunPlanner.FormatSlot(Slot);
    }
}

public static class GroupSchedulePlanner
{
    public static ScheduledBatch? FindDue(SchedulingSettings settings, DateTime now)
    {
        // Ticks may arrive seconds late. Never replay an earlier minute after launch or resume.
        var slot = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind);
        var due = settings.Groups.Where(plan => plan.ActiveTimes().Any(t =>
            t.ActiveTimeOfDay == slot.TimeOfDay && t.Days.Contains(slot.DayOfWeek) &&
            t.LastFiredSlot != ScheduledRunPlanner.FormatSlot(slot))).ToList();
        return due.Count == 0 ? null : new ScheduledBatch(slot, due);
    }

    public static bool IsFinalSlot(SchedulingSettings settings, DateTime slot) =>
        !settings.ActiveTimes().Any(t => ScheduledRunPlanner.Occurrences(t, slot, slot.Date.AddDays(1).AddTicks(-1)).Any());

    public static bool AllowPower(AppState state, DateTime? slot, DateTime now)
    {
        if (state.QueueStartMode != QueueAutoRunMode.Scheduled) return slot is null;
        var settings = state.Scheduling;
        var times = settings.ActiveTimes().ToList();
        if (slot is not { } fired)
            return !times.Any(t => t.Days.Contains(now.DayOfWeek) && t.TryGetTimeOfDay() is not null);
        // The triggering time may have been disabled or moved while a project was running.
        return fired.Date == now.Date && times.Any(t => t.Days.Contains(fired.DayOfWeek) &&
            t.ActiveTimeOfDay == fired.TimeOfDay) && IsFinalSlot(settings, fired);
    }

    public static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, DateOnly day, AppState state)
    {
        var completed = SuccessfulProjects(history, day, state.DailyResetHour);
        if (state.ClearedProgressAt is { } cleared &&
            DailyResetSchedule.GetLogicalDate(cleared, state.DailyResetHour) == day)
            completed.UnionWith(state.ClearedSuccessfulProjects);
        return completed;
    }

    public static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, DateOnly day, int resetHour)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in history.Where(e => e.IsQueueRun))
        foreach (var result in QueueAttempt.Results(entry.Items))
        {
            var start = result.StartedAt == default ? entry.StartedAt : result.StartedAt;
            if (result.Status == RunHistoryItemStatus.Succeeded &&
                DailyResetSchedule.GetLogicalDate(start, resetHour) == day)
                completed.Add(result.ScriptId);
        }
        return completed;
    }
}
