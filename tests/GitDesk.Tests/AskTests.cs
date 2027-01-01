using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using GitDesk;
using Xunit;

/// <summary>假的 claude、codex 指令：記下參數和輸入，照準備好的內容輸出。測試不會用到真的帳號。</summary>
sealed class FakeCommand
{
    readonly string _dir = Directory.CreateTempSubdirectory("gitdesk-ask-").FullName;
    public string Exe => Path.Combine(_dir, "fake.cmd");
    string At(string f) => Path.Combine(_dir, f);
    public string Args => File.ReadAllText(At("args.txt")).Trim();
    public string Input => File.ReadAllText(At("input.txt")).ReplaceLineEndings("\n").TrimEnd('\n');
    public bool Called => File.Exists(At("input.txt"));
    /// <summary>執行時的資料夾裡有 here.txt。</summary>
    public bool InFolder => File.Exists(At("cd.txt"));

    [ModuleInitializer] internal static void NoRealCommands() => AgentAsk.Find = _ => null;

    /// <param name="wait">第一段輸出後停住，等 <see cref="Go"/>。</param>
    /// <param name="then">結束前把這些接到檔案後面，模擬寫進對話紀錄；那時候才產生，時間才會對。</param>
    public FakeCommand(string[] first, string[]? rest = null, int exit = 0, bool wait = false, string error = "", (string File, Func<string[]> Lines)? then = null, string models = "")
    {
        File.WriteAllLines(At("1.jsonl"), first); File.WriteAllLines(At("2.jsonl"), rest ?? []); File.WriteAllText(At("err.txt"), error); File.WriteAllText(At("models.json"), models); _then = then;
        File.WriteAllText(Exe, $"""
            @echo off
            if "%1"=="debug" (type "{At("models.json")}" & exit /b 0)
            echo %*> "{At("args.txt")}"
            if exist here.txt echo yes> "{At("cd.txt")}"
            findstr "^" > "{At("input.txt")}"
            type "{At("1.jsonl")}"
            {(wait || then is not null ? $":w\r\nif not exist \"{At("go")}\" (ping -n 1 127.0.0.1 >nul & goto w)" : "")}
            type "{At("2.jsonl")}"
            type "{At("err.txt")}" 1>&2
            exit /b {exit}
            """.ReplaceLineEndings("\r\n"));
        if (!wait && then is not null) _ = Task.Run(async () => { while (!Called) await Task.Delay(20); Go(); });
    }
    readonly (string File, Func<string[]> Lines)? _then;
    public void Go() { if (_then is { } t) File.AppendAllLines(t.File, t.Lines()); File.WriteAllText(At("go"), ""); }

    public static string Init(string id) => FakeAgents.J(new { type = "system", subtype = "init", session_id = id });
    public static string Start => FakeAgents.J(new { type = "stream_event", @event = new { type = "content_block_start", content_block = new { type = "text", text = "" } } });
    public static string Delta(string text) => FakeAgents.J(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text } } });
    public static string Uses(string tool, object input) => FakeAgents.J(new { type = "assistant", message = new { content = new[] { FakeAgents.Tool(tool, input) } } });
    public static string Done(string result) => FakeAgents.J(new { type = "result", subtype = "success", is_error = false, result });
}

public class AskTests
{
    const string Id = "11111111-2222-3333-4444-555555555555", Other = "99999999-2222-3333-4444-555555555555";
    static async Task<AgentAsk> Run(FakeCommand c, AskRequest r, CancellationToken ct = default) { var a = new AgentAsk(r, c.Exe); await a.RunAsync(ct); Assert.False(a.Running); return a; }
    static string Dir => Path.GetTempPath();

