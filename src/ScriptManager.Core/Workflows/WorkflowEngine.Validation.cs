namespace ScriptManager.Core.Workflows;

public sealed partial class WorkflowEngine
{
    // Capture only execution data. This also allows the editor to test a subset of a plan.
    private static string? Prepare(WorkflowPlan root, IEnumerable<WorkflowPlan> allPlans,
        out Dictionary<string, List<WorkflowBlock>> snapshot)
    {
        snapshot = new(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(root.Id)) return "Missing root plan ID";
        var plans = new Dictionary<string, WorkflowPlan>(StringComparer.OrdinalIgnoreCase) { [root.Id] = root };
        foreach (var plan in allPlans)
        {
            if (string.IsNullOrWhiteSpace(plan.Id)) return "Missing plan ID";
            if (StringComparer.OrdinalIgnoreCase.Equals(root.Id, plan.Id)) continue;
            if (!plans.TryAdd(plan.Id, plan)) return $"Duplicate plan ID: {plan.Id}";
        }

        var captured = snapshot;
        var visiting = new HashSet<string>(plans.Comparer);
        return Visit(root.Id);

        string? Visit(string id)
        {
            if (captured.ContainsKey(id)) return null;
            if (!plans.TryGetValue(id, out var plan)) return $"Unknown plan: {id}";
            if (!visiting.Add(id)) return $"Workflow cycle: {id}";
            if (plan.Blocks is null) return $"Missing block list: {id}";
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var error = CheckBlocks(plan.Blocks, seen, true);
            if (error is not null) return error;
            visiting.Remove(id);
            var steps = new List<WorkflowBlock>();
            for (var i = 0; i < plan.Blocks.Count;)
            {
                var start = i++;
                while (i < plan.Blocks.Count && plan.Blocks[i].WithPrevious && plan.Blocks[i].CanJoin(plan.Blocks[i - 1])) i++;
                steps.Add(i == start + 1 ? plan.Blocks[start].Copy(false) : new WorkflowBlock
                {
                    Kind = WorkflowBlockKind.Parallel,
                    Children = plan.Blocks.GetRange(start, i - start).ConvertAll(b => b.Copy(false))
                });
            }
            captured.Add(id, steps);
            return null;
        }

        string? CheckBlocks(List<WorkflowBlock> blocks, HashSet<string> seen, bool enabled)
        {
            foreach (var b in blocks)
            {
                if (b is null || string.IsNullOrWhiteSpace(b.Id)) return "Missing block ID";
                if (!seen.Add(b.Id)) return $"Duplicate block ID: {b.Id}";
                if (b.Children is null) return $"Missing child list: {b.Id}";
                var active = enabled && b.Enabled;
                if (active)
                {
                    if (!Enum.IsDefined(b.Kind)) return $"Unknown block kind: {b.Id}";
                    // .NET timers accept at most 2^32 - 2 milliseconds.
                    if (b.TimeoutMinutes is < 0 or > 71582 || b.Retries is < 0 or int.MaxValue ||
                        b.RetryDelaySeconds is < 0 or > 4294967 || b.DelaySeconds is < 0 or > 4294967)
                        return $"Invalid duration or retry count: {b.Id}";
                    if (b.Kind == WorkflowBlockKind.Project &&
                        (string.IsNullOrWhiteSpace(b.ScriptId) || string.IsNullOrWhiteSpace(b.Location)))
                        return $"Missing project or location: {b.Id}";
                    if (b.Kind == WorkflowBlockKind.CallPlan)
                    {
                        if (string.IsNullOrWhiteSpace(b.TargetPlanId)) return $"Missing target plan: {b.Id}";
                        if (Visit(b.TargetPlanId) is { } error) return error;
                    }
                }
                if (b.Children.Count > 0 && CheckBlocks(b.Children, seen,
                        active && b.Kind == WorkflowBlockKind.Parallel) is { } childError)
                    return childError;
            }
            return null;
        }
    }
}
