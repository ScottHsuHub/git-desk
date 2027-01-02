using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace GitDesk;

public partial class MainWindow
{
    string CurrentName => _snap!.Status.Detached ? "目前的 commit" : _snap.Status.Branch;
    RefInfo? CurrentBranch => _snap?.Refs.Find(r => r.Current);

    /// <summary>refs/remotes/origin/a/b → (origin, a/b)。遠端名稱本身可能含斜線，所以用已知的遠端比對。</summary>
    (string Remote, string Branch)? RemoteOf(string full)
    {
        const string p = "refs/remotes/";
        if (!full.StartsWith(p)) return null;
        var name = full[p.Length..];
        return _snap!.Remotes.Where(r => name.StartsWith(r.Name + "/")).OrderByDescending(r => r.Name.Length)
            .Select(r => ((string, string)?)(r.Name, name[(r.Name.Length + 1)..])).FirstOrDefault();
    }

    static string? BadName(string n) => n == "" ? "請輸入名稱"
        : n.StartsWith('-') || n.StartsWith('/') || n.EndsWith('/') || n.EndsWith('.') || n.EndsWith(".lock") || n.Contains("..") || n.Contains("//") || n.Contains("@{") || n.Any(c => c <= ' ' || "~^:?*[\\".Contains(c))
            ? "名稱不能有空白或 ~ ^ : ? * [ \\，也不能用 - 開頭" : null;

    // ---- 遠端 ----
    void Fetch_Click(object s, RoutedEventArgs e) => Fire(s, () => Do("Fetch", [["fetch", "--all", "--progress"]], net: true));

