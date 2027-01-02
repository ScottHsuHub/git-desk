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
    /// <summary>開啟後在背景檢查，完成後把結果顯示在按鈕上方。</summary>
    internal Func<CancellationToken, Task<(string Text, bool Warn)>>? Checking { get; private set; }
    bool _hasOutput;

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
        if (multiline)
        {
            b.AcceptsReturn = true;
            b.Height = 110;
            b.Padding = new(8, 6, 8, 6);
            b.TextWrapping = TextWrapping.Wrap;
            b.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        _fields.Add(new(key, label, b, () => multiline ? b.Text : b.Text.Trim(), v => b.Text = (string)v));
        return this;
    }

    /// <summary>唯讀的內容，例如 git 輸出。</summary>
    public Form Output(string text)
    {
        _hasOutput = true;
        var b = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            MaxHeight = 320,
            Padding = new(10, 8, 10, 8),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = (FontFamily)Application.Current.Resources["Mono"],
        };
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

    public Form Note(Func<CancellationToken, Task<(string Text, bool Warn)>> check) { Checking = check; return this; }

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
        var body = new StackPanel { Margin = new(20, 18, 20, 16), Width = _hasOutput ? 520 : 440 };
        if (intro != "")
        {
            if (danger)
            {
                var warn = new DockPanel();
                var icon = new TextBlock
                {
                    Text = "\uE7BA",
                    FontFamily = (FontFamily)Application.Current.Resources["Icons"],
                    FontSize = 16,
                    Foreground = Draw.Res("Danger"),
                    Margin = new(0, 2, 10, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                DockPanel.SetDock(icon, Dock.Left);
                warn.Children.Add(icon);
                warn.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, LineHeight = 20, Foreground = Draw.Res("Ink") });
                body.Children.Add(new Border
                {
                    Background = Draw.Res("DangerSoft"),
                    BorderBrush = Draw.Res("DangerBorder"),
                    BorderThickness = new(1),
                    CornerRadius = new(4),
                    Padding = new(12, 10, 12, 10),
                    Margin = new(0, 0, 0, 6),
                    Child = warn,
                });
            }
            else
            {
                body.Children.Add(new TextBlock
                {
                    Text = intro,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20,
                    Foreground = Draw.Res("InkSecondary"),
                    Margin = new(0, 0, 0, 6),
                });
            }
        }
        foreach (var f in _fields)
        {
            if (f.Label != "")
                body.Children.Add(new Label
                {
                    Content = new TextBlock { Text = f.Label, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Draw.Res("Ink") },
                    Target = f.Control,
                    Padding = new(0, 10, 0, 4),
                });
            else f.Control.Margin = new(0, 10, 0, 0);
            System.Windows.Automation.AutomationProperties.SetName(f.Control, f.Label != "" ? f.Label : f.Key);
            body.Children.Add(f.Control);
        }

        using var closed = new CancellationTokenSource();
        if (Checking is not null)
        {
            var checkSpin = new Spinner { Width = 13, Height = 13, Foreground = Draw.Res("Accent"), Margin = new(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            var note = new TextBlock { Text = "正在檢查會不會衝突…", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Draw.Res("Muted"), VerticalAlignment = VerticalAlignment.Center };
            var noteRow = new DockPanel();
            DockPanel.SetDock(checkSpin, Dock.Left);
            noteRow.Children.Add(checkSpin);
            noteRow.Children.Add(note);
            var noteBox = new Border { BorderThickness = new(1), BorderBrush = Brushes.Transparent, CornerRadius = new(4), Padding = new(0, 7, 0, 0), Margin = new(0, 8, 0, 0), Child = noteRow };
            body.Children.Add(noteBox);
            noteBox.Loaded += async (_, _) =>
            {
                try
                {
                    var (text, warn) = await Checking(closed.Token);
                    checkSpin.Visibility = Visibility.Collapsed;
                    note.Text = text;
                    if (text == "") noteBox.Visibility = Visibility.Collapsed;
                    if (!warn) return;
                    (noteBox.Background, noteBox.BorderBrush, note.Foreground, noteBox.Padding) = (Draw.Res("WarningBg"), Draw.Res("WarningBorder"), Draw.Res("WarningInk"), new(10, 7, 10, 7));
                }
                catch (OperationCanceledException) { }
                catch (Exception e) when (e is GitException or System.ComponentModel.Win32Exception) { noteBox.Visibility = Visibility.Collapsed; } // 只是提醒，查不出來不影響操作
            };
        }

        var error = new TextBlock { Foreground = Draw.Res("Danger"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        var errorBox = new Border
        {
            Background = Draw.Res("DangerSoft"),
            BorderBrush = Draw.Res("DangerBorder"),
            BorderThickness = new(1),
            CornerRadius = new(4),
            Padding = new(10, 7, 10, 7),
            Margin = new(0, 12, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = error,
        };
        body.Children.Add(errorBox);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var footer = new Border
        {
            Background = Draw.Res("PanelSubtle"),
            BorderBrush = Draw.Res("Line"),
            BorderThickness = new(0, 1, 0, 0),
            Padding = new(20, 12, 20, 12),
            Child = row,
        };
        var root = new DockPanel { Background = Draw.Res("Surface") };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);

        var w = new Window
        {
            Title = title,
            Owner = owner,
            Content = root,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
            FontSize = 13,
            Foreground = Draw.Res("Ink"),
            Background = Draw.Res("Surface"),
            UseLayoutRounding = true,
        };
        // 危險操作不設成 Enter 預設鍵
        var yes = new Button { Content = ok, IsDefault = !danger, MinWidth = 88 };
        if (danger && Application.Current?.TryFindResource("DangerButton") is Style dangerStyle) yes.Style = dangerStyle;
        yes.Click += (_, _) =>
        {
            if (_check?.Invoke(this) is { } msg) { error.Text = msg; errorBox.Visibility = Visibility.Visible; }
            else w.DialogResult = true;
        };
        row.Children.Add(yes);
        if (ok != "關閉") row.Children.Add(new Button { Content = "取消", IsCancel = true, MinWidth = 88, Margin = new(8, 0, 0, 0) });
        else yes.IsCancel = true;

        w.Loaded += (_, _) => (_fields.Select(f => f.Control).OfType<TextBox>().FirstOrDefault(t => !t.IsReadOnly) as UIElement ?? (danger ? row.Children[^1] : yes)).Focus();
        using var pause = Busy.Pause();
        try { return w.ShowDialog() == true; }
        finally { closed.Cancel(); }
    }

    public static bool Confirm(Window owner, string title, string text, string ok, bool danger = false) => new Form(title, ok, text, danger).Show(owner);
}