    [Fact]
    public void Can_only_read()
    {
        foreach (var (session, copy) in new[] { ("", false), (Id, false), (Id, true) })
        {
            var c = string.Join(" ", AgentAsk.Arguments(new("Claude", Dir, session, copy, "x"), ""));
            Assert.Contains("--permission-mode dontAsk --tools Read,Grep,Glob --disallowedTools mcp__* --strict-mcp-config --setting-sources user", c);
            Assert.Equal((session != "", copy), (c.Contains("--resume " + Id), c.Contains("--fork-session")));
            var x = string.Join(" ", AgentAsk.Arguments(new("Codex", Dir, session, copy, "x"), ""));
            Assert.Contains("-c sandbox_mode=read-only -c approval_policy=never -c windows.sandbox=unelevated", x); Assert.Contains("--ignore-user-config", x); Assert.StartsWith(session == "" ? "exec --json" : copy ? "exec fork --json" : "exec resume --json", x); Assert.EndsWith(session == "" ? " -" : $" {Id} -", x);
            Assert.DoesNotContain("x", AgentAsk.Arguments(new("Claude", Dir, session, copy, "x"), "")); // 問題走標準輸入，不放在指令上
        }
        Assert.Contains("windows.sandbox=elevated", AgentAsk.Arguments(new("Codex", Dir, "", false, "x"), "", "elevated"));
        foreach (var (config, mode) in new[] { ("[windows]\nsandbox = \"elevated\"", "elevated"), ("[a]\nsandbox='elevated'\n[windows]\nx=1", "unelevated"), ("[windows]\nsandbox = \"& calc\"", "unelevated"), ("[windows]\n  sandbox='unelevated' # x", "unelevated"), ("", "unelevated") }) Assert.Equal(mode, AgentAsk.Sandbox(config.Split('\n')));
        // 編號來自檔名和資料庫，不能讓它變成別的指令
        foreach (var bad in new[] { "a & calc", "--dangerously-skip-permissions", "..\\x" }) Assert.Throws<InvalidOperationException>(() => AgentAsk.Arguments(new("Claude", Dir, bad, false, "x"), ""));
        Assert.Throws<InvalidOperationException>(() => AgentAsk.Arguments(new("Codex", Dir, Id, false, "x"), "m & calc"));
    }

    [Fact]
    public async Task Streams_a_claude_reply()
    {
        var c = new FakeCommand([FakeCommand.Init(Id), FakeCommand.Uses("Read", new { file_path = "a.cs" })], [FakeCommand.Start, FakeCommand.Delta("第一"), FakeCommand.Delta("段"), "不是 JSON", "{壞的", FakeCommand.Start, FakeCommand.Delta("第二段"), FakeCommand.Done("第二段")], wait: true);
        var dir = Directory.CreateTempSubdirectory("gitdesk 中文 ").FullName; File.WriteAllText(Path.Combine(dir, "here.txt"), ""); var a = new AgentAsk(new("Claude", dir, "", false, "多行\n問題 \"引號\" & %PATH%"), c.Exe); int changes = 0; a.Changed += () => changes++;
        var run = a.RunAsync(default); for (int i = 0; i < 100 && a.Doing == ""; i++) await Task.Delay(50);
        Assert.Equal(("Read：a.cs", Id, true), (a.Doing, a.Id, a.Running)); c.Go(); await run;
        Assert.Equal(("第一段\n\n第二段", "", ""), (a.Reply, a.Error, a.Doing)); Assert.True(changes >= 5); Assert.Equal("多行\n問題 \"引號\" & %PATH%", c.Input); Assert.True(c.InFolder); Assert.DoesNotContain("多行", c.Args);
    }

    [Fact]
    public async Task Explains_failures()
    {
        var a = await Run(new([FakeCommand.Init(Id), FakeAgents.J(new { type = "result", subtype = "success", is_error = true, result = "Not logged in · Please run /login" })], exit: 1), new("Claude", Dir, Id, false, "x")); Assert.StartsWith("Claude 還沒登入", a.Error);
        a = await Run(new([FakeAgents.J(new { type = "result", subtype = "error_during_execution", is_error = true, errors = new[] { "No conversation found with session ID: x" } })], exit: 1), new("Claude", Dir, Id, false, "x")); Assert.StartsWith("找不到這段對話", a.Error);
        a = await Run(new([], exit: 3, error: "warning\nreal reason\n"), new("Claude", Dir, Id, false, "x")); Assert.Equal("real reason", a.Error);
        a = await Run(new([], exit: 3), new("Codex", Dir, Id, false, "x")); Assert.Contains("（3）", a.Error);
        a = await Run(new([FakeAgents.J(new { type = "turn.failed", error = new { message = FakeAgents.J(new { type = "error", error = new { message = "用量到了" } }) } })], exit: 1), new("Codex", Dir, "", false, "x")); Assert.Equal("用量到了", a.Error);
        a = new(new("Claude", Dir, "", false, "x"), Path.Combine(Dir, "沒有這個.exe")); await a.RunAsync(default); Assert.NotEqual("", a.Error); Assert.False(a.Running);
    }

