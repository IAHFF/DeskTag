using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskTag.Models;
using DeskTag.Services;
using WinForms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>MainWindow 系统设置分部：主题、全局热键录制、右键菜单、多收件箱、备份、便携模式与更新检查。</summary>
public partial class MainWindow
{
    private void LoadSettingsUi()
    {
        _loadingSettings = true;
        AppDataState state = _store.Load();
        ShowDropBarCheck.IsChecked = state.ShowDropBarOnStart;
        DropBarAutoHideCheck.IsChecked = state.DropBarAutoHide;
        MinimizeToTrayCheck.IsChecked = state.MinimizeToTrayOnClose;
        StartupCheck.IsChecked = ShellIntegration.IsStartupEnabled();
        GlobalHotkeyCheck.IsChecked = state.GlobalHotkeyEnabled;
        HotkeyRecordBox.Text = string.IsNullOrWhiteSpace(state.GlobalHotkeyDisplay) ? "Alt + Q" : state.GlobalHotkeyDisplay;
        MonitorDownloadsCheck.IsChecked = state.MonitorDownloadsFolder;
        CustomInboxBox.Text = state.CustomInboxDir;
        DeepSearchCheck.IsChecked = state.DeepSearchSubFolders;
        UpdateRepoBox.Text = string.IsNullOrWhiteSpace(state.UpdateRepoSlug)
            ? UpdateCheckService.DefaultRepoSlug
            : state.UpdateRepoSlug;
        CurrentVersionHintText.Text =
            $"当前版本：v{UpdateCheckService.GetCurrentVersionString()}。已默认关联官方仓库 IAHFF/DeskTag，点击即可检测最新 Release 并下载升级。";
        PortableModeCheck.IsChecked = DataStore.IsPortableMode();

        ThemeModeCombo.SelectedIndex = state.Theme switch
        {
            ThemeMode.Light => 1,
            ThemeMode.Dark => 2,
            _ => 0,
        };
        AutoRuleModeCombo.SelectedIndex = state.AutoRuleMode switch
        {
            AutoRuleMode.AutoMove => 1,
            AutoRuleMode.NotifyOnly => 2,
            _ => 0,
        };
        CooldownCombo.SelectedIndex = state.CooldownHours switch
        {
            1 => 1,
            6 => 2,
            24 => 3,
            72 => 4,
            _ => 0,
        };

        LoadTranslatorSettingsUi(state.Translator);

        _loadingSettings = false;
        RefreshContextMenuStatus();
    }

    private void RefreshContextMenuStatus()
    {
        if (ShellIntegration.IsContextMenuRegistered())
        {
            CtxStatusText.Text = "当前状态：✅ 已注册到 Windows 右键菜单";
            CtxStatusText.Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#059669"));
        }
        else
        {
            CtxStatusText.Text = "当前状态：未注册";
            CtxStatusText.Foreground = (WpfBrush)FindResource("TextMutedBrush");
        }
    }

