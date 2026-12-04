using System.IO;
using System.Windows;
using DeskTag.Services;
using DeskTag.Views;
using WpfApp = System.Windows.Application;

namespace DeskTag;

public partial class App : WpfApp
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var store = new DataStore();
        store.EnsureDefaultTags();
        var mover = new FileMoverService(store);

        // 检查是否为 Windows 右键菜单唤起的快速贴标签模式：DeskTag.exe --tag-files <path1> ...
        List<string> tagFiles = ParseTagFilesArg(e.Args);
        if (tagFiles.Count > 0)
        {
            var quickDlg = new QuickTagDialog(store, mover, tagFiles);
            quickDlg.ShowDialog();
            Shutdown(0);
            return;
        }

        var mainWindow = new MainWindow(store, mover);
        MainWindow = mainWindow;
        mainWindow.Show();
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
