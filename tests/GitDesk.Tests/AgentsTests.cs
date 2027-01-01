using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using GitDesk;
using Xunit;

/// <summary>假的 Claude、Codex 紀錄；測試不能讀到使用者真的 session。</summary>
sealed class FakeAgents : IDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("gitdesk-agents-").FullName;
    public string Claude => Path.Combine(Root, "claude");
    public string Codex => Path.Combine(Root, "codex");
    public AgentScanner Scanner => new(Claude, Codex);

    [ModuleInitializer] internal static void NoRealSessions() => AgentScanner.Default = new(Path.Combine(Path.GetTempPath(), "gitdesk-none"), Path.Combine(Path.GetTempPath(), "gitdesk-none"));

    public string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
    public static string J(object o) => JsonSerializer.Serialize(o);
    public string Talk(string cwd, string id, params object[] lines)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Claude, "projects", new string(cwd.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()))).FullName;
        var file = Path.Combine(dir, id + ".jsonl");
        File.AppendAllLines(file, lines.Select(l => l as string ?? J(l)));
        return file;
    }
    public static object User(string cwd, object content, string? kind = "human", string at = "2026-12-31T01:00:00Z") => new { type = "user", cwd, gitBranch = "main", timestamp = at, origin = kind is null ? null : new { kind }, message = new { role = "user", content } };
    public static object Claude_(string cwd, params object[] content) => new { type = "assistant", cwd, gitBranch = "main", timestamp = "2026-12-31T01:05:00Z", message = new { role = "assistant", model = "claude-test", content } };
    public static object Text(string text) => new { type = "text", text };
    public static object Tool(string name, object input) => new { type = "tool_use", name, input };
    public void Live(string id, string cwd, string status, int? pid = null, DateTimeOffset? started = null, string name = "") =>
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(Claude, "sessions")).FullName, $"{Math.Abs(id.GetHashCode())}.json"),
            J(new { pid = pid ?? Environment.ProcessId, sessionId = id, cwd, status, name, startedAt = (started ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(), updatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }));
    public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
}

public class AgentsTests
{
    static object Plan(params (string Text, string Status)[] items) => FakeAgents.Tool("mcp__ccd_turn__update_plan", new { items = items.Select(i => new { content = i.Text, status = i.Status }) });
    static object Step(object input) => FakeAgents.Tool("mcp__ccd_turn__update_plan", input);

