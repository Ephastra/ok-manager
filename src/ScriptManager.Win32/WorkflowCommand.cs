namespace ScriptManager.Win32;

/// <summary>Shared parser for startup and single-instance activation. Invalid input never selects the default.</summary>
public readonly record struct WorkflowCommand(bool Run, string? Name)
{
    private const string PlanPrefix = "ACTIVATE_AND_RUN_PLAN:";
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    public static bool TryParse(string[] args, out WorkflowCommand command)
    {
        command = default;
        if (!args.Any(a => a.StartsWith("--run-", IgnoreCase))) return true;
        if (args.Length == 1 && args[0].Equals("--run-queue", IgnoreCase))
            command = new(true, null);
        else if (args.Length == 2 && args[0].Equals("--run-plan", IgnoreCase) && ValidName(args[1]))
            command = new(true, args[1].Trim());
        else return false;
        return true;
    }

    private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 512
        && !name.TrimStart().StartsWith("--", StringComparison.Ordinal) && !name.Any(char.IsControl);

    public string ToPipe() => !Run ? SingleInstanceGuard.ActivateCommand : Name == null
        ? SingleInstanceGuard.ActivateAndRunQueueCommand : PlanPrefix + Name;

    public static bool TryDecode(string message, out WorkflowCommand command)
    {
        command = default;
        if (message.Equals(SingleInstanceGuard.ActivateCommand, IgnoreCase)) return true;
        if (message.Equals(SingleInstanceGuard.ActivateAndRunQueueCommand, IgnoreCase))
            command = new(true, null);
        else if (message.StartsWith(PlanPrefix, IgnoreCase) && ValidName(message[PlanPrefix.Length..]))
            command = new(true, message[PlanPrefix.Length..].Trim());
        else return false;
        return true;
    }
}

/// <summary>Collect activations before Avalonia starts. After initialization the listener only posts to UI.</summary>
public sealed class WorkflowInbox
{
    private readonly Queue<WorkflowCommand> _pending = new();
    private Action<WorkflowCommand>? _post;

    public void Receive(string message)
    {
        if (!WorkflowCommand.TryDecode(message, out var request)) throw new InvalidDataException();
        lock (_pending)
        {
            if (_post == null) _pending.Enqueue(request);
            else _post(request);
        }
    }

    public void Start(WorkflowCommand startup, Action<WorkflowCommand> dispatch, Action<WorkflowCommand> post)
    {
        WorkflowCommand[] buffered;
        lock (_pending)
        {
            if (_post != null) return;
            _post = post;
            buffered = _pending.ToArray();
            _pending.Clear();
        }
        if (startup.Run) dispatch(startup);
        foreach (var request in buffered) dispatch(request);
    }
}
