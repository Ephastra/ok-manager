using System.Text.Json;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>
/// Saved instances of MaaFramework launchers (MXU and MFAAvalonia). An instance is a named set of tasks
/// and settings made in the launcher; <c>--autostart -i &lt;name&gt;</c> runs that instance instead of the
/// launcher's own auto-run one.
/// </summary>
public static class MaaInstanceService
{
    public const string AutostartArgument = "--autostart";

    /// <summary>True when the queue starts the project with <c>--autostart</c>, the mode in which <c>-i</c> applies.</summary>
    public static bool SupportsInstances(ScriptManifest manifest) =>
        manifest.QueueArguments?
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(a => string.Equals(a, AutostartArgument, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Instance names saved by MXU or MFAAvalonia in <paramref name="installDirectory"/>, in the launcher's order.</summary>
    public static IReadOnlyList<string> LoadInstanceNames(string installDirectory)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(installDirectory)) return names;
        var configDir = Path.Combine(installDirectory, "config");
        if (!Directory.Exists(configDir)) return names;

        try
        {
            AddDistinct(names, ReadMxuInstances(configDir));
            AddDistinct(names, ReadMfaInstances(configDir).Select(i => i.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable config folder lists nothing; the project still runs its auto-run instance.
        }
        return names;
    }

    /// <summary>
    /// The instance to run when the queue item uses the launcher's default, or null to leave it to the launcher.
    /// MXU's <c>--autostart</c> without <c>-i</c> runs only the instance chosen as its auto-run one
    /// (<c>settings.autoStartInstanceId</c>); with none chosen it opens, runs nothing and never exits, so the queue
    /// waited forever (#50). Then the first saved instance is run instead. MFAAvalonia is left as it is.
    /// </summary>
    public static string? ResolveDefaultInstance(string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(installDirectory)) return null;
        var configDir = Path.Combine(installDirectory, "config");
        if (!Directory.Exists(configDir)) return null;

        try
        {
            var files = Directory.EnumerateFiles(configDir, "mxu*.json", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    return (name.Equals("mxu", StringComparison.OrdinalIgnoreCase) || name.StartsWith("mxu-", StringComparison.OrdinalIgnoreCase))
                           && !name.Contains("-unsaved-", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                using var doc = TryParse(file);
                if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                var root = doc.RootElement;
                if (!root.TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Array) continue;

                var saved = instances.EnumerateArray()
                    .Where(i => i.ValueKind == JsonValueKind.Object)
                    .Select(i => (
                        Id: i.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
                        Name: i.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null))
                    .Where(i => !string.IsNullOrWhiteSpace(i.Name))
                    .ToList();
                if (saved.Count == 0) continue;

                var autoStartId = root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object &&
                                  settings.TryGetProperty("autoStartInstanceId", out var a) && a.ValueKind == JsonValueKind.String
                    ? a.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(autoStartId) && saved.Any(i => string.Equals(i.Id, autoStartId, StringComparison.Ordinal)))
                    return null;

                return saved[0].Name;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable config: leave it to the launcher.
        }
        return null;
    }

    /// <summary>Adds <c>-i "name"</c> to the queue arguments.</summary>
    public static string AppendInstanceArgument(string? arguments, string instanceName)
    {
        var quoted = "\"" + instanceName.Replace("\"", "\\\"") + "\"";
        return string.IsNullOrWhiteSpace(arguments) ? $"-i {quoted}" : $"{arguments.TrimEnd()} -i {quoted}";
    }

    /// <summary>MXU: <c>config/mxu.json</c> or <c>config/mxu-&lt;project&gt;.json</c> with <c>instances[].name</c>.</summary>
    private static IEnumerable<string> ReadMxuInstances(string configDir)
    {
        var files = Directory.EnumerateFiles(configDir, "mxu*.json", SearchOption.TopDirectoryOnly)
            .Where(f =>
            {
                var name = Path.GetFileNameWithoutExtension(f);
                return (name.Equals("mxu", StringComparison.OrdinalIgnoreCase) || name.StartsWith("mxu-", StringComparison.OrdinalIgnoreCase))
                       && !name.Contains("-unsaved-", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            using var doc = TryParse(file);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            if (!doc.RootElement.TryGetProperty("instances", out var instances) || instances.ValueKind != JsonValueKind.Array) continue;
            foreach (var instance in instances.EnumerateArray())
            {
                if (instance.ValueKind == JsonValueKind.Object && instance.TryGetProperty("name", out var name) &&
                    name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
                    yield return name.GetString()!.Trim();
            }
        }
    }

    internal sealed record MfaInstance(string Id, string Name, string? AdbSerial);

    /// <summary>
    /// MFAAvalonia: one <c>config/instances/&lt;id&gt;.json</c> per instance with its <c>InstanceName</c>, ordered by
    /// <c>Instances.Order</c> in <c>config/config.json</c> when present.
    /// </summary>
    internal static IEnumerable<MfaInstance> ReadMfaInstances(string configDir)
    {
        var instancesDir = Path.Combine(configDir, "instances");
        if (!Directory.Exists(instancesDir)) return [];

        var byId = new Dictionary<string, MfaInstance>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(instancesDir, "*.json", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            using var doc = TryParse(file);
            var name = doc?.RootElement.ValueKind == JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("InstanceName", out var n) && n.ValueKind == JsonValueKind.String &&
                       !string.IsNullOrWhiteSpace(n.GetString())
                ? n.GetString()!.Trim()
                : id;
            var serial = doc?.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("AdbDevice", out var device) && device.ValueKind == JsonValueKind.Object &&
                         device.TryGetProperty("AdbSerial", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim()
                : null;
            byId[id] = new MfaInstance(id, name, serial);
        }

        var ordered = new List<MfaInstance>();
        using (var global = TryParse(Path.Combine(configDir, "config.json")))
        {
            if (global?.RootElement.ValueKind == JsonValueKind.Object &&
                global.RootElement.TryGetProperty("Instances.Order", out var order))
            {
                var ids = order.ValueKind switch
                {
                    JsonValueKind.Array => order.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
                    JsonValueKind.String => order.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                    _ => Enumerable.Empty<string>()
                };
                foreach (var id in ids)
                {
                    if (byId.Remove(id, out var instance)) ordered.Add(instance);
                }
            }
        }
        ordered.AddRange(byId.Values);
        return ordered;
    }

    private static JsonDocument? TryParse(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddDistinct(List<string> target, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (!target.Contains(name, StringComparer.Ordinal)) target.Add(name);
        }
    }
}
