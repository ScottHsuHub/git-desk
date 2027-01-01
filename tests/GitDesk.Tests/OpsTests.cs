using System.IO;
using System.Text;
using GitDesk;
using Xunit;

public abstract class PatchBase : IDisposable
{
    protected readonly TempRepo _r = new();
    public void Dispose() => _r.Dispose();

    protected async Task Apply(FileChange f, bool index, bool reverse, Func<DiffLine, bool> pick)
    {
        var raw = await Git.RunBytesAsync(_r.Dir, Git.DiffArgs(f, TempRepo.Opt), TempRepo.None);
        var sel = (await _r.Diff(f)).Lines.Where(pick).Select(l => l.Raw).ToHashSet();
        var patch = Patch.Build(raw, sel, reverse)!;
        var r = await Git.ExecAsync(_r.Dir, Ops.ApplyPatch(index, reverse), patch);
        Assert.True(r.Code == 0, r.Text + "\n" + Encoding.UTF8.GetString(patch));
    }
    protected async Task<FileChange> File(Area a) => (await _r.Files()).Single(f => f.Area == a);
    protected string Index(string path = "a") => _r.Run("show", ":" + path).ReplaceLineEndings("\n");
}

public sealed class PatchLines : PatchBase
{
    [Fact]
    public async Task Stage_unstage_discard_single_lines()
    {
        _r.Write("a", "1\n2\n3\n4\n"); _r.Commit("base");
        _r.Write("a", "1\nX\n3\nY\n4\n");
        await Apply(await File(Area.Unstaged), true, false, l => l is { Kind: LineKind.Added, Text: "Y" });
        Assert.Equal("1\n2\n3\nY\n4", Index());
        await Apply(await File(Area.Unstaged), false, true, l => l.Text is "2" or "X"); // 捨棄 2→X
        Assert.Equal("1\n2\n3\nY\n4\n", _r.Read("a"));
        await Apply(await File(Area.Staged), true, true, l => l.Text == "Y" && l.Kind == LineKind.Added);
        Assert.Equal("1\n2\n3\n4", Index());
        Assert.Equal("1\n2\n3\nY\n4\n", _r.Read("a"));
    }
}

public sealed class PatchRepeated : PatchBase
{
    [Fact]
    public async Task Repeated_content_lands_on_the_right_hunk()
    {
        // 每一段長得都一樣，位置算錯就會套到別段
        var block = "{\n  a\n  b\n  c\n  d\n  e\n  f\n  g\n}\n";
        string Make(Func<int, string> ins) => string.Concat(Enumerable.Range(0, 12).Select(i => ins(i) + block));
        _r.Write("a", Make(_ => "")); _r.Commit("base");
        _r.Write("a", Make(i => i % 2 == 0 ? $"new\nnew\nnew\nnew\nnew\nnew\nnew\nnew\nnew\n" : ""));
        var d = await _r.Diff(await File(Area.Unstaged));
        var heads = d.Lines.Where(l => l.Kind == LineKind.Hunk).ToList();
        Assert.True(heads.Count >= 5);
        await Apply(await File(Area.Unstaged), true, false, l => l.Raw == heads[3].Raw); // 只選第 4 段
        Assert.Equal(Make(i => i == 6 ? "new\nnew\nnew\nnew\nnew\nnew\nnew\nnew\nnew\n" : "").TrimEnd(), Index());
        await Apply(await File(Area.Unstaged), false, true, l => l.Raw == (l.Kind == LineKind.Hunk ? heads[1].Raw : -1)); // 捨棄第 2 段
        Assert.DoesNotContain("new", string.Join("\n", _r.Read("a").Split('\n').Skip(9 + 9).Take(18)));
    }
}

public sealed class PatchEncoding : PatchBase
{
    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task Big5_and_crlf_bytes_survive(string autocrlf)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var big5 = Encoding.GetEncoding(950);
        _r.Run("config", "core.autocrlf", autocrlf);
        void W(string t) => System.IO.File.WriteAllBytes(_r.Full("a"), big5.GetBytes(t));
        W("許功蓋\r\n二\r\n三\r\n"); _r.Commit("base");
        W("許功蓋\r\n規費\r\n三\r\n四\r\n");
        await Apply(await File(Area.Unstaged), true, false, l => l.Text == "四");
        await Apply(await File(Area.Unstaged), false, true, l => l.Text is "二" or "規費");
        Assert.Equal("許功蓋\r\n二\r\n三\r\n四\r\n", big5.GetString(System.IO.File.ReadAllBytes(_r.Full("a"))));
        Assert.Equal(Area.Staged, Assert.Single(await _r.Files()).Area);
    }
}

