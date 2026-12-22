using System.Runtime.InteropServices;

namespace ScriptManager.Win32;

/// <summary>
/// Hides the taskbar inside a Child Session. <see cref="GameWindowFitter"/> makes a full-screen game borderless at
/// the monitor's size, but the always-on-top taskbar still covered its bottom edge, so a script reading the
/// screen saw a cut-off game (#47, MaaEnd at 1920×1080). A hidden taskbar still reserves its strip of the work area,
/// and games that size themselves to the work area came out 1920×1032, which MaaEnd rejects as not 16:9, so the
/// work area is also set to the whole screen. Only the taskbar windows and work area of this session change:
/// unlike auto-hide (ABM_SETSTATE, saved to the account's StuckRects3), nothing is saved, so the main desktop's
/// taskbar is never affected and Explorer shows it again when it restarts — which the loop then undoes.
/// </summary>
public static class ChildSessionTaskbar
{
    private static readonly string[] TaskbarClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    // Probe the agent's own desktop. The taskbar is intentionally hidden, so visibility
    // cannot be used to distinguish Explorer startup from a ready shell.
    internal static bool IsShellResponsive()
    {
        var tray = FindWindowExW(IntPtr.Zero, IntPtr.Zero, TaskbarClasses[0], null);
        const uint wmNull = 0, abortIfHung = 2;
        return tray != IntPtr.Zero &&
            SendMessageTimeoutW(tray, wmNull, 0, 0, abortIfHung, 250, out _) != IntPtr.Zero;
    }

    public static Task<bool> WaitForShellAsync(TimeSpan timeout, CancellationToken token,
        Func<bool>? responsive = null) => WaitForShellAsync(timeout, token, responsive ?? IsShellResponsive, 500);

    internal static async Task<bool> WaitForShellAsync(TimeSpan timeout, CancellationToken token,
        Func<bool> responsive, int intervalMs)
    {
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (responsive()) return true;
            var remaining = timeout - wait.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(intervalMs, remaining.TotalMilliseconds)), token)
                .ConfigureAwait(false);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, nuint wParam, nint lParam,
        uint flags, uint timeout, out nuint result);

    /// <summary>Hides every visible taskbar of the current session. Returns how many were hidden.</summary>
    public static int HideVisible()
    {
        var hidden = 0;
        foreach (var className in TaskbarClasses)
        {
            var hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, className, null)) != IntPtr.Zero)
            {
                if (!IsWindowVisible(hwnd)) continue;
                ShowWindow(hwnd, SW_HIDE);
                hidden++;
            }
        }
        return hidden;
    }

    /// <summary>
    /// Sets the primary monitor's work area to the whole screen when the hidden taskbar still reserves part of it.
    /// Not saved (no SPIF_UPDATEINIFILE), so it lasts only for this session. Returns true when it changed.
    /// </summary>
    public static bool ReleaseWorkArea() => Release().Changed;

    private readonly record struct WorkAreaResult(RECT Screen, RECT Before, RECT After, string? Error = null)
    {
        public bool Changed => Error is null && !Before.Equals(Screen) && After.Equals(Screen);
        public override string ToString() => Error ?? (Before.Equals(Screen)
            ? $"工作区已覆盖屏幕 {Screen.Size}"
            : $"工作区回读 {Before.Size} -> {After.Size}，目标 {Screen.Size}");
    }

    private static WorkAreaResult Release()
    {
        var screen = new RECT { Right = GetSystemMetrics(SM_CXSCREEN), Bottom = GetSystemMetrics(SM_CYSCREEN) };
        var current = default(RECT);
        WorkAreaResult Failure(string action) => new(screen, current, default,
            $"{action}工作区失败: {Marshal.GetLastWin32Error()}");
        if (screen.Right <= 0 || screen.Bottom <= 0) return new(screen, current, default, "屏幕尺寸无效");
        if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, ref current, 0)) return Failure("读取");
        if (current.Equals(screen)) return new(screen, current, current);

        // Never broadcast WM_SETTINGCHANGE or persist changes to the account.
        if (!SystemParametersInfoW(SPI_SETWORKAREA, 0, ref screen, 0)) return Failure("设置");
        var after = default(RECT);
        if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, ref after, 0)) return Failure("复查");
        return new(screen, current, after);
    }

    private static (int Hidden, WorkAreaResult Area) Refresh() => (HideVisible(), Release());

    // Only supplied to the fitter created inside a child session.
    public static string PrepareFullscreen() => Refresh().Area.ToString();

    /// <summary>Keeps the taskbar hidden until cancelled (Explorer re-creates it after a restart).</summary>
    public static async Task RunAsync(TimeSpan interval, Action<string>? log, CancellationToken ct)
    {
        string? previous = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var (hidden, area) = Refresh();
                if (hidden > 0) log?.Invoke($"已隐藏 {hidden} 个子会话任务栏窗口。");
                var status = area.ToString();
                if (status != previous) log?.Invoke(status);
                previous = status;
            }
            catch
            {
                // Best effort.
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private const int SW_HIDE = 0;
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const uint SPI_GETWORKAREA = 0x0030;
    private const uint SPI_SETWORKAREA = 0x002F;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly string Size => $"{Right - Left}x{Bottom - Top}";
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint param, ref RECT value, uint winIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
