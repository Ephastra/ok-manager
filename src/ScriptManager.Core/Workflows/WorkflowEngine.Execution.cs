using System.Collections.Concurrent;

namespace ScriptManager.Core.Workflows;

public sealed partial class WorkflowEngine
{
    // Scope is the engine, not a particular run. All projects acquire in the same order.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _scripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locations = new(StringComparer.OrdinalIgnoreCase);

    private async Task<WorkflowResult> RunPlanAsync(string id, Dictionary<string, List<WorkflowBlock>> snapshot,
        IProgress<WorkflowProgress>? progress, CancellationToken cancellationToken)
    {
        WorkflowResult? failure = null;
        foreach (var block in snapshot[id])
        {
            var result = await RunBlockAsync(id, block, snapshot, progress, cancellationToken).ConfigureAwait(false);
            if (result.Status == WorkflowStatus.Cancelled) return result;
            if (result.Success || result.Status == WorkflowStatus.Skipped) continue;
            if (!block.ContinueOnError) return result;
            failure ??= result;
        }
        // ContinueOnError allows later steps, not a false success for daily-run accounting.
        return cancellationToken.IsCancellationRequested ? Cancelled : failure ?? WorkflowResult.Ok();
    }

    private static readonly WorkflowResult Cancelled = new(WorkflowStatus.Cancelled);

    private async Task<WorkflowResult> RunBlockAsync(string planId, WorkflowBlock block,
        Dictionary<string, List<WorkflowBlock>> snapshot, IProgress<WorkflowProgress>? progress,
        CancellationToken token)
    {
        int attempt = 1;
        void Report(WorkflowStatus status, string? message = null) =>
            progress?.Report(new WorkflowProgress(planId, block.Id, status, attempt, message));

        WorkflowResult Finish(WorkflowResult result)
        {
            Report(result.Status, result.Message);
            return result;
        }

        if (!block.Enabled) return Finish(new(WorkflowStatus.Skipped));
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                WorkflowResult result;
                if (block.Kind == WorkflowBlockKind.Project)
                {
                    Report(WorkflowStatus.Waiting);
                    var script = _scripts.GetOrAdd(block.ScriptId, static _ => new SemaphoreSlim(1, 1));
                    var location = _locations.GetOrAdd(block.Location, static _ => new SemaphoreSlim(1, 1));
                    await script.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        await location.WaitAsync(token).ConfigureAwait(false);
                        try { result = await AttemptAsync().ConfigureAwait(false); }
                        finally { location.Release(); }
                    }
                    finally { script.Release(); }
                }
                else result = await AttemptAsync().ConfigureAwait(false);

                if (token.IsCancellationRequested) return Finish(Cancelled);
                if (attempt > block.Retries || result.Status is not (WorkflowStatus.Failed or WorkflowStatus.TimedOut))
                    return Finish(result);
                Report(WorkflowStatus.Retrying, result.Message);
                await Task.Delay(TimeSpan.FromSeconds(block.RetryDelaySeconds), _clock, token).ConfigureAwait(false);
                attempt++;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return Finish(Cancelled); }

        // Queueing for a desktop does not consume the project's timeout budget. Cancellation
        // is cooperative: wait for cleanup before unlocking, even when the deadline expires.
        async Task<WorkflowResult> AttemptAsync()
        {
            token.ThrowIfCancellationRequested();
            Report(WorkflowStatus.Running);
            using var deadline = block.TimeoutMinutes == 0 ? null :
                new CancellationTokenSource(TimeSpan.FromMinutes(block.TimeoutMinutes), _clock);
            using var linked = deadline is null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
            var current = linked?.Token ?? token;
            WorkflowResult result;
            try
            {
                current.ThrowIfCancellationRequested();
                switch (block.Kind)
                {
                    case WorkflowBlockKind.WaitUntil:
                        var now = _clock.GetLocalNow().DateTime;
                        var target = now.Date + block.WaitTime.ToTimeSpan();
                        if (target.AddMinutes(1) <= now) target = target.AddDays(1);
                        while ((now = _clock.GetLocalNow().DateTime) < target)
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, (target - now).TotalSeconds)), _clock, current).ConfigureAwait(false);
                        result = WorkflowResult.Ok();
                        break;
                    case WorkflowBlockKind.Delay:
                        await Task.Delay(TimeSpan.FromSeconds(block.DelaySeconds), _clock, current).ConfigureAwait(false);
                        result = WorkflowResult.Ok();
                        break;
                    case WorkflowBlockKind.CallPlan:
                        result = await RunPlanAsync(block.TargetPlanId, snapshot, progress, current).ConfigureAwait(false);
                        break;
                    case WorkflowBlockKind.Parallel:
                        var children = await Task.WhenAll(block.Children.Select(child =>
                            RunBlockAsync(planId, child, snapshot, progress, current))).ConfigureAwait(false);
                        result = children.FirstOrDefault(r => r.Status == WorkflowStatus.Cancelled)
                            ?? children.FirstOrDefault(r => !r.Success && r.Status != WorkflowStatus.Skipped)
                            ?? WorkflowResult.Ok();
                        break;
                    default:
                        result = await _execute(block.Copy(false), current).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) { result = Cancelled; }
            catch (Exception ex) { result = WorkflowResult.Fail(ex.Message); }
            if (token.IsCancellationRequested) return Cancelled;
            return deadline?.IsCancellationRequested == true
                ? new(WorkflowStatus.TimedOut, $"Timeout: {block.TimeoutMinutes} min") : result;
        }
    }
}
