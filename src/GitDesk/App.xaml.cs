using System.Windows;

namespace GitDesk;

public partial class App : Application
{
    /// <summary>測試自己開視窗。正式的啟動流程會用使用者的設定檔，還會掃描真的專案，測試不能走那段。</summary>
    internal static bool Testing;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (Testing) return;
        bool bench = e.Args is ["--bench", ..];
        MainWindow w;
        try { Git.EnsureFound(); w = new MainWindow(Settings.Load(readOnly: bench)); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or TypeInitializationException or GitException)
        {
            MessageBox.Show((ex.InnerException ?? ex).Message, "Git Desk 無法啟動");
            Shutdown(1);
            return;
        }
        MainWindow = w;
        w.Show();
        if (!bench) w.StartUpdateCheck();
        // 量測模式：GitDesk.exe --bench <repo> <commit> <輸出資料夾> [檔案路徑...]
        if (e.Args is ["--bench", var repo, var commit, var outDir, .. var files]) _ = Bench.RunAsync(w, repo, commit, outDir, files);
    }
}
