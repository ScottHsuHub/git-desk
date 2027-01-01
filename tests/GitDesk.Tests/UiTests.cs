using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using GitDesk;
using Xunit;

/// <summary>開真的主視窗（放在螢幕外），照使用者的順序按按鈕和選單。</summary>
public sealed class UiTests
{
    // 一個程序只能有一個 WPF Application，所有流程共用同一個畫面執行緒，依序跑
    static readonly Lazy<Dispatcher> Host = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var t = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }.InitializeComponent();
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return ready.Task.Result;
    });
    static Task OnUi(Func<Task> test) => Host.Value.InvokeAsync(test).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(90));

    sealed class Driver
    {
        public readonly MainWindow W; readonly TempRepo _r;
        public readonly List<string> Forms = [];
        public Action<Form> Answer = _ => { };
        public Driver(TempRepo r)
        {
            _r = r;
            var s = Settings.InMemory(); s.Add(r.Dir);
            Form.Auto = f => { Forms.Add(f.Title); Answer(f); return true; };
            W = new MainWindow(s) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
            W.Show();
        }
        public async Task Settle()
        {
            Task a, b, c;
            do
            {
                (a, b, c) = (W.Loading, W.WorkDiff.Loading, W.HistoryDiff.Loading);
                await Task.WhenAll(a, b, c);
                await W.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            } while (a != W.Loading || b != W.WorkDiff.Loading || c != W.HistoryDiff.Loading);
        }
        public async Task Click(ButtonBase b) { Assert.True(b.IsEnabled, b.Content + " 是停用的"); b.RaiseEvent(new(ButtonBase.ClickEvent)); await Settle(); }
        public Task Tool(string text) => Click(W.Toolbar.Children.OfType<Button>().First(b => ((string)b.Content).StartsWith(text)));
        public async Task Menu(IEnumerable<object> items, string text)
        {
            var i = items.OfType<MenuItem>().FirstOrDefault(m => ((TextBlock)m.Header).Text.Contains(text)) ?? throw new Exception("找不到選單：" + text);
            Assert.True(i.IsEnabled, text + " 是停用的");
            i.RaiseEvent(new(MenuItem.ClickEvent)); await Settle();
        }
        public Task Ref(string full, string menu) => Menu(W.RefItems(All(W.RefTree.Items.Cast<RefNode>()).First(n => n.Key == full)), menu);
        static IEnumerable<RefNode> All(IEnumerable<RefNode> n) => n.SelectMany(x => All(x.Children).Prepend(x));
        public List<CommitRow> Rows => W.CommitList.Items.Cast<CommitRow>().ToList();
        public Task Commit(string subject, string menu) => Menu(W.CommitItems([Rows.First(c => c.Subject == subject)]), menu);
        public async Task Reload() { await W.ReloadAsync(); await Settle(); }
        public async Task CommitAll(string msg)
        {
            await Reload(); W.WorkMode.IsChecked = true;
            await Click(W.StageAll); W.CommitMessage.Text = msg; await Click(W.CommitButton);
            Assert.Equal(msg, _r.Run("log", "-1", "--format=%s")); Assert.Equal("", W.CommitMessage.Text);
        }
    }

    [Fact]
    public Task Everyday_flow() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n2\n3\n"); r.Write("keep.txt", "k\n");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        Assert.Equal("工作區 (2)", w.WorkMode.Content);

        // 第一筆 commit（還沒有 HEAD）、取消暫存、推送
        w.WorkMode.IsChecked = true;
        await d.Click(w.StageAll); await d.Click(w.UnstageAll); Assert.Equal(2, w.UnstagedList.Items.Count);
        await d.CommitAll("#noissue 第一筆");
        await d.Tool("Push");
        Assert.Equal(r.Run("rev-parse", "main"), r.Run("rev-parse", "origin/main"));
        Assert.Equal("origin/main", w.Snap!.Status.Upstream);

        // 只暫存一行，另一行捨棄
        r.Write("a", "1\n2\nX\n3\nY\n"); await d.Reload();
        w.UnstagedList.SelectedIndex = 0; await d.Settle();
        w.WorkDiff.Lines.SelectedItem = w.WorkDiff.Lines.Items.Cast<DiffLine>().Single(l => l.Text == "Y"); await d.Click(w.WorkDiff.StageLines);
        Assert.Equal("1\n2\n3\nY", r.Run("show", ":a"));
        w.WorkDiff.Lines.SelectedItem = w.WorkDiff.Lines.Items.Cast<DiffLine>().Single(l => l.Text == "X"); await d.Click(w.WorkDiff.DiscardLines);
        Assert.Equal("1\n2\n3\nY\n", r.Read("a")); Assert.Empty(w.UnstagedList.Items); Assert.Single(w.StagedList.Items);
        w.CommitMessage.Text = "加 Y"; await d.Click(w.CommitButton);
        Assert.Equal("Push ↑1", w.PushButton.Content);

        // 開分支、各自修改、合併衝突、選一邊、完成合併
        d.Answer = f => { if (f.Title == "新分支") f["name"] = "feature/x"; };
        await d.Tool("新分支"); Assert.Equal("feature/x", w.Snap!.Status.Branch);
        r.Write("a", "分支\n"); await d.CommitAll("分支改 a");
        await d.Ref("refs/heads/main", "切換到"); r.Write("a", "主線\n"); await d.CommitAll("主線改 a");
        await d.Ref("refs/heads/feature/x", "合併到 main");
        Assert.Equal(Visibility.Visible, w.Banner.Visibility); Assert.False(w.ContinueButton.IsEnabled); Assert.True(w.WorkMode.IsChecked);
        Assert.Equal("Merge branch 'feature/x'", w.CommitMessage.Text);
        Assert.Contains(w.WorkDiff.Lines.Items.Cast<DiffLine>(), l => l.Text.StartsWith("<<<<<<<"));
        Shot((FrameworkElement)w.Content, "conflict");
        await d.Menu(w.FileItems([(FileChange)w.UnstagedList.Items[0]]), "用併入的版本");
        Assert.Equal("分支\n", r.Read("a")); await d.Click(w.ContinueButton);
        Assert.Equal(Visibility.Collapsed, w.Banner.Visibility); Assert.Equal("", w.CommitMessage.Text);
        Assert.Equal(3, r.Run("rev-list", "--parents", "-1", "HEAD").Split(' ').Length);
        Assert.Contains(d.Rows, c => c.Graph!.Width >= 2);

        // 再衝突一次，改按中止
        await d.Ref("refs/heads/feature/x", "切換到"); r.Write("a", "分支2\n"); await d.CommitAll("分支改 a 第二次");
        await d.Ref("refs/heads/main", "切換到"); r.Write("a", "主線2\n"); await d.CommitAll("主線改 a 第二次");
        var head = r.Run("rev-parse", "HEAD");
        await d.Ref("refs/heads/feature/x", "rebase 到這裡"); Assert.Equal(RepoState.Rebase, w.Snap!.State);
        await d.Click(w.AbortButton); Assert.Equal(head, r.Run("rev-parse", "HEAD")); Assert.Equal(RepoState.None, w.Snap!.State);
        await d.Ref("refs/heads/feature/x", "刪除分支"); Assert.DoesNotContain("feature", r.Run("branch"));
        w.Close();
    });

    [Fact]
    public Task Remote_flow() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main"); r.Write("a", "2\n"); r.Commit("two");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();

        // 別人推了新的 commit：推送被擋、Pull 之後再推
        var other = Path.Combine(r.Root, "other"); r.Run("clone", "-q", Path.Combine(r.Root, "origin.git"), other);
        File.WriteAllText(Path.Combine(other, "other.txt"), "o\n"); r.Run("-C", other, "add", "-A");
        r.Run("-C", other, "-c", "user.name=別人", "-c", "user.email=o@example.invalid", "commit", "-qm", "別人的"); r.Run("-C", other, "push", "-q");
        d.Forms.Clear(); await d.Tool("Push"); Assert.Contains("Push失敗", d.Forms);
        await d.Tool("Fetch"); Assert.Equal("Pull ↓1", w.PullButton.Content);
        await d.Tool("Pull"); Assert.True(File.Exists(r.Full("other.txt"))); await d.Tool("Push");
        Assert.Equal(r.Run("rev-parse", "main"), r.Run("rev-parse", "origin/main"));

        // 已推送的 commit 修改前會先問
        d.Forms.Clear(); w.WorkMode.IsChecked = true; w.Amend.IsChecked = true; w.CommitMessage.Text = "改過的訊息"; await d.Click(w.CommitButton);
        Assert.Contains("上一筆 commit 已經推送", d.Forms); Assert.Equal("改過的訊息", r.Run("log", "-1", "--format=%s"));
        d.Answer = f => { if (f.Title == "Push") f.Check("force", true); };
        d.Forms.Clear(); await d.Tool("Push"); Assert.Contains("強制推送", d.Forms);
        Assert.Equal(r.Run("rev-parse", "main"), r.Run("rev-parse", "origin/main"));
        Assert.DoesNotContain(d.Forms, f => f.Contains("失敗"));
        w.Close();
    });

    [Fact]
    public Task Less_common_actions() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a.txt", "1\n"); r.Commit("one"); r.Write("b.txt", "1\n"); r.Commit("two"); r.Write("c.txt", "1\n"); r.Commit("three");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();

        // 標籤、stash
        d.Answer = f => { if (f.Title == "新標籤") { f["name"] = "v1"; f["msg"] = "版本一"; } };
        await d.Tool("標籤"); Assert.Equal("tag", r.Run("cat-file", "-t", "v1"));
        r.Write("a.txt", "改\n"); r.Write("new.txt", "n\n"); await d.Reload();
        await d.Tool("Stash"); Assert.Empty(w.Snap!.Status.Files); Assert.False(File.Exists(r.Full("new.txt")));
        await d.Ref("stash@{0}", "pop"); Assert.Equal("改\n", r.Read("a.txt")); Assert.True(File.Exists(r.Full("new.txt")));

        // 捨棄：未追蹤的預設不動
        await d.Tool("捨棄"); Assert.Equal("1\n", r.Read("a.txt")); Assert.True(File.Exists(r.Full("new.txt")));
        await d.Menu(w.FileItems(w.Snap!.Status.Files).OfType<MenuItem>().First(m => ((TextBlock)m.Header).Text == "加入 .gitignore").Items.Cast<object>(), "所有 *.txt");
        Assert.Equal("*.txt\n", r.Read(".gitignore")); File.Delete(r.Full(".gitignore")); File.Delete(r.Full("new.txt")); await d.Reload();

        // revert、整理 commit、cherry-pick、重設
        await d.Commit("two", "還原這筆"); Assert.False(File.Exists(r.Full("b.txt")));
        RebaseWindow.Auto = log => log.Select((c, i) => new RebaseStep(c.Hash, i == 2 ? RebaseAction.Drop : i == 1 ? RebaseAction.Reword : RebaseAction.Pick, "三：改過")).ToList();
        await d.Commit("two", "整理從這筆"); Assert.Equal("三：改過\ntwo\none", r.Run("log", "--format=%s").ReplaceLineEndings("\n"));
        var tip = r.Run("rev-parse", "HEAD");
        d.Answer = f => { if (f.Title == "重設分支") f["mode"] = "捨棄所有變更（hard）"; };
        await d.Commit("one", "重設到這裡"); Assert.Equal("one", r.Run("log", "-1", "--format=%s")); Assert.False(File.Exists(r.Full("c.txt")));

        // 分支移走之後，用 SHA 找得到；Reflog 也看得到
        w.SearchKindBox.SelectedIndex = (int)SearchKind.Hash;
        await d.Menu(((IEnumerable<object>)w.CommitItems([new CommitRow { Hash = tip, Parents = [r.Run("rev-parse", tip + "^")] }])), "Cherry-pick");
        Assert.True(File.Exists(r.Full("c.txt")));

        // 比較兩筆、檔案歷史、blame、搜尋、跳到 commit
        w.HistoryMode.IsChecked = true; w.CommitList.SelectedItems.Clear();
        w.CommitList.SelectedItems.Add(d.Rows.First(c => c.Subject == "one")); w.CommitList.SelectedItems.Add(d.Rows[0]); await d.Settle();
        Assert.Equal(["c.txt"], w.FileList.Items.Cast<FileChange>().Select(f => f.Path)); Assert.StartsWith("比較兩筆", w.CommitDetail.Text);
        w.FileList.SelectedIndex = 0; await d.Settle(); Assert.NotEmpty(w.HistoryDiff.Lines.Items);
        var file = (FileChange)w.FileList.Items[0];
        await d.Menu(w.FileItems([file]), "檔案歷史"); await d.Menu(w.FileItems([file]), "blame");
        Assert.Equal(2, w.OwnedWindows.Count); foreach (Window o in w.OwnedWindows) o.Close();
        await d.Ref("refs/tags/v1", "從這裡建立").ContinueWith(_ => { }, TaskScheduler.FromCurrentSynchronizationContext()); // 沒填名稱會被擋下
        w.Jump(r.Run("rev-parse", "v1^{commit}")); await d.Settle(); Assert.Equal("three", ((CommitRow)w.CommitList.SelectedItem).Subject);

        // 遠端網址含 token：畫面與紀錄都不能露出來
        r.Run("remote", "set-url", "origin", "https://u:SECRET@localhost:1/x.git"); await d.Reload(); d.Forms.Clear();
        await d.Tool("Fetch"); Assert.Contains("Fetch失敗", d.Forms); Assert.DoesNotContain("SECRET", w.LogBox.Text);
        Assert.DoesNotContain("SECRET", string.Join(" ", w.RefTree.Items.Cast<RefNode>().SelectMany(n => n.Children).Select(n => n.Tip)));

        // 關掉分頁
        w.OpenRepo((RepoItem)w.RepoList.SelectedItem, true); Assert.Single(w.TabStrip.Items);
        if (Environment.GetEnvironmentVariable("GITDESK_TEST_RECYCLE") == "1")
        {
            r.Write("recycle-me.txt", "x"); await d.Reload(); await d.Menu(w.FileItems(w.Snap!.Status.Files), "捨棄變更"); Assert.False(File.Exists(r.Full("recycle-me.txt")));
        }
        w.Close();
    });

    /// <summary>設定 GITDESK_SHOTS 時存下畫面供人看。</summary>
    static void Shot(FrameworkElement e, string name)
    {
        if (Environment.GetEnvironmentVariable("GITDESK_SHOTS") is { } dir) Bench.Screenshot(e, Path.Combine(dir, name + ".png"));
    }
    static IEnumerable<T> Find<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var x in Find<T>(c)) yield return x;
        }
    }

    [Fact]
    public Task Real_dialogs() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Write("a", "2\n"); r.Commit("two"); r.Write("a", "3\n"); r.Commit("three");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        Form.Auto = null; RebaseWindow.Auto = null;

        // 對話框會擋住呼叫端，所以先排好開啟後要做的事
        async Task With(string shot, Func<Window, Task> act, Func<Task> open)
        {
            var acted = w.Dispatcher.InvokeAsync(async () =>
            {
                while (w.OwnedWindows.Count == 0 || !w.OwnedWindows[0].IsLoaded) await Task.Delay(20);
                var o = w.OwnedWindows[0]; await Task.Delay(100);
                Shot((FrameworkElement)o.Content, shot);
                await act(o);
            }, DispatcherPriority.Background).Task.Unwrap();
            await open(); await acted; await d.Settle();
            Assert.Empty(w.OwnedWindows);
        }
        static void Press(Window o, string text) => Find<Button>(o).First(b => b.Content as string == text).RaiseEvent(new(ButtonBase.ClickEvent));

        await With("branch", o =>
        {
            Press(o, "建立分支"); Assert.True(o.IsVisible); // 沒填名稱，要留在原地顯示原因
            Assert.Contains(Find<TextBlock>(o), t => t.Text == "請輸入名稱");
            Find<TextBox>(o).First().Text = "feature/real"; Press(o, "建立分支");
            return Task.CompletedTask;
        }, () => d.Tool("新分支"));
        Assert.Equal("feature/real", w.Snap!.Status.Branch);

        await With("push", o => { o.Close(); return Task.CompletedTask; }, () => d.Tool("Push"));
        Assert.Equal("", r.Run("branch", "-r")); // 關掉視窗就不能推

        await With("rebase", async o =>
        {
            var combos = Find<ComboBox>(o).ToList(); Assert.Equal(2, combos.Count);
            combos[1].SelectedIndex = 2; Press(o, "開始整理"); Assert.True(o.IsVisible); // 最舊的一筆不能往前併
            combos[1].SelectedIndex = 0; combos[0].SelectedIndex = 3; await Task.Delay(50); Press(o, "開始整理");
        }, () => d.Commit("two", "整理從這筆"));
        Assert.Equal("two\none", r.Run("log", "--format=%s").ReplaceLineEndings("\n")); Assert.Equal("3\n", r.Read("a"));
        w.Close();
    });

    /// <summary>樣式改版時容易壞、但操作流程測不到的地方。</summary>
    [Fact]
    public Task Layout_holds() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Run("push", "-u", "origin", "main"); r.Write("a", "2\n"); r.Commit("two");
        r.Write("a", "3\n"); r.Run("stash", "push", "-m", "a very long stash description that is wider than the whole branch panel");
        var d = new Driver(r); var w = d.W;
        Assert.InRange(w.ActualHeight, 1, SystemParameters.WorkArea.Height); Assert.InRange(w.ActualWidth, 1, SystemParameters.WorkArea.Width); // 超過的話標題列會在畫面外
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        var badge = Find<TextBlock>(w.RefTree).Single(t => t.Text == "↑1"); // 有長名稱時，數量也不能被推到畫面外
        Assert.InRange(badge.TransformToAncestor(w.RefTree).Transform(new(badge.ActualWidth, 0)).X, 1, w.RefTree.ActualWidth);

        var list = new ListBox { ItemsSource = Enumerable.Range(0, 14647).ToList() };
        var box = new Window { Content = list, Width = 360, Height = 200, Left = -4000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false, ShowInTaskbar = false };
        box.Show(); await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        Assert.InRange(Find<Thumb>(list).First(t => t.ActualHeight > 0).ActualHeight, 24, 100); // 清單很長時，捲軸把手還要抓得到
        box.Close(); w.Close();
    });

    [Fact]
    public Task Update_prompt() => OnUi(async () =>
    {
        using var r = new TempRepo();
        r.Write("a", "1\n"); r.Commit("one");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        var old = Updater.Latest;
        try
        {
            var asked = new List<Form>(); bool skip = false;
            Form.Auto = f => { asked.Add(f); if (f.Title == "有新版 Git Desk") f.Check("skip", skip); return false; }; // 一律按取消，不會真的下載
            Updater.Latest = _ => Task.FromResult<Updater.Release?>(new(new(99, 0, 0), "更新內容", "x.exe", "https://example.invalid/x.exe", 1, ""));
            await w.CheckUpdateAsync(false, "x"); Assert.Equal("有新版 Git Desk", asked.Single().Title); Assert.DoesNotContain("commit 訊息", asked[0].Intro);
            w.CommitMessage.Text = "打到一半"; skip = true;
            await w.CheckUpdateAsync(false, "x"); Assert.Equal(2, asked.Count); Assert.Contains("commit 訊息", asked[1].Intro);
            await w.CheckUpdateAsync(false, "x"); Assert.Equal(2, asked.Count); // 勾了不再提醒
            await w.CheckUpdateAsync(true, "x"); Assert.Equal(3, asked.Count);  // 自己按檢查還是會出現

            Updater.Latest = _ => Task.FromResult<Updater.Release?>(new(Updater.Current, "", "x.exe", "", 1, ""));
            await w.CheckUpdateAsync(false, "x"); Assert.Equal(3, asked.Count);
            await w.CheckUpdateAsync(true, "x"); Assert.Contains("已經是最新版", asked[^1].Intro);
            Updater.Latest = _ => throw new System.Net.Http.HttpRequestException("斷線");
            await w.CheckUpdateAsync(false, "x"); Assert.Equal(4, asked.Count); // 啟動時連不上不打擾
            await w.CheckUpdateAsync(true, "x"); Assert.Equal("無法檢查更新", asked[^1].Title);
        }
        finally { Updater.Latest = old; w.Close(); }
    });

    [Fact]
    public Task Issue_links() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Run("remote", "set-url", "origin", "https://git.example.invalid/team/app.git");
        r.Write("a", "1\n"); r.Commit("沒有編號"); r.Write("a", "2\n"); r.Commit("#12 修正匯出\n\n第二行\nSee merge request team/app!45");
        var d = new Driver(r); var w = d.W; var opened = new List<string>(); var old = MainWindow.Browse; MainWindow.Browse = opened.Add;
        static List<string> Names(System.Collections.IEnumerable items) => items.OfType<MenuItem>().Select(m => ((TextBlock)m.Header).Text).Where(t => t.StartsWith("開啟 ")).ToList();
        try
        {
            w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle(); w.HistoryMode.IsChecked = true;
            var c = d.Rows.Single(x => x.Subject == "#12 修正匯出");

            // 還沒選過：選單先有標題的編號，再補上內文的，不會重複
            w.CommitList.SelectedItem = d.Rows.Single(x => x.Subject == "沒有編號"); await d.Settle();
            Assert.Empty(w.CommitDetail.Links); Assert.Equal(["開啟 issue #12"], Names(w.CommitItems([c]).ToList()));
            var m = new ContextMenu(); foreach (var i in w.CommitItems([c])) m.Items.Add(i);
            await w.AddLinkItemsAsync(m, c.Hash!); Assert.Equal(["開啟 issue #12", "開啟 MR !45"], Names(m.Items));

            // 選了之後內容區的編號可以點，文字照原樣可以複製
            w.CommitList.SelectedItem = c; await d.Settle();
            Assert.Equal(["開啟 issue #12", "開啟 MR !45"], Names(w.CommitItems([c]).ToList()));
            Assert.Equal(["#12", "!45"], w.CommitDetail.Links.Select(l => w.CommitDetail.Text.Substring(l.Start, l.Length)));
            w.CommitDetail.Open(w.CommitDetail.Links[0].Url); await d.Commit("#12 修正匯出", "開啟 MR !45");
            Assert.Equal(["https://git.example.invalid/team/app/-/issues/12", "https://git.example.invalid/team/app/-/merge_requests/45"], opened);
            w.CommitDetail.SelectAll(); Assert.StartsWith("#12 修正匯出\n\n第二行\nSee merge request team/app!45\n", w.CommitDetail.SelectedText.ReplaceLineEndings("\n"));
        }
        finally { MainWindow.Browse = old; w.Close(); }
    });
}
