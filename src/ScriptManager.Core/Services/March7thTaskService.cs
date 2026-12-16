using System.Text.Json;
using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

public sealed record March7thTask(string Id, string Name);

public static partial class March7thTaskService
{
    public const string DefaultId = "main";

    // Task IDs become positional arguments. Never accept switches or command fragments.
    [GeneratedRegex(@"\A[a-zA-Z0-9_][a-zA-Z0-9_-]*\z")]
    private static partial Regex TaskIdRegex();

    public static bool IsTaskId(string? id) => id is not null && TaskIdRegex().IsMatch(id);

    public static IReadOnlyList<March7thTask> ParseTasks(string output)
    {
        var tasks = new List<March7thTask>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !row.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                    continue;

                var taskId = id.GetString()!;
                var label = name.GetString()!.Trim();
                if (IsTaskId(taskId) && label.Length > 0 && seen.Add(taskId))
                    tasks.Add(new March7thTask(taskId, label));
            }
        }
        catch (JsonException)
        {
            return [];
        }
        return tasks;
    }

    public static async Task<IReadOnlyList<March7thTask>> LoadAsync(string installDirectory)
    {
        var cli = Path.Combine(installDirectory, "m7a.exe");
        if (!File.Exists(cli)) return [];

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var result = await ProcessRunner.RunAsync(cli, ["--list", "--json"], installDirectory,
                cancellationToken: timeout.Token).ConfigureAwait(false);
            return result.ExitCode == 0 ? ParseTasks(result.StdOut) : [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
