using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace GitDesk;

/// <summary>檔案歷史與 blame 的獨立視窗。</summary>
static class FileWindow
{
    static Window Make(Window owner, string title, UIElement content) => new()
    {
        Title = title, Owner = owner, Content = content, Width = 1100, Height = 680, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        FontFamily = owner.FontFamily, FontSize = 13, Background = Brushes.White, ShowInTaskbar = false,
    };

    static DataTemplate Template(string xaml) => (DataTemplate)XamlReader.Parse($"<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\">{xaml}</DataTemplate>");

    public static async Task HistoryAsync(MainWindow owner, string repo, string path, string? rev)
    {
        var items = await Git.FileHistoryAsync(repo, path, rev, default);
        var diff = new DiffPane();
        var list = new ListBox
        {
            ItemsSource = items.Select(i => new HistoryItem(i.Commit, i.File)).ToList(),
            ItemTemplate = Template("<StackPanel ToolTip=\"{Binding File.Tip}\"><TextBlock Text=\"{Binding Commit.Subject}\" TextTrimming=\"CharacterEllipsis\"/><TextBlock Text=\"{Binding Info}\" FontSize=\"11\" Foreground=\"#5B6875\"/></StackPanel>"),
        };
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is HistoryItem h) diff.Show(repo, h.File); };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is HistoryItem h) _ = owner.JumpToAsync(h.Commit.Hash!); };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new(360) }); grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new());
        var split = new GridSplitter { Width = 4 };
        Grid.SetColumn(split, 1); Grid.SetColumn(diff, 2);
        grid.Children.Add(list); grid.Children.Add(split); grid.Children.Add(diff);
        Make(owner, $"檔案歷史：{path}（{items.Count} 筆，雙擊可跳到分支圖）", grid).Show();
        list.SelectedIndex = 0;
    }

    public static async Task BlameAsync(MainWindow owner, string repo, string path, string? rev)
    {
        var lines = await Git.BlameAsync(repo, path, rev, default);
        var list = new ListBox
        {
            ItemsSource = lines, FontFamily = (FontFamily)Application.Current.Resources["Mono"],
            ItemTemplate = Template("<StackPanel Orientation=\"Horizontal\" ToolTip=\"{Binding Summary}\"><TextBlock Width=\"290\" Text=\"{Binding Info}\" Foreground=\"#5B6875\" TextTrimming=\"CharacterEllipsis\"/><TextBlock Width=\"52\" TextAlignment=\"Right\" Text=\"{Binding No}\" Foreground=\"#5B6875\" Margin=\"0,0,14,0\"/><TextBlock Text=\"{Binding Text}\"/></StackPanel>"),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.ItemContainerStyle = new Style(typeof(ListBoxItem), (Style)Application.Current.Resources["Row"]) { Setters = { new Setter(Control.PaddingProperty, new Thickness(8, 0, 8, 0)) } };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is BlameLine l && l.Hash.Any(c => c != '0')) _ = owner.JumpToAsync(l.Hash); };
        Make(owner, $"Blame：{path}（雙擊可跳到分支圖）", list).Show();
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
            ItemsSource = items, Height = 300,
            ItemTemplate = (DataTemplate)XamlReader.Parse("<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><DockPanel><ComboBox Width=\"215\" ItemsSource=\"{Binding Choices}\" SelectedIndex=\"{Binding Action}\"/><TextBlock Text=\"{Binding ShortHash}\" FontFamily=\"Consolas\" Margin=\"10,0\" VerticalAlignment=\"Center\"/><TextBlock Text=\"{Binding Subject}\" VerticalAlignment=\"Center\" TextTrimming=\"CharacterEllipsis\"/></DockPanel></DataTemplate>"),
        };
        var message = new TextBox { AcceptsReturn = true, Height = 110, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        list.SelectionChanged += (_, _) => message.Text = (list.SelectedItem as Line)?.Message ?? "";
        message.TextChanged += (_, _) =>
        {
            if (list.SelectedItem is not Line l || l.Message == message.Text) return;
            l.Message = message.Text;
            if (l.Action == 0) { l.Action = 1; items[items.IndexOf(l)] = l; list.SelectedItem = l; } // 動手改訊息就自動切成「改訊息」
        };
        Button B(string t, Action a) { var b = new Button { Content = t, Margin = new(0, 0, 6, 0) }; b.Click += (_, _) => a(); return b; }
        void Move(int d) { int i = list.SelectedIndex, j = i + d; if (i >= 0 && j >= 0 && j < items.Count) { items.Move(i, j); list.SelectedIndex = j; } }
        var error = new TextBlock { Foreground = Draw.Brush("#B3261E"), TextWrapping = TextWrapping.Wrap };
        var w = new Window { Title = "整理 commit", Owner = owner, Width = 780, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = owner.FontFamily, FontSize = 13, Background = Brushes.White, ShowInTaskbar = false };
        List<RebaseStep> Steps() => items.Reverse().Select(l => new RebaseStep(l.Hash, (RebaseAction)l.Action, l.Message.Trim())).ToList();
        var run = B("開始整理", () =>
        {
            var s = Steps();
            if (s.FirstOrDefault(x => x.Action != RebaseAction.Drop)?.Action is RebaseAction.Squash or RebaseAction.Fixup) error.Text = "最下面（最舊）的一筆沒有更舊的可以併入，請改成保留。";
            else if (s.Any(x => x.Action == RebaseAction.Reword && x.Message == "")) error.Text = "改訊息的 commit 不能是空白訊息。";
            else w.DialogResult = true;
        });
        var cancel = B("取消", () => { }); cancel.IsCancel = true;
        var buttons = new DockPanel { Margin = new(0, 12, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { run, cancel } };
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);
        buttons.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { B("往上移（較新）", () => Move(-1)), B("往下移（較舊）", () => Move(1)) } });
        w.Content = new StackPanel
        {
            Margin = new(16),
            Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8), Text = "最新的在最上面。這些 commit 的 SHA 都會改變。" + (pushed ? "其中有已經推送過的 commit，整理後要強制推送，其他人可能受影響。" : "") },
                new Border { BorderBrush = Draw.Brush("#DCE1E6"), BorderThickness = new(1), Child = list },
                new TextBlock { Text = "選取的 commit 訊息", Margin = new(0, 10, 0, 3) }, message, error, buttons,
            },
        };
        list.SelectedIndex = 0;
        return w.ShowDialog() == true ? Steps() : null;
    }
}
