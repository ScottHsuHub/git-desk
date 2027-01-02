using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualBasic.FileIO;

namespace GitDesk;

public partial class MainWindow
{
    string? _mergeMessage;

    void ShowWork()
    {
        if (_snap is not { } s) return;
        var keep = WorkDiff.File;
        int staged = StagedList.SelectedIndex, unstaged = UnstagedList.SelectedIndex;
        var a = s.Status.Files.Where(f => f.Area == Area.Staged).ToList();
        var b = s.Status.Files.Where(f => f.Area != Area.Staged).OrderByDescending(f => f.Area == Area.Conflict).ToList();
        Sync(() => { StagedList.ItemsSource = a; UnstagedList.ItemsSource = b; });
        StagedHeader.Text = $"已暫存 {a.Count:N0}"; UnstagedHeader.Text = $"未暫存 {b.Count:N0}";
        UnstageAll.IsEnabled = UnstageSelected.IsEnabled = a.Count > 0;
        StageAll.IsEnabled = StageSelected.IsEnabled = b.Count > 0;
        CommitAs.Text = s.Status.Detached ? "目前不在任何分支上，commit 後請建立分支保留它" : $"提交到 {s.Status.Branch}";

        // 合併、還原時 git 已經準備好訊息；使用者改過的內容不覆蓋
        var file = Path.Combine(s.GitDir, "MERGE_MSG");
        var msg = s.State is RepoState.Merge or RepoState.CherryPick or RepoState.Revert && File.Exists(file)
            ? string.Join("\n", File.ReadAllLines(file).Where(l => l != "#" && !l.StartsWith("# ") && !l.StartsWith("#\t")) /* git 的註解；#123 開頭的要留著 */).Trim() : null;
        if (msg != _mergeMessage && (CommitMessage.Text.Trim() == "" || CommitMessage.Text == _mergeMessage)) CommitMessage.Text = msg ?? "";
        _mergeMessage = msg;

        // 保留選取；原本那個檔案已經移到另一邊時，選同位置的下一個，方便連續處理
        var (list, items, index) = keep?.Area == Area.Staged ? (StagedList, a, staged) : (UnstagedList, b, unstaged);
        var next = items.Find(f => f.SameFile(keep)) ?? (keep is not null && index >= 0 && items.Count > 0 ? items[Math.Min(index, items.Count - 1)] : null);
        if (next is null && b.Count > 0 && b[0].Area == Area.Conflict) (list, next) = (UnstagedList, b[0]); // 有衝突就直接打開第一個
        Sync(() => list.SelectedItem = next);
        if (next is not null) WorkDiff.Show(_repo!.Path, next); else WorkDiff.Clear(a.Count + b.Count == 0 ? "沒有未提交的變更" : "點選檔案，預覽變更內容");
    }

    void Work_Selected(object s, SelectionChangedEventArgs e)
    {
        if (_syncing || _repo is null) return;
        var list = (ListBox)s;
        if (list.SelectedItem is not FileChange f) return;
        Sync(() => (list == StagedList ? UnstagedList : StagedList).SelectedItem = null);
        WorkDiff.Show(_repo.Path, f);
    }
    void Work_DoubleClick(object s, MouseButtonEventArgs e)
    {
        if (ItemUnder(e) is not ListBoxItem { DataContext: FileChange f }) return;
        Fire(() => f.Area == Area.Staged ? UnstageAsync([f]) : StageAsync([f]));
    }

    static List<FileChange> Picked(ListBox l) => l.SelectedItems.Cast<FileChange>().ToList();
    void StageAll_Click(object s, RoutedEventArgs e) => Fire(s, () => StageAsync(UnstagedList.Items.Cast<FileChange>().ToList()));
    void StageSelected_Click(object s, RoutedEventArgs e) => Fire(s, () => StageAsync(Picked(UnstagedList)));
    void UnstageAll_Click(object s, RoutedEventArgs e) => Fire(s, () => UnstageAsync(StagedList.Items.Cast<FileChange>().ToList()));
    void UnstageSelected_Click(object s, RoutedEventArgs e) => Fire(s, () => UnstageAsync(Picked(StagedList)));