    [Fact]
    public void Lists_claude_sessions_by_repo()
    {
        using var f = new FakeAgents();
        string repo = f.Folder("my_repo"), sub = f.Folder(@"my_repo\src"), top = f.Folder("top"), tree = f.Folder("elsewhere");
        Directory.CreateDirectory(Path.Combine(repo, ".git", "worktrees", "wt")); File.WriteAllText(Path.Combine(tree, ".git"), "gitdir: " + Path.Combine(repo, ".git", "worktrees", "wt").Replace('\\', '/'));
        f.Talk(repo, "s1", FakeAgents.User(repo, "先做這個"), new { type = "ai-title", aiTitle = "自動標題" }, new { type = "custom-title", customTitle = "我取的名字" }, FakeAgents.Claude_(sub, FakeAgents.Text("好")), "{\"type\":\"user\",還沒寫完");
        f.Talk(top, "s2", FakeAgents.User(top, "上層"), FakeAgents.Claude_(sub, FakeAgents.Text("切過去改")), new { type = "last-prompt", lastPrompt = "上層\n第二行" });
        f.Talk(tree, "s3", FakeAgents.User(tree, "worktree 裡"));
        f.Talk(top, "s4", FakeAgents.User(top, "無關"), FakeAgents.Claude_(top, FakeAgents.Tool("Read", new { file_path = Path.Combine(sub, "a.cs") }), FakeAgents.Tool("Write", new { file_path = Path.Combine(f.Folder("plain"), "a.cs") })));
        string posix = "/" + char.ToLower(sub[0]) + sub[2..].Replace('\\', '/');
        string[] into = [$"cd {posix} && git status", $"git -C x log; cd \"{sub.Replace('\\', '/')}\"; ls", $"Set-Location -LiteralPath '{sub}'; ls"], not = [$"git -C {posix} log", "cd \"$DIR/src\"; cd ..; cd", $"cd {f.Folder("plain").Replace('\\', '/')}", $"echo abcd {posix}"];
        foreach (var (c, i) in into.Concat(not).Select((c, i) => (c, i))) f.Talk(top, "cmd" + i, FakeAgents.User(top, "指令"), FakeAgents.Claude_(top, FakeAgents.Tool(i % 2 == 0 ? "Bash" : "PowerShell", new { command = c })));
        f.Talk(top, "s5", FakeAgents.User(top, "改檔案"), FakeAgents.Claude_(top, FakeAgents.Tool("Edit", new { file_path = Path.Combine(sub, "a.cs") })));
        f.Live("s1", repo, "busy"); f.Live("s2", top, "waiting"); f.Live("s3", tree, "busy", pid: 999_999); f.Live("s4", top, "idle", started: DateTimeOffset.UtcNow.AddYears(-1)); f.Live("new", repo, "idle", name: "剛開的");
        File.WriteAllText(Path.Combine(f.Claude, "sessions", "1.json"), "{"); // 剛好寫到一半

        var scan = f.Scanner; var all = scan.Scan().ToDictionary(s => s.Id);
        Assert.Equal("", scan.Problem); Assert.Equal(13, all.Count); Assert.Equal(["cmd0", "cmd1", "cmd2"], all.Values.Where(s => s.Id.StartsWith("cmd") && s.Repos.Contains(repo)).Select(s => s.Id).Order()); Assert.Equal([top, repo], all["s5"].Repos); Assert.Equal([top], all["s4"].Repos); // 只是讀檔不算；不是專案的資料夾也不算
        Assert.Equal(("我取的名字", repo, "main", AgentState.Working, "claude-test"), (all["s1"].Title, all["s1"].Cwd, all["s1"].Branch, all["s1"].State, all["s1"].Model)); Assert.Equal([repo], all["s1"].Repos);
        Assert.Equal(("上層", top, AgentState.Waiting), (all["s2"].Title, all["s2"].Cwd, all["s2"].State)); Assert.Equal([top, repo], all["s2"].Repos); // 從上層資料夾開，但在這個專案工作
        Assert.Equal(AgentState.Closed, all["s3"].State); Assert.Equal([repo], all["s3"].Repos); // 程序已經不在；worktree 算主專案
        Assert.Equal(AgentState.Closed, all["s4"].State); // 程序編號被別的程式用走
        Assert.Equal(("剛開的", AgentState.Idle, ""), (all["new"].Title, all["new"].State, all["new"].File));
        Assert.Equal(new DateTime(2026, 12, 31, 1, 5, 0, DateTimeKind.Utc), all["s1"].Updated);

        // 檔尾已經看不到之前的專案，也不能忘記
        f.Talk(top, "s2", Enumerable.Range(0, 600).Select(i => FakeAgents.User(top, new string('長', 300) + i)).ToArray()); Assert.Contains(repo, scan.Scan().Single(s => s.Id == "s2").Repos);
        File.Delete(all["s3"].File); Assert.DoesNotContain(scan.Scan(), s => s.Id == "s3");
    }

