using System.IO;
using System.Text;

namespace GitDesk;

public enum LineKind { Context, Added, Removed, Hunk, Meta }

/// <summary>Raw 是這一行在 git 輸出裡的行號，部分暫存時用來對回原始位元組。</summary>
public sealed record DiffLine(LineKind Kind, int? OldNo, int? NewNo, string Text, int Raw)
{
    public override string ToString() => Text;
}

public sealed record DiffResult(List<DiffLine> Lines, bool Truncated);

/// <summary>邊讀邊解析 diff，到上限就停掉 git，記憶體與時間都不隨檔案大小成長。</summary>
public static class DiffReader
{
    public const int FirstLimit = 5_000;
    public const string Binary = "二進位檔案，無法預覽內容。";
    const int MaxLineBytes = 6_000;       // 壓縮過的 js 可能一行好幾 MB
    const long BytesPerLineBudget = 1_000; // 5,000 行時最多讀約 5 MB

    static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly Encoding Big5;

    static DiffReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Big5 = Encoding.GetEncoding(950);
    }

    public static Task<DiffResult> ReadAsync(string repo, FileChange file, DiffOptions options, int maxLines, CancellationToken ct) => Task.Run(async () =>
    {
        ct.ThrowIfCancellationRequested();
        using var p = Git.Start(repo, Git.DiffArgs(file, options));
        using var reg = ct.Register(() => Git.Kill(p));
        var err = p.StandardError.ReadToEndAsync();
        var result = Parse(p.StandardOutput.BaseStream, maxLines, ct);
        if (result.Truncated) Git.Kill(p);
        await p.WaitForExitAsync();
        ct.ThrowIfCancellationRequested();
        // --no-index 有差異時結束碼是 1，屬正常
        if (!result.Truncated && p.ExitCode != 0 && !(file.Area == Area.Untracked && p.ExitCode == 1))
            throw new GitException((await err).Trim());
        return result;
    }, ct);

    public static DiffResult Parse(Stream s, int maxLines, CancellationToken ct = default)
    {
        var parser = new Parser();
        var buf = new byte[65536];
        var line = new MemoryStream();
        long total = 0, dropped = 0, maxBytes = maxLines * BytesPerLineBudget;
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            int start = 0;
            while (start < n)
            {
                int nl = Array.IndexOf(buf, (byte)'\n', start, n - start);
                int end = nl < 0 ? n : nl;
                int take = (int)Math.Min(end - start, MaxLineBytes - line.Length);
                line.Write(buf, start, take);
                dropped += end - start - take;
                if (nl >= 0)
                {
                    if (parser.Lines.Count >= maxLines) return new(parser.Lines, true);
                    parser.Add(Decode(line, dropped));
                    line.SetLength(0); dropped = 0;
                }
                start = end + 1;
            }
            if ((total += n) > maxBytes)
            {
                if (line.Length > 0) parser.Add(Decode(line, dropped));
                return new(parser.Lines, true);
            }
        }
        if (line.Length > 0)
        {
            if (parser.Lines.Count >= maxLines) return new(parser.Lines, true);
            parser.Add(Decode(line, dropped));
        }
        return new(parser.Lines, false);
    }

    /// <summary>逐行判斷編碼：先試 UTF-8，不合法就當 Big5（舊系統的檔案）。</summary>
    static string Decode(MemoryStream ms, long dropped)
    {
        var b = ms.GetBuffer(); int len = (int)ms.Length;
        if (dropped == 0 && len > 0 && b[len - 1] == '\r') len--;
        string text;
        try
        {
            int l = len;
            if (dropped > 0) // 截斷處可能切在一個字中間
            {
                int i = len - 1, back = 0;
                while (i > 0 && back < 3 && (b[i] & 0xC0) == 0x80) { i--; back++; }
                if (b[i] >= 0xC0) l = i;
            }
            text = Utf8.GetString(b, 0, l);
        }
        catch (DecoderFallbackException) { text = Big5.GetString(b, 0, len); }
        return dropped > 0 ? $"{text} …（這一行太長，後面 {dropped:N0} bytes 未顯示）" : text;
    }

    public static string DecodeLine(ReadOnlySpan<byte> b)
    {
        bool cut = b.Length > MaxLineBytes;
        var ms = new MemoryStream(); ms.Write(cut ? b[..MaxLineBytes] : b);
        return Decode(ms, cut ? b.Length - MaxLineBytes : 0);
    }

    /// <summary>切成行，保留每行原本的換行字元。</summary>
    public static List<byte[]> SplitLines(byte[] raw)
    {
        var list = new List<byte[]>();
        for (int s = 0, e; s < raw.Length; s = e)
        {
            int nl = Array.IndexOf(raw, (byte)'\n', s);
            e = nl < 0 ? raw.Length : nl + 1;
            list.Add(raw[s..e]);
        }
        return list;
    }

    public static (int Start, int Count) Range(string s)
    {
        var p = s[1..].Split(',');
        return (int.Parse(p[0]), p.Length > 1 ? int.Parse(p[1]) : 1);
    }

    sealed class Parser
    {
        public readonly List<DiffLine> Lines = [];
        int _old, _new, _oldLeft, _newLeft, _raw = -1;

        // 用 hunk 標頭的行數判斷內容結束，內容本身是 "--- " 開頭也不會誤判。
        public void Add(string t)
        {
            _raw++;
            if (_oldLeft > 0 || _newLeft > 0)
            {
                char c = t.Length > 0 ? t[0] : ' ';
                var body = t.Length > 0 ? t[1..] : "";
                switch (c)
                {
                    case '+': Lines.Add(new(LineKind.Added, null, _new++, body, _raw)); _newLeft--; return;
                    case '-': Lines.Add(new(LineKind.Removed, _old++, null, body, _raw)); _oldLeft--; return;
                    case '\\': Lines.Add(new(LineKind.Meta, null, null, "（檔尾沒有換行）", _raw)); return;
                    default: Lines.Add(new(LineKind.Context, _old++, _new++, body, _raw)); _oldLeft--; _newLeft--; return;
                }
            }
            if (t.StartsWith("@@ "))
            {
                var p = t.Split(' ', 4);
                (_old, _oldLeft) = Range(p[1]); (_new, _newLeft) = Range(p[2]);
                Lines.Add(new(LineKind.Hunk, null, null, t, _raw));
            }
            else if (t.StartsWith('\\')) Lines.Add(new(LineKind.Meta, null, null, "（檔尾沒有換行）", _raw));
            else if (t.StartsWith("Binary files ")) Lines.Add(new(LineKind.Meta, null, null, Binary, _raw));
            else if (t.StartsWith("old mode") || t.StartsWith("new mode") || t.StartsWith("rename ") || t.StartsWith("copy "))
                Lines.Add(new(LineKind.Meta, null, null, t, _raw));
        }

            }
}
