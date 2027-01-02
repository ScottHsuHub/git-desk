using System.Windows;
using System.Windows.Controls;

namespace GitDesk;

/// <summary>分支圖只看某幾條，或隱藏某幾條。存的是完整的 ref，或「refs/remotes/origin/*」這種整個資料夾。</summary>
public static class RefFilterList
{
    public static bool Match(string pattern, string full) => pattern.EndsWith("/*") ? full.StartsWith(pattern[..^1], StringComparison.Ordinal) : full == pattern;
    public static string Short(string pattern) => pattern.StartsWith("refs/heads/") ? pattern[11..] : pattern.StartsWith("refs/remotes/") ? pattern[13..] : pattern == "refs/tags/*" ? "所有標籤" : pattern["refs/tags/".Length..];
}

public partial class MainWindow
{
    List<string> Only => _repo?.Entry.Only ?? [];
    List<string> Hidden => _repo?.Entry.Hidden ?? [];
    bool Filtered => Only.Count + Hidden.Count > 0;
    bool Shown(string full) => Only.Count > 0 ? Only.Any(p => RefFilterList.Match(p, full)) : !Hidden.Any(p => RefFilterList.Match(p, full));

    static string? PatternOf(RefNode n) => n.Data is RefInfo r ? r.Full
        : n.Key == "tags" ? "refs/tags/*"
        : n.Kind is not (NodeKind.Folder or NodeKind.Remote) ? null
        : n.Key.StartsWith("local/") ? $"refs/heads/{n.Key[6..]}/*" : n.Key.StartsWith("remote/") ? $"refs/remotes/{n.Key[7..]}/*" : n.Key.StartsWith("tags/") ? $"refs/tags/{n.Key[5..]}/*" : null;

    IEnumerable<object> FilterItems(RefNode n)
    {
        if (PatternOf(n) is not { } p) yield break;
        MenuItem Act(string t, List<string> only, List<string> hide, bool on = true) => Item(t, () => Fire(() => SetFilterAsync(only, hide)), on);
        // 本機分支和它對應的遠端分支通常在同一條線上，一起處理才看得出效果
        var up = (n.Data as RefInfo)?.Upstream is { } u && u.StartsWith("refs/remotes/") ? u : null;
        List<string> both = up is null ? [p] : [p, up];
        var what = n.Data is RefInfo { Kind: RefKind.Tag } || n.Key.StartsWith("tags") ? "標籤" : n.Data is RefInfo ? "分支" : "資料夾";
        if (Only.Count > 0)
        {
            if (Only.Contains(p)) yield return Act($"分支圖不再看這個{what}", Only.Except(both).ToList(), Hidden);
            else yield return Act($"分支圖也看這個{what}", Only.Union(both).ToList(), Hidden);
        }
        else
        {
            yield return Act($"分支圖只看這個{what}", both, Hidden);
            bool current = n.Data is RefInfo { Current: true };
            if (Hidden.Contains(p)) yield return Act("在分支圖顯示", [], Hidden.Except(both).ToList());
            else if (Shown(p)) yield return Act("從分支圖隱藏", [], Hidden.Union(up == CurrentBranch?.Upstream ? [p] : both).ToList(), !current);
        }
        if (Filtered) yield return Act("分支圖顯示全部", [], []);
    }

    async Task SetFilterAsync(List<string> only, List<string> hide)
    {
        if (_repo is not { } repo || _snap is null) return;
        // 已經刪掉的分支順便清掉，清單才不會越積越多
        bool Exists(string p) => p.EndsWith("/*") || _snap.Refs.Any(r => r.Full == p);
        (repo.Entry.Only, repo.Entry.Hidden) = (only.Where(Exists).ToList() is { Count: > 0 } o ? o : null, hide.Where(Exists).ToList() is { Count: > 0 } h ? h : null);
        _settings.Save();
        HistoryMode.IsChecked = true;
        await ReloadAsync();
    }

    void ShowFilterBar()
    {
        FilterBar.Visibility = Filtered && HistoryMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (!Filtered || _snap is null) return;
        var names = Only.Select(RefFilterList.Short).ToList();
        FilterText.Text = names.Count > 0 ? $"分支圖只顯示：{string.Join("、", names.Take(4))}{(names.Count > 4 ? $"…等 {names.Count} 個" : "")}"
            : $"分支圖隱藏了 {_snap.Refs.Count(r => !Shown(r.Full))} 個分支或標籤";
        FilterBar.ToolTip = string.Join("\n", (names.Count > 0 ? names : Hidden.Select(RefFilterList.Short)).Take(30));
    }
    void ClearFilter_Click(object s, RoutedEventArgs e) => Fire(s, () => SetFilterAsync([], []));
}
