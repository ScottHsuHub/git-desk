using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace GitDesk;

/// <summary>把分支拖到另一條上合併或 rebase，以及拖曳調整專案清單的分組與順序。</summary>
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

    // ---- 專案清單：拖曳調整分組與順序 ----
    const string GroupDragFormat = "GitDesk.RepoGroup";
    Point _repoDragAt;
    List<RepoItem>? _dragRepos;
    string? _dragGroup;
    /// <summary>按下的專案，放開才開啟；改成拖曳時就不會跟著切換專案。</summary>
    RepoItem? _clicked;
    DependencyObject? _repoDropCue;

    static T? AncestorOf<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return (T?)d;
    }
    static string? GroupUnder(DependencyObject? d) => (AncestorOf<GroupItem>(d)?.DataContext as CollectionViewGroup)?.Name as string;

    /// <summary>選取的專案，照畫面上的順序。</summary>
    List<RepoItem> Picked() => RepoList.Items.Cast<RepoItem>().Where(RepoList.SelectedItems.Contains).ToList();

    void Repo_LeftDown(object s, MouseButtonEventArgs e)
    {
        (_dragRepos, _dragGroup, _clicked) = (null, null, null);
        var src = e.OriginalSource as DependencyObject;
        if (AncestorOf<ScrollBar>(src) is not null) return;
        _repoDragAt = e.GetPosition(RepoList);
        if (AncestorOf<ListBoxItem>(src) is { DataContext: RepoItem r })
        {
            var picked = Picked();
            bool many = picked.Count > 1 && picked.Contains(r) && Keyboard.Modifiers == ModifierKeys.None;
            _dragRepos = many ? picked : [r];
            // 清單原本一按下就只剩這一個被選取，整批就拖不動了
            if (many) { _clicked = r; e.Handled = true; }
        }
        else if (AncestorOf<ToggleButton>(src) is not null) _dragGroup = GroupUnder(src);
    }

    void Repo_LeftUp(object s, MouseButtonEventArgs e) => EndRepoClick();
    void EndRepoClick()
    {
        var r = _clicked;
        (_dragRepos, _dragGroup, _clicked) = (null, null, null);
        if (r is not null) OpenRepo(r, false);
    }

    void Repo_MouseMove(object s, MouseEventArgs e)
    {
        if (_dragRepos is null && _dragGroup is null) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndRepoClick(); return; } // 在視窗外放開的
        var d = e.GetPosition(RepoList) - _repoDragAt;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var data = _dragRepos is { } repos ? new DataObject(typeof(RepoItem[]), repos.ToArray()) : new DataObject(GroupDragFormat, _dragGroup!);
        (_dragRepos, _dragGroup, _clicked) = (null, null, null);
        var old = StatusText.Text;
        try { DragDrop.DoDragDrop(RepoList, data, DragDropEffects.Move); }
        finally { SetRepoDropCue(null, ""); StatusText.Text = old; if (RepoList.SelectedItems.Count < 2) SelectRepo(_repo); }
    }

    /// <summary>在這裡放開會做什麼；拖曳中的提示和真的放開都用它，兩邊才會一致。</summary>
    (DependencyObject At, string Cue, string Text, Action Do)? RepoDrop(DragEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        if (GroupUnder(src) is not { } group || AncestorOf<GroupItem>(src) is not { } section) return null;
        bool After(FrameworkElement x) => e.GetPosition(x).Y >= x.ActualHeight / 2;
        static string Side(bool after) => after ? "下方" : "上方";
        static string Cue(bool after) => after ? "After" : "Before";

        if (e.Data.GetData(GroupDragFormat) is string moved)
        {
            bool after = After(section);
            return moved == group ? null : (section, Cue(after), $"放開：把分組「{moved}」移到「{group}」{Side(after)}", () => _settings.MoveGroup(moved, group, after));
        }
        if (e.Data.GetData(typeof(RepoItem[])) is not RepoItem[] repos) return null;
        var what = repos.Length == 1 ? repos[0].Name : $"{repos.Length} 個專案";
        var entries = repos.Select(r => r.Entry).ToList();
        bool same = repos.All(r => r.Group == group);
        if (AncestorOf<ListBoxItem>(src) is { DataContext: RepoItem to } row)
        {
            bool after = After(row);
            return repos.Contains(to) ? null : (row, Cue(after), $"放開：把 {what} 移到{(same ? "" : $"分組「{group}」的")} {to.Name} {Side(after)}", () => _settings.MoveRepos(entries, group, to.Entry, after));
        }
        return same ? null : (section, "Into", $"放開：把 {what} 移到分組「{group}」", () => _settings.MoveRepos(entries, group, null, true));
    }

    void Repo_DragOver(object s, DragEventArgs e)
    {
        e.Handled = true;
        var y = e.GetPosition(RepoList).Y;
        if (y < 24) Scroller(RepoList)?.LineUp(); else if (y > RepoList.ActualHeight - 24) Scroller(RepoList)?.LineDown();
        var drop = RepoDrop(e);
        e.Effects = drop is null ? DragDropEffects.None : DragDropEffects.Move;
        SetRepoDropCue(drop?.At, drop?.Cue ?? "");
        StatusText.Text = drop?.Text ?? "拖到其他專案或分組上放開";
    }

    void Repo_DragLeave(object s, DragEventArgs e) => SetRepoDropCue(null, "");

    void Repo_Drop(object s, DragEventArgs e)
    {
        e.Handled = true;
        SetRepoDropCue(null, "");
        if (RepoDrop(e) is { } drop) ChangeGroups(drop.Do);
    }

    void SetRepoDropCue(DependencyObject? target, string cue)
    {
        if (_repoDropCue is not null && _repoDropCue != target) RepoGroups.SetDropCue(_repoDropCue, "");
        _repoDropCue = target;
        if (target is not null) RepoGroups.SetDropCue(target, cue);
    }
}
