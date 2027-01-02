using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace GitDesk;

/// <summary>輕量向量旋轉圈：僅在可見時才啟動共用的計時器，閒置或捲動清單時零負擔。</summary>
public sealed class Spinner : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Spinner), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    static readonly HashSet<Spinner> Active = [];
    static DispatcherTimer? _timer;
    static double _angle;

    double _cachedSize;
    Brush? _cachedBrush;
    Pen? _trackPen, _arcPen;
    StreamGeometry? _arcGeo;

    public Spinner()
    {
        IsHitTestVisible = false;
        IsVisibleChanged += (_, _) => Sync();
        Loaded += (_, _) => Sync();
        Unloaded += (_, _) => Remove();
    }

    void Sync()
    {
        if (IsVisible && IsLoaded)
        {
            Active.Add(this);
            if (_timer is null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(55) };
                _timer.Tick += (_, _) =>
                {
                    _angle = (_angle + 30) % 360;
                    foreach (var sp in Active) sp.InvalidateVisual();
                };
            }
            if (!_timer.IsEnabled) _timer.Start();
        }
        else Remove();
    }

    void Remove()
    {
        if (Active.Remove(this) && Active.Count == 0) _timer?.Stop();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double s = Math.Min(ActualWidth, ActualHeight);
        if (s < 4) return;
        double cx = ActualWidth / 2, cy = ActualHeight / 2;
        var brush = Foreground ?? Brushes.Gray;
        if (_cachedSize != s || !ReferenceEquals(_cachedBrush, brush) || _arcGeo is null)
        {
            _cachedSize = s;
            _cachedBrush = brush;
            double stroke = Math.Max(1.6, s * 0.14);
            double r = (s - stroke) / 2;
            var trackBrush = brush.Clone();
            trackBrush.Opacity = 0.22;
            trackBrush.Freeze();
            _trackPen = new Pen(trackBrush, stroke);
            _trackPen.Freeze();
            _arcPen = new Pen(brush, stroke) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            _arcPen.Freeze();
            var arc = new StreamGeometry();
            using (var ctx = arc.Open())
            {
                ctx.BeginFigure(new(cx, cy - r), false, false);
                ctx.ArcTo(new(cx - r, cy), new(r, r), 0, true, SweepDirection.Clockwise, true, false);
            }
            arc.Freeze();
            _arcGeo = arc;
        }
        double radius = (s - _trackPen!.Thickness) / 2;
        dc.DrawEllipse(null, _trackPen, new(cx, cy), radius, radius);
        dc.PushTransform(new RotateTransform(_angle, cx, cy));
        dc.DrawGeometry(null, _arcPen, _arcGeo);
        dc.Pop();
    }
}

/// <summary>統一管理全程式按鈕的「等待中轉圈圈」狀態，支援重疊計數與彈出視窗時暫停。</summary>
public static class Busy
{
    public static readonly DependencyProperty ActiveProperty = DependencyProperty.RegisterAttached(
        "Active", typeof(bool), typeof(Busy), new PropertyMetadata(false));
    public static bool GetActive(DependencyObject obj) => (bool)obj.GetValue(ActiveProperty);
    public static void SetActive(DependencyObject obj, bool value) => obj.SetValue(ActiveProperty, value);

    sealed class Counter { public int Count; public bool Flag; }
    static readonly ConditionalWeakTable<DependencyObject, Counter> Counts = new();
    static readonly HashSet<DependencyObject> Tracked = [];
    static int _paused;

    static void Refresh(DependencyObject d, Counter c)
    {
        bool on = c.Count > 0 || c.Flag;
        if (on) Tracked.Add(d); else Tracked.Remove(d);
        SetActive(d, on && _paused == 0);
    }

    public static IDisposable Enter(DependencyObject? target)
    {
        if (target is null) return Empty.Instance;
        var c = Counts.GetOrCreateValue(target);
        c.Count++;
        Refresh(target, c);
        return new Scope(() =>
        {
            c.Count = Math.Max(0, c.Count - 1);
            Refresh(target, c);
        });
    }

