using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>Tracks launches on the queue's emulator instances, including starts still waiting for Android.</summary>
public sealed class QueueEmulators(EmulatorManagerService manager, CancellationToken queueToken)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EmulatorInstanceInfo> _owned = new(StringComparer.OrdinalIgnoreCase);

    public Task<EmulatorInstanceInfo> EnsureOnlineAsync(EmulatorInstanceInfo instance,
        Action<EmulatorInstanceStatus>? onStatusChanged, CancellationToken ct, bool hideWindow)
        => manager.StartInstanceAsync(instance, onStatusChanged, ct, hideWindow,
            onLaunched: () => _owned[instance.InstanceKey] = instance);

    // An explicit queue stop leaves the emulator open. A project timeout still releases it.
    public EmulatorInstanceInfo? TakeForShutdown(string key, string? nextKey)
    {
        if (queueToken.IsCancellationRequested || string.Equals(key, nextKey, StringComparison.OrdinalIgnoreCase))
            return null;
        return _owned.TryRemove(key, out var instance) ? instance : null;
    }

    public IEnumerable<EmulatorInstanceInfo> RemainingForShutdown =>
        queueToken.IsCancellationRequested ? [] : _owned.Values;
}
