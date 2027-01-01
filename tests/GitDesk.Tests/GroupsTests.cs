using System.IO;
using System.Text.Json;
using GitDesk;
using Xunit;

public class GroupsTests
{
    static Settings Make(params string[] paths)
    {
        var s = Settings.InMemory();
        foreach (var p in paths) Assert.True(s.Add(p));
        return s;
    }
    static RepoEntry R(Settings s, string name) => s.Repos.Single(r => Path.GetFileName(r.Path) == name);
    static string Names(Settings s, string group) => string.Join(",", s.Repos.Where(r => r.Group == group).Select(r => Path.GetFileName(r.Path)));

    [Fact]
    public void Own_groups_stay_when_empty_but_folder_groups_disappear()
    {
        var s = Make(@"C:\code\a", @"C:\code\b");
        Assert.Equal(["code"], s.OrderedGroups());
        s.AddGroup("客戶甲"); s.AddGroup("客戶甲");
        Assert.Equal(["code", "客戶甲"], s.OrderedGroups());
        s.MoveRepos([R(s, "a"), R(s, "b")], "客戶甲", null, true);
        Assert.Equal(["客戶甲"], s.OrderedGroups()); Assert.Null(s.CustomRepoOrder);
        s.MoveRepos([R(s, "a")], "客戶乙", null, true); s.Remove(R(s, "a")); s.Remove(R(s, "b"));
        Assert.Equal(["客戶乙", "客戶甲"], s.OrderedGroups().Order(StringComparer.Ordinal)); Assert.Empty(s.Repos);
    }

    [Fact]
    public void Rename_and_remove_keep_projects_and_position()
    {
        var s = Make(@"C:\x\a", @"C:\y\b", @"C:\z\c");
        s.MoveGroup("z", "x", false); Assert.Equal(["z", "x", "y"], s.OrderedGroups());
        s.RenameGroup("x", "公司"); Assert.Equal(["z", "公司", "y"], s.OrderedGroups()); Assert.Equal("公司", R(s, "a").Group);
        s.RemoveGroup("公司"); Assert.Equal(["z", "y", "未分組"], s.OrderedGroups()); Assert.Equal(3, s.Repos.Count); Assert.Equal("a", Names(s, "未分組"));
        s.AddGroup("空的"); s.RemoveGroup("空的"); Assert.DoesNotContain("空的", s.OrderedGroups());
        s.MoveGroup("y", "沒有這個", true); s.MoveGroup("沒有這個", "y", true); Assert.Equal(["z", "未分組", "y"], s.OrderedGroups());
    }

    [Fact]
    public void Dropping_next_to_a_project_sets_the_order()
    {
        var s = Make(@"C:\x\d", @"C:\x\a", @"C:\x\c", @"C:\y\b", @"C:\y\e");
        s.MoveRepos([R(s, "b"), R(s, "e")], "x", R(s, "c"), false); Assert.Equal("a,b,e,c,d", Names(s, "x"));
        s.MoveRepos([R(s, "a"), R(s, "c")], "x", R(s, "d"), true); Assert.Equal("b,e,d,a,c", Names(s, "x"));
        s.MoveRepos([R(s, "a"), R(s, "b")], "x", R(s, "a"), true); Assert.Equal("b,e,d,a,c", Names(s, "x")); // 放在自己身上不動
        s.MoveRepos([R(s, "b")], "y", null, true); s.MoveRepos([R(s, "a")], "y", null, true); Assert.Equal("b,a", Names(s, "y")); Assert.Equal("e,d,c", Names(s, "x"));
    }

    [Fact]
    public void Old_settings_load_and_new_ones_round_trip()
    {
        var old = JsonSerializer.Deserialize<Settings>("""{"Repos":[{"Path":"C:\\x\\b","Group":"自己取的"},{"Path":"C:\\x\\a","Group":"x"}],"Tabs":[]}""")!;
        Assert.Equal(["x", "自己取的"], old.OrderedGroups());
        old.MoveRepos([R(old, "b")], "x", null, true); Assert.Equal(["x", "自己取的"], old.OrderedGroups()); // 舊版建立的分組，空了也留著
        var again = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(old))!;
        Assert.Equal(old.OrderedGroups(), again.OrderedGroups());
    }

    [Fact]
    public void Add_folder_into_a_group()
    {
        using var r = new TempRepo(); foreach (var n in new[] { "many/a", "many/b" }) r.Run("init", "-q", Path.Combine(r.Root, n));
        var s = Settings.InMemory();
        Assert.Equal(2, s.AddFolder(Path.Combine(r.Root, "many"), "客戶甲")); Assert.Equal("a,b", Names(s, "客戶甲"));
        Assert.Equal(0, s.AddFolder(Path.Combine(r.Root, "many"), "別組")); Assert.Equal(1, s.AddFolder(r.Dir)); Assert.Equal(Path.GetFileName(r.Root), R(s, "work").Group);
    }
}
