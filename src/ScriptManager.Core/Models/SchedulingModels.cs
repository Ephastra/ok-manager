using System.Globalization;
using System.Text.Json.Serialization;

namespace ScriptManager.Core.Models;

[Flags]
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum QueueEnvironment
{
    None = 0,
    MainDesktop = 1,
    Emulator = 2,
    ChildSession = 4,
    All = MainDesktop | Emulator | ChildSession
}

/// <summary>What to do with this PC once the queue has finished.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PostQueuePowerAction
{
    None,
    Sleep,
    Hibernate,
    Shutdown,
    Restart,
    Exit
}

/// <summary>One clock time at which the queue starts. The page offers every day only; <see cref="Days"/> stays for older state.</summary>
public sealed class ScheduledRunTime
{
    public bool Enabled { get; set; } = true;

    /// <summary>Local time of day, "HH:mm".</summary>
    public string Time { get; set; } = "04:30";

    /// <summary>Weekdays the time applies to. Empty means none (the entry never fires).</summary>
    public List<DayOfWeek> Days { get; set; } = AllDays();

    public static List<DayOfWeek> AllDays() => Enum.GetValues<DayOfWeek>().ToList();

    [JsonIgnore]
    public TimeSpan? ActiveTimeOfDay => Enabled && Days is { Count: > 0 } ? TryGetTimeOfDay() : null;

    public TimeSpan? TryGetTimeOfDay()
        => TimeSpan.TryParseExact(Time, @"hh\:mm", CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1)
            ? t
            : null;

    public static string FormatTime(TimeSpan time)
        => new TimeSpan(time.Hours, time.Minutes, 0).ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    public ScheduledRunTime Clone() => new()
    {
        Enabled = Enabled,
        Time = Time,
        Days = Days?.Distinct().ToList() ?? new()
    };
}

/// <summary>Timed queue runs, waking the PC for them, and the power action after a queue.</summary>
public sealed class SchedulingSettings
{
    public List<ScheduledRunTime> Times { get; set; } = new();

    public bool ParallelExecution { get; set; }
    public QueueEnvironment ParallelEnvironments { get; set; } = QueueEnvironment.All;

    [JsonIgnore]
    public QueueEnvironment ActiveParallelEnvironments =>
        ParallelExecution && IsValidSelection(ParallelEnvironments) ? ParallelEnvironments : QueueEnvironment.None;

    public static bool IsValidSelection(QueueEnvironment selection) =>
        selection is QueueEnvironment.All
            or (QueueEnvironment.MainDesktop | QueueEnvironment.Emulator)
            or (QueueEnvironment.MainDesktop | QueueEnvironment.ChildSession)
            or (QueueEnvironment.Emulator | QueueEnvironment.ChildSession);

    /// <summary>Wake this PC from sleep or hibernation shortly before each scheduled run.</summary>
    public bool WakeToRun { get; set; }

    /// <summary>Minutes before a scheduled run to wake the PC.</summary>
    public int WakeLeadMinutes { get; set; } = 2;

    public PostQueuePowerAction PowerAction { get; set; } = PostQueuePowerAction.None;

    /// <summary>Apply <see cref="PowerAction"/> only to queues started automatically (by a schedule or on start-up).</summary>
    public bool PowerActionOnlyAfterAutoRun { get; set; }

    /// <summary>Seconds the user has to cancel the power action.</summary>
    public int PowerActionCountdownSeconds { get; set; } = 60;

    /// <summary>Exit the app automatically when a queue run completes with no failures.</summary>
    public bool ExitAppOnQueueSuccess { get; set; }

    /// <summary>Keep the PC and display from sleeping while the queue runs.</summary>
    public bool KeepAwakeWhileRunning { get; set; } = true;

    /// <summary>The last scheduled slot that fired, "yyyy-MM-ddTHH:mm" local time, so a slot never runs twice.</summary>
    public string? LastFiredSlot { get; set; }

    public SchedulingSettings Clone() => new()
    {
        Times = Times?.Select(t => t.Clone()).ToList() ?? new(),
        ParallelExecution = ParallelExecution,
        ParallelEnvironments = ParallelEnvironments,
        WakeToRun = WakeToRun,
        WakeLeadMinutes = WakeLeadMinutes,
        PowerAction = PowerAction,
        PowerActionOnlyAfterAutoRun = PowerActionOnlyAfterAutoRun,
        PowerActionCountdownSeconds = PowerActionCountdownSeconds,
        ExitAppOnQueueSuccess = ExitAppOnQueueSuccess,
        KeepAwakeWhileRunning = KeepAwakeWhileRunning,
        LastFiredSlot = LastFiredSlot
    };

    public bool ShouldStartPowerCountdown(bool isAutomatic, bool wasCancelled, int ranItemCount) =>
        !wasCancelled && ranItemCount > 0 && PowerAction != PostQueuePowerAction.None &&
        (isAutomatic || !PowerActionOnlyAfterAutoRun);

    /// <summary>Returns true when the app should exit after a queue run finishes.</summary>
    public bool ShouldExitAppAfterQueue(bool wasCancelled, bool anyFailed, int ranItemCount, bool powerActionScheduled) =>
        ExitAppOnQueueSuccess && !wasCancelled && !anyFailed && ranItemCount > 0 && !powerActionScheduled;
}
