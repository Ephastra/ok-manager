using System.Runtime.InteropServices;
using ScriptManager.Win32;

internal static class InteractiveDesktop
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

    internal static async Task<bool> WaitAsync(CancellationToken token,
        Func<bool>? input = null, Func<bool>? shell = null, int intervalMs = 500)
    {
        input ??= IsDefaultInput;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int consecutive = 0;
        while (timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            token.ThrowIfCancellationRequested();
            if (await ChildSessionTaskbar.WaitForShellAsync(TimeSpan.Zero, token, shell).ConfigureAwait(false) && input())
            {
                if (++consecutive >= 5) return true;
            }
            else consecutive = 0;
            await Task.Delay(intervalMs, token).ConfigureAwait(false);
        }
        return false;
    }
}