    [Fact]
    public void Shows_claude_progress()
    {
        using var f = new FakeAgents(); var d = f.Folder("r");
        f.Talk(d, "s", FakeAgents.User(d, "舊的要求"), FakeAgents.Claude_(d, Plan(("舊步驟", "completed"))),
            FakeAgents.User(d, "<system-reminder>\n不是使用者打的\n</system-reminder>\n新的要求"), FakeAgents.User(d, "<task-notification>x</task-notification>", "task-notification"), FakeAgents.User(d, "<side-sessions-event>x</side-sessions-event>", null), FakeAgents.User(d, "看這段\n<pasted_content id=\"a\">\n貼上的\n</pasted_content>"),
            new { type = "user", isMeta = true, cwd = d, message = new { content = "內部" } }, FakeAgents.User(d, new object[] { new { type = "tool_result", content = "結果" } }, null),
            FakeAgents.Claude_(d, FakeAgents.Text("開始"), Plan(("一", "in_progress"), ("二", "pending"), ("三", "pending"), ("四", "pending"))),
            FakeAgents.Claude_(d, Step(new { advance = true }), FakeAgents.Tool("Bash", new { command = "dotnet test", description = "跑測試" })), FakeAgents.Claude_(d, FakeAgents.Text("做到一半")),
            new { type = "assistant", isSidechain = true, cwd = d, message = new { content = new[] { FakeAgents.Text("子代理") } } });
        var scan = f.Scanner; var p = scan.Read(scan.Scan().Single());
        Assert.Equal([("你", "舊的要求"), ("你", "新的要求"), ("你", "看這段\n\n貼上的"), ("Claude", "開始\n\n做到一半")], p.Talk.Select(t => (t.Who, t.Text)));
        Assert.Equal([new("一", AgentState.Closed), new("二", AgentState.Working), new("三", AgentState.Idle), new("四", AgentState.Idle)], p.Steps); Assert.Equal("Bash：跑測試", p.Doing);

        f.Talk(d, "s", FakeAgents.Claude_(d, Step(new { done = new[] { 2, 3 }, start = 4 }))); Assert.Equal([AgentState.Closed, AgentState.Closed, AgentState.Closed, AgentState.Working], scan.Read(scan.Scan().Single()).Steps.Select(s => s.State));
        f.Talk(d, "s", FakeAgents.Claude_(d, FakeAgents.Tool("mcp__ccd_turn__wrap_up", new { recap = "好了" }))); Assert.All(scan.Read(scan.Scan().Single()).Steps, s => Assert.Equal(AgentState.Closed, s.State));
        f.Talk(d, "s", FakeAgents.User(d, "再一個")); Assert.Empty(scan.Read(scan.Scan().Single()).Steps); // 新要求還沒有步驟，不顯示舊的
        f.Talk(d, "s", FakeAgents.Claude_(d, FakeAgents.Tool("TodoWrite", new { todos = new[] { new { content = "甲", status = "in_progress" } } }))); Assert.Equal([new("甲", AgentState.Working)], scan.Read(scan.Scan().Single()).Steps);
    }

    [Fact]
    public void Reads_codex_threads()
    {
        using var f = new FakeAgents(); var d = f.Folder("r"); Directory.CreateDirectory(f.Codex); Directory.CreateDirectory(Path.Combine(d, ".git"));
        void Db(string name, params string[] sql) { using var db = Sqlite.Create(Path.Combine(f.Codex, name)); foreach (var s in sql) db.Query(s); }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); string cwd = @"\\?\" + d;
        Db("state_4.sqlite", "create table threads(id text)", "insert into threads values('old')");
        Db("state_5.sqlite", "create table threads(id text, cwd text, title text, name text, updated_at integer, archived integer, git_branch text, model text)",
            $"insert into threads values('t1','{cwd}','# Context from my IDE setup:\n- a.cs\n\n## My request for Codex:\n修正標題',null,{now},0,'dev','gpt-test'),('t2','{cwd}','原本','取的名字',{now - 9},1,null,null)");
        Db("thread_history_1.sqlite", "create table thread_turns(thread_id text, status text, started_at integer, rollout_ordinal integer)", $"insert into thread_turns values('t2','inProgress',{now - 400L * 86400 * 30},1)",
            "create table thread_items(thread_id text, item_json text, item_type text, created_at_ms integer, rollout_ordinal integer)",
            "insert into thread_items values('t1','{\"type\":\"userMessage\",\"content\":[{\"type\":\"text\",\"text\":\"# Files mentioned by the user:\\n\\n## 圖.png: C:/tmp/圖.png\\n\\n## My request for Codex:\\n# Files mentioned by the user:\\n\\n## a b.png: C:/tmp/a b.png\\n\\n問題\"}]}','userMessage',1,1),('t1','{\"type\":\"reasoning\"}','reasoning',2,2),('t1','{\"type\":\"agentMessage\",\"text\":\"答案\"}','agentMessage',3,3),('t2','{\"type\":\"agentMessage\",\"text\":\"別人的\"}','agentMessage',3,1)");
        var before = Directory.GetFiles(f.Codex).Length; var scan = f.Scanner; var all = scan.Scan().ToDictionary(s => s.Id);
        Assert.Equal("", scan.Problem); Assert.Equal(("修正標題", d, "dev", false, "gpt-test"), (all["t1"].Title, all["t1"].Cwd, all["t1"].Branch, all["t1"].Archived, all["t1"].Model)); Assert.Equal([d], all["t1"].Repos);
        Assert.Equal(("取的名字", true, AgentState.Closed), (all["t2"].Title, all["t2"].Archived, all["t2"].State)); // 留著「執行中」但沒有那麼早啟動的程序
        Assert.Equal([("你", "［附檔］a b.png\n\n問題"), ("Codex", "答案")], scan.Read(all["t1"]).Talk.Select(t => (t.Who, t.Text)));
        Assert.Equal(before, Directory.GetFiles(f.Codex).Length); // 只讀：不能留下檔案

