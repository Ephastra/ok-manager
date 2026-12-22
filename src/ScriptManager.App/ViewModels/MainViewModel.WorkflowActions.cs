using Avalonia.Threading;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Workflows;
using ScriptManager.Win32;

namespace ScriptManager.App.ViewModels;

public partial class MainViewModel
{
    private async Task<WorkflowResult> RunWorkflowActionAsync(WorkflowBlock block, CancellationToken token)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync(() => RunWorkflowActionAsync(block, token));

        token.ThrowIfCancellationRequested();
        if (block.Kind == WorkflowBlockKind.Notify)
        {
            await SystemToastService.ShowAsync(string.IsNullOrWhiteSpace(block.Name) ? Loc.AppName : block.Name, block.Message);
            return WorkflowResult.Ok();
        }

        var action = block.Kind switch
        {
            WorkflowBlockKind.Exit => PostQueuePowerAction.Exit,
            WorkflowBlockKind.Shutdown => PostQueuePowerAction.Shutdown,
            WorkflowBlockKind.Restart => PostQueuePowerAction.Restart,
            WorkflowBlockKind.Sleep => PostQueuePowerAction.Sleep,
            WorkflowBlockKind.Hibernate => PostQueuePowerAction.Hibernate,
            _ => PostQueuePowerAction.None
        };
        if (action == PostQueuePowerAction.None) return WorkflowResult.Fail(block.Kind.ToString());
        // The caller is still a running workflow until this final block returns.
        if (_disposed || PowerCountdownVm.IsActive || QueueVm.IsQueueRunning || QueueVm.IsSingleRunActive ||
            ScriptsVm.Scripts.Any(s => s.IsRunning) || ShowPowerCountdownHandler is null)
            return WorkflowResult.Fail(Loc.Get("Sched_PowerSkippedBusy"));

        var generation = _queueGeneration;
        var previous = PowerCountdownVm.ExecuteHandler;
        CancellationTokenRegistration registration = default;
        void Reset(PostQueuePowerAction _)
        {
            PowerCountdownVm.Cancelled -= Reset;
            PowerCountdownVm.ExecuteHandler = previous;
            registration.Dispose();
        }
        Task Fire(PostQueuePowerAction requested)
        {
            Reset(requested);
            return requested == action && generation == _queueGeneration && !token.IsCancellationRequested
                ? ExecuteWorkflowPowerAsync(action, token)
                : Task.CompletedTask;
        }
        PowerCountdownVm.ExecuteHandler = Fire;
        PowerCountdownVm.Cancelled += Reset;
        registration = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (PowerCountdownVm.ExecuteHandler == Fire) PowerCountdownVm.CancelIfActive();
        }));
        try { StartPowerCountdown(action, block.DelaySeconds); }
        catch
        {
            if (!PowerCountdownVm.CancelIfActive()) Reset(action);
            throw;
        }
        return WorkflowResult.Ok();
    }
}
