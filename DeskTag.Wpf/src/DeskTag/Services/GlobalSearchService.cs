using System.IO;
using System.Text.RegularExpressions;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>
/// 全局标签检索服务：跨盘符实时检索所有标签（含主标签聚合其下子标签及按年-月归档子目录）绑定的真实目录与归档历史，
/// 让用户即使将文件移动到各盘符深处，也能按标签和关键词秒级找回或打开所在目录。
/// </summary>
public sealed class GlobalSearchService
{
    private static readonly Regex YearMonthDirRegex = new(@"^\d{4}-\d{2}$", RegexOptions.Compiled);
    private readonly DataStore _store;

    public GlobalSearchService(DataStore store)
    {
        _store = store;
    }

    /// <summary>
    /// 按标签、关键词和文件类型执行全局检索。
    /// </summary>
    /// <param name="tagId">为 null 或空时检索全部标签；为主标签 ID 时自动包含该主标签及所有子标签；为子标签 ID 时精准检索该子标签。</param>
    /// <param name="keyword">关键词（匹配文件名、完整路径或标签名）。</param>
    /// <param name="category">文件类型筛选。</param>
    public List<GlobalSearchItem> Search(
        string? tagId = null,
        string keyword = "",
        FileCategory category = FileCategory.All)
    {
        List<TagRule> allTags = _store.ListTags();
        List<TagRule> targetTags = ResolveTargetTags(allTags, tagId);
        if (targetTags.Count == 0)
        {
            return new List<GlobalSearchItem>();
        }

        // 记录所有标签绑定的目标目录，用于避免子标签目录本身被父标签当成普通文件夹重复列出
        var allTagDirs = new HashSet<string>(
            allTags.Select(t => NormalizePath(t.TargetDir)),
            StringComparer.OrdinalIgnoreCase);

        // 先扫描子标签再扫描主标签，去重时优先归属更精准的子标签
        List<TagRule> scanOrder = targetTags
            .OrderByDescending(t => t.IsSubTag)
            .ThenBy(t => t.SortOrder)
            .ToList();

        var resultsByPath = new Dictionary<string, GlobalSearchItem>(StringComparer.OrdinalIgnoreCase);
        var targetTagIds = new HashSet<string>(targetTags.Select(t => t.Id), StringComparer.Ordinal);

        // 1. 扫描各标签绑定的真实磁盘目录
        foreach (TagRule tag in scanOrder)
        {
            if (string.IsNullOrWhiteSpace(tag.TargetDir) || !Directory.Exists(tag.TargetDir))
            {
                continue;
            }

            try
            {
                var dirInfo = new DirectoryInfo(tag.TargetDir);
                foreach (FileSystemInfo entry in dirInfo.EnumerateFileSystemInfos())
                {
                    if (DesktopClassifier.ShouldIgnoreEntry(entry.Name, entry.FullName))
                    {
                        continue;
                    }

                    string normPath = NormalizePath(entry.FullName);
                    // 如果该子目录本身是另一个子标签的根目录，则不作为父标签的普通内容重复展示
                    if (entry is DirectoryInfo subDirInfo && !tag.IsSubTag && allTagDirs.Contains(normPath))
                    {
                        continue;
                    }

                    // 若为按“yyyy-MM”自动创建的年月归档子目录，自动展开扫描其内部文件
                    if (entry is DirectoryInfo ymDir && YearMonthDirRegex.IsMatch(ymDir.Name))
                    {
                        try
                        {
                            foreach (FileSystemInfo subEntry in ymDir.EnumerateFileSystemInfos())
                            {
                                if (DesktopClassifier.ShouldIgnoreEntry(subEntry.Name, subEntry.FullName))
                                {
                                    continue;
                                }
                                string subNorm = NormalizePath(subEntry.FullName);
                                if (!resultsByPath.ContainsKey(subNorm))
                                {
                                    resultsByPath[subNorm] = BuildSearchItem(subEntry, tag);
                                }
                            }
                        }
                        catch { }
                        continue;
                    }

                    if (resultsByPath.ContainsKey(normPath))
                    {
                        continue;
                    }

                    resultsByPath[normPath] = BuildSearchItem(entry, tag);
                }
            }
            catch
            {
                // 忽略无权限访问或离线磁盘异常，保证其他标签正常检索
            }
        }

        // 2. 融合未撤销的历史归档记录（防止标签路径修改后旧归档文件失联）
        var tagMap = allTags.ToDictionary(t => t.Id);
        foreach (MoveRecord rec in _store.Load().History)
        {
            if (rec.Reverted || string.IsNullOrWhiteSpace(rec.DestPath))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(tagId) && !targetTagIds.Contains(rec.TagId))
            {
                continue;
            }

            string normDest = NormalizePath(rec.DestPath);
            if (resultsByPath.ContainsKey(normDest))
            {
                continue;
            }

            bool existsDir = rec.IsDir && Directory.Exists(rec.DestPath);
            bool existsFile = !rec.IsDir && File.Exists(rec.DestPath);
            if (!existsDir && !existsFile)
            {
                continue;
            }

            FileSystemInfo entry = existsDir ? new DirectoryInfo(rec.DestPath) : new FileInfo(rec.DestPath);
            TagRule displayTag = tagMap.TryGetValue(rec.TagId, out TagRule? matched)
                ? matched
                : new TagRule
                {
                    Id = rec.TagId,
                    Name = rec.TagName,
                    DisplayPath = $"#{rec.TagName}",
                    Color = "#475569",
                };

            resultsByPath[normDest] = BuildSearchItem(entry, displayTag);
        }

