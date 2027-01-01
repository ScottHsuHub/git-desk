using System.Diagnostics;
using System.IO;
using System.Text;
using GitDesk;
using Xunit;

public abstract class GitBase : IDisposable
{
    protected readonly TempRepo _r = new();
    protected string _dir => _r.Dir;
    protected static readonly CancellationToken None = CancellationToken.None;
    protected static readonly LogQuery Q = new();
    public void Dispose() => _r.Dispose();
    protected void Run(params string[] args) => _r.Run(args);
    protected void Write(string name, string text) => _r.Write(name, text);
    protected void Commit(string msg) => _r.Commit(msg);
    protected async Task<string> Head() => (await Git.LogAsync(_dir, Q, 0, 1, None))[0].Hash!;
}

public sealed class GitCommit : GitBase
{
    [Fact]
    public async Task Commit_lists_files_and_reads_one_diff()
    {
        Write("中文 [a].txt", "一\n二\n"); Write("b.txt", "x\n"); Commit("first");
        Write("中文 [a].txt", "一\n三\n"); File.Move(Path.Combine(_dir, "b.txt"), Path.Combine(_dir, "c.txt")); Commit("第二筆");
        var log = await Git.LogAsync(_dir, Q, 0, 10, None);
        Assert.Equal(["第二筆", "first"], log.Select(c => c.Subject));
        var files = await Git.CommitFilesAsync(_dir, log[0].Hash!, None);
        Assert.Contains(files, f => f is { Status: 'R', OldPath: "b.txt", Path: "c.txt" });
        var diff = await DiffReader.ReadAsync(_dir, files.Single(f => f.Status == 'M'), TempRepo.Opt, 100, None);
        Assert.Contains(diff.Lines, l => l is { Kind: LineKind.Removed, OldNo: 2, Text: "二" });
        Assert.Contains(diff.Lines, l => l is { Kind: LineKind.Added, NewNo: 2, Text: "三" });
        Assert.Equal(2, (await Git.CommitFilesAsync(_dir, log[1].Hash!, None)).Count); // 第一個 commit
    }
}

public sealed class GitMerge : GitBase
{
    [Fact]
    public async Task Merge_commit_shows_changes_against_first_parent()
    {
        Write("a", "1\n"); Commit("base");
        Run("checkout", "-q", "-b", "f"); Write("b", "2\n"); Commit("f");
        Run("checkout", "-q", "main"); Write("c", "3\n"); Commit("m"); Run("merge", "-q", "--no-ff", "-m", "merge", "f");
        Run("tag", "merged");
        var file = Assert.Single(await Git.CommitFilesAsync(_dir, "merged", None));
        Assert.Equal("b", file.Path);
        Assert.Contains((await DiffReader.ReadAsync(_dir, file, TempRepo.Opt, 100, None)).Lines, l => l.Kind == LineKind.Added);
    }
}

public sealed class GitWorkingTree : GitBase
{
    [Fact]
    public async Task Working_tree_separates_staged_unstaged_untracked_without_touching_index()
    {
        Write("a", "1\n"); Commit("base");
        Write("a", "2\n"); Run("add", "a"); Write("a", "3\n"); Write("new 檔.txt", "n\n");
        var index = Path.Combine(_dir, ".git", "index"); var before = File.ReadAllBytes(index);
        var st = await Git.StatusAsync(_dir, true, None);
        Assert.Equal("main", st.Branch);
        Assert.Equal([Area.Staged, Area.Unstaged, Area.Untracked], st.Files.Select(f => f.Area));
        string[] added = ["2", "3", "n"];
        for (int i = 0; i < 3; i++)
            Assert.Equal(added[i], (await DiffReader.ReadAsync(_dir, st.Files[i], TempRepo.Opt, 100, None)).Lines.Single(l => l.Kind == LineKind.Added).Text);
        Assert.Equal(before, File.ReadAllBytes(index));
    }
}

public sealed class GitConflict : GitBase
{
    [Fact]
    public async Task Conflict_is_readable()
    {
        Write("a", "1\n"); Commit("base");
        Run("checkout", "-q", "-b", "f"); Write("a", "2\n"); Commit("f");
        Run("checkout", "-q", "main"); Write("a", "3\n"); Commit("m");
        Assert.ThrowsAny<Exception>(() => Run("merge", "-q", "f"));
        var file = Assert.Single((await Git.StatusAsync(_dir, true, None)).Files);
        Assert.Equal(Area.Conflict, file.Area);
        Assert.Contains((await DiffReader.ReadAsync(_dir, file, TempRepo.Opt, 100, None)).Lines, l => l.Text.StartsWith("<<<<<<<"));
    }
}

public sealed class GitHuge : GitBase
{
    [Fact]
    public async Task Huge_file_is_truncated_then_can_load_more()
    {
        Write("big", string.Concat(Enumerable.Range(0, 20_000).Select(i => i + "\n"))); Commit("big");
        var h = await Head(); var f = (await Git.CommitFilesAsync(_dir, h, None))[0];
        var d = await DiffReader.ReadAsync(_dir, f, TempRepo.Opt, 5_000, None);
        Assert.True(d.Truncated); Assert.Equal(5_000, d.Lines.Count);
        d = await DiffReader.ReadAsync(_dir, f, TempRepo.Opt, 50_000, None);
        Assert.False(d.Truncated); Assert.Equal(20_001, d.Lines.Count);
    }
}

public sealed class GitEmpty : GitBase
{
    [Fact]
    public async Task Empty_repo_and_bad_hash()
    {
        Assert.Empty(await Git.LogAsync(_dir, Q, 0, 10, None));
        await Assert.ThrowsAsync<GitException>(() => Git.CommitFilesAsync(_dir, "nope", None));
    }
}

public sealed class GitParser : GitBase
{
    [Fact]
    public void Parser_handles_big5_long_lines_and_dash_content()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ms = new MemoryStream();
        ms.Write("diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n--- old\n+"u8);
        ms.Write(Encoding.GetEncoding(950).GetBytes("規費")); ms.Write("\n "u8);
        ms.Write(Encoding.UTF8.GetBytes(new string('字', 10_000))); ms.Write("\n"u8); ms.Position = 0;
        var l = DiffReader.Parse(ms, 100).Lines;
        Assert.Equal(4, l.Count);
        Assert.Equal((LineKind.Removed, "-- old"), (l[1].Kind, l[1].Text));
        Assert.Equal("規費", l[2].Text);
        Assert.StartsWith("字字", l[3].Text); Assert.Contains("未顯示", l[3].Text); Assert.True(l[3].Text.Length < 3000);
    }

    [Fact]
    public void Skips_git_for_windows_wrapper()
    {
        var root = Directory.CreateTempSubdirectory("gitdesk-find-").FullName;
        try
        {
            string Make(params string[] p) { var f = Path.Combine([root, .. p, "git.exe"]); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, ""); return f; }
            Assert.Throws<GitException>(() => Git.FindGit(root + ";relative"));
            var wrapper = Make("Git", "cmd");
            Assert.Equal(wrapper, Git.FindGit($"{root};\"{Path.GetDirectoryName(wrapper)}\""));
            var real = Make("Git", "mingw64", "bin");
            Assert.Equal(real, Git.FindGit(Path.GetDirectoryName(wrapper)!));
        }
        finally { Directory.Delete(root, true); }
    }
}
