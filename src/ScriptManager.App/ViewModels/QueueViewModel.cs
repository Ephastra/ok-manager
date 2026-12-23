using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.App.ViewModels;

public sealed record QueueAutoRunOption(QueueAutoRunMode Mode, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The run queue bar on the project page. Which projects run, and what, is chosen in each
/// project card's queue dropdown; the queue runs them in card order.
/// </summary>
public partial class QueueViewModel : ViewModelBase
{
    /// <summary>The Child Session, for the queue bar's "View Child Session" button (shown while connected).</summary>
    [ObservableProperty]
    private ChildSessionViewModel? _childSession;

    public QueueViewModel(PowerCountdownViewModel countdown)
    {
        Countdown = countdown;
        _queueStatusText = Loc.Get("Queue_Idle");
    }

    /// <summary>The countdown before the post-queue power action.</summary>
    public PowerCountdownViewModel Countdown { get; }

    /// <summary>The next automatic run and the action after the queue, from the scheduling page.</summary>
    [ObservableProperty]
    private string _scheduleSummaryText = string.Empty;

    public SchedulingViewModel? Scheduling { get; internal set; }
    public Action? OpenSchedulingHandler { get; set; }

    [RelayCommand]
    private void OpenScheduling() => OpenSchedulingHandler?.Invoke();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartQueue))]
    [NotifyPropertyChangedFor(nameof(CanStopQueue))]
    private bool _isQueueRunning;

    /// <summary>
    /// Stop was clicked and the queue is winding down: the stop button stays disabled until the queue has
    /// actually stopped, so it cannot be clicked again.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStopQueue))]
    [NotifyPropertyChangedFor(nameof(StopButtonText))]
    private bool _isStopping;

    public bool CanStopQueue => IsQueueRunning && !IsStopping;

    public string StopButtonText => Loc.Get(IsStopping ? "Queue_StoppingBtn" : "Queue_StopBtn");

    partial void OnIsQueueRunningChanged(bool value)
    {
        if (!value) IsStopping = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartQueue))]
    [NotifyPropertyChangedFor(nameof(QueuedCountText))]
    private int _queuedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueuedCountText))]
    private string? _scheduledRunLabel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQueueStatus))]
    private string _queueStatusText;

    /// <summary>The status line is hidden while it only says the queue is idle: the start button says that already.</summary>
    public bool ShowQueueStatus => !string.IsNullOrEmpty(QueueStatusText) && QueueStatusText != Loc.Get("Queue_Idle");

    /// <summary>A project is running on its own from its card's Run button; the queue waits for it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartQueue))]
    [NotifyPropertyChangedFor(nameof(StartButtonTooltip))]
    private bool _isSingleRunActive;

    /// <summary>Says why Start Queue is disabled while a project runs on its own.</summary>
    public string StartButtonTooltip => Loc.Get(IsSingleRunActive ? "Queue_StartBlockedTip" : "Sched_ManualHint");

    public bool CanStartQueue => !IsQueueRunning && !IsSingleRunActive && QueuedCount > 0;

    public string QueuedCountText => ScheduledRunLabel ?? (QueuedCount == 0
        ? Loc.Get("Queue_EmptyHint")
        : Loc.Format("Queue_QueuedOrder", QueuedCount));

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(QueuedCountText));
        OnPropertyChanged(nameof(StopButtonText));
        OnPropertyChanged(nameof(StartButtonTooltip));
        if (!IsQueueRunning)
        {
            QueueStatusText = Loc.Get("Queue_Idle");
        }
    }

    public Func<Task>? RunQueueHandler { get; set; }
    public Func<Task>? StopQueueHandler { get; set; }

    [RelayCommand]
    private async Task StartQueueAsync()
    {
        if (RunQueueHandler is not null)
        {
            await RunQueueHandler();
        }
    }

    [RelayCommand]
    private async Task StopQueueAsync()
    {
        if (!CanStopQueue) return;
        IsStopping = true;
        if (StopQueueHandler is not null)
        {
            await StopQueueHandler();
        }
    }
}