    public static void SetFlag(DependencyObject? target, bool on)
    {
        if (target is null) return;
        var c = Counts.GetOrCreateValue(target);
        if (c.Flag == on) return;
        c.Flag = on;
        Refresh(target, c);
    }

    /// <summary>開啟需要使用者輸入的對話框時暫時隱藏按鈕轉圈，關掉後若操作繼續會立刻恢復。</summary>
    public static IDisposable Pause()
    {
        _paused++;
        if (_paused == 1)
            foreach (var d in Tracked.ToList()) SetActive(d, false);
        return new Scope(() =>
        {
            _paused = Math.Max(0, _paused - 1);
            if (_paused == 0)
                foreach (var d in Tracked.ToList())
                    if (Counts.TryGetValue(d, out var c)) Refresh(d, c);
        });
    }

    sealed class Empty : IDisposable { public static readonly Empty Instance = new(); public void Dispose() { } }
    sealed class Scope(Action end) : IDisposable { bool _done; public void Dispose() { if (_done) return; _done = true; end(); } }
}

/// <summary>專案分組清單的「全部展開／全部收起」命令與狀態記憶。</summary>
public static class RepoGroups
{
    public static readonly RoutedCommand ExpandAllCommand = new(nameof(ExpandAllCommand), typeof(RepoGroups));
    public static readonly RoutedCommand CollapseAllCommand = new(nameof(CollapseAllCommand), typeof(RepoGroups));

    // 照分組名稱記，不跟著畫面元件：清單重建時元件會整批換掉
    static bool _expanded = true;
    static readonly Dictionary<string, bool> Toggled = [];
    static string? KeyOf(Expander exp) => (exp.DataContext as CollectionViewGroup)?.Name as string;
    static bool StateOf(string group) => Toggled.GetValueOrDefault(group, _expanded);

    /// <summary>分組名稱換成是否展開；排版前就要知道，收起來的分組才不會先閃一下。</summary>
    public static readonly IValueConverter Expanded = new StateConverter();
    sealed class StateConverter : IValueConverter
    {
        public object Convert(object? v, Type t, object? p, System.Globalization.CultureInfo c) => v is not string group || StateOf(group);
        public object ConvertBack(object? v, Type t, object? p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
    }

    public static readonly DependencyProperty EnableProperty = DependencyProperty.RegisterAttached(
        "Enable", typeof(bool), typeof(RepoGroups), new PropertyMetadata(false, OnEnableChanged));
    public static bool GetEnable(DependencyObject obj) => (bool)obj.GetValue(EnableProperty);
    public static void SetEnable(DependencyObject obj, bool value) => obj.SetValue(EnableProperty, value);

    public static readonly DependencyProperty TrackProperty = DependencyProperty.RegisterAttached(
        "Track", typeof(bool), typeof(RepoGroups), new PropertyMetadata(false, OnTrackChanged));
    public static bool GetTrack(DependencyObject obj) => (bool)obj.GetValue(TrackProperty);
    public static void SetTrack(DependencyObject obj, bool value) => obj.SetValue(TrackProperty, value);

    /// <summary>拖放排序提示：""、"Before"、"After"、"Into"。</summary>
    public static readonly DependencyProperty DropCueProperty = DependencyProperty.RegisterAttached(
        "DropCue", typeof(string), typeof(RepoGroups), new PropertyMetadata(""));
    public static string GetDropCue(DependencyObject obj) => (string)obj.GetValue(DropCueProperty);
    public static void SetDropCue(DependencyObject obj, string value) => obj.SetValue(DropCueProperty, value);

