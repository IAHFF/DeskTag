using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using WinForms = System.Windows.Forms;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Installer;

public partial class InstallerWindow : Window
{
    private string _installedExePath = string.Empty;
    private bool _finished;
    private readonly bool _detectedExistingInstall;
    private readonly string _requiredSpaceText;

    public InstallerWindow()
    {
        InitializeComponent();
        string ver = InstallerEngine.GetAppVersionString();
        Title = $"DeskTag v{ver} 安装程序";
        BannerTitleText.Text = $"DeskTag v{ver} 安装向导";

        long requiredBytes = InstallerEngine.GetEstimatedInstallBytes();
        _requiredSpaceText = FormatRequiredSpace(requiredBytes);
        _detectedExistingInstall = !string.IsNullOrWhiteSpace(InstallerEngine.TryGetExistingInstallDir());

        InstallDirBox.Text = InstallOptions.GetDefaultInstallDir();
        UpdateDiskSpaceHint();
    }

    private static string FormatRequiredSpace(long bytes)
    {
        double mb = bytes / (1024.0 * 1024.0);
        return mb < 1.0 ? $"约 {Math.Max(1, Math.Round(bytes / 1024.0)):0} KB" : $"约 {mb:F1} MB";
    }

    private void InstallDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateDiskSpaceHint();
    }

    private void UpdateDiskSpaceHint()
    {
        string upgradeTag = _detectedExistingInstall ? "（已自动定位旧版安装目录，覆盖升级保留全部配置）" : string.Empty;
        try
        {
            string raw = InstallDirBox.Text.Trim();
            string? root = Path.GetPathRoot(raw);
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                    DiskSpaceText.Text = $"所需空间：{_requiredSpaceText}    |    目标磁盘 {drive.Name} 可用空间：{freeGb:F1} GB{upgradeTag}";
                    return;
                }
            }
        }
        catch { }

        DiskSpaceText.Text = $"所需空间：{_requiredSpaceText}（免管理员权限即可安装）{upgradeTag}";
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "选择 DeskTag 软件安装目录",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        string current = InstallDirBox.Text.Trim();
        if (Directory.Exists(current))
        {
            dlg.InitialDirectory = current;
        }
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            string chosen = dlg.SelectedPath;
            // 若用户选的是根目录或通用软件目录（如 D:\Software），自动补全 \DeskTag 子目录防止文件散落
            string dirName = Path.GetFileName(chosen.TrimEnd('\\'));
            if (!string.Equals(dirName, "DeskTag", StringComparison.OrdinalIgnoreCase))
            {
                chosen = Path.Combine(chosen, "DeskTag");
            }
            InstallDirBox.Text = chosen;
        }
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            if (LaunchNowChk.IsChecked == true && File.Exists(_installedExePath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_installedExePath) { UseShellExecute = true });
                }
                catch { }
            }
            Close();
            return;
        }

        string dir = InstallDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            WpfMessageBox.Show(this, "请先选择有效的安装路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var options = new InstallOptions
        {
            InstallDir = dir,
            CreateDesktopShortcut = DesktopShortcutChk.IsChecked == true,
            CreateStartMenuShortcut = StartMenuShortcutChk.IsChecked == true,
            RegisterContextMenu = ContextMenuChk.IsChecked == true,
            LaunchAtStartup = StartupChk.IsChecked == true,
        };

        ConfigPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        InstallBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        InstalledPathHint.Text = $"目标路径：{Path.GetFullPath(options.InstallDir)}";

        try
        {
            _installedExePath = await Task.Run(() =>
                InstallerEngine.Install(options, (percent, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        InstallProgressBar.Value = percent;
                        ProgressStatusText.Text = msg;
                    });
                }));

            _finished = true;
            ProgressPanel.Visibility = Visibility.Collapsed;
            CompletePanel.Visibility = Visibility.Visible;
            CompleteSummaryText.Text = $"安装目录：{Path.GetDirectoryName(_installedExePath)}\n后续可在 Windows“设置 → 应用 → 已安装的应用”或开始菜单随时卸载。";
            OpenDirBtn.Visibility = Visibility.Visible;
            CancelBtn.Visibility = Visibility.Collapsed;
            InstallBtn.Content = "完成";
            InstallBtn.IsEnabled = true;
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigPanel.Visibility = Visibility.Visible;
            InstallBtn.IsEnabled = true;
            CancelBtn.IsEnabled = true;
            WpfMessageBox.Show(
                this,
                $"安装失败：{ex.Message}\n\n如果选择了受保护目录（如 C:\\Program Files），请尝试换到其他目录或以管理员身份运行安装程序。",
                "安装错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OpenDirBtn_Click(object sender, RoutedEventArgs e)
    {
        string? dir = Path.GetDirectoryName(_installedExePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
