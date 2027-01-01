using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GitDesk;

/// <summary>開真的視窗、走真的事件流程，量每步耗時與 UI 執行緒最長停頓，並存下畫面。</summary>
static class Bench
{
    static long _stall;

    public static async Task RunAsync(MainWindow w, string repo, string commit, string outDir, string[] paths)
    {
        var log = new StringBuilder();
        Directory.CreateDirectory(outDir);
        try
        {
            using var stop = new CancellationTokenSource();
            _ = Task.Run(() => Ping(w.Dispatcher, stop.Token));
            async Task Settle()
            {
                Task a, b;
                do { a = w.Loading; b = w.HistoryDiff.Loading; await a; await b; await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle); }
                while (a != w.Loading || b != w.HistoryDiff.Loading);
            }
            async Task Step(string name, Action act)
            {
                await Task.Delay(150); // 截圖造成的停頓不要算進來
                Interlocked.Exchange(ref _stall, 0);
                var sw = Stopwatch.StartNew();
                act();
                await Settle();
                var ms = sw.ElapsedMilliseconds;
                await Task.Delay(50);
                log.AppendLine($"{name}\t{ms} ms\t停頓 {Interlocked.Read(ref _stall)} ms\tcommit {w.CommitList.Items.Count:N0}\t檔案 {w.FileList.Items.Count:N0}\t行 {w.HistoryDiff.Lines.Items.Count:N0}\t記憶體 {Environment.WorkingSet >> 20} MB");
            }
            async Task Pick(string path)
            {
                var f = w.FileList.Items.Cast<FileChange>().FirstOrDefault(x => x.Path == path);
                if (f is null) { log.AppendLine($"找不到 {path}"); return; }
                await Step("開啟 " + f.Name, () => { w.FileList.SelectedItem = f; w.FileList.ScrollIntoView(f); });
            }
            void Shot(string name) => Screenshot((FrameworkElement)w.Content, Path.Combine(outDir, name));

            while (!w.RepoSummary.Text.Contains("個專案，")) await Task.Delay(50);
            await Settle();
            log.AppendLine(w.RepoSummary.Text);
            var item = w.RepoList.Items.Cast<RepoItem>().First(r => r.Path.Equals(Path.GetFullPath(repo), StringComparison.OrdinalIgnoreCase));
            await Step("開專案", () => w.OpenRepo(item, true));
            Shot("graph.png");
            var other = w.RepoList.Items.Cast<RepoItem>().First(r => r != item);
            await Step("開另一個專案", () => w.OpenRepo(other, true));
            await Step("切回分頁（含背後確認）", () => { w.OpenRepo(item, true); log.Append($"[畫面立即有 {w.CommitList.Items.Count:N0} 筆] "); });
            for (int i = 0; i < 3; i++) await Step("分支圖捲到底", () => w.CommitList.ScrollIntoView(w.CommitList.Items[^1]));
            var target = await Git.RunAsync(repo, default, "rev-parse", "--verify", "--end-of-options", commit + "^{commit}");
            await Step("跳到 commit", () => w.Jump(target.Trim()));
            if (w.FileList.Items.Count > 0) await Step("檔案清單捲到底", () => w.FileList.ScrollIntoView(w.FileList.Items[^1]));
            await Step("篩選 .cs", () => w.FileFilter.Text = ".cs");
            await Step("清除篩選", () => w.FileFilter.Text = "");
            foreach (var p in paths)
            {
                await Pick(p);
                if (w.HistoryDiff.Lines.Items.Count > 0) await Step("  捲到底", () => w.HistoryDiff.Lines.ScrollIntoView(w.HistoryDiff.Lines.Items[^1]));
            }
            int n = Math.Min(50, w.FileList.Items.Count);
            Interlocked.Exchange(ref _stall, 0);
            var quick = Stopwatch.StartNew();
            for (int i = 0; i < n; i++) { w.FileList.SelectedIndex = i; await Task.Delay(30); }
            await Settle();
            log.AppendLine($"連續切換 {n} 個檔案（每 30 ms）\t{quick.ElapsedMilliseconds} ms\t停頓 {Interlocked.Read(ref _stall)} ms");
            if (paths.Length > 0) await Pick(paths[0]);
            Shot("history.png");
            await Step("工作區", () => w.WorkMode.IsChecked = true);
            Shot("work.png");
            await w.ScanSessionsAsync();
            // 不截圖，對話內容不留檔
            async Task Sessions(string name, Func<Task> act)
            {
                await Task.Delay(150);
                Interlocked.Exchange(ref _stall, 0);
                var sw = Stopwatch.StartNew();
                await act();
                var ms = sw.ElapsedMilliseconds;
                await Task.Delay(50);
                log.AppendLine($"{name}\t{ms} ms\t停頓 {Interlocked.Read(ref _stall)} ms\tsession {w.SessionList.Items.Count:N0}");
            }
            async Task Shown(string id)
            {
                for (int i = 0; i < 300 && !w.ShownSession.StartsWith(id, StringComparison.Ordinal); i++) await Task.Delay(5);
                await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            }
            w.SessionScope.SelectedIndex = 1;
            await Sessions("打開 Session", async () => { w.SessionMode.IsChecked = true; await Shown(((SessionRow)w.SessionList.SelectedItem).S.Id); });
            for (int k = 1; k <= 4 && k < w.SessionList.Items.Count; k++)
                await Sessions("換看別的 session", async () => { w.SessionList.SelectedIndex = k; await Shown(((SessionRow)w.SessionList.SelectedItem).S.Id); });
            w.HistoryMode.IsChecked = true;
            await Sessions("再打開 Session", async () => { w.SessionMode.IsChecked = true; await Shown(w.ShownSession); });
            await Sessions("Session 更新一次", w.ScanSessionsAsync);
            stop.Cancel();
        }
        catch (Exception e) { log.AppendLine("失敗：" + e); }
        File.WriteAllText(Path.Combine(outDir, "bench.txt"), log.ToString());
        Application.Current.Shutdown();
    }

    internal static void Screenshot(FrameworkElement root, string file)
    {
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var rect = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            dc.DrawRectangle(Brushes.White, null, rect);
            dc.DrawRectangle(new VisualBrush(root), null, rect);
        }
        bmp.Render(dv);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file); png.Save(fs);
    }

    static async Task Ping(Dispatcher d, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            await d.InvokeAsync(() => { }, DispatcherPriority.Input);
            if (sw.ElapsedMilliseconds > Interlocked.Read(ref _stall)) Interlocked.Exchange(ref _stall, sw.ElapsedMilliseconds);
            await Task.Delay(5);
        }
    }
}
