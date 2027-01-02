using GitDesk;
using Xunit;

public class PillTests
{
    static RefLabel T(string n) => new(RefKind.Tag, n);
    static RefLabel L(string n, bool current = false) => new(RefKind.Local, n, current);
    static RefLabel O(string n) => new(RefKind.Remote, "origin/" + n);
    static readonly RefLabel[] Busy = [O("staging"), O("main"), O("deploy_batch"), O("deploy"), L("staging"), L("main"), L("deploy", true), T("v2.0.7-rc.2"), T("v2.0.7")];

    static SubjectCell.Arranged At(double width, params RefLabel[] refs)
    {
        var a = SubjectCell.Arrange(refs, 400, width, (s, _) => s.Length * 6);
        Assert.Equal(refs.Select(r => r.Full).Order(), a.Pills.Select(p => p.Ref.Full).Order()); // 一個都不能少
        Assert.All(a.Pills, p => Assert.True(p.X + p.Width <= width, $"{p.Text} 超出欄位")); // 畫到欄位外等於沒畫
        foreach (var line in a.Pills.GroupBy(p => p.Line)) Assert.All(line.Zip(line.Skip(1)), p => Assert.True(p.First.X + p.First.Width < p.Second.X)); // 不能疊在一起
        Assert.True(a.SubjectLine >= a.Pills.Select(p => p.Line).DefaultIfEmpty().Max());
        return a;
    }

    [Theory]
    [InlineData(150)] [InlineData(300)] [InlineData(609)] [InlineData(1600)]
    public void Every_ref_is_shown_in_full_with_tags_first(double width)
    {
        var a = At(width, Busy);
        Assert.Equal(["v2.0.7", "v2.0.7-rc.2", "✓ deploy", "main", "staging", "origin/deploy", "origin/deploy_batch", "origin/main", "origin/staging"], a.Pills.Select(p => p.Text));
        Assert.Equal(width == 1600, a.SubjectLine == 0); // 放得下就維持一行
    }

    [Fact]
    public void Version_comes_before_deploy_tags() =>
        Assert.Equal(["v0.0.27-rc.5", "deploy/api/1", "deploy/web/2"], At(900, T("deploy/web/2"), T("deploy/api/1"), T("v0.0.27-rc.5")).Pills.Select(p => p.Text));

    [Fact]
    public void Only_a_name_wider_than_the_column_is_cut_and_keeps_its_end()
    {
        var p = At(150, T("deploy/backoffice/test/20261228.5")).Pills.Single();
        Assert.StartsWith("…", p.Text); Assert.EndsWith("/20261228.5", p.Text);
    }

    [Fact]
    public void Many_refs_wrap_and_nothing_is_dropped() => Assert.True(At(600, [.. Enumerable.Range(1, 60).Select(i => T($"v1.{i}.0")), .. Busy]).SubjectLine > 4);

    [Fact]
    public void Plain_rows_keep_their_height() { Assert.Equal(GraphCell.RowHeight, At(500).Height); Assert.Equal(GraphCell.RowHeight, At(700, L("develop", true), O("develop")).Height); }
}
