using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace GitDesk;

/// <summary>把分支拖到另一條上面，放開後選要合併還是 rebase。</summary>
public partial class MainWindow
{
    Point _dragAt;
    RefInfo? _dragged, _dropped;
    TreeViewItem? _over;

    static RefInfo? RefUnder(RoutedEventArgs e) => (ItemUnder(e) as TreeViewItem)?.DataContext is RefNode { Data: RefInfo r } ? r : null;

    void Ref_LeftDown(object s, MouseButtonEventArgs e) => (_dragAt, _dragged) = (e.GetPosition(RefTree), RefUnder(e));

    void Ref_MouseMove(object s, MouseEventArgs e)
    {
        if (_dragged is not { } from || e.LeftButton != MouseButtonState.Pressed || _op is not null) return;
        var d = e.GetPosition(RefTree) - _dragAt;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragged = null;
        StartDrag(from);
    }

    internal void StartDrag(RefInfo from)
    {
        _dropped = null;
        var old = StatusText.Text;
        try { DragDrop.DoDragDrop(RefTree, new DataObject(typeof(RefInfo), from), DragDropEffects.Move); }
        finally { Highlight(null); StatusText.Text = old; }
        if (_dropped is not { } to) return;
        var m = new ContextMenu { PlacementTarget = RefTree, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        Fill(m, DropItems(from, to));
        DropMenu?.Invoke(m);
        m.IsOpen = true;
    }
    /// <summary>測試用：放開後的選單打開前會先通知。</summary>
    internal Action<ContextMenu>? DropMenu;

    void Ref_DragOver(object s, DragEventArgs e)
    {
        e.Handled = true;
        var from = e.Data.GetData(typeof(RefInfo)) as RefInfo;
        var to = RefUnder(e);
        bool ok = from is not null && to is not null && DropItems(from, to).Any();
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        Highlight(ok ? ItemUnder(e) as TreeViewItem : null);
        StatusText.Text = ok ? $"放開：把 {from!.Name} 合併到 {to!.Name}，或其他操作" : "拖到另一條分支上放開";
        // 目標不在畫面上時，拖到上下邊緣會自動捲動
        var y = e.GetPosition(RefTree).Y;
        if (y < 24) Scroller(RefTree)?.LineUp(); else if (y > RefTree.ActualHeight - 24) Scroller(RefTree)?.LineDown();
    }
    void Ref_DragLeave(object s, DragEventArgs e) => Highlight(null);
    void Ref_Drop(object s, DragEventArgs e) { e.Handled = true; _dropped = RefUnder(e); }

    void Highlight(TreeViewItem? item)
    {
        if (item == _over) return;
        _over?.ClearValue(BackgroundProperty);
        if (item is not null) item.Background = Draw.Res("RowSelected");
        _over = item;
    }

    internal IEnumerable<object> DropItems(RefInfo from, RefInfo to)
    {
        if (from.Full == to.Full) yield break;
        MenuItem Act(string t, Func<Task> f) => Item(t, () => Fire(f));
        if (to.Kind == RefKind.Local) yield return Act($"把 {from.Name} 合併到 {to.Name}…", () => MergeAsync(ShortOf(from), from.Name, to));
        if (from.Kind == RefKind.Local) yield return Act($"把 {from.Name} rebase 到 {to.Name} 後面…", () => RebaseAsync(to.Full, to.Name, from));
    }
}
