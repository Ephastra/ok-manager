using System.ServiceProcess;
using Microsoft.Win32;
using ScriptManager.Core.Services;

namespace ScriptManager.Win32;

/// <summary>
/// Keeps MuMu's running emulators alive across a Child Session logon (#14, #44). MuMu's remote-access service
/// (MuMuRemoteService, SYSTEM) restarts its backend in the main session when any session of the user logs on, and
/// the restarted backend shuts every running emulator down. With the service stopped during the logon nothing
/// restarts, and starting it again once the logon is done leaves the emulators running (tested with MuMu 12 / 15.0
/// on Windows 11 26300). A marker in HKLM records a stop so a crash before the restart is repaired on next start.
/// </summary>
public sealed class MuMuRemoteServicePause : IDisposable
{
    public const string ServiceName = "MuMuRemoteService";
    private const string MarkerPath = @"Software\OK-Manager\MuMuRemoteServicePaused";
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(15);

    private readonly Action<string> _log;
    private int _disposed;

    private MuMuRemoteServicePause(Action<string> log) => _log = log;

    /// <summary>True when MuMu's remote service is installed, so a logon can be made safe by pausing it.</summary>
    public static bool IsServiceInstalled()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            _ = service.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Stops MuMu's remote service when it runs and a MuMu emulator instance is running. Returns the pause to
    /// dispose once the logon is done, or null when nothing was stopped.
    /// </summary>
    public static MuMuRemoteServicePause? PauseIfNeeded(Action<string> log, Action<string> warn)
    {
        if (!MuMuChildSessionCheck.IsMuMuInstanceRunning())
            return null;
        try
        {
            using var service = new ServiceController(ServiceName);
            if (service.Status != ServiceControllerStatus.Running)
            {
                log($"检测到 MuMu 模拟器正在运行，但 {ServiceName} 当前状态为 {service.Status}，无需暂停。");
                return null;
            }
            WriteMarker();
            service.Stop();
            service.WaitForStatus(ServiceControllerStatus.Stopped, StatusTimeout);
            log("MuMu 模拟器正在运行：已在子会话登录期间暂停 MuMuRemoteService，避免 MuMu 关闭正在运行的模拟器，登录完成后会自动恢复。");
            return new MuMuRemoteServicePause(log);
        }
        catch (InvalidOperationException)
        {
            // Not installed (an older MuMu): nothing to pause.
            log($"检测到 MuMu 模拟器正在运行，但系统未安装 {ServiceName} 服务，跳过暂停。");
            ClearMarker();
            return null;
        }
        catch (Exception ex)
        {
            // The stop may still have gone through (e.g. it only timed out): then it must be started again.
            if (IsStopped())
                return new MuMuRemoteServicePause(log);
            ClearMarker();
            warn($"未能暂停 MuMuRemoteService（{ex.Message}），子会话登录后 MuMu 可能会关闭正在运行的模拟器。");
            return null;
        }
    }

    /// <summary>Starts the service again when an earlier run stopped it and could not restart it (e.g. crashed).</summary>
    public static void RestorePending(Action<string> log)
    {
        if (!HasMarker()) return;
        if (TryStart())
        {
            ClearMarker();
            log("已恢复上次子会话登录时暂停的 MuMuRemoteService。");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (TryStart())
        {
            ClearMarker();
            _log("子会话登录已完成，已恢复 MuMuRemoteService。");
        }
        else
        {
            _log("未能恢复 MuMuRemoteService，将在 OK-Manager 下次启动时重试。");
        }
    }

    private static bool TryStart()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            if (service.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
            {
                if (service.Status == ServiceControllerStatus.StopPending)
                    service.WaitForStatus(ServiceControllerStatus.Stopped, StatusTimeout);
                service.Start();
                service.WaitForStatus(ServiceControllerStatus.Running, StatusTimeout);
            }
            return true;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 1060 })
        {
            return true; // Uninstalled since: nothing to restore.
        }
        catch
        {
            return false;
        }
    }

    private static bool IsStopped()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            return service.Status == ServiceControllerStatus.Stopped;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasMarker()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MarkerPath);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void WriteMarker()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(MarkerPath);
            key.SetValue("StoppedAt", DateTime.Now.ToString("O"));
        }
        catch
        {
            // Best effort: without it only a crash before the restart is left unrepaired.
        }
    }

    private static void ClearMarker()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(MarkerPath, throwOnMissingSubKey: false);
        }
        catch
        {
            // Best effort.
        }
    }
}