    void Pull_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (CurrentBranch is not { } b) { StatusText.Text = "目前不在分支上，無法 Pull"; return; }
        if (_snap!.Remotes.Count == 0) { await EditRemoteAsync(null); return; }
        var up = RemoteOf(b.Upstream);
        bool rebase = await PullRebasesAsync();
        string[] modes = ["合併遠端的變更（merge）", "把我的 commit 接到後面（rebase）", "只快轉，有分岔就停（ff-only）"];
        var f = new Form("Pull", "Pull", $"把遠端的變更拿到 {b.Name}。")
            .Choice("remote", "遠端", _snap.Remotes.Select(r => r.Name), up?.Remote ?? "origin")
            .Text("branch", "遠端分支", up?.Branch ?? b.Name)
            .Choice("mode", "方式", modes, modes[rebase ? 1 : 0]).Validate(x => BadName(x["branch"]));
        if (!f.Show(this)) return;
        // 分成兩步：下載可以取消，合併不行
        var repo = _repo!;
        if (await Do("Pull：下載", [["fetch", "--progress", f["remote"], "refs/heads/" + f["branch"]]], net: true)) await MergeFetchedAsync(repo, "Pull", Array.IndexOf(modes, f["mode"]));
    });

    void Push_Click(object s, RoutedEventArgs e) => Fire(s, () => PushAsync(CurrentBranch));

    async Task PushAsync(RefInfo? b)
    {
        if (b is null) { StatusText.Text = "目前不在分支上，請先建立分支再 Push"; return; }
        if (_snap!.Remotes.Count == 0) { await EditRemoteAsync(null); return; }
        var up = b.Gone ? null : RemoteOf(b.Upstream);
        var intro = $"把本機的 {b.Name} 推送到遠端。" + (b.Behind > 0 ? $"\n遠端還有 {b.Behind} 筆你沒有的 commit，直接推送會被拒絕，建議先 Pull。" : "")
            + (up is { } u && u.Branch != b.Name ? $"\n注意：遠端分支名稱是 {u.Branch}，和本機不同。" : "");
        var f = new Form("Push", "Push", intro)
            .Choice("remote", "遠端", _snap.Remotes.Select(r => r.Name), up?.Remote ?? "origin")
            .Text("branch", "遠端分支", up?.Branch ?? b.Name)
            .Option("track", "設為這個分支的追蹤分支", up is null)
            .Option("tags", "一併推送所有標籤（標籤可能會觸發部署）")
            .Option("force", "強制推送（覆蓋遠端分支的歷史）").Validate(x => BadName(x["branch"]));
        if (!f.Show(this)) return;
        var target = $"{f["remote"]}/{f["branch"]}";
        if (f.On("force") && !Form.Confirm(this, "強制推送", $"{target} 的歷史會被你的版本取代。如果遠端在你上次 Fetch 之後又有更新，會自動停止。", "強制推送", true)) return;
        List<string> a = ["push", "--progress"];
        if (f.On("track")) a.Add("--set-upstream");
        if (f.On("tags")) a.Add("--tags");
        if (f.On("force")) a.Add($"--force-with-lease=refs/heads/{f["branch"]}" + (_snap.Refs.Find(r => r.Full == "refs/remotes/" + target) is { } t ? ":" + t.Commit : ""));
        a.AddRange([f["remote"], $"{b.Full}:refs/heads/{f["branch"]}"]);
        await Do("Push", [[.. a]], net: true);
    }

    async Task<bool> PullRebasesAsync() => await Git.TryAsync(_repo!.Path, default, "config", "--get", "pull.rebase") is "true" or "merges" or "interactive";

    /// <summary>把剛下載的 (FETCH_HEAD) 併進目前分支。等下載時可能已經切到別的專案，那就停在下載完，不能合併到別的專案上。</summary>
    async Task<bool> MergeFetchedAsync(RepoItem repo, string title, int mode)
    {
        var files = mode == 2 || repo != _repo ? null : await Ops.ConflictsAsync(repo.Path, "HEAD", "FETCH_HEAD");
        if (LeftDuringFetch(repo)) return false;
        if (files is { Count: > 0 } && !Form.Confirm(this, "Pull 可能會有衝突", $"遠端的變更已經下載，還沒合併。這 {files.Count:N0} 個檔案可能會衝突：\n{Names(files)}", "仍要合併")) { StatusText.Text = "已下載，還沒合併"; return false; }
        return await Do(title, [mode switch { 1 => ["rebase", "FETCH_HEAD"], 2 => ["merge", "--ff-only", "FETCH_HEAD"], _ => ["merge", "--no-edit", "--ff", "FETCH_HEAD"] }]);
    }

    bool LeftDuringFetch(RepoItem repo)
    {
        if (repo == _repo) return false;
        StatusText.Text = $"{repo.Name} 已下載，還沒合併，因為你切到別的專案了";
        return true;
    }

    /// <summary>一次做完，不問設定：目前分支照 pull.rebase 合併或 rebase；其他分支不切換，只快轉。</summary>
    async Task FetchPullAsync(RefInfo b)
    {
        const string title = "Fetch 並 Pull";
        if (RemoteOf(b.Upstream) is not { } up) return;
        var repo = _repo!;
        if (!await Do(title + "：下載", [["fetch", "--progress", up.Remote]], net: true) || LeftDuringFetch(repo)) return;
        var from = $"{up.Remote}/{up.Branch}";
        if (_snap?.Refs.Find(r => r.Full == b.Full) is not { Gone: false } now) { StatusText.Text = $"已下載，但是找不到 {from}，可能已經從遠端刪除"; return; }
        if (now.Behind == 0) { StatusText.Text = $"{b.Name} 已經是最新"; return; }
        if (!now.Current && now.Ahead > 0)
        {
            Form.Confirm(this, title, $"遠端的變更已經下載，{b.Name} 還沒有更新。\n{b.Name} 有 {now.Ahead:N0} 筆 {from} 沒有的 commit，不能直接快轉。請先切換到 {b.Name}，再做一次。", "關閉");
            return;
        }
        // 用 fetch 更新沒切換過去的分支：只接受快轉，在別的 worktree 使用中也會拒絕
        if (now.Current ? await MergeFetchedAsync(repo, title, await PullRebasesAsync() ? 1 : 0) : await Do(title, [["fetch", ".", $"{b.Upstream}:{b.Full}"]]))
            if (repo == _repo) StatusText.Text = $"{b.Name} 已更新，拿到 {now.Behind:N0} 筆 commit";
    }

    async Task EditRemoteAsync(RemoteInfo? r)
    {
        var f = new Form(r is null ? "新增遠端" : "修改遠端", "儲存", r is null && _snap!.Remotes.Count == 0 ? "這個專案還沒有遠端。" : "")
            .Text("name", "名稱", r?.Name ?? (_snap!.Remotes.Count == 0 ? "origin" : "")).Text("url", "網址", r?.Url ?? "")
            .Validate(x => BadName(x["name"]) ?? (x["url"] == "" || x["url"].StartsWith('-') ? "請輸入網址" : null));
        if (!f.Show(this)) return;
        var steps = new List<string[]>();
        if (r is null) steps.Add(["remote", "add", f["name"], f["url"]]);
        else
        {
            if (f["url"] != r.Url) steps.Add(["remote", "set-url", r.Name, f["url"]]);
            if (f["name"] != r.Name) steps.Add(["remote", "rename", r.Name, f["name"]]);
        }
        if (steps.Count > 0) await Do("儲存遠端", steps);
    }

    // ---- 分支 ----
    async Task CheckoutAsync(RefInfo r)
    {
        if (r.Current) return;
        if (r.Kind == RefKind.Local) { await Do($"切換到 {r.Name}", [["switch", r.Name]]); return; }
        if (r.Kind == RefKind.Tag) { await CheckoutCommitAsync(r.Commit, $"標籤 {r.Name}"); return; }
        if (RemoteOf(r.Full) is not { } t) return;
        if (_snap!.Refs.Find(x => x.Kind == RefKind.Local && x.Name == t.Branch) is { } local)
        {
            await Do($"切換到 {local.Name}", [["switch", local.Name]]);
            return;
        }
        var f = new Form("切換到遠端分支", "建立並切換", $"從 {r.Name} 建立本機分支，之後 Pull／Push 會對應到它。").Text("name", "本機分支名稱", t.Branch).Validate(x => BadName(x["name"]));
        if (f.Show(this)) await Do($"切換到 {f["name"]}", [["switch", "-c", f["name"], "--track", r.Full]]);
    }

    async Task CheckoutCommitAsync(string hash, string what)
    {
        if (Form.Confirm(this, "切換到 " + what, "工作目錄會變成那個時間點的內容，而且不在任何分支上。如果要在上面修改，請改用「從這裡建立分支」。", "切換"))
            await Do("切換到 " + what, [["switch", "--detach", hash]]);
    }

    void NewBranch_Click(object s, RoutedEventArgs e) => Fire(s, () => NewBranchAsync("HEAD", CurrentName));
    async Task NewBranchAsync(string from, string what)
    {
        var f = new Form("新分支", "建立分支", $"從 {what} 建立。").Text("name", "分支名稱").Option("switch", "建立後切換過去", true)
            .Validate(x => BadName(x["name"]) ?? (_snap!.Refs.Any(r => r.Full == "refs/heads/" + x["name"]) ? "已經有同名的分支" : null));
        if (!f.Show(this)) return;
        // 從遠端分支長出來的新分支不要自動追蹤它，避免之後推到別人的分支
        await Do($"建立分支 {f["name"]}", [f.On("switch") ? ["switch", "--no-track", "-c", f["name"], from] : ["branch", "--no-track", f["name"], from]]);
    }

    async Task DeleteBranchAsync(RefInfo r)
    {
        if (r.Kind == RefKind.Remote)
        {
            if (RemoteOf(r.Full) is not { } t) return;
            if (Form.Confirm(this, "刪除遠端分支", $"會從 {t.Remote} 刪除 {t.Branch}，所有人都會受影響。", "刪除遠端分支", true))
                await Do($"刪除 {r.Name}", [["push", "--progress", t.Remote, "--delete", "refs/heads/" + t.Branch]], net: true);
            return;
        }
        bool merged = await Git.TryAsync(_repo!.Path, default, "merge-base", "--is-ancestor", r.Commit, "HEAD") is not null
            || r is { Upstream: not "", Gone: false, Ahead: 0 };
        var f = new Form("刪除分支", "刪除", merged ? $"刪除本機分支 {r.Name}。它的 commit 已經在目前分支或遠端上。"
            : $"{r.Name} 有還沒合併、也還沒推送的 commit，刪除後只能從 Reflog 找回（最後一筆是 {r.Commit[..8]}）。", !merged);
        var up = r.Gone ? null : RemoteOf(r.Upstream);
        if (up is { } u) f.Option("remote", $"同時刪除遠端的 {u.Remote}/{u.Branch}（所有人都會受影響）");
        if (!f.Show(this)) return;
        if (await Do($"刪除分支 {r.Name}", [["branch", "-D", r.Name]]) && up is { } v && f.On("remote"))
            await Do($"刪除 {v.Remote}/{v.Branch}", [["push", "--progress", v.Remote, "--delete", "refs/heads/" + v.Branch]], net: true);
    }

    async Task RenameBranchAsync(RefInfo r)
    {
        var f = new Form("重新命名分支", "重新命名", "只改本機的名稱，遠端分支不會跟著改。").Text("name", "新名稱", r.Name).Validate(x => BadName(x["name"]));
        if (f.Show(this) && f["name"] != r.Name) await Do("重新命名分支", [["branch", "-m", r.Name, f["name"]]]);
    }

    async Task SetUpstreamAsync(RefInfo r)
    {
        const string none = "（不追蹤）";
        var f = new Form("設定追蹤分支", "儲存", $"{r.Name} 的 Pull／Push 對應到哪個遠端分支。")
            .Choice("up", "遠端分支", _snap!.Refs.Where(x => x.Kind == RefKind.Remote).Select(x => x.Name).Prepend(none), r.Upstream == "" ? none : r.Upstream["refs/remotes/".Length..]);
        if (f.Show(this)) await Do("設定追蹤分支", [f["up"] == none ? ["branch", "--unset-upstream", r.Name] : ["branch", "--set-upstream-to=" + f["up"], r.Name]]);
    }

    void Merge_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        var names = _snap!.Refs.Where(r => !r.Current && r.Kind != RefKind.Tag).ToList();
        if (names.Count == 0) { StatusText.Text = "沒有其他分支可以合併"; return; }
        var f = new Form("合併", "下一步", $"要把哪個分支合併到 {CurrentName}？").Choice("from", "分支", names.Select(r => r.Name));
        if (f.Show(this)) await MergeAsync(ShortOf(names.Find(r => r.Name == f["from"])!), f["from"]);
    });

    /// <summary>git 會把傳入的名稱原樣寫進合併訊息，所以給短名；只有名稱重複、會認錯時才用完整的 ref。</summary>
    string ShortOf(RefInfo r) => _snap!.Refs.Count(x => x.Name == r.Name) > 1 ? r.Full : r.Name;

    /// <summary>先試算會不會衝突，結果顯示在確認視窗裡；算不出來就不顯示。</summary>
    Func<CancellationToken, Task<(string Text, bool Warn)>> Predict(string ours, string theirs)
    {
        var repo = _repo!.Path;
        return async ct => await Ops.ConflictsAsync(repo, ours, theirs, ct) is not { } files ? ("", false)
            : files.Count == 0 ? ("預先檢查：不會有衝突", false) : ($"這 {files.Count:N0} 個檔案可能會衝突：\n{Names(files)}", true);
    }

    /// <param name="into">要合併到哪個本機分支；不填就是目前分支。</param>
    async Task MergeAsync(string rev, string what, RefInfo? into = null)
    {
        into ??= CurrentBranch;
        bool move = into is { Current: false };
        var name = into?.Name ?? CurrentName;
        string[] modes = ["能快轉就快轉，否則建立合併 commit", "一律建立合併 commit（--no-ff）", "只快轉，有分岔就停（--ff-only）", "壓成一組變更，由我自己 commit（--squash）"];
        string[][] args = [["--ff"], ["--no-ff"], ["--ff-only"], ["--squash"]];
        var f = new Form("合併", "合併", $"把 {what} 合併到 {name}。" + (move ? $"會先切換到 {name}。" : "") + (into is { Behind: > 0 } ? $"\n{name} 比遠端少 {into.Behind} 筆 commit，建議先 Pull。" : ""))
            .Choice("mode", "方式", modes).Note(Predict(into?.Full ?? "HEAD", rev));
        if (!f.Show(this)) return;
        if (move && !await Do($"切換到 {name}", [["switch", name]])) return;
        int i = Array.IndexOf(modes, f["mode"]);
        if (await Do($"合併 {what}", [["merge", "--no-edit", .. args[i], rev]]) && i == 3) WorkMode.IsChecked = true;
    }

    async Task RebaseAsync(string rev, string what, RefInfo? branch = null)
    {
        branch ??= CurrentBranch;
        bool move = branch is { Current: false };
        var name = branch?.Name ?? CurrentName;
        if (!new Form("Rebase", "Rebase", $"把 {name} 上你的 commit 重新接到 {what} 後面。" + (move ? $"會先切換到 {name}。" : "") + "這些 commit 的 SHA 會改變；已經推送過的話，之後要強制推送。")
            .Note(Predict(rev, branch?.Full ?? "HEAD")).Show(this)) return;
        if (!move || await Do($"切換到 {name}", [["switch", name]]))
            await Do($"Rebase 到 {what}", [["rebase", rev]]);
    }

    async Task InteractiveRebaseAsync(CommitRow from)
    {
        var onto = from.Parents.FirstOrDefault();
        var range = onto is null ? "HEAD" : $"{onto}..HEAD";
        if (await Git.TryAsync(_repo!.Path, default, "merge-base", "--is-ancestor", from.Hash!, "HEAD") is null) { ShowError("無法整理", "這筆 commit 不在目前的分支上。"); return; }
        if ((await Git.RunAsync(_repo.Path, default, "rev-list", "--merges", "-1", range)).Trim() != "") { ShowError("無法整理", "這段範圍裡有合併 commit，重排會把合併拆掉。請選比較新的 commit 當起點。"); return; }
        var log = (await Git.RunAsync(_repo.Path, default, "log", "-z", "--reverse", "--topo-order", "--encoding=UTF-8", "--format=%H%x1f%B", range))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Split('\x1f', 2)).Select(x => (x[0], x[1].Trim())).ToList();
        var steps = RebaseWindow.Ask(this, log, _snap!.Status.Upstream is not null && log.Count > _snap.Status.Ahead);
        if (steps is null) return;
        var (args, env) = Ops.InteractiveRebase(_snap.GitDir, onto, steps);
        await Do("整理 commit", [args], env: env);
    }

    async Task ResetAsync(CommitRow c)
    {
        string[] modes = ["保留變更並暫存（soft）", "保留變更但不暫存（mixed）", "捨棄所有變更（hard）"];
        var f = new Form("重設分支", "重設", $"把 {CurrentName} 移到 {c.ShortHash} {c.Subject}。\n後面的 commit 會從這個分支消失，只能從 Reflog 找回。", true).Choice("mode", "工作目錄的變更", modes, modes[1]);
        if (!f.Show(this)) return;
        int i = Array.IndexOf(modes, f["mode"]);
        int dirty = _snap!.Status.Files.Count(x => x.Area != Area.Untracked);
        if (i == 2 && dirty > 0 && !Form.Confirm(this, "會失去未提交的變更", $"目前有 {dirty:N0} 個未提交的變更，hard 重設後無法復原。", "仍要重設", true)) return;
        await Do("重設分支", [["reset", i switch { 0 => "--soft", 1 => "--mixed", _ => "--hard" }, "-q", c.Hash!]]);
    }

    // ---- stash、標籤 ----
    void Stash_Click(object s, RoutedEventArgs e) => Fire(s, async () =>
    {
        if (_snap!.Status.Files.Count == 0) { StatusText.Text = "沒有變更可以收起"; return; }
        var f = new Form("Stash", "收起變更", "把未提交的變更收起來，工作目錄回到上一筆 commit。之後可以從左側的 Stash 取回。")
            .Text("msg", "說明（可不填）").Option("new", "包含未追蹤的檔案", true).Option("keep", "保留已暫存的變更在原地");
        if (!f.Show(this)) return;
        List<string> a = ["stash", "push"];
        if (f.On("new")) a.Add("--include-untracked");
        if (f.On("keep")) a.Add("--keep-index");
        if (f["msg"] != "") a.Add("--message=" + f["msg"]);
        await Do("Stash", [[.. a]]);
    });

    void Tag_Click(object s, RoutedEventArgs e) => Fire(s, () => NewTagAsync("HEAD", CurrentName));
    async Task NewTagAsync(string at, string what)
    {
        var f = new Form("新標籤", "建立標籤", $"標在 {what}。").Text("name", "標籤名稱").Text("msg", "說明（不填就建立輕量標籤）", "", true);
        if (_snap!.Remotes.Count > 0) f.Choice("remote", "遠端", _snap.Remotes.Select(r => r.Name), "origin").Option("push", "建立後推送（可能會觸發部署）");
        f.Validate(x => BadName(x["name"]) ?? (_snap.Refs.Any(r => r.Full == "refs/tags/" + x["name"]) ? "已經有同名的標籤" : null));
        if (!f.Show(this)) return;
        var msg = f["msg"].Trim();
        var ok = await Do($"建立標籤 {f["name"]}", [msg == "" ? ["tag", "--no-sign", f["name"], at] : ["tag", "-a", "-F", "-", f["name"], at]], System.Text.Encoding.UTF8.GetBytes(msg));
        if (ok && _snap.Remotes.Count > 0 && f.On("push")) await PushTagAsync(f["name"], f["remote"]);
    }
    Task PushTagAsync(string tag, string remote) => Do($"推送標籤 {tag}", [["push", "--progress", remote, $"refs/tags/{tag}"]], net: true);

    async Task DeleteTagAsync(RefInfo r)
    {
        var f = new Form("刪除標籤", "刪除", $"刪除標籤 {r.Name}。", true);
        if (_snap!.Remotes.Count > 0) f.Choice("remote", "遠端", _snap.Remotes.Select(x => x.Name), "origin").Option("push", "同時從遠端刪除（所有人都會受影響）");
        if (!f.Show(this)) return;
        if (await Do($"刪除標籤 {r.Name}", [["tag", "-d", r.Name]]) && _snap.Remotes.Count > 0 && f.On("push"))
            await Do($"刪除遠端標籤 {r.Name}", [["push", "--progress", f["remote"], "--delete", r.Full]], net: true);
    }

    // ---- 右鍵選單 ----
    void RefMenu_Opened(object s, RoutedEventArgs e) => Fill((ContextMenu)s, RefItems(RefTree.SelectedItem as RefNode));

    internal IEnumerable<object> RefItems(RefNode? n)
    {
        if (n is null || _snap is null) return [];
        MenuItem Act(string t, Func<Task> f, bool on = true) => Item(t, () => Fire(f), on);
        switch (n.Data)
        {
            case RefInfo r:
                var list = new List<object>();
                if (r.Kind != RefKind.Tag) list.Add(Act($"切換到 {r.Name}", () => CheckoutAsync(r), !r.Current));
                list.Add(Act($"合併到 {CurrentName}…", () => MergeAsync(ShortOf(r), r.Name), !r.Current));
                list.Add(Act($"把 {CurrentName} rebase 到這裡…", () => RebaseAsync(r.Full, r.Name), !r.Current));
                list.Add(new Separator());
                list.Add(Act("從這裡建立分支…", () => NewBranchAsync(r.Full, r.Name)));
                if (r.Kind == RefKind.Local)
                {
                    bool tracked = !r.Gone && RemoteOf(r.Upstream) is not null;
                    list.Add(Act(tracked ? "Fetch 並 Pull" : "Fetch 並 Pull（沒有追蹤分支）", () => FetchPullAsync(r), tracked));
                    list.Add(Act("Push…", () => PushAsync(r)));
                    list.Add(Act("建立合併請求（MR）…", () => OpenMergeRequest(r)));
                    list.Add(Act("重新命名…", () => RenameBranchAsync(r)));
                    list.Add(Act("設定追蹤分支…", () => SetUpstreamAsync(r)));
                }
                if (r.Kind == RefKind.Tag)
                {
                    foreach (var m in _snap.Remotes) list.Add(Act($"推送到 {m.Name}（可能會觸發部署）…", async () => { if (Form.Confirm(this, "推送標籤", $"把標籤 {r.Name} 推送到 {m.Name}。", "推送")) await PushTagAsync(r.Name, m.Name); }));
                    list.Add(Act("切換到這個標籤…", () => CheckoutAsync(r)));
                    list.Add(Act("刪除標籤…", () => DeleteTagAsync(r)));
                }
                else list.Add(Act("刪除分支…", () => DeleteBranchAsync(r), !r.Current));
                list.Add(new Separator());
                list.AddRange(FilterItems(n));
                list.Add(new Separator());
                list.Add(Item("複製名稱", () => Ui.Copy(r.Name)));
                return list;
            case StashInfo x:
                return [Act("取回並保留 (apply)", () => Do("取回 Stash", [["stash", "apply", x.Name]])), Act("取回並移除 (pop)", () => Do("取回 Stash", [["stash", "pop", x.Name]])),
                    Act("刪除…", async () => { if (Form.Confirm(this, "刪除 Stash", $"刪除「{x.Message}」，裡面的變更會消失。", "刪除", true)) await Do("刪除 Stash", [["stash", "drop", x.Name]]); })];
            case RemoteInfo m:
                return [Act("Fetch", () => Do($"Fetch {m.Name}", [["fetch", "--progress", m.Name]], net: true)),
                    Act("Fetch 並清掉已刪除的遠端分支", () => Do($"Fetch {m.Name}", [["fetch", "--progress", "--prune", m.Name]], net: true)),
                    Act("修改…", () => EditRemoteAsync(m)), Item("複製網址（不含帳密）", () => Ui.Copy(Git.Redact(m.Url).Replace("***@", ""))),
                    new Separator(), .. FilterItems(n), new Separator(),
                    Act("移除…", async () => { if (Form.Confirm(this, "移除遠端", $"從這個專案移除 {m.Name} 的設定與遠端分支紀錄，伺服器上的內容不受影響。", "移除", true)) await Do("移除遠端", [["remote", "remove", m.Name]]); })];
            case WorktreeInfo w:
                bool here = w.Path.Equals(_repo!.Path, StringComparison.OrdinalIgnoreCase);
                return [Item("開啟", () => OpenRepo(FindRepo(w.Path), true), !here),
                    Act("移除 worktree…", async () => { if (Form.Confirm(this, "移除 worktree", $"刪除資料夾 {w.Path}。有未提交的變更時 git 會拒絕。", "移除", true)) await Do("移除 worktree", [["worktree", "remove", w.Path]]); }, !here && w != _snap.Worktrees[0])];
            case SubmoduleInfo m:
                return [Act("下載或更新到記錄的版本", () => Do("更新子模組", [["submodule", "update", "--init", "--recursive", "--progress", "--", m.Path]], net: true)),
                    Item("開啟", () => OpenRepo(FindRepo(Path.GetFullPath(Path.Combine(_repo!.Path, m.Path))), true), m.Initialized)];
            default:
                return n.Key switch { "local" => [Act("新分支…", () => NewBranchAsync("HEAD", CurrentName))], "remote" => [Act("新增遠端…", () => EditRemoteAsync(null))], "tags" => [Act("新標籤…", () => NewTagAsync("HEAD", CurrentName)), .. FilterItems(n)], _ => FilterItems(n) };
        }
    }

    void CommitMenu_Opened(object s, RoutedEventArgs e)
    {
        var m = (ContextMenu)s;
        var picked = CommitList.SelectedItems.Cast<CommitRow>().ToList();
        Fill(m, CommitItems(picked));
        if (picked is [{ Hash: { } h }] && _message?.Hash != h) Fire(() => AddLinkItemsAsync(m, h));
    }

    /// <summary>直接按右鍵時訊息內文還沒讀到，先開選單，再把內文裡的編號補在最下面。</summary>
    internal async Task AddLinkItemsAsync(ContextMenu m, string hash)
    {
        var text = await Git.RunAsync(_repo!.Path, default, "log", "-1", "--no-show-signature", "--encoding=UTF-8", "--format=%B", hash);
        var shown = m.Items.OfType<MenuItem>().Select(i => i.Tag).ToHashSet();
        foreach (var i in LinkItems(text).Where(i => !shown.Contains(i.Tag))) m.Items.Add(i);
    }

    List<TextLink> FindLinks(string text) => Links.Find(text, _snap is null ? null : WebBase(), name => _repos.Any(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));

    IEnumerable<MenuItem> LinkItems(string text) => FindLinks(text).Where(l => l.Title is not null).DistinctBy(l => l.Url).Select(l =>
    {
        var i = Item("開啟 " + l.Title, () => Fire(() => OpenWeb(l.Url)));
        (i.Tag, i.ToolTip) = (l.Url, l.Url);
        return i;
    });

    internal IEnumerable<object> CommitItems(List<CommitRow> picked)
    {
        if (picked.Count == 0) return [];
        MenuItem Act(string t, Func<Task> f, bool on = true) => Item(t, () => Fire(f), on);
        if (picked is [{ Hash: null }]) return [Item("到工作區提交", () => WorkMode.IsChecked = true)];
        // 由舊到新套用
        var old = picked.Where(c => c.Hash is not null).OrderByDescending(_rows.IndexOf).ToList();
        var hashes = old.Select(c => c.Hash!).ToArray();
        bool plain = old.All(c => c.Parents.Length < 2);
        var many = new List<object>
        {
            Act(old.Count == 1 ? "Cherry-pick 到目前分支…" : $"Cherry-pick 這 {old.Count} 筆到目前分支…", async () =>
            {
                if (Form.Confirm(this, "Cherry-pick", $"把 {old.Count} 筆 commit 的變更複製到 {CurrentName}。", "Cherry-pick")) await Do("Cherry-pick", [["cherry-pick", .. hashes]]);
            }, plain),
            Act("匯出成 patch…", () => SavePatchAsync(hashes), plain),
        };
        if (picked.Count > 1) return many;
        var c = old[0];
        var label = $"{c.ShortHash} {c.Subject}";
        return
        [
            Act("從這裡建立分支…", () => NewBranchAsync(c.Hash!, label)), Act("在這裡加標籤…", () => NewTagAsync(c.Hash!, label)), Act("切換到這筆 commit…", () => CheckoutCommitAsync(c.Hash!, c.ShortHash)),
            new Separator(),
            Act($"合併到 {CurrentName}…", () => MergeAsync(c.Hash!, c.ShortHash)), Act($"把 {CurrentName} rebase 到這裡…", () => RebaseAsync(c.Hash!, c.ShortHash)),
            Act("整理從這筆到最新的 commit（互動式 rebase）…", () => InteractiveRebaseAsync(c)), Act($"把 {CurrentName} 重設到這裡…", () => ResetAsync(c)),
            new Separator(),
            .. many,
            Act("還原這筆 commit（revert）…", async () =>
            {
                if (Form.Confirm(this, "還原 commit", $"建立一筆新的 commit，抵銷 {label}。" + (c.Parents.Length > 1 ? "\n這是合併 commit，會還原成第一個父節點的內容。" : ""), "還原"))
                    await Do("還原 commit", [["revert", "--no-edit", .. c.Parents.Length > 1 ? ["-m", "1"] : Array.Empty<string>(), c.Hash!]]);
            }),
            Act("匯出這個版本的檔案（zip）…", () => ArchiveAsync(c)),
            new Separator(),
            Item("複製 SHA", () => Ui.Copy(c.Hash!)), Item("複製訊息", () => Ui.Copy(c.Subject)), Act("在網頁開啟", () => OpenCommitPage(c)),
            .. LinkItems(_message is { } msg && msg.Hash == c.Hash ? msg.Text : c.Subject),
        ];
    }

    void FileMenu_Opened(object s, RoutedEventArgs e) { var m = (ContextMenu)s; Fill(m, FileItems(Picked((ListBox)m.PlacementTarget))); }

    internal IEnumerable<object> FileItems(List<FileChange> files)
    {
        if (files.Count == 0) return [];
        MenuItem Act(string t, Func<Task> f, bool on = true) => Item(t, () => Fire(f), on);
        var list = new List<object>();
        var one = files.Count == 1 ? files[0] : null;
        var repo = _repo!.Path;
        if (files.All(f => f.Area == Area.Conflict))
        {
            // rebase 時 git 的 ours／theirs 是反的，直接說清楚是哪一邊
            bool rb = _snap!.State == RepoState.Rebase;
            list.Add(Act(rb ? "用基底分支的版本（ours）" : "用目前分支的版本（ours）", () => TakeAsync(files, true)));
            list.Add(Act(rb ? "用我的 commit 的版本（theirs）" : "用併入的版本（theirs）", () => TakeAsync(files, false)));
            list.Add(Act("標示為已解決", () => StageAsync(files)));
            list.Add(Act("用外部合併工具處理", () => MergeToolAsync(one!), one is not null));
            list.Add(new Separator());
        }
        else if (files.All(f => f.Area == Area.Staged)) { list.Add(Act("取消暫存", () => UnstageAsync(files))); list.Add(new Separator()); }
        else if (files.All(f => f.Area is Area.Unstaged or Area.Untracked))
        {
            list.Add(Act("暫存", () => StageAsync(files)));
            list.Add(Act("捨棄變更…", () => DiscardAsync(files)));
            if (one is { Area: Area.Untracked })
            {
                var ext = Path.GetExtension(one.Path);
                var ig = Item("加入 .gitignore", () => { });
                void Add(string t, Action a) => ig.Items.Add(Act(t, async () => { a(); await ReloadAsync(); }));
                Add("這個檔案", () => Ops.Ignore(repo, one.Path, false));
                if (one.Folder != "") Add($"整個資料夾 {one.Folder}/", () => Ops.Ignore(repo, one.Path, true));
                if (ext.Length > 1) Add($"所有 *{ext}", () => Ops.AppendIgnore(repo, "*" + ext));
                list.Add(ig);
            }
            else if (files.All(f => f.Area == Area.Unstaged)) list.Add(Act("停止追蹤（保留檔案）…", async () =>
            {
                if (Form.Confirm(this, "停止追蹤", $"下次 commit 後 git 不再管理這 {files.Count} 個檔案，你電腦上的檔案會留著，其他人 Pull 後會被刪除。", "停止追蹤", true))
                    await Do("停止追蹤", [["rm", "--cached", "-q", .. Git.FromStdin]], Git.PathList(files.Select(f => f.Path)));
            }));
            list.Add(new Separator());
        }
        if (one is not null)
        {
            bool inGit = one.Area != Area.Untracked;
            var rev = one.Area == Area.Commit ? one.Status == 'D' ? one.Rev + "^" : one.Rev : null;
            list.Add(Act("檔案歷史", () => FileWindow.HistoryAsync(this, repo, one.Path, rev), inGit));
            list.Add(Act("逐行追溯（blame）", () => FileWindow.BlameAsync(this, repo, one.Path, rev), inGit && one.Status != 'D'));
            list.Add(Act("用外部工具比較", () => DiffToolAsync(one), one.Area is not (Area.Untracked or Area.Conflict)));
            if (one.Area == Area.Commit && one.Status != 'D')
            {
                list.Add(Act("把檔案還原成這個版本…", async () =>
                {
                    if (Form.Confirm(this, "還原檔案", $"{one.Path} 會變成 {one.Rev![..8]} 的內容並暫存，目前未提交的修改會消失。", "還原", true)) await Do("還原檔案", [["checkout", one.Rev!, "--", one.Path]]);
                }));
                list.Add(Act("另存這個版本…", () => SaveBlobAsync(one)));
            }
            var full = Path.GetFullPath(Path.Combine(repo, one.Path));
            list.Add(new Separator());
            list.Add(Item("開啟檔案", () => OpenFile(full), File.Exists(full)));
            list.Add(Item("在檔案總管顯示", () => Process.Start("explorer.exe", $"/select,\"{full}\""), File.Exists(full)));
        }
        list.Add(Item("複製路徑", () => Ui.Copy(string.Join("\r\n", files.Select(f => f.Path)))));
        return list;
    }

    async Task TakeAsync(List<FileChange> files, bool ours)
    {
        var steps = new List<string[]>();
        foreach (var f in files) steps.AddRange(await Ops.TakeSideAsync(_repo!.Path, f.Path, ours));
        await Do("解決衝突", steps);
    }

    async Task<bool> HasTool(string key)
    {
        if (await Git.TryAsync(_repo!.Path, default, "config", "--get", key) is not null) return true;
        ShowError("還沒設定外部工具", $"git 設定裡沒有 {key}。以 VS Code 為例，可在終端機執行：\n\n" + (key == "merge.tool"
            ? "git config --global merge.tool vscode\ngit config --global mergetool.vscode.cmd \"code --wait --merge $REMOTE $LOCAL $BASE $MERGED\""
            : "git config --global diff.tool vscode\ngit config --global difftool.vscode.cmd \"code --wait --diff $LOCAL $REMOTE\""));
        return false;
    }
    async Task MergeToolAsync(FileChange f) { if (await HasTool("merge.tool")) await Do("外部合併工具", [["mergetool", "--no-prompt", "--", f.Path]]); }
    async Task DiffToolAsync(FileChange f)
    {
        if (!await HasTool("diff.tool")) return;
        string[] what = f.Area switch { Area.Commit => [f.Base ?? f.Rev + "^", f.Rev!], Area.Staged => ["--cached"], _ => [] };
        // 比較工具會開很久，不占用操作列
        _ = Git.ExecAsync(_repo!.Path, ["difftool", "--no-prompt", .. what, "--", f.Path]);
    }

    // ---- 匯出與套用 ----
    async Task SavePatchAsync(string[] hashes)
    {
        var d = new Microsoft.Win32.SaveFileDialog { Filter = "Patch (*.patch)|*.patch", FileName = hashes.Length == 1 ? hashes[0][..8] + ".patch" : "commits.patch" };
        if (d.ShowDialog(this) != true) return;
        using var ms = new MemoryStream();
        foreach (var h in hashes) ms.Write(await Git.RunBytesAsync(_repo!.Path, ["format-patch", "-1", "--stdout", "--binary", h], default));
        await File.WriteAllBytesAsync(d.FileName, ms.ToArray());
        StatusText.Text = "已匯出 " + d.FileName;
    }
    async Task ArchiveAsync(CommitRow c)
    {
        var d = new Microsoft.Win32.SaveFileDialog { Filter = "Zip (*.zip)|*.zip", FileName = $"{_repo!.Name}-{c.ShortHash}.zip" };
        if (d.ShowDialog(this) == true) await Do("匯出 zip", [["archive", "--format=zip", "-o", d.FileName, c.Hash!]]);
    }
    async Task SaveBlobAsync(FileChange f)
    {
        var d = new Microsoft.Win32.SaveFileDialog { FileName = f.Name };
        if (d.ShowDialog(this) != true) return;
        await File.WriteAllBytesAsync(d.FileName, await Git.RunBytesAsync(_repo!.Path, ["cat-file", "blob", $"{f.Rev}:{f.Path}"], default));
        StatusText.Text = "已儲存 " + d.FileName;
    }
    async Task ApplyPatchFileAsync()
    {
        var d = new Microsoft.Win32.OpenFileDialog { Filter = "Patch (*.patch;*.diff)|*.patch;*.diff|所有檔案|*.*" };
        if (d.ShowDialog(this) != true) return;
        bool mail = File.ReadLines(d.FileName).FirstOrDefault()?.StartsWith("From ") == true;
        string[] modes = mail ? ["建立成 commit（保留原作者和訊息）", "只套用到工作目錄"] : ["只套用到工作目錄"];
        var f = new Form("套用 patch", "套用", d.FileName).Choice("mode", "方式", modes);
        if (f.Show(this)) await Do("套用 patch", [f["mode"] == modes[^1] ? ["apply", "--whitespace=nowarn", d.FileName] : ["am", "--3way", d.FileName]]);
    }

    // ---- 更多 ----
    void More_Click(object s, RoutedEventArgs e)
    {
        OpenMenu(MoreButton, [Item("搜尋專案、分支或操作 (Ctrl+P)", () => OpenPalette()), new Separator(), .. MoreItems()]);
    }

    List<object> MoreItems()
    {
        MenuItem Act(string t, Func<Task> f, bool on = true) => Item(t, () => Fire(MoreButton, f), on);
        return
        [
            Act("Fetch 並清掉已刪除的遠端分支", () => Do("Fetch", [["fetch", "--all", "--prune", "--progress"]], net: true)),
            Act("新增遠端…", () => EditRemoteAsync(null)), Act("建立合併請求（MR）…", () => OpenMergeRequest(CurrentBranch), CurrentBranch is not null), Act("新增 worktree…", AddWorktreeAsync),
            new Separator(),
            Act("Reflog（找回消失的 commit）", () => { HistoryMode.IsChecked = true; SearchBox.Text = ""; _reflog = true; return ReloadAsync(); }),
            Act("套用 patch…", ApplyPatchFileAsync), Act("整理儲存空間（git gc）", () => Do("整理儲存空間", [["gc"]])),
            new Separator(), Act("專案設定…", RepoSettingsAsync), Act($"檢查更新（目前 {Updater.Current}）", () => CheckUpdateAsync(true, Updater.InstallDir)),
        ];
    }

    async Task AddWorktreeAsync()
    {
        var f = new Form("新增 worktree", "建立", "在另一個資料夾開啟別的分支，不影響目前的工作目錄。")
            .Choice("branch", "分支", _snap!.Refs.Where(r => r.Kind == RefKind.Local && _snap.Worktrees.All(w => w.Branch != r.Name)).Select(r => r.Name))
            .Folder("path", "資料夾", _snap.Worktrees[0].Path + "-worktree").Validate(x => x["branch"] == "" ? "沒有可用的分支" : !Path.IsPathFullyQualified(x["path"]) ? "請輸入完整路徑" : null);
        if (f.Show(this) && await Do("新增 worktree", [["worktree", "add", f["path"], f["branch"]]])) OpenRepo(FindRepo(f["path"]), true);
    }

    async Task RepoSettingsAsync()
    {
        string path = _repo!.Path;
        async Task<string> Local(string k) => await Git.TryAsync(path, default, "config", "--local", "--get", k) ?? "";
        async Task<string> Shared(string k) => await Git.TryAsync(path, default, "config", "--global", "--get", k) ?? "未設定";
        string name = await Local("user.name"), mail = await Local("user.email");
        var f = new Form("專案設定", "儲存", $"只影響 {_repo.Name}，留空就用全域設定（{await Shared("user.name")} <{await Shared("user.email")}>）。").Text("name", "姓名", name).Text("mail", "Email", mail);
        if (!f.Show(this)) return;
        var steps = new List<string[]>();
        void Set(string k, string was, string v) { if (v != was) steps.Add(v == "" ? ["config", "--local", "--unset", k] : ["config", "--local", k, v]); }
        Set("user.name", name, f["name"]); Set("user.email", mail, f["mail"]);
        if (steps.Count > 0) await Do("儲存設定", steps);
    }

    async Task CloneAsync()
    {
        var f = new Form("Clone", "Clone").Text("url", "網址").Folder("parent", "放在哪個資料夾", _settings.Repos.Count > 0 ? Path.GetDirectoryName(_settings.Repos[0].Path)! : "").Text("name", "資料夾名稱（不填就用專案名稱）")
            .Validate(x => x["url"] == "" ? "請輸入網址" : !Directory.Exists(x["parent"]) ? "資料夾不存在" : x["name"].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || x["name"] is "." or ".." ? "資料夾名稱不正確" : null);
        if (!f.Show(this)) return;
        var name = f["name"] != "" ? f["name"] : Path.GetFileName(f["url"].TrimEnd('/', '\\').Replace('\\', '/').Split(':')[^1]);
        if (name.EndsWith(".git")) name = name[..^4];
        var target = Path.Combine(f["parent"], name);
        if (Path.Exists(target)) { ShowError("Clone 失敗", $"{target} 已經存在。"); return; }
        if (await Do("Clone", [["clone", "--progress", "--", f["url"], target]], net: true, at: f["parent"])) AddAndOpen(target);
    }
    async Task InitAsync()
    {
        var f = new Form("建立新的 repo", "建立").Folder("path", "資料夾").Validate(x => !Directory.Exists(x["path"]) ? "資料夾不存在" : Settings.IsRepo(x["path"]) ? "這裡已經是 repo 了" : null);
        if (f.Show(this) && await Do("建立 repo", [["init"]], at: f["path"])) AddAndOpen(f["path"]);
    }
    void AddAndOpen(string path) { _settings.Add(path); _settings.Save(); ShowRepos(); OpenRepo(FindRepo(Path.TrimEndingDirectorySeparator(path)), true); }

    // ---- 外部程式 ----
    void Explorer_Click(object s, RoutedEventArgs e) => Explorer(_repo!.Path);
    static void Explorer(string path) => Process.Start("explorer.exe", $"\"{path}\"");
    void Terminal_Click(object s, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("wt.exe") { UseShellExecute = true, ArgumentList = { "-d", _repo!.Path } }); }
        catch (System.ComponentModel.Win32Exception) { Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = _repo!.Path }); }
    }

    // repo 裡的執行檔與指令碼不直接執行，只顯示位置
    static readonly HashSet<string> Runnable = new((Environment.GetEnvironmentVariable("PATHEXT") ?? "").Split(';')
        .Concat([".ps1", ".psm1", ".lnk", ".url", ".reg", ".msi", ".msp", ".hta", ".scr", ".cpl", ".jar", ".chm", ".appref-ms", ".application", ".sh", ".py", ".pyw"]), StringComparer.OrdinalIgnoreCase);
    static void OpenFile(string full)
    {
        if (Runnable.Contains(Path.GetExtension(full))) { Process.Start("explorer.exe", $"/select,\"{full}\""); return; }
        try { Process.Start(new ProcessStartInfo(full) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Process.Start("explorer.exe", $"/select,\"{full}\""); } // 沒有關聯的程式
    }

    string? WebBase(string? remote = null) => (_snap!.Remotes.Find(r => r.Name == (remote ?? "origin")) ?? _snap.Remotes.FirstOrDefault()) is { } m ? Git.WebUrl(m.Url) : null;
    Task OpenWeb(string? url)
    {
        if (url is null) StatusText.Text = "這個專案沒有可以開啟的網址";
        else Browse(url);
        return Task.CompletedTask;
    }
    /// <summary>用瀏覽器開啟；測試會換掉。</summary>
    internal static Action<string> Browse = url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    static bool IsGitHub(string url) => new Uri(url).Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);
    void Web_Click(object s, RoutedEventArgs e) => Fire(s, () => OpenWeb(WebBase()));
    Task OpenCommitPage(CommitRow c) => OpenWeb(WebBase() is { } u ? IsGitHub(u) ? $"{u}/commit/{c.Hash}" : $"{u}/-/commit/{c.Hash}" : null);
    Task OpenMergeRequest(RefInfo? b)
    {
        if (b is null) return Task.CompletedTask;
        if (b.Gone || RemoteOf(b.Upstream) is not { } t) { ShowError("還沒推送", $"{b.Name} 還沒有對應的遠端分支，請先 Push。"); return Task.CompletedTask; }
        var name = Uri.EscapeDataString(t.Branch);
        return OpenWeb(WebBase(t.Remote) is { } u ? IsGitHub(u) ? $"{u}/pull/new/{name}" : $"{u}/-/merge_requests/new?merge_request%5Bsource_branch%5D={name}" : null);
    }
}
