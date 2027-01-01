using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GitDesk;

/// <param name="Session">要接續的 session；空的是開新的。</param>
/// <param name="Copy">另開一份副本來問。session 正開著時用，兩邊同時寫同一份紀錄會掉訊息。</param>
/// <param name="Model">session 原本用的模型。</param>
public sealed record AskRequest(string Tool, string Cwd, string Session, bool Copy, string Text, string Model = "");

/// <summary>用電腦上裝的 claude 或 codex 指令問一次，登入和額度都是它們自己的。只開放讀檔，不能改檔案。</summary>
public sealed partial class AgentAsk(AskRequest request, string exe)
{
    readonly Lock _lock = new();
    readonly StringBuilder _reply = new();
    string _error = "";

    public AskRequest Request => request;
    public DateTime Started { get; } = DateTime.UtcNow;
    public DateTime Ended { get; private set; }
    /// <summary>回答所在的 session。副本和新的提問要等開始之後才知道。</summary>
    public string Id { get; private set; } = request.Copy ? "" : request.Session;
    public string Reply { get { lock (_lock) return _reply.ToString().Trim(); } }
    public string Doing { get; private set; } = "";
    /// <summary>空的代表沒有出錯。</summary>
    public string Error { get; private set; } = "";
    public string Note { get; private set; } = "";
    public bool Running { get; private set; } = true;
    /// <summary>有新內容；在背景執行緒發生。</summary>
    public event Action? Changed;

