using System.Diagnostics;

namespace ScriptManager.Core.Services;

/// <summary>
/// MuMu Player (verified on 6.8.8) closes every running emulator instance a few seconds after a new Windows
/// session of the same user logs on: its remote-access backend (MuMuRemoteBackend) restarts on the logon and
/// shuts the players down through MuMu's own gateway. Logging a Child Session on therefore stops MuMu instances
/// on the main desktop. OK-Manager pauses that service for the logon (MuMuRemoteServicePause); this finds running
/// MuMu instances so the user can be warned when it cannot.
/// </summary>
public static class MuMuChildSessionCheck
{
    /// <summary>
    /// Processes of a running MuMu emulator instance (not the multi-instance manager, which survives):
    /// MuMuNxDevice for MuMu 12 v5 and later, MuMuPlayer / MuMuVMMHeadless for older MuMu 12,
    /// NemuPlayer / NemuHeadless for MuMu 6 and MuMu X.
    /// </summary>
    public static readonly IReadOnlyList<string> InstanceProcessNames =
        ["MuMuNxDevice", "MuMuPlayer", "MuMuPlayerGlobal", "MuMuVMM", "MuMuVMMHeadless", "NemuPlayer", "NemuHeadless"];

    /// <summary>
    /// True for a Windows Task Scheduler logon task belonging to MuMu / Nemu. Blocking these alongside
    /// <c>MuMuRemoteService</c> keeps MuMu from launching a helper in the Child Session and shutting down
    /// running emulators on the main desktop (#65).
    /// </summary>
    public static bool IsMuMuLogonTask(string? taskPath)
        => !string.IsNullOrWhiteSpace(taskPath)
           && (taskPath.Contains("MuMu", StringComparison.OrdinalIgnoreCase)
               || taskPath.Contains("Nemu", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when a MuMu emulator instance is running. Never throws.</summary>
    public static bool IsMuMuInstanceRunning() => IsMuMuInstanceRunning(CountProcesses);

    /// <param name="countProcesses">Returns how many processes have the given name (without ".exe").</param>
    public static bool IsMuMuInstanceRunning(Func<string, int> countProcesses)
    {
        foreach (var name in InstanceProcessNames)
        {
            try
            {
                if (countProcesses(name) > 0)
                    return true;
            }
            catch
            {
                // A process list that cannot be read counts as "not running": the warning is only advisory.
            }
        }
        return false;
    }

    /// <summary>
    /// Whether to warn before a run or the Connect button may log a Child Session on: only when no Child Session
    /// is logged on yet (reusing one does not log on again), a MuMu instance is running and MuMu's remote service
    /// cannot be paused for the logon (an older MuMu without it, whose behaviour is unverified).
    /// </summary>
    public static bool ShouldWarn(bool childSessionActive, Func<bool> isMuMuRunning, Func<bool> canPauseRemoteService)
        => !childSessionActive && isMuMuRunning() && !canPauseRemoteService();

    // #65: a running UU Remote client can still close MuMu on logon even when
    // MuMuRemoteService is installed and GameViewer autostart is disabled.
    // The service may outlive the client. Record it separately for diagnosis.
    public static (bool Client, bool Service) GetUuRemoteState(Func<string, int>? countProcesses = null)
    {
        countProcesses ??= CountProcesses;
        bool Running(string name)
        {
            try { return countProcesses(name) > 0; }
            catch { return false; }
        }

        return (Running("GameViewer"), Running("GameViewerService"));
    }

    public static async Task<bool> AllowUuLogonAsync(
        bool childSessionActive, bool isAutomatic, Func<Task<bool>>? confirm,
        Action<bool, bool> report, Func<string, int>? countProcesses = null)
    {
        countProcesses ??= CountProcesses;
        if (childSessionActive || !IsMuMuInstanceRunning(countProcesses)) return true;

        var uu = GetUuRemoteState(countProcesses);
        report(uu.Client, uu.Service);
        if (!uu.Client) return true;
        return !isAutomatic && confirm is not null && await confirm().ConfigureAwait(false);
    }

    private static int CountProcesses(string name)
    {
        var processes = Process.GetProcessesByName(name);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length;
    }
}
