namespace GitDesk;

public enum RefKind { Head, Local, Remote, Tag }
public sealed record RefLabel(RefKind Kind, string Name, bool Current = false)
{
    public string Full => Kind switch { RefKind.Local => "refs/heads/", RefKind.Remote => "refs/remotes/", RefKind.Tag => "refs/tags/", _ => "" } + Name;
}

/// <summary>圖上的一段線。Half：0 整列直線、1 上半（進入節點）、2 下半（離開節點）。</summary>
public readonly record struct GraphLine(int From, int To, int Color, int Half);
public sealed record GraphRow(int Column, int Color, int Width, GraphLine[] Lines);

/// <summary>Hash 為 null 代表「未提交的變更」。</summary>
public sealed class CommitRow
{
    public string? Hash { get; init; }
    public string[] Parents { get; init; } = [];
    public string Author { get; init; } = "";
    public string Email { get; init; } = "";
    public DateTime Date { get; init; }
    public string Subject { get; init; } = "";
    public RefLabel[] Refs { get; set; } = [];
    public GraphRow? Graph { get; set; }
    public string DateText => Hash is null ? "" : Date.ToString("yyyy-MM-dd HH:mm");
    public string ShortHash => Hash?[..8] ?? "";
    public override string ToString() => Hash is null ? Subject : $"{Subject} {Author} {DateText} {ShortHash} {string.Join(" ", Refs.Select(r => r.Name))}";
}

public enum LogScope { All, Local, Current }
public enum SearchKind { Message, Author, Path, Content, Hash }
public sealed record LogQuery(LogScope Scope = LogScope.All, bool Topo = false, SearchKind Kind = SearchKind.Message, string Search = "", bool Reflog = false, string Only = "", string Hidden = "")
{
    public bool HasGraph => Search == "" && !Reflog;
}

/// <summary>
/// 分支圖排線：每條「軌道」記著它在等哪個 commit。分支線會保留自己的軌道直到真正的分岔點才併回，
/// 所以結果只和前面的列有關，往下載入更多時不必重算。
/// </summary>
public sealed class GraphBuilder
{
    public const int Pending = -1; // 未提交變更的顏色
    readonly List<(string Want, int Color)?> _lanes = [];
    int _next;

    public GraphRow Add(string? hash, string[] parents)
    {
        var id = hash ?? "";
        var lines = new List<GraphLine>();
        int col = _lanes.FindIndex(l => l?.Want == id);
        int color = col >= 0 ? _lanes[col]!.Value.Color : Pending;
        // 未提交那條虛線的終點就是 HEAD，HEAD 自己要有正式的顏色
        if (hash is not null && color == Pending)
            color = _lanes.FirstOrDefault(l => l?.Want == id && l.Value.Color != Pending)?.Color ?? _next++;
        if (col < 0) col = Free();

        for (int i = 0; i < _lanes.Count; i++)
        {
            if (_lanes[i] is not { } lane) continue;
            if (lane.Want == id) { lines.Add(new(i, col, lane.Color, 1)); _lanes[i] = null; }
            else lines.Add(new(i, i, lane.Color, 0));
        }
        for (int k = 0; k < parents.Length; k++)
        {
            int j = k == 0 ? -1 : _lanes.FindIndex(l => l?.Want == parents[k]);
            if (j < 0)
            {
                j = k == 0 ? col : Free();
                Set(j, (parents[k], k == 0 ? color : _next++));
            }
            lines.Add(new(col, j, k == 0 ? color : _lanes[j]!.Value.Color, 2));
        }
        while (_lanes.Count > 0 && _lanes[^1] is null) _lanes.RemoveAt(_lanes.Count - 1);
        int width = Math.Max(col, lines.Count == 0 ? 0 : lines.Max(l => Math.Max(l.From, l.To))) + 1;
        return new(col, color, width, [.. lines]);
    }

    int Free() => _lanes.FindIndex(l => l is null) is >= 0 and var i ? i : _lanes.Count;
    void Set(int i, (string, int) lane) { if (i == _lanes.Count) _lanes.Add(lane); else _lanes[i] = lane; }
}