public sealed class PatchPartialFiles : PatchBase
{
    [Fact]
    public async Task Partial_new_and_deleted_files()
    {
        _r.Write("del 檔", "1\n2\n3\n"); _r.Commit("base");
        _r.Write("new 檔", "a\nb\nc"); _r.Run("add", "-A");
        await Apply(await File(Area.Staged), true, true, l => l.Text == "b");
        Assert.Equal("a\nc", Index("new 檔"));
        _r.Run("add", "-A"); _r.Run("commit", "-qm", "x");
        System.IO.File.Delete(_r.Full("del 檔"));
        await Apply(await File(Area.Unstaged), true, false, l => l.Text == "2");
        Assert.Equal("1\n3", Index("del 檔"));
    }
}

public sealed class PatchNothing : PatchBase
{
    [Fact]
    public void Nothing_selected_returns_null() =>
        Assert.Null(Patch.Build("diff --git a/a b/a\n--- a/a\n+++ b/a\n@@ -1 +1 @@\n-1\n+2\n"u8.ToArray(), new HashSet<int>(), false));
}

public abstract class OpsBase : IDisposable
{
    protected readonly TempRepo _r = new(true);
    public void Dispose() => _r.Dispose();
    protected Task<Snapshot> Snap() => Git.SnapshotAsync(_r.Dir, TempRepo.None);

    protected void MakeConflict()
    {
        _r.Write("a", "1\n"); _r.Write("b", "1\n"); _r.Commit("base");
        _r.Run("switch", "-qc", "f"); _r.Write("a", "2\n"); File.Delete(_r.Full("b")); _r.Commit("f");
        _r.Run("switch", "-q", "main"); _r.Write("a", "3\n"); _r.Write("b", "9\n"); _r.Write("c", "c\n"); _r.Commit("m");
        Assert.NotEqual(0, _r.Try("merge", "-q", "f").Item1);
    }
}

public sealed class OpsMerge : OpsBase
{
    [Fact]
    public async Task Merge_state_survives_unstage_and_sides_can_be_taken()
    {
        MakeConflict();
        _r.Write("d", "d\n"); _r.Run("add", "d");
        await _r.Exec(Ops.Unstage((await _r.Files()).Where(f => f.Area == Area.Staged)));
        Assert.Equal(RepoState.Merge, (await Snap()).State);
        Assert.True(Ops.HasConflictMarkers(_r.Full("a")));
        foreach (var (p, ours) in new[] { ("a", true), ("b", false) })
            foreach (var step in await Ops.TakeSideAsync(_r.Dir, p, ours)) await _r.Exec(step);
        Assert.Equal("3\n", _r.Read("a")); Assert.False(File.Exists(_r.Full("b")));
        var r = await Git.ExecAsync(_r.Dir, ["commit", "-F", "-"], Encoding.UTF8.GetBytes("#noissue 合併"));
        Assert.True(r.Code == 0, r.Text);
        var s = await Snap();
        Assert.Equal(RepoState.None, s.State);
        Assert.Equal("#noissue 合併", (await Git.LogAsync(_r.Dir, new(), 0, 1, TempRepo.None))[0].Subject);
    }
}

public sealed class OpsNames : OpsBase
{
    [Fact]
    public async Task Stage_restore_with_odd_names_and_rename()
    {
        _r.Write("中 [x].txt", "1\n2\n3\n"); _r.Write("x.txt", "q\n"); _r.Commit("base");
        File.Move(_r.Full("中 [x].txt"), _r.Full("-新.txt")); _r.Write("x.txt", "w\n");
        await _r.Exec(Ops.Stage((await _r.Files()).Where(f => f.Path != "x.txt")));
        Assert.Equal('R', (await _r.Files()).Single(f => f.Area == Area.Staged).Status);
        await _r.Exec(Ops.Unstage((await _r.Files()).Where(f => f.Area == Area.Staged)));
        Assert.DoesNotContain(await _r.Files(), f => f.Area == Area.Staged);
        await _r.Exec(Ops.Restore((await _r.Files()).Where(f => f.Path == "x.txt")));
        Assert.Equal("q\n", _r.Read("x.txt"));
    }
}

