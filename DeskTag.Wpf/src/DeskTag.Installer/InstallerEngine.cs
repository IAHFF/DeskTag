using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeskTag.Installer;

public sealed class InstallOptions
{
    public string InstallDir { get; set; } = GetDefaultInstallDir();
    public bool CreateDesktopShortcut { get; set; } = true;
    public bool CreateStartMenuShortcut { get; set; } = true;
    public bool RegisterContextMenu { get; set; } = true;
    public bool LaunchAtStartup { get; set; } = false;

    public static string GetDefaultInstallDir()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", "DeskTag");
    }
}

public static class InstallerEngine
{
    private const string PayloadResourceName = "DeskTag.Payload.DeskTag.exe";
    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeskTag";
    private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "DeskTag";
    private const string ContextMenuKeyName = "DeskTagArchive";
    private const string ContextMenuLabel = "DeskTag：贴标签并归档...";
    private static readonly string[] ContextMenuRoots =
    {
        @"Software\Classes\*\shell",
        @"Software\Classes\Directory\shell",
    };

    /// <summary>执行完整安装流程并上报进度。</summary>
    public static string Install(InstallOptions options, Action<int, string>? reportProgress = null)
    {
        string installDir = Path.GetFullPath(options.InstallDir.Trim());
        if (string.IsNullOrWhiteSpace(installDir))
        {
            throw new ArgumentException("安装路径不能为空");
        }

        reportProgress?.Invoke(10, "正在检查并关闭运行中的 DeskTag...");
        StopRunningDeskTag();

        reportProgress?.Invoke(25, $"正在准备安装目录：{installDir}");
        Directory.CreateDirectory(installDir);

        string targetExe = Path.Combine(installDir, "DeskTag.exe");
        reportProgress?.Invoke(45, "正在释放 DeskTag 主程序...");
        ExtractPayload(targetExe);

        // 复制自身到安装目录作为卸载器，便于在“已安装的应用”中随时卸载
        string uninstallerPath = Path.Combine(installDir, "Uninstall.exe");
        string? currentExe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(currentExe) &&
            File.Exists(currentExe) &&
            !string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
        {
            reportProgress?.Invoke(60, "正在写入卸载组件...");
            File.Copy(currentExe, uninstallerPath, overwrite: true);
        }

        if (options.CreateDesktopShortcut)
        {
            reportProgress?.Invoke(72, "正在创建桌面快捷方式...");
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcut(targetExe, Path.Combine(desktop, "DeskTag.lnk"), "DeskTag - Windows 桌面标签分类与归档");
        }

        if (options.CreateStartMenuShortcut)
        {
            reportProgress?.Invoke(80, "正在创建开始菜单快捷方式...");
            string startMenu = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                "DeskTag");
            Directory.CreateDirectory(startMenu);
            CreateShortcut(targetExe, Path.Combine(startMenu, "DeskTag.lnk"), "DeskTag - Windows 桌面标签分类与归档");
            if (File.Exists(uninstallerPath))
            {
                CreateShortcut(uninstallerPath, Path.Combine(startMenu, "卸载 DeskTag.lnk"), "卸载 DeskTag", "--uninstall");
            }
        }

        if (options.RegisterContextMenu)
        {
            reportProgress?.Invoke(88, "正在注册 Windows 右键菜单...");
            RegisterContextMenu(targetExe);
        }

        if (options.LaunchAtStartup)
        {
            reportProgress?.Invoke(93, "正在配置开机自动启动...");
            SetStartup(targetExe, enable: true);
        }

        reportProgress?.Invoke(97, "正在写入系统应用注册信息...");
        RegisterUninstallerEntry(installDir, targetExe, uninstallerPath);

