using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.App.Views;

public partial class QueueView : UserControl
{
    public QueueView()
    {
        InitializeComponent();
    }

    private void OnRunPlanClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button || DataContext is not QueueViewModel queue) return;
        // MenuFlyout builds its presenter before Opening. Populate it before the first ShowAt.
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        if (queue.Scheduling is { } scheduling)
        {
            foreach (var plan in scheduling.Groups)
            {
                var mode = Loc.Get(plan.IsTimeline ? "Plan_Timeline" : "Plan_Sequence");
                var item = new MenuItem { Header = $"{plan.DisplayName}  ·  {mode}" };
                if (plan.IsTimeline)
                {
                    var slots = plan.Times.Where(t => !t.Empty && t.Time.HasValue)
                        .GroupBy(t => t.Time!.Value).OrderBy(g => g.Key).ToList();
                    if (slots.Any(g => g.Any(t => t.Enabled)))
                    {
                        var all = new MenuItem { Header = Loc.Get("Queue_AllSlots") };
                        all.Click += async (_, _) => await scheduling.RunFromQueueAsync(plan);
                        item.Items.Add(all);
                        item.Items.Add(new Separator());
                    }
                    foreach (var slot in slots)
                    {
                        var names = slot.SelectMany(row => row.Chosen).Select(m => m.Project.Name).Distinct();
                        var choice = new MenuItem { Header = $"{ScheduledRunTime.FormatTime(slot.Key)}  ·  {string.Join(" + ", names)}" };
                        choice.Click += async (_, _) => await scheduling.RunFromQueueAsync(plan, slot.Key);
                        item.Items.Add(choice);
                    }
                    item.IsEnabled = slots.Count > 0;
                }
                else
                {
                    item.IsEnabled = plan.Steps.Any(row => !row.Empty);
                    item.Click += async (_, _) => await scheduling.RunFromQueueAsync(plan);
                }
                if (!item.IsEnabled) item.Header += $"  ·  {Loc.Get("Queue_NoTasks")}";
                menu.Items.Add(item);
            }
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = Loc.Get("Queue_NoPlans"), IsEnabled = false });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = Loc.Get("Queue_ManagePlans"), Command = queue.OpenSchedulingCommand });
        FlyoutBase.SetAttachedFlyout(button, menu);
        FlyoutBase.ShowAttachedFlyout(button);
    }
}
