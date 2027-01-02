using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GitDesk;

/// <summary>搜尋框的一列。Alt 是按 Ctrl+Enter 時做的事。</summary>
public sealed record PaletteItem(string Kind, string Text, string Detail, Action Run, Action? Alt = null)
{
    public override string ToString() => $"{Kind} {Text}";
}

/// <summary>Ctrl+P 叫出的搜尋框：打幾個字就能跳到專案、分支，或執行操作。</summary>
public sealed class Palette : Window
{
    internal readonly TextBox Input = new() { FontSize = 15, Padding = new(10, 8, 10, 8), Tag = "搜尋專案、分支、標籤或操作" };
    internal readonly ListBox List = new() { BorderThickness = new(0), MaxHeight = 380, Padding = new(0, 4, 0, 4) };
    readonly List<PaletteItem> _all;
    bool _closing;

    internal Palette(Window owner, List<PaletteItem> all)
    {
        _all = all;
        (Title, Owner, WindowStyle, ResizeMode, ShowInTaskbar) = ("搜尋", owner, WindowStyle.None, ResizeMode.NoResize, false);
        (Width, SizeToContent, FontFamily, FontSize, UseLayoutRounding) = (620, SizeToContent.Height, owner.FontFamily, 13, true);
        (Background, Foreground, BorderBrush, BorderThickness) = (Draw.Res("Surface"), Draw.Res("Ink"), Draw.Res("ControlBorder"), new(1));
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 最大化的視窗 Left／Top 不是實際位置，要從畫面座標換算
        var at = PresentationSource.FromVisual(owner)!.CompositionTarget.TransformFromDevice.Transform(owner.PointToScreen(new((owner.ActualWidth - 620) / 2, 90)));
        (Left, Top) = (at.X, at.Y);

        List.ItemTemplate = Row();
        VirtualizingPanel.SetIsVirtualizing(List, true);
        VirtualizingPanel.SetVirtualizationMode(List, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(List, ScrollBarVisibility.Disabled);
        System.Windows.Automation.AutomationProperties.SetName(Input, "搜尋專案、分支、標籤或操作");
        System.Windows.Automation.AutomationProperties.SetName(List, "搜尋結果");
        var hint = new TextBlock { Text = "↑↓ 選擇　Enter 開啟、跳到分支或執行　Ctrl+Enter 切換到分支　Esc 關閉", FontSize = 12, Foreground = Draw.Res("Muted"), Margin = new(12, 6, 12, 7) };
        var panel = new DockPanel();
        var top = new Border { Child = Input, Padding = new(8) };
        var bottom = new Border { Child = hint, Background = Draw.Res("PanelSubtle"), BorderBrush = Draw.Res("Line"), BorderThickness = new(0, 1, 0, 0) };
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(top); panel.Children.Add(bottom); panel.Children.Add(List);
        Content = panel;

        Input.TextChanged += (_, _) => Filter();
        PreviewKeyDown += Key_Down;
        List.PreviewMouseLeftButtonUp += (_, e) => { if (ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: PaletteItem i }) Choose(i, false); };
        Loaded += (_, _) => Input.Focus();
        Deactivated += (_, _) => { if (!_closing) Close(); };
        Closing += (_, _) => _closing = true;
        Filter();
    }

    void Filter() { List.ItemsSource = Search(_all, Input.Text); List.SelectedIndex = 0; if (List.SelectedItem is { } i) List.ScrollIntoView(i); }

