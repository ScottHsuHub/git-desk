using System.IO;
using System.Text;

namespace GitDesk;

public enum RebaseAction { Pick, Reword, Squash, Fixup, Drop }
public sealed record RebaseStep(string Hash, RebaseAction Action, string Message = "");

/// <summary>需要多個步驟或特別小心的寫入操作；單純的指令直接在畫面層組參數。</summary>
public static class Ops
{
    static string[] PathsOf(IEnumerable<FileChange> files) =>
        files.SelectMany(f => f.OldPath is null ? new[] { f.Path } : [f.OldPath, f.Path]).Distinct().ToArray();

    public static (string[] Args, byte[] Stdin) Stage(IEnumerable<FileChange> files) => (["add", "-A", .. Git.FromStdin], Git.PathList(PathsOf(files)));

    // 一定要帶路徑：不帶路徑的 git reset 會把進行中的合併狀態清掉
    public static (string[] Args, byte[] Stdin) Unstage(IEnumerable<FileChange> files) => (["reset", "-q", .. Git.FromStdin], Git.PathList(PathsOf(files)));

    public static (string[] Args, byte[] Stdin) Restore(IEnumerable<FileChange> files) => (["restore", "--worktree", .. Git.FromStdin], Git.PathList(PathsOf(files)));

    /// <summary>暫存：index、正向；取消暫存：index、反向；捨棄：工作目錄、反向。</summary>
    public static string[] ApplyPatch(bool index, bool reverse) =>
        ["apply", "--whitespace=nowarn", .. index ? ["--cached"] : Array.Empty<string>(), .. reverse ? ["-R"] : Array.Empty<string>(), "-"];

    /// <summary>解衝突時選一邊；那一邊已刪除檔案時就刪掉。</summary>
    public static async Task<string[][]> TakeSideAsync(string repo, string path, bool ours, CancellationToken ct = default)
    {
        var stages = (await Git.RunAsync(repo, ct, "ls-files", "-u", "-z", "--", path)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t')[0].Split(' ')[2]);
        return stages.Contains(ours ? "2" : "3")
            ? [["checkout", ours ? "--ours" : "--theirs", "--", path], ["add", "--", path]]
            : [["rm", "-q", "-f", "--", path]];
    }

    /// <summary>試算合併後會衝突的檔案，不動工作目錄和分支。分岔很遠的大專案可能要幾秒；git 太舊或算不出來就回傳 null。</summary>
    public static async Task<List<string>?> ConflictsAsync(string repo, string ours, string theirs, CancellationToken ct = default)
    {
        var r = await Git.ExecAsync(repo, ["merge-tree", "--write-tree", "--name-only", "--no-messages", "-z", ours, theirs], ct: ct);
        // 找不到分支時也是回傳 1，但不會有輸出
        return r.Code switch { 0 => [], 1 when r.Out != "" => r.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries).Skip(1).Distinct().ToList(), _ => null };
    }

    public static bool HasConflictMarkers(string file)
    {
        if (!File.Exists(file)) return false;
        return File.ReadLines(file, Encoding.Latin1).Any(l => l.StartsWith("<<<<<<< ") || l.StartsWith(">>>>>>> "));
    }

