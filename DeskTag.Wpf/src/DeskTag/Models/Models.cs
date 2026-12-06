using System.Text.Json.Serialization;
using System.Windows.Media;
using DeskTag.Services;

namespace DeskTag.Models;

/// <summary>贴标签后的文件处理模式。</summary>
public enum MoveMode
{
    /// <summary>直接移动到目标目录，桌面保持整洁。</summary>
    Move = 0,
    /// <summary>移动到目标目录并在桌面保留 .lnk 快捷方式。</summary>
    MoveAndShortcut = 1,
}

/// <summary>目标目录存在同名文件或文件夹时的冲突策略。</summary>
public enum ConflictPolicy
{
    /// <summary>自动重命名，例如 报告 (1).docx。</summary>
    Rename = 0,
    /// <summary>覆盖目标同名项。</summary>
    Overwrite = 1,
    /// <summary>跳过不移动。</summary>
    Skip = 2,
}

/// <summary>桌面默认文件分类。</summary>
public enum FileCategory
{
    All,
    Folder,
    Document,
    Image,
    Media,
    Archive,
    App,
    Other,
}

public static class FileCategoryExtensions
{
    public static string ToDisplayName(this FileCategory category) => category switch
    {
        FileCategory.All => "全部",
        FileCategory.Folder => "文件夹",
        FileCategory.Document => "文档",
        FileCategory.Image => "图片",
        FileCategory.Media => "音视频",
        FileCategory.Archive => "压缩包",
        FileCategory.App => "程序与快捷方式",
        FileCategory.Other => "其他",
        _ => "其他",
    };
}

/// <summary>标签及其绑定的文件系统目标路径，支持主标签与子标签两级层级。</summary>
public sealed class TagRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>所属主标签 ID；为空或 null 表示主标签，非空表示子标签。</summary>
    public string? ParentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string TargetDir { get; set; } = string.Empty;
    public string Color { get; set; } = "#2563EB";
    public MoveMode MoveMode { get; set; } = MoveMode.Move;
    public ConflictPolicy ConflictPolicy { get; set; } = ConflictPolicy.Rename;
    /// <summary>是否按当前“年-月”自动创建子目录归档（如 2026-12）。</summary>
    public bool AutoCreateYearMonthSubDir { get; set; }
    /// <summary>归档自动重命名模板（留空保持原名，支持 {yyyyMMdd}、{yyyy-MM-dd}、{yyyyMM}、{name}）。</summary>
    public string RenameTemplate { get; set; } = string.Empty;
    /// <summary>归档时按“文件大小 + SHA256 哈希”检测目标目录是否已有内容完全相同的文件，有则自动跳过。</summary>
    public bool DeduplicateByContent { get; set; }
    /// <summary>是否启用针对桌面文件的自动归档规则。</summary>
    public bool AutoRuleEnabled { get; set; }
    /// <summary>文件名关键词匹配列表（逗号/分号分隔，如“发票,报销”）。</summary>
    public string AutoMatchKeywords { get; set; } = string.Empty;
    /// <summary>文件扩展名匹配列表（逗号/分号分隔，如“.pdf,.zip”）。</summary>
    public string AutoMatchExtensions { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public string CreatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public bool IsSubTag => !string.IsNullOrWhiteSpace(ParentId);

    /// <summary>运行时由 DataStore 填充的层级展示名（如“#工作文档”或“#工作文档 / 项目A”）。</summary>
    [JsonIgnore]
    public string DisplayPath { get; set; } = string.Empty;

    [JsonIgnore]
    public string EffectiveDisplayPath => string.IsNullOrWhiteSpace(DisplayPath) ? $"#{Name}" : DisplayPath;

    [JsonIgnore]
    public string ModeDisplay => MoveMode == MoveMode.MoveAndShortcut ? "留快捷方式" : "直接移动";
}