    void Key_Down(object s, KeyEventArgs e)
    {
        int step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 10, Key.PageUp => -10, _ => 0 };
        if (step != 0 && List.Items.Count > 0) { List.SelectedIndex = Math.Clamp(List.SelectedIndex + step, 0, List.Items.Count - 1); List.ScrollIntoView(List.SelectedItem); }
        else if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter) { if (List.SelectedItem is PaletteItem i) Choose(i, Keyboard.Modifiers == ModifierKeys.Control); }
        else return;
        e.Handled = true;
    }

    internal void Choose(PaletteItem i, bool alt)
    {
        Close();
        (alt && i.Alt is not null ? i.Alt : i.Run)();
    }

    /// <summary>每個字都要出現；名稱開頭就符合的排前面，越短越前面。</summary>
    internal static List<PaletteItem> Search(List<PaletteItem> all, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return all.Where(i => i.Kind is "操作" or "專案").Take(200).ToList();
        int Score(PaletteItem i)
        {
            int total = 0;
            foreach (var w in words)
            {
                int at = i.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase);
                if (at == 0) total += i.Text.Length == w.Length ? 0 : 1;
                else if (at > 0) total += i.Text[at - 1] is '/' or '-' or '_' or ' ' or '.' or '#' ? 2 : 3;
                else if (i.Detail.Contains(w, StringComparison.OrdinalIgnoreCase) || i.Kind.Contains(w)) total += 5;
                else return -1;
            }
            return total;
        }
        return all.Select(i => (Item: i, Score: Score(i))).Where(x => x.Score >= 0).OrderBy(x => x.Score).ThenBy(x => x.Item.Text.Length).Take(200).Select(x => x.Item).ToList();
    }

    static DataTemplate Row()
    {
        FrameworkElementFactory Text(string path, string color, double size)
        {
            var t = new FrameworkElementFactory(typeof(TextBlock));
            t.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(path));
            t.SetValue(TextBlock.ForegroundProperty, Draw.Res(color)); t.SetValue(TextBlock.FontSizeProperty, size);
            t.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis); t.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            return t;
        }
        var row = new FrameworkElementFactory(typeof(DockPanel)); row.SetValue(MarginProperty, new Thickness(12, 4, 12, 4));
        var kind = Text(nameof(PaletteItem.Kind), "Muted", 11.5); kind.SetValue(DockPanel.DockProperty, Dock.Right); kind.SetValue(MarginProperty, new Thickness(12, 0, 0, 0));
        var name = Text(nameof(PaletteItem.Text), "Ink", 13); name.SetValue(MaxWidthProperty, 340.0); name.SetValue(DockPanel.DockProperty, Dock.Left);
        var detail = Text(nameof(PaletteItem.Detail), "Muted", 12); detail.SetValue(MarginProperty, new Thickness(10, 0, 0, 0));
        row.AppendChild(kind); row.AppendChild(name); row.AppendChild(detail);
        return new() { VisualTree = row };
    }
}

public partial class MainWindow
{
    internal Palette OpenPalette()
    {
        var p = new Palette(this, PaletteItems().ToList());
        p.Show();
        return p;
    }

    internal IEnumerable<PaletteItem> PaletteItems()
    {
        static PaletteItem Of(MenuItem m) => new("操作", ((TextBlock)m.Header).Text, "", () => m.RaiseEvent(new(MenuItem.ClickEvent)));
        if (_repo is not null && _snap is { } s)
        {
            if (Toolbar.IsEnabled)
                foreach (var b in Toolbar.Children.OfType<Button>().Where(b => b.IsEnabled && b != MoreButton))
                    yield return new("操作", (string)b.Content, (b.ToolTip as string ?? "").Split('\n')[0], () => b.RaiseEvent(new(ButtonBase.ClickEvent)));
            foreach (var m in MoreItems().OfType<MenuItem>().Where(m => m.IsEnabled)) yield return Of(m);
            foreach (var r in s.Refs.OrderBy(r => r.Kind))
            {
                var jump = () => Fire(() => JumpToRefAsync(r));
                yield return new(r.Kind switch { RefKind.Local => r.Current ? "目前分支" : "分支", RefKind.Remote => "遠端分支", _ => "標籤" }, r.Name, "", jump, () => Fire(() => CheckoutAsync(r)));
            }
        }
        yield return new("操作", _settings.HideRepos == true ? "展開專案清單" : "收起專案清單", "Ctrl+B", ToggleSidebar);
        foreach (var m in AddItems().OfType<MenuItem>()) yield return Of(m);
        foreach (var r in _repos.Concat(_tabs).Distinct().OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)) yield return new("專案", r.Name, $"{r.Group}  {r.Branch}", () => OpenRepo(r, true));
    }
}