public sealed record RefInfo(string Full, string Commit, string Upstream, int Ahead, int Behind, bool Gone, bool Current)
{
    public RefKind Kind => Full.StartsWith("refs/heads/") ? RefKind.Local : Full.StartsWith("refs/remotes/") ? RefKind.Remote : RefKind.Tag;
    public string Name => Full[(Kind switch { RefKind.Local => 11, RefKind.Remote => 13, _ => 10 })..];
}
public sealed record StashInfo(string Name, string Commit, DateTime Date, string Message);
public sealed record RemoteInfo(string Name, string Url);
public sealed record WorktreeInfo(string Path, string Branch);
public sealed record SubmoduleInfo(string Path, bool Initialized);
public enum RepoState { None, Merge, Rebase, CherryPick, Revert, ApplyPatch }
public sealed record Snapshot(RepoStatus Status, List<RefInfo> Refs, List<StashInfo> Stashes, List<RemoteInfo> Remotes,
    List<WorktreeInfo> Worktrees, List<SubmoduleInfo> Submodules, RepoState State, string GitDir, string Signature);

public sealed record BlameLine(string Hash, string Author, DateTime Date, string Summary, int No, string Text)
{
    public string Info => $"{Hash[..8]}  {Date:yyyy-MM-dd}  {Author}";
    public override string ToString() => $"{No} {Info} {Text}";
}

public static partial class Git
{
    const string LogFormat = "%H%x1f%P%x1f%an%x1f%ae%x1f%at%x1f%D%x1f%s";

    public static async Task<List<CommitRow>> LogAsync(string repo, LogQuery q, int skip, int count, CancellationToken ct)
    {
        List<string> a = ["log", "-z", "--encoding=UTF-8", "--no-show-signature", "--decorate=full", $"--skip={skip}", $"-{count}"];
        if (q.Reflog) a.AddRange(["-g", $"--format=%H%x1f%P%x1f%an%x1f%ae%x1f%at%x1f%D%x1f%gs：%s", "HEAD"]);
        else
        {
            a.AddRange([$"--format={LogFormat}", q.Topo ? "--topo-order" : "--date-order"]);
            if (q.Search != "")
                a.AddRange(q.Kind switch
                {
                    SearchKind.Author => ["-i", "-F", $"--author={q.Search}"],
                    SearchKind.Content => [$"-S{q.Search}"],
                    SearchKind.Path => [],
                    _ => (string[])["-i", "-F", $"--grep={q.Search}"],
                });
            // 只看某幾條時不管範圍；分支可能已經刪掉，所以找不到的就略過
            if (q.Only != "") a.AddRange(["--ignore-missing", .. q.Only.Split('\n').Select(p => p.EndsWith("/*") ? "--glob=" + p : p)]);
            else
            {
                // origin/HEAD 只是指向預設分支的捷徑，不排除的話那條分支會藏不掉
                if (q.Hidden != "") a.AddRange([.. q.Hidden.Split('\n').Select(p => "--exclude=" + p), "--exclude=refs/remotes/*/HEAD"]);
                a.AddRange(q.Scope switch
                {
                    LogScope.All => ["--exclude=refs/stash", "--all"],
                    LogScope.Local => ["--glob=refs/heads/*", "HEAD"],
                    _ => (string[])["HEAD"],
                });
            }
            if (q.Kind == SearchKind.Path && q.Search != "") a.AddRange(["--", q.Search]);
        }
        try
        {
            var rows = ParseLog(await RunAsync(repo, ct, [.. a]));
            if (q.Hidden == "" || q.Only != "") return rows;
            var hidden = q.Hidden.Split('\n');
            foreach (var c in rows) if (c.Refs.Length > 0) c.Refs = c.Refs.Where(r => r.Current || !hidden.Any(p => RefFilterList.Match(p, r.Full))).ToArray();
            return rows;
        }
        catch (GitException) when (q.Scope != LogScope.All || q.Reflog)
        {
            if (await TryAsync(repo, ct, "rev-parse", "--verify", "-q", "HEAD") is null) return []; // 還沒有任何 commit
            throw;
        }
    }

    static List<CommitRow> ParseLog(string text) => text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(ParseCommit).ToList();

    static CommitRow ParseCommit(string record)
    {
        var f = record.Split('\x1f', 7);
        return new()
        {
            Hash = f[0], Parents = f[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), Author = f[2], Email = f[3],
            Date = DateTimeOffset.FromUnixTimeSeconds(long.Parse(f[4])).LocalDateTime, Refs = ParseRefs(f[5]), Subject = f[6],
        };
    }

