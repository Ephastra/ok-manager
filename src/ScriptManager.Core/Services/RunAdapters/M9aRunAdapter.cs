using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services.RunAdapters;

/// <summary>MFAAvalonia accepts a profile ID, not an ADB address. Never rewrite the user's device settings.</summary>
public sealed class M9aRunAdapter : IScriptRunAdapter
{
    public ScriptAppAdapter AdapterKind => ScriptAppAdapter.M9a;

    public Task<PreparedScriptRun> PrepareAsync(
        ScriptManifest manifest,
        string installDirectory,
        ExecutionTarget target,
        string? argumentsOverride,
        bool isQueueRun,
        LogHubService? logs = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isQueueRun || target.EmulatorInstance is not { } emulator)
            return Task.FromResult(new PreparedScriptRun(manifest, argumentsOverride));

        var serial = emulator.AdbAddress?.Trim();
        var label = $"{emulator.BrandName} #{emulator.Index}";
        if (string.IsNullOrWhiteSpace(serial) || serial == "未知" || serial.Equals("auto", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Loc.Format("M9a_NoDevice", label));

        // An explicit profile restricts the match. Compare with the same formatter the queue uses,
        // so a profile name containing quotes or spaces never needs to be parsed back from the CLI.
        var matches = MaaInstanceService.ReadMfaInstances(Path.Combine(installDirectory, "config"))
            .Where(i => !i.Id.StartsWith('-') && !string.IsNullOrWhiteSpace(i.Id))
            .Where(i => string.Equals(i.AdbSerial, serial, StringComparison.OrdinalIgnoreCase))
            .Where(i => argumentsOverride is null ||
                        argumentsOverride == MaaInstanceService.AppendInstanceArgument(manifest.Arguments, i.Name))
            .ToList();
        if (matches.Count == 0)
            throw new InvalidOperationException(Loc.Format("M9a_NoProfile", label, serial));
        if (matches.Count > 1)
            throw new InvalidOperationException(Loc.Format("M9a_MultipleProfiles", label, serial));

        var profile = matches[0];
        logs?.LogInfo(manifest.Id, $"M9A {label} → {profile.Name}", "M9A");
        var args = MaaInstanceService.AppendInstanceArgument(manifest.Arguments, profile.Id);
        return Task.FromResult(new PreparedScriptRun(manifest, args));
    }
}
