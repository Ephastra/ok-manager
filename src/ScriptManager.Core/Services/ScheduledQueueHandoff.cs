namespace ScriptManager.Core.Services;

/// <summary>On the UI dispatcher, defer polling after an automatic queue stops accepting
/// overlapping plans. Never retain a batch to replay after its minute has passed.</summary>
public sealed class ScheduledQueueHandoff(Func<bool, Task> evaluate)
{
    private bool _closing;
    public bool IsEvaluating { get; private set; }

    public void BeginClosing() => _closing = true;

    public Task PollAsync() => _closing ? Task.CompletedTask : Evaluate(false);

    public Task FinishAsync(bool stopped)
    {
        if (!_closing) return Task.CompletedTask;
        _closing = false;
        return Evaluate(stopped);
    }

    private Task Evaluate(bool stopped)
    {
        if (IsEvaluating) return Task.CompletedTask;
        IsEvaluating = true;
        // MarkFired and dispatch happen before the first await. A pending state save must not
        // block the next minute or discard the stop signal during a handoff.
        try { return evaluate(stopped); }
        finally { IsEvaluating = false; }
    }
}
