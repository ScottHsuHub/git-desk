using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace GitDesk;

/// <summary>從 GitHub Release 查新版、下載並核對雜湊，再交給安裝檔更新。</summary>
static class Updater
{
    public sealed record Release(Version Version, string Notes, string File, string Url, long Size, string Sha256);

    const string Repo = "ScottHsuHub/git-desk", TempPrefix = "GitDesk-update-";
    public const string Page = $"https://github.com/{Repo}/releases/latest";

    public static Version Current { get; } = Short(typeof(Updater).Assembly.GetName().Version!);

    /// <summary>安裝位置；不是用安裝檔裝的（例如從原始碼執行）就是 null。</summary>
    public static string? InstallDir { get; } =
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) is { } d && File.Exists(Path.Combine(d, "unins000.exe")) ? d : null;

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15), DefaultRequestHeaders = { { "User-Agent", "GitDesk" } } };

    /// <summary>查最新版；測試會換掉。還沒有任何 Release 時回傳 null。</summary>
    internal static Func<CancellationToken, Task<Release?>> Latest = async ct =>
    {
        using var r = await Http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", ct);
        return r.StatusCode == HttpStatusCode.NotFound ? null : Parse(await r.EnsureSuccessStatusCode().Content.ReadAsStringAsync(ct));
    };

    static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>只接受這個 repo 自己的安裝檔，而且一定要有雜湊可以核對。</summary>
    internal static Release Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v'), out var v)) throw new InvalidDataException($"看不懂的版本號：{tag}");
        v = Short(v);
        var file = $"GitDesk-Setup-{v}.exe";
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != file) continue;
            var url = a.GetProperty("browser_download_url").GetString() ?? "";
            var digest = a.TryGetProperty("digest", out var g) ? g.GetString() ?? "" : "";
            if (!url.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.Ordinal)) throw new InvalidDataException("安裝檔的網址不是這個專案的");
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 7 + 64) throw new InvalidDataException("安裝檔沒有可以核對的雜湊");
            return new(v, root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "", file, url, a.GetProperty("size").GetInt64(), digest[7..]);
        }
        throw new InvalidDataException($"{tag} 沒有附上 {file}");
    }

    /// <summary>下載到暫存資料夾，大小和雜湊都相符才回傳路徑，否則刪掉。</summary>
    public static async Task<string> DownloadAsync(Release r, IProgress<int>? progress, CancellationToken ct)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory(TempPrefix).FullName, r.File);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            using (var res = (await Http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead, ct)).EnsureSuccessStatusCode())
            await using (var from = await res.Content.ReadAsStreamAsync(ct))
            await using (var to = File.Create(path))
            {
                var buf = new byte[1 << 17];
                for (int n, last = -1; (n = await from.ReadAsync(buf, ct)) > 0;)
                {
                    if ((done += n) > r.Size) break; // 比公告的大就不用再下載了
                    hash.AppendData(buf, 0, n);
                    await to.WriteAsync(buf.AsMemory(0, n), ct);
                    int p = (int)(done * 100 / r.Size);
                    if (p != last) progress?.Report(last = p);
                }
            }
            if (done != r.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下載的檔案和 GitHub 上公告的不一致，已經刪除。");
            return path;
        }
        catch { Remove(Path.GetDirectoryName(path)!); throw; }
    }

    /// <summary>啟動安裝檔，裝在原本的位置，裝完重新開啟。呼叫後程式要馬上關閉。</summary>
    public static void Install(string setup, string dir) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup) { ArgumentList = { "/SILENT", "/NORESTART", "/RELAUNCH=1", $"/DIR={dir}" } })!.Dispose();

    /// <summary>清掉上次更新留下的安裝檔；還在使用中的下次再清。</summary>
    public static void CleanUp()
    {
        foreach (var d in Directory.EnumerateDirectories(Path.GetTempPath(), TempPrefix + "*")) Remove(d);
    }
    static void Remove(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "GitDesk-Setup-*.exe")) File.Delete(f);
            Directory.Delete(dir); // 只刪空資料夾
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
