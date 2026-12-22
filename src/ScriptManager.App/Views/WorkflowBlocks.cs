using ScriptManager.Core.Models;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Workflows;
using Kind = ScriptManager.Core.Workflows.WorkflowBlockKind;

namespace ScriptManager.App.Views;

public partial class SchedulingView
{
    private static string KindName(Kind k) => k switch
    {
        Kind.Project => T("项目任务", "Project", "專案任務"),
        Kind.Delay => T("等待时长", "Wait", "等待時長"),
        Kind.WaitUntil => T("等待至指定时间", "Wait until", "等待至指定時間"),
        Kind.Parallel => T("并行组", "Parallel", "並行組"),
        Kind.CallPlan => T("调用计划", "Run workflow", "呼叫計畫"),
        Kind.Notify => T("发送通知", "Notify", "傳送通知"),
        Kind.Exit => T("退出管家", "Exit manager", "退出管家"),
        Kind.Shutdown => T("关机", "Shut down", "關機"),
        Kind.Restart => T("重启", "Restart", "重新啟動"),
        Kind.Sleep => T("睡眠", "Sleep", "睡眠"),
        Kind.Hibernate => T("休眠", "Hibernate", "休眠"),
        _ => k.ToString()
    };
    private static IEnumerable<(string Id, string Label)> Locations(ScriptItemViewModel script)
    {
        if (script.SupportsChildSession) yield return ("childSession", T("子会话", "Child session", "子工作階段"));
        if (script.SupportsDesktop) yield return ("desktop", T("主桌面", "Desktop", "主桌面"));
        if (script.SupportsEmulator)
            foreach (var target in script.EmulatorTargetOptions) yield return ("emulator:" + target.InstanceKey, target.DisplayName);
    }
    private string Summary(WorkflowBlock block, ScriptItemViewModel? script) => block.Kind switch
    {
        Kind.Project when script != null => string.Join(" · ", new[] {
            script.QueueTaskOptions.FirstOrDefault(o => o.StateValue == block.TaskId)?.Label ?? block.TaskId,
            script.March7thAccountOptions.FirstOrDefault(o => (o.Value ?? "") == block.AccountId)?.Label ?? block.AccountId,
            Locations(script).FirstOrDefault(l => l.Id == block.Location).Label ?? "⚠ " + block.Location
        }.Where(s => !string.IsNullOrEmpty(s))),
        Kind.Project => "⚠ " + block.ScriptId,
        Kind.WaitUntil => block.WaitTime.ToString("HH:mm"),
        Kind.Delay => $"{block.DelaySeconds} s",
        Kind.Parallel => $"{block.Children.Count} " + T("个操作", "actions", "個操作"),
        Kind.CallPlan => W.Plans.FirstOrDefault(p => p.Id == block.TargetPlanId)?.Name ?? T("⚠ 未选择计划", "⚠ Select workflow", "⚠ 未選計畫"),
        Kind.Notify => block.Message,
        _ => ""
    };
    private readonly object _taskPicker = new();