    public static RefLabel[] ParseRefs(string d) => d.Split(", ", StringSplitOptions.RemoveEmptyEntries).Select(r =>
    {
        bool current = r.StartsWith("HEAD -> ");
        if (current) r = r[8..];
        if (r.StartsWith("tag: ")) r = r[5..];
        return r.StartsWith("refs/heads/") ? new RefLabel(RefKind.Local, r[11..], current)
            : r.StartsWith("refs/remotes/") ? new(RefKind.Remote, r[13..])
            : r.StartsWith("refs/tags/") ? new(RefKind.Tag, r[10..])
            : new(RefKind.Head, r, r == "HEAD");
    }).Where(r => !r.Name.EndsWith("/HEAD")).ToArray();

    /// <summary>.git 的實際位置；worktree 和子模組的 .git 是一個指路的檔案。</summary>
    public static (string Dir, string Common) DirOf(string repo)
    {
        var dir = System.IO.Path.Combine(repo, ".git");
        if (System.IO.File.Exists(dir)) dir = System.IO.Path.GetFullPath(System.IO.Path.Combine(repo, System.IO.File.ReadAllText(dir).Trim()["gitdir:".Length..].Trim()));
        var common = System.IO.Path.Combine(dir, "commondir");
        return (dir, System.IO.File.Exists(common) ? System.IO.Path.GetFullPath(System.IO.Path.Combine(dir, System.IO.File.ReadAllText(common).Trim())) : dir);
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Stamp, List<RemoteInfo> Remotes)> RemoteCache = new(StringComparer.OrdinalIgnoreCase);

