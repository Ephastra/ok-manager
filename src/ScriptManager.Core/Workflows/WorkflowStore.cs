using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScriptManager.Core.Workflows;

public sealed class WorkflowStore(string directory)
{
    private readonly string _directory = Path.GetFullPath(directory);
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public List<WorkflowPlan> Load() => Read<List<WorkflowPlan>>("plans.json");
    public void Save(IEnumerable<WorkflowPlan> plans) => Write("plans.json", plans.ToList());
    internal Dictionary<string, DateOnly> LoadHistory() => Read<Dictionary<string, DateOnly>>("schedule.json");
    internal void SaveHistory(Dictionary<string, DateOnly> history) => Write("schedule.json", history);

    private T Read<T>(string file) where T : class, new()
    {
        lock (_gate)
        {
            var path = Path.Combine(_directory, file);
            if (!File.Exists(path)) return new T();
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options) ?? throw new JsonException(path);
        }
    }

    private void Write<T>(string file, T value)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, file);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, value, Options);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }
}
