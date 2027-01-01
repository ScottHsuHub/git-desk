using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GitDesk;

static class Draw
{
    public static readonly Typeface Ui = new(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface UiBold = new(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static Brush Brush(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }
    public static Pen Pen(Brush b, double w, bool dash = false)
    {
        var p = new Pen(b, w); if (dash) p.DashStyle = new DashStyle([2, 2], 0);
        p.Freeze(); return p;
    }
    public static FormattedText Text(Visual v, string s, Typeface f, double size, Brush b) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, b, VisualTreeHelper.GetDpi(v).PixelsPerDip) { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
}

/// <summary>畫一列分支圖。每列各畫各的，上下列的線在邊界剛好接起來，所以能配合虛擬化清單。</summary>
public sealed class GraphCell : FrameworkElement
{
    public const double Lane = 14, RowHeight = 26, Pad = 10;
    static readonly Brush[] Colors = new[] { "#1F6FC4", "#C2410C", "#15803D", "#9333C4", "#B7791F", "#0E7C86", "#C0267A", "#5B5BD6", "#6B7280" }.Select(Draw.Brush).ToArray();
    static readonly Pen[] Pens = Colors.Select(b => Draw.Pen(b, 2)).ToArray();
    static readonly Brush PendingBrush = Draw.Brush("#7B8794");
    static readonly Pen PendingPen = Draw.Pen(PendingBrush, 2, true), PendingRing = Draw.Pen(PendingBrush, 2), White = Draw.Pen(Brushes.White, 1.5);

    public GraphCell() { DataContextChanged += (_, _) => InvalidateVisual(); SizeChanged += (_, _) => InvalidateVisual(); }

    static double X(int lane) => Pad + lane * Lane;
    static Pen PenOf(int c) => c == GraphBuilder.Pending ? PendingPen : Pens[c % Pens.Length];

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not CommitRow { Graph: { } g } row) return;
        double h = ActualHeight; // 顯示比例不是整數時，實際列高會和設定值差一點，用實際的才不會有縫
        // 上下各多畫一點蓋過列界，反鋸齒才不會在兩列之間留下細縫；左右仍然限制在欄位內
        dc.PushClip(new RectangleGeometry(new(0, -1, ActualWidth, h + 2)));
        foreach (var l in g.Lines)
        {
            var pen = PenOf(l.Color);
            double y0 = l.Half == 2 ? h / 2 : -0.8, y1 = l.Half == 1 ? h / 2 : h + 0.8;
            if (l.From == l.To) { dc.DrawLine(pen, new(X(l.From), y0), new(X(l.To), y1)); continue; }
            var geo = new StreamGeometry();
            using (var c = geo.Open())
            {
                c.BeginFigure(new(X(l.From), y0), false, false);
                double mid = (y0 + y1) / 2;
                c.BezierTo(new(X(l.From), l.Half == 2 ? y0 : mid + 2), new(X(l.To), l.Half == 1 ? y1 : mid - 2), new(X(l.To), y1), true, true);
            }
            geo.Freeze();
            dc.DrawGeometry(null, pen, geo);
        }
        var p = new Point(X(g.Column), h / 2);
        if (row.Hash is null) { dc.DrawEllipse(Brushes.White, PendingRing, p, 5, 5); return; }
        var brush = Colors[g.Color % Colors.Length];
        if (row.Refs.Any(r => r.Current)) dc.DrawEllipse(Brushes.White, Draw.Pen(brush, 3), p, 5.5, 5.5); // 目前所在的 commit
        else dc.DrawEllipse(brush, White, p, row.Parents.Length > 1 ? 4 : 5, row.Parents.Length > 1 ? 4 : 5);
    }
}

/// <summary>分支、標籤的小牌子加上 commit 標題。</summary>
public sealed class SubjectCell : FrameworkElement
{
    static readonly Brush Ink = Draw.Brush("#1F2933"), LocalBg = Draw.Brush("#1F5FA8"), RemoteBg = Draw.Brush("#DCE8F3"), RemoteInk = Draw.Brush("#1B4D84"),
        TagBg = Draw.Brush("#FFF0C2"), TagInk = Draw.Brush("#6B4700"), HeadBg = Draw.Brush("#1F2933"), Pending = Draw.Brush("#5B6875");

    public SubjectCell() { ClipToBounds = true; Height = GraphCell.RowHeight; DataContextChanged += (_, _) => InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not CommitRow row || ActualWidth < 10) return;
        dc.DrawRectangle(Brushes.Transparent, null, new(0, 0, ActualWidth, ActualHeight)); // 整格都能感應滑鼠
        double x = 0;
        int shown = 0;
        foreach (var r in row.Refs.OrderByDescending(r => r.Current).ThenBy(r => r.Kind))
        {
            var (bg, ink) = r.Kind switch { RefKind.Head => (HeadBg, Brushes.White), RefKind.Local => (LocalBg, Brushes.White), RefKind.Remote => (RemoteBg, RemoteInk), _ => (TagBg, TagInk) };
            bool more = x > ActualWidth * 0.55;
            var t = Draw.Text(this, more ? $"+{row.Refs.Length - shown}" : (r.Current ? "✓ " : "") + r.Name, r.Current ? Draw.UiBold : Draw.Ui, 11, ink);
            t.MaxTextWidth = Math.Max(40, ActualWidth * 0.45);
            dc.DrawRoundedRectangle(bg, null, new(x, 5, t.Width + 10, 16), 3, 3);
            dc.DrawText(t, new(x + 5, 13 - t.Height / 2));
            x += t.Width + 14;
            shown++;
            if (more) break;
        }
        if (ActualWidth - x < 12) return;
        var s = Draw.Text(this, row.Subject, Draw.Ui, 13, row.Hash is null ? Pending : Ink);
        s.MaxTextWidth = ActualWidth - x;
        dc.DrawText(s, new(x, 13 - s.Height / 2));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo i) { base.OnRenderSizeChanged(i); InvalidateVisual(); }
}
