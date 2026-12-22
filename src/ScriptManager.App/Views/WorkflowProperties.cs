using Avalonia.Controls;
using Avalonia.Layout;
using ScriptManager.Core.Workflows;

namespace ScriptManager.App.Views;

public partial class SchedulingView
{
    private Panel? _advanced;
    private void Add(Control control) => (_advanced ?? PropertiesPanel).Children.Add(control);
    private void Field(string caption, Control control)
    {
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        Add(new StackPanel { Width = _advanced is WrapPanel ? 150 : double.NaN, Spacing = 6, Children = { Text(caption, true), control } });
    }
    private void Input(string caption, string value, Action<string> set, bool required = false)
    {
        var box = new TextBox { Text = value };
        box.TextChanged += (_, _) =>
        {
            var next = box.Text ?? "";
            if (next == value || required && string.IsNullOrWhiteSpace(next)) return;
            value = next; set(next); if (_block == null) Changed(); else W.Save();
        };
        box.LostFocus += (_, _) => box.Text = value;
        Field(caption, box);
    }
    private void Number(string caption, int value, Action<int> set, int max = 4294967, int min = 0)
    {
        var box = new NumericUpDown { Minimum = min, Maximum = max, Increment = 1, Value = value, FormatString = "0" };
        box.ValueChanged += (_, _) =>
        {
            if (box.Value is not { } next || next < min || next > max || next != decimal.Truncate(next) || next == value) return;
            value = (int)next; set(value); if (_block == null) Changed(); else W.Save();
        };
        box.LostFocus += (_, _) => box.Value = value;
        Field(caption, box);
    }
    private void Toggle(string title, bool value, Action<bool> set)
    {
        var check = new CheckBox { Content = Text(title), IsChecked = value };
        check.Click += (_, _) => { set(check.IsChecked == true); Changed(); };
        Add(check);
    }
    private void Choice(string caption, IEnumerable<(string Id, string Label)> choices, string selected, Action<string> set) =>
        Field(caption, Selector(choices, selected, set));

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
    private void DeleteButton(string caption, Action remove)
    {
        var confirm = Btn(T("确认删除", "Confirm deletion", "確認刪除"), remove);
        confirm.IsVisible = false;
        Add(Btn(caption, () => confirm.IsVisible = !confirm.IsVisible)); Add(confirm);
    }
    private void EditPlan(WorkflowPlan p)
    {
        if (!OpenEditor(T("计划设置", "Workflow settings", "計畫設定"), p)) return;
        Input(T("名称", "Name", "名稱"), p.Name, v => p.Name = v, true);
        if (p.Triggers.Any(t => t.Kind == WorkflowTriggerKind.Idle))
            Toggle(T("每天一次", "Once per day", "每天一次"), p.OncePerDay, v => p.OncePerDay = v);
        Toggle(T("随 Windows 登录启动管家", "Start manager at login", "隨 Windows 登入啟動管家"), W.AutoStartWithWindows, v => W.AutoStartWithWindows = v);
        Add(Btn(T("复制计划", "Duplicate workflow", "複製計畫"), () => Create(p)));
        DeleteButton(T("删除计划", "Delete workflow", "刪除計畫"), () =>
        {
            if (W.IsRunning(p.Id)) { Message(T("请先停止计划", "Stop the workflow first", "請先停止計畫")); return; }
            var parent = W.Plans.FirstOrDefault(x => x != p && Calls(x.Blocks, p.Id));
            if (parent != null) { Message(T("被引用：", "Referenced by: ", "被引用：") + parent.Name); return; }
            W.Plans.Remove(p); Select(W.Plans.FirstOrDefault()); W.Save();
        });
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
        if (kind == WorkflowTriggerKind.Daily)
        {
            TimeOnly.TryParse(trigger.Time, out var time);
            var picker = new TimePicker { ClockIdentifier = "24HourClock", SelectedTime = time.ToTimeSpan() };
            picker.SelectedTimeChanged += (_, _) =>
            {
                if (picker.SelectedTime is not { } next) return;
                trigger.Time = next.ToString(@"hh\:mm"); W.Save(); RenderPlans();
            };
            row.Children.Add(picker);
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
        }
    }
}
