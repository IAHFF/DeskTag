using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeskTag.Services;

/// <summary>Windows Shell 集成：真实桌面路径、.lnk 快捷方式、资源管理器定位与 HKCU 右键菜单注册。</summary>
public static class ShellIntegration
{
    private const string ContextMenuKeyName = "DeskTagArchive";
    private const string ContextMenuLabel = "DeskTag：贴标签并归档...";
    private const string StartupRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "DeskTag";
    private static readonly string[] ContextMenuRoots =
    {
        @"Software\Classes\*\shell",
        @"Software\Classes\Directory\shell",
    };

    /// <summary>获取当前用户真实桌面路径（自动兼容 OneDrive 重定向或自定义位置）。</summary>
    public static string GetDesktopDirectory()
    {
        string path = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            return path;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>获取当前用户真实的“下载 (Downloads)”文件夹路径。</summary>
    public static string GetDownloadsDirectory()
    {
        // FOLDERID_Downloads = {374DE290-123F-4565-9164-39C4925E467B}
        Guid downloadsGuid = new("374DE290-123F-4565-9164-39C4925E467B");
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(downloadsGuid, 0, IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
            {
                string? path = Marshal.PtrToStringUni(ptr);
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    return path;
                }
            }
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero) Marshal.FreeCoTaskMem(ptr);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>使用 WScript.Shell COM 创建标准 Windows .lnk 快捷方式，并安全释放 COM 引用。</summary>
    public static string CreateShortcut(string targetPath, string shortcutPath)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        string lnkPath = shortcutPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? shortcutPath
            : shortcutPath + ".lnk";

        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            throw new InvalidOperationException("当前系统不支持 WScript.Shell");
        }

        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            dynamic dynShell = shell;
            shortcut = dynShell.CreateShortcut(lnkPath);
            dynamic dynShortcut = shortcut;
            dynShortcut.TargetPath = fullTarget;
            dynShortcut.WorkingDirectory = Directory.Exists(fullTarget)
                ? fullTarget
                : (Path.GetDirectoryName(fullTarget) ?? string.Empty);
            dynShortcut.Description = $"DeskTag 归档快捷方式 -> {fullTarget}";
            dynShortcut.Save();
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
            {
                Marshal.FinalReleaseComObject(shortcut);
            }
            if (shell is not null && Marshal.IsComObject(shell))
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }

        return lnkPath;
    }

    /// <summary>在资源管理器中打开目录或高亮选中指定文件。</summary>
    public static void OpenInExplorer(string path, bool selectItem = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        try
        {
            if (selectItem)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch
        {
            // 忽略用户取消或无默认关联程序异常
        }
    }

    public static bool IsContextMenuRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey($@"{ContextMenuRoots[0]}\{ContextMenuKeyName}");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>向 HKCU 注册文件与文件夹右键菜单（免管理员权限）。</summary>
    public static (bool Ok, string Message) RegisterContextMenu()
    {
        string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, "无法获取当前可执行文件路径");
        }

        string command = $"\"{exePath}\" --tag-files \"%1\"";
        try
        {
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
            return (true, "已成功注册 Windows 右键菜单（支持文件与文件夹，立即生效）");
        }
        catch (Exception ex)
        {
            return (false, $"注册右键菜单失败：{ex.Message}");
        }
    }

    public static (bool Ok, string Message) UnregisterContextMenu()
    {
        try
        {
            foreach (string root in ContextMenuRoots)
            {
                string basePath = $@"{root}\{ContextMenuKeyName}";
                Registry.CurrentUser.DeleteSubKeyTree(basePath, throwOnMissingSubKey: false);
            }
            return (true, "已移除 Windows 右键菜单");
        }
        catch (Exception ex)
        {
            return (false, $"移除右键菜单失败：{ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct fileOp);

    /// <summary>将文件或文件夹安全移入 Windows 回收站（可随时从回收站恢复）。</summary>
    public static (bool Ok, string Message) MoveToRecycleBin(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return (false, "目标文件或文件夹已不存在");
        }

        const uint FoDelete = 0x0003;
        const ushort FofAllowUndo = 0x0040;
        const ushort FofNoConfirmation = 0x0010;
        const ushort FofSilent = 0x0004;

        var op = new ShFileOpStruct
        {
            wFunc = FoDelete,
            // SHFileOperation 要求路径列表以双空字符结尾
            pFrom = Path.GetFullPath(path) + "\0\0",
            fFlags = FofAllowUndo | FofNoConfirmation | FofSilent,
        };

        int code = SHFileOperation(ref op);
        if (code == 0 && !op.fAnyOperationsAborted)
        {
            return (true, $"已将“{Path.GetFileName(path)}”移入回收站");
        }
        return (false, $"移入回收站失败（错误码 {code}），文件可能正被占用");
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegKey, writable: false);
            return key?.GetValue(StartupValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>在 HKCU Run 项中开启或关闭开机自动启动（免管理员权限）。</summary>
    public static (bool Ok, string Message) SetStartupEnabled(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegKey, writable: true);
            if (key is null) return (false, "无法访问当前用户启动项注册表");

            if (enable)
            {
                string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(exePath)) return (false, "无法获取程序路径");
                key.SetValue(StartupValueName, $"\"{exePath}\"", RegistryValueKind.String);
                return (true, "已开启开机自动启动");
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
                return (true, "已关闭开机自动启动");
            }
        }
        catch (Exception ex)
        {
            return (false, $"设置开机自启失败：{ex.Message}");
        }
    }
}
