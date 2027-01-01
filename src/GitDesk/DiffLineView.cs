using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GitDesk;

/// <summary>一行 diff 只用一個元件直接畫出來，比每行排好幾個 TextBlock 省掉大部分版面計算。</summary>
public sealed class DiffLineView : FrameworkElement
{
    public const double RowHeight = 20;
    const double NumberWidth = 48, SignLeft = 2 * NumberWidth + 10, GutterRight = 2 * NumberWidth + 24, TextLeft = GutterRight + 8;
    static readonly Typeface Face = new(new FontFamily("Consolas, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface FaceBold = new(new FontFamily("Consolas, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly Brush Muted = Draw.Res("Muted"), Normal = Draw.Res("Ink"), HunkText = Draw.Res("DiffHunkInk"),
        GutterBg = Draw.Res("DiffGutterBg"), AddGutterBg = Draw.Res("DiffAddGutterBg"), DelGutterBg = Draw.Res("DiffDelGutterBg"), HunkGutterBg = Draw.Res("DiffHunkGutterBg"),
        AddSign = Draw.Res("DiffAddSign"), DelSign = Draw.Res("DiffDelSign");
    static readonly Pen GutterPen = Draw.Pen(Draw.Res("DiffGutterLine"), 1), HunkBorderPen = Draw.Pen(Draw.Res("LineSubtle"), 1);

    static double _signDpi;
    static FormattedText? _plusSign, _minusSign;

    FormattedText? _text;

    public DiffLineView()
    {
        DataContextChanged += (_, _) => { _text = null; InvalidateMeasure(); InvalidateVisual(); };
    }

    FormattedText Make(string s, Brush b, double size = 13, Typeface? face = null) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face ?? Face, size, b, VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxLineCount = 1 };

    FormattedText Sign(bool added)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_signDpi != dpi || _plusSign is null || _minusSign is null)
        {
            _signDpi = dpi;
            _plusSign = new("+", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, FaceBold, 13, AddSign, dpi) { MaxLineCount = 1 };
            _minusSign = new("-", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, FaceBold, 13, DelSign, dpi) { MaxLineCount = 1 };
        }
        return added ? _plusSign : _minusSign;
    }

    protected override Size MeasureOverride(Size available)
    {
        if (DataContext is not DiffLine l) return new(0, RowHeight);
        _text ??= Make(l.Text, l.Kind switch { LineKind.Hunk => HunkText, LineKind.Meta => Muted, _ => Normal },
            13, l.Kind == LineKind.Hunk ? FaceBold : Face);
        return new(TextLeft + _text.WidthIncludingTrailingWhitespace + 16, RowHeight);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not DiffLine l || _text is null) return;
        double h = ActualHeight > 0 ? ActualHeight : RowHeight;
        var gbg = l.Kind switch
        {
            LineKind.Added => AddGutterBg,
            LineKind.Removed => DelGutterBg,
            LineKind.Hunk => HunkGutterBg,
            _ => GutterBg,
        };
        dc.DrawRectangle(gbg, null, new(0, 0, GutterRight, h));
        dc.DrawLine(GutterPen, new(GutterRight - 0.5, 0), new(GutterRight - 0.5, h));
        if (l.Kind == LineKind.Hunk)
            dc.DrawLine(HunkBorderPen, new(0, 0.5), new(Math.Max(ActualWidth, TextLeft + _text.Width + 16), 0.5));

        Number(dc, l.OldNo, NumberWidth - 4, h);
        Number(dc, l.NewNo, 2 * NumberWidth - 2, h);
        if (l.Kind is LineKind.Added or LineKind.Removed)
        {
            var sign = Sign(l.Kind == LineKind.Added);
            dc.DrawText(sign, new(SignLeft, (h - sign.Height) / 2));
        }
        dc.DrawText(_text, new(TextLeft, (h - _text.Height) / 2));
    }

    void Number(DrawingContext dc, int? n, double right, double h)
    {
        if (n is null) return;
        var t = Make(n.Value.ToString(), Muted, 11.5);
        dc.DrawText(t, new(right - t.Width, (h - t.Height) / 2));
    }
}
