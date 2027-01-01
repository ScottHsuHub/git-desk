using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GitDesk;

static class Draw
{
    public static readonly Typeface Ui = new(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    public static readonly Typeface UiBold = new(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    public static readonly Typeface UiItalic = new(new FontFamily("Segoe UI, Microsoft JhengHei UI"), FontStyles.Italic, FontWeights.Normal, FontStretches.Normal);

    public static Brush Res(string key)
    {
        if (Application.Current?.TryFindResource(key) is Brush b)
        {
            if (!b.IsFrozen && b.CanFreeze) b.Freeze();
            return b;
        }
        return Brushes.Gray;
    }

    public static Pen Pen(Brush b, double w, bool dash = false)
    {
        var p = new Pen(b, w);
        if (dash) p.DashStyle = new DashStyle([2, 2], 0);
        p.Freeze();
        return p;
    }

    public static FormattedText Text(Visual v, string s, Typeface f, double size, Brush b) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, b, VisualTreeHelper.GetDpi(v).PixelsPerDip) { MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
}

/// <summary>畫一列分支圖。每列各畫各的，上下列的線在邊界剛好接起來，所以能配合虛擬化清單。</summary>
public sealed class GraphCell : FrameworkElement
{
    public const double Lane = 14, RowHeight = 28, Pad = 10;
    static readonly Brush[] Colors = Enumerable.Range(0, 9).Select(i => Draw.Res($"GraphLane{i}")).ToArray();
    static readonly Pen[] Pens = Colors.Select(b => Draw.Pen(b, 2)).ToArray();
    static readonly Pen[] CurrentPens = Colors.Select(b => Draw.Pen(b, 2.5)).ToArray();
    static readonly Pen[] MergePens = Colors.Select(b => Draw.Pen(b, 1.9)).ToArray();
    static readonly Brush PendingBrush = Draw.Res("GraphPending"), SurfaceBrush = Draw.Res("Surface");
    static readonly Pen PendingPen = Draw.Pen(PendingBrush, 2, true), PendingRing = Draw.Pen(PendingBrush, 2), Halo = Draw.Pen(SurfaceBrush, 1.6);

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
        if (row.Hash is null) { dc.DrawEllipse(SurfaceBrush, PendingRing, p, 4.8, 4.8); return; }
        int ci = g.Color % Colors.Length;
        var brush = Colors[ci];
        if (row.Refs.Any(r => r.Current))
        {
            dc.DrawEllipse(SurfaceBrush, CurrentPens[ci], p, 5.5, 5.5); // 目前所在的 commit
            dc.DrawEllipse(brush, null, p, 2.2, 2.2);
        }
        else if (row.Parents.Length > 1)
        {
            dc.DrawEllipse(SurfaceBrush, MergePens[ci], p, 4.6, 4.6); // 合併 commit 以空心環區分
        }
        else
        {
            dc.DrawEllipse(brush, Halo, p, 4.4, 4.4);
        }
    }
}

/// <summary>分支、標籤的小牌子加上 commit 標題。</summary>
public sealed class SubjectCell : FrameworkElement
{
    static readonly Brush Ink = Draw.Res("Ink"), Pending = Draw.Res("Muted"),
        HeadBg = Draw.Res("RefHeadBg"), HeadInk = Draw.Res("RefHeadInk"),
        LocalBg = Draw.Res("RefLocalBg"), LocalInk = Draw.Res("RefLocalInk"),
        RemoteBg = Draw.Res("RefRemoteBg"), RemoteInk = Draw.Res("RefRemoteInk"),
        TagBg = Draw.Res("RefTagBg"), TagInk = Draw.Res("RefTagInk"),
        OverflowBg = Draw.Res("RefOverflowBg");
    static readonly Pen RemotePen = Draw.Pen(Draw.Res("RefRemoteBorder"), 1),
        TagPen = Draw.Pen(Draw.Res("RefTagBorder"), 1),
        OverflowPen = Draw.Pen(Draw.Res("RefOverflowBorder"), 1);

    public SubjectCell() { ClipToBounds = true; Height = GraphCell.RowHeight; DataContextChanged += (_, _) => InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not CommitRow row || ActualWidth < 10) return;
        double h = ActualHeight > 0 ? ActualHeight : GraphCell.RowHeight;
        double midY = h / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new(0, 0, ActualWidth, h)); // 整格都能感應滑鼠
        double x = 0;
        int shown = 0;
        foreach (var r in row.Refs.OrderByDescending(r => r.Current).ThenBy(r => r.Kind))
        {
            bool more = x > ActualWidth * 0.55;
            var (bg, pen, ink) = more
                ? (OverflowBg, OverflowPen, Pending)
                : r.Kind switch
                {
                    RefKind.Head => (HeadBg, (Pen?)null, HeadInk),
                    RefKind.Local => (LocalBg, (Pen?)null, LocalInk),
                    RefKind.Remote => (RemoteBg, RemotePen, RemoteInk),
                    _ => (TagBg, TagPen, TagInk),
                };
            var label = more ? $"+{row.Refs.Length - shown}" : (r.Current ? "✓ " : "") + r.Name;
            var t = Draw.Text(this, label, !more && r.Current ? Draw.UiBold : Draw.Ui, 11, ink);
            t.MaxTextWidth = Math.Max(40, ActualWidth * 0.45);
            double pillW = t.Width + 12, pillH = 18;
            dc.DrawRoundedRectangle(bg, pen, new(x + 0.5, midY - pillH / 2, pillW, pillH), 3.5, 3.5);
            dc.DrawText(t, new(x + 6.5, midY - t.Height / 2));
            x += pillW + 5;
            shown++;
            if (more) break;
        }
        if (x > 0) x += 3;
        if (ActualWidth - x < 12) return;
        var s = Draw.Text(this, row.Subject, row.Hash is null ? Draw.UiItalic : Draw.Ui, 13, row.Hash is null ? Pending : Ink);
        s.MaxTextWidth = ActualWidth - x;
        dc.DrawText(s, new(x, midY - s.Height / 2));
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo i) { base.OnRenderSizeChanged(i); InvalidateVisual(); }
}