    static async Task<List<RemoteInfo>> RemotesAsync(string repo, string common, CancellationToken ct)
    {
        var stamp = System.IO.File.GetLastWriteTimeUtc(System.IO.Path.Combine(common, "config"));
        if (RemoteCache.TryGetValue(common, out var c) && c.Stamp == stamp) return c.Remotes;
        var list = (await TryAsync(repo, ct, "config", "-z", "--get-regexp", @"^remote\..*\.url$") ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\n', 2))
            .Select(f => new RemoteInfo(f[0]["remote.".Length..^".url".Length], f[1])).DistinctBy(r => r.Name).ToList();
        RemoteCache[common] = (stamp, list);
        return list;
    }

    /// <summary>一次讀完畫面需要的 repo 狀態。啟動 git 程序是最花時間的部分，所以先看檔案，用不到的指令就不跑。</summary>
    public static async Task<Snapshot> SnapshotAsync(string repo, CancellationToken ct)
    {
        var (gitDir, common) = DirOf(repo);
        bool In(string n) => System.IO.Path.Exists(System.IO.Path.Combine(common, n));
        var status = RunAsync(repo, ct, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all");
        var refs = RunAsync(repo, ct, "for-each-ref", "--sort=refname",
            "--format=%(refname)%1f%(objectname)%1f%(*objectname)%1f%(upstream)%1f%(upstream:track,nobracket)%1f%(HEAD)%1f%(symref)",
            "refs/heads", "refs/remotes", "refs/tags");
        var stash = !In("logs/refs/stash") && !In("reftable") ? Task.FromResult("") : RunAsync(repo, ct, "stash", "list", "-z", "--format=%gd%x1f%H%x1f%at%x1f%gs");
        var remotes = RemotesAsync(repo, common, ct);
        var trees = !In("worktrees") ? Task.FromResult("") : RunAsync(repo, ct, "worktree", "list", "--porcelain", "-z");
        var subs = System.IO.File.Exists(System.IO.Path.Combine(repo, ".gitmodules")) ? TryAsync(repo, ct, "submodule", "status") : Task.FromResult<string?>("");
        await Task.WhenAll((Task[])[status, refs, stash, remotes, trees, subs]);

        var refList = refs.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\x1f')).Where(f => f[6].Trim() == "")
            .Select(f => new RefInfo(f[0], f[2] != "" ? f[2] : f[1], f[3], Track(f[4], "ahead "), Track(f[4], "behind "), f[4] == "gone", f[5] == "*")).ToList();
        var stashes = stash.Result.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\x1f', 4))
            .Select(f => new StashInfo(f[0], f[1], DateTimeOffset.FromUnixTimeSeconds(long.Parse(f[2])).LocalDateTime, f[3])).ToList();
        var state = StateOf(gitDir);
        var treeList = ParseWorktrees(trees.Result);
        if (treeList.Count == 0) treeList.Add(new(repo, ""));
        return new(ParseStatus(status.Result), refList, stashes, remotes.Result, treeList,
            (subs.Result ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => new SubmoduleInfo(SubPath(l), l[0] != '-')).ToList(),
            state, gitDir, string.Join("\x1e", status.Result, refs.Result, stash.Result, trees.Result, state));

        static int Track(string t, string key) => t.IndexOf(key) is >= 0 and var i ? int.Parse(t[(i + key.Length)..].Split(',')[0]) : 0;
        static string SubPath(string l) { var s = l[1..]; s = s[(s.IndexOf(' ') + 1)..]; return s.EndsWith(')') && s.LastIndexOf(" (") is > 0 and var i ? s[..i] : s; }
    }

    static List<WorktreeInfo> ParseWorktrees(string text) => text.Split("\0\0", StringSplitOptions.RemoveEmptyEntries).Select(b =>
    {
        var l = b.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return new WorktreeInfo(l[0]["worktree ".Length..].Replace('/', '\\'), l.FirstOrDefault(x => x.StartsWith("branch "))?["branch refs/heads/".Length..] ?? "（無分支）");
    }).ToList();

    public static RepoState StateOf(string gitDir)
    {
        bool Has(string n) => System.IO.Path.Exists(System.IO.Path.Combine(gitDir, n));
        return Has("rebase-merge") ? RepoState.Rebase
            : Has("rebase-apply") ? Has("rebase-apply/applying") ? RepoState.ApplyPatch : RepoState.Rebase
            : Has("MERGE_HEAD") ? RepoState.Merge : Has("CHERRY_PICK_HEAD") ? RepoState.CherryPick
            : Has("REVERT_HEAD") ? RepoState.Revert : RepoState.None;
    }

    /// <summary>單一檔案的歷史，會跟著改名往回追。</summary>
    public static async Task<List<(CommitRow Commit, FileChange File)>> FileHistoryAsync(string repo, string path, string? rev, CancellationToken ct)
    {
        var text = await RunAsync(repo, ct, ["log", "-z", "--follow", "-M", "--name-status", "--encoding=UTF-8", "--decorate=full", "--no-show-signature",
            "-1000", $"--format=%x1e{LogFormat}%x1e", .. rev is null ? Array.Empty<string>() : [rev], "--", path]);
        var parts = text.Split('\x1e');
        var list = new List<(CommitRow, FileChange)>();
        for (int i = 1; i + 1 < parts.Length; i += 2)
        {
            var c = ParseCommit(parts[i]);
            if (ParseNameStatus(parts[i + 1].Trim('\0', '\n'), c.Hash) is [var f, ..]) list.Add((c, f));
        }
        return list;
    }

    public static async Task<List<BlameLine>> BlameAsync(string repo, string path, string? rev, CancellationToken ct)
    {
        var raw = await RunBytesAsync(repo, ["blame", "--porcelain", "--encoding=UTF-8", .. rev is null ? Array.Empty<string>() : [rev], "--", path], ct);
        return await Task.Run(() =>
        {
            var info = new Dictionary<string, (string Author, DateTime Date, string Summary)>();
            var list = new List<BlameLine>();
            string hash = "", author = "", summary = ""; DateTime date = default; int no = 0; bool head = true;
            foreach (var seg in DiffReader.SplitLines(raw))
            {
                var line = seg.AsSpan().TrimEnd("\r\n"u8);
                if (!line.IsEmpty && line[0] == '\t')
                {
                    if (!info.TryGetValue(hash, out var v)) info[hash] = v = (author, date, summary);
                    list.Add(new(hash, v.Author, v.Date, v.Summary, no, DiffReader.DecodeLine(line[1..])));
                    head = true; continue;
                }
                var s = System.Text.Encoding.UTF8.GetString(line);
                if (head) { var f = s.Split(' '); hash = f[0]; no = int.Parse(f[2]); head = false; }
                else if (s.StartsWith("author ")) author = hash.All(c => c == '0') ? "（未提交）" : s[7..];
                else if (s.StartsWith("author-time ")) date = DateTimeOffset.FromUnixTimeSeconds(long.Parse(s[12..])).LocalDateTime;
                else if (s.StartsWith("summary ")) summary = s[8..];
            }
            return list;
        }, ct);
    }
}
