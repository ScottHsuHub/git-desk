using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GitDesk;

public enum Area { Commit, Staged, Unstaged, Untracked, Conflict }

/// <summary>Rev／Base 只用在 Area.Commit：Base 為 null 時和第一個父節點比較。</summary>
public sealed record FileChange(char Status, string Path, string? OldPath, Area Area, string? Rev = null, string? Base = null)
{
    public string Name => Path[(Path.TrimEnd('/').LastIndexOf('/') + 1)..];
    public string Folder => Path.TrimEnd('/').LastIndexOf('/') is > 0 and var i ? Path[..i] : "";
    public string AreaText => Area switch
    {
        Area.Staged => "已暫存", Area.Unstaged => "未暫存", Area.Untracked => "未追蹤", Area.Conflict => "衝突", _ => ""
    };
    public string Tip => OldPath is null ? Path : $"{OldPath} → {Path}";
    public bool SameFile(FileChange? o) => o is not null && o.Path == Path && o.Area == Area;
    public override string ToString() => $"{Status} {Tip} {AreaText}";
}

public sealed record RepoStatus(string Branch, bool Unborn, string? Upstream, int Ahead, int Behind, List<FileChange> Files, string Head = "")
{
    public bool Detached => Branch == "(detached)";
}

public sealed record DiffOptions(bool IgnoreWhitespace = false, int Context = 3);

public sealed record GitResult(int Code, string Out, string Err)
{
    public string Text => (Out.Trim() + "\n" + Err.Trim()).Trim();
}

public sealed class GitException(string message) : Exception(message);

/// <summary>執行 git 的唯一入口。讀取用 Run*，不更新 index、不連線；會改動 repo 的一律走 ExecAsync。</summary>
public static partial class Git
{
    static readonly string Exe = FindGit(Environment.GetEnvironmentVariable("PATH") ?? "");

    /// <summary>啟動時先確認有 git，沒有就丟例外，不要等到讀專案才卡住。</summary>
    public static void EnsureFound() => _ = Exe.Length;