public sealed class OpsSnapshot : OpsBase
{
    [Fact]
    public async Task Snapshot_reads_branches_stash_tags_remote()
    {
        _r.Write("a", "1\n"); var h = _r.Commit("base");
        await _r.Exec("push", "-q", "-u", "origin", "refs/heads/main:refs/heads/main");
        _r.Run("tag", "-a", "v1", "-m", "版本"); _r.Write("a", "2\n"); _r.Commit("second");
        _r.Write("a", "3\n"); _r.Write("new", "n"); _r.Run("stash", "push", "-q", "-u", "-m", "暫放 一下");
        _r.Run("worktree", "add", "-q", "-b", "wt", Path.Combine(_r.Root, "wt"));
        var s = await Snap();
        Assert.Equal(("main", 1, 0, "origin/main"), (s.Status.Branch, s.Status.Ahead, s.Status.Behind, s.Status.Upstream));
        var main = s.Refs.Single(r => r.Full == "refs/heads/main");
        Assert.True(main.Current); Assert.Equal(1, main.Ahead); Assert.Equal("refs/remotes/origin/main", main.Upstream);
        Assert.Equal(h, s.Refs.Single(r => r.Kind == RefKind.Tag).Commit); // 附註標籤要指到 commit
        Assert.Contains("暫放 一下", Assert.Single(s.Stashes).Message);
        Assert.Equal("a", Assert.Single(await Git.CommitFilesAsync(_r.Dir, s.Stashes[0].Commit, TempRepo.None)).Path);
        Assert.Equal("origin", Assert.Single(s.Remotes).Name);
        Assert.Equal(["main", "wt"], s.Worktrees.Select(w => w.Branch));
    }
}

public sealed class OpsRebase : OpsBase
{
    [Fact]
    public async Task Interactive_rebase_reorders_squashes_rewords_drops()
    {
        _r.Write("base", "0"); var b = _r.Commit("base");
        string C(string n) { _r.Write(n, n); return _r.Commit(n); }
        string c1 = C("one"), c2 = C("two"), c3 = C("three"), c4 = C("four");
        var (args, env) = Ops.InteractiveRebase((await Snap()).GitDir, b,
            [new(c3, RebaseAction.Reword, "#12 第三'筆\n\n內文"), new(c1, RebaseAction.Pick), new(c2, RebaseAction.Fixup), new(c4, RebaseAction.Drop)]);
        var r = await Git.ExecAsync(_r.Dir, args, env: env);
        Assert.True(r.Code == 0, r.Text);
        Assert.Equal(["one", "#12 第三'筆", "base"], (await Git.LogAsync(_r.Dir, new(), 0, 9, TempRepo.None)).Select(c => c.Subject));
        Assert.True(File.Exists(_r.Full("two"))); Assert.False(File.Exists(_r.Full("four")));
        Assert.Throws<GitException>(() => Ops.InteractiveRebase(_r.Dir, b, [new(c1, RebaseAction.Drop), new(c2, RebaseAction.Squash)]));
    }
}

public sealed class OpsHistory : OpsBase
{
    [Fact]
    public async Task Compare_history_blame_search()
    {
        _r.Write("old.txt", "一\n二\n三\n四\n"); var a = _r.Commit("first"); File.Move(_r.Full("old.txt"), _r.Full("new.txt")); _r.Commit("rename");
        _r.Write("new.txt", "一\n二\n三\n五\n"); var c = _r.Commit("#9 Fix [bug]");
        var f = Assert.Single(await Git.CommitFilesAsync(_r.Dir, c, TempRepo.None, a));
        Assert.Equal('R', f.Status);
        Assert.Contains((await _r.Diff(f)).Lines, l => l is { Kind: LineKind.Added, Text: "五" });
        var h = await Git.FileHistoryAsync(_r.Dir, "new.txt", null, TempRepo.None);
        Assert.Equal(["new.txt", "new.txt", "old.txt"], h.Select(x => x.File.Path));
        _r.Write("new.txt", "一\n二\n三\n六\n");
        var bl = await Git.BlameAsync(_r.Dir, "new.txt", null, TempRepo.None);
        Assert.Equal(["一", "二", "三", "六"], bl.Select(l => l.Text));
        Assert.Equal(("first", "（未提交）"), (bl[0].Summary, bl[3].Author));
        async Task<int> Count(SearchKind k, string s) => (await Git.LogAsync(_r.Dir, new(Kind: k, Search: s), 0, 9, TempRepo.None)).Count;
        Assert.Equal(1, await Count(SearchKind.Message, "fix [bug]"));
        Assert.Equal(3, await Count(SearchKind.Author, "測試員"));
        Assert.Equal(2, await Count(SearchKind.Path, "new.txt"));
        Assert.Equal(1, await Count(SearchKind.Content, "五"));
        Assert.Equal(3, (await Git.LogAsync(_r.Dir, new(Reflog: true), 0, 9, TempRepo.None)).Count);
    }
}

