using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace GitDesk;

public partial class DiffPane : UserControl
{
    string _repo = "";
    FileChange? _file;
    int _limit;
    CancellationTokenSource _cts = new();

    internal Task Loading { get; private set; } = Task.CompletedTask;
    public FileChange? File => _file;
    /// <summary>套用部分行的 patch：(標題, git 參數, patch)。由主視窗執行並重新整理。</summary>
    public Func<string, string[], byte[], Task>? Apply;

    public DiffPane() => InitializeComponent();

    DiffOptions Options => new(IgnoreSpace.IsChecked == true, int.Parse((string)((ComboBoxItem)ContextBox.SelectedItem).Tag));

    public void Clear(string message = "")
    {
        _cts.Cancel();
        _file = null;
        Header.Text = ""; Header.ToolTip = null;
        Reset(message);
        LineButtons.Visibility = Visibility.Collapsed;
    }

    void Reset(string message)
    {
        Lines.ItemsSource = null;
        Images.Visibility = TruncatedBar.Visibility = Visibility.Collapsed;
        OldImage.Source = NewImage.Source = null;
        Message.Text = message;
    }

    public void Show(string repo, FileChange f)
    {
        bool same = repo == _repo && f == _file; // 重新整理時保留已載入的行數
        _repo = repo; _file = f;
        if (!same) _limit = DiffReader.FirstLimit;
        Header.Text = f.Tip; Header.ToolTip = f.Tip;
        LineButtons.Visibility = Apply is not null && f.Area is Area.Staged or Area.Unstaged && f.OldPath is null && IgnoreSpace.IsChecked != true ? Visibility.Visible : Visibility.Collapsed;
        StageLines.Content = f.Area == Area.Staged ? "取消暫存選取的行" : "暫存選取的行";
        DiscardLines.Visibility = f.Area == Area.Unstaged ? Visibility.Visible : Visibility.Collapsed;
        StageLines.IsEnabled = DiscardLines.IsEnabled = false;
        Loading = LoadAsync(f, false);
    }

    async Task LoadAsync(FileChange f, bool more)
    {
        _cts.Cancel(); _cts = new();
        var ct = _cts.Token;
        using var busy = more ? Busy.Enter(LoadMore) : null;
        if (more) { LoadMore.IsEnabled = false; TruncatedText.Text = "載入中…"; }
        else Reset("讀取中…");
        try
        {
            if (!more) await Task.Delay(60, ct); // 按住方向鍵快速經過時不必每個都載入
            if (IsImage(f.Path) && await ShowImagesAsync(f, ct)) return;
            var d = await DiffReader.ReadAsync(_repo, f, Options, _limit, ct);
            ct.ThrowIfCancellationRequested();
            int keep = Lines.SelectedIndex, before = Lines.Items.Count;
            Lines.ItemsSource = d.Lines;
            if (more && d.Lines.Count > 0)
            {
                Lines.SelectedIndex = keep;
                Lines.ScrollIntoView(d.Lines[Math.Min(before, d.Lines.Count - 1)]);
            }
            else if (d.Lines.Count > 0) Lines.ScrollIntoView(d.Lines[0]);
            Message.Text = d.Lines.Count == 0 ? "沒有內容差異（可能是空檔案，或只有換行格式、空白不同）" : "";
            TruncatedBar.Visibility = d.Truncated ? Visibility.Visible : Visibility.Collapsed;
            TruncatedText.Text = $"內容很多，先顯示前 {d.Lines.Count:N0} 行。";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is GitException or IOException or Win32Exception or UnauthorizedAccessException) { Reset(e.Message); }
        finally { LoadMore.IsEnabled = true; }
    }

    static bool IsImage(string p) => Path.GetExtension(p).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".ico" or ".tif" or ".tiff";

    async Task<bool> ShowImagesAsync(FileChange f, CancellationToken ct)
    {
        var (old, now) = await Git.BlobsAsync(_repo, f, ct);
        ct.ThrowIfCancellationRequested();
        BitmapSource? a = Decode(old), b = Decode(now);
        if (a is null && b is null) return false;
        OldImage.Source = a; NewImage.Source = b;
        OldCaption.Text = Caption("修改前", a, old); NewCaption.Text = Caption("修改後", b, now);
        Images.Visibility = Visibility.Visible;
        Message.Text = "";
        return true;
    }