/// <summary>文件移动历史记录，支持审计与一键撤销。</summary>
public sealed class MoveRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string TagId { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public bool IsDir { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string DestPath { get; set; } = string.Empty;
    public string ShortcutPath { get; set; } = string.Empty;
    public string CreatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    public bool Reverted { get; set; }
    /// <summary>同一次批量归档或一键大扫除共享的批次 ID，支持一键整批撤销。</summary>
    public string BatchId { get; set; } = string.Empty;
    /// <summary>批次来源标签（如“一键大扫除”或“批量归档”）。</summary>
    public string BatchLabel { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasBatch => !string.IsNullOrWhiteSpace(BatchId);
    public string IconPrefix => IsDir ? "📁 " : "📄 ";
    public string DisplayName => $"{IconPrefix}{ItemName}";
    public string StatusDisplay => Reverted
        ? "已撤销"
        : (string.IsNullOrWhiteSpace(BatchLabel) ? "已归档" : $"已归档 · {BatchLabel}");
}

/// <summary>因文件被占用而暂存的待迁移任务。</summary>
public sealed class PendingTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourcePath { get; set; } = string.Empty;
    public string TagId { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string LastError { get; set; } = string.Empty;
    public int RetryCount { get; set; }
    public string CreatedAt { get; set; } = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    [JsonIgnore]
    public string ItemName => System.IO.Path.GetFileName(SourcePath);

    [JsonIgnore]
    public string DisplayName => (System.IO.Directory.Exists(SourcePath) ? "📁 " : "📄 ") + ItemName;

    [JsonIgnore]
    public string RetryDisplay => RetryCount == 0 ? "等待首次重试" : $"已重试 {RetryCount} 次";
}

/// <summary>界面主题模式。</summary>
public enum ThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2,
}

/// <summary>自动归档规则执行模式。</summary>
public enum AutoRuleMode
{
    /// <summary>关闭自动规则。</summary>
    Off = 0,
    /// <summary>匹配且满足冷却期后静默自动归档。</summary>
    AutoMove = 1,
    /// <summary>仅发送托盘气泡提醒，不自动移动。</summary>
    NotifyOnly = 2,
}

/// <summary>应用持久化状态根对象。</summary>
public sealed class AppDataState
{
    public bool InitializedDefaults { get; set; }
    public bool ShowDropBarOnStart { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public bool DropBarAutoHide { get; set; } = true;
    public bool DropBarCollapsed { get; set; }
    public double? DropBarLeft { get; set; }
    public double? DropBarTop { get; set; }
    /// <summary>记忆主窗口上次关闭时的尺寸、位置与最大化状态。</summary>
    public double? MainWindowWidth { get; set; }
    public double? MainWindowHeight { get; set; }
    public double? MainWindowLeft { get; set; }
    public double? MainWindowTop { get; set; }
    public bool MainWindowMaximized { get; set; }
    /// <summary>是否启用全局快捷键随处呼出极简检索。</summary>
    public bool GlobalHotkeyEnabled { get; set; } = true;
    /// <summary>全局快捷键修饰键（Win32 MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4）。</summary>
    public uint GlobalHotkeyModifiers { get; set; } = 0x0001; // Alt
    /// <summary>全局快捷键虚拟键码（默认 VK_Q = 0x51）。</summary>
    public uint GlobalHotkeyVirtualKey { get; set; } = 0x51; // Q
    /// <summary>全局快捷键可读文本（如 Alt + Q、Alt + Space）。</summary>
    public string GlobalHotkeyDisplay { get; set; } = "Alt + Q";
    /// <summary>是否同时监测 Windows“下载 (Downloads)”文件夹作为收件箱。</summary>
    public bool MonitorDownloadsFolder { get; set; }
    /// <summary>用户可选的额外自定义收件箱目录。</summary>
    public string CustomInboxDir { get; set; } = string.Empty;
    /// <summary>GitHub Releases 更新检查仓库地址（格式：owner/repo）。</summary>
    public string UpdateRepoSlug { get; set; } = "IAHFF/DeskTag";
    /// <summary>全局标签检索是否深入扫描归档文件夹内部子文件。</summary>
    public bool DeepSearchSubFolders { get; set; }
    /// <summary>自动归档规则运行模式。</summary>
    public AutoRuleMode AutoRuleMode { get; set; } = AutoRuleMode.Off;
    /// <summary>桌面冷却期（小时）：0 表示立即触发，大于 0 表示文件超过该小时数未修改再自动归档。</summary>
    public int CooldownHours { get; set; } = 0;
    public List<TagRule> Tags { get; set; } = new();
    public List<MoveRecord> History { get; set; } = new();
    public List<PendingTask> PendingTasks { get; set; } = new();
    /// <summary>文件一句话备注映射（Key：规范化绝对路径，Value：备注内容）。</summary>
    public Dictionary<string, string> FileNotes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>一文件多标签：文件附加的虚拟副标签 ID 列表（Key：规范化绝对路径，不改变物理存储目录）。</summary>
    public Dictionary<string, List<string>> VirtualFileTags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Pot 风格内置翻译模块配置。</summary>
    public TranslatorSettings Translator { get; set; } = new();
}

/// <summary>桌面上的单个文件或文件夹条目。</summary>
public sealed class DesktopItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public bool IsDir { get; set; }
    public FileCategory Category { get; set; } = FileCategory.Other;
    public long SizeBytes { get; set; }
    public DateTime ModifiedTime { get; set; }
    public string Extension { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;

    public string DisplayName => (IsDir ? "📁 " : "📄 ") + Name;
    [JsonIgnore]
    public ImageSource? FileIcon => ShellIconService.GetIcon(FullPath, IsDir);
    public string CategoryDisplay => Category.ToDisplayName();
    public string SizeDisplay => FormatSize(SizeBytes, IsDir);
    public string ModifiedDisplay => ModifiedTime.ToString("yyyy-MM-dd HH:mm");

    public static string FormatSize(long bytes, bool isDir)
    {
        if (isDir) return "文件夹";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        int idx = 0;
        while (size >= 1024 && idx < units.Length - 1)
        {
            size /= 1024;
            idx++;
        }
        return idx == 0 ? $"{size:0} {units[idx]}" : $"{size:0.0} {units[idx]}";
    }
}

/// <summary>全局标签检索结果条目（聚合真实磁盘目录文件与归档历史索引）。</summary>
public sealed class GlobalSearchItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string ParentDir { get; set; } = string.Empty;
    public bool IsDir { get; set; }
    public FileCategory Category { get; set; } = FileCategory.Other;
    public long SizeBytes { get; set; }
    public DateTime ModifiedTime { get; set; }
    public string TagId { get; set; } = string.Empty;
    public string TagDisplayPath { get; set; } = string.Empty;
    public string TagColor { get; set; } = "#2563EB";
    public List<string> VirtualTagIds { get; set; } = new();
    public string VirtualTagsDisplay { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;

    public string DisplayName => (IsDir ? "📁 " : "📄 ") + Name;
    [JsonIgnore]
    public ImageSource? FileIcon => ShellIconService.GetIcon(FullPath, IsDir);
    /// <summary>完整标签展示（物理主标签 + 可选虚拟副标签）。</summary>
    [JsonIgnore]
    public string AllTagsDisplay => string.IsNullOrWhiteSpace(VirtualTagsDisplay)
        ? TagDisplayPath
        : $"{TagDisplayPath}  (+ {VirtualTagsDisplay})";
    [JsonIgnore]
    public string SubtitleDisplay => string.IsNullOrWhiteSpace(Note) ? ParentDir : $"📝 {Note}   ·   {ParentDir}";
    public string CategoryDisplay => Category.ToDisplayName();
    public string SizeDisplay => DesktopItem.FormatSize(SizeBytes, IsDir);
    public string ModifiedDisplay => ModifiedTime.ToString("yyyy-MM-dd HH:mm");
}

/// <summary>单个标签的文件数量与磁盘空间占用统计。</summary>
public sealed class TagStorageStat
{
    public string TagId { get; set; } = string.Empty;
    public string TagDisplayPath { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public int FolderCount { get; set; }
    public long TotalBytes { get; set; }

    public string SizeDisplay => DesktopItem.FormatSize(TotalBytes, isDir: false);
    public string SummaryText => $"{TagDisplayPath}：{FileCount} 文件 / {SizeDisplay}";
}
