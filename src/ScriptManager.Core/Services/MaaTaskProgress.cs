using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ScriptManager.Core.Services;

/// <summary>Reads only recent task events from this MAA installation. Never copies GUI log text into reports.</summary>
internal sealed partial class MaaTaskProgress
{
    private const int MaxBytes = 64 * 1024;
    private readonly string _path;
    private readonly DateTimeOffset _started;
    private int _reading;
    private long _offset;
    private DateTime _created;

    public MaaTaskProgress(string installDirectory, DateTimeOffset started)
    {
        _path = Path.Combine(installDirectory, "debug", "gui.log");
        _started = started;
        try
        {
            var file = new FileInfo(_path);
            if (!file.Exists) return;
            _created = file.CreationTimeUtc;
            _offset = file.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^\[(?<time>[\d :.-]{23})\]\[INF\]\[TaskQueueViewModel\]\s*(?:<\d+>\s*)?(?:开始行动|开始任务|完成任务|任务已全部完成)")]
    private static partial Regex ProgressLine();

    public DateTimeOffset? ReadLatest(DateTimeOffset now)
    {
        // Timer callbacks can overlap when the installation is on a slow drive.
        if (Interlocked.Exchange(ref _reading, 1) != 0) return null;
        try
        {
            using var file = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var created = File.GetCreationTimeUtc(file.SafeFileHandle);
            var length = file.Length;
            if (_created != created || length < _offset) _offset = 0;
            _created = created;
            if (length == _offset) return null;

            file.Position = Math.Max(_offset, length - MaxBytes);
            var bytes = new byte[length - file.Position];
            file.ReadExactly(bytes);
            // Leave a partially written line for the next check.
            var count = Array.LastIndexOf(bytes, (byte)'\n') + 1;
            _offset = file.Position - bytes.Length + count;
            DateTimeOffset? latest = null;
            foreach (var line in Encoding.UTF8.GetString(bytes, 0, count).Split('\n'))
            {
                var match = ProgressLine().Match(line.TrimStart('\uFEFF'));
                if (match.Success && DateTimeOffset.TryParseExact(match.Groups["time"].Value,
                        "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) &&
                    at >= _started && at <= now && (latest is null || at > latest))
                    latest = at;
            }
            return latest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Absent, locked or rotating logs provide no evidence of activity.
            return null;
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }
}
