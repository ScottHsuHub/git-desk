using System.IO;
using System.Text.Json;
using System.Xml.Linq;

namespace GitDesk;

public sealed class RepoEntry
{
    public string Path { get; set; } = "";
    public string Group { get; set; } = "";
    /// <summary>分支圖只看這些 ref；有值時 Hidden 先不管。</summary>
    public List<string>? Only { get; set; }
    public List<string>? Hidden { get; set; }
}

public sealed class Settings
{
    public List<RepoEntry> Repos { get; set; } = [];
    /// <summary>自己建立的分組，沒有專案時也要留著；照上層資料夾自動產生的分組，空了就不再顯示。</summary>
    public List<string>? Groups { get; set; }
    public List<string>? GroupOrder { get; set; }
    /// <summary>有值代表拖曳調整過專案順序，照 Repos 的順序排；沒有就照名稱排。</summary>
    public bool? CustomRepoOrder { get; set; }
    public List<string> Tabs { get; set; } = [];
    public string? ActiveTab { get; set; }
    /// <summary>專案清單側欄收起來了。</summary>
    public bool? HideRepos { get; set; }
    /// <summary>使用者選擇不要再提醒的版本。</summary>
    public string? SkipVersion { get; set; }
    bool _readOnly;
    public const string Ungrouped = "未分組";

    /// <summary>所有分組的顯示順序，包含空的：有自訂順序就照自訂，其餘依名稱排序。</summary>
    public List<string> OrderedGroups()
    {
        var all = Repos.Select(r => r.Group).Concat(Groups ?? []).ToHashSet();
        var result = (GroupOrder ?? []).Where(all.Remove).ToList();
        return [.. result, .. all.Order(StringComparer.OrdinalIgnoreCase)];
    }

    public void AddGroup(string name)
    {
        if (Groups?.Contains(name) != true) (Groups ??= []).Add(name);
        if (GroupOrder?.Contains(name) == false) GroupOrder.Add(name);
    }

    public void RenameGroup(string from, string to)
    {
        foreach (var r in Repos.Where(r => r.Group == from)) r.Group = to;
        foreach (var list in new[] { Groups, GroupOrder }) if (list?.IndexOf(from) is >= 0 and var i) list[i] = to;
        AddGroup(to);
    }

    /// <summary>刪除分組；裡面的專案移到「未分組」，不會從清單消失。</summary>
    public void RemoveGroup(string name)
    {
        MoveRepos(Repos.Where(r => r.Group == name).ToList(), Ungrouped, null, true);
        Groups?.Remove(name);
        GroupOrder?.Remove(name);
    }

    public void MoveGroup(string from, string to, bool after)
    {
        if (from == to) return;
        var order = OrderedGroups();
        if (!order.Remove(from)) return;
        int at = order.IndexOf(to);
        order.Insert(at < 0 ? order.Count : after ? at + 1 : at, from);
        GroupOrder = order;
    }

    /// <summary>把專案移到分組裡；有指定 target 就放在它的前面或後面，之後改照自訂順序排。</summary>
    public void MoveRepos(IReadOnlyList<RepoEntry> from, string group, RepoEntry? target, bool after)
    {
        if (target is null) from = from.Where(r => r.Group != group).ToList();
        else if (from.Contains(target)) return;
        else if (CustomRepoOrder != true)
        {
            Repos = Repos.OrderBy(r => Path.GetFileName(r.Path), StringComparer.OrdinalIgnoreCase).ToList();
            CustomRepoOrder = true;
        }
        foreach (var r in from) { KeepGroup(r); r.Group = group; }
        if (GroupOrder?.Contains(group) == false) GroupOrder.Add(group);
        Repos.RemoveAll(from.Contains);
        int at = target is null ? Repos.Count : Repos.IndexOf(target) + (after ? 1 : 0);
        Repos.InsertRange(at, from);
    }

    public void Remove(RepoEntry r) { KeepGroup(r); Repos.Remove(r); }

    /// <summary>專案離開分組前先記下分組，自己取名的分組才不會因為空了就消失。</summary>
    void KeepGroup(RepoEntry r) { if (r.Group != Ungrouped && r.Group != AutoGroup(r.Path)) AddGroup(r.Group); }

    static string AutoGroup(string path) => Path.GetFileName(Path.GetDirectoryName(path)) is { Length: > 0 } g ? g : Ungrouped;

    static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".git-desk", "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>不讀也不寫設定檔，測試用。</summary>
    public static Settings InMemory() => new() { _readOnly = true };

    public static Settings Load(bool readOnly = false)
    {
        var s = File.Exists(FilePath) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new() : new();
        s._readOnly = readOnly;
        if (File.Exists(FilePath)) return s;
        var xml = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Atlassian", "SourceTree", "bookmarks.xml");
        try { if (File.Exists(xml)) s.ImportSourceTree(XDocument.Load(xml)); }
        catch (System.Xml.XmlException) { } // SourceTree 的檔案壞了就從空清單開始
        return s;
    }

    /// <summary>匯入 SourceTree 書籤，並補上同一層資料夾裡沒加進 SourceTree 的 repo。</summary>
    public void ImportSourceTree(XDocument doc)
    {
        var paths = doc.Descendants("Path").Select(e => e.Value).Where(IsRepo).ToList();
        foreach (var p in paths) Add(p);
        foreach (var root in paths.GroupBy(p => Path.GetDirectoryName(p)!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            AddFolder(root.Key);
    }

    /// <summary>加入一個 repo，或資料夾下一層的所有 repo；沒有指定分組就用上層資料夾的名稱。</summary>
    public int AddFolder(string folder, string? group = null)
    {
        if (IsRepo(folder)) return Add(folder, group) ? 1 : 0;
        var opt = new EnumerationOptions { IgnoreInaccessible = true };
        return Directory.EnumerateDirectories(folder, "*", opt).Count(d => IsRepo(d) && Add(d, group));
    }

    public bool Add(string path, string? group = null)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Repos.Any(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return false;
        Repos.Add(new() { Path = path, Group = group ?? AutoGroup(path) });
        return true;
    }

    // worktree 的 .git 是檔案，不是資料夾
    public static bool IsRepo(string p) => Path.Exists(Path.Combine(p, ".git"));

    public void Save()
    {
        if (_readOnly) return;
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(FilePath + ".tmp", FilePath, true);
    }
}
