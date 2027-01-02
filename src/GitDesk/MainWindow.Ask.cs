using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace GitDesk;

/// <summary>對 session 發問，或在專案裡新開一個來問。</summary>
public partial class MainWindow
{
    readonly Dictionary<AgentAsk, CancellationTokenSource> _asks = [];
    readonly Dictionary<string, string> _askDrafts = [];
    string _askFor = "", _goTo = "";
    bool _askDirty, _asking;
    /// <summary>電腦上找得到的工具。</summary>
    HashSet<string> _askTools = [];
    AgentAsk? _newAsk;

    /// <summary>問題要顯示在哪個 session：副本還沒出現在清單之前，先留在原本的那個。</summary>
    AgentAsk? AskOn(string session) => _asks.Keys.Where(a => ShownAt(a) == session).MaxBy(a => a.Started);
    string ShownAt(AgentAsk a) => Listed(a.Id) ? a.Id : a.Request.Session;
    bool Listed(string id) => id != "" && _agents.Any(s => s.Id == id);
    bool Answering(string id) => _asks.Keys.Any(a => a.Running && a.Id == id);

    /// <summary>Codex 看不出 session 有沒有開著，只要它在執行就當作有；用指令問出來的不會有視窗開著。</summary>
    internal static bool NeedsCopy(AgentSession s, bool codexRunning) => s.State != AgentState.Closed || s.Tool == "Codex" && codexRunning && !s.Headless;
    static bool CodexRunning() { var all = Process.GetProcessesByName("codex"); foreach (var p in all) p.Dispose(); return all.Length > 0; }

    /// <summary>每個 session 各自留著打到一半的問題，換看別的 session 時不會問錯地方。</summary>
    void ShowAsk(AgentSession s)
    {
        if (_askFor != s.Id)
        {
            _askDrafts[_askFor] = AskText.Text;
            _askFor = s.Id;
            AskText.Text = _askDrafts.GetValueOrDefault(s.Id, "");
        }
        var ask = AskOn(s.Id);
        bool running = ask is { Running: true };
        if (_askCwd.Path != s.Cwd) _askCwd = (s.Cwd, Directory.Exists(s.Cwd));
        string why = !_askTools.Contains(s.Tool) ? $"找不到 {s.Tool.ToLowerInvariant()} 指令，安裝並登入後就能在這裡發問" : !_askCwd.Exists ? "當初的資料夾已經不在，沒辦法接著問" : "";
        bool archived = why == "" && Archived(s);
        if (archived) why = "這段對話在 Codex 已經封存，取消封存後才能接著問。";
        AskButton.Content = running ? "停止" : archived ? "取消封存" : "發問";
        AskButton.IsEnabled = running || (why == "" || archived) && !_asking;
        Busy.SetFlag(AskButton, running || _asking);
        AskText.IsEnabled = why == ""; // 等回答時可以先打下一個問題
        AskHint.Text = why != "" ? why : running ? (ask!.Doing != "" ? "正在做：" + ask.Doing : "等待回答…")
            : (NeedsCopy(s, _codexRunning) ? (s.Tool == "Codex" ? "Codex 正在執行，會另開一份副本來問，原本的不受影響。" : "這個 session 正開著，會另開一份副本來問，原本的不受影響。") : "")
              + $"只會讀檔案來回答，不會修改。會用到你的 {s.Tool} 額度，對話越長用得越多。";
    }
    /// <summary>Claude 的封存只是桌面版的標記，不影響接續。</summary>
    static bool Archived(AgentSession s) => s is { Tool: "Codex", Archived: true };
    bool _codexRunning;
    (string Path, bool Exists) _askCwd = ("", false);

    /// <summary>還沒寫進紀錄的問題和回答，接在對話後面。紀錄裡如果已經有了，以這裡的為準，才不會重複。</summary>
    internal static IEnumerable<AgentTurn> WithAsk(List<AgentTurn> talk, AgentAsk? ask)
    {
        if (ask is null) return talk;
        var text = AgentScanner.Cut(ask.Request.Text);
        int at = talk.FindLastIndex(t => t.Who == "你" && t.Text == text && t.At >= ask.Started.AddSeconds(-2));
        var later = ask.Running ? [] : talk.SkipWhile(t => !(t.At > ask.Ended)).ToList(); // 沒問完之後，又在別的地方接著聊
        List<AgentTurn> all = [.. talk.Take(at >= 0 ? at : talk.Count - later.Count), new("你", text, ask.Started)];
        var reply = string.Join("\n\n", new[] { ask.Note != "" ? $"（{ask.Note}）" : "", ask.Reply, ask.Running && ask.Reply == "" ? "…" : "" }.Where(x => x != ""));
        if (reply != "") all.Add(new(ask.Request.Tool, AgentScanner.CutLast(reply), null));
        if (ask.Error != "") all.Add(new("沒有完成", ask.Error, null));
        return [.. all, .. later];
    }

