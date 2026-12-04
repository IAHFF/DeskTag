using System.IO;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>桌面文件扫描、安全过滤与默认分类器。</summary>
public static class DesktopClassifier
{
    private static readonly HashSet<string> IgnoredExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini",
        "thumbs.db",
        ".ds_store",
    };

    private static readonly HashSet<string> IgnoredTempSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tmp",
        ".crdownload",
        ".part",
        ".download",
        ".partial",
    };

    private static readonly Dictionary<FileCategory, HashSet<string>> CategoryExtensions = new()
    {
        [FileCategory.Document] = new(StringComparer.OrdinalIgnoreCase)
        {
            ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf",
            ".txt", ".md", ".csv", ".rtf", ".wps", ".et", ".dps",
            ".json", ".xml", ".yaml", ".yml", ".ini", ".log",
        },
        [FileCategory.Image] = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg",
            ".ico", ".tif", ".tiff", ".psd", ".ai", ".heic",
        },
        [FileCategory.Media] = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm",
            ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a",
        },
        [FileCategory.Archive] = new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".iso",
        },
        [FileCategory.App] = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".msi", ".bat", ".cmd", ".ps1", ".lnk", ".url", ".appref-ms",
        },
    };

    /// <summary>判断是否为系统隐藏文件或未完成下载临时文件，避免误移。</summary>
    public static bool ShouldIgnoreEntry(string name, string? fullPath = null)
    {
        if (IgnoredExactNames.Contains(name))
        {
            return true;
        }
        // Office 编辑时生成的临时锁文件
        if (name.StartsWith("~$", StringComparison.Ordinal))
        {
            return true;
        }
        string ext = Path.GetExtension(name);
        if (!string.IsNullOrEmpty(ext) && IgnoredTempSuffixes.Contains(ext))
        {
            return true;
        }
        if (!string.IsNullOrEmpty(fullPath))
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(fullPath);
                if (attrs.HasFlag(FileAttributes.Hidden) && attrs.HasFlag(FileAttributes.System))
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }
        return false;
    }

    public static FileCategory Classify(string fullPath, bool isDir)
    {
        if (isDir) return FileCategory.Folder;
        string ext = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(ext)) return FileCategory.Other;

        foreach (var (category, exts) in CategoryExtensions)
        {
            if (exts.Contains(ext))
            {
                return category;
            }
        }
        return FileCategory.Other;
    }

    /// <summary>扫描桌面目录，返回排序后的文件与文件夹列表（文件夹优先，按修改时间倒序）。</summary>
    public static List<DesktopItem> ScanDesktop(string desktopDir)
    {
        var items = new List<DesktopItem>();
        if (!Directory.Exists(desktopDir))
        {
            return items;
        }

        try
        {
            var root = new DirectoryInfo(desktopDir);
            foreach (FileSystemInfo entry in root.EnumerateFileSystemInfos())
            {
                if (ShouldIgnoreEntry(entry.Name, entry.FullName))
                {
                    continue;
                }

                bool isDir = entry is DirectoryInfo;
                long size = 0;
                if (entry is FileInfo fi)
                {
                    try { size = fi.Length; } catch { size = 0; }
                }

                items.Add(new DesktopItem
                {
                    Name = entry.Name,
                    FullPath = entry.FullName,
                    IsDir = isDir,
                    Category = Classify(entry.FullName, isDir),
                    SizeBytes = size,
                    ModifiedTime = entry.LastWriteTime,
                    Extension = isDir ? string.Empty : entry.Extension.ToLowerInvariant(),
                });
            }
        }
        catch
        {
            // 忽略扫描瞬间出现的权限或并发删除异常
        }

        return items
            .OrderByDescending(i => i.IsDir)
            .ThenByDescending(i => i.ModifiedTime)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
