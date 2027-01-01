using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace GitDesk;

/// <summary>用 Windows 內建的 winsqlite3 讀 SQLite，不用另外帶元件。</summary>
sealed class Sqlite : IDisposable
{
    const string Dll = "winsqlite3";
    [DllImport(Dll)] static extern int sqlite3_open_v2(byte[] file, out nint db, int flags, nint vfs);
    [DllImport(Dll)] static extern int sqlite3_close_v2(nint db);
    [DllImport(Dll)] static extern int sqlite3_busy_timeout(nint db, int ms);
    [DllImport(Dll)] static extern nint sqlite3_errmsg(nint db);
    [DllImport(Dll)] static extern int sqlite3_prepare_v2(nint db, byte[] sql, int len, out nint stmt, nint tail);
    [DllImport(Dll)] static extern int sqlite3_bind_text(nint stmt, int i, byte[] text, int len, nint free);
    [DllImport(Dll)] static extern int sqlite3_step(nint stmt);
    [DllImport(Dll)] static extern int sqlite3_finalize(nint stmt);
    [DllImport(Dll)] static extern int sqlite3_column_count(nint stmt);
    [DllImport(Dll)] static extern int sqlite3_column_type(nint stmt, int i);
    [DllImport(Dll)] static extern nint sqlite3_column_name(nint stmt, int i);
    [DllImport(Dll)] static extern long sqlite3_column_int64(nint stmt, int i);
    [DllImport(Dll)] static extern nint sqlite3_column_text(nint stmt, int i);
    const int Row = 100, Done = 101, Integer = 1, Null = 5, ReadOnly = 1, ReadWriteCreate = 6, Uri = 0x40;

    readonly nint _db;

    Sqlite(string name, int flags)
    {
        int code = sqlite3_open_v2(Z(name), out _db, flags, 0);
        if (code != 0) { var e = Error(); Dispose(); throw e; }
        sqlite3_busy_timeout(_db, 300);
    }

    /// <summary>只讀開啟。沒有未寫回的紀錄時連輔助檔都不建，不會在別人的資料夾留下東西。</summary>
    public static Sqlite OpenRead(string path)
    {
        bool idle = new FileInfo(path + "-wal") is not { Exists: true, Length: > 0 };
        return new(new Uri(path).AbsoluteUri + (idle ? "?immutable=1" : "?mode=ro"), ReadOnly | Uri);
    }
    internal static Sqlite Create(string path) => new(path, ReadWriteCreate);

    /// <summary>每列是「欄名 → 值」；整數是 long，其他是 string。</summary>
    public List<Dictionary<string, object?>> Query(string sql, params string[] args)
    {
        if (sqlite3_prepare_v2(_db, Z(sql), -1, out var st, 0) != 0) throw Error();
        try
        {
            for (int i = 0; i < args.Length; i++) { var b = Encoding.UTF8.GetBytes(args[i]); sqlite3_bind_text(st, i + 1, b, b.Length, -1); }
            var rows = new List<Dictionary<string, object?>>();
            int code, n = sqlite3_column_count(st);
            var names = Enumerable.Range(0, n).Select(i => Marshal.PtrToStringUTF8(sqlite3_column_name(st, i))!).ToArray();
            while ((code = sqlite3_step(st)) == Row)
            {
                var row = new Dictionary<string, object?>(n);
                for (int i = 0; i < n; i++)
                    row[names[i]] = sqlite3_column_type(st, i) switch { Null => null, Integer => sqlite3_column_int64(st, i), _ => Marshal.PtrToStringUTF8(sqlite3_column_text(st, i)) };
                rows.Add(row);
            }
            return code == Done ? rows : throw Error();
        }
        finally { _ = sqlite3_finalize(st); }
    }

    static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");
    IOException Error() => new("SQLite：" + Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)));
    public void Dispose() => _ = sqlite3_close_v2(_db);
}