    static string Caption(string t, BitmapSource? i, byte[]? b) => b is null ? t + "：沒有這個檔案" : i is null ? t + "：無法顯示" : $"{t}：{i.PixelWidth} × {i.PixelHeight}，{b.Length / 1024.0:N0} KB";

    static BitmapSource? Decode(byte[]? b)
    {
        if (b is null) return null;
        try { var f = BitmapFrame.Create(new MemoryStream(b), BitmapCreateOptions.None, BitmapCacheOption.OnLoad); f.Freeze(); return f; }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or OverflowException or IOException or System.Runtime.InteropServices.COMException) { return null; }
    }

    void LoadMore_Click(object s, RoutedEventArgs e)
    {
        if (_file is null) return;
        _limit = (int)Math.Min(_limit * 10L, 5_000_000);
        Loading = LoadAsync(_file, true);
    }

    void Option_Changed(object s, RoutedEventArgs e) { if (IsInitialized && _file is not null) Show(_repo, _file); }

    void Lines_Selected(object s, SelectionChangedEventArgs e) =>
        StageLines.IsEnabled = DiscardLines.IsEnabled = Lines.SelectedItems.Cast<DiffLine>().Any(l => l.Kind is LineKind.Added or LineKind.Removed or LineKind.Hunk);

    void StageLines_Click(object s, RoutedEventArgs e) => Loading = ApplyAsync(false);
    void DiscardLines_Click(object s, RoutedEventArgs e)
    {
        if (Form.Confirm(Window.GetWindow(this), "捨棄選取的行", "選取的行會從工作目錄還原，無法復原。", "捨棄", true)) Loading = ApplyAsync(true);
    }

    internal async Task ApplyAsync(bool discard)
    {
        if (_file is not { } f || Apply is null || Lines.ItemsSource is not List<DiffLine> shown) return;
        using var _ = Busy.Enter(discard ? DiscardLines : StageLines);
        var selected = Lines.SelectedItems.Cast<DiffLine>().Select(l => l.Raw).ToHashSet();
        try
        {
            var raw = await Git.RunBytesAsync(_repo, Git.DiffArgs(f, Options), default);
            // 畫面上的內容和現在的檔案不同，就不能照舊的行號套用
            var now = DiffReader.Parse(new MemoryStream(raw), _limit).Lines;
            int n = TruncatedBar.Visibility == Visibility.Visible ? Math.Min(shown.Count, now.Count) - 1 : Math.Max(shown.Count, now.Count);
            if (!shown.Take(n).SequenceEqual(now.Take(n)))
            {
                Show(_repo, f);
                Form.Confirm(Window.GetWindow(this), "檔案剛被修改過", "這個檔案在你選取之後又有變動，已重新載入，請再選一次。", "關閉");
                return;
            }
            bool staged = f.Area == Area.Staged;
            if (Patch.Build(raw, selected, staged || discard) is { } patch)
                await Apply(discard ? "捨棄選取的行" : staged ? "取消暫存選取的行" : "暫存選取的行", Ops.ApplyPatch(!discard, staged || discard), patch);
        }
        catch (Exception e) when (e is GitException or Win32Exception) { Form.Confirm(Window.GetWindow(this), "無法套用", e.Message, "關閉"); }
    }

    void Lines_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Copy(); }
    }
    void Copy_Click(object s, RoutedEventArgs e) => Copy();

    void Copy()
    {
        // SelectedItems 依點選順序排列，要換回檔案順序
        var text = string.Join("\r\n", Lines.SelectedItems.Cast<DiffLine>().OrderBy(l => l.Raw).Select(l => l.Text));
        if (text != "") Ui.Copy(text);
    }
}

static class Ui
{
    public static void Copy(string text)
    {
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { } // 剪貼簿被其他程式占用，再按一次即可
    }
}
