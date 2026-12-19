using System.Globalization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>A weekly wake-up: the local time of day and the weekdays it applies to.</summary>
public sealed record WakeTrigger(TimeSpan TimeOfDay, IReadOnlyList<DayOfWeek> Days);

/// <summary>
/// Pure rules for timed queue runs: when the next run is, which run is due now, and when to wake
/// the PC for them. All times are local wall-clock times.
/// </summary>
public static class ScheduledRunPlanner
{
    public static readonly int[] WakeLeadMinuteOptions = { 1, 2, 5, 10 };

    /// <summary>Store one trigger, keeping the chosen time available when switching back to daily runs.</summary>
    public static void SetStartRule(AppState state, QueueAutoRunMode mode, TimeSpan dailyTime, DateTime now)
    {
        var scheduled = mode == QueueAutoRunMode.Scheduled;
        state.QueueAutoRunMode = scheduled ? QueueAutoRunMode.Never : mode;
        var settings = state.Scheduling;
        settings.Times = [new ScheduledRunTime
        {
            Enabled = scheduled,
            Time = ScheduledRunTime.FormatTime(dailyTime)
        }];

        // Selecting a time already past today must not immediately run the queue.
        if (FindDueSlot(settings.Times, now, settings.LastFiredSlot) is { } due)
            settings.LastFiredSlot = FormatSlot(due);
    }

    public static string FormatSlot(DateTime slot)
        => slot.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);

    public static DateTime? TryParseSlot(string? text)
        => DateTime.TryParseExact(text, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var slot)
            ? slot
            : null;

    /// <summary>Slots of one entry in (<paramref name="fromExclusive"/>, <paramref name="toInclusive"/>].</summary>
    public static IEnumerable<DateTime> Occurrences(ScheduledRunTime entry, DateTime fromExclusive, DateTime toInclusive)
    {
        if (entry.ActiveTimeOfDay is not { } time)
            yield break;

        for (var day = fromExclusive.Date; day <= toInclusive.Date; day = day.AddDays(1))
        {
            if (!entry.Days.Contains(day.DayOfWeek)) continue;
            var slot = day + time;
            if (slot > fromExclusive && slot <= toInclusive)
                yield return slot;
        }
    }

    /// <summary>The first slot after <paramref name="now"/>, or null when nothing is scheduled.</summary>
    public static DateTime? NextRun(IEnumerable<ScheduledRunTime> times, DateTime now)
    {
        DateTime? best = null;
        foreach (var entry in times)
        {
            foreach (var slot in Occurrences(entry, now, now.AddDays(8)))
            {
                if (best is null || slot < best) best = slot;
                break;
            }
        }
        return best;
    }

    /// <summary>
    /// Catch up today's latest missed time only. Starting the app before today's run
    /// must never start the queue for an earlier date.
    /// </summary>
    public static DateTime? FindDueSlot(IEnumerable<ScheduledRunTime> times, DateTime now, string? lastFiredSlot)
    {
        var lastFired = TryParseSlot(lastFiredSlot);
        DateTime? due = null;
        foreach (var entry in times)
        {
            foreach (var slot in Occurrences(entry, now.Date.AddTicks(-1), now))
            {
                if (lastFired is { } last && slot <= last) continue;
                if (due is null || slot > due) due = slot;
            }
        }
        return due;
    }

    /// <summary>
    /// Wake-ups for the enabled entries, <paramref name="leadMinutes"/> before each run. A run shortly
    /// after midnight wakes the PC on the previous weekday.
    /// </summary>
    public static IReadOnlyList<WakeTrigger> BuildWakeTriggers(IEnumerable<ScheduledRunTime> times, int leadMinutes)
    {
        var lead = TimeSpan.FromMinutes(Math.Clamp(leadMinutes, 0, 60));
        var byTime = new SortedDictionary<TimeSpan, SortedSet<DayOfWeek>>();

        foreach (var entry in times)
        {
            if (entry.ActiveTimeOfDay is not { } time)
                continue;

            var wake = time - lead;
            var dayShift = 0;
            if (wake < TimeSpan.Zero)
            {
                wake += TimeSpan.FromDays(1);
                dayShift = -1;
            }

            if (!byTime.TryGetValue(wake, out var days))
                byTime[wake] = days = new SortedSet<DayOfWeek>();
            foreach (var day in entry.Days)
                days.Add((DayOfWeek)(((int)day + dayShift + 7) % 7));
        }

        return byTime.Select(kv => new WakeTrigger(kv.Key, kv.Value.ToList())).ToList();
    }

    /// <summary>True while waiting, awake, for a run that starts within <paramref name="window"/>.</summary>
    public static bool IsAwaitingRun(DateTime? nextRun, DateTime now, TimeSpan window)
        => nextRun is { } next && next > now && next - now <= window;
}