public sealed class OpsIgnore : OpsBase
{
    [Fact]
    public void Ignore_escapes_and_keeps_newlines()
    {
        File.WriteAllText(_r.Full(".gitignore"), "bin/\r\nobj");
        Ops.Ignore(_r.Dir, "dir/a[1].txt", false); Ops.Ignore(_r.Dir, "dir/x", true);
        Assert.Equal("bin/\r\nobj\r\n/dir/a\\[1].txt\r\n/dir/\r\n", _r.Read(".gitignore"));
    }
}

public sealed class OpsWeb : OpsBase
{
    [Theory]
    [InlineData("https://user:tok@git.example.com:8443/g/x.git", "https://git.example.com:8443/g/x")]
    [InlineData("git@git.example.com:g/x.git", "https://git.example.com/g/x")]
    [InlineData("ssh://git@git.example.com:2222/g/x.git", "https://git.example.com/g/x")]
    [InlineData("D:\\repo\\x.git", null)]
    public void Web_url_never_contains_credentials(string remote, string? expected)
    {
        Assert.Equal(expected, Git.WebUrl(remote));
        Assert.DoesNotContain("tok", Git.Redact(remote));
    }
}

public sealed class GraphTests
{
    [Fact]
    public void Lanes_branch_and_merge()
    {
        // M 合併 F；F 與 B 都從 A 長出來
        var g = new GraphBuilder();
        var w = g.Add(null, ["M"]); var m = g.Add("M", ["B", "F"]); var f = g.Add("F", ["A"]); var b = g.Add("B", ["A"]); var a = g.Add("A", []);
        Assert.Equal((0, GraphBuilder.Pending), (w.Column, w.Color));
        Assert.Equal((0, 0), (m.Column, m.Color));
        Assert.Contains(m.Lines, l => l is { From: 0, To: 1, Half: 2 });
        Assert.Equal(1, f.Column); Assert.NotEqual(m.Color, f.Color);
        Assert.Equal((0, m.Color), (b.Column, b.Color));
        Assert.Equal(2, a.Lines.Count(l => l.Half == 1)); // 兩條線在分岔點會合
        Assert.Equal(2, a.Width);
    }

    /// <summary>每一列底部的線，要剛好接上下一列頂部的線。</summary>
    [Fact]
    public async Task Lines_connect_between_rows_in_a_messy_repo()
    {
        using var r = new TempRepo();
        var rnd = new Random(7);
        r.Write("x", "0"); r.Commit("0");
        for (int i = 1; i < 30; i++)
        {
            if (i % 4 == 1) r.Run("switch", "-qc", "b" + i);
            r.Run("commit", "-q", "--allow-empty", "-m", "c" + i);
            if (i % 5 == 0) { var o = "b" + (rnd.Next(i / 4) * 4 + 1); if (r.Try("switch", "-q", o).Item1 == 0) r.Try("merge", "-q", "--no-ff", "-m", "m" + i, "b" + (i / 4 * 4 + 1)); }
        }
        var log = await Git.LogAsync(r.Dir, new(), 0, 1000, TempRepo.None);
        Assert.Contains(log, c => c.Parents.Length == 2);
        var g = new GraphBuilder();
        HashSet<int> bottom = [];
        foreach (var row in log.Select(c => g.Add(c.Hash, c.Parents)))
        {
            Assert.Equal(bottom.Order(), row.Lines.Where(l => l.Half != 2).Select(l => l.From).Distinct().Order());
            bottom = row.Lines.Where(l => l.Half != 1).Select(l => l.To).ToHashSet();
        }
        Assert.Empty(bottom);
    }
}
