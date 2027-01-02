using System.IO;
using System.Net.Http;
using System.Windows;

namespace GitDesk;

public partial class MainWindow
{
    /// <summary>啟動時在背景檢查；查不到就算了，不打擾使用者。</summary>
    internal void StartUpdateCheck()
    {
        if (Updater.InstallDir is not { } dir) return;
        Fire(null, () => Task.Run(Updater.CleanUp), quiet: true);
        _ = CheckUpdateAsync(false, dir);
    }

    /// <param name="manual">使用者自己按的：沒有新版或查詢失敗也要回報。</param>
    /// <param name="dir">安裝位置；null 代表不是安裝版，只能開下載頁。</param>
    internal async Task CheckUpdateAsync(bool manual, string? dir)
    {
        Updater.Release? r;
        try { r = await Updater.Latest(default); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log("檢查更新失敗：" + e.Message);
            if (manual) ShowError("無法檢查更新", e is TaskCanceledException ? "GitHub 沒有回應，請稍後再試。" : e.Message);
            return;
        }
        if (r is null || r.Version <= Updater.Current)
        {
            if (manual) Form.Confirm(this, "檢查更新", $"目前的 {Updater.Current} 已經是最新版。", "關閉");
            return;
        }
        if (!manual)
        {
            if (_settings.SkipVersion == r.Version.ToString()) return;
            while (_op is not null || OwnedWindows.Count > 0) await Task.Delay(1000); // 不打斷正在做的事
            if (!IsVisible) return;
        }
        if (dir is null)
        {
            if (Form.Confirm(this, "有新版 Git Desk", $"目前 {Updater.Current}，最新 {r.Version}。這份不是用安裝檔裝的，要到網頁下載。", "開啟下載頁")) await OpenWeb(Updater.Page);
            return;
        }
        var drafts = Drafts();
        var f = new Form("有新版 Git Desk", "下載並安裝",
            $"目前 {Updater.Current}，新版 {r.Version}（{r.Size / 1048576.0:0} MB）。下載完會關閉程式、安裝，再自動開啟。"
            + (drafts != "" ? "\n你有還沒提交的 commit 訊息，更新後不會保留。" : ""));
        if (r.Notes.Trim() != "") f.Output(r.Notes.Trim());
        f.Option("skip", "先不更新的話，這一版不要再提醒");
        if (f.Show(this)) await InstallUpdateAsync(r, dir, drafts);
        else if (f.On("skip")) { _settings.SkipVersion = r.Version.ToString(); _settings.Save(); }
    }

    /// <summary>所有分頁還沒提交的 commit 訊息，關閉程式就會不見。</summary>
    string Drafts() => string.Join("\n", _tabs.Select(t => (t == _repo ? CommitMessage.Text : t.Draft)?.Trim()).Where(t => !string.IsNullOrEmpty(t)));

    /// <param name="drafts">詢問時已經提醒過會不見的 commit 訊息。</param>
    async Task InstallUpdateAsync(Updater.Release r, string dir, string drafts)
    {
        if (_op is not null) { StatusText.Text = "請等目前的操作完成"; return; }
        using var cts = new CancellationTokenSource();
        _op = cts;
        OpProgress.Visibility = CancelOp.Visibility = Visibility.Visible;
        Toolbar.IsEnabled = CommitButton.IsEnabled = false; // 下載完就會關閉，期間不要開始別的操作
        try
        {
            var setup = await Updater.DownloadAsync(r, new Progress<int>(p => { if (_op == cts) { OpProgress.Value = p; StatusText.Text = $"下載新版 {r.Version}：{p}%"; } }), cts.Token);
            StatusText.Text = $"新版 {r.Version} 已下載" + (_asks.Keys.Any(a => a.Running) ? "，等回答完再安裝" : "");
            while (OwnedWindows.Count > 0 || _asks.Keys.Any(a => a.Running)) await Task.Delay(500, cts.Token); // 對話框還開著，或還在等回答，就等它完成
            if (Drafts() is var now && now != "" && now != drafts
                && !Form.Confirm(this, "新版已經下載好", "下載期間你又寫了 commit 訊息，現在安裝會關閉程式，訊息不會保留。", "仍要安裝", true)) { StatusText.Text = "已取消安裝，下次開啟會再提醒"; return; }
            Updater.Install(setup, dir);
            _op = null;
            Close();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { StatusText.Text = "下載新版：已取消"; }
        catch (Exception e) when (e is HttpRequestException or InvalidDataException or TaskCanceledException || Expected(e))
        {
            StatusText.Text = "更新失敗";
            ShowError("更新失敗", (e is TaskCanceledException ? "GitHub 沒有回應，請稍後再試。" : e.Message) + "\n目前的版本沒有改變。");
        }
        finally
        {
            _op = null;
            OpProgress.Value = 0; OpProgress.Visibility = CancelOp.Visibility = Visibility.Collapsed;
            Toolbar.IsEnabled = CommitButton.IsEnabled = true;
        }
    }
}
