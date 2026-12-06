using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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

    /// <summary>优先读取已安装的旧版目录方便覆盖升级，否则使用默认的 LocalAppData 目录。</summary>
    public static string GetDefaultInstallDir()
    {
        string? existing = InstallerEngine.TryGetExistingInstallDir();
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Programs", "DeskTag");
    }
}

public static class InstallerEngine
{
    private const string CompressedPayloadResourceName = "DeskTag.Payload.DeskTag.exe.gz";
    private const string LegacyPayloadResourceName = "DeskTag.Payload.DeskTag.exe";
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

    /// <summary>从程序集元数据动态读取当前安装包版本号（与 Directory.Build.props 保持一致）。</summary>
    public static string GetAppVersionString()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is null ? "3.5.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    /// <summary>检测本机注册表中已存在的 DeskTag 安装路径，便于老用户一键覆盖升级。</summary>
    public static string? TryGetExistingInstallDir()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(UninstallRegKey);
            string? loc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
            {
                return loc.Trim();
            }
        }
        catch { }
        return null;
    }

    /// <summary>读取内嵌载荷原始体积并加上卸载器体积，返回安装所需的真实字节估算。</summary>
    public static long GetEstimatedInstallBytes()
    {
        long mainBytes = 512 * 1024;
        try
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            using Stream? brStream = asm.GetManifestResourceStream(CompressedPayloadResourceName);
            if (brStream is not null && brStream.Length >= 8)
            {
                byte[] header = new byte[8];
                if (brStream.Read(header, 0, 8) == 8)
                {
                    long rawLen = BitConverter.ToInt64(header, 0);
                    if (rawLen > 0) mainBytes = rawLen;
                }
            }
            else
            {
                using Stream? rawStream = asm.GetManifestResourceStream(LegacyPayloadResourceName);
                if (rawStream is not null && rawStream.Length > 0)
                {
                    mainBytes = rawStream.Length;
                }
            }
        }
        catch { }

        long uninstallerBytes = 0;
        try
        {
            string? self = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(self) && File.Exists(self))
            {
                uninstallerBytes = new FileInfo(self).Length;
            }
        }
        catch { }

        return mainBytes + uninstallerBytes;
    }

    private static void ExtractPayload(string targetExe)
    {
        Assembly asm = Assembly.GetExecutingAssembly();
        string tmp = targetExe + ".tmp";

        using Stream? gzStream = asm.GetManifestResourceStream(CompressedPayloadResourceName);
        if (gzStream is not null)
        {
            // 跳过前 8 字节原始文件长度头，流式 GZip 解压释放主程序
            byte[] header = new byte[8];
            if (gzStream.Read(header, 0, 8) != 8)
            {
                throw new InvalidDataException("安装包内嵌 GZip 载荷头损坏");
            }
            using (var gzip = new GZipStream(gzStream, CompressionMode.Decompress))
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                gzip.CopyTo(fs);
            }
            File.Move(tmp, targetExe, overwrite: true);
            return;
        }

        using Stream? rawStream = asm.GetManifestResourceStream(LegacyPayloadResourceName);
        if (rawStream is null)
        {
            throw new InvalidOperationException($"安装包缺少内嵌主程序资源：{CompressedPayloadResourceName}");
        }

        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            rawStream.CopyTo(fs);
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
        long totalBytes = 0;
        if (File.Exists(targetExe)) totalBytes += new FileInfo(targetExe).Length;
        if (File.Exists(uninstallerPath)) totalBytes += new FileInfo(uninstallerPath).Length;
        long sizeKb = Math.Max(1, totalBytes / 1024);

        using RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegKey);
        key.SetValue("DisplayName", "DeskTag - 桌面标签分类与归档", RegistryValueKind.String);
        key.SetValue("DisplayVersion", GetAppVersionString(), RegistryValueKind.String);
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
