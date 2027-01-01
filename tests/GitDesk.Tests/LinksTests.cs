using GitDesk;
using Xunit;

public sealed class LinksTests
{
    const string Lab = "https://git.example.com/team/app", Hub = "https://github.com/team/app";
    static string Show(string text, string? web) => string.Join(" | ", Links.Find(text, web, n => n is "other").Select(l => $"{text.Substring(l.Start, l.Length)}={l.Url.Replace("https://git.example.com/", "").Replace("https://github.com/", "")}"));

    [Theory]
    // 一般寫法，前後緊接中文、括號都要認得
    [InlineData("#12 修正", "#12=team/app/-/issues/12")]
    [InlineData("修正#12匯出", "#12=team/app/-/issues/12")]
    [InlineData("#846[上線] (#7, #8)", "#846=team/app/-/issues/846 | #7=team/app/-/issues/7 | #8=team/app/-/issues/8")]
    [InlineData("(#37-#39)", "#37=team/app/-/issues/37 | #39=team/app/-/issues/39")]
    // 分支名稱裡的編號是這個專案的 issue，不是叫 feature 的專案
    [InlineData("Merge branch 'feature/#12' into 'develop'", "#12=team/app/-/issues/12")]
    [InlineData("origin/feature/#12-login、feature/abc#3、fix-#4", "#12=team/app/-/issues/12 | #3=team/app/-/issues/3 | #4=team/app/-/issues/4")]
    // MR 和別的專案
    [InlineData("See merge request team/app!45", "!45=team/app/-/merge_requests/45")]
    [InlineData("See merge request fork/sub/app!45，另見 !6", "fork/sub/app!45=fork/sub/app/-/merge_requests/45 | !6=team/app/-/merge_requests/6")]
    [InlineData("other#3 team/lib#4", "other#3=team/other/-/issues/3 | team/lib#4=team/lib/-/issues/4")]
    // 網址整段算一個連結，句尾標點不算
    [InlineData("見 https://git.example.com/team/app/-/issues/9#note_1。", "https://git.example.com/team/app/-/issues/9#note_1=team/app/-/issues/9#note_1")]
    // 不是編號的
    [InlineData("[TKT#2300] C#7 &#123; #0 #12ab #20270101 注意!2 個 done!3", "")]
    public void Finds_gitlab_numbers(string text, string expected) => Assert.Equal(expected, Show(text, Lab));

    [Fact]
    public void Follows_the_remote()
    {
        Assert.Equal("#12=team/app/issues/12", Show("#12 team/app!4 !5", Hub));
        Assert.Equal("", Show("#12 !3 team/app!4", null)); // 沒有遠端就不知道要連去哪
        Assert.Equal("issue other#3", Links.Find("other#3", Lab, _ => true).Single().Title);
    }
}
