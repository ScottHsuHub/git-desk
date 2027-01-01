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
    public List<string>? GroupOrder { get; set; }
    public bool? CustomRepoOrder { get; set; }
    public List<string> Tabs { get; set; } = [];
    public string? ActiveTab { get; set; }
    /// <summary>使用者選擇不要再提醒的版本。</summary>
    public string? SkipVersion { get; set; }
    bool _readOnly;

    /// <summary>回傳目前所有分組的顯示順序：有自訂順序就照自訂，其餘依名稱排序。</summary>
    public List<string> OrderedGroups()
    {
        var existing = Repos.Select(r => r.Group).Distinct().ToList();
        var set = existing.ToHashSet();
        var result = new List<string>(existing.Count);
        if (GroupOrder is not null)
            foreach (var g in GroupOrder)
                if (set.Remove(g)) result.Add(g);
        foreach (var g in set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) result.Add(g);
        return result;
    }

    public void MoveGroup(string fromGroup, string toGroup, bool after)
    {
        if (fromGroup == toGroup) return;
        var order = OrderedGroups();
        if (!order.Remove(fromGroup)) return;
        int idx = order.IndexOf(toGroup);
        if (idx < 0) order.Add(fromGroup);
        else order.Insert(after ? idx + 1 : idx, fromGroup);
        GroupOrder = order;
    }

    public void MoveRepo(RepoEntry from, string targetGroup, RepoEntry? targetRepo, bool after)
    {
        if (CustomRepoOrder != true)
        {
            var groupRank = OrderedGroups().Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i);
            Repos = Repos
                .OrderBy(r => groupRank.GetValueOrDefault(r.Group, int.MaxValue))
                .ThenBy(r => Path.GetFileName(r.Path), StringComparer.OrdinalIgnoreCase)
                .ToList();
            CustomRepoOrder = true;
        }
        if (targetRepo == from && from.Group == targetGroup) return;
        from.Group = targetGroup;
        if (GroupOrder is not null && !GroupOrder.Contains(targetGroup)) GroupOrder.Add(targetGroup);
        Repos.Remove(from);
        if (targetRepo is not null && targetRepo != from && Repos.IndexOf(targetRepo) is >= 0 and var idx)
        {
            Repos.Insert(after ? idx + 1 : idx, from);
            return;
        }
        int lastInGroup = Repos.FindLastIndex(r => r.Group == targetGroup);
        if (lastInGroup >= 0) Repos.Insert(lastInGroup + 1, from);
        else Repos.Add(from);
    }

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

    public int AddFolder(string folder)
    {
        if (IsRepo(folder)) return Add(folder) ? 1 : 0;
        var opt = new EnumerationOptions { IgnoreInaccessible = true };
        return Directory.EnumerateDirectories(folder, "*", opt).Count(d => IsRepo(d) && Add(d));
    }

    public bool Add(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Repos.Any(r => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return false;
        Repos.Add(new() { Path = path, Group = Path.GetFileName(Path.GetDirectoryName(path)) is { Length: > 0 } g ? g : "未分組" });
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
