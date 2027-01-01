using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GitDesk;

public enum AgentState { Closed, Idle, Waiting, Working }

/// <param name="Repos">這個 session 在哪些專案工作；worktree 會算到主專案。</param>
/// <param name="Stamp">內容有沒有變的依據。</param>
/// <param name="Headless">用指令問出來的，不會有視窗開著它。</param>
public sealed record AgentSession(string Tool, string Id, string Title, string Cwd, string[] Repos, string Branch, AgentState State, DateTime Updated, DateTime Started, bool Archived, string Stamp, string File = "", string Model = "", bool Headless = false);
public sealed record AgentStep(string Text, AgentState State);
public sealed record AgentTurn(string Who, string Text, DateTime? At);
/// <param name="Doing">最近一個動作。</param>
public sealed record AgentDetail(List<AgentStep> Steps, string Doing, List<AgentTurn> Talk);

/// <summary>讀 Claude Code 和 Codex 留在這台電腦的紀錄。只讀檔案，不啟動它們，也不連網。</summary>
public sealed partial class AgentScanner(string claude, string codex)
{
    const int HeadBytes = 256 << 10, DetailBytes = 4 << 20, MaxTalk = 20, MaxText = 2000, MaxLast = 20_000;

    /// <summary>程式用的那一個；測試會換成假資料夾。</summary>
    internal static AgentScanner Default { get; set; } = new(
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? Home(".claude"), Environment.GetEnvironmentVariable("CODEX_HOME") ?? Home(".codex"));
    static string Home(string n) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), n);

    readonly Lock _lock = new();
    readonly ConcurrentDictionary<string, (string Stamp, AgentSession Session)> _claude = new();
    (string Stamp, List<AgentSession> List) _codex = ("", []);

    /// <summary>讀不到的工具和原因；格式改版時會出現在這裡。</summary>
    public string Problem { get; private set; } = "";

    public List<AgentSession> Scan()
    {
        lock (_lock)
        {
            var problems = new List<string>();
            List<AgentSession> Try(string tool, Func<List<AgentSession>> f)
            {
                try { return f(); }
                catch (Exception e) when (Bad(e)) { problems.Add($"讀不到 {tool} 的紀錄：{e.Message}"); return []; }
            }
            var all = Try("Claude", ScanClaude).Concat(Try("Codex", ScanCodex))
                .OrderByDescending(s => s.State).ThenByDescending(s => s.State == AgentState.Closed ? s.Updated : s.Started).ThenBy(s => s.Id).ToList();
            Problem = string.Join("\n", problems);
            return all;
        }
    }

    public AgentDetail Read(AgentSession s)
    {
        try { return s.Tool == "Codex" ? ReadCodex(s) : s.File == "" ? new([], "", []) : ReadClaude(s.File); }
        catch (Exception e) when (Bad(e)) { return new([], "", [new("", "讀不到內容：" + e.Message, null)]); }
    }

    /// <summary>讀的是別人的內部格式，什麼欄位都可能變；讀不到就說讀不到，不能讓整個程式出錯。</summary>
    static bool Bad(Exception e) => e is not OutOfMemoryException;

    // ---- Claude ----
    List<AgentSession> ScanClaude()
    {
        var live = Live();
        var dir = new DirectoryInfo(Path.Combine(claude, "projects"));
        var files = dir.Exists ? dir.EnumerateDirectories().SelectMany(d => d.EnumerateFiles("*.jsonl")).ToList() : [];
        foreach (var gone in _claude.Keys.Except(files.Select(f => f.FullName)).ToList()) _claude.TryRemove(gone, out _);
        // 第一次要讀全部的檔尾，之後只讀有變的；一個一個讀，不跟 git 搶
        foreach (var f in files)
        {
            var stamp = $"{f.Length}/{f.LastWriteTimeUtc.Ticks}";
            if (_claude.TryGetValue(f.FullName, out var old) && old.Stamp == stamp) continue;
            try
            {
                var s = Header(f, stamp);
                // 檔尾可能已經看不到稍早工作過的專案，之前看過的要留著
                if (old.Session is not null) s = s with { Repos = [.. s.Repos.Union(old.Session.Repos, StringComparer.OrdinalIgnoreCase)] };
                _claude[f.FullName] = (stamp, s);
            }
            catch (Exception e) when (Bad(e)) { }
        }
        var list = new List<AgentSession>();
        foreach (var (_, s) in _claude.Values)
        {
            if (!live.Remove(s.Id, out var l)) { list.Add(s); continue; }
            list.Add(s with { State = l.State, Started = l.Started, Title = l.Title != "" ? l.Title : s.Title, Stamp = $"{s.Stamp}/{l.State}" });
        }
        return [.. list, .. live.Values]; // 剛開、還沒有對話紀錄的
    }

    /// <summary>正在開著的 session。程式不正常結束時檔案會留下來，所以要確認程序還在。</summary>
    Dictionary<string, AgentSession> Live()
    {
        var found = new Dictionary<string, AgentSession>();
        var dir = Path.Combine(claude, "sessions");
        if (!Directory.Exists(dir)) return found;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(ReadShared(f, int.MaxValue).Data);
                var o = doc.RootElement;
                var started = Time(Num(o, "startedAt"));
                if (Str(o, "sessionId") is not { Length: > 0 } id || !Alive((int)Num(o, "pid"), started)) continue;
                var state = Str(o, "status") switch { "busy" => AgentState.Working, "waiting" => AgentState.Waiting, _ => AgentState.Idle };
                if (found.TryGetValue(id, out var other) && other.State >= state) continue;
                var cwd = Str(o, "cwd");
                found[id] = new("Claude", id, Line(Str(o, "name")), cwd, [Root(cwd)], "", state, Time(Num(o, "updatedAt")), started, false, state.ToString());
            }
            catch (Exception e) when (Bad(e)) { } // 剛好正在寫入，下次再讀
        }
        return found;
    }

    /// <summary>程序編號會重複使用：比 session 還晚啟動的就不是它。</summary>
    static bool Alive(int pid, DateTime started)
    {
        try { using var p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime() <= started.AddSeconds(5); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    static AgentSession Header(FileInfo f, string stamp)
    {
        string title = "", auto = "", agent = "", prompt = "", branch = "", model = "";
        DateTime? last = null;
        var cwds = new List<string>();
        var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var o in Tail(f.FullName, HeadBytes))
        {
            switch (Str(o, "type"))
            {
                case "custom-title": title = Str(o, "customTitle"); break;
                case "ai-title": auto = Str(o, "aiTitle"); break;
                case "agent-name": agent = Str(o, "agentName"); break;
                case "last-prompt": prompt = Str(o, "lastPrompt"); break;
                case "user" or "assistant":
                    if (Str(o, "cwd") is { Length: > 0 } c && !cwds.Contains(c)) cwds.Add(c);
                    if (Str(o, "gitBranch") is { Length: > 0 } b) branch = b;
                    if (At(o) is { } t) last = t;
                    if (o.TryGetProperty("message", out var m) && Str(m, "model") is { Length: > 0 } md && md[0] != '<') model = md;
                    // 從上層資料夾開，但在某個專案裡改檔案或下指令，也算在那個專案
                    if (m.ValueKind == JsonValueKind.Object && m.TryGetProperty("content", out var content))
                        foreach (var p in Parts(content))
                        {
                            if (!p.TryGetProperty("input", out var input)) continue;
                            if (Str(p, "name") is "Edit" or "Write" or "MultiEdit" && Path.GetDirectoryName(Str(input, "file_path")) is { Length: > 0 } d) edited.Add(d);
                            if (Str(p, "name") is "Bash" or "PowerShell") edited.UnionWith(Folders(Str(input, "command")));
                        }
                    break;
            }
        }
        // 對話中會切換資料夾，資料夾名稱記的是一開始開啟的位置
        var cwd = cwds.Select(c => Origin(c, f.Directory!.Name)).FirstOrDefault(c => c is not null) ?? cwds.FirstOrDefault() ?? "";
        var name = new[] { title, auto, agent, prompt }.Select(Line).FirstOrDefault(t => t != "") ?? "（沒有標題）";
        return new("Claude", Path.GetFileNameWithoutExtension(f.Name), name, cwd, [.. cwds.Prepend(cwd).Where(c => c != "").Select(Root).Concat(edited.Select(Root).Where(r => Path.Exists(Path.Combine(r, ".git")))).Distinct(StringComparer.OrdinalIgnoreCase)],
            branch, AgentState.Closed, last ?? f.LastWriteTimeUtc, default, false, stamp, f.FullName, model);
    }

    /// <summary>指令裡切換過去的資料夾；Git Bash 的 /d/x 換成 D:\x。</summary>
    static IEnumerable<string> Folders(string command) => ChangeFolder().Matches(command).Select(m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value)
        .Select(d => d is ['/', var drive, '/', ..] && char.IsAsciiLetter(drive) ? $"{char.ToUpperInvariant(drive)}:{d[2..]}" : d).Select(d => d.Replace('/', '\\')).Where(d => Path.IsPathFullyQualified(d));

    static string? Origin(string dir, string slug)
    {
        for (string? d = dir; d is not null; d = Path.GetDirectoryName(d)) if (string.Equals(NotWord().Replace(d, "-"), slug, StringComparison.OrdinalIgnoreCase)) return d;
        return null;
    }

    static AgentDetail ReadClaude(string file)
    {
        var steps = new List<AgentStep>();
        var talk = new List<AgentTurn>();
        string doing = "";
        bool stale = false;
        foreach (var o in Tail(file, DetailBytes))
        {
            var type = Str(o, "type");
            if (type is not ("user" or "assistant") || Flag(o, "isSidechain") || Flag(o, "isMeta") || Flag(o, "isCompactSummary") || !o.TryGetProperty("message", out var m) || !m.TryGetProperty("content", out var content)) continue;
            if (type == "user")
            {
                if (o.TryGetProperty("origin", out var origin) && Str(origin, "kind") is { Length: > 0 } kind && kind != "human") continue;
                var said = Clean(content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Join("\n", Parts(content).Where(p => Str(p, "type") == "text").Select(p => Str(p, "text"))));
                if (said == "") continue;
                talk.Add(new("你", said, At(o)));
                (stale, doing) = (true, ""); // 步驟是上一個要求的，有新的更新才算
                continue;
            }
            foreach (var p in Parts(content))
            {
                if (Str(p, "type") == "text" && Str(p, "text").Trim() is { Length: > 0 } text)
                {
                    // 同一次回覆會拆成好幾段紀錄
                    if (talk.Count > 0 && talk[^1].Who == "Claude") talk[^1] = talk[^1] with { Text = CutLast(talk[^1].Text + "\n\n" + text), At = At(o) };
                    else talk.Add(new("Claude", CutLast(text), At(o)));
                }
                if (Str(p, "type") != "tool_use" || !p.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object) continue;
                var tool = Str(p, "name");
                if (Plan(tool, input, steps)) stale = false;
                else doing = Describe(tool, input);
            }
        }
        talk = talk.TakeLast(MaxTalk).ToList();
        for (int i = 0; i < talk.Count - 1; i++) talk[i] = talk[i] with { Text = Cut(talk[i].Text, fromEnd: talk[i].Who != "你") };
        return new(stale ? [] : steps, doing, talk);
    }

    /// <summary>把步驟清單的更新套用上去；不是步驟清單的工具回傳 false。</summary>
    internal static bool Plan(string tool, JsonElement input, List<AgentStep> steps)
    {
        static AgentState State(JsonElement i) => Str(i, "status") switch { "completed" => AgentState.Closed, "in_progress" => AgentState.Working, _ => AgentState.Idle };
        void Set(int i, AgentState s) { if (i >= 0 && i < steps.Count) steps[i] = steps[i] with { State = s }; }
        if (tool == "mcp__ccd_turn__wrap_up") { for (int i = 0; i < steps.Count; i++) Set(i, AgentState.Closed); return true; }
        if (tool is not ("TodoWrite" or "mcp__ccd_turn__update_plan")) return false;
        if (input.TryGetProperty(tool == "TodoWrite" ? "todos" : "items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            steps.Clear();
            steps.AddRange(Parts(items).Select(i => new AgentStep(Str(i, "content"), State(i))).Where(s => s.Text != ""));
            return true;
        }
        if (Flag(input, "advance"))
        {
            int now = steps.FindIndex(s => s.State == AgentState.Working);
            Set(now, AgentState.Closed);
            Set(steps.FindIndex(Math.Max(now, 0), s => s.State == AgentState.Idle), AgentState.Working);
        }
        if (input.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.Array) foreach (var n in done.EnumerateArray()) if (n.TryGetInt32(out int i)) Set(i - 1, AgentState.Closed);
        if (Num(input, "start") is > 0 and var start) Set((int)start - 1, AgentState.Working);
        return true;
    }

    internal static string Describe(string tool, JsonElement input)
    {
        var what = new[] { "description", "file_path", "pattern", "query", "url", "skill", "command" }.Select(k => Line(Str(input, k))).FirstOrDefault(v => v != "") ?? "";
        var name = tool.StartsWith("mcp__", StringComparison.Ordinal) ? tool[(tool.LastIndexOf("__", StringComparison.Ordinal) + 2)..] : tool;
        return what == "" ? name : $"{name}：{what}";
    }

    // ---- Codex ----
    List<AgentSession> ScanCodex()
    {
        if (Newest("state") is not { } state) return [];
        var history = Newest("thread_history");
        static string Sign(string? p) => p is null ? "" : string.Join("/", new[] { p, p + "-wal" }.Select(x => new FileInfo(x)).Select(f => f.Exists ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}" : ""));
        var stamp = Sign(state) + Sign(history);
        // 執行中的要再確認程序還在，其他沒變就不用重讀
        if (stamp == _codex.Stamp && _codex.List.All(s => s.State == AgentState.Closed)) return _codex.List;
        var running = new Dictionary<string, DateTime>();
        if (history is not null)
        {
            using var h = Sqlite.OpenRead(history);
            foreach (var r in h.Query("select thread_id, max(started_at) as at from thread_turns where status = 'inProgress' group by thread_id")) running[$"{r["thread_id"]}"] = Time(Long(r, "at"));
        }
        using var db = Sqlite.OpenRead(state);
        var list = new List<AgentSession>();
        foreach (var r in db.Query("select * from threads"))
        {
            string T(string k) => r.GetValueOrDefault(k) as string ?? "";
            var cwd = T("cwd").Replace(@"\\?\", "");
            var updated = Time(Long(r, "updated_at_ms") is > 0 and var ms ? ms : Long(r, "updated_at"));
            bool on = running.TryGetValue(T("id"), out var since) && CodexAlive(since);
            list.Add(new("Codex", T("id"), new[] { T("name"), Request(T("title")), Request(T("preview")) }.Select(Line).FirstOrDefault(t => t != "") ?? "（沒有標題）", cwd, [Root(cwd)], T("git_branch"),
                on ? AgentState.Working : AgentState.Closed, updated, on ? since : default, Long(r, "archived") != 0, $"{updated.Ticks}/{on}/{(on ? stamp : "")}", File: T("rollout_path"), Model: T("model"), Headless: T("source") == "exec"));
        }
        _codex = (stamp, list);
        return list;
    }

    AgentDetail ReadCodex(AgentSession s)
    {
        if (Newest("thread_history") is not { } history) return new([], "", []);
        using var h = Sqlite.OpenRead(history);
        var talk = new List<AgentTurn>();
        // 副本只記複製之後的內容，之前的要到原本的那個找；副本也可能再被複製
        var (id, file, before) = (s.Id, s.File, long.MaxValue);
        for (int depth = 0; depth < 20 && id != "" && talk.Count < MaxTalk; depth++)
        {
            foreach (var r in h.Query($"select item_json, created_at_ms from thread_items where thread_id = ? and item_type in ('userMessage', 'agentMessage') and rollout_ordinal < {before} order by rollout_ordinal desc limit {MaxTalk - talk.Count}", id))
            {
                using var doc = JsonDocument.Parse((string)r["item_json"]!);
                var o = doc.RootElement;
                bool me = Str(o, "type") == "userMessage";
                var text = me ? Cut(Request(string.Join("\n", o.TryGetProperty("content", out var c) ? Parts(c).Select(p => Str(p, "text")) : []))) : talk.Count == 0 ? CutLast(Str(o, "text").Trim()) : Cut(Str(o, "text").Trim(), fromEnd: true);
                if (text != "") talk.Insert(0, new(me ? "你" : "Codex", text, Time(Long(r, "created_at_ms"))));
            }
            (id, before) = CopiedFrom(file);
            if (id == "" || Newest("state") is not { } state) break;
            using var db = Sqlite.OpenRead(state);
            file = db.Query("select * from threads where id = ?", id).FirstOrDefault()?.GetValueOrDefault("rollout_path") as string ?? "";
        }
        var doing = "";
        if (s.State == AgentState.Working && h.Query("select item_json from thread_items where thread_id = ? and item_type in ('commandExecution', 'fileChange', 'mcpToolCall', 'webSearch') order by rollout_ordinal desc limit 1", s.Id) is [var last])
        {
            using var doc = JsonDocument.Parse((string)last["item_json"]!);
            doing = Describe(Str(doc.RootElement, "type") switch { "commandExecution" => "執行指令", "fileChange" => "修改檔案", "webSearch" => "搜尋網頁", _ => Str(doc.RootElement, "tool") }, doc.RootElement);
        }
        return new([], doing, talk);
    }

    /// <summary>從哪個 session 的哪個位置複製來的，寫在紀錄檔的第一行。沒寫位置的舊格式會把內容整份帶過來，不用再找。</summary>
    static (string Id, long Before) CopiedFrom(string file)
    {
        try
        {
            if (!File.Exists(file)) return ("", 0);
            using var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            using var doc = JsonDocument.Parse(r.ReadLine() ?? "{}");
            return doc.RootElement.TryGetProperty("payload", out var p) && Num(p, "forked_from_ordinal_exclusive") is > 0 and var at ? (Str(p, "forked_from_id"), at) : ("", 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return ("", 0); }
    }

    /// <summary>檔名帶版本號（state_5.sqlite），取最新的。</summary>
    string? Newest(string name) => !Directory.Exists(codex) ? null : Directory.EnumerateFiles(codex, name + "_*.sqlite")
        .Select(f => (File: f, N: int.TryParse(Path.GetFileNameWithoutExtension(f)[(name.Length + 1)..], out int n) ? n : -1)).Where(x => x.N >= 0).OrderByDescending(x => x.N).FirstOrDefault().File;

    /// <summary>不正常關閉會留下「執行中」的紀錄，要有比它早啟動的 Codex 才算。</summary>
    static bool CodexAlive(DateTime since)
    {
        var all = Process.GetProcessesByName("codex");
        try { return all.Any(p => { try { return p.StartTime.ToUniversalTime() <= since.AddSeconds(5); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; } }); }
        finally { foreach (var p in all) p.Dispose(); }
    }

    // ---- 共用 ----
    static readonly ConcurrentDictionary<string, string> Roots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>資料夾屬於哪個專案：往上找 .git；worktree 算主專案；都沒有就是自己。</summary>
    internal static string Root(string dir) => Roots.GetOrAdd(dir, static dir =>
    {
        try
        {
            for (string? d = Path.GetFullPath(dir); d is not null; d = Path.GetDirectoryName(d))
            {
                var git = Path.Combine(d, ".git");
                if (Directory.Exists(git)) return d;
                if (!File.Exists(git)) continue;
                var target = Path.GetFullPath(Path.Combine(d, File.ReadAllText(git).Replace("gitdir:", "").Trim()));
                int i = target.LastIndexOf(@"\worktrees\", StringComparison.OrdinalIgnoreCase);
                return i > 0 && Path.GetDirectoryName(target[..i]) is { } main ? main : d;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return Path.TrimEndingDirectorySeparator(dir);
    });

    /// <summary>檔尾的紀錄。檔案可能上百 MB，而且對方還在寫。</summary>
    static IEnumerable<JsonElement> Tail(string file, int bytes)
    {
        var (data, whole) = ReadShared(file, bytes);
        int from = whole ? 0 : Array.IndexOf(data, (byte)'\n') + 1;
        while (from < data.Length)
        {
            int end = Array.IndexOf(data, (byte)'\n', from);
            if (end < 0) end = data.Length;
            var line = data.AsMemory(from, end - from);
            from = end + 1;
            if (line.Length < 2 || line.Span[..Math.Min(40, line.Length)].IndexOf("\"type\":\"api-request"u8) >= 0) continue; // 很大又用不到
            JsonElement o;
            try { using var doc = JsonDocument.Parse(line); o = doc.RootElement.Clone(); }
            catch (JsonException) { continue; } // 還沒寫完的最後一行
            if (o.ValueKind == JsonValueKind.Object) yield return o;
        }
    }

    static (byte[] Data, bool Whole) ReadShared(string file, int max)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        bool whole = s.Length <= max;
        var data = new byte[Math.Min(s.Length, max)];
        if (!whole) s.Seek(-max, SeekOrigin.End);
        int n = s.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
        return (n == data.Length ? data : data[..n], whole);
    }

    internal static IEnumerable<JsonElement> Parts(JsonElement a) => a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];
    internal static string Str(JsonElement o, string k) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    static long Num(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : 0;
    static bool Flag(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    static long Long(Dictionary<string, object?> r, string k) => r.GetValueOrDefault(k) as long? ?? 0;
    static DateTime? At(JsonElement o) => DateTimeOffset.TryParse(Str(o, "timestamp"), out var t) ? t.UtcDateTime : null;
    /// <summary>秒或毫秒都收。</summary>
    static DateTime Time(long n) => DateTimeOffset.FromUnixTimeMilliseconds(n > 100_000_000_000 ? n : n * 1000).UtcDateTime;
    static string Line(string s) => s.Trim().Split('\n')[0].Trim() is var t && t.Length > 200 ? t[..200] + "…" : t;
    internal static string Cut(string s, bool fromEnd = false) => s.Length <= MaxText ? s : fromEnd ? "…" + s[^MaxText..] : s[..MaxText] + "…";
    /// <summary>最新一段是使用者正要讀的，留長一點；結論在後面，所以從前面省略。</summary>
    internal static string CutLast(string s) => s.Length <= MaxLast ? s : "…" + s[^MaxLast..];

    /// <summary>拿掉程式自己加進對話的內容，只留使用者打的字。</summary>
    static string Clean(string s)
    {
        if (Command().Match(s) is { Success: true } c) return c.Groups[1].Value.Trim();
        s = Injected().Replace(s, "").Trim();
        return NotTyped().IsMatch(s) ? "" : Cut(s);
    }
    /// <summary>問 Codex 時，前面會附上編輯器開著的檔案和附檔路徑，只留檔名和使用者打的字。</summary>
    static string Request(string s)
    {
        if (s.LastIndexOf("## My request for Codex:", StringComparison.Ordinal) is >= 0 and var i) s = s[(i + 24)..];
        s = Injected().Replace(s, "").Trim();
        return s.StartsWith("# Files ", StringComparison.Ordinal) ? Blank().Replace(Attached().Replace(FilesTitle().Replace(s, ""), "［附檔］$1"), "\n\n").Trim() : s;
    }

    [GeneratedRegex("""(?:^|[\s;&|(])(?:cd|Set-Location(?:\s+-LiteralPath)?)\s+(?:"([^"$]+)"|'([^']+)'|([^\s;&|"'$]+))""")] private static partial Regex ChangeFolder();
    [GeneratedRegex("[^A-Za-z0-9]")] private static partial Regex NotWord();
    [GeneratedRegex("<(system-reminder|in-app-browser-context)\\b[^>]*>.*?</\\1>|</?pasted_content\\b[^>]*>", RegexOptions.Singleline)] private static partial Regex Injected();
    [GeneratedRegex(@"^(<task-notification|<side-sessions-event|<ci-monitor-event|<local-command|\[Request interrupted)")] private static partial Regex NotTyped();
    [GeneratedRegex(@"^# Files (mentioned|pasted) by the user:", RegexOptions.Multiline)] private static partial Regex FilesTitle();
    [GeneratedRegex(@"^## (.+?): [A-Za-z]:[\\/].*$", RegexOptions.Multiline)] private static partial Regex Attached();
    [GeneratedRegex(@"(\r?\n\s*){2,}")] private static partial Regex Blank();
    [GeneratedRegex("<command-name>(.*?)</command-name>", RegexOptions.Singleline)] private static partial Regex Command();
}
