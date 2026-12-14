using System.Text.Json;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>
/// Saved One-Dragon (一条龙) profiles of BetterGI. Profiles are stored as JSON files under
/// <c>User/OneDragon/*.json</c> with a top-level <c>Name</c> field; passing
/// <c>startOneDragon "&lt;Name&gt;"</c> runs that profile instead of BetterGI's active default.
/// </summary>
public static class BetterGiOneDragonService
{
    public const string StartOneDragonArgument = "startOneDragon";

    /// <summary>True when the queue starts the project with <c>startOneDragon</c>.</summary>
    public static bool SupportsProfiles(ScriptManifest manifest) =>
        manifest.QueueArguments?
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() is { } first &&
        string.Equals(first, StartOneDragonArgument, StringComparison.OrdinalIgnoreCase);

    /// <summary>One-Dragon profile names saved under <c>User/OneDragon/*.json</c>.</summary>
    public static IReadOnlyList<string> LoadProfileNames(string installDirectory)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(installDirectory)) return names;
        var oneDragonDir = Path.Combine(installDirectory, "User", "OneDragon");
        if (!Directory.Exists(oneDragonDir)) return names;

        try
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(oneDragonDir, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))
            {
                var name = ReadProfileName(file);
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name))
                    names.Add(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable User/OneDragon directory: list nothing; BetterGI runs its own default.
        }

        return names;
    }

    /// <summary>Appends the quoted profile name to <c>startOneDragon</c>.</summary>
    public static string AppendProfileArgument(string? arguments, string profileName)
    {
        var quoted = "\"" + profileName.Replace("\"", "\\\"") + "\"";
        return string.IsNullOrWhiteSpace(arguments)
            ? $"{StartOneDragonArgument} {quoted}"
            : $"{arguments.TrimEnd()} {quoted}";
    }

    private static string? ReadProfileName(string jsonFile)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonFile));
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Name", out var nameEl) &&
                nameEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(nameEl.GetString()))
            {
                return nameEl.GetString()!.Trim();
            }
        }
        catch
        {
            // Fall back to filename if JSON is malformed or unreadable.
        }
        return Path.GetFileNameWithoutExtension(jsonFile)?.Trim();
    }
}
