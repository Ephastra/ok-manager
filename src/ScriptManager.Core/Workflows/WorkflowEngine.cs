namespace ScriptManager.Core.Workflows;

/// <summary>Reuse one engine across plans. Project actions share locks on ScriptId and Location.
/// Handlers must observe cancellation and return only after their resources have been released.</summary>
public sealed partial class WorkflowEngine
{
    private readonly Func<WorkflowBlock, CancellationToken, Task<WorkflowResult>> _execute;
    private readonly TimeProvider _clock;

    public WorkflowEngine(Func<WorkflowBlock, CancellationToken, Task<WorkflowResult>> execute,
        TimeProvider? timeProvider = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Null when valid. The supplied root overrides its entry in allPlans.</summary>
    public static string? Validate(WorkflowPlan plan, IEnumerable<WorkflowPlan> allPlans) =>
        Prepare(plan, allPlans, out _);

    /// <summary>Snapshots before dispatch. Trigger and plan enablement are caller policy.
    /// Cancellation is reported as a Cancelled result. Progress is per block, including nested blocks.</summary>
    public Task<WorkflowResult> RunAsync(WorkflowPlan plan, IEnumerable<WorkflowPlan> allPlans,
        IProgress<WorkflowProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var error = Prepare(plan, allPlans, out var snapshot);
        return error is null ? RunPlanAsync(plan.Id, snapshot, progress, cancellationToken)
            : Task.FromResult(WorkflowResult.Fail(error));
    }
}