    // 從 PATH 找完整路徑，避免執行到目前目錄裡同名的檔案。
    internal static string FindGit(string path)
    {
        var found = path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim('"', ' ')).Where(Path.IsPathFullyQualified)
            .Select(p => Path.Combine(p, "git.exe")).FirstOrDefault(File.Exists)
            ?? throw new GitException("找不到 git.exe，請先安裝 Git for Windows。");
        // Git for Windows 的 cmd\git.exe 只是轉呼叫真正的 git，每個指令都會多開一個程序，所以直接用真正的那個
        var root = Path.GetDirectoryName(Path.GetDirectoryName(found));
        return new[] { "ucrt64", "mingw64", "clangarm64" }.Select(d => Path.Combine(root ?? "", d, "bin", "git.exe")).FirstOrDefault(File.Exists) ?? found;
    }

    public static Process Start(string repo, IEnumerable<string> args, bool write = false, IReadOnlyDictionary<string, string>? env = null)
    {
        if (!Directory.Exists(repo)) throw new GitException($"找不到資料夾：{repo}");
        var psi = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = write,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in (string[])["--no-pager", "-c", "core.quotepath=false"]) psi.ArgumentList.Add(a);
        args = args.ToList();
        // 檔名裡的 * [ ] 要照字面處理。只用在自己帶路徑的指令：這個設定會傳給子程序，會弄壞 stash 的清理步驟和使用者的 hook
        if (!write || args.FirstOrDefault() is "add" or "reset" or "restore" or "rm" or "checkout") psi.ArgumentList.Add("--literal-pathspecs");
        if (write)
        {
            foreach (var a in (string[])["-c", "i18n.commitEncoding=UTF-8"]) psi.ArgumentList.Add(a);
            psi.Environment["GIT_EDITOR"] = "true"; // 訊息都由畫面提供，不開編輯器
            psi.Environment["GIT_MERGE_AUTOEDIT"] = "no";
        }
        else
        {
            foreach (var a in (string[])["-c", "core.fsmonitor=false"]) psi.ArgumentList.Add(a);
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            psi.Environment["GIT_NO_LAZY_FETCH"] = "1";
        }
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0"; // 沒有主控台可輸入；帳密由 Git Credential Manager 處理
        psi.Environment["LC_MESSAGES"] = "C";
        if (env is not null) foreach (var (k, v) in env) psi.Environment[k] = v;
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(repo);
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    // ---- 讀取 ----
    public static Task<byte[]> RunBytesAsync(string repo, IEnumerable<string> args, CancellationToken ct, int okCode = 0) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        using var p = Start(repo, args);
        using var reg = ct.Register(() => Kill(p));
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms);
        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0 && p.ExitCode != okCode) throw new GitException((await err).Trim());
        return ms.ToArray();
    }, ct);

    public static async Task<string> RunAsync(string repo, CancellationToken ct, params string[] args) =>
        Encoding.UTF8.GetString(await RunBytesAsync(repo, args, ct));

    /// <summary>找不到就回傳 null（例如沒設定的 config、不存在的 commit）。</summary>
    public static async Task<string?> TryAsync(string repo, CancellationToken ct, params string[] args)
    {
        try { return (await RunAsync(repo, ct, args)).TrimEnd('\n', '\r'); }
        catch (GitException) { return null; }
    }

    // ---- 寫入 ----
    public static Task<GitResult> ExecAsync(string repo, IEnumerable<string> args, byte[]? stdin = null, Action<string>? progress = null,
        CancellationToken ct = default, IReadOnlyDictionary<string, string>? env = null) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        using var p = Start(repo, args, true, env);
        using var reg = ct.Register(() => Kill(p));
        var o = p.StandardOutput.ReadToEndAsync();
        var e = ReadProgress(p.StandardError, progress);
        try
        {
            if (stdin is not null) await p.StandardInput.BaseStream.WriteAsync(stdin);
            p.StandardInput.Close();
        }
        catch (IOException) { } // git 沒讀完就結束，原因會在錯誤輸出
        await p.WaitForExitAsync();
        var r = new GitResult(p.ExitCode, await o, await e);
        ct.ThrowIfCancellationRequested();
        return r;
    }, ct);

    // 進度列用 \r 覆寫同一行，只留最後一次
    static async Task<string> ReadProgress(StreamReader r, Action<string>? progress)
    {
        var all = new StringBuilder(); var line = new StringBuilder();
        var buf = new char[1024];
        for (int n; (n = await r.ReadAsync(buf)) > 0;)
            for (int i = 0; i < n; i++)
            {
                if (buf[i] is not ('\r' or '\n')) { line.Append(buf[i]); continue; }
                if (line.Length > 0) progress?.Invoke(line.ToString());
                if (buf[i] == '\n') all.Append(line).Append('\n');
                line.Clear();
            }
        return all.Append(line).ToString();
    }

    public static byte[] PathList(IEnumerable<string> paths) => Encoding.UTF8.GetBytes(string.Join('\0', paths));
    public static readonly string[] FromStdin = ["--pathspec-from-file=-", "--pathspec-file-nul"];

    /// <summary>遮掉網址裡的帳號密碼或 token，顯示與紀錄前都要經過這裡。</summary>
    public static string Redact(string s) => UserInfo().Replace(s, "$1***@");
    [GeneratedRegex(@"(://)[^/@\s]+@")] private static partial Regex UserInfo();

    /// <summary>遠端網址轉成瀏覽器可開的網址，不含帳密；轉不出來回傳 null。</summary>
    public static string? WebUrl(string remote)
    {
        var scp = Regex.Match(remote, @"^(?:[^@/\s]+@)?([^:/\s]{2,}):(?!//)(.+)$");
        string url;
        if (scp.Success) url = $"https://{scp.Groups[1].Value}/{scp.Groups[2].Value.TrimStart('/')}";
        else if (Uri.TryCreate(remote, UriKind.Absolute, out var u))
        {
            if (u.Scheme == "ssh") url = $"https://{u.Host}{u.AbsolutePath}";
            else if (u.Scheme is "http" or "https") url = $"{u.Scheme}://{u.Authority}{u.AbsolutePath}";
            else return null;
        }
        else return null;
        url = url.TrimEnd('/');
        return url.EndsWith(".git") ? url[..^4] : url;
    }

    // ---- 狀態與檔案 ----
    public static async Task<RepoStatus> StatusAsync(string repo, bool allUntracked, CancellationToken ct) =>
        ParseStatus(await RunAsync(repo, ct, "status", "--porcelain=v2", "--branch", "-z",
            allUntracked ? "--untracked-files=all" : "--untracked-files=normal"));

    public static RepoStatus ParseStatus(string text)
    {
        string branch = "", head = ""; string? upstream = null; bool unborn = false; int ahead = 0, behind = 0;
        var files = new List<FileChange>();
        var items = text.Split('\0');
        for (int i = 0; i < items.Length; i++)
        {
            var s = items[i];
            if (s.StartsWith("# branch.oid ")) { head = s[13..]; unborn = head == "(initial)"; }
            else if (s.StartsWith("# branch.head ")) branch = s[14..];
            else if (s.StartsWith("# branch.upstream ")) upstream = s[18..];
            else if (s.StartsWith("# branch.ab "))
            {
                var ab = s[12..].Split(' ');
                ahead = int.Parse(ab[0][1..]); behind = int.Parse(ab[1][1..]);
            }
            else if (s.StartsWith("? ")) files.Add(new('?', s[2..], null, Area.Untracked));
            else if (s.StartsWith("u ")) files.Add(new('U', s.Split(' ', 11)[10], null, Area.Conflict));
            else if (s.StartsWith("1 ") || s.StartsWith("2 "))
            {
                bool renamed = s[0] == '2';
                var path = renamed ? s.Split(' ', 10)[9] : s.Split(' ', 9)[8];
                var old = renamed ? items[++i] : null;
                if (s[2] != '.') files.Add(new(s[2], path, s[2] is 'R' or 'C' ? old : null, Area.Staged));
                if (s[3] != '.') files.Add(new(s[3], path, s[3] is 'R' or 'C' ? old : null, Area.Unstaged));
            }
        }
        return new(branch, unborn, upstream, ahead, behind, files, head);
    }

    /// <summary>只列檔名，不計算內容差異；合併 commit 和第一個父節點比較。</summary>
    public static async Task<List<FileChange>> CommitFilesAsync(string repo, string rev, CancellationToken ct, string? @base = null) =>
        ParseNameStatus(await RunAsync(repo, ct, [.. TreeArgs(@base), "-z", "-M", "--name-status", .. Revs(rev, @base)]), rev, @base);

    static string[] TreeArgs(string? @base) => @base is null
        ? ["diff-tree", "-r", "--root", "--no-commit-id", "--diff-merges=first-parent"] : ["diff-tree", "-r"];
    static string[] Revs(string rev, string? @base) => @base is null ? [rev] : [@base, rev];

    public static List<FileChange> ParseNameStatus(string text, string? rev = null, string? @base = null)
    {
        var t = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<FileChange>();
        for (int i = 0; i + 1 < t.Length;)
        {
            char st = t[i++].TrimStart('\n')[0];
            string? old = st is 'R' or 'C' ? t[i++] : null;
            list.Add(new(st, t[i++], old, Area.Commit, rev, @base));
        }
        return list;
    }

    public static string[] DiffArgs(FileChange f, DiffOptions o)
    {
        string[] opt = ["--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", $"-U{o.Context}", "-p", .. o.IgnoreWhitespace ? ["-w"] : Array.Empty<string>()];
        string[] paths = f.OldPath is null ? ["--", f.Path] : ["--", f.OldPath, f.Path];
        return f.Area switch
        {
            Area.Commit => [.. TreeArgs(f.Base), "-M", .. opt, .. Revs(f.Rev!, f.Base), .. paths],
            Area.Staged => ["diff", "--cached", "-M", .. opt, .. paths],
            Area.Untracked => ["diff", "--no-index", .. opt, "--", "/dev/null", f.Path],
            Area.Conflict => ["diff", "--ours", .. opt, .. paths],
            _ => ["diff", "-M", .. opt, .. paths],
        };
    }

    /// <summary>取差異兩邊的檔案內容（圖片預覽用），不存在的一邊是 null。</summary>
    public static async Task<(byte[]? Old, byte[]? New)> BlobsAsync(string repo, FileChange f, CancellationToken ct)
    {
        async Task<byte[]?> Blob(string spec)
        {
            try { return await RunBytesAsync(repo, ["cat-file", "blob", spec], ct); } catch (GitException) { return null; }
        }
        var old = f.OldPath ?? f.Path;
        var full = Path.Combine(repo, f.Path);
        return f.Area switch
        {
            Area.Commit => (await Blob($"{f.Base ?? f.Rev + "^"}:{old}"), await Blob($"{f.Rev}:{f.Path}")),
            Area.Staged => (await Blob($"HEAD:{old}"), await Blob($":{f.Path}")),
            _ => (f.Area == Area.Untracked ? null : await Blob($":{old}"), File.Exists(full) ? await File.ReadAllBytesAsync(full, ct) : null),
        };
    }
}