    static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list || e.NewValue is not true) return;
        list.CommandBindings.Add(new CommandBinding(ExpandAllCommand, (_, _) => SetAll(list, true)));
        list.CommandBindings.Add(new CommandBinding(CollapseAllCommand, (_, _) => SetAll(list, false)));
    }

    static void OnTrackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Expander exp || e.NewValue is not true) return;
        bool ready = false; // 載入完成前的變動是清單重建造成的，不是使用者按的，不要記
        void Apply() { if (KeyOf(exp) is { } key) exp.IsExpanded = StateOf(key); }
        void Remember() { if (ready && KeyOf(exp) is { } key) Toggled[key] = exp.IsExpanded; }
        exp.DataContextChanged += (_, _) => Apply(); // 捲動時元件會換給別的分組用
        exp.Loaded += (_, _) => ready = true;
        exp.Expanded += (_, _) => Remember();
        exp.Collapsed += (_, _) => Remember();
    }

    static void SetAll(ListBox list, bool expanded)
    {
        _expanded = expanded;
        Toggled.Clear();
        foreach (var exp in FindDescendants<Expander>(list)) exp.IsExpanded = expanded;
    }

    /// <summary>分組在畫面上的區塊。</summary>
    internal static GroupItem? Section(ListBox list, string group) =>
        FindDescendants<GroupItem>(list).FirstOrDefault(x => (x.DataContext as CollectionViewGroup)?.Name as string == group);

    static IEnumerable<T> FindDescendants<T>(DependencyObject d) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
        {
            var c = VisualTreeHelper.GetChild(d, i);
            if (c is T t) yield return t;
            foreach (var x in FindDescendants<T>(c)) yield return x;
        }
    }
}

/// <summary>自訂視窗標題列的命令與最大化邊距處理，讓主視窗支援拖拉、最小化、最大化／還原、關閉。</summary>
public static class TitleBar
{
    public static readonly RoutedCommand ToggleMaximizeCommand = new(nameof(ToggleMaximizeCommand), typeof(TitleBar));

    public static readonly DependencyProperty EnableProperty = DependencyProperty.RegisterAttached(
        "Enable", typeof(bool), typeof(TitleBar), new PropertyMetadata(false, OnEnableChanged));

    public static bool GetEnable(DependencyObject obj) => (bool)obj.GetValue(EnableProperty);
    public static void SetEnable(DependencyObject obj, bool value) => obj.SetValue(EnableProperty, value);

    static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Window w || e.NewValue is not true) return;
        w.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => SystemCommands.MinimizeWindow(w)));
        w.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) => SystemCommands.MaximizeWindow(w)));
        w.CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (_, _) => SystemCommands.RestoreWindow(w)));
        w.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => SystemCommands.CloseWindow(w)));
        w.CommandBindings.Add(new CommandBinding(ToggleMaximizeCommand, (_, _) =>
        {
            if (w.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(w);
            else SystemCommands.MaximizeWindow(w);
        }));
        void SyncBorder() => w.BorderThickness = w.WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        w.StateChanged += (_, _) => SyncBorder();
        SyncBorder();
    }
}

/// <summary>檔案歷史與 blame 的獨立視窗。</summary>
static class FileWindow
{
    static Window Make(Window owner, string title, UIElement content) => new()
    {
        Title = title,
        Owner = owner,
        Icon = owner.Icon,
        Content = content,
        Width = 1100,
        Height = 680,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        FontFamily = owner.FontFamily,
        FontSize = 13,
        Foreground = Draw.Res("Ink"),
        Background = Draw.Res("Surface"),
        UseLayoutRounding = true,
        ShowInTaskbar = false,
    };