    void AskText_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        if (AskOn(_askFor) is not { Running: true }) Ask_Click(s, e);
    }

    void Ask_Click(object s, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is not SessionRow { S: var shown } || shown.Id != _askFor) return;
        if (AskOn(shown.Id) is { Running: true } now) { _asks[now].Cancel(); return; }
        var text = AskText.Text.ReplaceLineEndings("\n").Trim();
        bool archived = Archived(shown);
        if (text == "" && !archived) { AskText.Focus(); return; }
        if (_asking) return;
        _asking = true;
        Fire(s, async () => { try { await (archived ? UnarchiveAsync(shown) : AskSessionAsync(shown, text)); } finally { _asking = false; ShowAskAgain(); } });
    }

    async Task UnarchiveAsync(AgentSession s)
    {
        ShowAskAgain();
        if (AgentAsk.Find(s.Tool) is not { } exe) throw new IOException($"找不到 {s.Tool.ToLowerInvariant()} 指令");
        await Task.Run(() => new AgentAsk(new(s.Tool, s.Cwd, s.Id, false, ""), exe).UnarchiveAsync(default));
        StatusText.Text = "已取消封存，可以接著問了";
        _goTo = s.Id;
        await RescanAsync();
    }

    async Task AskSessionAsync(AgentSession shown, string text)
    {
        ShowAskAgain();
        // 畫面上的狀態可能是幾秒前的，送出前再確認一次有沒有在別的地方開著
        var (s, codex) = await Task.Run(() => (AgentScanner.Default.Scan().FirstOrDefault(x => x.Id == shown.Id) ?? shown, CodexRunning()));
        if (AgentAsk.Find(s.Tool) is not { } exe) throw new IOException($"找不到 {s.Tool.ToLowerInvariant()} 指令");
        foreach (var old in _asks.Keys.Where(a => !a.Running && (a.Id == s.Id || a.Request.Session == s.Id)).ToList()) _asks.Remove(old);
        _askDrafts.Remove(s.Id);
        if (_askFor == s.Id) AskText.Text = "";
        _ = RunAskAsync(new(new(s.Tool, s.Cwd, s.Id, NeedsCopy(s, codex), text, s.Model), exe));
    }

    void NewAsk_Click(object s, RoutedEventArgs e)
    {
        if (_newAsk is { } starting) { _asks[starting].Cancel(); return; }
        if (_repo is not { } repo) return;
        var tools = new[] { "Claude", "Codex" }.Where(t => AgentAsk.Find(t) is not null).ToList();
        if (tools.Count == 0) { ShowError("還不能提問", "電腦上找不到 claude 或 codex 指令，安裝並登入後再試。"); return; }
        var f = new Form("新提問", "發問", $"在 {repo.Name} 開一個新的 session 來問。只會讀檔案來回答，不會修改；會用到你自己的額度。")
            .Choice("tool", "問誰", tools).Text("text", "問題", multiline: true).Validate(x => x["text"].Trim() == "" ? "請輸入問題" : null);
        if (!f.Show(this)) return;
        _newAsk = new(new(f["tool"], repo.Path, "", false, f["text"].ReplaceLineEndings("\n").Trim()), AgentAsk.Find(f["tool"])!);
        _ = RunAskAsync(_newAsk);
    }

    /// <summary>回答可能要好幾分鐘，所以不算在「載入中」裡，期間可以照常使用。</summary>
    async Task RunAskAsync(AgentAsk ask)
    {
        using var cts = new CancellationTokenSource();
        _asks[ask] = cts;
        bool found = ask.Id != "";
        ask.Changed += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
        {
            if (_askDirty) return;
            _askDirty = true;
            await Task.Delay(120); // 一個字一個字來，合在一起更新
            _askDirty = false;
            if (!found && ask.Id != "") { found = true; GoTo(ask); if (_newAsk == ask) _newAsk = null; await RescanAsync(); }
            else await ShowSessionAsync();
            NewAsk.Content = _newAsk is null ? "新提問" : "取消提問";
            Busy.SetFlag(NewAsk, _newAsk is not null);
        });
        NewAsk.Content = _newAsk is null ? "新提問" : "取消提問";
        Busy.SetFlag(NewAsk, _newAsk is not null);
        if (!found) StatusText.Text = $"正在請 {ask.Request.Tool} 開始…";
        await ShowSessionAsync();
        await Task.Run(() => ask.RunAsync(cts.Token)); // 啟動指令可能被防毒拖慢，不要卡住畫面
        if (_newAsk == ask) _newAsk = null;
        NewAsk.Content = "新提問";
        Busy.SetFlag(NewAsk, false);
        if (!IsLoaded) return;
        StatusText.Text = ask.Error == "" ? $"{ask.Request.Tool} 回答完了" + (ask.Note != "" ? $"（{ask.Note}）" : "") : $"{ask.Request.Tool} 沒有完成回答";
        if (!found) GoTo(ask);
        await RescanAsync();
        var at = ShownAt(ask);
        if (ask.Error == "") _asks.Remove(ask); // 完整的內容已經在紀錄裡
        else if (at == "") { _asks.Remove(ask); if (ask.Error != "已停止") ShowError("提問沒有完成", ask.Error); }
        // 問題還給使用者，改一下就能再問
        else if (_askFor == at) { if (AskText.Text == "") AskText.Text = ask.Request.Text; }
        else if (_askDrafts.GetValueOrDefault(at, "") == "") _askDrafts[at] = ask.Request.Text;
        await ShowSessionAsync();
    }

    /// <summary>副本或新的提問出現在清單後跳過去；等的時候已經在看別的就不打擾。</summary>
    void GoTo(AgentAsk ask) { if (ask.Id != "" && (ask.Request.Session == "" || _askFor == ask.Request.Session)) _goTo = ask.Id; }
    async Task RescanAsync() { while (_agentBusy) await Task.Delay(30); await ScanSessionsAsync(); }

    void TurnMenu_Opened(object s, RoutedEventArgs e)
    {
        var m = (ContextMenu)s;
        Fill(m, (m.PlacementTarget as FrameworkElement)?.DataContext is TurnRow t ? [Item("複製這段", () => { Clipboard.SetText(t.Text); StatusText.Text = "已複製"; })] : []);
    }

    void ShowAskAgain() { if (SessionList.SelectedItem is SessionRow r) ShowAsk(r.S); }
    void StopAsks() { foreach (var c in _asks.Where(a => a.Key.Running).Select(a => a.Value).ToList()) c.Cancel(); }
}
