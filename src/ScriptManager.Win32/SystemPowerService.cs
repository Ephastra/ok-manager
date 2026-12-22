using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ScriptManager.Core.Models;

namespace ScriptManager.Win32;

/// <summary>What this PC's power setup supports.</summary>
public sealed record PowerCapabilities(bool CanSleep, bool IsModernStandby, bool CanHibernate);

/// <summary>
/// Sleep, hibernate or shut down this PC, and read what the hardware supports.
/// </summary>
public static class SystemPowerService
{
    public static PowerCapabilities GetCapabilities()
    {
        try
        {
            if (GetPwrCapabilities(out var caps))
            {
                var modernStandby = caps.AoAc != 0;
                return new PowerCapabilities(
                    CanSleep: caps.SystemS3 != 0 || caps.SystemS1 != 0 || caps.SystemS2 != 0 || modernStandby,
                    IsModernStandby: modernStandby && caps.SystemS3 == 0,
                    CanHibernate: caps.SystemS4 != 0 && caps.HiberFilePresent != 0);
            }
        }
        catch
        {
            // Fall through to optimistic defaults.
        }
        return new PowerCapabilities(true, false, true);
    }

    /// <summary>Performs the action now. Returns an error message on failure.</summary>
    public static (bool Success, string? ErrorMessage) Execute(PostQueuePowerAction action)
    {
        try
        {
            switch (action)
            {
                case PostQueuePowerAction.None:
                    return (true, null);
                case PostQueuePowerAction.Restart:
                    return RunShutdownExe("/r /t 0");
                case PostQueuePowerAction.Shutdown:
                    return RunShutdownExe("/s /t 0");
                case PostQueuePowerAction.Hibernate:
                    return Suspend(hibernate: true);
                case PostQueuePowerAction.Sleep:
                    if (GetCapabilities().IsModernStandby)
                    {
                        // Modern Standby PCs have no S3 sleep: turning the display off enters standby.
                        SendMessage(new IntPtr(0xFFFF), WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(2));
                        return (true, null);
                    }
                    return Suspend(hibernate: false);
                default:
                    return (false, $"Unknown power action {action}.");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static (bool, string?) Suspend(bool hibernate)
    {
        EnableShutdownPrivilege();
        return TrySuspend(hibernate, SetSuspendState);
    }

    internal static (bool Success, string? ErrorMessage) TrySuspend(bool hibernate, Func<bool, bool, bool, bool> suspend)
    {
        // disableWakeEvent must be false, or the wake timers that start the next scheduled run are ignored.
        // (rundll32 powrprof.dll,SetSuspendState passes garbage arguments and can disable them.)
        if (suspend(hibernate, false, false))
            return (true, null);

        var error = Marshal.GetLastPInvokeError();
        return (false, FormatSuspendError(error, error == 0 ? null : new Win32Exception(error).Message));
    }

    internal static string FormatSuspendError(int error, string? message)
    {
        var detail = $"SetSuspendState=0, GetLastError={unchecked((uint)error)} (0x{error:X8})";
        // Some Windows message tables return an unexpanded template such as "0x%1 ... %2".
        if (string.IsNullOrWhiteSpace(message) || System.Text.RegularExpressions.Regex.IsMatch(message, @"%[0-9]"))
            return detail;
        return $"{detail} — {message.Trim()}";
    }

    private static (bool, string?) RunShutdownExe(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, "Failed to start shutdown.exe.");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        return proc.ExitCode == 0
            ? (true, null)
            : (false, string.IsNullOrWhiteSpace(stderr) ? $"shutdown.exe exited with code {proc.ExitCode}." : stderr.Trim());
    }

    private static void EnableShutdownPrivilege()
    {
        using var process = Process.GetCurrentProcess();
        if (!OpenProcessToken(process.Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            return;
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid))
                return;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MONITORPOWER = 0xF170;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BATTERY_REPORTING_SCALE
    {
        public uint Granularity;
        public uint Capacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_CAPABILITIES
    {
        public byte PowerButtonPresent;
        public byte SleepButtonPresent;
        public byte LidPresent;
        public byte SystemS1;
        public byte SystemS2;
        public byte SystemS3;
        public byte SystemS4;
        public byte SystemS5;
        public byte HiberFilePresent;
        public byte FullWake;
        public byte VideoDimPresent;
        public byte ApmPresent;
        public byte UpsPresent;
        public byte ThermalControl;
        public byte ProcessorThrottle;
        public byte ProcessorMinThrottle;
        public byte ProcessorMaxThrottle;
        public byte FastSystemS4;
        public byte Hiberboot;
        public byte WakeAlarmPresent;
        public byte AoAc;
        public byte DiskSpinDown;
        public byte HiberFileType;
        public byte AoAcConnectivitySupported;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
        public byte[] spare3;
        public byte SystemBatteriesPresent;
        public byte BatteriesAreShortTerm;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public BATTERY_REPORTING_SCALE[] BatteryScale;
        public int AcOnLineWake;
        public int SoftLidWake;
        public int RtcWake;
        public int MinDeviceWakeState;
        public int DefaultLowLatencyWake;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool forceCritical,
        [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool GetPwrCapabilities(out SYSTEM_POWER_CAPABILITIES capabilities);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState,
        uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
