using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace GitDesk;

public sealed class RepoItem(RepoEntry entry) : INotifyPropertyChanged
{
    bool _preview;
    public RepoEntry Entry => entry;
    public string Path => entry.Path;
    public string Name => System.IO.Path.GetFileName(entry.Path);
    public string Group => entry.Group;
    public string Branch { get; private set; } = "讀取中…";
    public string Badge { get; private set; } = "";
    public string Tip { get; private set; } = entry.Path;
    /// <summary>單擊開的是暫時分頁（斜體），開下一個專案時會被換掉；雙擊才固定。</summary>
    public bool Preview { get => _preview; set { _preview = value; PropertyChanged?.Invoke(this, new(nameof(TabStyle))); } }
    public FontStyle TabStyle => _preview ? FontStyles.Italic : FontStyles.Normal;
    public string Draft { get; set; } = "";
    /// <summary>這個專案正在開著的 Claude、Codex session。</summary>
    public int Agents { get; private set; }
    public AgentState AgentState { get; private set; }
    public string AgentTip { get; private set; } = "";
    /// <summary>上次看到的內容，切回分頁時先顯示它。</summary>
    public (Snapshot Snap, List<CommitRow> Log, LogQuery Query)? Cache { get; set; }
    /// <summary>可以復原的操作，最新的在最上面。</summary>
    public Stack<UndoStep> Undo { get; } = new();
    /// <summary>停在衝突的操作，以及它開始前的狀態。</summary>
    public (string Title, Snapshot Before)? Started { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Set(RepoStatus s)
    {
        Branch = s.Detached ? "（不在分支上）" : s.Branch;
        int files = s.Files.Select(f => f.Path).Distinct().Count();
        Badge = string.Join("  ", new[] { s.Behind > 0 ? $"↓{s.Behind}" : "", s.Ahead > 0 ? $"↑{s.Ahead}" : "", files > 0 ? $"●{files}" : "" }.Where(x => x != ""));
        Tip = $"{Path}\n未提交 {files} 個檔案；未推送 {s.Ahead} 筆；遠端較新 {s.Behind} 筆（以上次 Fetch 為準）";
        PropertyChanged?.Invoke(this, new(null));
    }
    public void Fail(string msg) { Branch = "無法讀取"; Badge = ""; Tip = $"{Path}\n{msg}"; PropertyChanged?.Invoke(this, new(null)); }
    public void SetAgents(List<AgentSession> open)
    {
        var tip = string.Join("\n", open.Select(s => $"{s.Tool} {new SessionRow(s).StateText}：{s.Title}"));
        if (tip == AgentTip) return;
        (Agents, AgentState, AgentTip) = (open.Count, open.Count == 0 ? AgentState.Closed : open.Max(s => s.State), tip);
        PropertyChanged?.Invoke(this, new(null));
    }
    public override string ToString() => $"{Name} {Branch} {Badge}" + (Agents > 0 ? $" {Agents} 個 session" : "");
}

public partial class MainWindow : Window
{
    readonly Settings _settings;
    readonly ObservableCollection<RepoItem> _tabs = [];
    List<RepoItem> _repos = [];
    RepoItem? _repo;
    Snapshot? _snap;
    CancellationTokenSource _statusCts = new(), _repoCts = new();
    CancellationTokenSource? _op;
    bool _syncing;
    DateTime _lastCheck;

    /// <summary>目前的載入或操作，供測試與量測等待。</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;
    internal Snapshot? Snap => _snap;

