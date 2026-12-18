using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public sealed record ShortcutInfo(
    string ShortcutPath,
    string? TargetPath,
    string? WorkingDirectory,
    string? Arguments);

public sealed record ShortcutSearchLocation(string DirectoryPath, bool Recursive);

public sealed record DetectedInstalledApp(
    string ScriptId,
    string InstallDirectory,
    string ShortcutPath,
    DownloadSourceType SourceType = DownloadSourceType.Local);

public interface IShortcutResolver
{
    ShortcutInfo? Resolve(string lnkPath);
}

/// <summary>
/// Resolves Windows .lnk shortcut files via Shell COM (IShellLinkW + IPersistFile).
/// </summary>
public sealed class WindowsShortcutResolver : IShortcutResolver
{
    private const uint StgmRead = 0x00000000;
    private const uint SlgpRawPath = 0x00000004;
    private const int MaxPathChars = 1024;
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");

    public ShortcutInfo? Resolve(string lnkPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
            return null;

        return ResolveWindows(lnkPath);
    }

    [SupportedOSPlatform("windows")]
    private static ShortcutInfo? ResolveWindows(string lnkPath)
    {
        object? comObj = null;
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidShellLink);
            if (type is null) return null;

            comObj = Activator.CreateInstance(type);
            if (comObj is not IShellLinkW link || comObj is not IPersistFile persistFile)
                return null;

            persistFile.Load(lnkPath, (int)StgmRead);

            var targetBuf = new StringBuilder(MaxPathChars);
            link.GetPath(targetBuf, targetBuf.Capacity, IntPtr.Zero, SlgpRawPath);
            var target = NormalizeExpandedPath(targetBuf.ToString());
            if (string.IsNullOrEmpty(target))
            {
                targetBuf.Clear();
                link.GetPath(targetBuf, targetBuf.Capacity, IntPtr.Zero, 0);
                target = NormalizeExpandedPath(targetBuf.ToString());
            }

            var workDirBuf = new StringBuilder(MaxPathChars);
            link.GetWorkingDirectory(workDirBuf, workDirBuf.Capacity);
            var workingDir = NormalizeExpandedPath(workDirBuf.ToString());

            var argsBuf = new StringBuilder(MaxPathChars);
            link.GetArguments(argsBuf, argsBuf.Capacity);
            var arguments = argsBuf.Length > 0 ? argsBuf.ToString().Trim() : null;

            if (string.IsNullOrEmpty(target) && string.IsNullOrEmpty(workingDir))
                return null;

            return new ShortcutInfo(lnkPath, target, workingDir, arguments);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (comObj is not null && Marshal.IsComObject(comObj))
            {
                try { Marshal.FinalReleaseComObject(comObj); } catch { }
            }
        }
    }

    private static string? NormalizeExpandedPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim());
        return string.IsNullOrWhiteSpace(expanded) ? null : expanded;
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}

/// <summary>
/// Scans Start Menu, Desktop, Pinned Taskbar shortcuts, and Windows Uninstall registry entries
/// to detect catalog apps that are already installed on the machine.
/// </summary>
public sealed partial class InstalledAppDiscoveryService
{
    private const string UninstallSubKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const int MaxPyAppifyAncestorDepth = 4;

    [GeneratedRegex(@"([A-Za-z]:[/\\](?:[^/\\:*?""<>|\r\n]+[/\\])*[^/\\:*?""<>|\r\n]+\.(?:exe|cmd|bat|lnk|msi))(?:,\d+)?", RegexOptions.IgnoreCase)]
    private static partial Regex ExePathRegex();

    private readonly IShortcutResolver _resolver;
    private readonly Func<IReadOnlyList<ShortcutSearchLocation>> _locationsProvider;
    private readonly Func<IReadOnlyList<string>> _installedDirectoriesProvider;

    public InstalledAppDiscoveryService(
        IShortcutResolver? resolver = null,
        Func<IReadOnlyList<ShortcutSearchLocation>>? locationsProvider = null,
        Func<IReadOnlyList<string>>? installedDirectoriesProvider = null)
    {
        _resolver = resolver ?? new WindowsShortcutResolver();
        _locationsProvider = locationsProvider ?? GetDefaultLocations;
        _installedDirectoriesProvider = installedDirectoriesProvider ?? GetUninstallRegistryDirectories;
    }