    static DataTemplate Template(string xaml) => (DataTemplate)XamlReader.Parse($"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">{xaml}</DataTemplate>");

    static void Virtualize(ListBox list)
    {
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));
    }

    public static async Task HistoryAsync(MainWindow owner, string repo, string path, string? rev)
    {
        var items = await Git.FileHistoryAsync(repo, path, rev, default);
        var diff = new DiffPane();
        var list = new ListBox
        {
            ItemsSource = items.Select(i => new HistoryItem(i.Commit, i.File)).ToList(),
            ItemTemplate = Template("<StackPanel ToolTip=\"{Binding File.Tip}\" Margin=\"0,1\"><TextBlock Text=\"{Binding Commit.Subject}\" Foreground=\"{DynamicResource Ink}\" TextTrimming=\"CharacterEllipsis\"/><TextBlock Text=\"{Binding Info}\" FontSize=\"11.5\" Margin=\"0,2,0,0\" Foreground=\"{DynamicResource Muted}\" TextTrimming=\"CharacterEllipsis\"/></StackPanel>"),
        };
        Virtualize(list);
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is HistoryItem h) diff.Show(repo, h.File); };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is HistoryItem h) _ = owner.JumpToAsync(h.Commit.Hash!); };

        var header = new Border
        {
            Background = Draw.Res("HeaderBg"),
            BorderBrush = Draw.Res("Line"),
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(12, 7, 12, 7),
            Child = new TextBlock
            {
                Text = $"共 {items.Count:N0} 筆紀錄（雙擊可跳到分支圖）",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = Draw.Res("InkSecondary"),
            },
        };
        var left = new DockPanel { Background = Draw.Res("Surface") };
        DockPanel.SetDock(header, Dock.Top);
        left.Children.Add(header);
        left.Children.Add(list);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new(360), MinWidth = 220 });
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { MinWidth = 240 });
        var split = new GridSplitter { Width = 5 };
        Grid.SetColumn(split, 1); Grid.SetColumn(diff, 2);
        grid.Children.Add(left); grid.Children.Add(split); grid.Children.Add(diff);
        Make(owner, $"檔案歷史：{path}（{items.Count} 筆，雙擊可跳到分支圖）", grid).Show();
        list.SelectedIndex = 0;
    }

    public static async Task BlameAsync(MainWindow owner, string repo, string path, string? rev)
    {
        var lines = await Git.BlameAsync(repo, path, rev, default);
        var list = new ListBox
        {
            ItemsSource = lines,
            FontFamily = (FontFamily)Application.Current.Resources["Mono"],
            ItemTemplate = Template("<StackPanel Orientation=\"Horizontal\" ToolTip=\"{Binding Summary}\">"
                + "<TextBlock Width=\"290\" Padding=\"10,0,8,0\" Text=\"{Binding Info}\" FontSize=\"12\" Foreground=\"{DynamicResource Muted}\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/>"
                + "<Border Width=\"58\" Background=\"{DynamicResource DiffGutterBg}\" BorderBrush=\"{DynamicResource DiffGutterLine}\" BorderThickness=\"1,0,1,0\" Padding=\"0,0,8,0\">"
                + "<TextBlock TextAlignment=\"Right\" Text=\"{Binding No}\" FontSize=\"11.5\" Foreground=\"{DynamicResource Muted}\" VerticalAlignment=\"Center\"/>"
                + "</Border>"
                + "<TextBlock Text=\"{Binding Text}\" Margin=\"10,0,12,0\" VerticalAlignment=\"Center\"/>"
                + "</StackPanel>"),
        };
        Virtualize(list);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.ItemContainerStyle = new Style(typeof(ListBoxItem), (Style)Application.Current.Resources["Row"])
        {
            Setters = { new Setter(Control.PaddingProperty, new Thickness(0)), new Setter(FrameworkElement.HeightProperty, 20.0) },
        };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is BlameLine l && l.Hash.Any(c => c != '0')) _ = owner.JumpToAsync(l.Hash); };

        var colHeader = new StackPanel { Orientation = Orientation.Horizontal };
        colHeader.Children.Add(new TextBlock { Width = 290, Padding = new(10, 0, 8, 0), Text = "提交資訊（雙擊可跳到分支圖）", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Draw.Res("InkSecondary"), VerticalAlignment = VerticalAlignment.Center });
        colHeader.Children.Add(new TextBlock { Width = 58, Padding = new(0, 0, 8, 0), Text = "行號", TextAlignment = TextAlignment.Right, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Draw.Res("InkSecondary"), VerticalAlignment = VerticalAlignment.Center });
        colHeader.Children.Add(new TextBlock { Margin = new(10, 0, 0, 0), Text = "內容", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Draw.Res("InkSecondary"), VerticalAlignment = VerticalAlignment.Center });
        var headerBar = new Border
        {
            Background = Draw.Res("HeaderBg"),
            BorderBrush = Draw.Res("Line"),
            BorderThickness = new(0, 0, 0, 1),
            Padding = new(0, 6, 0, 6),
            Child = colHeader,
        };
        var root = new DockPanel { Background = Draw.Res("Surface") };
        DockPanel.SetDock(headerBar, Dock.Top);
        root.Children.Add(headerBar);
        root.Children.Add(list);
        Make(owner, $"Blame：{path}（雙擊可跳到分支圖）", root).Show();
    }

    sealed record HistoryItem(CommitRow Commit, FileChange File)
    {
        public string Info => $"{Commit.ShortHash}  {Commit.Author}  {Commit.DateText}";
        public override string ToString() => $"{Commit.Subject} {Info}";
    }
}

