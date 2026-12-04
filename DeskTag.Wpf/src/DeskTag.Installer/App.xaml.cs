using System.Windows;
using WpfApp = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Installer;

public partial class App : WpfApp
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            MessageBoxResult confirm = WpfMessageBox.Show(
                "确定要卸载 DeskTag 吗？\n\n（仅卸载软件本体与快捷方式，不会删除你已归档的文件和标签配置数据）",
                "卸载 DeskTag",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                try
                {
                    InstallerEngine.Uninstall();
                    WpfMessageBox.Show("DeskTag 已成功卸载。", "卸载完成", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    WpfMessageBox.Show($"卸载过程中出现错误：{ex.Message}", "卸载失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            Shutdown(0);
            return;
        }

        var win = new InstallerWindow();
        MainWindow = win;
        win.Show();
    }
}