    async Task StageAsync(List<FileChange> files)
    {
        if (files.Count == 0) { StatusText.Text = "請先選取檔案"; return; }
        var marked = files.Where(f => f.Area == Area.Conflict && Ops.HasConflictMarkers(Path.Combine(_repo!.Path, f.Path))).Select(f => f.Path).ToList();
        if (marked.Count > 0 && !Form.Confirm(this, "檔案裡還有衝突標記", "這些檔案還有 <<<<<<< 之類的標記，暫存會當成已經解決：\n\n" + Names(marked), "仍要暫存", true)) return;
        var (args, stdin) = Ops.Stage(files);
        await Do("暫存", [args], stdin);
    }
    async Task UnstageAsync(List<FileChange> files)
    {
        if (files.Count == 0) { StatusText.Text = "請先選取檔案"; return; }
        var (args, stdin) = Ops.Unstage(files);
        await Do("取消暫存", [args], stdin);
    }

    static string Names(IReadOnlyCollection<string> p) => string.Join("\n", p.Take(10)) + (p.Count > 10 ? $"\n…共 {p.Count:N0} 個" : "");

    async Task DiscardAsync(List<FileChange> files)
    {
        files = files.Where(f => f.Area is Area.Unstaged or Area.Untracked).ToList();
        var fresh = files.Where(f => f.Area == Area.Untracked && !f.Path.EndsWith('/')).ToList(); // 結尾是 / 的是巢狀 repo，不動
        var tracked = files.Where(f => f.Area == Area.Unstaged).ToList();
        if (fresh.Count + tracked.Count == 0) return;
        var text = (tracked.Count > 0 ? $"還原 {tracked.Count:N0} 個檔案，未暫存的修改會消失，無法復原：\n{Names(tracked.Select(f => f.Path).ToList())}\n\n" : "")
            + (fresh.Count > 0 ? $"把 {fresh.Count:N0} 個未追蹤的檔案移到資源回收筒：\n{Names(fresh.Select(f => f.Path).ToList())}" : "");
        if (!Form.Confirm(this, "捨棄變更", text.Trim(), "捨棄", true)) return;
        if (!Recycle(fresh)) return;
        if (tracked.Count == 0) { await ReloadAsync(); return; }
        var (args, stdin) = Ops.Restore(tracked);
        await Do("捨棄變更", [args], stdin);
    }

    bool Recycle(IEnumerable<FileChange> files)
    {
        try
        {
            foreach (var f in files)
            {
                var full = Path.Combine(_repo!.Path, f.Path);
                if (File.Exists(full)) FileSystem.DeleteFile(full.Replace('/', '\\'), UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            return true;
        }
        catch (Exception e) when (Expected(e)) { ShowError("無法移到資源回收筒", e.Message); return false; }
    }

    void DiscardAll_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        var files = _snap!.Status.Files;
        if (files.Count == 0) { StatusText.Text = "沒有未提交的變更"; return; }
        if (_snap.State != RepoState.None) { StatusText.Text = "請先完成或中止進行中的操作"; return; }
        if (_snap.Status.Unborn) { StatusText.Text = "還沒有任何 commit，沒有版本可以還原"; return; }
        var fresh = files.Where(f => f.Area == Area.Untracked && !f.Path.EndsWith('/')).ToList();
        int tracked = files.Where(f => f.Area != Area.Untracked).Select(f => f.Path).Distinct().Count();
        var form = new Form("捨棄所有變更", "全部捨棄", $"把 {tracked:N0} 個已追蹤的檔案還原成上一筆 commit，包含已暫存的內容。這無法復原；如果之後可能還要用，請改用 Stash。", true);
        if (fresh.Count > 0) form.Option("new", $"也把 {fresh.Count:N0} 個未追蹤的檔案移到資源回收筒");
        if (!form.Show(this)) return;
        if (fresh.Count > 0 && form.On("new") && !Recycle(fresh)) return;
        await Do("捨棄所有變更", [["reset", "--hard", "-q", "HEAD"]]);
    });

