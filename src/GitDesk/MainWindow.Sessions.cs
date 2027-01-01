using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace GitDesk;

/// <summary>清單上的一列；內容更新時沿用同一個物件，捲動位置和選取才不會跑掉。</summary>
public sealed class SessionRow(AgentSession s) : INotifyPropertyChanged
{
    public AgentSession S { get; private set; } = s;
    public string Title => S.Title;
    public AgentState State => S.State;
    public string StateText => S.State switch { AgentState.Working => "執行中", AgentState.Waiting => "等你回覆", AgentState.Idle => "已開啟", _ => "" };
    public string When => Ago(S.Updated);
    public string Sub => string.Join("  ·  ", new[] { S.Tool + (S.Archived ? "（已封存）" : ""), System.IO.Path.GetFileName(S.Cwd) is { Length: > 0 } n ? n : S.Cwd, S.Branch is "HEAD" ? "" : S.Branch }.Where(x => x != ""));
    public string Tip => $"{S.Title}\n{S.Cwd}\n最後活動 {S.Updated.ToLocalTime():yyyy-MM-dd HH:mm}";
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Set(AgentSession s) { S = s; PropertyChanged?.Invoke(this, new(null)); }
    public override string ToString() => $"{Title} {StateText} {Sub}";

    public static string Ago(DateTime utc) => (DateTime.UtcNow - utc) switch
    {
        { TotalMinutes: < 1 } => "剛剛",
        { TotalHours: < 1 } t => $"{t.TotalMinutes:0} 分鐘前",
        { TotalDays: < 1 } t => $"{(int)t.TotalHours} 小時前",
        { TotalDays: < 30 } t => $"{(int)t.TotalDays} 天前",
        _ => utc.ToLocalTime().ToString("yyyy-MM-dd"),
    };
}

public sealed record StepRow(string Mark, string Text, bool Now, bool Done);
public sealed record TurnRow(string Who, string When, string Text, bool Me);

public partial class MainWindow
{
    static readonly TimeSpan Recent = TimeSpan.FromDays(30);
    readonly DispatcherTimer _agentTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    List<AgentSession> _agents = [];
    bool _agentBusy;
    string _shownSession = "";
    readonly ObservableCollection<TurnRow> _talk = [];
    (string Key, AgentDetail Value) _detail = ("", new([], "", []));

