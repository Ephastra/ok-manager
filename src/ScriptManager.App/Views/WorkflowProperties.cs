using Avalonia.Controls;
using Avalonia.Layout;
using ScriptManager.Core.Workflows;

namespace ScriptManager.App.Views;

public partial class SchedulingView
{
    private void Add(Control control) => PropertiesPanel.Children.Add(control);

    private ComboBox Selector(IEnumerable<(string Id, string Label)> choices, string selected, Action<string> set)
    {
        var options = choices.ToList();
        var current = options.FindIndex(c => c.Id == selected);
        if (current < 0 && selected.Length > 0)
        {
            current = options.Count;
            options.Add((selected, T("⚠ 不可用：", "⚠ Missing: ", "⚠ 無法使用：") + selected));
        }
        var list = new ComboBox { ItemsSource = options.Select(o => o.Label).ToArray(), SelectedIndex = current };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            var next = options[list.SelectedIndex].Id;
            if (next == selected) return;
            selected = next; set(next); Changed();
        };
        return list;
    }
    private Button DeletePlanButton(WorkflowPlan p)
    {
        var confirm = false;
        var button = Btn(T("删除", "Delete", "刪除"), () => { });
        button.Classes.Add("danger");
        button.Click += (_, _) =>
        {
            if (W.IsRunning(p.Id)) { Message(T("请先停止计划", "Stop the workflow first", "請先停止計畫")); return; }
            var parent = W.Plans.FirstOrDefault(x => x != p && Calls(x.Blocks, p.Id));
            if (parent != null) { Message(T("被引用：", "Referenced by: ", "被引用：") + parent.Name); return; }
            if (!confirm)
            {
                confirm = true; button.Content = T("确认删除", "Confirm", "確認刪除");
                button.Classes.Remove("danger"); button.Classes.Add("remove"); return;
            }
            W.Plans.Remove(p);
            if (p.IsDefault) W.SetDefault(null);
            else W.Save();
            Select(W.Plans.FirstOrDefault());
        };
        return button;
    }
    private static bool Calls(IEnumerable<WorkflowBlock> blocks, string id) => blocks.Any(b =>
        b.Kind == WorkflowBlockKind.CallPlan && b.TargetPlanId == id || Calls(b.Children, id));
    private static string TriggerName(WorkflowTriggerKind kind) => kind switch
    {
        WorkflowTriggerKind.FirstStartOfDay => T("每日首次启动时", "First launch of the day", "每日首次啟動時"),
        WorkflowTriggerKind.AppStart => T("每次启动时", "Every launch", "每次啟動時"),
        WorkflowTriggerKind.Daily => T("定时", "Scheduled", "定時"),
        WorkflowTriggerKind.Idle => T("系统空闲", "System idle", "系統閒置"),
        _ => T("仅手动", "Manual", "僅手動")
    };
    private static string TriggerLabel(WorkflowTrigger t) => TriggerName(t.Kind) + (t.Kind switch
    {
        WorkflowTriggerKind.Daily => "  " + t.Time,
        WorkflowTriggerKind.Idle => $"  {t.IdleMinutes} min",
        _ => ""
    });
    private static string TriggerSummary(WorkflowPlan p)
    {
        var active = p.Triggers.Where(t => t.Enabled && t.Kind != WorkflowTriggerKind.Manual).ToList();
        return active.Count == 0 ? TriggerName(WorkflowTriggerKind.Manual) : TriggerLabel(active[0]) + (active.Count > 1 ? $" +{active.Count - 1}" : "");
    }
    private void RenderTrigger(WorkflowPlan plan)
    {
        var trigger = plan.Enabled ? plan.Triggers.FirstOrDefault(t => t.Enabled) : null;
        var kind = trigger?.Kind ?? WorkflowTriggerKind.Manual;
        var row = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        row.Children.Add(Text(T("触发条件", "Trigger", "觸發條件")));
        WorkflowTriggerKind[] kinds = [WorkflowTriggerKind.Manual, WorkflowTriggerKind.AppStart, WorkflowTriggerKind.FirstStartOfDay, WorkflowTriggerKind.Daily, WorkflowTriggerKind.Idle];
        var choices = kinds.Select(k => (k.ToString(), TriggerName(k)));
        var selector = Selector(choices, kind.ToString(), id =>
        {
            var next = Enum.Parse<WorkflowTriggerKind>(id);
            plan.Enabled = true; plan.OncePerDay = false;
            plan.Triggers = next == WorkflowTriggerKind.Manual ? [] : [new WorkflowTrigger
            {
                Kind = next, Time = trigger?.Time ?? "08:00", IdleMinutes = trigger?.IdleMinutes ?? 15
            }];
        });
        selector.MinWidth = 180;
        row.Children.Add(selector);
        Flow.Children.Add(row);
        if (trigger == null) return;
        if (trigger.StartDelayMinutes > 0)
            row.Children.Add(Text(T($"延迟 {trigger.StartDelayMinutes} 分钟", $"After {trigger.StartDelayMinutes} min", $"延遲 {trigger.StartDelayMinutes} 分鐘"), true));
        if (kind == WorkflowTriggerKind.Daily)
        foreach (var slot in plan.Triggers.Where(t => t.Kind == WorkflowTriggerKind.Daily && t.Enabled))
        {
            var line = row;
            if (slot != trigger)
            {
                line = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
                Flow.Children.Add(line);
            }
            TimeOnly.TryParse(slot.Time, out var time);
            var picker = new TimePicker { ClockIdentifier = "24HourClock", SelectedTime = time.ToTimeSpan() };
            picker.SelectedTimeChanged += (_, _) =>
            {
                if (picker.SelectedTime is not { } next) return;
                slot.Time = next.ToString(@"hh\:mm"); W.Save(); RenderPlans();
            };
            line.Children.Add(picker);
            if (slot.Days.Count < 7)
                line.Children.Add(Text(string.Join(" · ", slot.Days.Select(d => System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(d))), true));
        }
        if (kind == WorkflowTriggerKind.Idle)
        {
            var minutes = new NumericUpDown { Minimum = 1, Maximum = 1440, Value = trigger.IdleMinutes, Width = 120, FormatString = "0" };
            minutes.ValueChanged += (_, _) =>
            {
                if (minutes.Value is not { } n || n < 1 || n > 1440 || n != decimal.Truncate(n)) return;
                trigger.IdleMinutes = (int)n; W.Save(); RenderPlans();
            };
            row.Children.Add(minutes); row.Children.Add(Text(T("分钟", "min", "分鐘")));
            var once = new CheckBox { Content = T("每天一次", "Once per day", "每天一次"), IsChecked = plan.OncePerDay };
            once.Click += (_, _) => { plan.OncePerDay = once.IsChecked == true; W.Save(); };
            row.Children.Add(once);
        }
    }
}
