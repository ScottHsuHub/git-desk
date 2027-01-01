using System.Diagnostics;
using System.IO;
using GitDesk;
using Xunit;

/// <summary>每個測試用自己的暫存 repo，結束就刪掉，不碰任何真的專案。</summary>
public sealed class TempRepo : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("gitdesk-").FullName;
    public string Dir => Path.Combine(Root, "work");
    public static readonly CancellationToken None = CancellationToken.None;
    public static readonly DiffOptions Opt = new();

    public TempRepo(bool remote = false)
    {
        Directory.CreateDirectory(Dir);
        Run("init", "-q", "-b", "main");
        File.AppendAllText(Full(".git/config"), "[core]\n\tautocrlf = false\n[user]\n\tname = 測試員\n\temail = t@example.invalid\n[commit]\n\tgpgsign = false\n[credential]\n\thelper =\n");
        if (remote) { Run("init", "-q", "--bare", "-b", "main", Path.Combine(Root, "origin.git")); Run("remote", "add", "origin", Path.Combine(Root, "origin.git")); }
    }

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(Root, true);
    }

    public string Run(params string[] args) { var (code, o) = Try(args); Assert.True(code == 0, string.Join(" ", args) + "\n" + o); return o.Trim(); }
    public (int, string) Try(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = Dir, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("core.quotepath=false");
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_EDITOR"] = "true";
        using var p = Process.Start(psi)!;
        var e = p.StandardError.ReadToEndAsync(); var o = p.StandardOutput.ReadToEnd(); p.WaitForExit();
        return (p.ExitCode, p.ExitCode == 0 ? o : o + e.Result);
    }
    public string Full(string name) => Path.Combine(Dir, name);
    public void Write(string name, string text) { Directory.CreateDirectory(Path.GetDirectoryName(Full(name))!); File.WriteAllText(Full(name), text); }
    public string Read(string name) => File.ReadAllText(Full(name));
    public string Commit(string msg) { Run("add", "-A"); Run("commit", "-q", "-m", msg); return Run("rev-parse", "HEAD"); }
    public async Task<GitResult> Exec(params string[] args) { var r = await Git.ExecAsync(Dir, args); Assert.True(r.Code == 0, r.Text); return r; }
    public async Task Exec((string[] Args, byte[] Stdin) op) { var r = await Git.ExecAsync(Dir, op.Args, op.Stdin); Assert.True(r.Code == 0, r.Text); }
    public async Task<List<FileChange>> Files() => (await Git.StatusAsync(Dir, true, None)).Files;
    public async Task<DiffResult> Diff(FileChange f, int limit = 1000) => await DiffReader.ReadAsync(Dir, f, Opt, limit, None);
}
