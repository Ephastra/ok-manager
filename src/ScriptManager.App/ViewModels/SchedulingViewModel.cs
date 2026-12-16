using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Win32;

namespace ScriptManager.App.ViewModels;

public sealed record PowerActionOption(PostQueuePowerAction Action, string Label)
{
    public override string ToString() => Label;
}

public sealed record NumberChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Scheduling page: when the queue starts by itself (set times, on start-up, when idle), waking the PC
/// for scheduled runs, and what to do with the PC after the queue.
/// </summary>
public partial class SchedulingViewModel : ViewModelBase
{
    private readonly StateStoreService _stateStore;
    private readonly AppState _appState;
    private readonly DispatcherTimer _commitTimer;
    private readonly PowerCapabilities _capabilities = SystemPowerService.GetCapabilities();
    private bool _isLoading;

    public SchedulingViewModel(StateStoreService stateStore, AppState appState, PowerCountdownViewModel countdown)
    {
        _stateStore = stateStore;
        _appState = appState;
        Countdown = countdown;
        _commitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _commitTimer.Tick += async (_, _) =>
        {
            _commitTimer.Stop();
            await CommitTimesAsync();
        };

        _autoRunOptions = BuildAutoRunOptions();
        _selectedAutoRunOption = _autoRunOptions[0];
        _powerActions = BuildPowerActions();
        _selectedPowerAction = _powerActions[0];
        _wakeLeadOptions = BuildWakeLeadOptions();
        _selectedWakeLead = _wakeLeadOptions[1];
        _countdownOptions = BuildCountdownOptions();
        _selectedCountdown = _countdownOptions[1];
        ApplyLoadedState();
    }

    public PowerCountdownViewModel Countdown { get; }

    public const int MinuteStep = 10;
    private static readonly TimeSpan DefaultTime = new(4, 30, 0);

    /// <summary>Run the queue every day at <see cref="DailyTime"/>.</summary>
    [ObservableProperty]
    private bool _dailyRunEnabled;

    /// <summary>The daily run time, in 10-minute steps.</summary>
    [ObservableProperty]
    private TimeSpan? _dailyTime = DefaultTime;

    /// <summary>Rounds down to the 10-minute step the time picker offers.</summary>
    public static TimeSpan Snap(TimeSpan time)
        => new(time.Hours, time.Minutes / MinuteStep * MinuteStep, 0);

    /// <summary>The single daily entry as stored, from the page's current values.</summary>
    private List<ScheduledRunTime> CurrentTimes() => new()
    {
        new ScheduledRunTime
        {
            Enabled = DailyRunEnabled,
            Time = ScheduledRunTime.FormatTime(DailyTime ?? DefaultTime),
            Days = ScheduledRunTime.AllDays()
        }
    };

    partial void OnDailyRunEnabledChanged(bool value) => ScheduleCommit();

    partial void OnDailyTimeChanged(TimeSpan? value)
    {
        if (value is { } t && Snap(t) != t)
        {
            DailyTime = Snap(t);
            return;
        }
        ScheduleCommit();
    }

    /// <summary>Set by the main view model: how many projects the queue holds.</summary>
    public Func<int>? QueuedCountProvider { get; set; }

    // ---- Start-up & idle ----

    [ObservableProperty]
    private bool _autoStartWithWindows;

    [ObservableProperty]
    private string _autoStartError = string.Empty;

    [ObservableProperty]
    private IReadOnlyList<QueueAutoRunOption> _autoRunOptions;

    [ObservableProperty]
    private QueueAutoRunOption _selectedAutoRunOption;

    public QueueAutoRunMode AutoRunMode => SelectedAutoRunOption?.Mode ?? QueueAutoRunMode.Never;

    // ---- Wake ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWakeTimerWarning))]
    [NotifyPropertyChangedFor(nameof(ShowShutdownWakeWarning))]
    private bool _wakeToRun;