        // 副本：前面的對話在原本的 session 裡，複製之後原本又聊的不算；原本的不見了就只顯示自己的
        string Roll(string name, object payload) { var p = Path.Combine(f.Codex, name); File.WriteAllText(p, FakeAgents.J(new { type = "session_meta", payload }) + "\n{}"); return p; }
        string Msg(string id, int n, bool me) => $"('{id}','" + (me ? $"{{\"type\":\"userMessage\",\"content\":[{{\"type\":\"text\",\"text\":\"{id} 問 {n}\"}}]}}','userMessage'" : $"{{\"type\":\"agentMessage\",\"text\":\"{id} 答 {n}\"}}','agentMessage'") + $",{n},{n})";
        string a = Roll("a.jsonl", new { id = "a" }), b = Roll("b.jsonl", new { forked_from_id = "a", forked_from_ordinal_exclusive = 3 }), c = Roll("c.jsonl", new { forked_from_id = "b", forked_from_ordinal_exclusive = 11 }), lost = Roll("l.jsonl", new { forked_from_id = "nobody", forked_from_ordinal_exclusive = 9 }), full = Roll("f.jsonl", new { forked_from_id = "a" });
        using (var w = Sqlite.Create(Path.Combine(f.Codex, "state_5.sqlite"))) { w.Query("alter table threads add column rollout_path text"); foreach (var (id, p) in new[] { ("a", a), ("b", b), ("c", c), ("l", lost), ("f", full), ("m", "沒有這個檔") }) w.Query($"insert into threads values('{id}','{cwd}','{id}',null,{now},0,null,null,'{p}')"); }
        using (var w = Sqlite.Create(Path.Combine(f.Codex, "thread_history_1.sqlite"))) w.Query("insert into thread_items values" + string.Join(",", Msg("a", 1, true), Msg("a", 2, false), Msg("a", 5, true), Msg("b", 10, true), Msg("b", 11, false), Msg("c", 20, true), Msg("l", 20, true), Msg("f", 1, true), Msg("m", 1, true)));
        all = scan.Scan().ToDictionary(s => s.Id); string[] Said(string id) => scan.Read(all[id]).Talk.Select(t => t.Text).ToArray();
        Assert.Equal(["a 問 1", "a 答 2", "b 問 10", "c 問 20"], Said("c")); Assert.Equal(["a 問 1", "a 答 2", "a 問 5"], Said("a")); Assert.Equal(["l 問 20"], Said("l")); Assert.Equal(["f 問 1"], Said("f")); Assert.Equal(["m 問 1"], Said("m"));
        using (var w = Sqlite.Create(Path.Combine(f.Codex, "state_5.sqlite"))) w.Query("alter table threads drop column rollout_path");

