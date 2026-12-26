using System.Collections.Concurrent;

namespace ScriptManager.Core.Services;

public sealed record PlannedProject(string Id, string? Option);

public sealed record PlanFlow(string Name, IReadOnlyList<IReadOnlyList<PlannedProject>> Steps, bool SkipCompleted = false)
{
    public IEnumerable<PlannedProject> Projects => Steps.SelectMany(step => step);
}

/// <summary>Runs on the queue dispatcher. Each flow waits only for its own preceding step.</summary>
public sealed class PlanDispatcher(Func<string, bool>? completedToday = null)
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    public Task RunAsync(IEnumerable<PlanFlow> flows, Func<PlannedProject, IEnumerable<string>> emulatorKeys,
        Func<PlannedProject, Task> execute, CancellationToken token)
    {
        async Task RunProject(PlannedProject project, bool skipCompleted)
        {
            var resources = emulatorKeys(project).Select(key => "emulator:" + key)
                .Append("project:" + project.Id).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var held = new List<SemaphoreSlim>();
            try
            {
                // Reserve in a stable order even for projects targeting multiple devices.
                foreach (var key in resources)
                {
                    var gate = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
                    await gate.WaitAsync(token);
                    held.Add(gate);
                }
                // Another slot can succeed while this one waits for its project or device.
                if (token.IsCancellationRequested || (skipCompleted && completedToday?.Invoke(project.Id) == true)) return;
                await execute(project);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                foreach (var gate in held) gate.Release();
            }
        }

        async Task RunFlow(PlanFlow flow)
        {
            foreach (var step in flow.Steps)
            {
                if (token.IsCancellationRequested) break;
                await Task.WhenAll(step.Select(p => RunProject(p, flow.SkipCompleted)));
            }
        }

        return Task.WhenAll(flows.Select(RunFlow));
    }
}