        // 3. 关键词与分类过滤，并按修改时间倒序输出
        string kw = keyword.Trim();
        return resultsByPath.Values
            .Where(item =>
            {
                if (category != FileCategory.All && item.Category != category)
                {
                    return false;
                }
                if (!string.IsNullOrEmpty(kw))
                {
                    return item.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                        || item.TagDisplayPath.Contains(kw, StringComparison.OrdinalIgnoreCase)
                        || item.FullPath.Contains(kw, StringComparison.OrdinalIgnoreCase);
                }
                return true;
            })
            .OrderByDescending(i => i.ModifiedTime)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<TagRule> ResolveTargetTags(List<TagRule> allTags, string? tagId)
    {
        if (string.IsNullOrWhiteSpace(tagId))
        {
            return allTags;
        }

        TagRule? selected = allTags.FirstOrDefault(t => string.Equals(t.Id, tagId, StringComparison.Ordinal));
        if (selected is null)
        {
            return new List<TagRule>();
        }

        // 选中主标签时，自动聚合其下所有子标签一起检索
        if (!selected.IsSubTag)
        {
            var set = new List<TagRule> { selected };
            set.AddRange(allTags.Where(t => string.Equals(t.ParentId, selected.Id, StringComparison.Ordinal)));
            return set;
        }

        return new List<TagRule> { selected };
    }

    private static GlobalSearchItem BuildSearchItem(FileSystemInfo entry, TagRule tag)
    {
        bool isDir = entry is DirectoryInfo;
        long size = 0;
        if (entry is FileInfo fi)
        {
            try { size = fi.Length; } catch { size = 0; }
        }

        return new GlobalSearchItem
        {
            Name = entry.Name,
            FullPath = entry.FullName,
            ParentDir = Path.GetDirectoryName(entry.FullName) ?? string.Empty,
            IsDir = isDir,
            Category = DesktopClassifier.Classify(entry.FullName, isDir),
            SizeBytes = size,
            ModifiedTime = entry.LastWriteTime,
            TagId = tag.Id,
            TagDisplayPath = tag.EffectiveDisplayPath,
            TagColor = tag.Color,
        };
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\');
        }
        catch
        {
            return path.TrimEnd('\\');
        }
    }
}