    // ---- commit ----
    void GoCommit_Click(object s, RoutedEventArgs e) { WorkMode.IsChecked = true; CommitMessage.Focus(); }
    void Commit_Click(object s, RoutedEventArgs e) => Fire(s, CommitAsync);

    void Amend_Click(object s, RoutedEventArgs e) => Fire(async () =>
    {
        if (Amend.IsChecked != true || CommitMessage.Text.Trim() != "") return;
        CommitMessage.Text = (await Git.TryAsync(_repo!.Path, default, "log", "-1", "--encoding=UTF-8", "--format=%B") ?? "").Trim();
    });

    internal async Task CommitAsync()
    {
        if (_repo is null || _snap is not { } s || _op is not null) return;
        bool amend = Amend.IsChecked == true;
        var msg = CommitMessage.Text.Trim();
        if (msg == "") { StatusText.Text = "請輸入 commit 訊息"; CommitMessage.Focus(); return; }
        if (s.Status.Files.Any(f => f.Area == Area.Conflict)) { StatusText.Text = "還有衝突沒處理"; return; }
        var staged = s.Status.Files.Any(f => f.Area == Area.Staged);
        if (!staged && !amend && s.State == RepoState.None)
        {
            if (s.Status.Files.Count == 0) { StatusText.Text = "沒有變更可以 commit"; return; }
            if (!Form.Confirm(this, "還沒有暫存任何檔案", $"要把全部 {s.Status.Files.Count:N0} 個變更都放進這次 commit 嗎？\n\n{Names(s.Status.Files.Select(f => f.Path).ToList())}", "全部暫存並 Commit")) return;
            var (add, paths) = Ops.Stage(s.Status.Files);
            if (!await Do("暫存", [add], paths)) return;
        }
        if (amend && s.Status is { Upstream: not null, Ahead: 0 } &&
            !Form.Confirm(this, "上一筆 commit 已經推送", "修改後會和遠端的版本分岔，要強制推送才能更新；其他人如果已經拿到舊的 commit 會受影響。", "仍要修改", true)) return;
        string[] args = ["commit", "-F", "-", .. amend ? ["--amend"] : Array.Empty<string>(), .. NoVerify.IsChecked == true ? ["--no-verify"] : Array.Empty<string>()];
        if (!await Do("Commit", [args], Encoding.UTF8.GetBytes(msg))) return;
        CommitMessage.Text = ""; Amend.IsChecked = false; NoVerify.IsChecked = false;
        if (PushAfter.IsChecked == true && _snap is { } now)
        {
            if (now.Status.Upstream is not null && !amend && now.Refs.Find(r => r.Current) is { Upstream: not "" } b && RemoteOf(b.Upstream) is { } t)
                await Do("Push", [["push", "--progress", t.Remote, $"{b.Full}:refs/heads/{t.Branch}"]], net: true);
            else await PushAsync(now.Refs.Find(r => r.Current));
        }
    }

    // ---- 進行中的操作 ----
    string StateCommand => _snap!.State switch { RepoState.Rebase => "rebase", RepoState.CherryPick => "cherry-pick", RepoState.Revert => "revert", RepoState.ApplyPatch => "am", _ => "merge" };
    void Continue_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (_snap!.State == RepoState.Merge) { if (CommitMessage.Text.Trim() == "") CommitMessage.Text = _mergeMessage ?? "合併"; await CommitAsync(); return; }
        if (await Do("繼續", [[StateCommand, "--continue"]]) && CommitMessage.Text == _mergeMessage) CommitMessage.Text = "";
    });
    void Skip_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (Form.Confirm(this, "略過這一筆", "這一筆 commit 的變更不會套用，你在這一步解到一半的內容也會消失。", "略過", true)) await Do("略過", [[StateCommand, "--skip"]]);
    });
    void Abort_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (Form.Confirm(this, "中止", "會回到操作開始前的狀態，這次解過的衝突也會消失。", "中止", true)) await Do("中止", [[StateCommand, "--abort"]]);
    });
}
