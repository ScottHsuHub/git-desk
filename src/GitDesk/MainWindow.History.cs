using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GitDesk;

public enum NodeKind { Section, Folder, Ref, Remote, Stash, Worktree, Submodule }

public sealed class RefNode(NodeKind kind, string title, string key)
{
    public NodeKind Kind => kind;
    public string Title => title;
    public string Key => key;
    public string Badge { get; init; } = "";
    public string Tip { get => field ?? title; init; } = null!;
    public bool Current { get; init; }
    public FontWeight Weight => Current || kind == NodeKind.Section ? FontWeights.SemiBold : FontWeights.Normal;
    public object? Data { get; init; }
    public List<RefNode> Children { get; } = [];
    public bool IsExpanded { get; set; }
    /// <summary>沒有顯示在分支圖上的分支用淡色。</summary>
    public double Opacity { get; init; } = 1;
    public override string ToString() => $"{title} {Badge}";
}

public partial class MainWindow
{
    const int PageSize = 1000;
    readonly Dictionary<string, bool> _expanded = [];
    ObservableCollection<CommitRow> _rows = [];
    GraphBuilder _graph = new();
    LogQuery _shownQuery = new();
    List<FileChange> _files = [];
    int _loaded, _maxLanes;
    bool _hasMore, _reflog;
    Task? _paging;
    CancellationTokenSource _filesCts = new();

    LogQuery Query => new((LogScope)ScopeBox.SelectedIndex, OrderBox.SelectedIndex == 1, (SearchKind)SearchKindBox.SelectedIndex,
        (SearchKind)SearchKindBox.SelectedIndex == SearchKind.Hash ? "" : SearchBox.Text.Trim(), _reflog, string.Join('\n', Only), Only.Count > 0 ? "" : string.Join('\n', Hidden));

    // ---- 分支樹 ----
    void ShowRefs()
    {
        if (_snap is not { } s) return;
        var key = $"{_repo!.Path}\n{s.Signature[s.Signature.IndexOf('\x1e')..]}\n{RefFilter.Text}\n{string.Join("\n", s.Remotes)}{string.Join("\n", s.Submodules)}\n{string.Join("\n", Only)}\n-{string.Join("\n", Hidden)}";
        if (key == _treeKey && RefTree.ItemsSource is not null) return; // 分支沒變就不重建，也保留捲動位置
        _treeKey = key;
        foreach (var n in Flatten(RefTree.ItemsSource as List<RefNode> ?? [])) if (n.Children.Count > 0 && _treeFilter == "") _expanded[n.Key] = n.IsExpanded;
        _treeFilter = RefFilter.Text.Trim();
        bool Match(string t) => t.Contains(_treeFilter, StringComparison.OrdinalIgnoreCase);

        RefNode Section(string title, string key, bool open) => new(NodeKind.Section, title, key) { IsExpanded = _treeFilter != "" || _expanded.GetValueOrDefault(key, open) };
        void AddRef(RefNode root, string path, RefInfo r)
        {
            var parts = path.Split('/');
            var at = root;
            foreach (var p in parts[..^1])
            {
                var key = at.Key + "/" + p;
                var next = at.Children.Find(c => c.Kind == NodeKind.Folder && c.Title == p);
                if (next is null) at.Children.Add(next = new(NodeKind.Folder, p, key) { IsExpanded = _treeFilter != "" || _expanded.GetValueOrDefault(key, r.Current) });
                at = next;
            }
            var badge = r.Gone ? "遠端已刪除" : string.Join(" ", new[] { r.Behind > 0 ? $"↓{r.Behind}" : "", r.Ahead > 0 ? $"↑{r.Ahead}" : "" }.Where(x => x != ""));
            at.Children.Add(new(NodeKind.Ref, (r.Current ? "✓ " : "") + parts[^1], r.Full) { Data = r, Badge = badge, Current = r.Current, Opacity = Shown(r.Full) ? 1 : 0.45, Tip = r.Name + (r.Upstream == "" ? "" : $"\n追蹤 {r.Upstream["refs/remotes/".Length..]}") + (Shown(r.Full) ? "" : "\n沒有顯示在分支圖上") });
        }

        var local = Section("分支", "local", true);
        foreach (var r in s.Refs.Where(r => r.Kind == RefKind.Local && Match(r.Name))) AddRef(local, r.Name, r);
        var remotes = Section("遠端", "remote", true);
        foreach (var m in s.Remotes)
        {
            var node = new RefNode(NodeKind.Remote, m.Name, "remote/" + m.Name) { Data = m, Tip = Git.Redact(m.Url), IsExpanded = _treeFilter != "" || _expanded.GetValueOrDefault("remote/" + m.Name, false) };
            foreach (var r in s.Refs.Where(r => r.Kind == RefKind.Remote && r.Name.StartsWith(m.Name + "/") && Match(r.Name))) AddRef(node, r.Name[(m.Name.Length + 1)..], r);
            if (_treeFilter == "" || node.Children.Count > 0) remotes.Children.Add(node);
        }
        var tags = Section("標籤", "tags", false);
        foreach (var r in s.Refs.Where(r => r.Kind == RefKind.Tag && Match(r.Name)).Reverse()) AddRef(tags, r.Name, r);
        var stash = Section("Stash", "stash", true);
        foreach (var x in s.Stashes.Where(x => Match(x.Message))) stash.Children.Add(new(NodeKind.Stash, x.Message, x.Name) { Data = x, Tip = $"{x.Name}  {x.Date:yyyy-MM-dd HH:mm}\n{x.Message}" });
        var trees = Section("Worktree", "worktree", false);
        if (s.Worktrees.Count > 1) foreach (var w in s.Worktrees.Where(w => Match(w.Path))) trees.Children.Add(new(NodeKind.Worktree, System.IO.Path.GetFileName(w.Path), w.Path) { Data = w, Badge = w.Branch, Tip = w.Path });
        var subs = Section("子模組", "submodule", false);
        foreach (var m in s.Submodules.Where(m => Match(m.Path))) subs.Children.Add(new(NodeKind.Submodule, m.Path, m.Path) { Data = m, Badge = m.Initialized ? "" : "未下載" });
        Sync(() => RefTree.ItemsSource = new[] { local, remotes, tags, stash, trees, subs }.Where(n => n.Children.Count > 0 || n == local || n == remotes)
            .Select(n => n.Kind == NodeKind.Section && n != remotes ? Count(n) : n).ToList());

        static RefNode Count(RefNode n)
        {
            int c = Flatten([n]).Count(x => x.Kind is not (NodeKind.Section or NodeKind.Folder));
            var r = new RefNode(NodeKind.Section, n.Title, n.Key) { IsExpanded = n.IsExpanded, Badge = c.ToString() };
            r.Children.AddRange(n.Children);
            return r;
        }
    }
    string _treeFilter = "", _treeKey = "";

