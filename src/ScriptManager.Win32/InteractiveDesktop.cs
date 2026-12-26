using System.Runtime.InteropServices;

namespace ScriptManager.Win32;

public static class InteractiveDesktop
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, [Out] char[] buffer, uint size, out uint needed);

    private static bool IsDefaultInput()
    {
        const uint ReadObjects = 1;
        var desktop = OpenInputDesktop(0, false, ReadObjects);
        if (desktop == 0) return false;
        try
        {
            var name = new char[128];
            return GetUserObjectInformationW(desktop, 2, name, (uint)name.Length * 2, out _) &&
                string.Equals(new string(name).TrimEnd('\0'), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    public static Task<bool> WaitAsync(CancellationToken token) =>
        WaitAsync(TimeSpan.FromSeconds(30), token, ChildSessionTaskbar.IsShellResponsive, IsDefaultInput);

    internal static Task<bool> WaitAsync(TimeSpan timeout, CancellationToken token,
        Func<bool> shell, Func<bool> input, int intervalMs = 500)
    {
        // Five samples at 500 ms cover two uninterrupted seconds.
        int consecutive = 0;
        bool Ready()
        {
            consecutive = shell() && input() ? consecutive + 1 : 0;
            return consecutive >= 5;
        }
        return ChildSessionTaskbar.WaitForShellAsync(timeout, token, Ready, intervalMs);
    }
}
