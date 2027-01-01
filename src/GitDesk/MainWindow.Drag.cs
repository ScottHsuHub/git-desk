using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace GitDesk;

/// <summary>分支拖曳合併／rebase，以及專案清單群組與資料夾拖拉排序。</summary>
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

    // ---- 專案清單：拖拉調整分組與資料夾排序 ----
    const string GroupDragFormat = "GitDesk.RepoGroup";
    Point _repoDragAt;
    RepoItem? _dragRepo;
    string? _dragGroup;
    DependencyObject? _repoDropCue;

    static T? AncestorOf<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T t) return t;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    void Repo_LeftDown(object s, MouseButtonEventArgs e)
    {
        _dragRepo = null;
        _dragGroup = null;
        var src = e.OriginalSource as DependencyObject;
        if (AncestorOf<ScrollBar>(src) is not null) return;
        _repoDragAt = e.GetPosition(RepoList);
        if (AncestorOf<ListBoxItem>(src) is { DataContext: RepoItem r }) _dragRepo = r;
        else if (AncestorOf<ToggleButton>(src) is not null && AncestorOf<GroupItem>(src) is { DataContext: CollectionViewGroup g }) _dragGroup = g.Name?.ToString();
    }

    void Repo_MouseMove(object s, MouseEventArgs e)
    {
        if ((_dragRepo is null && _dragGroup is null) || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(RepoList) - _repoDragAt;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var repo = _dragRepo;
        var group = _dragGroup;
        _dragRepo = null;
        _dragGroup = null;
        var old = StatusText.Text;
        try
        {
            var data = repo is not null ? new DataObject(typeof(RepoItem), repo) : new DataObject(GroupDragFormat, group!);
            DragDrop.DoDragDrop(RepoList, data, DragDropEffects.Move);
        }
        finally { SetRepoDropCue(null, ""); StatusText.Text = old; }
    }

    void Repo_DragOver(object s, DragEventArgs e)
    {
        e.Handled = true;
        var y = e.GetPosition(RepoList).Y;
        if (y < 24) Scroller(RepoList)?.LineUp(); else if (y > RepoList.ActualHeight - 24) Scroller(RepoList)?.LineDown();

        var src = e.OriginalSource as DependencyObject;
        if (e.Data.GetDataPresent(GroupDragFormat) && e.Data.GetData(GroupDragFormat) is string fromGroup)
        {
            var gi = AncestorOf<GroupItem>(src);
            var toGroup = (gi?.DataContext as CollectionViewGroup)?.Name?.ToString();
            bool ok = gi is not null && toGroup is not null && toGroup != fromGroup;
            e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
            if (ok)
            {
                bool after = e.GetPosition(gi!).Y >= gi!.ActualHeight / 2;
                SetRepoDropCue(gi, after ? "After" : "Before");
                StatusText.Text = $"放開：將分組「{fromGroup}」移到「{toGroup}」{(after ? "下方" : "上方")}";
            }
            else { SetRepoDropCue(null, ""); StatusText.Text = "拖到另一個分組上放開以調整順序"; }
            return;
        }

        if (e.Data.GetDataPresent(typeof(RepoItem)) && e.Data.GetData(typeof(RepoItem)) is RepoItem fromRepo)
        {
            if (AncestorOf<ListBoxItem>(src) is { DataContext: RepoItem toRepo } item)
            {
                bool ok = toRepo != fromRepo;
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                if (ok)
                {
                    bool after = e.GetPosition(item).Y >= item.ActualHeight / 2;
                    SetRepoDropCue(item, after ? "After" : "Before");
                    StatusText.Text = toRepo.Group == fromRepo.Group
                        ? $"放開：將 {fromRepo.Name} 移到 {toRepo.Name} {(after ? "下方" : "上方")}"
                        : $"放開：將 {fromRepo.Name} 移至分組「{toRepo.Group}」";
                }
                else { SetRepoDropCue(null, ""); StatusText.Text = "拖到其他專案或分組上放開"; }
                return;
            }
            if (AncestorOf<GroupItem>(src) is { DataContext: CollectionViewGroup g } gi && g.Name?.ToString() is { } targetGroup)
            {
                bool ok = targetGroup != fromRepo.Group;
                e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
                SetRepoDropCue(ok ? gi : null, ok ? "Into" : "");
                StatusText.Text = ok ? $"放開：將 {fromRepo.Name} 移至分組「{targetGroup}」" : "拖到其他專案或分組上放開";
                return;
            }
        }
        e.Effects = DragDropEffects.None;
        SetRepoDropCue(null, "");
    }

    void Repo_DragLeave(object s, DragEventArgs e) => SetRepoDropCue(null, "");

    void Repo_Drop(object s, DragEventArgs e)
    {
        e.Handled = true;
        SetRepoDropCue(null, "");
        var src = e.OriginalSource as DependencyObject;
        if (e.Data.GetDataPresent(GroupDragFormat) && e.Data.GetData(GroupDragFormat) is string fromGroup)
        {
            if (AncestorOf<GroupItem>(src) is { DataContext: CollectionViewGroup g } gi && g.Name?.ToString() is { } toGroup && toGroup != fromGroup)
            {
                bool after = e.GetPosition(gi).Y >= gi.ActualHeight / 2;
                _settings.MoveGroup(fromGroup, toGroup, after);
                _settings.Save();
                ApplyRepoOrder();
            }
            return;
        }
        if (e.Data.GetDataPresent(typeof(RepoItem)) && e.Data.GetData(typeof(RepoItem)) is RepoItem fromRepo)
        {
            if (AncestorOf<ListBoxItem>(src) is { DataContext: RepoItem toRepo } item && toRepo != fromRepo)
            {
                bool after = e.GetPosition(item).Y >= item.ActualHeight / 2;
                _settings.MoveRepo(fromRepo.Entry, toRepo.Group, toRepo.Entry, after);
                _settings.Save();
                ApplyRepoOrder();
                return;
            }
            if (AncestorOf<GroupItem>(src) is { DataContext: CollectionViewGroup g } && g.Name?.ToString() is { } targetGroup && targetGroup != fromRepo.Group)
            {
                _settings.MoveRepo(fromRepo.Entry, targetGroup, null, true);
                _settings.Save();
                ApplyRepoOrder();
            }
        }
    }

    void SetRepoDropCue(DependencyObject? target, string cue)
    {
        if (_repoDropCue is not null && _repoDropCue != target) RepoGroups.SetDropCue(_repoDropCue, "");
        _repoDropCue = target;
        if (target is not null) RepoGroups.SetDropCue(target, cue);
    }
}
