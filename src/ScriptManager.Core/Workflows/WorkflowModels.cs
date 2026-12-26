namespace ScriptManager.Core.Workflows;

public enum WorkflowTriggerKind { Manual, WindowsLogin, AppStart, Daily, Idle, FirstStartOfDay }
public enum WorkflowBlockKind { Project, Delay, Parallel, CallPlan, Notify, Exit, Shutdown, Sleep, Hibernate, Restart, WaitUntil }
public enum WorkflowStatus { Waiting, Running, Retrying, Succeeded, Failed, TimedOut, Cancelled, Skipped }

public sealed class WorkflowPlan
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public WorkflowPlan ExcludeCompleted(ISet<string> completed)
    {
        var copy = (WorkflowPlan)MemberwiseClone();
        copy.Blocks = Blocks.ConvertAll(b => b.Copy(false));
        void Filter(List<WorkflowBlock> steps)
        {
            foreach (var b in steps)
            {
                if (b.Kind == WorkflowBlockKind.Project && completed.Contains(b.ScriptId)) b.Enabled = false;
                if (b.Children.Count > 0) Filter(b.Children);
            }
        }
        Filter(copy.Blocks);
        return copy;
    }

    public string? LastLegacyRunDay { get; set; }
    public bool SkipCompleted { get; set; }
    public bool IsDefault { get; set; }
    public bool OncePerDay { get; set; }

    public static WorkflowPlan? ResolveRequest(IEnumerable<WorkflowPlan> plans, string? name, out string error)
    {
        var matches = plans.Where(p => name is null ? p.IsDefault : !string.IsNullOrWhiteSpace(name) &&
            string.Equals(p.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        error = matches.Length switch
        {
            0 => name is null ? "请在任务计划列表右键设置默认计划。" : $"未找到计划：{name}",
            1 => "",
            _ => name is null ? "存在多个默认计划，请重新指定。" : $"计划名称不唯一：{name}，请先重命名。"
        };
        return matches.Length == 1 ? matches[0] : null;
    }
    public List<WorkflowTrigger> Triggers { get; set; } = [];
    public List<WorkflowBlock> Blocks { get; set; } = [];

    // A null destination means a new group at the indicated plan position.
    public bool MoveTask(WorkflowBlock source, WorkflowBlock task, WorkflowBlock? destination, int index)
    {
        if (!Blocks.Contains(source) || source.Kind != WorkflowBlockKind.Parallel || index < 0) return false;
        int from = source.Children.IndexOf(task);
        if (from < 0) return false;
        if (destination == null)
        {
            int end = Blocks.FindIndex(b => b.Kind is WorkflowBlockKind.Exit or WorkflowBlockKind.Shutdown
                or WorkflowBlockKind.Restart or WorkflowBlockKind.Sleep or WorkflowBlockKind.Hibernate);
            if (index > (end < 0 ? Blocks.Count : end)) return false;
            destination = new WorkflowBlock { Kind = WorkflowBlockKind.Parallel };
            Blocks.Insert(index, destination);
            index = 0;
        }
        else if (!Blocks.Contains(destination) || destination.Kind != WorkflowBlockKind.Parallel || index > destination.Children.Count) return false;
        if (destination == source && from < index) index--;
        if (destination == source && from == index) return false;
        source.Children.RemoveAt(from);
        destination.Children.Insert(index, task);
        return true;
    }

    // Upgrade flat rows once. A group owns its instances, even when empty.
    public void EnsureGroups()
    {
        var rows = new List<WorkflowBlock>();
        WorkflowBlock? previous = null;
        for (int i = 0; i < Blocks.Count; i++)
        {
            var step = Blocks[i];
            var joins = step.WithPrevious && step.CanJoin(previous);
            var leads = i + 1 < Blocks.Count && Blocks[i + 1].WithPrevious && Blocks[i + 1].CanJoin(step);
            if (step.Kind != WorkflowBlockKind.Project && !joins && !leads) rows.Add(step);
            else
            {
                if (!joins)
                    rows.Add(new WorkflowBlock { Kind = WorkflowBlockKind.Parallel });
                rows[^1].Children.Add(step);
            }
            step.WithPrevious = false;
            previous = step;
        }
        Blocks = rows;
    }

    /// <summary>Independent copy with fresh IDs, disabled to prevent duplicate automatic runs.</summary>
    public WorkflowPlan Duplicate() => new()
    {
        Name = Name, Enabled = false, OncePerDay = OncePerDay, SkipCompleted = SkipCompleted,
        Triggers = Triggers.Select(t => t.Duplicate()).ToList(),
        Blocks = Blocks.Select(b => b.Duplicate()).ToList()
    };
}

public sealed class WorkflowTrigger
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public WorkflowTriggerKind Kind { get; set; }
    public bool Enabled { get; set; } = true;
    public string Time { get; set; } = "08:00";
    public List<DayOfWeek> Days { get; set; } = [.. Enum.GetValues<DayOfWeek>()];
    public string? LastFiredSlot { get; set; }
    public int StartDelayMinutes { get; set; }
    public int IdleMinutes { get; set; } = 15;
    public WorkflowTrigger Duplicate()
    {
        var copy = (WorkflowTrigger)MemberwiseClone();
        copy.Days = [.. Days];
        copy.LastFiredSlot = null;
        copy.Id = Guid.NewGuid().ToString("N");
        return copy;
    }
}

public sealed class WorkflowBlock
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public WorkflowBlockKind Kind { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string ScriptId { get; set; } = "";
    public bool FollowCardTask { get; set; }
    public string TaskId { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Location { get; set; } = "childSession";
    public int TimeoutMinutes { get; set; } // 0 = no timeout; per attempt
    public int Retries { get; set; }
    public int RetryDelaySeconds { get; set; }
    public bool ContinueOnError { get; set; } = true;
    public bool WithPrevious { get; set; }
    public bool CanJoin(WorkflowBlock? previous) => previous != null && CanRunTogether(Kind) && CanRunTogether(previous.Kind);
    private static bool CanRunTogether(WorkflowBlockKind kind) => kind is WorkflowBlockKind.Project or WorkflowBlockKind.Delay or WorkflowBlockKind.Notify or WorkflowBlockKind.CallPlan;
    public TimeOnly WaitTime { get; set; } = new(8, 0);
    public int DelaySeconds { get; set; } = 30;
    public string TargetPlanId { get; set; } = "";
    public string Message { get; set; } = "";
    public List<WorkflowBlock> Children { get; set; } = [];

    public WorkflowBlock Duplicate() => Copy(true);
    internal WorkflowBlock Copy(bool freshIds)
    {
        var copy = (WorkflowBlock)MemberwiseClone();
        if (freshIds) copy.Id = Guid.NewGuid().ToString("N");
        copy.Children = Children.Select(child => child.Copy(freshIds)).ToList();
        return copy;
    }
}

public sealed record WorkflowProgress(string PlanId, string BlockId, WorkflowStatus Status,
    int Attempt = 1, string? Message = null);

public sealed record WorkflowResult(WorkflowStatus Status, string? Message = null)
{
    public bool Success => Status == WorkflowStatus.Succeeded;
    public static WorkflowResult Ok() => new(WorkflowStatus.Succeeded);
    public static WorkflowResult Fail(string message) => new(WorkflowStatus.Failed, message);
}
