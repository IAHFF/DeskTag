using DeskTag.Models;

namespace DeskTag.Services;

public sealed record RuleMatchResult(DesktopItem Item, TagRule MatchedTag, string Reason);

/// <summary>
/// 自动归档规则与桌面冷却期评估引擎：
/// 支持按文件名关键词与扩展名匹配目标标签（子标签优先），并结合桌面冷却期延迟归档策略。
/// </summary>
public static class AutoRuleEngine
{
    private static readonly char[] Separators = { ',', '，', ';', '；', '\n', '\r' };

    /// <summary>为单个桌面文件/文件夹匹配命中的自动归档标签（优先子标签，其次主标签）。</summary>
    public static (TagRule? Tag, string Reason) MatchTag(DesktopItem item, IReadOnlyList<TagRule> tags)
    {
        IEnumerable<TagRule> ordered = tags
            .Where(t => t.AutoRuleEnabled)
            .OrderByDescending(t => t.IsSubTag)
            .ThenBy(t => t.SortOrder);

        foreach (TagRule tag in ordered)
        {
            List<string> keywords = SplitTokens(tag.AutoMatchKeywords);
            foreach (string kw in keywords)
            {
                if (item.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return (tag, $"关键词“{kw}”");
                }
            }

            if (!item.IsDir && !string.IsNullOrEmpty(item.Extension))
            {
                List<string> exts = SplitTokens(tag.AutoMatchExtensions);
                foreach (string rawExt in exts)
                {
                    string normalized = rawExt.StartsWith('.') ? rawExt : "." + rawExt;
                    if (string.Equals(item.Extension, normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        return (tag, $"后缀“{normalized}”");
                    }
                }
            }
        }

        return (null, string.Empty);
    }

    /// <summary>
    /// 评估桌面项目列表，筛出命中规则且满足冷却期条件（距最后修改时间 >= cooldownHours）的待归档项。
    /// </summary>
    public static List<RuleMatchResult> EvaluateDesktopItems(
        IReadOnlyList<DesktopItem> items,
        IReadOnlyList<TagRule> tags,
        int cooldownHours,
        DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        TimeSpan requiredAge = cooldownHours > 0 ? TimeSpan.FromHours(cooldownHours) : TimeSpan.Zero;
        var matches = new List<RuleMatchResult>();

        foreach (DesktopItem item in items)
        {
            // 保护：桌面快捷方式 (.lnk/.url) 默认不参与自动规则归档，防止误移桌面软件图标
            if (!item.IsDir && (
                string.Equals(item.Extension, ".lnk", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Extension, ".url", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (requiredAge > TimeSpan.Zero && (now - item.ModifiedTime) < requiredAge)
            {
                continue;
            }

            var (matchedTag, reason) = MatchTag(item, tags);
            if (matchedTag is not null)
            {
                matches.Add(new RuleMatchResult(item, matchedTag, reason));
            }
        }

        return matches;
    }

    private static List<string> SplitTokens(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
    }
}
