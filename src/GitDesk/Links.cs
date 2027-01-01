using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GitDesk;

/// <summary>文字裡可以點的一段。Title 是選單上的名稱，一般網址沒有。</summary>
public sealed record TextLink(int Start, int Length, string Url, string? Title);

/// <summary>找出 commit 訊息裡的 issue、MR 編號和網址。</summary>
static partial class Links
{
    // 網址先比對，裡面的 # 才不會被當成編號。前面緊接英數字的（例如 C#7）要看那個字是不是專案名稱
    // 建置時就產生程式碼；RegexOptions.Compiled 要在第一次使用時現場編譯，會拖慢開專案
    [GeneratedRegex(
        @"(?<url>https?://[^\s<>""'`（）「」【】，。、；：]+)"
        + @"|(?:(?<![A-Za-z0-9_./&-])(?<path>[A-Za-z0-9_][A-Za-z0-9_./-]*)|(?<![A-Za-z0-9_&#]))(?<kind>[#!])(?<no>[1-9][0-9]{0,6})(?![A-Za-z0-9_])",
        RegexOptions.ExplicitCapture)]
    private static partial Regex Pattern();

    /// <param name="web">專案的網頁位置；沒有遠端就是 null，只找網址。</param>
    /// <param name="known">這個名稱是不是清單裡的專案，用來分辨「別的專案#12」和其他系統的單號。</param>
    public static List<TextLink> Find(string text, string? web, Func<string, bool> known)
    {
        var list = new List<TextLink>();
        bool gitHub = web is not null && new Uri(web).Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);
        foreach (Match m in Pattern().Matches(text))
        {
            if (m.Groups["url"].Success)
            {
                var url = m.Value.TrimEnd('.', ',', ':', ';', '!', '?', ')', ']', '*');
                if (Uri.TryCreate(url, UriKind.Absolute, out _)) list.Add(new(m.Index, url.Length, url, null));
                continue;
            }
            if (web is null) continue;
            string path = m.Groups["path"].Value, no = m.Groups["no"].Value;
            bool mr = m.Groups["kind"].Value == "!";
            if (mr && (gitHub || path == "" && m.Index > 0 && !char.IsWhiteSpace(text[m.Index - 1]) && !"([（【「,，、:：".Contains(text[m.Index - 1]))) continue; // 「注意!2 個」不是 MR
            if (Project(web, path, mr, known) is not { } project) continue;
            bool own = project == web;
            int start = own ? m.Groups["kind"].Index : m.Index, end = m.Index + m.Length;
            list.Add(new(start, end - start, $"{project}{(gitHub ? "" : "/-")}/{(mr ? "merge_requests" : "issues")}/{no}", $"{(mr ? "MR" : "issue")} {text[start..end]}"));
        }
        return list;
    }

    /// <summary>編號屬於哪個專案；不是專案的編號就回傳 null。</summary>
    static string? Project(string web, string path, bool mr, Func<string, bool> known)
    {
        if (path == "" || path[^1] is '/' or '-' or '.') return web; // 分支名稱 feature/#12
        if (!path.Contains('/')) return known(path) ? $"{web[..web.LastIndexOf('/')]}/{path}" : null; // TKT#12 是別的系統的單號
        var u = new Uri(web);
        var full = $"{u.Scheme}://{u.Authority}/{path}";
        if (full.Equals(web, StringComparison.OrdinalIgnoreCase)) return web;
        // GitLab 的合併訊息會寫「群組/專案!45」；feature/abc#12 則是分支名稱
        return mr || path.StartsWith(u.AbsolutePath.Trim('/').Split('/')[0] + "/", StringComparison.OrdinalIgnoreCase) ? full : web;
    }
}

/// <summary>唯讀文字，可以選取複製，裡面的編號和網址可以點。不用 RichTextBox：光是換成它，切換專案就要多 0.1 秒。</summary>
public sealed class LinkText : TextBox
{
    internal Func<string, List<TextLink>> Find = _ => [];
    internal Action<string> Open = _ => { };
    internal List<TextLink> Links { get; private set; } = [];
    LinkLayer? _layer;

    public LinkText()
    {
        IsReadOnly = true;
        SizeChanged += (_, _) => Redraw();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => Redraw()));
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _layer = GetTemplateChild("PART_Links") as LinkLayer;
        if (_layer is not null) _layer.Owner = this;
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        bool had = Links.Count > 0;
        Links = Find(Text);
        base.OnTextChanged(e);
        if (had || Links.Count > 0) Redraw();
    }

    // 等文字排好版才知道連結的位置
    void Redraw() { if (_layer is { } l) Dispatcher.InvokeAsync(l.InvalidateVisual, System.Windows.Threading.DispatcherPriority.Loaded); }

    TextLink? At(Point p) => Links.Count > 0 && GetCharacterIndexFromPoint(p, false) is >= 0 and var i ? Links.Find(l => i >= l.Start && i < l.Start + l.Length) : null;

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        var l = At(e.GetPosition(this));
        ForceCursor = l is not null;
        Cursor = l is null ? null : Cursors.Hand;
        ToolTip = l is null ? null : "在瀏覽器開啟\n" + l.Url;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        // 拖曳選取文字時放開滑鼠，不算點連結
        if (SelectionLength == 0 && At(e.GetPosition(this)) is { } l) Open(l.Url);
    }
}

/// <summary>在連結下面畫底色和底線。只畫看得到的那幾行，訊息再長也一樣快。</summary>
public sealed class LinkLayer : FrameworkElement
{
    internal LinkText? Owner;
    public LinkLayer() { IsHitTestVisible = false; ClipToBounds = true; }

    protected override void OnRender(DrawingContext dc)
    {
        if (Owner is not { Links.Count: > 0 } t) return;
        int firstLine = t.GetFirstVisibleLineIndex(), lastLine = t.GetLastVisibleLineIndex();
        if (firstLine < 0 || lastLine < 0) return; // 還沒排版
        int first = t.GetCharacterIndexFromLineIndex(firstLine);
        int last = t.GetCharacterIndexFromLineIndex(lastLine) + t.GetLineLength(lastLine);
        var pen = new Pen(Draw.Res("Accent"), 1.2);
        var at = t.TransformToVisual(this);
        foreach (var l in t.Links)
        {
            if (l.Start + l.Length <= first || l.Start >= last) continue;
            // 網址可能折成好幾行，每一行各畫一段
            for (int i = l.Start, end = l.Start + l.Length; i < end;)
            {
                int line = t.GetLineIndexFromCharacterIndex(i), stop = Math.Min(end, t.GetCharacterIndexFromLineIndex(line) + t.GetLineLength(line));
                if (stop <= i) break;
                Rect a = t.GetRectFromCharacterIndex(i), b = t.GetRectFromCharacterIndex(stop - 1, true);
                i = stop;
                if (a.IsEmpty || b.IsEmpty) continue;
                var r = at.TransformBounds(new Rect(a.TopLeft, b.BottomRight));
                dc.PushOpacity(0.12); dc.DrawRoundedRectangle(Draw.Res("Accent"), null, new(r.X - 1, r.Y, r.Width + 2, r.Height), 2, 2); dc.Pop();
                dc.DrawLine(pen, new(r.X, r.Bottom - 1), new(r.Right, r.Bottom - 1));
            }
        }
    }
}