    static IEnumerable<RefNode> Flatten(IEnumerable<RefNode> nodes) => nodes.SelectMany(n => Flatten(n.Children).Prepend(n));
    void RefFilter_Changed(object s, TextChangedEventArgs e) => ShowRefs();

    void Ref_Selected(object s, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncing || e.NewValue is not RefNode n) return;
        if (n.Data is RefInfo r) Fire(() => JumpToRefAsync(r));
        else if (n.Data is StashInfo x) Fire(() => ShowStashAsync(x));
    }

    void Ref_RightDown(object s, MouseButtonEventArgs e) { if (ItemUnder(e) is TreeViewItem i) Sync(() => i.IsSelected = true); }
    void Ref_DoubleClick(object s, MouseButtonEventArgs e)
    {
        if (ItemUnder(e) is not TreeViewItem { DataContext: RefNode n }) return;
        if (n.Data is RefInfo { Kind: not RefKind.Tag } r) Fire(() => CheckoutAsync(r));
        else if (n.Data is WorktreeInfo w) OpenRepo(FindRepo(w.Path), true);
    }

    // ---- commit 清單與分支圖 ----
    void ShowLog(List<CommitRow> log)
    {
        var selected = (CommitList.SelectedItem as CommitRow)?.Hash;
        bool had = CommitList.SelectedItem is not null;
        double offset = Scroller(CommitList)?.VerticalOffset ?? 0;
        bool same = _shownQuery == Query && _rows.Count > 0 && CommitList.ItemsSource is not null;
        _shownQuery = Query;
        _graph = new(); _rows = []; _loaded = 0; _maxLanes = 0;
        if (_snap!.Status.Files.Count > 0 && _shownQuery.HasGraph)
        {
            var head = _snap.Status.Unborn ? [] : new[] { log.Any(c => c.Hash == _snap.Status.Head) ? _snap.Status.Head : "HEAD" };
            var work = new CommitRow { Subject = $"未提交的變更（{_snap.Status.Files.Select(f => f.Path).Distinct().Count():N0} 個檔案）" };
            work.Graph = _graph.Add(null, head);
            // HEAD 不在這一頁時先不畫線，免得虛線一路拉到底
            if (head is ["HEAD"]) { _graph = new(); work.Graph = work.Graph with { Lines = [] }; }
            _rows.Add(work);
        }
        Append(log);
        GraphColumn.Width = _shownQuery.HasGraph ? Math.Clamp(_maxLanes, 2, 18) * GraphCell.Lane + 16 : 0;
        FitSubject();
        HistoryMessage.Text = _rows.Count > 0 ? "" : _shownQuery.Search != "" ? "找不到符合的 commit" : Only.Count > 0 ? "選的分支都不在了，請按「顯示全部」" : "還沒有任何 commit";
        ClearSearch.Visibility = _shownQuery.HasGraph ? Visibility.Collapsed : Visibility.Visible;
        ClearSearch.Content = _reflog ? "離開 Reflog" : "清除";
        Sync(() => CommitList.ItemsSource = _rows);
        if (_rows.Count == 0) { ShowFiles([]); CommitDetail.Text = ""; return; }
        int i = had ? _rows.ToList().FindIndex(r => r.Hash == selected) : 0;
        CommitList.SelectedIndex = Math.Max(0, i);
        if (same && offset > 0) { CommitList.UpdateLayout(); Scroller(CommitList)?.ScrollToVerticalOffset(offset); }
    }

    void Append(List<CommitRow> log)
    {
        foreach (var c in log)
        {
            if (_shownQuery.HasGraph) { c.Graph = _graph.Add(c.Hash, c.Parents); _maxLanes = Math.Max(_maxLanes, c.Graph.Width); }
            _rows.Add(c);
        }
        _loaded += log.Count;
        _hasMore = log.Count == PageSize;
    }

    void CommitList_SizeChanged(object s, SizeChangedEventArgs e) => FitSubject();
    void FitSubject() => SubjectColumn.Width = Math.Max(160, CommitList.ActualWidth - GraphColumn.Width - AuthorColumn.Width - DateColumn.Width - HashColumn.Width - 24);

    void CommitList_Scrolled(object s, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange > 0 && e.VerticalOffset + e.ViewportHeight > e.ExtentHeight - 60) _ = LoadMoreAsync();
    }

    /// <summary>捲到底自動接著載入；同時只會有一個在跑。</summary>
    Task LoadMoreAsync()
    {
        if (_paging is { IsCompleted: false }) return _paging;
        if (!_hasMore || _repo is null) return Task.CompletedTask;
        return _paging = Run();
        async Task Run()
        {
            var (rows, repo, ct) = (_rows, _repo, _repoCts.Token);
            try
            {
                var more = await Git.LogAsync(repo.Path, _shownQuery, _loaded, PageSize, ct);
                if (rows == _rows && repo == _repo) Append(more);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (Expected(e)) { _hasMore = false; StatusText.Text = e.Message; }
        }
    }

    Task JumpToRefAsync(RefInfo r)
    {
        if (Shown(r.Full) || _rows.Any(c => c.Hash == r.Commit)) return JumpToAsync(r.Commit);
        HistoryMode.IsChecked = true;
        StatusText.Text = $"{r.Name} 沒有顯示在分支圖上，按右鍵可以改成顯示"; // 直接找的話會把整個歷史都載入
        return Task.CompletedTask;
    }

    internal void Jump(string hash) => Fire(() => JumpToAsync(hash));

    internal async Task JumpToAsync(string hash)
    {
        HistoryMode.IsChecked = true;
        if (!_shownQuery.HasGraph || _shownQuery.Scope != LogScope.All && _rows.All(r => r.Hash != hash))
        {
            Sync(() => { SearchBox.Text = ""; _reflog = false; if (_rows.All(r => r.Hash != hash)) ScopeBox.SelectedIndex = 0; });
            await ReloadAsync();
        }
        for (int from = 0; ;)
        {
            for (int i = from; i < _rows.Count; i++)
                if (_rows[i].Hash == hash)
                {
                    CommitList.SelectedItems.Clear();
                    CommitList.SelectedIndex = i;
                    CommitList.ScrollIntoView(_rows[Math.Min(i + 4, _rows.Count - 1)]); // 讓目標不要貼在最下緣
                    CommitList.ScrollIntoView(_rows[i]);
                    return;
                }
            from = _rows.Count;
            if (!_hasMore) break;
            await LoadMoreAsync();
            if (_rows.Count == from) break;
        }
        StatusText.Text = $"找不到 commit {hash[..Math.Min(8, hash.Length)]}" + (Filtered ? "，目前分支圖只顯示部分分支" : "");
    }

    void Query_Changed(object s, SelectionChangedEventArgs e) { if (!_syncing && IsLoaded && _repo is not null) Fire(ReloadAsync); }

    void Search_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { ClearSearch_Click(s, e); return; }
        if (e.Key != Key.Enter || _repo is null) return;
        e.Handled = true;
        var q = SearchBox.Text.Trim();
        if ((SearchKind)SearchKindBox.SelectedIndex != SearchKind.Hash || q == "") { _reflog = false; Fire(ReloadAsync); return; }
        Fire(async () =>
        {
            if (await Git.TryAsync(_repo.Path, default, "rev-parse", "--verify", "-q", "--end-of-options", q + "^{commit}") is { } h) await JumpToAsync(h);
            else StatusText.Text = $"找不到 {q}";
        });
    }
    void ClearSearch_Click(object s, RoutedEventArgs e) { SearchBox.Text = ""; _reflog = false; if (!_shownQuery.HasGraph) Fire(s, ReloadAsync); }

    static ScrollViewer? Scroller(DependencyObject d)
    {
        if (d is ScrollViewer v) return v;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) if (Scroller(VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    // ---- 選到的 commit ----
    void Commit_Selected(object s, SelectionChangedEventArgs e)
    {
        if (_syncing || _repo is null) return;
        var picked = CommitList.SelectedItems.Cast<CommitRow>().ToList();
        if (picked.Count == 0) return;
        var t = picked.Count == 2 && picked.All(c => c.Hash is not null) ? CompareAsync(picked) : LoadCommitAsync((CommitRow)CommitList.SelectedItem);
        if (Loading.IsCompleted) Loading = t; else Loading = Task.WhenAll(Loading, t);
    }
    void Commit_DoubleClick(object s, MouseButtonEventArgs e) { if (CommitList.SelectedItem is CommitRow { Hash: null }) WorkMode.IsChecked = true; }

    Task CompareAsync(List<CommitRow> two)
    {
        var (old, now) = _rows.IndexOf(two[0]) > _rows.IndexOf(two[1]) ? (two[0], two[1]) : (two[1], two[0]);
        return LoadFilesAsync($"比較兩筆 commit\n舊：{old.ShortHash} {old.Subject}\n新：{now.ShortHash} {now.Subject}", ct => Git.CommitFilesAsync(_repo!.Path, now.Hash!, ct, old.Hash));
    }

    Task ShowStashAsync(StashInfo x)
    {
        HistoryMode.IsChecked = true;
        Sync(() => CommitList.SelectedItem = null);
        return LoadFilesAsync($"{x.Name}  {x.Date:yyyy-MM-dd HH:mm}\n{x.Message}", ct => Git.CommitFilesAsync(_repo!.Path, x.Commit, ct));
    }

    /// <summary>目前顯示的 commit 的完整訊息，右鍵選單找編號時用。</summary>
    (string Hash, string Text)? _message;

    Task LoadCommitAsync(CommitRow c)
    {
        if (c.Hash is null) return LoadFilesAsync("未提交的變更\n要暫存或 commit 請到「工作區」。", _ => Task.FromResult(_snap!.Status.Files));
        var path = _repo!.Path;
        return LoadFilesAsync($"{c.Subject}\n", async ct =>
        {
            var body = Git.RunAsync(path, ct, "log", "-1", "--no-show-signature", "--encoding=UTF-8", "--format=%B%x1f%cn%x1f%ci", c.Hash);
            var files = await Git.CommitFilesAsync(path, c.Hash, ct);
            var f = (await body).Split('\x1f');
            ct.ThrowIfCancellationRequested();
            _message = (c.Hash, f[0]);
            CommitDetail.Text = $"{f[0].Trim()}\n\n{c.Hash}\n作者：{c.Author} <{c.Email}>　{c.DateText}"
                + (f[1] != c.Author ? $"\n提交者：{f[1]}　{f[2].Trim()[..16]}" : "") + (c.Parents.Length > 1 ? $"\n合併自：{string.Join("、", c.Parents.Select(p => p[..8]))}（檔案清單和第一個比較）" : "");
            return files;
        });
    }

    async Task LoadFilesAsync(string detail, Func<CancellationToken, Task<List<FileChange>>> load)
    {
        var ct = Restart(ref _filesCts);
        var keep = HistoryDiff.File;
        CommitDetail.Text = detail;
        FileHeader.Text = "讀取檔案清單…";
        try
        {
            await Task.Delay(60, ct);
            var files = await load(ct);
            ct.ThrowIfCancellationRequested();
            ShowFiles(files);
            if (keep is not null && files.Contains(keep)) FileList.SelectedItem = keep;
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (Expected(e)) { ShowFiles([]); FileHeader.Text = "無法讀取檔案清單"; HistoryDiff.Clear(e.Message); }
    }

    void ShowFiles(List<FileChange> files)
    {
        _files = files;
        ApplyFileFilter();
        HistoryDiff.Clear(files.Count == 0 ? "" : "點選檔案，預覽變更內容");
    }
    void FileFilter_Changed(object s, TextChangedEventArgs e) => ApplyFileFilter();
    void ApplyFileFilter()
    {
        var q = FileFilter.Text.Trim();
        var shown = q == "" ? _files : _files.Where(f => f.Path.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        FileList.ItemsSource = shown;
        FileHeader.Text = q == "" ? $"{_files.Count:N0} 個檔案" : $"{shown.Count:N0} / {_files.Count:N0} 個檔案";
    }
    void File_Selected(object s, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is FileChange f && _repo is not null) HistoryDiff.Show(_repo.Path, f);
        else HistoryDiff.Clear();
    }
}
