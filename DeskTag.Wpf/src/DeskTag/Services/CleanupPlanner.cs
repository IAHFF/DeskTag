using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>单条“桌面一键大扫除”预演建议项，支持用户在向导里勾选或改选目标标签。</summary>
public sealed class CleanupSuggestionItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private TagRule? _selectedTag;
    private string _reason = string.Empty;

    public required DesktopItem Item { get; init; }
    public bool HasAutoSuggestion { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public TagRule? SelectedTag
    {
        get => _selectedTag;
        set
        {
            if (ReferenceEquals(_selectedTag, value)) return;
            _selectedTag = value;
            if (value is not null && !HasAutoSuggestion && string.Equals(_reason, "未自动匹配（可手动选标签）", StringComparison.Ordinal))
            {
                Reason = "已手动指定标签";
                IsSelected = true;
            }
            OnPropertyChanged();
        }
    }

    public string Reason
    {
        get => _reason;
        set
        {
            if (_reason == value) return;
            _reason = value;
            OnPropertyChanged();
        }
    }

    public string Name => Item.Name;
    public string FullPath => Item.FullPath;
    public ImageSource? FileIcon => Item.FileIcon;
    public string SizeDisplay => Item.SizeDisplay;
    public string CategoryDisplay => Item.CategoryDisplay;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propName));
}

/// <summary>
/// “桌面一键大扫除”智能预演引擎：
/// 按「规则精确命中 → 历史归档习惯学习 → 文件类型语义联想」三层优先级生成预览清单，
/// 保护桌面软件快捷方式不被误扫，供用户可视化勾选确认后再执行批量移动。
/// </summary>
public static class CleanupPlanner
{
    private static readonly Dictionary<FileCategory, string[]> CategoryNameHints = new()
    {
        [FileCategory.Document] = new[] { "文档", "工作", "资料", "学习", "合同", "发票", "报告", "作业" },
        [FileCategory.Image] = new[] { "图片", "素材", "截图", "相册", "设计", "照片" },
        [FileCategory.Media] = new[] { "视频", "音频", "影音", "媒体", "剪辑", "音乐" },
        [FileCategory.Archive] = new[] { "压缩", "下载", "暂存", "安装包", "资料" },
        [FileCategory.Folder] = new[] { "项目", "工作", "资料", "暂存" },
    };

    public static List<CleanupSuggestionItem> BuildPlan(
        IReadOnlyList<DesktopItem> items,
        IReadOnlyList<TagRule> tags,
        IReadOnlyList<MoveRecord> history)
    {
        var tagById = tags.ToDictionary(t => t.Id);
        // 统计历史归档习惯：每个文件后缀最常归档到哪个有效标签
        Dictionary<string, TagRule> learnedByExt = BuildExtensionPreferenceMap(history, tagById);

        var plan = new List<CleanupSuggestionItem>();
        foreach (DesktopItem item in items)
        {
            // 保护桌面快捷方式（.lnk / .url），默认不纳入大扫除清扫范围
            if (!item.IsDir && (
                string.Equals(item.Extension, ".lnk", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Extension, ".url", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // 优先级 1：命中标签显式配置的关键词/后缀自动规则（高置信度，默认勾选）
            var (ruleTag, ruleReason) = AutoRuleEngine.MatchTag(item, tags);
            if (ruleTag is not null)
            {
                plan.Add(new CleanupSuggestionItem
                {
                    Item = item,
                    HasAutoSuggestion = true,
                    IsSelected = true,
                    SelectedTag = ruleTag,
                    Reason = $"规则命中：{ruleReason}",
                });
                continue;
            }

            // 优先级 2：学习用户历史归档习惯（同类后缀以前最常移入的标签，中置信度，默认勾选）
            if (!item.IsDir &&
                !string.IsNullOrEmpty(item.Extension) &&
                learnedByExt.TryGetValue(item.Extension, out TagRule? learnedTag))
            {
                plan.Add(new CleanupSuggestionItem
                {
                    Item = item,
                    HasAutoSuggestion = true,
                    IsSelected = true,
                    SelectedTag = learnedTag,
                    Reason = $"历史习惯：同类 {item.Extension} 常归档到此",
                });
                continue;
            }

            // 优先级 3：按文件分类与标签名做温和语义联想（默认不自动勾选，供用户快速勾选）
            TagRule? semanticTag = GuessByCategoryName(item.Category, tags);
            if (semanticTag is not null)
            {
                plan.Add(new CleanupSuggestionItem
                {
                    Item = item,
                    HasAutoSuggestion = true,
                    IsSelected = false,
                    SelectedTag = semanticTag,
                    Reason = $"类型联想：{item.CategoryDisplay} → {semanticTag.EffectiveDisplayPath}",
                });
                continue;
            }

            // 未自动匹配项：默认隐藏在“显示未匹配项”切换中，允许用户下拉手动选标签
            plan.Add(new CleanupSuggestionItem
            {
                Item = item,
                HasAutoSuggestion = false,
                IsSelected = false,
                SelectedTag = null,
                Reason = "未自动匹配（可手动选标签）",
            });
        }

        // 有推荐且默认勾选的排最前面，方便用户一眼核对
        return plan
            .OrderByDescending(p => p.IsSelected)
            .ThenByDescending(p => p.HasAutoSuggestion)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, TagRule> BuildExtensionPreferenceMap(
        IReadOnlyList<MoveRecord> history,
        Dictionary<string, TagRule> tagById)
    {
        var counts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        foreach (MoveRecord rec in history)
        {
            if (rec.Reverted || rec.IsDir || string.IsNullOrEmpty(rec.TagId) || !tagById.ContainsKey(rec.TagId))
            {
                continue;
            }
            string ext = Path.GetExtension(rec.ItemName);
            if (string.IsNullOrEmpty(ext)) continue;

            if (!counts.TryGetValue(ext, out var byTag))
            {
                byTag = new Dictionary<string, int>(StringComparer.Ordinal);
                counts[ext] = byTag;
            }
            byTag[rec.TagId] = byTag.GetValueOrDefault(rec.TagId) + 1;
        }

        var result = new Dictionary<string, TagRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, byTag) in counts)
        {
            string topTagId = byTag.OrderByDescending(kv => kv.Value).First().Key;
            result[ext] = tagById[topTagId];
        }
        return result;
    }

    private static TagRule? GuessByCategoryName(FileCategory category, IReadOnlyList<TagRule> tags)
    {
        if (!CategoryNameHints.TryGetValue(category, out string[]? hints)) return null;
        foreach (string hint in hints)
        {
            TagRule? hit = tags.FirstOrDefault(t => t.Name.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }
}
