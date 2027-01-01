using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GitDesk;

/// <summary>所有輸入與確認都用這個小表單，樣式和鍵盤操作才會一致。</summary>
public sealed class Form(string title, string ok, string intro = "", bool danger = false)
{
    sealed record Field(string Key, string Label, FrameworkElement Control, Func<object> Get, Action<object> Set);
    readonly List<Field> _fields = [];
    Func<Form, string?>? _check;

    /// <summary>自動化測試用來代替使用者填表；回傳 false 代表取消。</summary>
    internal static Func<Form, bool>? Auto;
    public string Title => title;
    public string Intro => intro;

    public string this[string key]
    {
        get => (string)_fields.First(f => f.Key == key).Get();
        internal set => _fields.First(f => f.Key == key).Set(value);
    }
    public bool On(string key) => (bool)_fields.First(f => f.Key == key).Get();
    internal void Check(string key, bool on) => _fields.First(f => f.Key == key).Set(on);

    public Form Text(string key, string label, string value = "", bool multiline = false)
    {
        var b = new TextBox { Text = value };
        if (multiline) { b.AcceptsReturn = true; b.Height = 110; b.TextWrapping = TextWrapping.Wrap; b.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
        _fields.Add(new(key, label, b, () => multiline ? b.Text : b.Text.Trim(), v => b.Text = (string)v));
        return this;
    }

    /// <summary>唯讀的內容，例如 git 輸出。</summary>
    public Form Output(string text)
    {
        var b = new TextBox { Text = text, IsReadOnly = true, MaxHeight = 320, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = (FontFamily)Application.Current.Resources["Mono"] };
        _fields.Add(new("", "", b, () => b.Text, _ => { }));
        return this;
    }

    public Form Option(string key, string label, bool value = false)
    {
        var c = new CheckBox { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, IsChecked = value };
        _fields.Add(new(key, "", c, () => c.IsChecked == true, v => c.IsChecked = (bool)v));
        return this;
    }

    public Form Choice(string key, string label, IEnumerable<string> options, string? value = null)
    {
        var list = options.ToList();
        var c = new ComboBox { ItemsSource = list, SelectedItem = value is not null && list.Contains(value) ? value : list.FirstOrDefault() };
        _fields.Add(new(key, label, c, () => c.SelectedItem as string ?? "", v => c.SelectedItem = v));
        return this;
    }

    public Form Folder(string key, string label, string value = "")
    {
        var b = new TextBox { Text = value };
        var pick = new Button { Content = "瀏覽…", Margin = new(6, 0, 0, 0) };
        pick.Click += (_, _) => { var d = new Microsoft.Win32.OpenFolderDialog(); if (d.ShowDialog() == true) b.Text = d.FolderName; };
        var p = new DockPanel(); DockPanel.SetDock(pick, Dock.Right); p.Children.Add(pick); p.Children.Add(b);
        _fields.Add(new(key, label, p, () => b.Text.Trim(), v => b.Text = (string)v));
        return this;
    }

    /// <summary>送出前檢查，回傳要顯示的錯誤；沒問題回傳 null。</summary>
    public Form Validate(Func<Form, string?> check) { _check = check; return this; }

    public bool Show(Window owner)
    {
        if (Auto is not null)
        {
            if (!Auto(this)) return false;
            return _check?.Invoke(this) is { } bad ? throw new InvalidOperationException(bad) : true;
        }
        var panel = new StackPanel { Margin = new(18), Width = 440 };
        if (intro != "") panel.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 6) });
        foreach (var f in _fields)
        {
            if (f.Label != "") panel.Children.Add(new Label { Content = new TextBlock { Text = f.Label }, Target = f.Control, Padding = new(0, 8, 0, 3) });
            else f.Control.Margin = new(0, 10, 0, 0);
            System.Windows.Automation.AutomationProperties.SetName(f.Control, f.Label != "" ? f.Label : f.Key);
            panel.Children.Add(f.Control);
        }
        var error = new TextBlock { Foreground = Draw.Brush("#B3261E"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 0) };
        panel.Children.Add(error);
        var w = new Window
        {
            Title = title, Owner = owner, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = 13, Background = Brushes.White,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        // 危險操作不設成 Enter 預設鍵
        var yes = new Button { Content = ok, IsDefault = !danger, MinWidth = 84 };
        if (danger) yes.Foreground = Draw.Brush("#B3261E");
        yes.Click += (_, _) => { if (_check?.Invoke(this) is { } msg) error.Text = msg; else w.DialogResult = true; };
        row.Children.Add(yes);
        if (ok != "關閉") row.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 84, Margin = new(8, 0, 0, 0) });
        else yes.IsCancel = true;
        panel.Children.Add(row);
        w.Loaded += (_, _) => (_fields.Select(f => f.Control).OfType<TextBox>().FirstOrDefault(t => !t.IsReadOnly) as UIElement ?? (danger ? row.Children[^1] : yes)).Focus();
        return w.ShowDialog() == true;
    }

    public static bool Confirm(Window owner, string title, string text, string ok, bool danger = false) => new Form(title, ok, text, danger).Show(owner);
}
