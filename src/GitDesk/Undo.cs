namespace GitDesk;

/// <summary>可以復原的一步。After 是做完那一步時的位置，對不上就代表之後又有別的變動，不能再復原。</summary>
public sealed record UndoStep(string Title, string Effect, string[][] Steps, string After, bool MovesBranch, string? Message);

/// <summary>比較操作前後的分支位置，算出怎麼退回去。只用不會蓋掉未提交變更的指令。</summary>
public static class Undo
{
    /// <summary>目前在哪裡，以及每個本機分支指到哪。</summary>
    public static string Key(Snapshot s) => string.Join('\n', [s.Status.Branch, s.Status.Head, .. s.Refs.Where(r => r.Kind == RefKind.Local).Select(r => $"{r.Name} {r.Commit}")]);

    /// <summary>會移動分支或 HEAD 的指令；其他的（暫存、stash、推送）不記錄。</summary>
    public static bool Tracks(string[] args) => args[0] is "commit" or "merge" or "rebase" or "cherry-pick" or "revert" or "am" or "switch" or "branch"
        || args[0] == "reset" && !args.Contains(Git.FromStdin[0]) || args is ["fetch", ".", ..];

    /// <param name="finishing">這一步是在完成進行中的合併或 rebase。</param>
    public static UndoStep? From(string title, string[] command, Snapshot before, Snapshot after, bool finishing, string? message = null)
    {
        if (before.Status.Unborn || after.Status.Unborn || Key(before) == Key(after)) return null;
        var old = Locals(before); var now = Locals(after);
        var added = now.Keys.Except(old.Keys).ToList();
        var gone = old.Keys.Except(now.Keys).ToList();
        var moved = old.Keys.Where(k => now.TryGetValue(k, out var r) && r.Commit != old[k].Commit).ToList();
        string? was = before.Status.Detached ? null : before.Status.Branch, at = after.Status.Detached ? null : after.Status.Branch;
        string head = before.Status.Head;
        UndoStep Make(string effect, bool moves, params string[][] steps) => new(title, effect, steps, Key(after), moves, message);

        if (added is [var renamed] && gone is [var original] && moved.Count == 0 && head == after.Status.Head && (was == at || was == original && at == renamed))
            return Make($"把分支名稱改回 {original}。", false, ["branch", "-m", renamed, original]);

        if (was != at || was is null && command[0] == "switch" && head != after.Status.Head)
        {
            if (gone.Count > 0 || moved.Count > 0 || added.Count > 1) return null;
            string[] back = was is null ? ["switch", "--detach", head] : ["switch", was];
            var effect = $"切換回 {was ?? head[..8]}";
            return added is [var created] ? Make($"{effect}，並刪除剛建立的分支 {created}。", false, back, ["branch", "-D", created]) : Make(effect + "。", false, back);
        }

        if (head != after.Status.Head)
        {
            if (added.Count + gone.Count > 0 || moved.Any(m => m != was)) return null;
            var target = $"{was ?? "目前位置"} 回到 {head[..8]}";
            if (command[0] == "commit" && !finishing)
                return Make(command.Contains("--amend") ? $"{target}，也就是修改前的那筆 commit；這次改進去的內容會變回已暫存。" : "這筆 commit 會退回成已暫存的變更，內容不會消失。", true, ["reset", "--soft", "-q", head]);
            if (command.Contains("--soft") || command.Contains("--mixed"))
                return Make($"{target}，檔案內容不變。", true, ["reset", command.Contains("--soft") ? "--soft" : "--mixed", "-q", head]);
            return Make($"{target}。未提交的變更會保留；如果會被蓋掉，git 會停下來，不動任何檔案。", true, ["reset", "--keep", "-q", head]);
        }

        if (moved is [var other] && added.Count + gone.Count == 0) return Make($"{other} 回到 {old[other].Commit[..8]}。", false, ["branch", "-f", "--no-track", other, old[other].Commit]);
        if (moved.Count > 0) return null;
        if (added is [var one] && gone.Count == 0) return Make($"刪除剛建立的分支 {one}。", false, ["branch", "-D", one]);
        if (gone is [var lost] && added.Count == 0)
        {
            var r = old[lost];
            const string remotes = "refs/remotes/";
            string[] create = ["branch", "--no-track", lost, r.Commit];
            // 遠端分支也刪掉了的話，就只救回本機的
            return Make($"把分支 {lost} 救回來（{r.Commit[..8]}）。", false, r.Upstream.StartsWith(remotes) && after.Refs.Any(x => x.Full == r.Upstream)
                ? [create, ["branch", "--set-upstream-to=" + r.Upstream[remotes.Length..], lost]] : [create]);
        }
        return null;
    }

    static Dictionary<string, RefInfo> Locals(Snapshot s) => s.Refs.Where(r => r.Kind == RefKind.Local).ToDictionary(r => r.Name);
}