    private void RegisterCtx_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShellIntegration.RegisterContextMenu();
        RefreshContextMenuStatus();
        WpfMessageBox.Show(this, msg, "右键菜单集成", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void UnregisterCtx_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShellIntegration.UnregisterContextMenu();
        RefreshContextMenuStatus();
        WpfMessageBox.Show(this, msg, "右键菜单集成", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OpenDesktopDir_Click(object sender, RoutedEventArgs e) => ShellIntegration.OpenInExplorer(_desktopDir);

    private void ShowDropBarCheck_Click(object sender, RoutedEventArgs e)
    {
        bool show = ShowDropBarCheck.IsChecked == true;
        _store.Update(s => s.ShowDropBarOnStart = show);
        if (show)
        {
            _dropBar.Show();
            _dropBar.SlideOutFromEdge();
        }
        else
        {
            _dropBar.Hide();
        }
    }

    private void DropBarAutoHideCheck_Click(object sender, RoutedEventArgs e)
    {
        bool autoHide = DropBarAutoHideCheck.IsChecked == true;
        _store.Update(s => s.DropBarAutoHide = autoHide);
        _dropBar.AutoHideEnabled = autoHide;
    }

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartupCheck.IsChecked == true;
        var (ok, msg) = ShellIntegration.SetStartupEnabled(enable);
        StatusBarText.Text = msg;
        if (!ok)
        {
            StartupCheck.IsChecked = !enable;
            WpfMessageBox.Show(this, msg, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ThemeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        ThemeMode mode = ThemeModeCombo.SelectedIndex switch
        {
            1 => ThemeMode.Light,
            2 => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        _store.Update(s => s.Theme = mode);
        ThemeService.ApplyTheme(mode);
        StatusBarText.Text = mode switch
        {
            ThemeMode.Dark => "已切换为深色模式",
            ThemeMode.Light => "已切换为浅色模式",
            _ => "已切换为跟随 Windows 系统主题",
        };
    }

    private void MinimizeToTrayCheck_Click(object sender, RoutedEventArgs e)
    {
        bool minToTray = MinimizeToTrayCheck.IsChecked == true;
        _store.Update(s => s.MinimizeToTrayOnClose = minToTray);
    }

    private void GlobalHotkeyCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = GlobalHotkeyCheck.IsChecked == true;
        _store.Update(s => s.GlobalHotkeyEnabled = enable);
        ApplyConfiguredGlobalHotkey(showWarningOnFail: enable);
    }

    private void ApplyConfiguredGlobalHotkey(bool showWarningOnFail = false)
    {
        AppDataState state = _store.Load();
        if (!state.GlobalHotkeyEnabled)
        {
            _hotkeyService.Unregister(GlobalHotkeyService.SearchHotkeyId);
            StatusBarText.Text = "已关闭全局检索快捷键";
        }
        else
        {
            uint mods = state.GlobalHotkeyModifiers == 0 ? GlobalHotkeyService.ModAlt : state.GlobalHotkeyModifiers;
            uint vk = state.GlobalHotkeyVirtualKey == 0 ? 0x51u : state.GlobalHotkeyVirtualKey;
            string display = string.IsNullOrWhiteSpace(state.GlobalHotkeyDisplay) ? "Alt + Q" : state.GlobalHotkeyDisplay;

            bool ok = _hotkeyService.Register(this, GlobalHotkeyService.SearchHotkeyId, mods, vk, OpenQuickSearch);
            StatusBarText.Text = ok ? $"已启用全局快捷键 {display}" : $"注册全局快捷键 {display} 失败（可能被其他软件占用）";
            if (!ok && showWarningOnFail)
            {
                WpfMessageBox.Show(this, $"快捷键 {display} 可能被其他软件占用，请在下方重新录制其他组合键。", "快捷键提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        ApplyTranslatorHotkeys(showWarningOnFail);
    }

    private void HotkeyRecordBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (GlobalHotkeyService.TryParseHotkey(Keyboard.Modifiers, key, out uint mods, out uint vk, out string display))
        {
            e.Handled = true;
            string? conflict = GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SearchHotkeyId, mods, vk, _store.Load());
            if (conflict is not null)
            {
                WpfMessageBox.Show(this, $"快捷键 {display} 已被「{conflict}」占用，请换用其他组合键。", "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            HotkeyRecordBox.Text = display;
            _store.Update(s =>
            {
                s.GlobalHotkeyModifiers = mods;
                s.GlobalHotkeyVirtualKey = vk;
                s.GlobalHotkeyDisplay = display;
            });
            ApplyConfiguredGlobalHotkey(showWarningOnFail: true);
        }
    }

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        string? conflict = GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SearchHotkeyId, GlobalHotkeyService.ModAlt, 0x51, _store.Load());
        if (conflict is not null)
        {
            WpfMessageBox.Show(this, $"默认快捷键 Alt + Q 当前已被「{conflict}」占用，请先调整该项快捷键。", "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        HotkeyRecordBox.Text = "Alt + Q";
        _store.Update(s =>
        {
            s.GlobalHotkeyModifiers = GlobalHotkeyService.ModAlt;
            s.GlobalHotkeyVirtualKey = 0x51;
            s.GlobalHotkeyDisplay = "Alt + Q";
        });
        ApplyConfiguredGlobalHotkey(showWarningOnFail: true);
    }

    private void MonitorDownloadsCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = MonitorDownloadsCheck.IsChecked == true;
        _store.Update(s => s.MonitorDownloadsFolder = enable);
        RebuildInboxSourcesAndWatchers();
        RefreshDesktop();
        StatusBarText.Text = enable ? $"已开启监测下载文件夹：{_downloadsDir}" : "已关闭下载文件夹监测";
    }

    private void BrowseCustomInbox_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "选择要额外作为收件箱监测的文件夹",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            CustomInboxBox.Text = dlg.SelectedPath;
            _store.Update(s => s.CustomInboxDir = dlg.SelectedPath);
            RebuildInboxSourcesAndWatchers();
            RefreshDesktop();
            StatusBarText.Text = $"已添加额外收件箱：{dlg.SelectedPath}";
        }
    }

    private void ClearCustomInbox_Click(object sender, RoutedEventArgs e)
    {
        CustomInboxBox.Text = string.Empty;
        _store.Update(s => s.CustomInboxDir = string.Empty);
        RebuildInboxSourcesAndWatchers();
        RefreshDesktop();
        StatusBarText.Text = "已清空额外收件箱目录";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        string repo = UpdateRepoBox.Text.Trim();
        _store.Update(s => s.UpdateRepoSlug = repo);

        CheckUpdateBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在连接 GitHub Releases 检查最新版本...";
        try
        {
            UpdateCheckResult res = await UpdateCheckService.CheckGitHubReleaseAsync(repo);
            UpdateStatusText.Text = res.Message;
            if (res.Success && res.HasUpdate && !string.IsNullOrWhiteSpace(res.ReleaseUrl))
            {
                MessageBoxResult open = WpfMessageBox.Show(
                    this,
                    $"{res.Message}\n\n是否立即打开 GitHub Release 页面下载最新版？",
                    "发现新版本",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes)
                {
                    ShellIntegration.OpenInExplorer(res.ReleaseUrl);
                }
            }
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
        }
    }

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 DeskTag 配置备份",
            Filter = "DeskTag 备份文件 (*.json)|*.json",
            FileName = $"DeskTag_Backup_{DateTime.Now:yyyyMMdd}.json",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                _store.ExportBackup(dlg.FileName);
                StatusBarText.Text = $"配置已导出到：{dlg.FileName}（已自动脱敏 API Key）";
                WpfMessageBox.Show(this, $"配置备份已成功导出到：\n{dlg.FileName}\n\n为保障账号安全，AI 翻译 API Key 已自动脱敏剔除。", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, $"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要恢复的 DeskTag 配置备份",
            Filter = "DeskTag 备份文件 (*.json)|*.json",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                int count = _store.ImportBackup(dlg.FileName);
                AppDataState state = _store.Load();
                ThemeService.ApplyTheme(state.Theme);
                LoadSettingsUi();
                RefreshAll();
                StatusBarText.Text = $"已成功导入 {count} 个标签配置";
                WpfMessageBox.Show(this, $"已成功恢复 {count} 个标签及设置！", "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, $"导入失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OpenLogDirectory_Click(object sender, RoutedEventArgs e)
    {
        string logDir = CrashLogger.GetLogDirectory();
        System.IO.Directory.CreateDirectory(logDir);
        ShellIntegration.OpenInExplorer(logDir);
    }

    private void PortableModeCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = PortableModeCheck.IsChecked == true;
        var (ok, msg) = DataStore.SetPortableMode(enable, _store.FilePath);
        if (!ok)
        {
            PortableModeCheck.IsChecked = !enable;
            WpfMessageBox.Show(this, msg, "便携模式", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        StatusBarText.Text = msg;
        WpfMessageBox.Show(this, msg, "便携模式", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
