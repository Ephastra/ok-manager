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
    private static bool IsShellResponsive()
    {
        var tray = FindWindowExW(IntPtr.Zero, IntPtr.Zero, TaskbarClasses[0], null);
        const uint wmNull = 0, abortIfHung = 2;
        return tray != IntPtr.Zero &&
            SendMessageTimeoutW(tray, wmNull, 0, 0, abortIfHung, 250, out _) != IntPtr.Zero;
    }

    public static async Task<bool> WaitForShellAsync(TimeSpan timeout, CancellationToken token,
        Func<bool>? responsive = null)
    {
        responsive ??= IsShellResponsive;
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (responsive()) return true;
            var remaining = timeout - wait.Elapsed;
            if (remaining <= TimeSpan.Zero) return false;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500, remaining.TotalMilliseconds)), token)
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
    public static bool ReleaseWorkArea()
    {
        var screen = new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(SM_CXSCREEN), Bottom = GetSystemMetrics(SM_CYSCREEN) };
        if (screen.Right <= 0 || screen.Bottom <= 0) return false;

        var current = default(RECT);
        if (!SystemParametersInfoW(SPI_GETWORKAREA, 0, ref current, 0)) return false;
        if (current.Left == screen.Left && current.Top == screen.Top && current.Right == screen.Right && current.Bottom == screen.Bottom)
            return false;

        return SystemParametersInfoW(SPI_SETWORKAREA, 0, ref screen, SPIF_SENDCHANGE);
    }

    /// <summary>Keeps the taskbar hidden until cancelled (Explorer re-creates it after a restart).</summary>
    public static async Task RunAsync(TimeSpan interval, Action<string>? log, CancellationToken ct)
    {
        var logged = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var changed = HideVisible() > 0;
                // Only once no taskbar is visible: Explorer would reserve the strip again for a visible one.
                changed |= ReleaseWorkArea();
                if (changed && !logged)
                {
                    log?.Invoke("已隐藏子会话中的任务栏并释放其占用的屏幕区域，避免游戏窗口被遮挡或缩小。");
                    logged = true;
                }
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
    private const uint SPIF_SENDCHANGE = 0x02;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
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