    /// <summary>寫好待辦清單，回傳互動式 rebase 的參數與環境變數。步驟由舊到新。</summary>
    public static (string[] Args, Dictionary<string, string> Env) InteractiveRebase(string gitDir, string? onto, IReadOnlyList<RebaseStep> steps)
    {
        if (steps.FirstOrDefault(s => s.Action != RebaseAction.Drop)?.Action is RebaseAction.Squash or RebaseAction.Fixup)
            throw new GitException("最舊的一筆前面沒有 commit 可以合併，請改成保留。");
        // 放在 .git 裡：遇到衝突停下來再繼續時，訊息檔還要在
        var dir = Path.Combine(gitDir, "git-desk-rebase");
        Directory.CreateDirectory(dir);
        var todo = new StringBuilder();
        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            todo.Append(s.Action switch { RebaseAction.Squash => "squash", RebaseAction.Fixup => "fixup", RebaseAction.Drop => "drop", _ => "pick" }).Append(' ').Append(s.Hash).Append('\n');
            if (s.Action != RebaseAction.Reword) continue;
            var msg = Path.Combine(dir, $"message-{i}");
            File.WriteAllText(msg, s.Message);
            todo.Append($"exec git -c i18n.commitEncoding=UTF-8 commit --amend -q --allow-empty -F {Sh(msg)}\n");
        }
        if (steps.All(s => s.Action == RebaseAction.Drop)) todo.Append("noop\n");
        var file = Path.Combine(dir, "todo");
        File.WriteAllText(file, todo.ToString());
        return (["rebase", "-i", "--no-autosquash", "--no-rebase-merges", "--no-update-refs", "--empty=drop", onto ?? "--root"],
            new() { ["GIT_SEQUENCE_EDITOR"] = "cp " + Sh(file) });
    }

    static string Sh(string path) => "'" + path.Replace('\\', '/').Replace("'", "'\\''") + "'";

    /// <summary>加一行到 .gitignore，特殊字元會跳脫。</summary>
    public static void Ignore(string repo, string path, bool wholeFolder)
    {
        var p = wholeFolder && path.TrimEnd('/').LastIndexOf('/') is > 0 and var i ? path[..(i + 1)] : path;
        var line = "/" + string.Concat(p.Select(c => c is '*' or '?' or '[' or '\\' ? "\\" + c : c.ToString()));
        AppendIgnore(repo, line.EndsWith(' ') ? line[..^1] + "\\ " : line);
    }

    public static void AppendIgnore(string repo, string line)
    {
        var file = Path.Combine(repo, ".gitignore");
        var old = File.Exists(file) ? File.ReadAllBytes(file) : [];
        var nl = old.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        using var fs = new FileStream(file, FileMode.Append);
        fs.Write(Encoding.UTF8.GetBytes((old.Length > 0 && old[^1] != '\n' ? nl : "") + line + nl));
    }

    /// <summary>git 常見錯誤的白話說明，沒有對應時回傳空字串。</summary>
    public static string Hint(string err)
    {
        (string Key, string Text)[] map =
        [
            ("fetch first", "遠端有你還沒拿到的 commit，請先 Pull 再 Push。"),
            ("non-fast-forward", "遠端有你還沒拿到的 commit，請先 Pull 再 Push。"),
            ("stale info", "遠端在你上次 Fetch 之後又有更新，已停止強制推送。請先 Fetch 看過再決定。"),
            ("protected branch", "這是受保護的分支，不能直接推送，請改用 MR。"),
            ("would be overwritten", "你有未提交的變更會被蓋掉，請先 Commit 或 Stash。"),
            ("cannot rebase: You have unstaged", "有未提交的變更，請先 Commit 或 Stash。"),
            ("cannot rebase: Your index", "有未提交的變更，請先 Commit 或 Stash。"),
            ("Not possible to fast-forward", "兩邊都有新的 commit，不能只快轉，請改用合併或 rebase。"),
            ("is not fully merged", "這個分支有還沒合併的 commit。"),
            ("already exists", "已經有同名的項目。"),
            ("already used by worktree", "這個分支已經在另一個 worktree 使用中。"),
            ("refusing to fetch into branch", "這個分支已經在另一個 worktree 使用中，請到那個 worktree 更新。"),
            ("already checked out", "這個分支已經在另一個 worktree 使用中。"),
            ("Authentication failed", "登入失敗，請確認帳號權限或重新登入。"),
            ("could not read Username", "需要登入，但沒有可用的帳密。請先在終端機對這個專案執行一次 git fetch 完成登入。"),
            ("Could not resolve host", "連不到伺服器，請確認網路或 VPN。"),
            ("Failed to connect", "連不到伺服器，請確認網路或 VPN。"),
            ("Connection timed out", "連不到伺服器，請確認網路或 VPN。"),
            ("index.lock", "另一個 git 程式正在使用這個專案。請等它結束，或關掉它再試。"),
            ("Please tell me who you are", "還沒設定姓名和 Email，請到「更多 → 專案設定」填寫。"),
            ("patch does not apply", "檔案內容和 patch 對不上，可能剛被修改過。請重新整理後再試。"),
            ("nothing to commit", "沒有已暫存的變更可以 commit。"),
        ];
        return map.FirstOrDefault(m => err.Contains(m.Key, StringComparison.OrdinalIgnoreCase)).Text ?? "";
    }
}
