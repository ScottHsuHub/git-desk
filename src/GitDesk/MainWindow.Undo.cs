using System.Windows;

namespace GitDesk;

public partial class MainWindow
{
    /// <summary>最近一步可以復原的操作；之後又有別的變動就是 null。</summary>
    UndoStep? NextUndo => _repo is { } r && _snap is { State: RepoState.None } s && r.Undo.TryPeek(out var u) && u.After == Undo.Key(s) ? u : null;

    void ShowUndo()
    {
        var u = NextUndo;
        UndoButton.IsEnabled = u is not null;
        UndoButton.ToolTip = u is null ? "沒有可以復原的操作。\n可以復原：commit、切換、合併、Pull、rebase、重設、cherry-pick、建立或刪除本機分支" : $"復原「{u.Title}」(Ctrl+Z)";
    }

    /// <summary>操作完成後記下怎麼退回去。中間停下來處理衝突的，整段算一步。</summary>
    void Remember(RepoItem repo, string title, string[] command, Snapshot before, Snapshot after, string? message)
    {
        bool finishing = before.State != RepoState.None;
        if (!finishing) repo.Started = null;
        if (after.State != RepoState.None) { if (!finishing) repo.Started = (title, before); return; }
        if (finishing)
        {
            if (repo.Started is not { } s) return; // 不是從這裡開始的，不知道原本在哪
            (title, before, message) = (s.Title, s.Before, null);
            repo.Started = null;
        }
        if (Undo.From(title, command, before, after, finishing, message) is not { } u) return;
        if (repo.Undo.TryPeek(out var last) && last.After != Undo.Key(before)) repo.Undo.Clear();
        repo.Undo.Push(u);
        ShowUndo();
    }

    void Undo_Click(object s, RoutedEventArgs e) => Fire(s, UndoAsync);

    async Task UndoAsync()
    {
        if (_op is not null) { StatusText.Text = "請等目前的操作完成"; return; }
        if (NextUndo is not { } u) { StatusText.Text = "沒有可以復原的操作"; return; }
        var repo = _repo!;
        var text = $"復原「{u.Title}」。\n{u.Effect}";
        if (u.MovesBranch && _snap!.Status is { Upstream: not null, Ahead: 0 } && u.Title.StartsWith("Commit")) text += "\n這筆已經推送，只會復原本機，遠端不會改變。";
        if (!Form.Confirm(this, "復原上一步", text, "復原")) return;
        // 在別的地方（終端機、其他程式）剛動過就不能照舊紀錄退回
        if (Undo.Key(await Git.SnapshotAsync(repo.Path, default)) != u.After) { await ReloadAsync(); StatusText.Text = "專案剛才有變動，已重新整理，沒有復原"; return; }
        // 內容沒變、只是修改時間變了的檔案，git 會誤以為有未提交的變更而拒絕；先讓它重新比對一次
        await Git.ExecAsync(repo.Path, ["update-index", "-q", "--refresh"]);
        if (!await Do($"復原「{u.Title}」", u.Steps, track: false)) return;
        if (repo.Undo.TryPeek(out var top) && top == u) repo.Undo.Pop();
        if (repo != _repo) return;
        if (u.Message is not null && CommitMessage.Text.Trim() == "") CommitMessage.Text = u.Message;
        ShowUndo();
    }
}
