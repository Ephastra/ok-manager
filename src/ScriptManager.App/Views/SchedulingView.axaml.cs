using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ScriptManager.App.ViewModels;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Workflows;

namespace ScriptManager.App.Views;

public partial class SchedulingView : UserControl
{
    private WorkflowWorkspace? _workspace;
    private WorkflowWorkspace W => _workspace!;
    private WorkflowPlan? _plan;
    private WorkflowBlock? _block;
    private readonly HashSet<string> _collapsed = [];
    private readonly Dictionary<string, TextBlock> _statuses = [];
    private readonly Dictionary<string, TextBlock> _planStatuses = [];
    private Button? _run;
    private bool _attached;
    private static string T(string zh, string en, string tw) => Loc.CurrentLanguage switch
    {
        AppLanguage.En => en, AppLanguage.ZhHant => tw, _ => zh
    };

    public SchedulingView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => { _attached = true; Loc.LanguageChanged += Language; Bind(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Loc.LanguageChanged -= Language; Bind(); };
        DataContextChanged += (_, _) => Bind();
        SizeChanged += (_, _) => Navigation.Width = Bounds.Width < 724 ? 154 : 202;
        Search.TextChanged += (_, _) => RenderPlans();
        NewPlan.Click += (_, _) => Create(null);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && (_block != null || _editor != null)) { CloseEditor(); e.Handled = true; }
        };
    }

    private void Bind()
    {
        if (_workspace != null) _workspace.Updated -= OnUpdated;
        _workspace = _attached ? DataContext as WorkflowWorkspace : null;
        if (_workspace == null) return;
        W.Updated += OnUpdated;
        Select(W.Plans.FirstOrDefault(p => p.Id == _plan?.Id) ?? W.Plans.FirstOrDefault());
    }

    private void Language(AppLanguage _) => Select(_plan);
    private void OnUpdated()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(OnUpdated); return; }
        if (_workspace == null) return;
        if (_plan != null && !W.Plans.Contains(_plan) || _plan == null && W.Plans.Count > 0)
        { Select(W.Plans.FirstOrDefault()); return; }
        foreach (var (id, label) in _planStatuses) label.Text = W.Status(id);
        if (_plan == null) return;
        foreach (var (id, label) in _statuses)
        {
            label.Text = W.BlockStatus(_plan.Id, id);
            label.IsVisible = !string.IsNullOrEmpty(label.Text);
        }
        if (_run != null) _run.Content = W.IsRunning(_plan.Id) ? T("■ 停止", "■ Stop", "■ 停止") : T("▶ 运行", "▶ Run", "▶ 執行");
    }

    private static TextBlock Text(string value, bool small = false)
    {
        var label = new TextBlock { Text = value, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        if (small) label.Classes.Add("small");
        return label;
    }
    private static Button Btn(string value, Action click, string? tip = null)
    {
        var b = new Button { Content = value, VerticalAlignment = VerticalAlignment.Center };
        if (value is "＋" or "⋯" or "↑" or "↓" or "▸" or "▾") b.Classes.Add("quiet");
        b.Classes.Add("wf");
        if (tip != null) ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }
    private static Grid Row(string columns, params Control[] children)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(columns), ColumnSpacing = 5 };
        for (int i = 0; i < children.Length; i++) { Grid.SetColumn(children[i], i); g.Children.Add(children[i]); }
        return g;
    }
    private static Button Line(Control content, Action action, bool selected = false)
    {
        var button = Btn("", action);
        button.Content = content;
        button.Classes.Add("line");
        if (selected) button.Classes.Add("chosen");
        return button;
    }
    private void Message(string value = "") { Feedback.Text = value; Feedback.IsVisible = value.Length > 0; }
    private void Select(WorkflowPlan? plan)
    {
        _plan = plan;
        Message();
        Heading.Text = T("任务计划", "Workflows", "任務計畫");
        Search.PlaceholderText = T("搜索计划", "Find workflow", "搜尋計畫");
        ToolTip.SetTip(NewPlan, T("新建计划", "New workflow", "新增計畫"));
        FlowScroll.Offset = default;
        CloseEditor();
        RenderPlans();
    }
    private void Create(WorkflowPlan? source)
    {
        if (_workspace == null) return;
        var plan = source?.Duplicate() ?? new WorkflowPlan();
        var name = source == null ? T("新计划", "New workflow", "新計畫") : source.Name + T(" 副本", " copy", " 副本");
        plan.Name = name;
        for (int n = 2; W.Plans.Any(p => p.Name == plan.Name); n++) plan.Name = $"{name} {n}";
        plan.IsDefault = false;
        W.Plans.Add(plan);
        if (source == null && W.Plans.Count == 1) W.SetDefault(plan);
        else W.Save();
        Search.Text = "";
        Select(plan);
        Rename(plan);
    }
    private void RenderPlans()
    {
        PlansList.Children.Clear(); _planStatuses.Clear();
        if (_workspace == null) return;
        foreach (var plan in W.Plans.Where(p => p.Name.Contains(Search.Text?.Trim() ?? "", StringComparison.CurrentCultureIgnoreCase)))
        {
            var status = Text(W.Status(plan.Id), true);
            _planStatuses[plan.Id] = status;
            var detail = !plan.Enabled ? T("已暂停", "Paused", "已暫停") : TriggerSummary(plan);
            var title = Text(plan.Name);
            title.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
            var item = Line(new StackPanel { Spacing = 3, Children = { title, Text(detail, true), status } }, () => Select(plan), plan == _plan);
            item.Padding = new Thickness(12, 10, 40, 10);
            var tip = plan.IsDefault ? T("默认计划 · --run-queue", "Default workflow · --run-queue", "預設計畫 · --run-queue")
                : T("设为默认计划", "Set as default workflow", "設為預設計畫");
            var star = Btn("", () =>
            {
                if (_workspace == null || plan.IsDefault || !W.Plans.Contains(plan)) return;
                W.SetDefault(plan);
                RenderPlans();
            }, tip);
            star.Classes.Add("quiet");
            star.HorizontalAlignment = HorizontalAlignment.Right;
            star.VerticalAlignment = VerticalAlignment.Top;
            star.Margin = new Thickness(0, 5, 6, 0);
            star.Padding = new Thickness(6);
            star.Width = star.Height = 32;
            Avalonia.Automation.AutomationProperties.SetName(star, $"{tip} · {plan.Name}");
            var ink = Avalonia.Media.Brush.Parse(plan.IsDefault ? "#E9A408" : "#9299A3");
            star.Content = new Avalonia.Controls.Shapes.Path
            {
                Width = 18, Height = 18, Stretch = Avalonia.Media.Stretch.Uniform,
                Data = Avalonia.Media.Geometry.Parse("M12 2 L15.1 8.45 L22.2 9.4 L17 14.35 L18.3 21.4 L12 18 L5.7 21.4 L7 14.35 L1.8 9.4 L8.9 8.45 Z"),
                Stroke = ink, StrokeThickness = 1.5, StrokeJoin = Avalonia.Media.PenLineJoin.Round,
                Fill = plan.IsDefault ? ink : Avalonia.Media.Brushes.Transparent
            };
            PlansList.Children.Add(new Grid { Children = { item, star } });

        }
    }
    private void Changed()
    {
        if (_workspace == null) return;
        W.Save(); RenderPlans(); RenderFlow();
    }
    private readonly StackPanel PropertiesPanel = new() { Spacing = 12 };
    private readonly TextBlock _editorTitle = new() { FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private Border? _dropDown;
    private object? _editor;

    private void CloseEditor()
    {
        _block = null; _editor = null; PropertiesPanel.Children.Clear(); RenderFlow();
    }

    private bool OpenEditor(string title, object anchor)
    {
        if (_editor == anchor) { CloseEditor(); return false; }
        _block = null; _editor = anchor; PropertiesPanel.Children.Clear();
        _editorTitle.Text = title; Message();
        if (_dropDown == null)
        {
            var close = Btn("▴", CloseEditor); close.Classes.Add("quiet");
            _dropDown = new Border { Child = new StackPanel { Spacing = 12, Children = {
                Row("*,Auto", _editorTitle, close), PropertiesPanel } } };
            _dropDown.Classes.Add("step"); _dropDown.Classes.Add("open");
        }
        RenderFlow();
        Dispatcher.UIThread.Post(() => { if (_editor == anchor) _editorTitle.BringIntoView(); }, DispatcherPriority.Loaded);
        return true;
    }

    private void InsertEditor(object anchor)
    {
        if (_editor == anchor && _dropDown != null) Flow.Children.Add(_dropDown);
    }
    private async Task Run(WorkflowPlan plan, WorkflowBlock? block = null)
    {
        var workspace = W;
        Message();
        try
        {
            if (workspace.IsRunning(plan.Id)) { if (block == null) workspace.Stop(plan.Id); return; }
            await workspace.RunAsync(plan, block);
        }
        catch (Exception ex) { if (_plan == plan) Message(ex.Message); }
        finally { OnUpdated(); }
    }
    private void Rename(WorkflowPlan plan)
    {
        if (Toolbar.Children.FirstOrDefault() is not Grid row || row.Children[0] is TextBox) return;
        var workspace = W;
        var original = row.Children[0];
        var box = new TextBox { Text = plan.Name, HorizontalAlignment = HorizontalAlignment.Stretch };
        row.Children[0] = box;
        void Finish(bool save)
        {
            if (row.Children[0] != box) return;
            if (save && !string.IsNullOrWhiteSpace(box.Text))
            {
                plan.Name = box.Text.Trim(); ((TextBlock)((Button)original).Content!).Text = plan.Name;
                workspace.Save();
                if (_workspace == workspace) RenderPlans();
            }
            if (_attached) row.Children[0] = original;
        }
        box.LostFocus += (_, _) => Finish(true);
        box.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true; Finish(e.Key == Key.Enter);
        };
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
    }

    private void RenderFlow()
    {
        Toolbar.Children.Clear(); Flow.Children.Clear(); Footer.Children.Clear(); _statuses.Clear(); _run = null;
        if (_workspace == null) return;
        if (_plan is not { } p)
        {
            Flow.Children.Add(Text(T("从一个空白计划开始，添加操作后即可手动运行。", "Create a workflow and add actions to run it manually.", "從空白計畫開始，新增操作後即可手動執行。")));
            Flow.Children.Add(Btn(T("＋ 新建计划", "+ New workflow", "＋ 新增計畫"), () => Create(null)));
            return;
        }
        _run = Btn("", () => _ = Run(p)); _run.Classes.Add("accent");
        var title = Text(p.Name); title.MaxLines = 1; title.TextTrimming = TextTrimming.CharacterEllipsis; title.FontSize = 20; title.FontWeight = FontWeight.SemiBold;
        var copy = Btn(T("复制", "Copy", "複製"), () => Create(p)); copy.Classes.Add("secondary");
        var heading = Line(title, () => Rename(p));
        ToolTip.SetTip(heading, T("点击重命名", "Click to rename", "點擊重新命名"));
        Toolbar.Children.Add(Row("*,Auto,Auto,Auto", heading, _run, copy, DeletePlanButton(p)));
        RenderTrigger(p);
        Flow.Children.Add(new Separator { Margin = new Thickness(0,8) });
        Flow.Children.Add(Text(T("执行流程", "Actions", "執行流程")));
        RenderBlocks(p.Blocks);
        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var addTask = Btn(T("＋ 添加任务", "+ Add task", "＋ 新增任務"), () => PickTasks(p));
        var addAction = Btn(T("＋ 添加操作", "+ Add action", "＋ 新增操作"), () => Pick(p.Blocks));
        addTask.Classes.Add("primary"); addAction.Classes.Add("secondary");
        buttons.Children.Add(addTask); buttons.Children.Add(addAction);
        Flow.Children.Add(buttons);
        InsertEditor(_taskPicker);
        InsertEditor(p.Blocks);
        RenderEnd(p);
        OnUpdated();
    }
}