/// <summary>互動式 rebase：排順序、合併、改訊息、丟掉。</summary>
static class RebaseWindow
{
    /// <summary>自動化測試用來代替使用者編排。</summary>
    internal static Func<List<(string Hash, string Message)>, List<RebaseStep>?>? Auto;

    public sealed class Line(string hash, string message)
    {
        public static string[] Names { get; } = ["保留", "改訊息", "併入較舊的一筆（保留訊息）", "併入較舊的一筆（丟掉訊息）", "刪除這筆"];
        public string[] Choices => Names;
        public string Hash => hash;
        public string ShortHash => hash[..8];
        public int Action { get; set; }
        public string Message { get; set; } = message;
        public string Subject => Message.Split('\n')[0];
        public override string ToString() => $"{ShortHash} {Subject}";
    }

    public static List<RebaseStep>? Ask(Window owner, List<(string Hash, string Message)> log, bool pushed)
    {
        if (Auto is not null) return Auto(log);
        // 畫面和歷史一樣新的在上面，git 要的是舊的在前面
        var items = new ObservableCollection<Line>(log.AsEnumerable().Reverse().Select(c => new Line(c.Hash, c.Message)));
        var list = new ListBox
        {
            ItemsSource = items,
            Height = 300,
            ItemTemplate = (DataTemplate)XamlReader.Parse("<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><DockPanel Margin=\"0,1\"><ComboBox Width=\"220\" FontSize=\"12\" ItemsSource=\"{Binding Choices}\" SelectedIndex=\"{Binding Action}\"/><TextBlock Text=\"{Binding ShortHash}\" FontFamily=\"{DynamicResource Mono}\" FontSize=\"12\" Foreground=\"{DynamicResource Muted}\" Margin=\"12,0\" VerticalAlignment=\"Center\"/><TextBlock Text=\"{Binding Subject}\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/></DockPanel></DataTemplate>"),
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(list, new VirtualizationCacheLength(0));

        var message = new TextBox
        {
            AcceptsReturn = true,
            Height = 110,
            Padding = new(8, 6, 8, 6),
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        list.SelectionChanged += (_, _) => message.Text = (list.SelectedItem as Line)?.Message ?? "";
        message.TextChanged += (_, _) =>
        {
            if (list.SelectedItem is not Line l || l.Message == message.Text) return;
            l.Message = message.Text;
            if (l.Action == 0) { l.Action = 1; items[items.IndexOf(l)] = l; list.SelectedItem = l; } // 動手改訊息就自動切成「改訊息」
        };
        Button B(string t, Action a) { var b = new Button { Content = t, Margin = new(0, 0, 8, 0) }; b.Click += (_, _) => a(); return b; }
        void Move(int d) { int i = list.SelectedIndex, j = i + d; if (i >= 0 && j >= 0 && j < items.Count) { items.Move(i, j); list.SelectedIndex = j; } }

        var error = new TextBlock { Foreground = Draw.Res("Danger"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        var errorBox = new Border
        {
            Background = Draw.Res("DangerSoft"),
            BorderBrush = Draw.Res("DangerBorder"),
            BorderThickness = new(1),
            CornerRadius = new(4),
            Padding = new(10, 7, 10, 7),
            Margin = new(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = error,
        };
        var w = new Window
        {
            Title = "整理 commit",
            Owner = owner,
            Width = 800,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = owner.FontFamily,
            FontSize = 13,
            Foreground = Draw.Res("Ink"),
            Background = Draw.Res("Surface"),
            UseLayoutRounding = true,
            ShowInTaskbar = false,
        };
        List<RebaseStep> Steps() => items.Reverse().Select(l => new RebaseStep(l.Hash, (RebaseAction)l.Action, l.Message.Trim())).ToList();
        var run = B("開始整理", () =>
        {
            var s = Steps();
            if (s.FirstOrDefault(x => x.Action != RebaseAction.Drop)?.Action is RebaseAction.Squash or RebaseAction.Fixup)
            {
                error.Text = "最下面（最舊）的一筆沒有更舊的可以併入，請改成保留。";
                errorBox.Visibility = Visibility.Visible;
            }
            else if (s.Any(x => x.Action == RebaseAction.Reword && x.Message == ""))
            {
                error.Text = "改訊息的 commit 不能是空白訊息。";
                errorBox.Visibility = Visibility.Visible;
            }
            else w.DialogResult = true;
        });
        run.MinWidth = 92;
        var cancel = B("取消", () => { });
        cancel.IsCancel = true;
        cancel.MinWidth = 84;
        cancel.Margin = new(0);

        var buttons = new DockPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { run, cancel } };
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);
        buttons.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { B("往上移（較新）", () => Move(-1)), B("往下移（較舊）", () => Move(1)) } });

        var body = new StackPanel { Margin = new(20, 16, 20, 16) };
        body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = Draw.Res("InkSecondary"),
            Margin = new(0, 0, 0, pushed ? 8 : 10),
            Text = "最新的在最上面。這些 commit 的 SHA 都會改變。",
        });
        if (pushed)
        {
            var warn = new DockPanel();
            var icon = new TextBlock
            {
                Text = "\uE7BA",
                FontFamily = (FontFamily)Application.Current.Resources["Icons"],
                FontSize = 15,
                Foreground = Draw.Res("WarningInk"),
                Margin = new(0, 1, 8, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            DockPanel.SetDock(icon, Dock.Left);
            warn.Children.Add(icon);
            warn.Children.Add(new TextBlock
            {
                Text = "其中有已經推送過的 commit，整理後要強制推送，其他人可能受影響。",
                Foreground = Draw.Res("WarningInk"),
                TextWrapping = TextWrapping.Wrap,
            });
            body.Children.Add(new Border
            {
                Background = Draw.Res("WarningBg"),
                BorderBrush = Draw.Res("WarningBorder"),
                BorderThickness = new(1),
                CornerRadius = new(4),
                Padding = new(10, 8, 10, 8),
                Margin = new(0, 0, 0, 10),
                Child = warn,
            });
        }
        body.Children.Add(new Border { BorderBrush = Draw.Res("Line"), BorderThickness = new(1), CornerRadius = new(4), Child = list });
        body.Children.Add(new TextBlock { Text = "選取的 commit 訊息", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Draw.Res("Ink"), Margin = new(0, 12, 0, 4) });
        body.Children.Add(message);
        body.Children.Add(errorBox);

        var footer = new Border
        {
            Background = Draw.Res("PanelSubtle"),
            BorderBrush = Draw.Res("Line"),
            BorderThickness = new(0, 1, 0, 0),
            Padding = new(20, 12, 20, 12),
            Child = buttons,
        };
        var root = new DockPanel { Background = Draw.Res("Surface") };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        w.Content = root;

        list.SelectedIndex = 0;
        using var _ = Busy.Pause();
        return w.ShowDialog() == true ? Steps() : null;
    }
}
