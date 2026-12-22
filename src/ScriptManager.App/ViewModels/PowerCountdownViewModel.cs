using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.App.ViewModels;

/// <summary>
/// The countdown before the post-queue power action, shown in the queue bar, the scheduling page and a
/// small always-on-top window, so it can be cancelled from wherever the user is looking.
/// </summary>
public partial class PowerCountdownViewModel : ViewModelBase
{
    private readonly DispatcherTimer _timer;
    private DateTimeOffset _deadline;

    public PowerCountdownViewModel()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(Text))]
    [NotifyPropertyChangedFor(nameof(RunNowText))]
    private PostQueuePowerAction _action;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Text))]
    [NotifyPropertyChangedFor(nameof(Progress))]
    private int _remainingSeconds;

    [ObservableProperty]
    private int _totalSeconds = 1;

    [ObservableProperty]
    private bool _isActive;

    public string Title => Loc.Format("Sched_CountdownTitle", ActionName(Action));
    public string Text => Loc.Format("Sched_CountdownText", ActionName(Action).ToLowerInvariant(), RemainingSeconds);
    public string RunNowText => Loc.Format("Sched_CountdownRunNow", ActionName(Action));
    public double Progress => TotalSeconds <= 0 ? 0 : 100.0 * RemainingSeconds / TotalSeconds;

    /// <summary>Runs the action when the countdown ends or the user chooses to do it now.</summary>
    public Func<PostQueuePowerAction, Task>? ExecuteHandler { get; set; }

    /// <summary>Raised when the user (or new activity) cancels the countdown.</summary>
    public event Action<PostQueuePowerAction>? Cancelled;

    public static string ActionName(PostQueuePowerAction action) => action switch
    {
        PostQueuePowerAction.Sleep => Loc.Get("Sched_Power_Sleep"),
        PostQueuePowerAction.Hibernate => Loc.Get("Sched_Power_Hibernate"),
        PostQueuePowerAction.Shutdown => Loc.Get("Sched_Power_Shutdown"),
        PostQueuePowerAction.Restart => Loc.Get("Child_RestartNowBtn"),
        PostQueuePowerAction.Exit => Loc.Get("Close_ExitApp"),
        _ => Loc.Get("Sched_Power_None")
    };

    public void Start(PostQueuePowerAction action, int seconds)
    {
        Action = action;
        TotalSeconds = Math.Max(1, seconds);
        RemainingSeconds = TotalSeconds;
        _deadline = DateTimeOffset.Now.AddSeconds(TotalSeconds);
        IsActive = true;
        _timer.Start();
    }

    /// <summary>Stops a running countdown without performing the action.</summary>
    public bool CancelIfActive()
    {
        if (!IsActive) return false;
        _timer.Stop();
        IsActive = false;
        Cancelled?.Invoke(Action);
        return true;
    }

    public void RefreshLocalization()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(RunNowText));
    }

    private void Tick()
    {
        if (!IsActive) return;
        var left = (int)Math.Ceiling((_deadline - DateTimeOffset.Now).TotalSeconds);
        RemainingSeconds = Math.Max(0, left);
        if (left <= 0)
            _ = FireAsync();
    }

    private async Task FireAsync()
    {
        if (!IsActive) return;
        _timer.Stop();
        IsActive = false;
        if (ExecuteHandler is not null)
            await ExecuteHandler(Action);
    }

    [RelayCommand]
    private void Cancel() => CancelIfActive();

    [RelayCommand]
    private Task RunNow() => FireAsync();
}
