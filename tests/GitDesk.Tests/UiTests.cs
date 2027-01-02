using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
            App.Testing = true;
            new App { ShutdownMode = ShutdownMode.OnExplicitShutdown }.InitializeComponent();
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return ready.Task.Result;
    });
    static Task OnUi(Func<Task> test) => Host.Value.InvokeAsync(test).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(150));

    sealed class Driver
    {
        public readonly MainWindow W; readonly TempRepo _r;
        public readonly List<string> Forms = [];
        public Action<Form> Answer = _ => { };
        public Driver(TempRepo r, Settings? s = null)
        {
            _r = r;
            if (s is null) { s = Settings.InMemory(); s.Add(r.Dir); }
            Form.Auto = f => { Forms.Add(f.Title); Answer(f); return true; };
            W = new MainWindow(s) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false };
            W.Show();
            CommandManager.InvalidateRequerySuggested(); // 平常視窗取得焦點就會更新按鈕能不能按，測試的視窗不搶焦點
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
        public IEnumerable<object> RefMenu(string full) => W.RefItems(All(W.RefTree.Items.Cast<RefNode>()).First(n => n.Key == full));
        public Task Ref(string full, string menu) => Menu(RefMenu(full), menu);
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

        var cmd = new FakeCommand([FakeCommand.Init("11111111-2222-3333-4444-555555555555"), FakeCommand.Done("好")]); AgentAsk.Find = _ => cmd.Exe;
        await With("ask-new", o =>
        {
            Press(o, "發問"); Assert.True(o.IsVisible); Assert.Contains(Find<TextBlock>(o), t => t.Text == "請輸入問題"); Assert.False(cmd.Called);
            Find<TextBox>(o).Single().Text = "第一行\n第二行"; Press(o, "發問"); return Task.CompletedTask;
        }, () => d.Click(w.NewAsk));
        for (int i = 0; i < 200 && w.StatusText.Text != "Claude 回答完了"; i++) await Task.Delay(50);
        Assert.Equal(("Claude 回答完了", "第一行\n第二行"), (w.StatusText.Text, cmd.Input)); AgentAsk.Find = _ => null;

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

    [Fact]
    public Task Undo_commits() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        string Head() => r.Run("log", "-1", "--format=%s");
        Assert.False(w.UndoButton.IsEnabled);

        // commit：退回已暫存，訊息放回輸入框
        r.Write("a", "2\n"); await d.CommitAll("二"); Assert.Contains("Commit：二", (string)w.UndoButton.ToolTip);
        await d.Tool("復原"); Assert.Equal("one", Head()); Assert.Equal("2", r.Run("show", ":a")); Assert.Equal("2\n", r.Read("a")); Assert.Equal("二", w.CommitMessage.Text);
        Assert.False(w.UndoButton.IsEnabled);

        // 連續三步：commit、amend、開分支，一步一步退回去
        await d.Click(w.CommitButton); var two = r.Run("rev-parse", "HEAD");
        w.Amend.IsChecked = true; r.Write("a", "3\n"); await d.Reload(); await d.Click(w.StageAll); w.CommitMessage.Text = "二改"; await d.Click(w.CommitButton); Assert.Equal("二改", Head());
        d.Answer = f => { if (f.Title == "新分支") f["name"] = "feature/x"; };
        await d.Tool("新分支"); Assert.Equal("feature/x", r.Run("branch", "--show-current"));
        await d.Tool("復原"); Assert.Equal("main", r.Run("branch", "--show-current")); Assert.DoesNotContain("feature", r.Run("branch")); Assert.Equal("二改", Head());
        await d.Tool("復原"); Assert.Equal(two, r.Run("rev-parse", "HEAD")); Assert.Equal("3", r.Run("show", ":a"));
        await d.Tool("復原"); Assert.Equal("one", Head()); Assert.Equal("3\n", r.Read("a")); Assert.False(w.UndoButton.IsEnabled);

        // 在終端機動過之後不能照舊紀錄退回
        w.CommitMessage.Text = "三"; await d.Click(w.CommitButton); Assert.True(w.UndoButton.IsEnabled);
        r.Write("b", "外面\n"); r.Commit("外面的"); await d.Tool("復原");
        Assert.Equal("外面的", Head()); Assert.Contains("沒有復原", w.StatusText.Text); Assert.False(w.UndoButton.IsEnabled);
        // 畫面還沒跟上時做的操作也不記錄
        r.Write("c", "外面\n"); r.Commit("外面的二"); d.Answer = f => { if (f.Title == "新分支") f["name"] = "y"; };
        await d.Tool("新分支"); Assert.Equal("y", w.Snap!.Status.Branch); Assert.False(w.UndoButton.IsEnabled);

        // 切換、改名、刪除有獨有 commit 的分支
        await d.Ref("refs/heads/main", "切換到"); await d.Tool("復原"); Assert.Equal("y", w.Snap!.Status.Branch);
        d.Answer = f => { if (f.Title == "重新命名分支") f["name"] = "z"; };
        await d.Ref("refs/heads/y", "重新命名"); Assert.Equal("z", w.Snap!.Status.Branch); await d.Tool("復原"); Assert.Equal("y", w.Snap!.Status.Branch);
        r.Write("c", "只在 y\n"); await d.CommitAll("只在 y"); var only = r.Run("rev-parse", "y"); await d.Ref("refs/heads/main", "切換到");
        await d.Ref("refs/heads/y", "刪除分支"); Assert.DoesNotContain("y", r.Run("branch")); await d.Tool("復原"); Assert.Equal(only, r.Run("rev-parse", "y"));
        Assert.DoesNotContain(d.Forms, f => f.Contains("失敗")); w.Close();
    });

    [Fact]
    public Task Undo_merges() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Write("note", "n\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main");
        r.Run("switch", "-qc", "x"); r.Write("a", "x\n"); r.Commit("x 改 a"); r.Run("switch", "-qc", "ok", "main"); r.Write("b", "b\n"); r.Commit("加 b");
        r.Run("switch", "-q", "main"); r.Write("a", "m\n"); r.Commit("main 改 a"); var start = r.Run("rev-parse", "HEAD");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        string Head() => r.Run("rev-parse", "HEAD");

        // 沒有衝突的合併；沒提交的變更要留著
        r.Write("note", "還沒提交\n"); await d.Reload();
        await d.Ref("refs/heads/ok", "合併到 main"); Assert.True(File.Exists(r.Full("b")));
        await d.Tool("復原"); Assert.Equal(start, Head()); Assert.False(File.Exists(r.Full("b"))); Assert.Equal("還沒提交\n", r.Read("note"));
        // 會蓋掉沒提交的變更時，要停下來而且檔案不變
        await d.Ref("refs/heads/ok", "合併到 main"); var merged = Head(); r.Write("b", "合併後又改\n"); await d.Reload(); d.Forms.Clear();
        await d.Tool("復原"); Assert.Equal(merged, Head()); Assert.Equal("合併後又改\n", r.Read("b")); Assert.Contains(d.Forms, f => f.Contains("失敗"));
        r.Write("b", "b\n"); await d.Reload(); await d.Tool("復原"); Assert.Equal(start, Head()); r.Write("note", "n\n"); await d.Reload();

        // 有衝突的合併：處理完才算一步，復原會回到合併前
        await d.Ref("refs/heads/x", "合併到 main"); Assert.Equal(RepoState.Merge, w.Snap!.State); Assert.False(w.UndoButton.IsEnabled);
        await d.Menu(w.FileItems([(FileChange)w.UnstagedList.Items[0]]), "用併入的版本"); await d.Click(w.ContinueButton); Assert.NotEqual(start, Head());
        Assert.Contains("合併 x", (string)w.UndoButton.ToolTip); await d.Tool("復原"); Assert.Equal(start, Head()); Assert.Equal("m\n", r.Read("a")); Assert.Empty(w.Snap!.Status.Files);

        // 有衝突的 rebase；中止的不會留下紀錄
        await d.Ref("refs/heads/x", "rebase 到這裡"); Assert.Equal(RepoState.Rebase, w.Snap!.State); await d.Click(w.AbortButton); Assert.Equal(start, Head()); Assert.False(w.UndoButton.IsEnabled);
        await d.Ref("refs/heads/x", "rebase 到這裡"); await d.Menu(w.FileItems([(FileChange)w.UnstagedList.Items[0]]), "用我的");
        await d.Click(w.ContinueButton); Assert.Equal(RepoState.None, w.Snap!.State);
        Assert.Contains("Rebase", (string)w.UndoButton.ToolTip); await d.Tool("復原"); Assert.Equal(start, Head()); Assert.Equal("main", w.Snap!.Status.Branch);

        // hard 重設
        d.Answer = f => { if (f.Title == "重設分支") f["mode"] = "捨棄所有變更（hard）"; };
        await d.Commit("one", "重設到這裡"); Assert.NotEqual(start, Head()); await d.Tool("復原"); Assert.Equal(start, Head()); Assert.Equal("m\n", r.Read("a"));
        w.Close();
    });

    /// <summary>遠端有 main、dev；另有一個別人的 clone 可以推新的 commit。</summary>
    static (TempRepo Repo, Action<string, string, string> Far) WithTeammate()
    {
        var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main");
        r.Run("switch", "-qc", "dev"); r.Run("push", "-q", "-u", "origin", "dev"); r.Run("branch", "--no-track", "solo"); r.Run("switch", "-q", "main");
        var far = Path.Combine(r.Root, "far"); r.Run("clone", "-q", Path.Combine(r.Root, "origin.git"), far);
        return (r, (branch, file, text) =>
        {
            r.Run("-C", far, "switch", "-q", branch); r.Run("-C", far, "pull", "-q"); File.WriteAllText(Path.Combine(far, file), text); r.Run("-C", far, "add", "-A");
            r.Run("-C", far, "-c", "user.name=別人", "-c", "user.email=o@example.invalid", "commit", "-qm", $"遠端 {branch} {file}"); r.Run("-C", far, "push", "-q");
        });
    }
    const string FetchPull = "Fetch 並 Pull";

    [Fact]
    public Task Fetch_and_pull() => OnUi(async () =>
    {
        var (r, far) = WithTeammate(); using var _ = r;
        var d = new Driver(r); var w = d.W; string At(string rev) => r.Run("rev-parse", rev);
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();

        // 目前分支：畫面還不知道遠端有新的，按一次就更新，不跳視窗；沒提交的變更留著
        far("main", "b", "b\n"); r.Write("note", "還沒提交\n"); await d.Reload(); Assert.Equal("Pull", w.PullButton.Content); d.Forms.Clear(); var start = At("main");
        await d.Ref("refs/heads/main", FetchPull);
        Assert.Empty(d.Forms); Assert.True(File.Exists(r.Full("b"))); Assert.Equal(At("origin/main"), At("main")); Assert.Equal("還沒提交\n", r.Read("note")); Assert.Contains("1 筆", w.StatusText.Text);
        await d.Ref("refs/heads/main", FetchPull); Assert.Contains("已經是最新", w.StatusText.Text);
        await d.Tool("復原"); Assert.Equal(start, At("main")); Assert.Equal("還沒提交\n", r.Read("note")); await d.Ref("refs/heads/main", FetchPull); File.Delete(r.Full("note"));

        // 兩邊都有新的：照 pull.rebase 決定合併或接在後面
        far("main", "e", "e\n"); r.Write("f", "f\n"); r.Commit("本機加 f"); await d.Reload(); d.Forms.Clear();
        await d.Ref("refs/heads/main", FetchPull); Assert.Empty(d.Forms); Assert.Equal(3, r.Run("rev-list", "--parents", "-1", "HEAD").Split(' ').Length); Assert.StartsWith("Merge branch 'main' of", r.Run("log", "-1", "--format=%s"));
        await d.Tool("復原"); r.Run("config", "pull.rebase", "true"); await d.Ref("refs/heads/main", FetchPull);
        Assert.Equal("本機加 f\n遠端 main e", r.Run("log", "-2", "--format=%s").ReplaceLineEndings("\n")); r.Run("config", "--unset", "pull.rebase");

        // 會衝突的先問，按取消就只下載
        far("main", "a", "遠端\n"); r.Write("a", "本機\n"); r.Commit("本機改 a"); await d.Reload(); var mine = At("main"); d.Forms.Clear();
        Form.Auto = f => { d.Forms.Add(f.Title); return false; };
        await d.Ref("refs/heads/main", FetchPull); Assert.Equal(["Pull 可能會有衝突"], d.Forms); Assert.Equal(mine, At("main")); Assert.Equal(RepoState.None, w.Snap!.State);

        w.Close();
    });

    [Fact]
    public Task Fetch_other_branch() => OnUi(async () =>
    {
        var (r, far) = WithTeammate(); using var _ = r;
        var d = new Driver(r); var w = d.W; string At(string rev) => r.Run("rev-parse", rev);
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        MenuItem Entry(string full) => d.RefMenu(full).OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text.StartsWith(FetchPull));

        // 沒有追蹤分支的不能按
        Assert.False(Entry("refs/heads/solo").IsEnabled); Assert.True(Entry("refs/heads/main").IsEnabled);

        // 不是目前分支：不切換，直接快轉；之前的步驟照樣可以復原
        far("dev", "c", "c\n"); await d.Reload(); var dev = At("dev"); d.Forms.Clear();
        await d.Ref("refs/heads/dev", FetchPull);
        Assert.Empty(d.Forms); Assert.Equal(At("origin/dev"), At("dev")); Assert.NotEqual(dev, At("dev")); Assert.Equal("main", w.Snap!.Status.Branch); Assert.False(File.Exists(r.Full("c"))); Assert.Empty(w.Snap!.Status.Files);
        await d.Tool("復原"); Assert.Equal(dev, At("dev")); Assert.Equal("origin/dev", r.Run("rev-parse", "--abbrev-ref", "dev@{u}"));

        // 不是目前分支而且兩邊都有新的 commit：只下載，說明原因，分支不動
        r.Run("switch", "-q", "dev"); r.Write("mine", "m\n"); r.Commit("只在本機 dev"); r.Run("switch", "-q", "main"); await d.Reload(); dev = At("dev"); d.Forms.Clear();
        await d.Ref("refs/heads/dev", FetchPull); Assert.Equal([FetchPull], d.Forms); Assert.Equal(dev, At("dev")); Assert.Equal("main", w.Snap!.Status.Branch);

        // 在另一個 worktree 使用中的分支：git 會拒絕，要說得出原因
        var tree = Path.Combine(r.Root, "tree"); r.Run("branch", "-f", "dev", "origin/dev~1"); r.Run("worktree", "add", "-q", tree, "dev"); await d.Reload(); dev = At("dev"); string intro = "";
        d.Answer = f => intro = f.Intro; d.Forms.Clear(); await d.Ref("refs/heads/dev", FetchPull); d.Answer = _ => { };
        Assert.Contains(FetchPull + "失敗", d.Forms); Assert.Contains("worktree", intro); Assert.Equal(dev, At("dev"));

        w.Close();
    });

    /// <summary>下載途中切到別的專案：合併不能做到別的專案上。</summary>
    [Fact]
    public Task Pull_stays_in_its_project() => OnUi(async () =>
    {
        var (r, far) = WithTeammate(); using var _ = r;
        var other = Path.Combine(r.Root, "other"); r.Run("clone", "-q", Path.Combine(r.Root, "origin.git"), other);
        far("main", "b", "b\n"); r.Run("-C", other, "fetch", "-q", "origin", "main"); // 另一個專案也有下載好、還沒合併的
        var s = Settings.InMemory(); s.Add(r.Dir); s.Add(other); var d = new Driver(r, s); var w = d.W;
        RepoItem Repo(string path) => w.RepoList.Items.Cast<RepoItem>().Single(x => x.Path == path);
        string here = r.Run("rev-parse", "HEAD"), there = r.Run("-C", other, "rev-parse", "HEAD");
        foreach (var go in new Action[] { () => w.PullButton.RaiseEvent(new(ButtonBase.ClickEvent)), () => d.RefMenu("refs/heads/main").OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text == FetchPull).RaiseEvent(new(MenuItem.ClickEvent)) })
        {
            w.OpenRepo(Repo(r.Dir), true); await d.Settle();
            go(); while (w.Toolbar.IsEnabled) await Task.Delay(5); // 開始下載了
            w.OpenRepo(Repo(other), true);
            while (!w.Toolbar.IsEnabled) await Task.Delay(20);
            await Task.Delay(1500); await d.Settle(); // 留時間給可能誤跑的第二步
            Assert.Equal(there, r.Run("-C", other, "rev-parse", "HEAD")); Assert.Equal(here, r.Run("rev-parse", "HEAD"));
        }
        w.Close();
    });

    /// <summary>真的在做事才轉圈；等使用者輸入、背景確認都不轉。</summary>
    [Fact]
    public Task Busy_indicator() => OnUi(async () =>
    {
        using var r = new TempRepo(true); r.Write("a", "1\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main"); r.Write("a", "2\n"); r.Commit("two");
        var d = new Driver(r); var w = d.W; var fetch = w.Toolbar.Children.OfType<Button>().First(b => (string)b.Content == "Fetch");
        (bool Status, bool Push, bool Fetch) On() => (w.StatusSpinner.IsVisible, Busy.GetActive(w.PushButton), Busy.GetActive(fetch));
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle(); Assert.Equal((false, false, false), On());

        fetch.RaiseEvent(new(ButtonBase.ClickEvent)); await Task.Delay(1); Assert.Equal((true, false, true), On()); Shot((FrameworkElement)w.Content, "busy"); await d.Settle(); Assert.Equal((false, false, false), On());

        Form.Auto = null; (bool, bool, bool)? asking = null;
        var closing = w.Dispatcher.InvokeAsync(async () =>
        {
            while (w.OwnedWindows.Count == 0 || !w.OwnedWindows[0].IsLoaded) await Task.Delay(20);
            await Task.Delay(100); asking = On(); w.OwnedWindows[0].Close();
        }, DispatcherPriority.Background).Task.Unwrap();
        await d.Tool("Push"); await closing; Assert.Equal((false, false, false), asking); Assert.Equal((false, false, false), On());

        await Task.Delay(2100); var flashed = false; w.StatusSpinner.IsVisibleChanged += (_, _) => flashed = true;
        w.CheckForChanges(); Assert.False(w.Loading.IsCompleted); await d.Settle(); Assert.False(flashed);
        w.Close();
    });

    [Fact]
    public Task Sidebar_toggles() => OnUi(async () =>
    {
        using var r = new TempRepo();
        r.Write("a", "1\n"); r.Commit("one");
        var s = Settings.InMemory(); s.Add(r.Dir);
        var d = new Driver(r, s); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        w.RepoColumn.Width = new(300); await d.Settle(); // 使用者拉過的寬度
        double graph = w.CommitList.ActualWidth;
        Shot((FrameworkElement)w.Content, "sidebar-open"); Assert.Equal("收起專案清單 (Ctrl+B)", w.SidebarButton.ToolTip);

        await d.Click(w.SidebarButton); Shot((FrameworkElement)w.Content, "sidebar-closed");
        Assert.False(w.RepoList.IsVisible); Assert.True(s.HideRepos); Assert.Equal("展開專案清單 (Ctrl+B)", w.SidebarButton.ToolTip);
        Assert.InRange(w.CommitList.ActualWidth - graph, 300, 310); // 空出來的全部給右邊
        await d.Tool("Fetch"); Assert.DoesNotContain(d.Forms, f => f.Contains("無法")); // 收起來時其他功能照常

        var again = new MainWindow(s) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = 0, ShowActivated = false, ShowInTaskbar = false }; // 下次啟動還是收起來的
        again.Show(); await again.Loading; Assert.False(again.RepoList.IsVisible);
        for (Task? t = null; t != again.Loading || !again.RepoSummary.Text.Contains("個專案，"); await Task.Delay(20)) await (t = again.Loading); // 背景的 git 還沒結束，暫存資料夾會刪不掉
        again.ToggleSidebar(); await again.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle); Assert.True(again.RepoList.IsVisible); Assert.Equal(242, again.RepoColumn.ActualWidth, 1.0); again.Close();

        s.HideRepos = true; w.PaletteItems().Single(i => i.Text == "展開專案清單").Run(); await d.Settle(); // Ctrl+P 也找得到
        Assert.True(w.RepoList.IsVisible); Assert.Equal(300, w.RepoColumn.ActualWidth, 1.0); Assert.Equal(graph, w.CommitList.ActualWidth, 1.0);
        w.Close();
    });

    /// <summary>標籤、本機分支、遠端分支都是版本位置，同一個 commit 上再多也要全部看得到。</summary>
    [Fact]
    public Task Tags_stay_visible() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("一次部署四台");
        foreach (var t in new[] { "v0.0.27-rc.5", "deploy/web/test/20261229.5", "deploy/cms/test/20261229.3", "deploy/api/test/20261229.4" }) r.Run("tag", t);
        r.Write("a", "2\n"); r.Commit("升級套件，修補弱點");
        foreach (var b in new[] { "staging", "deploy" }) r.Run("branch", b);
        r.Run("push", "-q", "origin", "main", "staging", "deploy", "main:deploy_batch"); r.Run("tag", "v2.0.7-rc.2"); r.Run("tag", "v2.0.7");
        r.Run("switch", "-qc", "develop"); r.Write("a", "3\n"); r.Commit("下一版");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        SubjectCell Cell(string subject) => Find<SubjectCell>(w.CommitList).Single(c => ((CommitRow)c.DataContext).Subject == subject);
        foreach (var (width, shot) in new[] { (1536.0, "tags"), (1260, "tags-medium"), (w.MinWidth, "tags-narrow"), (1536, "tags-again") })
        {
            w.Width = width; await d.Settle(); Shot((FrameworkElement)w.Content, shot);
            var busy = Cell("升級套件，修補弱點"); var deploy = Cell("一次部署四台"); var plain = Cell("下一版");
            Assert.Equal(["v2.0.7", "v2.0.7-rc.2", "deploy", "main", "staging", "origin/deploy", "origin/deploy_batch", "origin/main", "origin/staging"], busy.Shown.Pills.Select(p => p.Text));
            Assert.Equal(["v0.0.27-rc.5", "deploy/api/test/20261229.4", "deploy/cms/test/20261229.3", "deploy/web/test/20261229.5"], deploy.Shown.Pills.Select(p => p.Ref.Name));
            foreach (var c in new[] { busy, deploy, plain })
            {
                Assert.InRange(c.ActualHeight, c.Shown.Height - 1, c.Shown.Height + 1); // 列高要跟著換行，不然下面幾行會被切掉
                var item = (ListViewItem)w.CommitList.ItemContainerGenerator.ContainerFromItem(c.DataContext);
                Assert.Equal(item.ActualHeight, Find<GraphCell>(item).Single().ActualHeight, 1.0); // 線要畫滿整列，上下才接得起來
            }
            Assert.InRange(plain.ActualHeight, 27, 29); // 沒放滿的列維持原本高度
        }
        w.Close();
    });

    [Fact]
    public Task Filter_graph() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("base"); r.Run("push", "-q", "-u", "origin", "main");
        r.Run("switch", "-qc", "feature/x"); r.Write("x", "1\n"); r.Commit("在 x"); r.Run("push", "-q", "-u", "origin", "feature/x"); r.Run("remote", "set-head", "origin", "feature/x");
        r.Run("switch", "-qc", "old/y", "main"); r.Write("y", "1\n"); r.Commit("在 y"); r.Run("tag", "v1"); r.Run("switch", "-q", "main"); r.Write("a", "2\n"); r.Commit("在 main"); r.Write("a", "3\n");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        string[] Shown() => d.Rows.Where(c => c.Hash is not null).Select(c => c.Subject).Order().ToArray();
        string[] Sorted(params string[] s) => s.Order().ToArray();
        RefNode Node(string key) => Flat(w.RefTree.Items.Cast<RefNode>()).First(n => n.Key == key);
        static IEnumerable<RefNode> Flat(IEnumerable<RefNode> n) => n.SelectMany(x => Flat(x.Children).Prepend(x));
        Assert.Equal(Sorted("base", "在 main", "在 x", "在 y"), Shown()); Assert.Equal(Visibility.Collapsed, w.FilterBar.Visibility);

        // 隱藏：本機和它的遠端一起，預設分支的捷徑 origin/HEAD 也不能讓它又出現；未提交的變更仍接在目前位置
        await d.Ref("refs/heads/feature/x", "從分支圖隱藏");
        Assert.Equal(Sorted("base", "在 main", "在 y"), Shown()); Assert.Equal(Visibility.Visible, w.FilterBar.Visibility); Assert.Contains("隱藏了 2 個", w.FilterText.Text);
        Assert.Equal(0.45, Node("refs/heads/feature/x").Opacity); Assert.Equal(1, Node("refs/heads/main").Opacity);
        Assert.Null(d.Rows[0].Hash); Assert.NotEmpty(d.Rows[0].Graph!.Lines);
        Assert.False(w.RefItems(Node("refs/heads/main")).OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text == "從分支圖隱藏").IsEnabled); // 目前分支不能藏
        await d.Ref("local/old", "從分支圖隱藏"); Assert.Contains("在 y", Shown()); // 標籤還在，所以看得到
        await d.Ref("tags", "從分支圖隱藏"); Assert.Equal(Sorted("base", "在 main"), Shown());
        await d.Ref("refs/heads/feature/x", "在分支圖顯示"); Assert.Equal(Sorted("base", "在 main", "在 x"), Shown());

        // 只看：可以加一條，也可以拿掉；點沒顯示的分支不會把整個歷史翻一遍
        await d.Ref("refs/heads/feature/x", "分支圖只看這個分支"); Assert.Equal(Sorted("base", "在 x"), Shown()); Assert.Contains("只顯示：feature/x", w.FilterText.Text);
        var item = (TreeViewItem)w.RefTree.ItemContainerGenerator.ContainerFromIndex(0); item.IsSelected = false;
        await d.Menu(w.PaletteItems().Where(i => i.Text == "main").Select(i => (object)new MenuItem { Header = new TextBlock { Text = i.Text } }), "main");
        w.PaletteItems().First(i => i.Text == "old/y").Run(); await d.Settle(); Assert.Contains("沒有顯示在分支圖上", w.StatusText.Text);
        await d.Ref("refs/heads/main", "分支圖也看這個分支"); Assert.Equal(Sorted("base", "在 main", "在 x"), Shown());
        w.ScopeBox.SelectedIndex = 2; await d.Settle(); Assert.Equal(3, Shown().Length); w.ScopeBox.SelectedIndex = 0; await d.Settle();
        // 換到工作區時不顯示提示列；搜尋也只找顯示的分支
        w.WorkMode.IsChecked = true; Assert.Equal(Visibility.Collapsed, w.FilterBar.Visibility); w.HistoryMode.IsChecked = true; Assert.Equal(Visibility.Visible, w.FilterBar.Visibility);
        Shot((FrameworkElement)w.Content, "filter");
        // 分支被刪掉也不會出錯
        r.Run("branch", "-D", "feature/x"); r.Run("update-ref", "-d", "refs/remotes/origin/feature/x"); await d.Reload(); Assert.Equal(Sorted("base", "在 main"), Shown());
        await d.Ref("refs/heads/main", "分支圖顯示全部"); Assert.Equal(Visibility.Collapsed, w.FilterBar.Visibility); Assert.Contains("在 y", Shown());
        Assert.DoesNotContain(d.Forms, f => f.Contains("無法")); w.Close();
    });

    [Fact]
    public Task Palette_search() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Commit("one"); r.Run("branch", "feature/login"); r.Run("branch", "fix/blog"); r.Run("tag", "v1");
        using var other = new TempRepo(); other.Write("a", "1\n"); other.Commit("other");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();

        List<PaletteItem> all = [new("分支", "feature/login", "", () => { }), new("分支", "blogin", "", () => { }), new("專案", "login", "公司  main", () => { }), new("操作", "Push", "將本機分支推送到遠端", () => { })];
        Assert.Equal(["login", "feature/login", "blogin"], Palette.Search(all, "LOGIN").Select(i => i.Text));
        Assert.Equal(["feature/login"], Palette.Search(all, "log feat").Select(i => i.Text)); Assert.Equal(["Push"], Palette.Search(all, "推送").Select(i => i.Text)); Assert.Empty(Palette.Search(all, "zzz"));

        var p = w.OpenPalette(); await d.Settle(); Assert.All(p.List.Items.Cast<PaletteItem>(), i => Assert.True(i.Kind is "操作" or "專案"));
        Shot((FrameworkElement)p.Content, "palette-empty");
        p.Input.Text = "log"; await d.Settle(); Shot((FrameworkElement)p.Content, "palette"); Assert.Equal("feature/login", ((PaletteItem)p.List.SelectedItem).Text);
        p.Choose((PaletteItem)p.List.SelectedItem, true); await d.Settle(); Assert.Equal("feature/login", w.Snap!.Status.Branch); Assert.Empty(w.OwnedWindows); // Ctrl+Enter 切換過去

        p = w.OpenPalette(); p.Input.Text = "重新"; p.Close();
        d.Answer = f => { if (f.Title == "新標籤") f["name"] = "v2"; };
        p = w.OpenPalette(); p.Input.Text = "標籤 建立"; Assert.Equal("標籤", ((PaletteItem)p.List.Items[0]).Text); p.Choose((PaletteItem)p.List.Items[0], false); await d.Settle();
        Assert.Contains("v2", r.Run("tag")); w.Close();
    });

    [Fact]
    public Task Drag_branches() => OnUi(async () =>
    {
        using var r = new TempRepo(true);
        r.Write("a", "1\n"); r.Write("中文 檔.txt", "1\n"); r.Commit("one"); r.Run("push", "-q", "-u", "origin", "main");
        r.Run("switch", "-qc", "x"); r.Write("a", "x\n"); r.Write("中文 檔.txt", "x\n"); r.Commit("x 改"); r.Run("switch", "-qc", "ok", "main"); r.Write("b", "b\n"); r.Commit("加 b");
        r.Run("switch", "-q", "main"); r.Write("a", "m\n"); r.Write("中文 檔.txt", "m\n"); r.Commit("main 改");
        var d = new Driver(r); var w = d.W;
        w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle();
        RefInfo R(string full) => w.Snap!.Refs.Single(x => x.Full == full);
        static string[] Names(IEnumerable<object> items) => items.OfType<MenuItem>().Select(m => ((TextBlock)m.Header).Text).ToArray();

        Assert.Empty(w.DropItems(R("refs/heads/x"), R("refs/heads/x")));
        Assert.Equal(["把 x 合併到 main…", "把 x rebase 到 main 後面…"], Names(w.DropItems(R("refs/heads/x"), R("refs/heads/main"))));
        Assert.Equal(["把 origin/main 合併到 x…"], Names(w.DropItems(R("refs/remotes/origin/main"), R("refs/heads/x"))));
        Assert.Equal(["把 x rebase 到 origin/main 後面…"], Names(w.DropItems(R("refs/heads/x"), R("refs/remotes/origin/main"))));

        // 合併前會先列出可能衝突的檔案；檢查本身不能改到任何東西
        Form? asked = null; d.Answer = f => { if (f.Checking is not null) asked = f; };
        Form.Auto = f => { d.Forms.Add(f.Title); d.Answer(f); return f.Checking is null; }; // 合併的視窗先按取消
        await d.Menu(w.DropItems(R("refs/heads/x"), R("refs/heads/main")), "合併到 main"); var (text, warn) = await asked!.Checking!(default);
        Assert.True(warn); Assert.Contains("2 個檔案可能會衝突", text); Assert.Contains("中文 檔.txt", text); Assert.Empty(w.Snap!.Status.Files); Assert.Equal("", r.Run("status", "--porcelain"));
        await d.Menu(w.DropItems(R("refs/heads/ok"), R("refs/heads/main")), "合併到 main"); Assert.Equal(("預先檢查：不會有衝突", false), await asked.Checking!(default));
        Assert.Null(await Ops.ConflictsAsync(r.Dir, "HEAD", "refs/heads/沒有"));

        // 目標不是目前分支：先切過去再合併，兩步都能復原
        Form.Auto = f => { d.Forms.Add(f.Title); d.Answer(f); return true; };
        await d.Menu(w.DropItems(R("refs/heads/main"), R("refs/heads/ok")), "合併到 ok"); Assert.Contains("會先切換到 ok", asked!.Intro);
        Assert.Equal("ok", w.Snap!.Status.Branch); Assert.Equal("m\n", r.Read("a")); Assert.Equal("Merge branch 'main' into ok", r.Run("log", "-1", "--format=%s"));
        await d.Tool("復原"); await d.Tool("復原"); Assert.Equal("main", w.Snap!.Status.Branch); Assert.Equal("加 b", r.Run("log", "-1", "--format=%s", "ok"));
        await d.Menu(w.DropItems(R("refs/heads/ok"), R("refs/heads/main")), "rebase 到 main"); Assert.Equal("加 b\nmain 改\none", r.Run("log", "--format=%s").ReplaceLineEndings("\n"));

        // Pull 下載後發現會衝突，可以先停下來
        var far = Path.Combine(r.Root, "far"); r.Run("clone", "-q", Path.Combine(r.Root, "origin.git"), far); File.WriteAllText(Path.Combine(far, "a"), "遠端\n");
        r.Run("-C", far, "-c", "user.name=別人", "-c", "user.email=o@example.invalid", "commit", "-qam", "遠端改 a"); r.Run("-C", far, "push", "-q");
        await d.Ref("refs/heads/main", "切換到"); var before = r.Run("rev-parse", "HEAD"); d.Forms.Clear();
        Form.Auto = f => { d.Forms.Add(f.Title); return f.Title != "Pull 可能會有衝突"; };
        await d.Tool("Pull"); Assert.Equal(["Pull", "Pull 可能會有衝突"], d.Forms); Assert.Equal(before, r.Run("rev-parse", "HEAD")); Assert.Equal(RepoState.None, w.Snap!.State); Assert.Equal("Pull ↓1", w.PullButton.Content);
        w.Close();
    });

    [Fact]
    public Task Group_projects() => OnUi(async () =>
    {
        using var r = new TempRepo(); var s = Settings.InMemory();
        foreach (var n in new[] { "a", "b", "c" }) { var p = Path.Combine(r.Root, "code", n); r.Run("init", "-q", "-b", "main", p); s.Add(p); }
        var d = new Driver(r, s); var w = d.W; var list = w.RepoList; await d.Settle();
        RepoItem R(string name) => list.Items.Cast<RepoItem>().Single(x => x.Name == name);
        string View() => string.Join(" | ", ((System.Windows.Data.ListCollectionView)list.ItemsSource).Groups!.Cast<System.Windows.Data.CollectionViewGroup>().Select(g => $"{g.Name}={string.Concat(g.Items.Cast<RepoItem>().Select(x => x.Name))}"));
        void Pick(params string[] names) { foreach (var n in names) if (!list.SelectedItems.Contains(R(n))) list.SelectedItems.Add(R(n)); foreach (var x in list.SelectedItems.Cast<RepoItem>().Where(x => !names.Contains(x.Name)).ToList()) list.SelectedItems.Remove(x); }
        string Picked() => string.Concat(list.Items.Cast<RepoItem>().Where(list.SelectedItems.Contains).Select(x => x.Name));
        List<object> Popup(DependencyObject? at = null)
        {
            if (at is UIElement u) u.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right) { RoutedEvent = Mouse.PreviewMouseDownEvent });
            list.ContextMenu.RaiseEvent(new(ContextMenu.OpenedEvent)); return list.ContextMenu.Items.Cast<object>().ToList();
        }
        static IEnumerable<object> Sub(IEnumerable<object> items, string text) => items.OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text.Contains(text)).Items.Cast<object>();
        ListBoxItem Row(string name) { list.UpdateLayout(); return Find<ListBoxItem>(list).Single(x => x.DataContext == R(name)); }
        System.Windows.Controls.Primitives.ToggleButton Head(string g) { list.UpdateLayout(); return Find<System.Windows.Controls.Primitives.ToggleButton>(RepoGroups.Section(list, g)!).First(); }

        // 空的分組：建立後看得到，搜尋時不顯示，名稱不能重複
        d.Answer = f => f["name"] = " 客戶甲 "; await d.Click(w.NewGroupButton);
        Assert.Equal("code=abc | 客戶甲=", View()); Assert.True(Head("客戶甲").IsVisible); Assert.Contains("已建立分組", w.StatusText.Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.Click(w.NewGroupButton)); Assert.Equal("code=abc | 客戶甲=", View());
        w.RepoFilter.Text = Path.DirectorySeparatorChar + "b"; Assert.Equal("code=b", View()); w.RepoFilter.Text = "";

        // 一次選多個移入：不會切換專案，移完還是選著
        list.SelectedItem = R("c"); await d.Settle(); Assert.Equal("c - Git Desk", w.Title);
        Pick("a", "b"); Assert.Equal("c - Git Desk", w.Title); await d.Settle(); Shot((FrameworkElement)w.Content, "groups");
        await d.Menu(Sub(Popup(), "把 2 個專案移到分組"), "客戶甲"); Assert.Equal("code=c | 客戶甲=ab", View()); Assert.Equal("ab", Picked()); Assert.Equal("c - Git Desk", w.Title);
        d.Answer = f => f["name"] = "新的"; await d.Menu(Sub(Popup(), "移到分組"), "新分組"); Assert.Equal("code=c | 客戶甲= | 新的=ab", View());

        // 分組的選單
        d.Answer = f => f["name"] = "客戶乙"; await d.Menu(Popup(Head("新的")), "重新命名"); Assert.Equal("code=c | 客戶乙=ab | 客戶甲=", View());
        d.Answer = _ => { }; await d.Menu(Popup(Head("客戶甲")), "刪除分組"); Assert.Equal("code=c | 客戶乙=ab", View()); d.Forms.Clear();
        await d.Menu(Popup(Head("客戶乙")), "刪除分組"); Assert.Equal(["刪除分組"], d.Forms); Assert.Equal("code=c | 未分組=ab", View());
        Assert.False(Popup(Head("未分組")).OfType<MenuItem>().Single(m => ((TextBlock)m.Header).Text.StartsWith("刪除")).IsEnabled);
        Assert.Contains(Popup(list).OfType<MenuItem>(), m => ((TextBlock)m.Header).Text == "新分組…");

        // 拖曳：提示和結果一致，整批一起移
        string Drag(object data, FrameworkElement to, double at = .5)
        {
            DragEventArgs Raise(RoutedEvent ev) { var x = (DragEventArgs)typeof(DragEventArgs).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single()
                .Invoke([data is string g ? new DataObject("GitDesk.RepoGroup", g) : new DataObject(typeof(RepoItem[]), data), DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, to, new Point(5, to.ActualHeight * at)]); x.RoutedEvent = ev; to.RaiseEvent(x); return x; }
            var e = Raise(DragDrop.DragOverEvent); var text = w.StatusText.Text; Assert.Equal(e.Effects == DragDropEffects.Move, text.StartsWith("放開"));
            if (Environment.GetEnvironmentVariable("GITDESK_SHOTS") is not null) { list.UpdateLayout(); Shot((FrameworkElement)w.Content, "groups-drag-" + d.Forms.Count); d.Forms.Add(""); }
            Raise(DragDrop.DropEvent); return text;
        }
        RepoItem[] Items(string names) => names.Select(c => R(c.ToString())).ToArray();
        s.AddGroup("客戶甲"); w.RepoFilter.Text = "x"; w.RepoFilter.Text = ""; await d.Settle();
        Assert.Equal("放開：把 2 個專案 移到分組「客戶甲」", Drag(Items("ab"), Head("客戶甲"))); Assert.Equal("code=c | 客戶甲=ab", View());
        Assert.Equal("拖到其他專案或分組上放開", Drag(Items("ab"), Head("客戶甲"))); Assert.Equal("拖到其他專案或分組上放開", Drag(Items("ab"), Row("a"))); Assert.Equal("code=c | 客戶甲=ab", View());
        Assert.Equal("放開：把 a 移到 b 下方", Drag(Items("a"), Row("b"), .9)); Assert.Equal("code=c | 客戶甲=ba", View());
        Assert.Equal("放開：把 c 移到分組「客戶甲」的 a 上方", Drag(Items("c"), Row("a"), .1)); Assert.Equal("客戶甲=bca", View());
        await d.Menu(Popup(Head("客戶甲")), "依名稱排序"); Assert.Equal("客戶甲=abc", View());
        s.AddGroup("客戶乙"); w.RepoFilter.Text = "x"; w.RepoFilter.Text = ""; Assert.Equal("客戶乙= | 客戶甲=abc", View());
        Assert.Equal("放開：把分組「客戶甲」移到「客戶乙」上方", Drag("客戶甲", Head("客戶乙"), .1)); Assert.Equal("客戶甲=abc | 客戶乙=", View());

        // 按下時先不切換專案，放開才開；點已經選起來的其中一個，放開後只剩它
        void Mouse_(string name, RoutedEvent ev, bool handled) { var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = ev }; Row(name).RaiseEvent(e); Assert.Equal(handled, e.Handled); }
        list.SelectedItem = R("c"); await d.Settle(); Assert.Equal("c - Git Desk", w.Title);
        Mouse_("a", Mouse.PreviewMouseDownEvent, false); list.SelectedItem = R("a"); Assert.Equal("c - Git Desk", w.Title);
        Mouse_("a", Mouse.PreviewMouseUpEvent, false); await d.Settle(); Assert.Equal("a - Git Desk", w.Title);
        Pick("a", "b", "c"); Mouse_("b", Mouse.PreviewMouseDownEvent, true); Assert.Equal("abc", Picked());
        Mouse_("b", Mouse.PreviewMouseUpEvent, false); await d.Settle(); Assert.Equal("b", Picked()); Assert.Equal("b - Git Desk", w.Title);

        async Task Press(Button b) { Assert.True(b.IsEnabled); ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(b)).Invoke(); await d.Settle(); }
        // 全部收起、展開；收起來的分組調整後還是收著，也能直接放進去
        await Press(w.CollapseAllGroups); list.UpdateLayout(); Assert.DoesNotContain(Find<ListBoxItem>(list), x => x.IsVisible);
        Drag(Items("a"), Head("客戶乙")); Assert.Equal("客戶甲=bc | 客戶乙=a", View()); list.UpdateLayout(); Assert.DoesNotContain(Find<ListBoxItem>(list), x => x.IsVisible);
        await d.Settle(); w.RepoFilter.Text = "x"; w.RepoFilter.Text = ""; await d.Settle(); list.UpdateLayout(); Assert.DoesNotContain(Find<ListBoxItem>(list), x => x.IsVisible);
        Head("客戶乙").IsChecked = true; w.RepoFilter.Text = "x"; w.RepoFilter.Text = ""; await d.Settle(); list.UpdateLayout(); Assert.Equal(["a"], Find<ListBoxItem>(list).Where(x => x.IsVisible).Select(x => ((RepoItem)x.DataContext).Name));
        await Press(w.ExpandAllGroups); Assert.True(Row("a").IsVisible); Assert.True(Row("b").IsVisible);

        // 從清單移除很多個要先確認；檔案還在，自己建的分組也還在
        Pick("a", "b"); d.Forms.Clear(); Form.Auto = f => { d.Forms.Add(f.Title); return false; };
        await d.Menu(Popup(), "從清單移除 2 個專案"); Assert.Equal(["從清單移除"], d.Forms); Assert.Equal(3, s.Repos.Count);
        Form.Auto = f => true; await d.Menu(Popup(), "從清單移除 2 個專案"); Assert.Equal("客戶甲=c | 客戶乙=", View()); Assert.True(Directory.Exists(Path.Combine(r.Root, "code", "a", ".git")));
        w.Close();
    });

    [Fact]
    public Task Many_projects() => OnUi(async () =>
    {
        using var r = new TempRepo(); var s = Settings.InMemory();
        for (int i = 0; i < 48; i++) { var p = Path.Combine(r.Root, "g" + i % 4, "專案" + i.ToString("00")); Directory.CreateDirectory(Path.Combine(p, ".git")); s.Add(p); }
        var d = new Driver(r, s); var w = d.W; var list = w.RepoList; await d.Settle(); list.UpdateLayout();
        var sv = Find<ScrollViewer>(list).First();
        IEnumerable<string> Heads() => Find<GroupItem>(list).Where(g => g.IsVisible && g.TranslatePoint(new(), list) is var at && at.Y > -10 && at.Y < list.ActualHeight - 20).Select(g => (string)((System.Windows.Data.CollectionViewGroup)g.DataContext).Name).ToList();
        int Rows() => Find<ListBoxItem>(list).Count(x => x.IsVisible && x.TranslatePoint(new(), list) is var at && at.Y > -x.ActualHeight && at.Y < list.ActualHeight);
        async Task Press(Button b) { ((System.Windows.Automation.Provider.IInvokeProvider)new System.Windows.Automation.Peers.ButtonAutomationPeer(b)).Invoke(); await d.Settle(); list.UpdateLayout(); }

        // 只建立看得到的列，專案很多時才不會每次都重畫整份
        Assert.InRange(Find<ListBoxItem>(list).Count(), 5, 24);
        // 移動專案後停在原來的位置
        sv.ScrollToVerticalOffset(900); await d.Settle(); list.UpdateLayout(); var before = sv.VerticalOffset; Assert.InRange(before, 850, 950);
        await d.Menu(w.RepoMenu([list.Items.Cast<RepoItem>().First()]).OfType<MenuItem>().First(m => m.Items.Count > 0).Items.Cast<object>(), "g1"); list.UpdateLayout(); Assert.InRange(sv.VerticalOffset, before - 60, before + 60);

        // 新分組捲到看得見
        d.Answer = f => f["name"] = "zz 最後面"; sv.ScrollToTop(); await d.Settle(); await d.Click(w.NewGroupButton); list.UpdateLayout(); Assert.Contains("zz 最後面", Heads());
        d.Answer = f => f["name"] = "aa 最前面"; await d.Click(w.NewGroupButton); list.UpdateLayout(); Assert.Contains("aa 最前面", Heads());

        // 全部收起、展開時，捲過去還沒看到的分組也一樣
        sv.ScrollToTop(); await d.Settle(); await Press(w.CollapseAllGroups); Assert.Equal(["aa 最前面", "g0", "g1", "g2", "g3", "zz 最後面"], Heads()); Assert.Equal(0, Rows());
        await Press(w.ExpandAllGroups); sv.ScrollToEnd(); await d.Settle(); list.UpdateLayout(); Assert.True(Rows() > 5); Assert.Contains("zz 最後面", Heads());
        await Press(w.CollapseAllGroups); sv.ScrollToTop(); await d.Settle(); list.UpdateLayout(); Assert.Equal(0, Rows()); Assert.Equal(6, Heads().Count());
        Assert.Equal(48, s.Repos.Count); w.Close();
    });

    [Fact]
    public Task Ask_flow() => OnUi(async () =>
    {
        const string Shut = "11111111-2222-3333-4444-555555555555", Open = "22222222-2222-3333-4444-555555555555", Copy = "33333333-2222-3333-4444-555555555555", New = "44444444-2222-3333-4444-555555555555", Gone = "55555555-2222-3333-4444-555555555555", Half = "66666666-2222-3333-4444-555555555555";
        using var r = new TempRepo(true); using var f = new FakeAgents(); AgentScanner.Default = f.Scanner; r.Write("a", "1\n"); r.Commit("one");
        string At(int minutes) => DateTime.UtcNow.AddMinutes(minutes).ToString("o"); string Said(string text) => FakeAgents.J(new { type = "assistant", cwd = r.Dir, timestamp = At(0), message = new { role = "assistant", content = new[] { FakeAgents.Text(text) } } });
        string[] Record(string q, string a) => [FakeAgents.J(FakeAgents.User(r.Dir, q, kind: null, at: At(0))), Said(a)];
        var shut = f.Talk(r.Dir, Shut, FakeAgents.User(r.Dir, "先前的問題", at: At(-9)), FakeAgents.Claude_(r.Dir, FakeAgents.Text("先前的回答"))); f.Talk(r.Dir, Open, FakeAgents.User(r.Dir, "開著的", at: At(-5))); f.Live(Open, r.Dir, "idle");
        var missing = f.Folder("missing"); f.Talk(missing, Gone, FakeAgents.User(r.Dir, "資料夾不見了", at: At(-20)), FakeAgents.User(missing, "x", at: At(-20)));
        FakeCommand cmd = null!; AgentAsk.Find = t => t == "Claude" ? cmd?.Exe : null;
        var d = new Driver(r); var w = d.W; w.OpenRepo(w.RepoList.Items.Cast<RepoItem>().Single(), true); await d.Settle(); await w.ScanSessionsAsync(); w.SessionMode.IsChecked = true; await d.Settle();
        string Now() => ((SessionRow)w.SessionList.SelectedItem).S.Id; string[] Talk() => w.SessionTalk.Items.Cast<TurnRow>().Select(t => t.Who + "：" + t.Text).ToArray();
        async Task Pick(string id) { w.SessionList.SelectedItem = w.SessionList.Items.Cast<SessionRow>().First(x => x.S.Id == id); await d.Settle(); }
        async Task Until(Func<bool> ok, string what) { for (int i = 0; i < 200 && !ok(); i++) await Task.Delay(50); Assert.True(ok(), what + "｜" + string.Join("｜", Talk()) + "｜" + w.StatusText.Text + "｜" + w.AskHint.Text); await d.Settle(); }
        void Press() => w.AskButton.RaiseEvent(new(ButtonBase.ClickEvent));

        // 沒有安裝指令
        await Pick(Shut); Assert.False(w.AskButton.IsEnabled); Assert.Contains("找不到 claude 指令", w.AskHint.Text);
        // 接著問：邊回答邊顯示，完成後改用紀錄裡的內容，不會重複
        cmd = new([FakeCommand.Init(Shut), FakeCommand.Uses("Read", new { file_path = "a.cs" }), FakeCommand.Start, FakeCommand.Delta("第一段")], [FakeCommand.Delta("，寫完了"), FakeCommand.Done("第一段，寫完了")], wait: true, then: (shut, () => Record("這個檔案在做什麼？", "第一段，寫完了")));
        await w.ScanSessionsAsync(); Assert.True(w.AskButton.IsEnabled); Assert.DoesNotContain("副本", w.AskHint.Text); Assert.Contains("不會修改", w.AskHint.Text);
        await d.Click(w.AskButton); Assert.False(cmd.Called); // 空白不送出
        w.AskText.Text = "這個檔案在做什麼？"; Press(); await Until(() => Talk().LastOrDefault() == "Claude：第一段", "邊回答邊顯示");
        Assert.Equal(["你：先前的問題", "Claude：先前的回答", "你：這個檔案在做什麼？", "Claude：第一段"], Talk()); Assert.Equal(("停止", ""), (w.AskButton.Content, w.AskText.Text)); Assert.Contains("--resume " + Shut, cmd.Args); Assert.DoesNotContain("--fork-session", cmd.Args);
        await w.ScanSessionsAsync(); Assert.Equal(AgentState.Working, ((SessionRow)w.SessionList.SelectedItem).S.State); Shot((FrameworkElement)w.Content, "ask-running");
        await Pick(Open); Assert.DoesNotContain("第一段", string.Join("", Talk())); Assert.Equal("發問", w.AskButton.Content); w.AskText.Text = "打到一半"; await Pick(Shut); Assert.Equal("", w.AskText.Text); // 草稿各自保留
        cmd.Go(); await Until(() => (string)w.AskButton.Content == "發問" && w.StatusText.Text == "Claude 回答完了", "回答完");
        Assert.Equal(["你：先前的問題", "Claude：先前的回答", "你：這個檔案在做什麼？", "Claude：第一段，寫完了"], Talk()); Assert.Equal("這個檔案在做什麼？", cmd.Input); Assert.Equal(AgentState.Closed, ((SessionRow)w.SessionList.SelectedItem).S.State);

        // 開著的：另開副本，答完跳到副本，原本的紀錄沒有變
        await Pick(Open); Assert.Equal("打到一半", w.AskText.Text); Assert.Contains("另開一份副本", w.AskHint.Text); w.AskText.Text = "現在做到哪？"; var file = Directory.GetFiles(f.Claude, Open + ".jsonl", SearchOption.AllDirectories).Single(); var before = File.ReadAllText(file);
        cmd = new([FakeCommand.Init(Copy)], [FakeCommand.Start, FakeCommand.Delta("做到一半"), FakeCommand.Done("做到一半")], then: (Path.Combine(Path.GetDirectoryName(file)!, Copy + ".jsonl"), () => Record("現在做到哪？", "做到一半"))); Press();
        await Until(() => w.StatusText.Text == "Claude 回答完了" && Now() == Copy && w.ShownSession.StartsWith(Copy), "跳到副本"); Assert.Contains("--fork-session", cmd.Args); Assert.Equal(["你：現在做到哪？", "Claude：做到一半"], Talk()); Assert.Equal(before, File.ReadAllText(file));

        // 停止和失敗：問題還在，可以改了再問
        await Pick(Shut); cmd = new([FakeCommand.Init(Shut), FakeCommand.Start, FakeCommand.Delta("才剛開始")], wait: true); w.AskText.Text = "會停掉的"; Press(); await Until(() => Talk().Last() == "Claude：才剛開始", "開始回答"); Press();
        await Until(() => (string)w.AskButton.Content == "發問" && w.StatusText.Text == "Claude 沒有完成回答", "停止"); Assert.Equal(["你：會停掉的", "Claude：才剛開始", "沒有完成：已停止"], Talk()[^3..]); Assert.Equal("會停掉的", w.AskText.Text);
        cmd = new([FakeAgents.J(new { type = "result", subtype = "success", is_error = true, result = "用量已達上限" })], exit: 1); Press(); await Until(() => Talk().Last() == "沒有完成：用量已達上限", "失敗原因"); Assert.Equal("會停掉的", w.AskText.Text); Assert.Empty(d.Forms); Shot((FrameworkElement)w.Content, "ask-failed");

        // 新提問
        d.Answer = x => { if (x.Title == "新提問") { Assert.Equal("Claude", x["tool"]); x["text"] = "這個專案在做什麼？"; } };
        cmd = new([FakeCommand.Init(New)], [FakeCommand.Start, FakeCommand.Delta("是範例"), FakeCommand.Done("是範例")], then: (Path.Combine(Path.GetDirectoryName(file)!, New + ".jsonl"), () => Record("這個專案在做什麼？", "是範例")));
        await d.Click(w.NewAsk); await Until(() => w.StatusText.Text == "Claude 回答完了" && Now() == New, "跳到新的"); Assert.Equal(["你：這個專案在做什麼？", "Claude：是範例"], Talk()); Assert.DoesNotContain("--resume", cmd.Args); Assert.Equal("新提問", w.NewAsk.Content);
        cmd = new([], exit: 1, error: "連不上"); await d.Click(w.NewAsk); await Until(() => d.Forms.Contains("提問沒有完成"), "新提問失敗要說"); Assert.Equal((New, "新提問"), (Now(), w.NewAsk.Content));

        // 新提問答到一半失敗：問題留在新的那個 session，再問一次就接著，舊的錯誤不見
        var half = Path.Combine(Path.GetDirectoryName(file)!, Half + ".jsonl");
        cmd = new([FakeCommand.Init(Half), FakeCommand.Start, FakeCommand.Delta("做到一")], [FakeAgents.J(new { type = "result", subtype = "error", is_error = true, result = "斷線" })], exit: 1, then: (half, () => Record("這個專案在做什麼？", "做到一"))); await d.Click(w.NewAsk);
        await Until(() => w.StatusText.Text == "Claude 沒有完成回答" && Now() == Half && w.AskText.Text != "", "答到一半"); Assert.Equal(["你：這個專案在做什麼？", "Claude：做到一", "沒有完成：斷線"], Talk()); Assert.Equal("這個專案在做什麼？", w.AskText.Text);
        cmd = new([FakeCommand.Init(Half), FakeCommand.Start, FakeCommand.Delta("這次好了"), FakeCommand.Done("這次好了")], then: (half, () => Record("這個專案在做什麼？", "這次好了"))); Press(); await Until(() => w.StatusText.Text == "Claude 回答完了" && (string)w.AskButton.Content == "發問", "再問一次");
        Assert.Equal("Claude：這次好了", Talk().Last()); Assert.DoesNotContain("斷線", string.Join("", Talk())); Assert.Contains("--resume " + Half, cmd.Args);

        // Codex 封存的對話要先取消封存，才問得了
        const string Old = "77777777-2222-3333-4444-555555555555"; Directory.CreateDirectory(f.Codex); var state = Path.Combine(f.Codex, "state_5.sqlite");
        using (var db = Sqlite.Create(state)) { db.Query("create table threads(id text, cwd text, title text, updated_at integer, archived integer, source text)"); db.Query($"insert into threads values('{Old}','{r.Dir}','封存的',{DateTimeOffset.UtcNow.ToUnixTimeSeconds()},1,'exec')"); }
        AgentAsk.Find = _ => cmd.Exe; w.SessionOld.IsChecked = true; w.SessionOld.RaiseEvent(new(ButtonBase.ClickEvent)); await d.Settle(); await w.ScanSessionsAsync(); await Pick(Old); Assert.Equal(("取消封存", true, false), (w.AskButton.Content, w.AskButton.IsEnabled, w.AskText.IsEnabled)); Assert.Contains("已經封存", w.AskHint.Text);
        Assert.Contains($"codex unarchive '{Old}'; codex resume '{Old}'", MainWindow.ResumeCommand(((SessionRow)w.SessionList.SelectedItem).S));
        cmd = new([], then: (Path.Combine(f.Root, "x"), () => { using var db = Sqlite.Create(state); db.Query("update threads set archived = 0"); return []; })); await d.Click(w.AskButton); await Until(() => (string)w.AskButton.Content == "發問" && w.AskButton.IsEnabled, "取消封存");
        Assert.Equal("unarchive " + Old, cmd.Args); Assert.Equal((Old, true), (Now(), w.AskText.IsEnabled)); AgentAsk.Find = t => t == "Claude" ? cmd.Exe : null;

        // 當初的資料夾已經不在
        Directory.Delete(missing); w.SessionScope.SelectedIndex = 1; await d.Settle(); await Pick(Gone); Assert.False(w.AskButton.IsEnabled); Assert.Contains("資料夾已經不在", w.AskHint.Text);
        // 還在回答時關閉要先問，確定後停掉指令
        await Pick(Shut); cmd = new([FakeCommand.Init(Shut), FakeCommand.Start, FakeCommand.Delta("還在")], wait: true); w.AskText.Text = "關閉時還在問"; Press(); await Until(() => Talk().Last() == "Claude：還在", "關閉前");
        d.Forms.Clear(); w.Close(); Assert.Equal(["還在等回答"], d.Forms); AgentAsk.Find = _ => null;
        bool free = false; for (int i = 0; i < 200 && !free; i++) try { Directory.Move(r.Dir, r.Dir + "-"); Directory.Move(r.Dir + "-", r.Dir); free = true; } catch (IOException) { await Task.Delay(50); } // 指令還在的話，它的資料夾動不了
        Assert.True(free, "關閉之後指令還在執行");
    });

    [Fact]
    public Task Sessions_view() => OnUi(async () =>
    {
        using var r = new TempRepo(true); using var f = new FakeAgents(); AgentScanner.Default = f.Scanner;
        r.Write("a", "1\n"); r.Commit("one"); string other = f.Folder("other"), old = DateTime.UtcNow.AddDays(-40).ToString("o"), now = DateTime.UtcNow.AddMinutes(-3).ToString("o");
        object Plan(object input) => FakeAgents.Tool("mcp__ccd_turn__update_plan", input);
        f.Talk(r.Dir, "work", FakeAgents.User(r.Dir, "幫我加上登入功能", at: now), new { type = "custom-title", customTitle = "登入功能" },
            FakeAgents.Claude_(r.Dir, FakeAgents.Text("我先看現有的登入流程，再加上測試。"), Plan(new { items = new[] { new { content = "看現有流程", status = "completed" }, new { content = "寫登入頁", status = "in_progress" }, new { content = "跑測試", status = "pending" } } }), FakeAgents.Tool("Edit", new { file_path = "src/Login.cs" })));
        f.Talk(r.Dir, "old", FakeAgents.User(r.Dir, "很久以前", at: old)); f.Talk(r.Dir, "done", FakeAgents.User(r.Dir, "修正字型", at: now), new { type = "last-prompt", lastPrompt = "修正字型" }); f.Talk(other, "else", FakeAgents.User(other, "別的資料夾", at: now));
        f.Live("work", r.Dir, "busy"); f.Live("else", other, "waiting");
        var d = new Driver(r); var w = d.W; var item = w.RepoList.Items.Cast<RepoItem>().Single();
        w.OpenRepo(item, true); await d.Settle(); await w.ScanSessionsAsync();
        string[] Ids() => w.SessionList.Items.Cast<SessionRow>().Select(x => x.S.Id).ToArray();
        string[] Steps() => w.SessionSteps.Items.Cast<StepRow>().Select(x => (x.Done ? "+" : x.Now ? ">" : "-") + x.Text).ToArray();

        // 專案清單的標記和頁籤的數量，不用打開 Session 頁就看得到
        Assert.Equal((1, AgentState.Working), (item.Agents, item.AgentState)); Assert.Equal("Claude 執行中：登入功能", item.AgentTip); Assert.Equal("Session (1)", w.SessionMode.Content);
        w.SessionMode.IsChecked = true; await d.Settle();
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed), (w.SessionView.Visibility, w.HistoryView.Visibility, w.WorkView.Visibility));
        Assert.Equal(["work", "done"], Ids()); Assert.Equal("登入功能", w.SessionTitle.Text); Assert.Contains("執行中，已經 3 分鐘", w.SessionState.Text);
        Assert.Equal(["+看現有流程", ">寫登入頁", "-跑測試"], Steps()); Assert.Equal("步驟 1 / 3", w.StepsHeader.Text); Assert.Equal("正在做：Edit：src/Login.cs", w.SessionDoing.Text);
        Assert.Equal(["你", "Claude"], w.SessionTalk.Items.Cast<TurnRow>().Select(t => t.Who)); Assert.Equal("其他資料夾有 1 個開著的 session", w.SessionHint.Text);
        Shot((FrameworkElement)w.Content, "sessions");

        // 有新進度時更新內容，不換掉選取的列
        var row = w.SessionList.SelectedItem; f.Talk(r.Dir, "work", FakeAgents.Claude_(r.Dir, Plan(new { advance = true }))); await w.ScanSessionsAsync();
        Assert.Same(row, w.SessionList.SelectedItem); Assert.Equal(["+看現有流程", "+寫登入頁", ">跑測試"], Steps());
        // 選別的 session：沒有步驟就不顯示那一塊
        w.SessionList.SelectedIndex = 1; await d.Settle(); Assert.Equal("修正字型", w.SessionTitle.Text); Assert.Equal((Visibility.Collapsed, Visibility.Collapsed), (w.StepsPanel.Visibility, w.SessionDoing.Visibility)); Assert.Contains("沒有開啟", w.SessionState.Text);
        MenuItem Resume(int i) => w.SessionItems(((SessionRow)w.SessionList.Items[i]).S).OfType<MenuItem>().First();
        Assert.False(Resume(0).IsEnabled); Assert.True(Resume(1).IsEnabled); // 開著的不能再開一份

        w.SessionOld.IsChecked = true; w.SessionOld.RaiseEvent(new(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); await d.Settle(); Assert.Equal(["work", "done", "old"], Ids()); Assert.Equal("修正字型", w.SessionTitle.Text);
        await d.Click(w.SessionAll); Assert.Equal(["work", "else", "done", "old"], Ids()); Assert.Equal(Visibility.Collapsed, w.SessionHintBar.Visibility); Shot((FrameworkElement)w.Content, "sessions-all");
        // 對話很長時停在最新一段；往上看舊的時候，更新不會把畫面拉走
        f.Talk(r.Dir, "work", Enumerable.Range(1, 30).SelectMany(i => new[] { FakeAgents.User(r.Dir, $"問題 {i}"), FakeAgents.Claude_(r.Dir, FakeAgents.Text(string.Concat(Enumerable.Repeat("這一段回覆比較長。", 1 + i * 7 % 40)))) }).ToArray());
        await w.ScanSessionsAsync(); w.SessionList.SelectedIndex = 0; await d.Settle(); await Task.Delay(200); await d.Settle();
        var scroll = w.TalkScroll!; Assert.Equal(20, w.SessionTalk.Items.Count); Assert.True(scroll.ScrollableHeight > 100); Assert.InRange(scroll.VerticalOffset, scroll.ScrollableHeight - 1, scroll.ScrollableHeight + 1); Shot((FrameworkElement)w.Content, "sessions-long");
        double tall = scroll.ViewportHeight; w.AskText.Text = "1\n2\n3\n4"; await d.Settle(); await Task.Delay(100); await d.Settle(); Assert.True(scroll.ViewportHeight < tall - 20); Assert.InRange(scroll.VerticalOffset, scroll.ScrollableHeight - 1, scroll.ScrollableHeight + 1); w.AskText.Text = ""; await d.Settle(); // 輸入框變高也還看得到最後一行
        scroll.ScrollToVerticalOffset(0); await d.Settle(); f.Talk(r.Dir, "work", FakeAgents.Claude_(r.Dir, FakeAgents.Text("最新一句"))); await w.ScanSessionsAsync(); await d.Settle();
        Assert.Contains("最新一句", w.SessionTalk.Items.Cast<TurnRow>().Last().Text); Assert.InRange(scroll.VerticalOffset, 0, 1);
        // 結束之後標記消失
        foreach (var x in Directory.GetFiles(Path.Combine(f.Claude, "sessions"))) File.Delete(x);
        await w.ScanSessionsAsync(); Assert.Equal((0, AgentState.Closed), (item.Agents, item.AgentState)); Assert.Equal("Session", w.SessionMode.Content);
        // 完全沒有紀錄
        AgentScanner.Default = new(f.Folder("none"), f.Folder("none")); await w.ScanSessionsAsync(); Assert.Empty(Ids()); Assert.Equal("沒有找到 Claude 或 Codex 的 session", w.SessionHint.Text); Assert.Equal(Visibility.Collapsed, w.SessionDetail.Visibility);
        w.HistoryMode.IsChecked = true; Assert.Equal((Visibility.Collapsed, Visibility.Visible), (w.SessionView.Visibility, w.HistoryView.Visibility)); w.Close();
    });
}
