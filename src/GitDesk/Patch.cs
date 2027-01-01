using System.IO;
using System.Text;

namespace GitDesk;

/// <summary>
/// 從 git 原始輸出挑出部分行，組成可以套用的 patch。全程處理位元組，Big5 或 CRLF 檔案不會被轉碼。
/// </summary>
public static class Patch
{
    /// <param name="selected">選取行在 diff 輸出裡的行號；選到 @@ 那一列等於整段。</param>
    /// <param name="reverse">要用 git apply -R 套用時為 true（取消暫存、捨棄）。</param>
    /// <returns>沒有選到任何變更時回傳 null。</returns>
    public static byte[]? Build(byte[] raw, IReadOnlySet<int> selected, bool reverse)
    {
        var lines = DiffReader.SplitLines(raw);
        int i = lines.FindIndex(l => Starts(l, "@@ "));
        if (i < 0) return null;
        var header = lines[..i];
        if (header.Count(l => Starts(l, "diff --git ")) != 1 || lines.Skip(i).Any(l => Starts(l, "diff --git ")))
            throw new GitException("這個檔案的變更類型不支援部分暫存，請改用整個檔案。");

        var body = new MemoryStream();
        bool all = true; int delta = 0;
        while (i < lines.Count && Starts(lines[i], "@@ "))
        {
            var head = Encoding.Latin1.GetString(lines[i]);
            var f = head.Split(' ', 4);
            var (oldStart, oldLeft) = DiffReader.Range(f[1]);
            var (newStart, newLeft) = DiffReader.Range(f[2]);
            bool whole = selected.Contains(i), any = false, keep = true;
            if (oldLeft == 0) oldStart++; // 統一成「第一行的行號」，寫回時再轉換
            if (newLeft == 0) newStart++;
            int oc = 0, nc = 0;
            var hunk = new MemoryStream();
            for (i++; i < lines.Count && (oldLeft > 0 || newLeft > 0 || lines[i][0] == '\\'); i++)
            {
                var l = lines[i];
                if (l[0] == '\\') { if (keep) hunk.Write(l); continue; }
                bool add = l[0] == '+', del = l[0] == '-';
                if (!add) oldLeft--;
                if (!del) newLeft--;
                keep = true;
                if (add || del)
                {
                    if (whole || selected.Contains(i)) { any = true; hunk.Write(l); if (add) nc++; else oc++; continue; }
                    all = false;
                    // 沒選到的行：套用前的內容裡有它就當成上下文，沒有就拿掉
                    if (add != reverse) { keep = false; continue; }
                    hunk.WriteByte((byte)' '); hunk.Write(l.AsSpan(1));
                }
                else hunk.Write(l);
                oc++; nc++;
            }
            if (!any) continue;
            // git 用目標位置去對齊，略過的變更會讓位置偏移，要重算，否則內容重複的檔案可能套到別處
            if (reverse) { oldStart = newStart + delta; delta += oc - nc; }
            else { newStart = oldStart + delta; delta += nc - oc; }
            body.Write(Encoding.ASCII.GetBytes($"@@ -{(oc == 0 ? oldStart - 1 : oldStart)},{oc} +{(nc == 0 ? newStart - 1 : newStart)},{nc} @@\n"));
            hunk.WriteTo(body);
        }
        if (body.Length == 0) return null;

        var result = new MemoryStream();
        foreach (var l in all ? header : Partial(header, reverse)) result.Write(l);
        body.WriteTo(result);
        return result.ToArray();
    }

    // 只取新增檔的一部分還原、或刪除檔的一部分暫存時，檔案仍然存在，標頭要改成一般修改
    static IEnumerable<byte[]> Partial(List<byte[]> header, bool reverse)
    {
        var (mode, gone, other) = reverse ? ("new file mode", "--- ", "+++ ") : ("deleted file mode", "+++ ", "--- ");
        if (!header.Any(l => Starts(l, mode))) return header;
        return header.Where(l => !Starts(l, mode) && !Starts(l, "index ")).Select(l =>
        {
            if (!Starts(l, gone)) return l;
            var name = Encoding.Latin1.GetString(header.First(x => Starts(x, other)))[4..];
            int at = name.StartsWith('"') ? 1 : 0;
            return Encoding.Latin1.GetBytes(gone + name[..at] + (reverse ? 'a' : 'b') + name[(at + 1)..]);
        });
    }

    static bool Starts(byte[] l, string s) => l.AsSpan().StartsWith(Encoding.ASCII.GetBytes(s));
}
