using System.IO;
using System.Windows;
using DeskTag.Services;
using DeskTag.Views;
using WpfApp = System.Windows.Application;

namespace DeskTag;

public partial class App : WpfApp
{
    private SingleInstanceGuard? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CrashLogger.Install(this);

        var store = new DataStore();
        store.EnsureDefaultTags();
        ThemeService.ApplyTheme(store.Load().Theme);

        var mover = new FileMoverService(store);

        // 右键菜单唤起的快速贴标签模式：自动将资源管理器多选拉起的多个进程合并为一个弹窗
        List<string> tagFiles = ParseTagFilesArg(e.Args);
        if (tagFiles.Count > 0)
        {
            List<string>? merged = TagBatchCollector.CollectOrForward(tagFiles);
            if (merged is null || merged.Count == 0)
            {
                Shutdown(0);
                return;
            }
            var quickDlg = new QuickTagDialog(store, mover, merged);
            ThemeService.ApplyWindowTitleBarTheme(quickDlg);
            quickDlg.ShowDialog();
            Shutdown(0);
            return;
        }

        // 主程序单实例防多开：若已有实例在运行，唤醒已有主窗口并静默退出
        _singleInstance = new SingleInstanceGuard();
        if (!_singleInstance.IsPrimaryInstance)
        {
            SingleInstanceGuard.NotifyPrimaryInstance();
            _singleInstance.Dispose();
            Shutdown(0);
            return;
        }

        var mainWindow = new MainWindow(store, mover);
        MainWindow = mainWindow;
        ThemeService.ApplyWindowTitleBarTheme(mainWindow);

        _singleInstance.StartListening(() =>
            Dispatcher.BeginInvoke(() => mainWindow.ShowAndActivate()));

        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    private static List<string> ParseTagFilesArg(string[] args)
    {
        var result = new List<string>();
        bool collecting = false;
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--tag-files", StringComparison.OrdinalIgnoreCase))
            {
                collecting = true;
                continue;
            }
            if (collecting)
            {
                if (arg.StartsWith("--", StringComparison.Ordinal))
                {
                    break;
                }
                if (File.Exists(arg) || Directory.Exists(arg))
                {
                    result.Add(Path.GetFullPath(arg));
                }
            }
        }
        return result;
    }
}