    [ObservableProperty]
    private IReadOnlyList<NumberChoice> _wakeLeadOptions;

    [ObservableProperty]
    private NumberChoice _selectedWakeLead;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWakeTimerWarning))]
    private WakeTimerState _wakeTimerState = WakeTimerState.Unknown;

    [ObservableProperty]
    private string _wakeError = string.Empty;

    public bool ShowWakeTimerWarning => WakeToRun && WakeTimerState is WakeTimerState.Disabled or WakeTimerState.ImportantOnly;

    public bool IsWakeTimersOk => WakeTimerState == WakeTimerState.Enabled;

    public string WakeTimerStatusText => WakeTimerState switch
    {
        WakeTimerState.Enabled => Loc.Get("Sched_WakeTimersOn"),
        WakeTimerState.Disabled => Loc.Get("Sched_WakeTimersOff"),
        WakeTimerState.ImportantOnly => Loc.Get("Sched_WakeTimersImportant"),
        _ => Loc.Get("Sched_WakeTimersUnknown")
    };

    [ObservableProperty]
    private bool _parallelExecution;

    private QueueEnvironment _parallelEnvironments = QueueEnvironment.All;

    public bool ParallelMainDesktop
    {
        get => _parallelEnvironments.HasFlag(QueueEnvironment.MainDesktop);
        set => SetParallelEnvironment(QueueEnvironment.MainDesktop, value);
    }

    public bool ParallelEmulator
    {
        get => _parallelEnvironments.HasFlag(QueueEnvironment.Emulator);
        set => SetParallelEnvironment(QueueEnvironment.Emulator, value);
    }

    public bool ParallelChildSession
    {
        get => _parallelEnvironments.HasFlag(QueueEnvironment.ChildSession);
        set => SetParallelEnvironment(QueueEnvironment.ChildSession, value);
    }

    public bool CanToggleMainDesktop => !ParallelMainDesktop || _parallelEnvironments == QueueEnvironment.All;
    public bool CanToggleEmulator => !ParallelEmulator || _parallelEnvironments == QueueEnvironment.All;
    public bool CanToggleChildSession => !ParallelChildSession || _parallelEnvironments == QueueEnvironment.All;

    private void UpdateParallelEnvironments(QueueEnvironment selection)
    {
        _parallelEnvironments = selection;
        OnPropertyChanged(nameof(ParallelMainDesktop));
        OnPropertyChanged(nameof(ParallelEmulator));
        OnPropertyChanged(nameof(ParallelChildSession));
        OnPropertyChanged(nameof(CanToggleMainDesktop));
        OnPropertyChanged(nameof(CanToggleEmulator));
        OnPropertyChanged(nameof(CanToggleChildSession));
    }

    private async void SetParallelEnvironment(QueueEnvironment environment, bool enabled)
    {
        var selection = enabled ? _parallelEnvironments | environment : _parallelEnvironments & ~environment;
        if (_isLoading || selection == _parallelEnvironments || !SchedulingSettings.IsValidSelection(selection)) return;
        UpdateParallelEnvironments(selection);
        _appState.Scheduling.ParallelEnvironments = selection;
        await SaveSettingsAsync();
    }

    async partial void OnParallelExecutionChanged(bool value)
    {
        if (_isLoading) return;
        _appState.Scheduling.ParallelExecution = value;
        _appState.Scheduling.ParallelEnvironments = _parallelEnvironments;
        await SaveSettingsAsync();
    }

    // ---- After the queue ----

    [ObservableProperty]
    private IReadOnlyList<PowerActionOption> _powerActions;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPowerAction))]
    [NotifyPropertyChangedFor(nameof(PowerActionHint))]
    [NotifyPropertyChangedFor(nameof(HasPowerActionHint))]
    [NotifyPropertyChangedFor(nameof(ShowShutdownWakeWarning))]
    private PowerActionOption _selectedPowerAction;

    [ObservableProperty]
    private bool _powerActionOnlyAfterAutoRun;

    [ObservableProperty]
    private IReadOnlyList<NumberChoice> _countdownOptions;

    [ObservableProperty]
    private NumberChoice _selectedCountdown;

    [ObservableProperty]
    private bool _exitAppOnQueueSuccess;

    [ObservableProperty]
    private bool _keepAwakeWhileRunning;

    public bool HasPowerAction => SelectedPowerAction.Action != PostQueuePowerAction.None;

    public bool ShowShutdownWakeWarning => WakeToRun && SelectedPowerAction.Action is PostQueuePowerAction.Shutdown;

    public string PowerActionHint => SelectedPowerAction.Action switch
    {
        PostQueuePowerAction.Sleep when !_capabilities.CanSleep => Loc.Get("Sched_HintSleepUnavailable"),
        PostQueuePowerAction.Sleep when _capabilities.IsModernStandby => Loc.Get("Sched_HintModernStandby"),
        PostQueuePowerAction.Sleep => Loc.Get("Sched_HintSleep"),
        PostQueuePowerAction.Hibernate when !_capabilities.CanHibernate => Loc.Get("Sched_HintHibernateUnavailable"),
        PostQueuePowerAction.Hibernate => Loc.Get("Sched_HintHibernate"),
        PostQueuePowerAction.Shutdown => Loc.Get("Sched_HintShutdown"),
        _ => string.Empty
    };

    public bool HasPowerActionHint => !string.IsNullOrEmpty(PowerActionHint);

    // ---- Overview ----

    [ObservableProperty]
    private bool _hasNextRun;

    [ObservableProperty]
    private string _nextRunText = string.Empty;

    [ObservableProperty]
    private string _nextRunRelativeText = string.Empty;

    [ObservableProperty]
    private string _nextRunDetailText = string.Empty;

    [ObservableProperty]
    private string _overviewWarning = string.Empty;


    /// <summary>One line for the queue bar: the next timed run and the action after it.</summary>
    [ObservableProperty]
    private string _summaryText = string.Empty;

    // ---- Events to the main view model ----

    public event Func<bool, Task<(bool Success, string? ErrorMessage)>>? AutoStartChanged;
    public event Action<QueueAutoRunMode>? AutoRunModeChanged;

    /// <summary>Scheduled times or wake settings changed and were saved: the wake task needs syncing.</summary>
    public event Action? ScheduleChanged;

    public event Action<PostQueuePowerAction>? PowerActionChanged;

    private static IReadOnlyList<QueueAutoRunOption> BuildAutoRunOptions() => new[]
    {
        new QueueAutoRunOption(QueueAutoRunMode.Never, Loc.Get("Queue_AutoRun_Never")),
        new QueueAutoRunOption(QueueAutoRunMode.ImmediateOnStart, Loc.Get("Queue_AutoRun_Immediate")),
        new QueueAutoRunOption(QueueAutoRunMode.After15MinutesOnStart, Loc.Get("Queue_AutoRun_After15Min")),
        new QueueAutoRunOption(QueueAutoRunMode.After1HourOnStart, Loc.Get("Queue_AutoRun_After1Hour")),
        new QueueAutoRunOption(QueueAutoRunMode.After15MinutesIdle, Loc.Get("Queue_AutoRun_After15MinIdle"))
    };

    private static IReadOnlyList<PowerActionOption> BuildPowerActions() =>
        new[]
        {
            PostQueuePowerAction.None, PostQueuePowerAction.Sleep, PostQueuePowerAction.Hibernate,
            PostQueuePowerAction.Shutdown
        }.Select(a => new PowerActionOption(a, PowerCountdownViewModel.ActionName(a))).ToArray();

    private static IReadOnlyList<NumberChoice> BuildWakeLeadOptions() =>
        ScheduledRunPlanner.WakeLeadMinuteOptions
            .Select(m => new NumberChoice(m, Loc.Format("Sched_MinutesBefore", m)))
            .ToArray();

    private static IReadOnlyList<NumberChoice> BuildCountdownOptions() => new[]
    {
        new NumberChoice(30, Loc.Format("Sched_Seconds", 30)),
        new NumberChoice(60, Loc.Format("Sched_Seconds", 60)),
        new NumberChoice(120, Loc.Format("Sched_Minutes", 2)),
        new NumberChoice(300, Loc.Format("Sched_Minutes", 5))
    };

    private static T Closest<T>(IReadOnlyList<T> options, int value, Func<T, int> key)
        => options.OrderBy(o => Math.Abs(key(o) - value)).First();

    /// <summary>Rebuilds the page from <see cref="AppState"/> (after the async startup load).</summary>
    public void ApplyLoadedState()
    {
        _isLoading = true;
        try
        {
            var s = _appState.Scheduling;
            AutoStartWithWindows = _appState.AutoStartWithWindows;
            SelectedAutoRunOption = AutoRunOptions.FirstOrDefault(o => o.Mode == _appState.QueueAutoRunMode) ?? AutoRunOptions[0];
            WakeToRun = s.WakeToRun;
            ParallelExecution = s.ActiveParallelEnvironments != QueueEnvironment.None;
            UpdateParallelEnvironments(SchedulingSettings.IsValidSelection(s.ParallelEnvironments)
                ? s.ParallelEnvironments : QueueEnvironment.All);
            SelectedWakeLead = Closest(WakeLeadOptions, s.WakeLeadMinutes, o => o.Value);
            SelectedPowerAction = PowerActions.FirstOrDefault(o => o.Action == s.PowerAction) ?? PowerActions[0];
            PowerActionOnlyAfterAutoRun = s.PowerActionOnlyAfterAutoRun;
            SelectedCountdown = Closest(CountdownOptions, s.PowerActionCountdownSeconds, o => o.Value);
            ExitAppOnQueueSuccess = s.ExitAppOnQueueSuccess;
            KeepAwakeWhileRunning = s.KeepAwakeWhileRunning;

            // One daily time; older state may hold several, of which the first is kept.
            var first = s.Times.FirstOrDefault();
            DailyRunEnabled = first?.Enabled ?? false;
            DailyTime = Snap(first?.TryGetTimeOfDay() ?? DefaultTime);
        }
        finally
        {
            _isLoading = false;
        }
        RefreshOverview();
    }

    public void RefreshLocalization()
    {
        _isLoading = true;
        try
        {
            var mode = AutoRunMode;
            var action = SelectedPowerAction.Action;
            var lead = SelectedWakeLead.Value;
            var countdown = SelectedCountdown.Value;
            AutoRunOptions = BuildAutoRunOptions();
            SelectedAutoRunOption = AutoRunOptions.First(o => o.Mode == mode);
            PowerActions = BuildPowerActions();
            SelectedPowerAction = PowerActions.First(o => o.Action == action);
            WakeLeadOptions = BuildWakeLeadOptions();
            SelectedWakeLead = WakeLeadOptions.First(o => o.Value == lead);
            CountdownOptions = BuildCountdownOptions();
            SelectedCountdown = CountdownOptions.First(o => o.Value == countdown);
        }
        finally
        {
            _isLoading = false;
        }

        OnPropertyChanged(nameof(WakeTimerStatusText));
        OnPropertyChanged(nameof(PowerActionHint));
        Countdown.RefreshLocalization();
        RefreshOverview();
    }

    /// <summary>Re-reads the power plan's wake timer setting (cheap; called when the page opens).</summary>
    public void RefreshWakeTimerState()
    {
        try
        {
            var (ac, _) = WakeTimerPolicy.Read();
            WakeTimerState = ac;
        }
        catch
        {
            WakeTimerState = WakeTimerState.Unknown;
        }
        OnPropertyChanged(nameof(WakeTimerStatusText));
        OnPropertyChanged(nameof(IsWakeTimersOk));
        RefreshOverview();
    }

    /// <summary>Updates the "next run" card and the queue bar summary.</summary>
    public void RefreshOverview()
    {
        var now = DateTime.Now;
        // The rows on the page, which may hold edits not saved yet.
        var next = ScheduledRunPlanner.NextRun(CurrentTimes(), now);
        var action = SelectedPowerAction.Action;

        HasNextRun = next is not null;
        if (next is { } n)
        {
            NextRunText = $"{DayLabel(n.Date, now.Date)} {n:HH:mm}";
            NextRunRelativeText = RelativeText(n - now);

            var parts = new List<string>();
            if (WakeToRun)
                parts.Add(Loc.Format("Sched_DetailWakeAt", n.AddMinutes(-SelectedWakeLead.Value).ToString("HH:mm")));
            parts.Add(action == PostQueuePowerAction.None
                ? Loc.Get("Sched_DetailThenNothing")
                : Loc.Format("Sched_DetailThen", PowerCountdownViewModel.ActionName(action)));
            NextRunDetailText = string.Join(" · ", parts);
            SummaryText = Loc.Format("Sched_QueueSummaryNext", NextRunText) +
                          (action == PostQueuePowerAction.None ? string.Empty : " · " + Loc.Format("Sched_DetailThen", PowerCountdownViewModel.ActionName(action)));
        }
        else
        {
            NextRunText = Loc.Get("Sched_NoTimes");
            NextRunRelativeText = string.Empty;
            NextRunDetailText = AutoRunMode == QueueAutoRunMode.Never
                ? Loc.Get("Sched_NoTimesHint")
                : Loc.Format("Sched_StartupOnlyHint", SelectedAutoRunOption.Label);
            SummaryText = AutoRunMode == QueueAutoRunMode.Never
                ? (action == PostQueuePowerAction.None ? Loc.Get("Sched_QueueSummaryManual") : Loc.Format("Sched_QueueSummaryThen", PowerCountdownViewModel.ActionName(action)))
                : Loc.Format("Sched_QueueSummaryAuto", SelectedAutoRunOption.Label) +
                  (action == PostQueuePowerAction.None ? string.Empty : " · " + Loc.Format("Sched_DetailThen", PowerCountdownViewModel.ActionName(action)));
        }

        var anyAutomatic = next is not null || AutoRunMode != QueueAutoRunMode.Never;
        var queued = QueuedCountProvider?.Invoke() ?? 1;
        OverviewWarning = anyAutomatic && queued == 0
            ? Loc.Get("Sched_WarnQueueEmpty")
            : next is not null && WakeToRun && WakeTimerState is WakeTimerState.Disabled or WakeTimerState.ImportantOnly
                ? Loc.Get("Sched_WarnWakeTimersOff")
                : string.Empty;
    }

    private static string DayLabel(DateTime day, DateTime today)
    {
        if (day == today) return Loc.Get("Sched_Today");
        if (day == today.AddDays(1)) return Loc.Get("Sched_Tomorrow");
        return Loc.Get($"Sched_DayLong_{day.DayOfWeek}");
    }

    private static string RelativeText(TimeSpan span)
    {
        var minutes = (int)Math.Ceiling(span.TotalMinutes);
        if (minutes <= 1) return Loc.Get("Sched_InUnderMinute");
        if (minutes < 60) return Loc.Format("Sched_InMinutes", minutes);
        var days = minutes / (60 * 24);
        var hours = minutes / 60 % 24;
        var mins = minutes % 60;
        return days > 0
            ? Loc.Format("Sched_InDaysHours", days, hours)
            : Loc.Format("Sched_InHoursMinutes", hours, mins);
    }

    [RelayCommand]
    private void EnableWakeTimers()
    {
        WakeError = string.Empty;
        var (ok, error) = WakeTimerPolicy.Enable();
        if (!ok) WakeError = Loc.Format("Sched_WakeTimersEnableFailed", error ?? string.Empty);
        RefreshWakeTimerState();
    }

    private void ScheduleCommit()
    {
        if (_isLoading) return;
        _commitTimer.Stop();
        _commitTimer.Start();
        RefreshOverview();
    }

    /// <summary>Saves pending time edits now (on page leave and app exit).</summary>
    public async Task SaveNowAsync()
    {
        if (!_commitTimer.IsEnabled) return;
        _commitTimer.Stop();
        await CommitTimesAsync();
    }

    private async Task CommitTimesAsync()
    {
        var s = _appState.Scheduling;
        s.Times = CurrentTimes();
        // A slot that has just passed must not fire because it was added or edited.
        var now = DateTime.Now;
        if (ScheduledRunPlanner.FindDueSlot(s.Times, now, s.LastFiredSlot, ScheduledRunPlanner.CatchUpWindow) is { } due)
            s.LastFiredSlot = ScheduledRunPlanner.FormatSlot(due);
        await _stateStore.SaveAsync(_appState);
        RefreshOverview();
        ScheduleChanged?.Invoke();
    }

    private async Task SaveSettingsAsync(bool scheduleChanged = false)
    {
        await _stateStore.SaveAsync(_appState);
        RefreshOverview();
        if (scheduleChanged) ScheduleChanged?.Invoke();
    }

    async partial void OnAutoStartWithWindowsChanged(bool value)
    {
        OnPropertyChanged(nameof(PowerActionHint));
        OnPropertyChanged(nameof(HasPowerActionHint));
        if (_isLoading || _appState.AutoStartWithWindows == value) return;
        AutoStartError = string.Empty;
        _appState.AutoStartWithWindows = value;
        await SaveSettingsAsync();
        if (AutoStartChanged is not null)
        {
            var (success, error) = await AutoStartChanged(value);
            if (!success && !string.IsNullOrWhiteSpace(error))
                AutoStartError = Loc.Format("Settings_AutoStartSyncFailed", error);
        }
    }

    async partial void OnSelectedAutoRunOptionChanged(QueueAutoRunOption value)
    {
        if (_isLoading || value is null) return;
        _appState.QueueAutoRunMode = value.Mode;
        AutoRunModeChanged?.Invoke(value.Mode);
        await SaveSettingsAsync();
    }

    async partial void OnWakeToRunChanged(bool value)
    {
        if (_isLoading) return;
        _appState.Scheduling.WakeToRun = value;
        if (value) RefreshWakeTimerState();
        await SaveSettingsAsync(scheduleChanged: true);
    }

    async partial void OnSelectedWakeLeadChanged(NumberChoice value)
    {
        if (_isLoading || value is null) return;
        _appState.Scheduling.WakeLeadMinutes = value.Value;
        await SaveSettingsAsync(scheduleChanged: true);
    }

    async partial void OnSelectedPowerActionChanged(PowerActionOption value)
    {
        if (_isLoading || value is null) return;
        _appState.Scheduling.PowerAction = value.Action;
        PowerActionChanged?.Invoke(value.Action);
        await SaveSettingsAsync();
    }

    async partial void OnPowerActionOnlyAfterAutoRunChanged(bool value)
    {
        if (_isLoading) return;
        _appState.Scheduling.PowerActionOnlyAfterAutoRun = value;
        await SaveSettingsAsync();
    }

    async partial void OnSelectedCountdownChanged(NumberChoice value)
    {
        if (_isLoading || value is null) return;
        _appState.Scheduling.PowerActionCountdownSeconds = value.Value;
        await SaveSettingsAsync();
    }

    async partial void OnExitAppOnQueueSuccessChanged(bool value)
    {
        if (_isLoading) return;
        _appState.Scheduling.ExitAppOnQueueSuccess = value;
        await SaveSettingsAsync();
    }

    async partial void OnKeepAwakeWhileRunningChanged(bool value)
    {
        if (_isLoading) return;
        _appState.Scheduling.KeepAwakeWhileRunning = value;
        await SaveSettingsAsync();
    }
}