    public static IReadOnlyList<ShortcutSearchLocation> GetDefaultLocations()
    {
        var locations = new List<ShortcutSearchLocation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path, bool recursive)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full) && Directory.Exists(full))
                    locations.Add(new ShortcutSearchLocation(full, recursive));
            }
            catch
            {
                // Ignore invalid or inaccessible paths.
            }
        }

        // Pinned taskbar shortcuts
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            Add(Path.Combine(appData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"), recursive: false);
        }

        // Desktop (current user + public)
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), recursive: false);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), recursive: false);

        // Start Menu (current user + all users)
        Add(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), recursive: true);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), recursive: true);

        return locations;
    }

    /// <summary>Enumerates and resolves all .lnk shortcuts from Desktop, Start Menu, and Pinned Taskbar.</summary>
    public IReadOnlyList<ShortcutInfo> ScanShortcuts(CancellationToken cancellationToken = default)
    {
        var results = new List<ShortcutInfo>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var location in _locationsProvider())
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var lnkPath in EnumerateLnkFilesSafe(location.DirectoryPath, location.Recursive, cancellationToken))
            {
                if (!seenFiles.Add(lnkPath)) continue;
                var resolved = _resolver.Resolve(lnkPath);
                if (resolved is not null)
                    results.Add(resolved);
            }
        }

        return results;
    }

    /// <summary>
    /// Matches resolved shortcuts and Windows Uninstall registry locations against catalog manifests
    /// and returns detected local installs.
    /// </summary>
    public IReadOnlyList<DetectedInstalledApp> DiscoverApps(
        IReadOnlyList<ScriptManifest> catalog,
        IReadOnlyList<ShortcutInfo>? shortcuts = null,
        CancellationToken cancellationToken = default)
    {
        if (catalog.Count == 0) return Array.Empty<DetectedInstalledApp>();

        var resolvedShortcuts = shortcuts ?? ScanShortcuts(cancellationToken);
        var detected = new List<DetectedInstalledApp>();
        var matchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (resolvedShortcuts.Count > 0)
        {
            foreach (var app in MatchShortcutsToCatalog(catalog, resolvedShortcuts))
            {
                if (matchedIds.Add(app.ScriptId))
                    detected.Add(app);
            }
        }

        if (matchedIds.Count < catalog.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = catalog.Where(m => !matchedIds.Contains(m.Id)).ToList();
            var installedDirs = _installedDirectoriesProvider();
            if (installedDirs.Count > 0)
            {
                foreach (var app in MatchInstallDirectoriesToCatalog(remaining, installedDirs))
                {
                    if (matchedIds.Add(app.ScriptId))
                        detected.Add(app);
                }
            }
        }

        return detected;
    }

    public static IReadOnlyList<DetectedInstalledApp> MatchShortcutsToCatalog(
        IReadOnlyList<ScriptManifest> catalog,
        IReadOnlyList<ShortcutInfo> shortcuts)
    {
        var detected = new List<DetectedInstalledApp>();
        var matchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifest in catalog)
        {
            if (matchedIds.Contains(manifest.Id)) continue;

            var exeNames = GetManifestExecutableNames(manifest);
            if (exeNames.Count == 0 && !manifest.IsOkScript) continue;

            foreach (var shortcut in shortcuts)
            {
                if (exeNames.Count > 0 && !manifest.RequireRepositoryMatch)
                {
                    var installDir = TryMatchShortcut(manifest, exeNames, shortcut);
                    if (installDir is not null)
                    {
                        matchedIds.Add(manifest.Id);
                        detected.Add(new DetectedInstalledApp(manifest.Id, installDir, shortcut.ShortcutPath, DownloadSourceType.Local));
                        break;
                    }
                }

                if (manifest.IsOkScript)
                {
                    var pyAppifyDir = TryMatchPyAppifyShortcut(manifest, shortcut);
                    if (pyAppifyDir is not null)
                    {
                        matchedIds.Add(manifest.Id);
                        detected.Add(new DetectedInstalledApp(manifest.Id, pyAppifyDir, shortcut.ShortcutPath, DownloadSourceType.Local));
                        break;
                    }

                    var gitCheckoutDir = TryMatchGitCheckoutShortcut(manifest, shortcut);
                    if (gitCheckoutDir is not null)
                    {
                        matchedIds.Add(manifest.Id);
                        detected.Add(new DetectedInstalledApp(manifest.Id, gitCheckoutDir, shortcut.ShortcutPath, DownloadSourceType.GitCheckout));
                        break;
                    }
                }
            }
        }

        return detected;
    }

    /// <summary>
    /// Matches candidate install directories (for example from Windows Uninstall registry entries
    /// created by pyappify/NSIS installers) against catalog manifests.
    /// </summary>
    public static IReadOnlyList<DetectedInstalledApp> MatchInstallDirectoriesToCatalog(
        IReadOnlyList<ScriptManifest> catalog,
        IReadOnlyList<string> installDirectories)
    {
        if (catalog.Count == 0 || installDirectories.Count == 0)
            return Array.Empty<DetectedInstalledApp>();

        var validDirs = new List<string>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawDir in installDirectories)
        {
            if (string.IsNullOrWhiteSpace(rawDir)) continue;
            try
            {
                var full = Path.GetFullPath(rawDir.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!Directory.Exists(full) || IsTooBroadDirectory(full))
                    continue;
                if (seenDirs.Add(full))
                    validDirs.Add(full);
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        if (validDirs.Count == 0)
            return Array.Empty<DetectedInstalledApp>();

        var detected = new List<DetectedInstalledApp>();
        var matchedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var manifest in catalog)
        {
            if (matchedIds.Contains(manifest.Id)) continue;

            var candidates = manifest.GetExecutableCandidates();
            if (candidates.Count == 0) continue;

            foreach (var dir in validDirs)
            {
                if (!manifest.RequireRepositoryMatch && ContainsAnyExecutable(dir, candidates))
                {
                    matchedIds.Add(manifest.Id);
                    detected.Add(new DetectedInstalledApp(manifest.Id, dir, string.Empty, DownloadSourceType.Local));
                    break;
                }

                if (manifest.IsOkScript)
                {
                    var pyAppifyRoot = TryFindMatchingPyAppifyInstallRoot(dir, manifest);
                    if (pyAppifyRoot is not null)
                    {
                        matchedIds.Add(manifest.Id);
                        detected.Add(new DetectedInstalledApp(manifest.Id, pyAppifyRoot, string.Empty, DownloadSourceType.Local));
                        break;
                    }
                }
            }
        }

        return detected;
    }

    private static string? TryMatchPyAppifyShortcut(ScriptManifest manifest, ShortcutInfo shortcut)
    {
        foreach (var candidateDir in GetGitCandidateDirectories(shortcut))
        {
            var matchedRoot = TryFindMatchingPyAppifyInstallRoot(candidateDir, manifest);
            if (matchedRoot is not null)
                return matchedRoot;
        }

        return null;
    }

    private static string? TryFindMatchingPyAppifyInstallRoot(string startDir, ScriptManifest manifest)
    {
        var candidates = manifest.GetExecutableCandidates();
        if (candidates.Count == 0)
            return null;

        var current = startDir;
        for (var depth = 0; depth <= MaxPyAppifyAncestorDepth && !string.IsNullOrWhiteSpace(current); depth++)
        {
            if (IsTooBroadDirectory(current))
                break;

            var pyApp = PyAppifyUpdateService.FindApp(current);
            if (pyApp is not null &&
                DoesPyAppifyAppMatchManifest(pyApp, manifest) &&
                ContainsAnyExecutable(pyApp.InstallRoot, candidates))
            {
                return Path.GetFullPath(pyApp.InstallRoot);
            }

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private static bool DoesPyAppifyAppMatchManifest(PyAppifyApp app, ScriptManifest manifest)
    {
        if (manifest.RequireRepositoryMatch)
        {
            var repositories = GetManifestRepoIdentifiers(manifest).FullSlugs;
            bool Matches(string url) => TryExtractRepoSlug(url, out var slug, out _) && repositories.Contains(slug);

            try
            {
                if (app.IsPackage && app.ReadPackage().Repository is { Length: > 0 } repository)
                    return Matches(repository);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                return false;
            }

            return ReadPyAppifyGitUrls(app).Any(Matches);
        }

        var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest.Id };
        foreach (var candidate in manifest.GetExecutableCandidates())
        {
            var baseName = Path.GetFileNameWithoutExtension(candidate.Trim());
            if (!string.IsNullOrWhiteSpace(baseName))
                expectedNames.Add(baseName);
        }

        if (expectedNames.Contains(app.Name))
            return true;

        var pyAppifyName = ReadPyAppifyName(app.WorkingDir);
        if (!string.IsNullOrWhiteSpace(pyAppifyName) && expectedNames.Contains(pyAppifyName))
            return true;

        var (expectedSlugs, expectedRepoNames) = GetManifestRepoIdentifiers(manifest);
        if (expectedSlugs.Count > 0 || expectedRepoNames.Count > 0)
        {
            foreach (var gitUrl in ReadPyAppifyGitUrls(app))
            {
                if (!TryExtractRepoSlug(gitUrl, out var fullSlug, out var repoName))
                    continue;

                if (expectedSlugs.Contains(fullSlug) || expectedRepoNames.Contains(repoName))
                    return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ReadPyAppifyGitUrls(PyAppifyApp app)
    {
        var urls = new List<string>();
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(app.AppJsonPath));
            var profiles = root?["profiles"]?.AsArray();
            if (profiles is null) return urls;

            foreach (var node in profiles)
            {
                var gitUrl = (string?)node?["git_url"];
                if (!string.IsNullOrWhiteSpace(gitUrl))
                    urls.Add(gitUrl.Trim());
            }
        }
        catch
        {
            // Ignore malformed or unreadable app.json files.
        }

        return urls;
    }

    private static bool ContainsAnyExecutable(string folder, IReadOnlyList<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(Path.Combine(folder, candidate)))
                    return true;
            }
            catch
            {
                // Ignore invalid paths.
            }
        }
        return false;
    }

    public static IReadOnlyList<string> GetUninstallRegistryDirectories()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<string>();

        return GetUninstallRegistryDirectoriesWindows();
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> GetUninstallRegistryDirectoriesWindows()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? rawDir)
        {
            if (string.IsNullOrWhiteSpace(rawDir)) return;
            try
            {
                var trimmed = rawDir.Trim().Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrWhiteSpace(trimmed)) return;
                var full = Path.GetFullPath(trimmed);
                if (!IsTooBroadDirectory(full) && Directory.Exists(full) && seen.Add(full))
                    dirs.Add(full);
            }
            catch
            {
                // Ignore invalid or inaccessible paths.
            }
        }

        var scopes = new (RegistryHive Hive, RegistryView View)[]
        {
            (RegistryHive.CurrentUser, RegistryView.Registry64),
            (RegistryHive.CurrentUser, RegistryView.Registry32),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        };

        foreach (var (hive, view) in scopes)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstallKey = baseKey.OpenSubKey(UninstallSubKeyPath);
                if (uninstallKey is null) continue;

                foreach (var subKeyName in uninstallKey.GetSubKeyNames())
                {
                    try
                    {
                        using var entry = uninstallKey.OpenSubKey(subKeyName);
                        if (entry is null) continue;

                        TryAdd(entry.GetValue("InstallLocation") as string);

                        foreach (var valueName in new[] { "DisplayIcon", "UninstallString" })
                        {
                            var raw = entry.GetValue(valueName) as string;
                            if (string.IsNullOrWhiteSpace(raw)) continue;

                            var match = ExePathRegex().Match(raw);
                            if (!match.Success) continue;

                            TryAdd(Path.GetDirectoryName(match.Groups[1].Value));
                        }
                    }
                    catch
                    {
                        // Ignore unreadable subkey.
                    }
                }
            }
            catch
            {
                // Ignore inaccessible hive.
            }
        }

        return dirs;
    }

    private static bool IsTooBroadDirectory(string fullPath)
    {
        var trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(trimmed)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(trimmed, root, StringComparison.OrdinalIgnoreCase))
            return true;

        var specialFolders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };

        foreach (var special in specialFolders)
        {
            if (string.IsNullOrWhiteSpace(special)) continue;
            var specialTrimmed = special.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(trimmed, specialTrimmed, StringComparison.OrdinalIgnoreCase))
                return true;
            if (special == specialFolders[0] &&
                trimmed.StartsWith(specialTrimmed + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryMatchGitCheckoutShortcut(ScriptManifest manifest, ShortcutInfo shortcut)
    {
        foreach (var candidateDir in GetGitCandidateDirectories(shortcut))
        {
            if (ManifestService.ValidateGitCheckout(candidateDir) is not null)
                continue;

            if (DoesGitCheckoutMatchManifest(candidateDir, manifest))
                return Path.GetFullPath(candidateDir);
        }

        return null;
    }

    private static IEnumerable<string> GetGitCandidateDirectories(ShortcutInfo shortcut)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool TryAccept(string? dir, out string fullDir)
        {
            fullDir = string.Empty;
            if (string.IsNullOrWhiteSpace(dir)) return false;
            try
            {
                var candidate = Path.GetFullPath(dir.Trim());
                if (Directory.Exists(candidate) && seen.Add(candidate))
                {
                    fullDir = candidate;
                    return true;
                }
            }
            catch
            {
                // Ignore malformed paths.
            }
            return false;
        }

        if (TryAccept(shortcut.WorkingDirectory, out var workDir))
            yield return workDir;

        if (!string.IsNullOrWhiteSpace(shortcut.TargetPath))
        {
            var targetDir = Path.GetDirectoryName(shortcut.TargetPath);
            // Shortcuts to a venv interpreter look like <repo>\.venv\Scripts\pythonw.exe.
            if (!string.IsNullOrWhiteSpace(targetDir) &&
                string.Equals(Path.GetFileName(targetDir), "Scripts", StringComparison.OrdinalIgnoreCase))
            {
                var venvDir = Path.GetDirectoryName(targetDir);
                var repoDir = string.IsNullOrWhiteSpace(venvDir) ? null : Path.GetDirectoryName(venvDir);
                if (TryAccept(repoDir, out var resolvedRepo))
                    yield return resolvedRepo;
            }

            if (TryAccept(targetDir, out var resolvedTargetDir))
                yield return resolvedTargetDir;
        }

        foreach (var scriptDir in ExtractPythonScriptDirectories(shortcut.Arguments, shortcut.WorkingDirectory))
        {
            if (TryAccept(scriptDir, out var resolvedScriptDir))
                yield return resolvedScriptDir;
        }
    }

    private static IEnumerable<string> ExtractPythonScriptDirectories(string? arguments, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(arguments)) yield break;

        foreach (var token in TokenizeArguments(arguments))
        {
            if (!token.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                continue;

            string? fullPath = null;
            try
            {
                if (Path.IsPathRooted(token))
                    fullPath = Path.GetFullPath(token);
                else if (!string.IsNullOrWhiteSpace(workingDirectory))
                    fullPath = Path.GetFullPath(Path.Combine(workingDirectory, token));
            }
            catch
            {
                continue;
            }

            var dir = string.IsNullOrWhiteSpace(fullPath) ? null : Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
                yield return dir;
        }
    }

    private static IEnumerable<string> TokenizeArguments(string arguments)
    {
        var i = 0;
        var length = arguments.Length;
        while (i < length)
        {
            while (i < length && char.IsWhiteSpace(arguments[i])) i++;
            if (i >= length) yield break;

            var quote = arguments[i] is '"' or '\'' ? arguments[i++] : '\0';
            var start = i;
            if (quote != '\0')
            {
                while (i < length && arguments[i] != quote) i++;
                yield return arguments[start..i];
                if (i < length) i++;
            }
            else
            {
                while (i < length && !char.IsWhiteSpace(arguments[i])) i++;
                yield return arguments[start..i];
            }
        }
    }

    private static bool DoesGitCheckoutMatchManifest(string checkoutDir, ScriptManifest manifest)
    {
        var (expectedSlugs, expectedRepoNames) = GetManifestRepoIdentifiers(manifest);

        if (expectedSlugs.Count > 0 || expectedRepoNames.Count > 0)
        {
            foreach (var remoteUrl in ReadGitRemoteUrls(checkoutDir, originOnly: manifest.RequireRepositoryMatch))
            {
                if (!TryExtractRepoSlug(remoteUrl, out var fullSlug, out var repoName))
                    continue;

                if (expectedSlugs.Contains(fullSlug) || (!manifest.RequireRepositoryMatch && expectedRepoNames.Contains(repoName)))
                    return true;
            }
        }

        if (manifest.RequireRepositoryMatch) return false;

        // Fallback for local-only git clones with no matching remote: match pyappify.yml top-level name.
        var pyAppifyName = ReadPyAppifyName(checkoutDir);
        if (!string.IsNullOrWhiteSpace(pyAppifyName))
        {
            if (string.Equals(pyAppifyName, manifest.Id, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrWhiteSpace(manifest.Executable))
            {
                var exeBaseName = Path.GetFileNameWithoutExtension(manifest.Executable.Trim());
                if (!string.IsNullOrWhiteSpace(exeBaseName) &&
                    string.Equals(pyAppifyName, exeBaseName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (HashSet<string> FullSlugs, HashSet<string> RepoNames) GetManifestRepoIdentifiers(ScriptManifest manifest)
    {
        var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repoNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFromUrlOrSlug(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (TryExtractRepoSlug(value, out var fullSlug, out var repoName))
            {
                slugs.Add(fullSlug);
                repoNames.Add(repoName);
            }
        }

        foreach (var source in manifest.GetDownloadSources())
        {
            if (source.Type == DownloadSourceType.GitHubRelease)
                AddFromUrlOrSlug(source.Repo);
        }

        AddFromUrlOrSlug(manifest.HomepageUrl);
        return (slugs, repoNames);
    }

    private static IReadOnlyList<string> ReadGitRemoteUrls(string checkoutDir, bool originOnly)
    {
        var configPath = ResolveGitConfigPath(checkoutDir);
        if (configPath is null || !File.Exists(configPath))
            return Array.Empty<string>();

        var urls = new List<string>();
        try
        {
            var inRemoteSection = false;
            foreach (var rawLine in File.ReadLines(configPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or ';')
                    continue;

                if (line[0] == '[')
                {
                    inRemoteSection = originOnly
                        ? line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase)
                        : line.StartsWith("[remote ", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inRemoteSection) continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line[..eq].Trim();
                if (!string.Equals(key, "url", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = line[(eq + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(value))
                    urls.Add(value);
            }
        }
        catch
        {
            // Ignore unreadable git config files.
        }

        return urls;
    }

    private static string? ResolveGitConfigPath(string checkoutDir)
    {
        var dotGit = Path.Combine(checkoutDir, ".git");
        if (Directory.Exists(dotGit))
            return Path.Combine(dotGit, "config");

        if (!File.Exists(dotGit))
            return null;

        try
        {
            // Worktrees and submodules store a "gitdir: <path>" pointer in .git.
            var firstLine = File.ReadLines(dotGit).FirstOrDefault()?.Trim();
            if (firstLine is null || !firstLine.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                return null;

            var rawGitDir = firstLine["gitdir:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(rawGitDir))
                return null;

            var gitDir = Path.IsPathRooted(rawGitDir)
                ? rawGitDir
                : Path.GetFullPath(Path.Combine(checkoutDir, rawGitDir));

            var commonDirFile = Path.Combine(gitDir, "commondir");
            if (File.Exists(commonDirFile))
            {
                var rawCommon = File.ReadAllText(commonDirFile).Trim();
                if (!string.IsNullOrWhiteSpace(rawCommon))
                {
                    var commonDir = Path.IsPathRooted(rawCommon)
                        ? rawCommon
                        : Path.GetFullPath(Path.Combine(gitDir, rawCommon));
                    var commonConfig = Path.Combine(commonDir, "config");
                    if (File.Exists(commonConfig))
                        return commonConfig;
                }
            }

            return Path.Combine(gitDir, "config");
        }
        catch
        {
            return null;
        }
    }

    private static bool TryExtractRepoSlug(string rawUrlOrSlug, out string fullSlug, out string repoName)
    {
        fullSlug = string.Empty;
        repoName = string.Empty;

        var value = rawUrlOrSlug.Trim();
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var queryOrHash = value.IndexOfAny(['?', '#']);
        if (queryOrHash >= 0)
            value = value[..queryOrHash];

        value = value.TrimEnd('/', '\\');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];

        // Normalize SCP-style SSH URLs (e.g. git@github.com:owner/repo).
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            var at = value.IndexOf('@');
            var colon = at >= 0 ? value.IndexOf(':', at + 1) : -1;
            if (colon > 0)
                value = value[(colon + 1)..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            value = uri.AbsolutePath;
        }

        var segments = value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            return false;

        var owner = segments[^2];
        var repo = segments[^1];
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
            return false;

        fullSlug = $"{owner}/{repo}";
        repoName = repo;
        return true;
    }

    private static string? ReadPyAppifyName(string checkoutDir)
    {
        var ymlPath = Path.Combine(checkoutDir, GitCheckoutService.PyAppifyYml);
        if (!File.Exists(ymlPath))
            return null;

        try
        {
            foreach (var rawLine in File.ReadLines(ymlPath))
            {
                if (rawLine.Length == 0 || char.IsWhiteSpace(rawLine[0]))
                    continue;

                var line = rawLine.Trim();
                if (!line.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                    continue;

                var value = line["name:".Length..].Trim();
                var commentIdx = value.IndexOf(" #", StringComparison.Ordinal);
                if (commentIdx >= 0)
                    value = value[..commentIdx].Trim();

                if (value.Length >= 2 &&
                    ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                {
                    value = value[1..^1];
                }

                return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
        catch
        {
            // Ignore unreadable pyappify.yml files.
        }

        return null;
    }

    private static string? TryMatchShortcut(
        ScriptManifest manifest,
        IReadOnlyList<string> exeNames,
        ShortcutInfo shortcut)
    {
        var targetFileName = string.IsNullOrWhiteSpace(shortcut.TargetPath)
            ? null
            : Path.GetFileName(shortcut.TargetPath);

        var targetMatchesExe = targetFileName is not null &&
            exeNames.Any(name => string.Equals(name, targetFileName, StringComparison.OrdinalIgnoreCase));

        var argsMentionExe = !string.IsNullOrWhiteSpace(shortcut.Arguments) &&
            exeNames.Any(name => shortcut.Arguments.Contains(name, StringComparison.OrdinalIgnoreCase));

        // 1. If the shortcut target itself matches the manifest executable (or queue executable),
        //    validate the target's folder (or its direct subfolder) via ManifestService.
        if (targetMatchesExe && !string.IsNullOrWhiteSpace(shortcut.TargetPath))
        {
            var targetDir = Path.GetDirectoryName(shortcut.TargetPath);
            if (!string.IsNullOrWhiteSpace(targetDir))
            {
                var matched = ManifestService.FindLocalInstallDirectory(manifest, targetDir);
                if (matched is not null) return matched;
            }
        }

        // 2. If the shortcut runs a wrapper (e.g. cmd.exe /c ok-ww.cmd) or sets a working directory
        //    pointing to the project's install folder, check WorkingDirectory directly.
        if (!string.IsNullOrWhiteSpace(shortcut.WorkingDirectory) &&
            (targetMatchesExe || argsMentionExe ||
             manifest.GetExecutableCandidates().Any(exe => File.Exists(Path.Combine(shortcut.WorkingDirectory, exe)))))
        {
            var matched = ManifestService.FindLocalInstallDirectory(manifest, shortcut.WorkingDirectory);
            if (matched is not null) return matched;
        }

        return null;
    }

    private static IReadOnlyList<string> GetManifestExecutableNames(ScriptManifest manifest)
    {
        var names = new List<string>(2 + manifest.AlternateExecutables.Count);
        foreach (var candidate in manifest.GetExecutableCandidates())
        {
            var fileName = Path.GetFileName(candidate.Trim());
            if (!string.IsNullOrWhiteSpace(fileName) &&
                !names.Contains(fileName, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(fileName);
            }
        }

        if (!string.IsNullOrWhiteSpace(manifest.QueueExecutable))
        {
            var queueFileName = Path.GetFileName(manifest.QueueExecutable.Trim());
            if (!string.IsNullOrWhiteSpace(queueFileName) &&
                !names.Contains(queueFileName, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(queueFileName);
            }
        }

        return names;
    }

    private static IEnumerable<string> EnumerateLnkFilesSafe(
        string directory,
        bool recursive,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory)) yield break;

        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*.lnk", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            if (!recursive) continue;

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    pending.Push(sub);
                }
            }
            catch
            {
                // Ignore inaccessible subdirectories.
            }
        }
    }
}