    private void RenderBlocks(List<WorkflowBlock> list)
    {
        var rows = new List<Grid>();
        foreach (var group in list)
        {
            var handle = new Border { Background = Avalonia.Media.Brushes.Transparent, Padding = new Thickness(0,5,10,5),
                Child = Text($"⠿   {rows.Count + 1:D2}") };
            if (group.Kind != Kind.Parallel)
            {
                var end = Power(group.Kind) || group.Kind == Kind.Exit;
                var action = new Border { Child = Member(list, group, end ? Text(T("结束", "End", "結束"), true) : handle) };
                action.Classes.Add("step");
                if (end) Flow.Children.Add(action); else AddRow(group, handle, action);
                continue;
            }
            var items = group.Children;
            var label = Text(items.Count > 1 ? T($"并行 · {items.Count} 项", $"Parallel · {items.Count}", $"並行 · {items.Count} 項")
                : T("任务组", "Group", "任務組"), true);
            var add = Btn(T("＋ 添加任务", "+ Add task", "＋ 新增任務"), () => Pick(items));
            var remove = Btn(T("删除组", "Delete group", "刪除組"), () => { });
            add.Classes.Add("secondary"); remove.Classes.Add("danger");
            var confirm = false;
            remove.Click += (_, _) =>
            {
                if (!confirm && items.Count > 0)
                {
                    confirm = true; remove.Classes.Remove("danger"); remove.Content = T("确认删除组", "Confirm", "確認刪除組"); remove.Classes.Add("remove"); return;
                }
                list.Remove(group); CloseEditor(); Changed();
            };
            var content = new StackPanel { Spacing = 10, Children = { Row("Auto,*,Auto,Auto", handle, label, add, remove) } };
            foreach (var step in items)
            {
                content.Children.Add(new Separator());
                var grip = new Border { Child = Text("⠿", true), Padding = new Thickness(5, 8),
                    Background = Avalonia.Media.Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeAll) };
                ToolTip.SetTip(grip, T("拖到组内移动，拖到组间新建组", "Drop inside a group to move, between groups to split", "拖到組內移動，拖到組間新增組"));
                var member = Row("Auto,*", grip, Member(items, step));
                member.Tag = step;
                content.Children.Add(member);
                EnableTaskDrag(grip, rows, group, step);
            }
            var card = new Border { Child = content }; card.Classes.Add("step");
            if (_editor == items || _block != null && items.Contains(_block)) card.Classes.Add("open");
            AddRow(group, handle, card); InsertEditor(items);
        }
        void AddRow(WorkflowBlock group, Border handle, Border card)
        {
            var row = new Grid { Tag = group, Children = { card } };
            rows.Add(row); Flow.Children.Add(row);
            EnableDrag(handle, rows, index =>
            {
                if (index < 0 || rows[index].Tag is not WorkflowBlock target || target == group) return;
                var to = list.IndexOf(target);
                list.Remove(group); list.Insert(to, group); CloseEditor(); Changed();
            });
        }
    }
    private Control Member(List<WorkflowBlock> list, WorkflowBlock b, Control? leading = null)
    {
        var script = b.Kind == Kind.Project ? W.Scripts.Scripts.FirstOrDefault(s => s.Id == b.ScriptId) : null;
        var open = b == _block;
        void ToggleDetails() { if (open) CloseEditor(); else EditBlock(list, b); }
        var name = script?.CardTitle ?? KindName(b.Kind);
        if (script != null && list.Count(x => x.ScriptId == b.ScriptId) > 1)
            name += $" · {list.TakeWhile(x => x != b).Count(x => x.ScriptId == b.ScriptId) + 1}";
        var title = Text(name);
        title.FontWeight = Avalonia.Media.FontWeight.SemiBold; title.FontSize = 15;
        var status = Text("", true); _statuses[b.Id] = status;
        var labels = new StackPanel { Spacing = 3, Children = { title } };
        if (!b.Enabled) labels.Children.Add(Text(T("已停用", "Disabled", "已停用"), true));
        else if (script == null) labels.Children.Add(Text(Summary(b, script), true));
        labels.Children.Add(status);
        var body = Line(labels, ToggleDetails); body.Padding = new Thickness(4);
        body.Opacity = b.Enabled ? 1 : .55;
        Control prefix = leading ?? (b.Kind == Kind.Parallel ? Btn(_collapsed.Contains(b.Id) ? "▸" : "▾", () =>
        {
            if (!_collapsed.Add(b.Id)) _collapsed.Remove(b.Id); RenderFlow();
        }) : script == null ? Text((list.IndexOf(b) + 1).ToString("D2"), true)
            : new Image { Width = 38, Height = 38, Source = script.Icon });
        var arrow = Btn("", ToggleDetails); arrow.Classes.Add("quiet");
        arrow.Content = new PathIcon { Width = 12, Height = 8, Data = Avalonia.Media.Geometry.Parse(open ? "M0 7 L6 1 L12 7 L10.5 8.5 L6 4 L1.5 8.5 Z" : "M0 1 L6 7 L12 1 L10.5 0 L6 4.5 L1.5 0 Z") };
        var header = Row("Auto,*,Auto", prefix, body, arrow);
        var content = new StackPanel { Spacing = 10, Children = { header } };
        if (script != null)
        {
            var fields = ProjectFields(script, b);
            void LayoutFields()
            {
                var wide = header.Bounds.Width >= 480;
                if (wide == header.Children.Contains(fields)) return;
                if (wide)
                {
                    content.Children.Remove(fields);
                    header.ColumnDefinitions = new ColumnDefinitions("Auto,*,1.55*,Auto");
                    Grid.SetColumn(arrow, 3); Grid.SetColumn(fields, 2);
                    header.Children.Add(fields);
                }
                else
                {
                    header.Children.Remove(fields); content.Children.Insert(1, fields);
                    header.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
                    Grid.SetColumn(arrow, 2);
                }
            }
            content.Children.Add(fields); header.SizeChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(LayoutFields);
        }
        if (open)
        {
            var footer = new Border { Child = BuildDetails(list, b) };
            footer.Classes.Add("stepFooter"); content.Children.Add(footer);
        }
        return content;
    }
    private void EnableDrag(Border handle, List<Grid> rows, Action<int> move)
    {
        Grid? target = null;
        void Clear() { if (target != null) target.Opacity = 1; target = null; }
        handle.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed) return;
            e.Pointer.Capture(handle); e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured != handle) return;
            Clear();
            var y = e.GetPosition(Flow).Y;
            target = rows.MinBy(r => Math.Abs(r.Bounds.Y + r.Bounds.Height / 2 - y));
            if (target != null) target.Opacity = .45;
        };
        handle.PointerCaptureLost += (_, _) => Clear();
        handle.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Captured != handle) return;
            var index = target == null ? -1 : rows.IndexOf(target);
            e.Pointer.Capture(null); Clear(); move(index);
        };
    }
    private static WorkflowBlock ProjectStep(ScriptItemViewModel s) => new()
    {
        Kind = Kind.Project, ScriptId = s.Id, TaskId = s.RunTaskStateValue, TimeoutMinutes = s.QueueTimeoutStateValue,
        AccountId = s.March7thAccount ?? "", Location = Locations(s).FirstOrDefault().Id ?? ""
    };

    private void Pick(List<WorkflowBlock> list)
    {
        if (list == _plan!.Blocks)
        {
            if (!OpenEditor(T("添加操作", "Add action", "新增操作"), list)) return;
            var end = list.FindIndex(b => Power(b.Kind) || b.Kind == Kind.Exit);
            void Category(string label, params Kind[] kinds)
            {
                var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
                foreach (var kind in kinds)
                {
                    var button = Btn(KindName(kind), () =>
                    {
                        var step = new WorkflowBlock { Kind = kind };
                        list.Insert(end < 0 ? list.Count : end, step); W.Save(); EditBlock(list, step);
                    });
                    button.Classes.Add("secondary"); panel.Children.Add(button);
                }
                Add(Row("Auto,*", Text(label, true), panel));
            }
            Category(T("流程控制", "Flow", "流程控制"), Kind.Delay, Kind.WaitUntil, Kind.CallPlan, Kind.Notify);
            if (end < 0) Category(T("结束操作", "Finish", "結束操作"), Kind.Shutdown, Kind.Restart, Kind.Sleep, Kind.Hibernate, Kind.Exit);
            return;
        }
        PickTasks(_plan, list);
    }

    private void PickTasks(WorkflowPlan plan, List<WorkflowBlock>? members = null)
    {
        var anchor = (object?)members ?? _taskPicker;
        if (!OpenEditor(T("添加任务", "Add task", "新增任務"), anchor)) return;
        var feedback = Text(members == null
            ? T("选择项目，新建一个任务组。", "Select a project to start a new group.", "選擇專案，建立一個任務組。")
            : T("添加到当前组，可重复选择。", "Add to this group. Repeats are allowed.", "加入目前群組，可重複選擇。"), true);
        Add(feedback);
        void Insert(ScriptItemViewModel script)
        {
            var task = ProjectStep(script);
            if (members == null)
            {
                var end = plan.Blocks.FindIndex(b => Power(b.Kind) || b.Kind == Kind.Exit);
                plan.Blocks.Insert(end < 0 ? plan.Blocks.Count : end,
                    new WorkflowBlock { Kind = Kind.Parallel, Children = [task] });
                CloseEditor(); W.Save();
                return;
            }
            members.Add(task); Changed();
            var count = members.Count(x => x.ScriptId == script.Id);
            feedback.Text = T($"已添加 {script.CardTitle} · 本组共 {count} 个", $"Added {script.CardTitle} · {count} in this group", $"已新增 {script.CardTitle} · 本組共 {count} 個");
        }
        var search = new TextBox { PlaceholderText = T("搜索项目", "Find project", "搜尋專案") };
        var items = new StackPanel { Spacing = 3 };
        Add(search); Add(items);
        void Filter()
        {
            items.Children.Clear();
            var query = search.Text?.Trim() ?? "";
            foreach (var s in W.Scripts.Scripts.Where(s => $"{s.CardTitle} {s.Name} {s.Id}".Contains(query, StringComparison.CurrentCultureIgnoreCase)))
            {
                var avatar = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(7), ClipToBounds = true,
                    Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#188898A8")),
                    Child = s.Icon is { } icon ? new Image { Source = icon } : new TextBlock {
                        Text = s.CardTitle.FirstOrDefault().ToString(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
                var row = Row("Auto,*,Auto", avatar, Text(s.CardTitle), Text("＋"));
                row.ColumnSpacing = 12;
                items.Children.Add(Line(row, () => Insert(s)));
            }
            if (items.Children.Count == 0) items.Children.Add(Text(T("没有匹配的项目", "No matching projects", "沒有符合的專案"), true));
        }
        search.TextChanged += (_, _) => Filter(); Filter();
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_editor == anchor) items.BringIntoView(); }, Avalonia.Threading.DispatcherPriority.Loaded);
    }
    private static bool Power(Kind k) => k is Kind.Shutdown or Kind.Restart or Kind.Sleep or Kind.Hibernate;
    private IEnumerable<WorkflowPlan> CallTargets(WorkflowPlan origin)
    {
        var invalid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin.Id };
        // Exclude every direct and indirect caller, including calls nested in parallel groups.
        var queue = new Queue<string>(); queue.Enqueue(origin.Id);
        while (queue.TryDequeue(out var id))
            foreach (var plan in W.Plans)
                if (!invalid.Contains(plan.Id) && Calls(plan.Blocks, id) && invalid.Add(plan.Id)) queue.Enqueue(plan.Id);
        return W.Plans.Where(p => !invalid.Contains(p.Id));
    }
    private void EditBlock(List<WorkflowBlock> list, WorkflowBlock b)
    {
        _block = b;
        _editor = null; PropertiesPanel.Children.Clear();
        RenderFlow();
    }

    private StackPanel ProjectFields(ScriptItemViewModel script, WorkflowBlock b)
    {
        var fields = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        ComboBox Field(string caption, IEnumerable<(string Id, string Label)> options, string value, Action<string> set)
        {
            var box = Selector(options, value, set);
            box.HorizontalAlignment = HorizontalAlignment.Stretch;
            ToolTip.SetTip(box, caption);
            Avalonia.Automation.AutomationProperties.SetName(box, caption);
            return box;
        }
        var task = Field(T("任务 / 实例", "Task / instance", "任務 / 執行個體"), script.QueueTaskOptions.Where(o => o.MissingValue == null).Select(o => (o.StateValue, o.Label)), b.TaskId, v => b.TaskId = v);
        var location = Field(T("运行位置", "Location", "執行位置"), Locations(script), b.Location, v => b.Location = v);
        fields.Children.Add(Row("*,*", task, location));
        if (script.ShowMarch7thAccounts)
        {
            var caption = T("账号", "Account", "帳號");
            fields.Children.Add(Row("Auto,*", Text(caption, true), Field(caption, script.March7thAccountOptions.Select(o => (o.Value ?? "", o.Label)), b.AccountId, v => b.AccountId = v)));
        }
        return fields;
    }

    private Control BuildDetails(List<WorkflowBlock> list, WorkflowBlock b)
    {
        var details = new StackPanel { Spacing = 10 };
        _advanced = details;
        var terminal = Power(b.Kind) || b.Kind == Kind.Exit;
        if (terminal)
            Number(T("倒计时（秒）", "Countdown (seconds)", "倒數（秒）"), b.DelaySeconds, v => b.DelaySeconds = v, 600, 10);
        switch (b.Kind)
        {
            case Kind.WaitUntil:
                var picker = new TimePicker { ClockIdentifier = "24HourClock", SelectedTime = b.WaitTime.ToTimeSpan() };
                picker.SelectedTimeChanged += (_, _) => { if (picker.SelectedTime is { } value) { b.WaitTime = TimeOnly.FromTimeSpan(value); W.Save(); } };
                Field(T("本地时间（已过则等到明天）", "Local time (next occurrence)", "本地時間（已過則等到明天）"), picker);
                break;
            case Kind.Delay: Number(T("等待秒数", "Seconds", "等待秒數"), b.DelaySeconds, v => b.DelaySeconds = v); break;
            case Kind.Notify: Input(T("通知内容", "Message", "通知內容"), b.Message, v => b.Message = v); break;
            case Kind.CallPlan:
                Choice(T("目标计划", "Workflow", "目標計畫"), CallTargets(_plan!).Select(p => (p.Id, p.Name)), b.TargetPlanId, v => b.TargetPlanId = v);
                break;
            case Kind.Parallel:
                Add(Btn(T("＋ 并行操作", "+ Parallel action", "＋ 並行操作"), () => { _collapsed.Remove(b.Id); Pick(b.Children); })); break;
        }
        _advanced = null;
        var options = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        void Preset(IEnumerable<int> values, int current, Func<int,string> label, Action<int> set)
        {
            var choices = values.Append(current).Distinct().Select(n => (n.ToString(), label(n)));
            options.Children.Add(Selector(choices, current.ToString(), id => set(int.Parse(id))));
        }
        if (!terminal)
        {
            Preset(QueueTimeout.Presets, b.TimeoutMinutes, n => QueueTimeoutOption.For(n).Label, n => b.TimeoutMinutes = n);
            Preset([0,1,2,3,5,10], b.Retries, n => n == 0 ? T("不重试", "No retries", "不重試") : T($"重试 {n} 次", $"Retries: {n}", $"重試 {n} 次"), n => b.Retries = n);
            if (b.Retries > 0)
                Preset([0,5,10,30,60,120,300], b.RetryDelaySeconds, n => T($"间隔 {n} 秒", $"Delay: {n}s", $"間隔 {n} 秒"), n => b.RetryDelaySeconds = n);
        }
        var confirm = false;
        var remove = Btn(T("删除", "Delete", "刪除"), () => { });
        remove.Classes.Add("remove");
        remove.Click += (_, _) =>
        {
            if (!confirm) { confirm = true; remove.Content = T("确认删除", "Confirm", "確認刪除"); return; }
            var i = list.IndexOf(b);
            if (i < 0) return;
            list.RemoveAt(i);

            CloseEditor(); Changed();
        };
        details.Children.Add(Row("*,Auto", options, remove));
        return details;
    }
}