using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ScriptManager.Core.Workflows;

namespace ScriptManager.App.Views;

public partial class SchedulingView
{
    private void EnableTaskDrag(Border grip, List<Grid> rows, WorkflowBlock source, WorkflowBlock task)
    {
        Point start = default, pointer = default;
        Grid? highlighted = null;
        Border? line = null;
        DispatcherTimer? scroll = null;
        WorkflowBlock? destination = null;
        int index = -1;
        void Clear()
        {
            if (line != null) highlighted?.Children.Remove(line);
            highlighted = null; index = -1;
        }
        void Preview()
        {
            Clear();
            if (!new Rect(FlowScroll.Bounds.Size).Contains(pointer) || rows.Count == 0) return;
            if (FlowScroll.TranslatePoint(pointer, Flow) is not { } pos) return;
            var row = rows.FirstOrDefault(r => pos.Y <= r.Bounds.Bottom + 5) ?? rows[^1];
            var group = (WorkflowBlock)row.Tag!;
            double y = pos.Y - row.Bounds.Y, height = row.Bounds.Height;
            if (pos.Y < rows[0].Bounds.Top - 25) return;
            destination = null;
            if (y >= 12 && y <= height - 12 && group.Kind == WorkflowBlockKind.Parallel)
            {
                destination = group;
                var content = (StackPanel)((Border)row.Children[0]).Child!;
                index = 0;
                double insert = height - 5;
                foreach (var child in content.Children.OfType<Grid>().Where(c => c.Tag is WorkflowBlock))
                {
                    var top = child.TranslatePoint(default, row)!.Value.Y;
                    if (y < top + child.Bounds.Height / 2) { insert = top - 5; break; }
                    index++;
                }
                y = insert;
            }
            else
            {
                bool after = y > height / 2;
                index = rows.IndexOf(row) + (after ? 1 : 0);
                y = after ? height - 3 : 0;
            }
            highlighted = row;
            line ??= new Border { IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top,
                Height = 3, CornerRadius = new CornerRadius(2) };
            int inset = destination == null ? 0 : 28;
            line.Margin = new Thickness(inset, y, inset, 0);
            line.Background = destination == null ? Brushes.MediumSeaGreen : Brushes.DodgerBlue;
            row.Children.Add(line);
        }
        void Reset()
        {
            scroll?.Stop(); scroll = null; Clear(); grip.Opacity = 1;
        }
        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            start = e.GetPosition(FlowScroll); e.Pointer.Capture(grip); e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (e.Pointer.Captured != grip) return;
            pointer = e.GetPosition(FlowScroll);
            if (scroll == null)
            {
                if (Math.Abs(start.Y - pointer.Y) + Math.Abs(start.X - pointer.X) < 5) return;
                grip.Opacity = .45;
                scroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
                scroll.Tick += (_, _) =>
                {
                    if (!new Rect(FlowScroll.Bounds.Size).Contains(pointer)) return;
                    int delta = pointer.Y < 28 ? -12 : pointer.Y > FlowScroll.Bounds.Height - 28 ? 12 : 0;
                    if (delta == 0) return;
                    FlowScroll.Offset += new Vector(0, delta); Preview();
                };
                scroll.Start();
            }
            Preview();
        };
        grip.PointerCaptureLost += (_, _) => Reset();
        grip.DetachedFromVisualTree += (_, _) => Reset();
        grip.PointerReleased += (_, e) =>
        {
            if (e.Pointer.Captured != grip) return;
            if (scroll != null) { pointer = e.GetPosition(FlowScroll); Preview(); }
            int drop = index;
            e.Pointer.Capture(null); Reset(); e.Handled = true;
            if (drop >= 0 && _plan?.MoveTask(source, task, destination, drop) == true)
            {
                CloseEditor(); Changed();
            }
        };
    }
}