    public MainWindow(Settings settings)
    {
        _settings = settings;
        InitializeComponent();
        // 螢幕放不下預設大小時（例如 1080p 縮放 125%），置中會把標題列推到畫面外
        var area = SystemParameters.WorkArea;
        (MinWidth, MinHeight) = (Math.Min(MinWidth, area.Width), Math.Min(MinHeight, area.Height));
        (Width, Height) = (Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        WorkDiff.Apply = HistoryDiff.Apply = (title, args, patch) => Do(title, [args], patch);
        CommitDetail.Find = FindLinks;
        CommitDetail.Open = url => Fire(() => OpenWeb(url));
        TabStrip.ItemsSource = _tabs;
        ShowSidebar();
        PreviewKeyDown += Window_KeyDown;
        Loaded += (_, _) => { _repos = _settings.Repos.Select(e => new RepoItem(e)).ToList(); RestoreTabs(); ShowRepos(); StartSessions(); };
        Activated += (_, _) => CheckForChanges();
        Closing += (_, e) =>
        {
            if (_op is not null && !Form.Confirm(this, "還有操作在執行", "現在關閉會中斷正在執行的 git 操作。", "仍要關閉", true)) { e.Cancel = true; return; }
            if (_asks.Keys.Any(a => a.Running) && !Form.Confirm(this, "還在等回答", "現在關閉會停止還沒回答完的提問。", "仍要關閉", true)) { e.Cancel = true; return; }
            _op?.Cancel();
            StopAsks();
        };
    }

    static CancellationToken Restart(ref CancellationTokenSource cts) { cts.Cancel(); cts = new(); return cts.Token; }
    static bool Expected(Exception e) => e is GitException or IOException or Win32Exception or UnauthorizedAccessException;

    /// <summary>事件處理都從這裡進來，錯誤統一顯示，不會讓程式關閉。</summary>
    int _busyOps;
    void SyncStatusSpinner() => StatusSpinner.Visibility = _busyOps > 0 ? Visibility.Visible : Visibility.Collapsed;

    void Fire(Func<Task> f) => Fire(null, f);
    void Fire(object? sender, Func<Task> f)
    {
        async Task Guard()
        {
            using var _ = Busy.Enter(sender as DependencyObject);
            _busyOps++;
            SyncStatusSpinner();
            try { await f(); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (Expected(e)) { ShowError("無法完成", e.Message); }
            finally { _busyOps = Math.Max(0, _busyOps - 1); SyncStatusSpinner(); }
        }
        // f 可能在同步的部分就改了 Loading，兩個都要等
        var g = Guard();
        Loading = Task.WhenAll(Loading, g);
    }

    void Window_KeyDown(object s, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (e.Key == Key.F5) Refresh();
        else if (ctrl && e.Key == Key.P) OpenPalette();
        else if (ctrl && e.Key == Key.B) ToggleSidebar();
        else if (!ctrl || _repo is null) return;
        else if (e.Key == Key.D1) WorkMode.IsChecked = true;
        else if (e.Key == Key.D2) HistoryMode.IsChecked = true;
        else if (e.Key == Key.D3) SessionMode.IsChecked = true;
        else if (e.Key == Key.F) { HistoryMode.IsChecked = true; SearchBox.Focus(); SearchBox.SelectAll(); }
        else if (e.Key == Key.W) CloseTab(_repo);
        else if (e.Key == Key.Z && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase { IsReadOnly: false }) Fire(UndoButton, UndoAsync); // 打字時的 Ctrl+Z 是復原文字
        else if (e.Key == Key.Enter && WorkMode.IsChecked == true) Fire(CommitButton, CommitAsync);
        else return;
        e.Handled = true;
    }

    // ---- 專案清單 ----
    (GridLength Width, double Min) _sidebar;
    void Sidebar_Click(object s, RoutedEventArgs e) => ToggleSidebar();
    internal void ToggleSidebar() { _settings.HideRepos = _settings.HideRepos == true ? null : true; _settings.Save(); ShowSidebar(); }

    /// <summary>收起時整欄讓給分支圖；展開時回到原本拉好的寬度。</summary>
    void ShowSidebar()
    {
        bool hide = _settings.HideRepos == true;
        if (hide && RepoColumn.MinWidth > 0) { _sidebar = (RepoColumn.Width, RepoColumn.MinWidth); (RepoColumn.MinWidth, RepoColumn.Width) = (0, new(0)); }
        else if (!hide && RepoColumn.MinWidth == 0) (RepoColumn.Width, RepoColumn.MinWidth) = _sidebar;
        RepoPanel.Visibility = RepoSplitter.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        var name = hide ? "展開專案清單" : "收起專案清單";
        (SidebarButton.Content, SidebarButton.ToolTip) = (hide ? "\uE8A0" : "\uE89F", name + " (Ctrl+B)");
        System.Windows.Automation.AutomationProperties.SetName(SidebarButton, name);
    }

    void ShowRepos()
    {
        ApplyRepoOrder();
        _ = ScanAsync(Restart(ref _statusCts));
    }

    /// <summary>依照目前設定的群組與專案順序重建清單檢視，不重新掃描 git 狀態。</summary>
    void ApplyRepoOrder()
    {
        var old = _repos.Concat(_tabs).DistinctBy(r => r.Path).ToDictionary(r => r.Path);
        _repos = _settings.Repos.Select(e => old.GetValueOrDefault(e.Path) ?? new RepoItem(e)).ToList();
        var view = new ListCollectionView(_repos)
        {
            Filter = o => RepoMatches((RepoItem)o),
            CustomSort = new RepoComparer(_settings),
        };
        var by = new PropertyGroupDescription(nameof(RepoItem.Group));
        // 要先列出名稱，空的分組才會出現；搜尋和篩選時不列，免得都是空的
        if (RepoFilter.Text.Trim() == "" && OnlyDirty.IsChecked != true) foreach (var g in _settings.OrderedGroups()) by.GroupNames.Add(g);
        view.GroupDescriptions!.Add(by);
        var picked = Picked();
        Sync(() => RepoList.ItemsSource = view);
        SelectRepo(_repo);
        if (picked.Count > 1) Sync(() => { RepoList.UnselectAll(); foreach (var r in picked.Where(view.Contains)) RepoList.SelectedItems.Add(r); });
    }

    sealed class RepoComparer : System.Collections.IComparer
    {
        readonly Dictionary<string, int> _groups;
        readonly Dictionary<RepoEntry, int>? _repos;
        public RepoComparer(Settings settings)
        {
            _groups = settings.OrderedGroups().Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i);
            if (settings.CustomRepoOrder == true)
                _repos = settings.Repos.Select((e, i) => (e, i)).ToDictionary(x => x.e, x => x.i);
        }
        public int Compare(object? x, object? y)
        {
            if (x is not RepoItem a || y is not RepoItem b) return 0;
            int ga = _groups.GetValueOrDefault(a.Group, int.MaxValue), gb = _groups.GetValueOrDefault(b.Group, int.MaxValue);
            int c = ga != gb ? ga.CompareTo(gb) : StringComparer.OrdinalIgnoreCase.Compare(a.Group, b.Group);
            if (c != 0) return c;
            if (_repos is not null)
            {
                int ra = _repos.GetValueOrDefault(a.Entry, int.MaxValue), rb = _repos.GetValueOrDefault(b.Entry, int.MaxValue);
                if (ra != rb) return ra.CompareTo(rb);
            }
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        }
    }

    /// <summary>程式自己改選取時，不要觸發使用者選取的處理。</summary>
    /// <summary>清單只選這一個，不觸發開啟專案；選了很多個時要先全部取消，不然其他的會留著。</summary>
    void SelectRepo(RepoItem? r) => Sync(() => { if (RepoList.SelectedItems.Count > 1) RepoList.UnselectAll(); RepoList.SelectedItem = r; });

    void Sync(Action a) { bool was = _syncing; _syncing = true; try { a(); } finally { _syncing = was; } }

    bool RepoMatches(RepoItem r) =>
        r.Path.Contains(RepoFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase) && (OnlyDirty.IsChecked != true || r.Badge != "");

    async Task ForEachRepo(string title, int parallel, CancellationToken ct, Func<RepoItem, Task> act)
    {
        // 正在開的專案優先，掃描整份清單會搶磁碟和 CPU
        await Loading.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.FromCurrentSynchronizationContext());
        int done = 0, total = _repos.Count;
        RepoSummary.Text = total == 0 ? "還沒有專案，請按「加入」" : $"{title} 0 / {total}";
        using var gate = new SemaphoreSlim(parallel);
        await Task.WhenAll(_repos.ToList().Select(async r =>
        {
            await gate.WaitAsync();
            try { if (!ct.IsCancellationRequested) await act(r); }
            catch (OperationCanceledException) { }
            finally { gate.Release(); }
            if (!ct.IsCancellationRequested) RepoSummary.Text = $"{title} {++done} / {total}";
        }));
        if (ct.IsCancellationRequested || total == 0) return;
        RepoSummary.Text = $"{total} 個專案，{_repos.Count(r => r.Badge != "")} 個有變更或未同步";
        if (OnlyDirty.IsChecked == true) ApplyRepoOrder();
    }

