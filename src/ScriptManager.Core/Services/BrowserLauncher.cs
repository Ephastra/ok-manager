using System.Diagnostics;

namespace ScriptManager.Core.Services;

public static class BrowserLauncher
{
    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException(nameof(url));

        Open(uri.AbsoluteUri, uri.AbsoluteUri);
    }

    public static void OpenReport(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) || !string.Equals(Path.GetExtension(fullPath), ".html", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException(Localization.Loc.Get("Reports_FileNotFound"), fullPath);

        Open(fullPath, new Uri(fullPath).AbsoluteUri);
    }

    private static void Open(string shellTarget, string browserTarget)
    {
        try
        {
            Process.Start(new ProcessStartInfo(shellTarget) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode != 1223)
        {
            // Broken Windows associations. Only use machine-installed browsers from trusted paths.
            foreach (var browser in InstalledBrowsers())
            {
                try
                {
                    using var process = Process.Start(new ProcessStartInfo(browser)
                    {
                        UseShellExecute = false,
                        ArgumentList = { browserTarget }
                    });
                    if (process is not null) return;
                }
                catch (System.ComponentModel.Win32Exception) { }
            }
            throw;
        }
    }

    private static IEnumerable<string> InstalledBrowsers()
    {
        string[] browsers = [@"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe", @"Mozilla Firefox\firefox.exe"];
        foreach (var relative in browsers)
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var root = Environment.GetFolderPath(folder);
            if (root.Length == 0) continue;
            var path = Path.Combine(root, relative);
            if (File.Exists(path)) yield return path;
        }
    }
}
