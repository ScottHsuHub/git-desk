using System.IO;
using System.Net;
using System.Security.Cryptography;
using GitDesk;
using Xunit;

public sealed class UpdaterTests
{
    static string Json(string tag = "v1.2.3", string name = "GitDesk-Setup-1.2.3.exe", string host = "https://github.com/ScottHsuHub/git-desk/releases/download/", string? digest = null) =>
        $$"""{"tag_name":"{{tag}}","body":"內容","assets":[{"name":"other.txt"},{"name":"{{name}}","browser_download_url":"{{host}}{{tag}}/{{name}}","size":5,"digest":"{{digest ?? "sha256:" + new string('a', 64)}}"}]}""";

    [Fact]
    public void Reads_release()
    {
        var r = Updater.Parse(Json());
        Assert.Equal(new Version(1, 2, 3), r.Version); Assert.Equal(5, r.Size); Assert.Equal(new string('a', 64), r.Sha256); Assert.Equal("內容", r.Notes);
    }

    [Fact]
    public void Rejects_untrusted_release()
    {
        foreach (var bad in new[] { Json(tag: "latest"), Json(name: "Setup.exe"), Json(host: "https://github.com/someone/else/releases/download/"), Json(digest: ""), Json(digest: "md5:1234") })
            Assert.Throws<InvalidDataException>(() => Updater.Parse(bad));
    }

    [Fact]
    public async Task Keeps_only_matching_download()
    {
        var data = new byte[300_000]; Random.Shared.NextBytes(data);
        var sha = Convert.ToHexString(SHA256.HashData(data));
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var web = new HttpListener { Prefixes = { $"http://localhost:{port}/" } }; web.Start();
        _ = Task.Run(async () => { while (web.IsListening) { var c = await web.GetContextAsync(); try { await c.Response.OutputStream.WriteAsync(data); } catch (HttpListenerException) { } c.Response.Close(); } });
        // 用獨立的檔名，才分得出是不是這個測試留下的
        var file = $"GitDesk-Setup-{Guid.NewGuid():N}.exe";
        Updater.Release R(long size, string hash) => new(new(9, 0, 0), "", file, $"http://localhost:{port}/x", size, hash);
        string[] Left() => Directory.GetDirectories(Path.GetTempPath(), "GitDesk-update-*").SelectMany(d => Directory.GetFiles(d, file)).ToArray();

        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.DownloadAsync(R(data.Length, new string('0', 64)), null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.DownloadAsync(R(data.Length - 1, sha), null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Updater.DownloadAsync(R(data.Length + 1, sha), null, default));
        Assert.Empty(Left());
        var ok = await Updater.DownloadAsync(R(data.Length, sha), null, default);
        Assert.Equal(data, File.ReadAllBytes(ok));
        File.Delete(ok); Directory.Delete(Path.GetDirectoryName(ok)!);
    }
}