        // 還沒寫回主檔的新紀錄也要看得到
        using (var w = Sqlite.Create(Path.Combine(f.Codex, "state_5.sqlite"))) { w.Query("pragma journal_mode=wal"); w.Query($"insert into threads values('t3','{cwd}','新的',null,{now + 1},0,null,null)"); Assert.Contains(scan.Scan(), s => s.Id == "t3"); }
        // 格式改版：說讀不到，不能讓程式出錯，Claude 的也照常
        Db("state_6.sqlite", "create table other(id text)"); f.Talk(d, "c", FakeAgents.User(d, "嗨")); Assert.Equal("c", Assert.Single(scan.Scan()).Id); Assert.Contains("讀不到 Codex", scan.Problem);
    }

    [Theory]
    [InlineData("abc", "abcd", 1)] [InlineData("abc", "abx", 1)] [InlineData("abcd", "cde", 3)] [InlineData("abc", "xyz", 6)] [InlineData("aab", "ab", 2)] [InlineData("ab", "", 2)] [InlineData("abc", "abc", 0)]
    public void Conversation_only_changes_what_is_new(string before, string after, int most)
    {
        var shown = new System.Collections.ObjectModel.ObservableCollection<char>(before); int n = 0; shown.CollectionChanged += (_, _) => n++;
        MainWindow.Merge(shown, [.. after]); Assert.Equal(after, string.Concat(shown)); Assert.InRange(n, 0, most);
    }

    [Fact]
    public void Odd_records_do_not_break_the_list()
    {
        using var f = new FakeAgents(); var d = f.Folder("r");
        f.Talk(d, "odd", "[]", "3", "null", new { type = 5 }, new { type = "user", cwd = 7, message = "文字" }, new { type = "assistant", cwd = d, message = new { content = new object[] { 1, "x", new { type = "tool_use", name = "TodoWrite", input = "壞的" }, new { type = "tool_use", name = "Edit", input = new { file_path = 3 } }, new { type = "tool_use", name = "mcp__ccd_turn__update_plan", input = new { done = new object[] { "a", 99 }, start = 77, advance = true } } } } }, new { type = "user", cwd = d + "\0", message = new { content = 9 } });
        f.Talk(d, "empty"); f.Talk(d, "fine", FakeAgents.User(d, "正常"), new { type = "ai-title", aiTitle = "正常的" }); f.Live("odd", d, "busy"); File.WriteAllText(Path.Combine(f.Claude, "sessions", "2.json"), FakeAgents.J(new { pid = "x", sessionId = 4, startedAt = long.MaxValue }));
        var scan = f.Scanner; var all = scan.Scan(); Assert.Equal("", scan.Problem); Assert.Contains(all, s => s.Title == "正常的"); foreach (var s in all) scan.Read(s);

        Directory.CreateDirectory(f.Codex); File.WriteAllText(Path.Combine(f.Codex, "state_5.sqlite"), "這不是資料庫，只是同名的檔案"); Assert.Equal(all.Count, scan.Scan().Count); Assert.Contains("讀不到 Codex", scan.Problem);
        using (var db = Sqlite.Create(Path.Combine(f.Codex, "state_7.sqlite"))) { db.Query("create table threads(id text, cwd text, updated_at_ms integer)"); db.Query("insert into threads values('n', null, null), ('m', 'D:\\x', 9223372036854775807)"); }
        using (var db = Sqlite.Create(Path.Combine(f.Codex, "thread_history_1.sqlite"))) { db.Query("create table thread_items(thread_id text, item_json text, item_type text, created_at_ms integer, rollout_ordinal integer)"); db.Query("insert into thread_items values('n', null, 'agentMessage', 1, 1)"); }
        Assert.Equal(all.Count, scan.Scan().Count); Assert.Contains("讀不到 Codex", scan.Problem); Assert.Contains("讀不到內容", scan.Read(new("Codex", "n", "", "", [], "", AgentState.Closed, default, default, false, "")).Talk.Single().Text);
    }

    [Fact]
    public void Resume_command_is_quoted() =>
        Assert.Equal(@"cd -LiteralPath 'D:\it''s; rm'; codex resume 'a-1'", MainWindow.ResumeCommand(new("Codex", "a-1", "", @"D:\it's; rm", [], "", AgentState.Closed, default, default, false, "")));
}
