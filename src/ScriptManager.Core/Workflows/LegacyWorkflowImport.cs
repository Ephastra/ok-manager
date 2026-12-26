using ScriptManager.Core.Models;

namespace ScriptManager.Core.Workflows;

/// <summary>Read the original state before the old editor upgrades Times to Groups. Never mutate it.</summary>
public static class LegacyWorkflowImport
{
    public static List<WorkflowPlan> Convert(AppState state)
    {
        var settings = state.Scheduling;
        var scripts = new Dictionary<string, InstalledScriptState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, script) in state.Scripts) scripts[id] = script;
        var plans = new List<WorkflowPlan>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool scheduled = state.QueueStartMode == QueueAutoRunMode.Scheduled;

        void Add(WorkflowPlan plan)
        {
            if (plan.Blocks.Count == 0) return;
            var name = string.IsNullOrWhiteSpace(plan.Name) ? "原任务计划" : plan.Name.Trim();
            plan.Name = name;
            for (int n = 2; !names.Add(plan.Name); n++) plan.Name = $"{name} ({n})";
            plans.Add(plan);
        }

        IEnumerable<WorkflowBlock> Tasks(string id, string? option)
        {
            if (string.IsNullOrWhiteSpace(id)) yield break;
            var card = scripts.GetValueOrDefault(id) ?? new InstalledScriptState();
            foreach (var location in Locations(card))
                yield return new WorkflowBlock
                {
                    Kind = WorkflowBlockKind.Project, ScriptId = id, Location = location,
                    FollowCardTask = option == null, TaskId = option ?? card.QueueTask ?? card.RunTask ?? "",
                    AccountId = card.March7thAccount ?? "", TimeoutMinutes = QueueTimeout.Resolve(card.QueueTimeoutMinutes)
                };
        }

        var manual = new WorkflowPlan { Name = "原执行队列", IsDefault = true, SkipCompleted = settings.Times.Count > 0 };
        var order = state.AddedProjectIds.Count > 0 ? state.AddedProjectIds : scripts.Keys.ToList();
        WorkflowBlock? parallel = null;
        foreach (var id in order.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // An empty task string explicitly queues the default task. Null means not enrolled.
            if (scripts.GetValueOrDefault(id)?.QueueTask is not { } task) continue;
            foreach (var block in Tasks(id, task))
            {
                var environment = block.Location switch
                {
                    "desktop" => QueueEnvironment.MainDesktop,
                    "childSession" => QueueEnvironment.ChildSession,
                    "auto" => QueueEnvironment.All,
                    _ => QueueEnvironment.Emulator
                };
                bool join = settings.ActiveParallelEnvironments.HasFlag(environment);
                if (!join) parallel = null;
                if (parallel == null)
                {
                    var row = Row([block]);
                    manual.Blocks.Add(row);
                    if (join) parallel = row;
                }
                else parallel.Children.Add(block);
            }
        }
        manual.Triggers = settings.Times.Select(t => Daily(t, scheduled, settings.LastFiredSlot)).ToList();
        Add(manual);
        if (manual.Blocks.Count > 0)
        {
            manual.LastLegacyRunDay = state.LastAutoQueueRunLogicalDate;
            switch (state.QueueStartMode)
            {
                case QueueAutoRunMode.ImmediateOnStart:
                    manual.Triggers.Insert(0, new() { Kind = WorkflowTriggerKind.FirstStartOfDay });
                    break;
                case QueueAutoRunMode.After15MinutesIdle:
                    manual.OncePerDay = true;
                    manual.Triggers.Insert(0, new() { Kind = WorkflowTriggerKind.Idle, IdleMinutes = 15 });
                    break;
                case QueueAutoRunMode.After15MinutesOnStart:
                case QueueAutoRunMode.After1HourOnStart:
                    manual.Triggers.Insert(0, new() { Kind = WorkflowTriggerKind.FirstStartOfDay,
                        StartDelayMinutes = state.QueueStartMode == QueueAutoRunMode.After1HourOnStart ? 60 : 15 });
                    break;
            }
        }

        foreach (var group in settings.Groups)
        {
            var enabled = scheduled && group.Enabled;
            if (group.Mode == PlanMode.Timeline)
            {
                // Only rows active on the same weekday and at the same time may share a parallel group.
                foreach (var (time, rows) in Timeline(group.Times))
                {
                    var tasks = rows.SelectMany(t => t.Tasks.Projects).Distinct()
                        .SelectMany(p => Tasks(p.Key, p.Value)).ToList();
                    if (tasks.Count == 0) continue;
                    Add(new WorkflowPlan
                    {
                        Name = $"{group.Name} · {time.Time}", Enabled = group.Enabled, SkipCompleted = group.SkipCompleted,
                        Blocks = [Row(tasks)], Triggers = [Daily(time, enabled)]
                    });
                }
                continue;
            }
            var plan = new WorkflowPlan
            {
                Name = group.Name, Enabled = group.Enabled, SkipCompleted = group.SkipCompleted,
                Triggers = group.Times.Select(t => Daily(t, enabled)).ToList()
            };
            if (group.Mode == PlanMode.Sequence)
            {
                foreach (var step in group.Steps)
                {
                    var tasks = step.Projects.SelectMany(p => Tasks(p.Key, p.Value)).ToList();
                    if (tasks.Count > 0) plan.Blocks.Add(Row(tasks));
                }
            }
            else
            {
                foreach (var id in group.ProjectIds.Distinct(StringComparer.OrdinalIgnoreCase))
                    foreach (var task in Tasks(id, null)) plan.Blocks.Add(Row([task]));
            }
            Add(plan);
        }
        if (plans.Count > 0) plans[0].IsDefault = true;
        return plans;
    }

    private static WorkflowBlock Row(List<WorkflowBlock> projects) =>
        new() { Kind = WorkflowBlockKind.Parallel, Children = projects };

    private static WorkflowTrigger Daily(ScheduledRunTime time, bool enabled, string? last = null) => new()
    {
        Kind = WorkflowTriggerKind.Daily, Time = time.TryGetTimeOfDay()?.ToString(@"hh\:mm") ?? time.Time, Days = [.. time.Days.Distinct()],
        Enabled = enabled && time.ActiveTimeOfDay.HasValue, LastFiredSlot = time.LastFiredSlot ?? last
    };

    private static IEnumerable<string> Locations(InstalledScriptState card)
    {
        var keys = card.SelectedEmulatorInstanceKeys.Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (card.DesktopTargetEnabled == true || keys.Count == 0)
            yield return card.PreferredSessionMode switch
            {
                ExecutionSessionMode.MainDesktop => "desktop",
                ExecutionSessionMode.ChildSession => "childSession",
                _ => "auto"
            };
        foreach (var key in keys) yield return "emulator:" + key;
    }

    private static IEnumerable<(ScheduledRunTime Time, List<ScheduledRunTime> Rows)> Timeline(List<ScheduledRunTime> times)
    {
        foreach (var slot in times.GroupBy(t => (t.Time, t.Enabled)))
        {
            var rows = slot.ToList();
            foreach (var daySet in Enum.GetValues<DayOfWeek>().GroupBy(day =>
                         string.Join(',', rows.Select((t, i) => t.Days.Contains(day) ? i : -1))))
            {
                var active = rows.Where(t => t.Days.Contains(daySet.First())).ToList();
                if (active.Count == 0) continue;
                var time = active[0].Clone();
                time.Days = daySet.ToList();
                time.LastFiredSlot = active.Select(t => t.LastFiredSlot).Max();
                yield return (time, active);
            }
        }
    }
}