    [Fact]
    public async Task Stops_the_whole_command()
    {
        var c = new FakeCommand([FakeCommand.Init(Id), FakeCommand.Start, FakeCommand.Delta("做到一半")], wait: true); using var cts = new CancellationTokenSource();
        var a = new AgentAsk(new("Claude", Dir, Id, false, "x"), c.Exe); var run = a.RunAsync(cts.Token); for (int i = 0; i < 100 && a.Reply == ""; i++) await Task.Delay(50);
        var t = Stopwatch.StartNew(); cts.Cancel(); await run; Assert.True(t.ElapsedMilliseconds < 3000); Assert.Equal(("做到一半", "已停止"), (a.Reply, a.Error));
    }

    [Fact]
    public async Task Codex_switches_a_model_the_account_lost()
    {
        const string models = """{"models":[{"slug":"hidden","visibility":"hide"},{"slug":"good-1","visibility":"list"},{"slug":"good-2","visibility":"list"}]}"""; AgentAsk.ForgetModels();
        string[] says = [FakeAgents.J(new { type = "thread.started", thread_id = Other }), FakeAgents.J(new { type = "item.completed", item = new { type = "error", message = "只是警告" } }), FakeAgents.J(new { type = "item.completed", item = new { type = "agent_message", text = "好" } })];
        var c = new FakeCommand(says, models: models); var a = await Run(c, new("Codex", Dir, Id, true, "x", "gone")); Assert.Equal(("好", "", Other), (a.Reply, a.Error, a.Id)); Assert.Contains("gone 現在不能用，改用 good-1", a.Note); Assert.Contains("-m good-1", c.Args);
        c = new(says, models: models); a = await Run(c, new("Codex", Dir, Id, false, "x", "good-2")); Assert.Equal("", a.Note); Assert.DoesNotContain("-m ", c.Args); // 還能用的照原本的
        AgentAsk.ForgetModels(); c = new(says, models: "壞的"); a = await Run(c, new("Codex", Dir, Id, false, "x", "gone")); Assert.Equal(("好", ""), (a.Reply, a.Note)); AgentAsk.ForgetModels();
    }

    [Fact]
    public async Task Failed_question_does_not_hide_later_talk()
    {
        var a = await Run(new([], exit: 1, error: "連不上"), new("Claude", Dir, Id, false, "問題")); AgentTurn T(string who, string text, int seconds) => new(who, text, a.Ended.AddSeconds(seconds));
        List<AgentTurn> talk = [T("你", "問題", -900), T("Claude", "很久以前問過一樣的", -890), new("你", "問題", a.Started.AddSeconds(0.1)), T("你", "換個地方問", 60), T("Claude", "好", 61)];
        Assert.Equal(["問題", "很久以前問過一樣的", "問題", "連不上", "換個地方問", "好"], MainWindow.WithAsk(talk, a).Select(t => t.Text)); Assert.Equal(talk, MainWindow.WithAsk(talk, null));
        talk.RemoveAt(2); Assert.Equal(["問題", "很久以前問過一樣的", "問題", "連不上", "換個地方問", "好"], MainWindow.WithAsk(talk, a).Select(t => t.Text)); // 問題沒有寫進紀錄
    }

    [Fact]
    public void Open_sessions_get_a_copy()
    {
        static AgentSession S(string tool, AgentState state, bool headless = false) => new(tool, Id, "", "", [], "", state, default, default, false, "", Headless: headless);
        Assert.False(MainWindow.NeedsCopy(S("Claude", AgentState.Closed), true)); foreach (var s in new[] { AgentState.Idle, AgentState.Waiting, AgentState.Working }) Assert.True(MainWindow.NeedsCopy(S("Claude", s), false));
        Assert.True(MainWindow.NeedsCopy(S("Codex", AgentState.Closed), true)); Assert.False(MainWindow.NeedsCopy(S("Codex", AgentState.Closed), false)); Assert.False(MainWindow.NeedsCopy(S("Codex", AgentState.Closed, true), true));
    }
}