        reportProgress?.Invoke(100, "安装完成！");
        return targetExe;
    }

    /// <summary>执行完整卸载流程（清理快捷方式、右键菜单、开机自启、注册表与安装目录）。</summary>
    public static void Uninstall(string? explicitInstallDir = null)
    {
        StopRunningDeskTag();

        string? installDir = explicitInstallDir;
        if (string.IsNullOrWhiteSpace(installDir))
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRegKey);
            installDir = key?.GetValue("InstallLocation") as string;
        }

        // 移除桌面快捷方式
        try
        {
            string desktopLnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "DeskTag.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
        }
        catch { }

        // 移除开始菜单文件夹
        try
        {
            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                "DeskTag");
            if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, recursive: true);
        }
        catch { }

        UnregisterContextMenu();
        SetStartup(string.Empty, enable: false);
        Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false);

        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
        {
            // 先删除主程序；卸载器自身若位于安装目录内，通过延迟 cmd 在进程退出后清理干净
            string mainExe = Path.Combine(installDir, "DeskTag.exe");
            try { if (File.Exists(mainExe)) File.Delete(mainExe); } catch { }

            string currentExe = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrEmpty(currentExe) &&
                currentExe.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
            {
                ScheduleSelfDirectoryCleanup(installDir);
            }
            else
            {
                try { Directory.Delete(installDir, recursive: true); } catch { }
            }
        }
    }

    private static void ExtractPayload(string targetExe)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        using Stream? stream = asm.GetManifestResourceStream(PayloadResourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"安装包缺少内嵌主程序资源：{PayloadResourceName}");
        }

        string tmp = targetExe + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.CopyTo(fs);
        }
        File.Move(tmp, targetExe, overwrite: true);
    }

    private static void StopRunningDeskTag()
    {
        foreach (Process proc in Process.GetProcessesByName("DeskTag"))
        {
            try
            {
                proc.CloseMainWindow();
                if (!proc.WaitForExit(1500))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                }
            }
            catch
            {
                // 忽略已退出或无权限的进程
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static void CreateShortcut(string targetPath, string shortcutPath, string description, string arguments = "")
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            dynamic dynShell = shell;
            shortcut = dynShell.CreateShortcut(shortcutPath);
            dynamic dynShortcut = shortcut;
            dynShortcut.TargetPath = targetPath;
            dynShortcut.Arguments = arguments;
            dynShortcut.WorkingDirectory = Path.GetDirectoryName(targetPath) ?? string.Empty;
            dynShortcut.Description = description;
            dynShortcut.Save();
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    private static void RegisterContextMenu(string targetExe)
    {
        string command = $"\"{targetExe}\" --tag-files \"%1\"";
        foreach (string root in ContextMenuRoots)
        {
            string basePath = $@"{root}\{ContextMenuKeyName}";
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(basePath))
            {
                key.SetValue(string.Empty, ContextMenuLabel, RegistryValueKind.String);
                key.SetValue("Icon", "shell32.dll,-16763", RegistryValueKind.String);
            }
            using (RegistryKey cmdKey = Registry.CurrentUser.CreateSubKey($@"{basePath}\command"))
            {
                cmdKey.SetValue(string.Empty, command, RegistryValueKind.String);
            }
        }
    }

    private static void UnregisterContextMenu()
    {
        foreach (string root in ContextMenuRoots)
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"{root}\{ContextMenuKeyName}", throwOnMissingSubKey: false);
        }
    }

    private static void SetStartup(string targetExe, bool enable)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegKey, writable: true);
        if (key is null) return;
        if (enable && !string.IsNullOrWhiteSpace(targetExe))
        {
            key.SetValue(StartupValueName, $"\"{targetExe}\"", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(StartupValueName, throwOnMissingValue: false);
        }
    }

    private static void RegisterUninstallerEntry(string installDir, string targetExe, string uninstallerPath)
    {
        long sizeKb = File.Exists(targetExe) ? Math.Max(1, new FileInfo(targetExe).Length / 1024) : 256;
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegKey);
        key.SetValue("DisplayName", "DeskTag - 桌面标签分类与归档", RegistryValueKind.String);
        key.SetValue("DisplayVersion", "1.0.0", RegistryValueKind.String);
        key.SetValue("Publisher", "DeskTag", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDir, RegistryValueKind.String);
        key.SetValue("DisplayIcon", targetExe, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall", RegistryValueKind.String);
        key.SetValue("EstimatedSize", (int)sizeKb, RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void ScheduleSelfDirectoryCleanup(string installDir)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{installDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
            });
        }
        catch { }
    }
}
