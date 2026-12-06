using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DeskTag.Services;

/// <summary>
/// Windows 原生系统文件图标提取与缓存服务：通过 SHGetFileInfo 获取真实彩色文件/文件夹图标。
/// </summary>
public static class ShellIconService
{
    private const uint ShgfiIcon = 0x000000100;
    private const uint ShgfiSmallIcon = 0x000000001;
    private const uint ShgfiUseFileAttributes = 0x000000010;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeDirectory = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        out ShFileInfo psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly ConcurrentDictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    // 可执行文件与快捷方式各自拥有独立图标，需按完整路径缓存；普通文档/图片按扩展名复用缓存
    private static readonly HashSet<string> PerFileIconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".url", ".cur", ".appref-ms",
    };

    public static ImageSource? GetIcon(string fullPath, bool isDir)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;

        string ext = isDir ? string.Empty : Path.GetExtension(fullPath);
        string cacheKey;
        bool usePathDirectly;

        if (isDir)
        {
            cacheKey = "::DIR::";
            usePathDirectly = false;
        }
        else if (PerFileIconExtensions.Contains(ext) && File.Exists(fullPath))
        {
            cacheKey = fullPath;
            usePathDirectly = true;
        }
        else
        {
            cacheKey = string.IsNullOrEmpty(ext) ? "::NOEXT::" : ext;
            usePathDirectly = false;
        }

        return IconCache.GetOrAdd(cacheKey, _ => ExtractIcon(fullPath, isDir, usePathDirectly));
    }

    private static ImageSource? ExtractIcon(string fullPath, bool isDir, bool usePathDirectly)
    {
        uint flags = ShgfiIcon | ShgfiSmallIcon;
        uint attrs = isDir ? FileAttributeDirectory : FileAttributeNormal;
        string queryPath = fullPath;

        if (!usePathDirectly)
        {
            flags |= ShgfiUseFileAttributes;
            queryPath = isDir ? "folder" : ("file" + Path.GetExtension(fullPath));
        }

        IntPtr res = SHGetFileInfo(queryPath, attrs, out ShFileInfo shfi, (uint)Marshal.SizeOf<ShFileInfo>(), flags);
        if (res == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                shfi.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(18, 18));
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }
}