    /// <summary>等第一個專案載入完、剛開啟的忙碌過去才開始，不拖慢啟動。</summary>
    void StartSessions()
    {
        SessionTalk.ItemsSource = _talk;
        _agentTimer.Tick += async (_, _) => { if (WindowState != WindowState.Minimized) await ScanSessionsAsync(); };
        Closed += (_, _) => _agentTimer.Stop();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () => { await Loading; await Task.Delay(2500); if (!IsLoaded) return; await ScanSessionsAsync(); _agentTimer.Start(); });
    }

    internal async Task ScanSessionsAsync()
    {
        if (_agentBusy) return;
        _agentBusy = true;
        try
        {
            var scanner = AgentScanner.Default;
            (_agents, _askTools, _codexRunning) = await Task.Run(() => (scanner.Scan(), new[] { "Claude", "Codex" }.Where(t => AgentAsk.Find(t) is not null).ToHashSet(), CodexRunning()));
            _agents = _agents.ConvertAll(s => s.State == AgentState.Closed && Answering(s.Id) ? s with { State = AgentState.Working } : s);
            var open = _agents.Where(s => s.State != AgentState.Closed).ToList();
            foreach (var r in _repos.Concat(_tabs).Distinct()) r.SetAgents([.. open.Where(s => Here(s, r))]);
            ShowSessions();
            await ShowSessionAsync();
        }
        finally { _agentBusy = false; }
    }

    static bool Here(AgentSession s, RepoItem r) => s.Repos.Contains(AgentScanner.Root(r.Path), StringComparer.OrdinalIgnoreCase);

    void ShowSessions()
    {
        int open = _repo is { } repo ? _agents.Count(s => s.State != AgentState.Closed && Here(s, repo)) : 0;
        SessionMode.Content = open > 0 ? $"Session ({open})" : "Session";
        if (SessionMode.IsChecked != true || _repo is not { } here) return;
        bool all = SessionScope.SelectedIndex == 1, old = SessionOld.IsChecked == true;
        var show = _agents.Where(s => (all || Here(s, here)) && (old || s.State != AgentState.Closed || !s.Archived && DateTime.UtcNow - s.Updated < Recent)).ToList();
        var rows = SessionList.ItemsSource as List<SessionRow> ?? [];
        if (rows.Select(r => r.S.Id).SequenceEqual(show.Select(s => s.Id))) for (int i = 0; i < rows.Count; i++) rows[i].Set(show[i]);
        else
        {
            var id = (SessionList.SelectedItem as SessionRow)?.S.Id;
            rows = show.Select(s => new SessionRow(s)).ToList();
            Sync(() => { SessionList.ItemsSource = rows; SessionList.SelectedItem = rows.FirstOrDefault(r => r.S.Id == id); });
        }
        if (_goTo != "" && rows.FirstOrDefault(r => r.S.Id == _goTo) is { } target) { _goTo = ""; Sync(() => SessionList.SelectedItem = target); SessionList.ScrollIntoView(target); }
        if (SessionList.SelectedItem is null && rows.Count > 0) Sync(() => SessionList.SelectedIndex = 0);
        int others = all ? 0 : _agents.Count(s => s.State != AgentState.Closed && !Here(s, here));
        SessionHint.Text = string.Join("\n", new[]
        {
            rows.Count > 0 ? "" : all ? "沒有找到 Claude 或 Codex 的 session" : "這個專案最近 30 天沒有 session",
            others > 0 ? $"其他資料夾有 {others} 個開著的 session" : "", AgentScanner.Default.Problem,
        }.Where(x => x != ""));
        SessionHintBar.Visibility = SessionHint.Text != "" ? Visibility.Visible : Visibility.Collapsed;
        SessionAll.Visibility = others > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task ShowSessionAsync()
    {
        if (SessionMode.IsChecked != true) return;
        if (SessionList.SelectedItem is not SessionRow { S: var s }) { SessionDetail.Visibility = Visibility.Collapsed; _shownSession = ""; return; }
        bool same = _shownSession.StartsWith(s.Id, StringComparison.Ordinal);
        SessionTitle.Text = s.Title;
        ShowAsk(s);
        if (_detail.Key != s.Id + s.Stamp)
        {
            var read = await Task.Run(() => AgentScanner.Default.Read(s));
            if ((SessionList.SelectedItem as SessionRow)?.S.Id != s.Id) return; // 等的時候已經點了別的
            _detail = (s.Id + s.Stamp, read);
        }
        var ask = AskOn(s.Id);
        var key = _detail.Key + (ask is null ? "" : $"/{ask.Started.Ticks}/{ask.Reply.Length}/{ask.Note}/{ask.Error}/{ask.Running}");
        if (_shownSession != key)
        {
            var d = _detail.Value;
            bool asked = ask is not null && !_shownSession.Contains($"/{ask.Started.Ticks}/"); // 剛問的要看得到
            bool atEnd = !same || asked || TalkScroll is not { } now || now.VerticalOffset >= now.ScrollableHeight - 4;
            _shownSession = key;
            SessionSteps.ItemsSource = d.Steps.Select(x => new StepRow(x.State switch { AgentState.Closed => "\uE73E", AgentState.Working => "\uE768", _ => "\uEA3A" }, x.Text, x.State == AgentState.Working, x.State == AgentState.Closed)).ToList();
            StepsHeader.Text = $"步驟 {d.Steps.Count(x => x.State == AgentState.Closed)} / {d.Steps.Count}";
            StepsPanel.Visibility = d.Steps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SessionDoing.Text = s.State == AgentState.Working && d.Doing != "" ? "正在做：" + d.Doing : "";
            SessionDoing.Visibility = SessionDoing.Text != "" ? Visibility.Visible : Visibility.Collapsed;
            Merge(_talk, WithAsk(d.Talk, ask).Select(t => new TurnRow(t.Who, t.At is { } at ? at.ToLocalTime().ToString(at.ToLocalTime().Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm") : "", t.Text, t.Who == "你")).ToList());
            _asked = ask is { Running: true } ? ask.Started : d.Talk.LastOrDefault(t => t.Who == "你")?.At;
            SessionDetail.Visibility = Visibility.Visible;
            if (atEnd) { SessionTalk.ApplyTemplate(); TalkToEnd(5); }
        }
        // 時間一直在走，內容沒變也要更新
        SessionState.Text = string.Join("  ·  ", new[]
        {
            s.State switch { AgentState.Working => "執行中" + (_asked is { } at ? $"，已經 {Took(DateTime.UtcNow - at)}" : ""), AgentState.Waiting => "等你回覆", AgentState.Idle => "已開啟，等你的下一句", _ => s.Tool == "Codex" ? "沒有在執行" : "沒有開啟" },
            "最後活動 " + SessionRow.Ago(s.Updated), s.Tool, s.Model, s.Cwd,
        }.Where(x => x != ""));
    }
    DateTime? _asked;
    /// <summary>沒畫過的段落高度是估的，捲過去才知道真正的底在哪，所以要確認到底了。</summary>
    void TalkToEnd(int tries)
    {
        if (TalkScroll is not { } v) return;
        v.ScrollToEnd();
        if (tries > 0) Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { if (v.VerticalOffset < v.ScrollableHeight - 1) TalkToEnd(tries - 1); });
    }
    /// <summary>下方的輸入框或說明變高時，對話區會變矮；原本在底的話要跟著，不然最後幾行會被切掉。</summary>
    void Talk_Scrolled(object s, ScrollChangedEventArgs e)
    {
        bool wasAtEnd = e.VerticalOffset - e.VerticalChange >= e.ExtentHeight - e.ExtentHeightChange - (e.ViewportHeight - e.ViewportHeightChange) - 4;
        if (e.ViewportHeightChange < 0 && wasAtEnd) TalkToEnd(3);
    }
    internal ScrollViewer? TalkScroll => SessionTalk.Template.FindName("Scroll", SessionTalk) as ScrollViewer;
    /// <summary>右邊目前顯示的是哪個 session 的哪個版本。</summary>
    internal string ShownSession => _shownSession;

    /// <summary>只換掉有變的幾段。整個重畫的話，執行中的 session 每次更新都會頓一下。</summary>
    internal static void Merge<T>(ObservableCollection<T> shown, List<T> now)
    {
        while (shown.Count > 0 && !now.Contains(shown[0])) shown.RemoveAt(0);
        for (int i = 0; i < now.Count; i++)
            if (i >= shown.Count) shown.Add(now[i]);
            else if (!Equals(shown[i], now[i])) shown[i] = now[i];
        while (shown.Count > now.Count) shown.RemoveAt(shown.Count - 1);
    }

    static string Took(TimeSpan t) => t.TotalMinutes < 1 ? "不到 1 分鐘" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} 分鐘" : $"{(int)t.TotalHours} 小時 {t.Minutes} 分鐘";

    void SessionQuery_Changed(object s, RoutedEventArgs e) { if (SessionHint is not null) Fire(async () => { ShowSessions(); await ShowSessionAsync(); }); }
    void Session_Selected(object s, SelectionChangedEventArgs e) { if (_syncing) return; _goTo = ""; Fire(ShowSessionAsync); }
    void SessionAll_Click(object s, RoutedEventArgs e) => SessionScope.SelectedIndex = 1;
    void SessionMenu_Opened(object s, RoutedEventArgs e) => Fill((ContextMenu)s, SessionList.SelectedItem is SessionRow r ? SessionItems(r.S) : []);

    internal IEnumerable<object> SessionItems(AgentSession s)
    {
        // 同一個 session 開兩份會互相蓋掉，所以開著的不給
        var copy = Item("複製接續指令", () => { Clipboard.SetText(ResumeCommand(s)); StatusText.Text = "已複製，貼到 PowerShell 就能接著做"; });
        copy.IsEnabled = s.State == AgentState.Closed;
        copy.ToolTip = copy.IsEnabled ? ResumeCommand(s) : "這個 session 還開著，請到原本的視窗繼續";
        ToolTipService.SetShowOnDisabled(copy, true);
        var open = Item("開啟資料夾", () => Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { s.Cwd } })?.Dispose());
        open.IsEnabled = Directory.Exists(s.Cwd);
        return [copy, open];
    }

    internal static string ResumeCommand(AgentSession s) => $"cd -LiteralPath '{s.Cwd.Replace("'", "''")}'; {(Archived(s) ? $"codex unarchive '{s.Id.Replace("'", "''")}'; " : "")}{(s.Tool == "Codex" ? "codex resume" : "claude --resume")} '{s.Id.Replace("'", "''")}'";
}