    Task ScanAsync(CancellationToken ct) => ForEachRepo("檢查狀態", 6, ct, r => ScanOne(r, ct));

    static async Task ScanOne(RepoItem r, CancellationToken ct)
    {
        try { r.Set(await Git.StatusAsync(r.Path, false, ct)); }
        catch (Exception e) when (Expected(e)) { r.Fail(e.Message); }
    }

    void FetchAll_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (_op is not null) { StatusText.Text = "請等目前的操作完成"; return; }
        var ct = Restart(ref _statusCts);
        var failed = new List<string>();
        FetchAll.IsEnabled = false;
        try
        {
            await ForEachRepo("Fetch", 4, ct, async r =>
            {
                // 一次很多個專案，不要跳出一堆登入視窗
                var res = await Git.ExecAsync(r.Path, ["fetch", "--all", "--quiet"], ct: ct, env: new Dictionary<string, string> { ["GCM_INTERACTIVE"] = "never" });
                if (res.Code != 0) { failed.Add(r.Name); Log($"[{r.Name}] git fetch --all\n{res.Text}"); }
                await ScanOne(r, ct);
            });
        }
        finally { FetchAll.IsEnabled = true; }
        if (failed.Count > 0) ShowError("部分專案 Fetch 失敗", string.Join("\n", failed.Order()) + "\n\n詳細原因在「操作紀錄」。");
        if (_repo is not null) await ReloadAsync();
    });

    void RepoFilter_Changed(object s, RoutedEventArgs e) => ApplyRepoOrder();

    void Refresh() { _ = ScanAsync(Restart(ref _statusCts)); if (_repo is not null) Fire(ReloadAsync); }

    void Add_Click(object s, RoutedEventArgs e) => OpenMenu(AddButton, [.. AddItems(), new Separator(), Item("重新整理 (F5)", Refresh)]);
    IEnumerable<object> AddItems() =>
    [
        Item("加入現有的資料夾…", () => AddFolder()), Item("Clone 遠端專案…", () => Fire(AddButton, CloneAsync)), Item("建立新的 repo…", () => Fire(AddButton, InitAsync)), Item("新分組…", NewGroup),
    ];

    void AddFolder(string? group = null)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = (group is null ? "" : $"加入到「{group}」：") + "選擇 repo，或放了很多 repo 的資料夾（可以一次選多個）", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        if (dlg.FolderNames.Sum(f => _settings.AddFolder(f, group)) == 0) { Form.Confirm(this, "加入資料夾", "沒有新的 Git 專案。已經在清單裡的專案，可以直接拖到分組。", "關閉"); return; }
        _settings.Save();
        ShowRepos();
    }

    DependencyObject? _menuAt;
    void Repo_RightDown(object s, MouseButtonEventArgs e) => _menuAt = e.OriginalSource as DependencyObject;
    void RepoMenu_Opened(object s, RoutedEventArgs e)
    {
        var at = _menuAt;
        _menuAt = null; // 用鍵盤開選單時，就是針對選取的專案
        Fill((ContextMenu)s, at is null || AncestorOf<ListBoxItem>(at) is not null ? RepoMenu(Picked()) : GroupUnder(at) is { } g ? GroupMenu(g) : AddItems());
    }

    internal IEnumerable<object> RepoMenu(List<RepoItem> picked)
    {
        var one = picked.Count == 1 ? picked[0] : null;
        var n = picked.Count > 1 ? $" {picked.Count} 個專案" : "";
        var move = Item(n == "" ? "移到分組" : $"把{n}移到分組", () => { }, picked.Count > 0);
        foreach (var g in _settings.OrderedGroups()) { var i = Item(g, () => MoveTo(picked, g)); i.IsChecked = picked.All(r => r.Group == g); move.Items.Add(i); }
        move.Items.Add(new Separator());
        move.Items.Add(Item("新分組…", () => { if (AskGroup("新分組", "建立分組") is { } g) ChangeGroups(() => { _settings.AddGroup(g); _settings.MoveRepos(picked.Select(r => r.Entry).ToList(), g, null, true); }); }));
        return
        [
            Item("固定成分頁", () => OpenRepo(one!, true), one is not null), move,
            Item("在檔案總管開啟", () => Explorer(one!.Path), one is not null), Item("複製路徑", () => Ui.Copy(string.Join("\n", picked.Select(r => r.Path))), picked.Count > 0), new Separator(),
            Item($"從清單移除{n}（不會刪除檔案）", () => RemoveRepos(picked), picked.Count > 0),
        ];
    }

    void RemoveRepos(List<RepoItem> picked)
    {
        if (picked.Count > 1 && !Form.Confirm(this, "從清單移除", $"從清單移除這 {picked.Count} 個專案？資料夾和檔案都不會刪除。", "移除")) return;
        // 正在看的最後關，才不會先切到另一個也要移除的專案
        foreach (var r in picked.OrderBy(r => r == _repo)) { _settings.Remove(r.Entry); CloseTab(r); }
        _settings.Save();
        ShowRepos();
    }

    // ---- 分組 ----
    internal IEnumerable<object> GroupMenu(string group)
    {
        int n = _settings.Repos.Count(r => r.Group == group);
        yield return Item("加入現有的資料夾到這個分組…", () => AddFolder(group));
        yield return new Separator();
        yield return Item("新分組…", NewGroup);
        yield return Item("重新命名分組…", () => { if (AskGroup("重新命名分組", "重新命名", group) is { } to && to != group) ChangeGroups(() => _settings.RenameGroup(group, to)); });
        yield return Item(n == 0 ? "刪除分組" : "刪除分組…", () => { if (n == 0 || Form.Confirm(this, "刪除分組", $"「{group}」裡的 {n} 個專案會移到「{Settings.Ungrouped}」，不會從清單消失，檔案也不會刪除。", "刪除分組")) ChangeGroups(() => _settings.RemoveGroup(group)); }, n == 0 || group != Settings.Ungrouped);
        if (_settings.CustomRepoOrder != true) yield break;
        yield return new Separator();
        yield return Item("所有專案改回依名稱排序", () => ChangeGroups(() => _settings.CustomRepoOrder = null));
    }

    void NewGroup_Click(object s, RoutedEventArgs e) => NewGroup();
    void NewGroup()
    {
        if (AskGroup("新分組", "建立分組") is not { } g) return;
        (RepoFilter.Text, OnlyDirty.IsChecked) = ("", false); // 篩選時看不到空的分組
        ChangeGroups(() => _settings.AddGroup(g));
        ShowGroup(g);
        StatusText.Text = $"已建立分組「{g}」。把專案拖進去，或在分組上按右鍵加入資料夾";
    }

    /// <summary>捲到看得見這個分組。畫面外的分組還沒建立，所以先捲到它前一個分組的最後一個專案。</summary>
    void ShowGroup(string group)
    {
        RepoList.UpdateLayout();
        if (RepoGroups.Section(RepoList, group) is null && Scroller(RepoList) is { } view)
        {
            var before = RepoList.Items.Groups!.Cast<CollectionViewGroup>().TakeWhile(g => g.Name as string != group).LastOrDefault(g => g.ItemCount > 0);
            if (before is null) view.ScrollToTop();
            else { RepoList.ScrollIntoView(before.Items[^1]); RepoList.UpdateLayout(); view.ScrollToVerticalOffset(view.VerticalOffset + 80); }
            RepoList.UpdateLayout();
        }
        RepoGroups.Section(RepoList, group)?.BringIntoView();
    }

    string? AskGroup(string title, string ok, string name = "")
    {
        var f = new Form(title, ok).Text("name", "分組名稱", name).Validate(x => x["name"] == "" ? "請輸入名稱"
            : !Same(x["name"], name) && _settings.OrderedGroups().Any(g => Same(g, x["name"])) ? "已經有這個分組" : null);
        return f.Show(this) ? f["name"] : null;
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    }

    void MoveTo(List<RepoItem> repos, string group) => ChangeGroups(() => _settings.MoveRepos(repos.Select(r => r.Entry).ToList(), group, null, true));
    void ChangeGroups(Action change) { change(); _settings.Save(); ApplyRepoOrder(); }

    // ---- 分頁 ----
    void Repo_Selected(object s, SelectionChangedEventArgs e)
    {
        if (_syncing || RepoList.SelectedItems is not [RepoItem r]) return; // 選很多個時不切換專案
        if (_dragRepos is null) OpenRepo(r, false); else _clicked = r;
    }
    void Repo_DoubleClick(object s, MouseButtonEventArgs e) { if (RepoList.SelectedItem is RepoItem r && ItemUnder(e) is ListBoxItem) OpenRepo(r, true); }
    void Tab_Selected(object s, SelectionChangedEventArgs e) { if (!_syncing && TabStrip.SelectedItem is RepoItem r) OpenRepo(r, !r.Preview); }
    void Tab_DoubleClick(object s, MouseButtonEventArgs e) { if (((FrameworkElement)s).DataContext is RepoItem r) OpenRepo(r, true); }
    void TabClose_Click(object s, RoutedEventArgs e) => CloseTab((RepoItem)((FrameworkElement)s).DataContext);

    void RestoreTabs()
    {
        foreach (var p in _settings.Tabs.Where(Settings.IsRepo)) _tabs.Add(FindRepo(p));
        if (_tabs.FirstOrDefault(t => t.Path == _settings.ActiveTab) is { } r) OpenRepo(r, true);
    }

    RepoItem FindRepo(string path) =>
        _repos.Concat(_tabs).FirstOrDefault(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) ?? new RepoItem(new() { Path = path, Group = "" });

    internal void OpenRepo(RepoItem r, bool pin)
    {
        if (!_tabs.Contains(r))
        {
            int at = pin ? -1 : _tabs.ToList().FindIndex(t => t.Preview);
            r.Preview = !pin;
            Sync(() => { if (at >= 0) { _tabs[at].Preview = false; _tabs[at] = r; } else _tabs.Add(r); });
        }
        else if (pin) r.Preview = false;
        if (_repo != r)
        {
            if (_repo is not null) _repo.Draft = CommitMessage.Text;
            _repo = r;
            _snap = null;
            CommitMessage.Text = r.Draft;
            Amend.IsChecked = false;
            RepoView.Visibility = Visibility.Visible;
            Title = $"{r.Name} - Git Desk";
            if (r.Cache is { } c && c.Query == Query with { Kind = default, Search = "", Reflog = false })
            {
                // 先顯示上次的內容，再到背後確認；有變才重畫
                ClearRepoView();
                Restart(ref _repoCts);
                Show(r, c.Snap, c.Log);
                CheckForChanges(true);
            }
            else { ClearRepoView(); Fire(ReloadAsync); }
        }
        Sync(() => TabStrip.SelectedItem = r);
        SelectRepo(r);
        SaveTabs();
    }

    void CloseTab(RepoItem r)
    {
        int i = _tabs.IndexOf(r);
        if (i < 0) return;
        r.Preview = false;
        Sync(() => _tabs.RemoveAt(i));
        if (_repo == r)
        {
            r.Draft = CommitMessage.Text;
            _repoCts.Cancel();
            _repo = null; _snap = null;
            if (_tabs.Count > 0) { var next = _tabs[Math.Min(i, _tabs.Count - 1)]; OpenRepo(next, !next.Preview); }
            else { RepoView.Visibility = Visibility.Collapsed; Title = "Git Desk"; SelectRepo(null); }
        }
        SaveTabs();
    }

    void SaveTabs()
    {
        _settings.Tabs = _tabs.Where(t => !t.Preview).Select(t => t.Path).ToList();
        _settings.ActiveTab = _repo?.Path;
        _settings.Save();
    }

    // ---- 載入 repo ----
    void ClearRepoView()
    {
        Sync(() => { RefTree.ItemsSource = null; CommitList.ItemsSource = null; StagedList.ItemsSource = UnstagedList.ItemsSource = null; SearchBox.Text = ""; });
        ClearSearch.Visibility = Banner.Visibility = FilterBar.Visibility = Visibility.Collapsed;
        UndoButton.IsEnabled = false;
        HistoryMessage.Text = "讀取中…";
        ShowFiles([]);
        CommitDetail.Text = "";
        WorkDiff.Clear();
    }

    internal async Task ReloadAsync()
    {
        if (_repo is not { } repo) return;
        var ct = Restart(ref _repoCts);
        try
        {
            var snapTask = Git.SnapshotAsync(repo.Path, ct);
            var logTask = Git.LogAsync(repo.Path, Query, 0, PageSize, ct);
            await Task.WhenAll(snapTask, logTask);
            ct.ThrowIfCancellationRequested();
            _lastCheck = DateTime.UtcNow;
            if (Query.HasGraph) repo.Cache = (snapTask.Result, logTask.Result, Query);
            Show(repo, snapTask.Result, logTask.Result);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (Expected(e)) { HistoryMessage.Text = e.Message; repo.Fail(e.Message); }
    }

    void Show(RepoItem repo, Snapshot snap, List<CommitRow> log)
    {
        _snap = snap;
        repo.Set(snap.Status);
        ShowHeader(snap);
        ShowSessions();
        ShowFilterBar();
        ShowRefs();
        ShowWork();
        ShowLog(log);
    }

    /// <summary>切回視窗時，只有 repo 真的變了才重新載入。</summary>
    void CheckForChanges(bool now = false)
    {
        if (_repo is not { } repo || _snap is not { } snap || _op is not null || !now && (!Loading.IsCompleted || DateTime.UtcNow - _lastCheck < TimeSpan.FromSeconds(2))) return;
        _lastCheck = DateTime.UtcNow;
        Fire(async () =>
        {
            var fresh = await Git.SnapshotAsync(repo.Path, _repoCts.Token);
            if (_repo == repo && _op is null && fresh.Signature != snap.Signature) await ReloadAsync();
        });
    }

    void ShowHeader(Snapshot s)
    {
        var st = s.Status;
        PullButton.Content = st.Behind > 0 ? $"Pull ↓{st.Behind}" : "Pull";
        PushButton.Content = st.Ahead > 0 ? $"Push ↑{st.Ahead}" : "Push";
        int files = st.Files.Select(f => f.Path).Distinct().Count();
        WorkMode.Content = files > 0 ? $"工作區 ({files:N0})" : "工作區";
        int conflicts = st.Files.Count(f => f.Area == Area.Conflict);
        var name = s.State switch { RepoState.Merge => "合併", RepoState.Rebase => "Rebase", RepoState.CherryPick => "Cherry-pick", RepoState.Revert => "還原 commit", RepoState.ApplyPatch => "套用 patch", _ => "" };
        Banner.Visibility = name != "" || conflicts > 0 ? Visibility.Visible : Visibility.Collapsed;
        BannerText.Text = conflicts > 0
            ? $"{(name == "" ? "有衝突" : name + "進行中")}：{conflicts} 個檔案有衝突。在工作區對檔案按右鍵選擇要保留哪一邊，或自己改好後暫存。"
            : $"{name}進行中，衝突都處理好了。按「{(s.State == RepoState.Merge ? "完成合併" : "繼續")}」完成。";
        ContinueButton.Content = s.State == RepoState.Merge ? "完成合併" : "繼續";
        ContinueButton.Visibility = AbortButton.Visibility = name != "" ? Visibility.Visible : Visibility.Collapsed;
        ContinueButton.IsEnabled = conflicts == 0;
        ShowUndo();
        SkipButton.Visibility = s.State is RepoState.Rebase or RepoState.CherryPick or RepoState.Revert or RepoState.ApplyPatch ? Visibility.Visible : Visibility.Collapsed;
    }

    void Mode_Checked(object s, RoutedEventArgs e)
    {
        if (SessionView is null) return; // 還在建立畫面
        static Visibility On(bool? b) => b == true ? Visibility.Visible : Visibility.Collapsed;
        WorkView.Visibility = On(WorkMode.IsChecked);
        HistoryView.Visibility = HistoryTools.Visibility = On(HistoryMode.IsChecked);
        SessionView.Visibility = SessionTools.Visibility = On(SessionMode.IsChecked);
        ShowFilterBar();
        if (SessionMode.IsChecked == true) Fire(async () => { ShowSessions(); await ShowSessionAsync(); });
    }

    // ---- 執行 git 操作 ----
    /// <summary>依序執行，任何一步失敗就停；完成後重新整理。回傳是否全部成功。</summary>
    async Task<bool> Do(string title, IEnumerable<string[]> steps, byte[]? stdin = null, bool net = false, IReadOnlyDictionary<string, string>? env = null, string? at = null, bool track = true)
    {
        if (_op is not null) { StatusText.Text = "請等目前的操作完成"; return false; }
        var repo = _repo;
        var dir = at ?? repo?.Path;
        if (dir is null) return false;
        using var cts = new CancellationTokenSource();
        _op = cts;
        _busyOps++;
        SyncStatusSpinner();
        StatusText.Text = title + "…";
        OpProgress.Visibility = Visibility.Visible; OpProgress.IsIndeterminate = true;
        // 只有連線操作能取消：本機操作中途停掉可能留下做一半的狀態
        CancelOp.Visibility = net ? Visibility.Visible : Visibility.Collapsed;
        Toolbar.IsEnabled = CommitButton.IsEnabled = false;
        GitResult? bad = null; bool cancelled = false;
        var list = steps.ToList();
        var tracked = track && at is null && repo == _repo ? list.FindLast(Undo.Tracks) : null;
        var before = tracked is null ? null : _snap;
        try
        {
            // 畫面可能還沒跟上終端機或其他程式的變動，對不上就不記錄，免得之後復原到錯的地方
            if (before is not null && await Git.TryAsync(dir, default, "rev-parse", "HEAD") != before.Status.Head) before = null;
            foreach (var args in list)
            {
                Log($"[{Path.GetFileName(dir)}] git {string.Join(" ", args.Select(a => a.Contains(' ') || a == "" ? $"\"{a}\"" : a))}");
                var r = await Git.ExecAsync(dir, args, stdin, line => Dispatcher.BeginInvoke(() => { if (_op == cts) StatusText.Text = $"{title}：{Git.Redact(line)}"; }), cts.Token, env);
                if (r.Text != "") Log(r.Text);
                if (r.Code != 0) { bad = r; break; }
            }
        }
        catch (OperationCanceledException) { cancelled = true; }
        finally
        {
            _op = null;
            _busyOps = Math.Max(0, _busyOps - 1);
            SyncStatusSpinner();
            OpProgress.IsIndeterminate = false; OpProgress.Visibility = CancelOp.Visibility = Visibility.Collapsed;
            Toolbar.IsEnabled = CommitButton.IsEnabled = true;
        }
        if (repo is not null) { if (repo == _repo) await ReloadAsync(); else await ScanOne(repo, default); }
        if (before is not null && repo == _repo && _snap is { } after && after != before)
        {
            var text = tracked![0] == "commit" && stdin is not null ? System.Text.Encoding.UTF8.GetString(stdin) : null;
            Remember(repo!, text is null ? title : $"Commit：{text.Split('\n')[0].Trim()}", tracked, before, after, tracked.Contains("--amend") ? null : text);
        }
        if (cancelled) { StatusText.Text = title + "：已取消"; return false; }
        if (bad is null) { StatusText.Text = title + "：完成"; return true; }
        if (repo == _repo && _snap?.Status.Files.Any(f => f.Area == Area.Conflict) == true)
        {
            StatusText.Text = title + "：有衝突，請先處理";
            WorkMode.IsChecked = true;
            return false;
        }
        StatusText.Text = title + "：失敗";
        ShowError(title + "失敗", bad.Text);
        return false;
    }

    void ShowError(string title, string output)
    {
        output = Git.Redact(output);
        new Form(title, "關閉", Ops.Hint(output)).Output(output).Show(this);
    }

    void Log(string text)
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss} {Git.Redact(text)}\n");
        if (LogBox.Text.Length > 400_000) LogBox.Text = LogBox.Text[^200_000..];
        LogBox.ScrollToEnd();
    }
    void ToggleLog_Click(object s, RoutedEventArgs e) => LogBox.Visibility = LogBox.IsVisible ? Visibility.Collapsed : Visibility.Visible;
    void CancelOp_Click(object s, RoutedEventArgs e) => _op?.Cancel();

    // ---- 選單工具 ----
    static MenuItem Item(string text, Action act, bool enabled = true)
    {
        // 用 TextBlock 包起來，分支名稱裡的底線才不會被當成快速鍵
        var i = new MenuItem { Header = new TextBlock { Text = text }, IsEnabled = enabled };
        System.Windows.Automation.AutomationProperties.SetName(i, text);
        i.Click += (_, e) => { if (e.OriginalSource == i) act(); };
        return i;
    }
    static void Fill(ContextMenu m, IEnumerable<object> items)
    {
        m.Items.Clear();
        foreach (var i in items) m.Items.Add(i);
        if (m.Items.Count == 0) m.Items.Add(Item("沒有可用的操作", () => { }, false));
    }
    static void OpenMenu(Button b, IEnumerable<object> items)
    {
        var m = new ContextMenu { PlacementTarget = b, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        Fill(m, items);
        m.IsOpen = true;
    }
    static DependencyObject? ItemUnder(RoutedEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d is not null and not ListBoxItem and not TreeViewItem) d = d is System.Windows.Media.Visual ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d;
    }
}