    /// <summary>自動化測試會換成假的指令。</summary>
    internal static Func<string, string?> Find { get; set; } = Locate;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var model = request.Tool == "Codex" ? await CodexModelAsync(ct) : "";
            var config = Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } h ? h : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"), "config.toml");
            await StartAsync(Arguments(request, model, request.Tool == "Codex" && File.Exists(config) ? Sandbox(File.ReadLines(config)) : Weaker), request.Text, Take, ct);
        }
        catch (OperationCanceledException) { Error = "已停止"; }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException) { Error = e.Message; }
        finally { Ended = DateTime.UtcNow; Running = false; Changed?.Invoke(); }
    }

    /// <summary>Codex 封存的對話不能接著問，要先取消封存。</summary>
    public Task UnarchiveAsync(CancellationToken ct) => Guid.TryParse(request.Session, out _) ? StartAsync(["unarchive", request.Session], "", _ => { }, ct) : throw new InvalidOperationException("看不懂這個 session 的編號");

    const string Weaker = "unelevated";
    /// <summary>不載入 Codex 的使用者設定，才不會帶進能改檔案的外部工具；但少了 Windows 沙箱的模式，它連讀檔都會擋，所以只拿這一項。</summary>
    internal static string Sandbox(IEnumerable<string> config)
    {
        bool here = false;
        foreach (var l in config.Select(l => l.Trim()))
            if (l.StartsWith('[')) here = l == "[windows]";
            else if (here && SandboxMode().Match(l) is { Success: true } m) return m.Groups[1].Value;
        return Weaker; // 這種不需要系統管理員先設定過
    }

    /// <summary>權限寫死在這裡：Claude 只給讀檔工具，Codex 用唯讀沙箱；兩邊都不載入外部連接工具。</summary>
    internal static List<string> Arguments(AskRequest r, string model, string sandbox = Weaker)
    {
        if (r.Session != "" && !Guid.TryParse(r.Session, out _)) throw new InvalidOperationException("看不懂這個 session 的編號");
        if (model != "" && !ModelName().IsMatch(model)) throw new InvalidOperationException("看不懂模型的名稱");
        if (r.Tool == "Codex")
        {
            List<string> a = ["exec"];
            if (r.Session != "") a.Add(r.Copy ? "fork" : "resume");
            a.AddRange(["--json", "--skip-git-repo-check", "--ignore-user-config", "-c", "sandbox_mode=read-only", "-c", "approval_policy=never", "-c", "windows.sandbox=" + sandbox, "-c", "web_search=disabled"]);
            foreach (var f in new[] { "apps", "plugins", "computer_use", "browser_use" }) a.AddRange(["-c", $"features.{f}=false"]);
            if (model != "") a.AddRange(["-m", model]);
            if (r.Session != "") a.Add(r.Session);
            return [.. a, "-"];
        }
        // plan 模式不保證唯讀，所以直接限制工具；專案裡的 hook 和設定可能是別人寫的，不載入
        List<string> c = ["-p", "--permission-mode", "dontAsk", "--tools", "Read,Grep,Glob", "--disallowedTools", "mcp__*", "--strict-mcp-config", "--setting-sources", "user",
            "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            // 沒有說的話，它會以為自己能改檔
            "--append-system-prompt", "This is a read-only question from a viewer app. You can only read files here; editing files and running commands are not available. If asked to change something, say that it cannot be done here."];
        if (r.Session != "") c.AddRange(["--resume", r.Session]);
        if (r.Session != "" && r.Copy) c.Add("--fork-session");
        return c;
    }

    async Task StartAsync(List<string> args, string input, Action<JsonElement> take, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = request.Cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // 從 Claude Code 的終端機開啟 Git Desk 時，不要沿用那個 session 的身分
        if (psi.Environment.ContainsKey("CLAUDECODE"))
            foreach (var k in psi.Environment.Keys.Where(k => k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) && k != "CLAUDE_CONFIG_DIR" || k == "ANTHROPIC_BASE_URL").ToList()) psi.Environment.Remove(k);
        using var p = Process.Start(psi) ?? throw new IOException("無法執行 " + exe);
        using var stop = ct.Register(() => { try { p.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } });
        var errors = p.StandardError.ReadToEndAsync(CancellationToken.None);
        try { await p.StandardInput.WriteAsync(input); p.StandardInput.Close(); } catch (IOException) { } // 一開始就結束了，原因在下面
        while (await p.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (line.Length == 0 || line[0] != '{') continue;
            try { using var doc = JsonDocument.Parse(line); take(doc.RootElement); } catch (JsonException) { }
        }
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        var said = (await errors).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l != "") ?? "";
        if (_error != "" || p.ExitCode != 0) throw new IOException(Explain(_error != "" ? _error : said != "" ? said : $"{request.Tool} 沒有說明原因就結束了（{p.ExitCode}）"));
    }

    void Take(JsonElement o)
    {
        if (request.Tool == "Codex") TakeCodex(o); else TakeClaude(o);
        Changed?.Invoke();
    }

    void TakeClaude(JsonElement o)
    {
        if (AgentScanner.Str(o, "parent_tool_use_id") != "") return;
        switch (AgentScanner.Str(o, "type"))
        {
            case "system" when AgentScanner.Str(o, "subtype") == "init": Id = AgentScanner.Str(o, "session_id"); break;
            case "stream_event" when o.TryGetProperty("event", out var e):
                if (AgentScanner.Str(e, "type") == "content_block_start" && e.TryGetProperty("content_block", out var b) && AgentScanner.Str(b, "type") == "text") Say("\n\n");
                if (e.TryGetProperty("delta", out var d) && AgentScanner.Str(d, "type") == "text_delta") { Doing = ""; Say(AgentScanner.Str(d, "text")); }
                break;
            case "assistant" when o.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var content):
                foreach (var p in AgentScanner.Parts(content)) if (AgentScanner.Str(p, "type") == "tool_use" && p.TryGetProperty("input", out var input)) Doing = AgentScanner.Describe(AgentScanner.Str(p, "name"), input);
                break;
            case "result":
                bool failed = AgentScanner.Str(o, "subtype") != "success" || o.TryGetProperty("is_error", out var bad) && bad.ValueKind == JsonValueKind.True;
                if (failed) _error = new[] { AgentScanner.Str(o, "result"), o.TryGetProperty("errors", out var es) && es.ValueKind == JsonValueKind.Array ? string.Join("\n", es.EnumerateArray().Select(x => x.ToString())) : "", AgentScanner.Str(o, "subtype") }.First(x => x != "");
                else if (Reply == "") Say(AgentScanner.Str(o, "result"));
                break;
        }
    }

    void TakeCodex(JsonElement o)
    {
        var item = o.TryGetProperty("item", out var i) ? i : default;
        switch (AgentScanner.Str(o, "type"))
        {
            case "thread.started": Id = AgentScanner.Str(o, "thread_id"); break;
            case "item.completed" when AgentScanner.Str(item, "type") == "agent_message": Doing = ""; Say("\n\n" + AgentScanner.Str(item, "text")); break;
            case "item.started" when AgentScanner.Str(item, "type") == "command_execution": Doing = AgentScanner.Describe("執行指令", item); break;
            case "turn.failed" when o.TryGetProperty("error", out var e): _error = Inner(AgentScanner.Str(e, "message")); break;
        }
    }
    void Say(string text) { lock (_lock) _reply.Append(text); }

    /// <summary>Codex 的錯誤有時是包在字串裡的 JSON。</summary>
    static string Inner(string s)
    {
        try { if (s.StartsWith('{')) { using var d = JsonDocument.Parse(s); if (d.RootElement.TryGetProperty("error", out var e) && AgentScanner.Str(e, "message") is { Length: > 0 } m) return m; } } catch (JsonException) { }
        return s != "" ? s : "Codex 回報失敗，沒有說明原因";
    }

    string Explain(string error) => error switch
    {
        _ when error.Contains("/login", StringComparison.OrdinalIgnoreCase) || error.Contains("codex login", StringComparison.OrdinalIgnoreCase) || error.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase)
            => $"{request.Tool} 還沒登入，或登入過期了。請在終端機執行 {(request.Tool == "Codex" ? "codex login" : "claude")}，登入後再試。\n\n{error}",
        _ when error.Contains("No conversation found", StringComparison.OrdinalIgnoreCase) => "找不到這段對話，可能已經被刪掉。\n\n" + error,
        _ => error,
    };

    // ---- 找指令和模型 ----
    static string[] _models = [];

    /// <summary>接續時 Codex 會沿用當初的模型，但帳號可能已經不能用它；先查清單，不能用就換成第一個可用的。</summary>
    async Task<string> CodexModelAsync(CancellationToken ct)
    {
        if (request.Model == "") return "";
        if (_models.Length == 0)
        {
            var all = new List<string>();
            try
            {
                await StartAsync(["debug", "models"], "", o =>
                {
                    if (o.TryGetProperty("models", out var ms)) all.AddRange(AgentScanner.Parts(ms).Where(m => AgentScanner.Str(m, "visibility") == "list").Select(m => AgentScanner.Str(m, "slug")));
                }, ct);
            }
            catch (IOException) { } // 查不到就照原本的模型問
            _models = [.. all];
        }
        if (_models.Length == 0 || _models.Contains(request.Model)) return "";
        Note = $"原本的模型 {request.Model} 現在不能用，改用 {_models[0]}";
        return _models[0];
    }
    internal static void ForgetModels() => _models = [];

    static string? Locate(string tool) => tool == "Codex" ? CodexApp() ?? OnPath("codex") : OnPath("claude") ?? Existing(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe"));
    static string? Existing(string path) => File.Exists(path) ? path : null;

    static string? OnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            // npm 裝的 claude.cmd 只是轉接，直接用裡面的程式
            string[] files = name == "claude" ? ["claude.exe", @"node_modules\@anthropic-ai\claude-code\bin\claude.exe", "claude.cmd"] : [name + ".exe", name + ".cmd"];
            if (files.Select(f => Existing(Path.Combine(dir, f))).FirstOrDefault(f => f is not null) is { } found) return found;
        }
        return null;
    }

    /// <summary>Codex 桌面版內附的指令會跟著更新，通常比另外裝的新，優先用它。</summary>
    static string? CodexApp()
    {
        using var all = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        foreach (var name in all?.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)).OrderDescending() ?? Enumerable.Empty<string>())
        {
            using var k = all!.OpenSubKey(name);
            if (k?.GetValue("PackageRootFolder") is string root && Existing(Path.Combine(root, @"app\resources\codex.exe")) is { } found) return found;
        }
        return null;
    }

    [GeneratedRegex(@"^sandbox\s*=\s*[""'](elevated|unelevated)[""']")] private static partial Regex SandboxMode();
    [GeneratedRegex(@"^[\w.:/-]+$")] private static partial Regex ModelName();
}
