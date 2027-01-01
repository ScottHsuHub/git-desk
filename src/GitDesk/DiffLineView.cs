using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace GitDesk;

/// <summary>一行 diff 只用一個元件直接畫出來，比每行排好幾個 TextBlock 省掉大部分版面計算。</summary>
public sealed class DiffLineView : FrameworkElement
{
    const double NumberWidth = 52, TextLeft = 2 * NumberWidth + 24, RowHeight = 18;
    static readonly Typeface Face = new(new FontFamily("Consolas, Microsoft JhengHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Brush Muted = Frozen("#5B6875"), Normal = Frozen("#1F2933"), HunkText = Frozen("#44566B");

    FormattedText? _text;

    public DiffLineView()
    {
        DataContextChanged += (_, _) => { _text = null; InvalidateMeasure(); InvalidateVisual(); };
    }

    static Brush Frozen(string c) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c)); b.Freeze(); return b; }

    FormattedText Make(string s, Brush b) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 13, b, VisualTreeHelper.GetDpi(this).PixelsPerDip) { MaxLineCount = 1 };

    protected override Size MeasureOverride(Size available)
    {
        if (DataContext is not DiffLine l) return new(0, RowHeight);
        _text ??= Make(l.Text, l.Kind switch { LineKind.Hunk => HunkText, LineKind.Meta => Muted, _ => Normal });
        return new(TextLeft + _text.WidthIncludingTrailingWhitespace + 12, RowHeight);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not DiffLine l || _text is null) return;
        Number(dc, l.OldNo, NumberWidth);
        Number(dc, l.NewNo, 2 * NumberWidth);
        if (l.Kind is LineKind.Added or LineKind.Removed) dc.DrawText(Make(l.Kind == LineKind.Added ? "+" : "-", Normal), new(2 * NumberWidth + 8, 1));
        dc.DrawText(_text, new(TextLeft, 1));
    }

    void Number(DrawingContext dc, int? n, double right)
    {
        if (n is null) return;
        var t = Make(n.Value.ToString(), Muted);
        dc.DrawText(t, new(right - t.Width, 1));
    }
}
