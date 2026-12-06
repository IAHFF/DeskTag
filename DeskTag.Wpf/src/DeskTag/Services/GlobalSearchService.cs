using System.IO;
using System.Text.RegularExpressions;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>
/// 全局标签检索服务：跨盘符实时检索所有标签（含主标签聚合其下子标签、年月子目录及可选深度子目录）绑定的真实文件与归档历史，
/// 支持空格多关键词、中文拼音首字母与文件备注联合检索。
/// </summary>
public sealed class GlobalSearchService
{
    private static readonly Regex YearMonthDirRegex = new(@"^\d{4}-\d{2}$", RegexOptions.Compiled);

    // 深度扫描子文件夹时自动跳过的常见构建/版本控制噪声目录，防止扫描变慢
    private static readonly HashSet<string> DeepScanIgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", ".venv", "venv", "__pycache__", "bin", "obj", ".vs",
    };

    private sealed record SearchIndexCacheEntry(
        List<GlobalSearchItem> AllItems,
        List<TagRule> AllTags,
        DateTime BuiltUtc,
        long StoreWriteRevision,
        long FileLength,
        DateTime FileWriteUtc,
        bool IncludeSubFolders,
        int MaxDepth);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(20);
    private readonly DataStore _store;
    private readonly object _cacheLock = new();
    private SearchIndexCacheEntry? _cache;

    public GlobalSearchService(DataStore store)
    {
        _store = store;
    }

    /// <summary>主动清空短时磁盘索引缓存（归档、删除、编辑备注/副标签或手动刷新时调用）。</summary>
    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cache = null;
        }
    }

    /// <summary>
    /// 按标签、关键词（支持空格多词与拼音首字母）、文件类型执行全局检索。
    /// 内部维护 20 秒短时索引缓存并在配置变化时自动失效，打字实时过滤 0ms 响应不重复扫盘。
    /// </summary>
    /// <param name="tagId">为 null 或空时检索全部标签；为主标签 ID 时自动聚合其下子标签；为子标签 ID 时精准检索。</param>
    /// <param name="keyword">关键词（支持空格多词与拼音首字母，匹配文件名、备注、路径与标签名）。</param>
    /// <param name="category">文件类型筛选。</param>
    /// <param name="includeSubFolders">是否深入扫描归档文件夹内部的子文件（默认限制最大 3 层防卡顿）。</param>
    /// <param name="maxDepth">深度扫描最大层数。</param>
    /// <param name="forceRefresh">是否跳过短时缓存强制重新扫描磁盘。</param>
    public List<GlobalSearchItem> Search(
        string? tagId = null,
        string keyword = "",
        FileCategory category = FileCategory.All,
        bool includeSubFolders = false,
        int maxDepth = 3,
        bool forceRefresh = false)
    {
        SearchIndexCacheEntry index = GetOrBuildIndex(includeSubFolders, maxDepth, forceRefresh);
        List<TagRule> targetTags = ResolveTargetTags(index.AllTags, tagId);
        if (targetTags.Count == 0)
        {
            return new List<GlobalSearchItem>();
        }

        bool filterByTag = !string.IsNullOrWhiteSpace(tagId);
        HashSet<string>? targetTagIds = filterByTag
            ? new HashSet<string>(targetTags.Select(t => t.Id), StringComparer.Ordinal)
            : null;

        // 基于内存快照执行标签、分类、多关键词 + 拼音首字母过滤，并按修改时间倒序输出
        string kw = keyword.Trim();
        return index.AllItems
            .Where(item =>
            {
                if (targetTagIds is not null)
                {
                    bool hitPhysical = targetTagIds.Contains(item.TagId);
                    bool hitVirtual = !hitPhysical && item.VirtualTagIds.Any(id => targetTagIds.Contains(id));
                    if (!hitPhysical && !hitVirtual)
                    {
                        return false;
                    }
                }
                if (category != FileCategory.All && item.Category != category)
                {
                    return false;
                }
                if (!string.IsNullOrEmpty(kw))
                {
                    return PinyinHelper.MatchesMultiKeyword(
                        kw,
                        item.Name,
                        item.AllTagsDisplay,
                        item.Note,
                        item.FullPath);
                }
                return true;
            })
            .OrderByDescending(i => i.ModifiedTime)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private SearchIndexCacheEntry GetOrBuildIndex(bool includeSubFolders, int maxDepth, bool forceRefresh)
    {
        long storeRev = _store.WriteRevision;
        var (fileLen, fileWriteUtc) = GetStoreFileStamp();

        if (!forceRefresh)
        {
            lock (_cacheLock)
            {
                if (_cache is not null &&
                    _cache.IncludeSubFolders == includeSubFolders &&
                    _cache.MaxDepth == maxDepth &&
                    _cache.StoreWriteRevision == storeRev &&
                    _cache.FileLength == fileLen &&
                    _cache.FileWriteUtc == fileWriteUtc &&
                    (DateTime.UtcNow - _cache.BuiltUtc) < CacheTtl)
                {
                    return _cache;
                }
            }
        }

        SearchIndexCacheEntry fresh = BuildFullIndex(includeSubFolders, maxDepth, storeRev, fileLen, fileWriteUtc);
        lock (_cacheLock)
        {
            _cache = fresh;
        }
        return fresh;
    }

    private (long Length, DateTime LastWriteUtc) GetStoreFileStamp()
    {
        try
        {
            if (File.Exists(_store.FilePath))
            {
                var fi = new FileInfo(_store.FilePath);
                return (fi.Length, fi.LastWriteTimeUtc);
            }
        }
        catch { }
        return (0, DateTime.MinValue);
    }

    private SearchIndexCacheEntry BuildFullIndex(
        bool includeSubFolders,
        int maxDepth,
        long storeRev,
        long fileLen,
        DateTime fileWriteUtc)
    {
        List<TagRule> allTags = _store.ListTags();
        if (allTags.Count == 0)
        {
            return new SearchIndexCacheEntry(new List<GlobalSearchItem>(), allTags, DateTime.UtcNow, storeRev, fileLen, fileWriteUtc, includeSubFolders, maxDepth);
        }

        Dictionary<string, string> notesMap = _store.GetAllFileNotesSnapshot();
        Dictionary<string, List<string>> virtualTagsMap = _store.GetAllVirtualTagsSnapshot();
        var tagMap = allTags.ToDictionary(t => t.Id);

        var allTagDirs = new HashSet<string>(
            allTags.Select(t => NormalizePath(t.TargetDir)),
            StringComparer.OrdinalIgnoreCase);

        // 先扫描子标签再扫描主标签，去重时优先归属更精准的子标签
        List<TagRule> scanOrder = allTags
            .OrderByDescending(t => t.IsSubTag)
            .ThenBy(t => t.SortOrder)
            .ToList();

        var resultsByPath = new Dictionary<string, GlobalSearchItem>(StringComparer.OrdinalIgnoreCase);

        // 1. 扫描各标签绑定的真实磁盘目录
        foreach (TagRule tag in scanOrder)
        {
            if (string.IsNullOrWhiteSpace(tag.TargetDir) || !Directory.Exists(tag.TargetDir))
            {
                continue;
            }

            ScanTagDirectory(
                new DirectoryInfo(tag.TargetDir),
                tag,
                allTagDirs,
                notesMap,
                virtualTagsMap,
                tagMap,
                resultsByPath,
                includeSubFolders,
                currentDepth: 0,
                maxDepth: maxDepth);
        }

        // 2. 融合未撤销的历史归档记录（防止标签路径修改后旧归档文件失联）
        foreach (MoveRecord rec in _store.Load().History)
        {
            if (rec.Reverted || string.IsNullOrWhiteSpace(rec.DestPath))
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

            resultsByPath[normDest] = BuildSearchItem(entry, displayTag, notesMap, virtualTagsMap, tagMap);
        }

        // 3. 融合通过“虚拟副标签”关联的跨目录文件（一文件多标签核心能力）
        foreach (var (normPath, vTagIds) in virtualTagsMap)
        {
            if (resultsByPath.ContainsKey(normPath))
            {
                continue;
            }

            bool existsDir = Directory.Exists(normPath);
            bool existsFile = !existsDir && File.Exists(normPath);
            if (!existsDir && !existsFile)
            {
                continue;
            }

            FileSystemInfo entry = existsDir ? new DirectoryInfo(normPath) : new FileInfo(normPath);
            TagRule ownerTag = ResolvePhysicalOwnerTag(normPath, allTags)
                ?? (tagMap.TryGetValue(vTagIds[0], out TagRule? firstVTag)
                    ? firstVTag
                    : new TagRule { Name = "已关联", DisplayPath = "#已关联", Color = "#475569" });

            resultsByPath[normPath] = BuildSearchItem(entry, ownerTag, notesMap, virtualTagsMap, tagMap);
        }

        return new SearchIndexCacheEntry(
            resultsByPath.Values.ToList(),
            allTags,
            DateTime.UtcNow,
            storeRev,
            fileLen,
            fileWriteUtc,
            includeSubFolders,
            maxDepth);
    }

    private static TagRule? ResolvePhysicalOwnerTag(string normFilePath, List<TagRule> allTags)
    {
        // 优先匹配最长（最具体，如子标签）的目标目录前缀
        return allTags
            .Where(t => !string.IsNullOrWhiteSpace(t.TargetDir))
            .OrderByDescending(t => t.TargetDir.Length)
            .FirstOrDefault(t =>
            {
                string dirPrefix = NormalizePath(t.TargetDir) + "\\";
                return normFilePath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase);
            });
    }

    private static void ScanTagDirectory(
        DirectoryInfo dir,
        TagRule tag,
        HashSet<string> allTagDirs,
        Dictionary<string, string> notesMap,
        Dictionary<string, List<string>> virtualTagsMap,
        Dictionary<string, TagRule> tagMap,
        Dictionary<string, GlobalSearchItem> resultsByPath,
        bool includeSubFolders,
        int currentDepth,
        int maxDepth)
    {
        try
        {
            foreach (FileSystemInfo entry in dir.EnumerateFileSystemInfos())
            {
                if (DesktopClassifier.ShouldIgnoreEntry(entry.Name, entry.FullName))
                {
                    continue;
                }

                string normPath = NormalizePath(entry.FullName);

                if (entry is DirectoryInfo && !tag.IsSubTag && allTagDirs.Contains(normPath))
                {
                    continue;
                }

                if (entry is DirectoryInfo ymDir && currentDepth == 0 && YearMonthDirRegex.IsMatch(ymDir.Name))
                {
                    ScanTagDirectory(ymDir, tag, allTagDirs, notesMap, virtualTagsMap, tagMap, resultsByPath, includeSubFolders, 1, maxDepth);
                    continue;
                }

                if (!resultsByPath.ContainsKey(normPath))
                {
                    resultsByPath[normPath] = BuildSearchItem(entry, tag, notesMap, virtualTagsMap, tagMap);
                }

                if (includeSubFolders &&
                    entry is DirectoryInfo subDir &&
                    currentDepth < maxDepth &&
                    !DeepScanIgnoredDirs.Contains(subDir.Name))
                {
                    ScanTagDirectory(subDir, tag, allTagDirs, notesMap, virtualTagsMap, tagMap, resultsByPath, includeSubFolders, currentDepth + 1, maxDepth);
                }
            }
        }
        catch
        {
        }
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

        if (!selected.IsSubTag)
        {
            var set = new List<TagRule> { selected };
            set.AddRange(allTags.Where(t => string.Equals(t.ParentId, selected.Id, StringComparison.Ordinal)));
            return set;
        }

        return new List<TagRule> { selected };
    }

    private static GlobalSearchItem BuildSearchItem(
        FileSystemInfo entry,
        TagRule tag,
        Dictionary<string, string> notesMap,
        Dictionary<string, List<string>> virtualTagsMap,
        Dictionary<string, TagRule> tagMap)
    {
        bool isDir = entry is DirectoryInfo;
        long size = 0;
        if (entry is FileInfo fi)
        {
            try { size = fi.Length; } catch { size = 0; }
        }

        string norm = NormalizePath(entry.FullName);
        notesMap.TryGetValue(norm, out string? note);

        var extraIds = new List<string>();
        var extraNames = new List<string>();
        if (virtualTagsMap.TryGetValue(norm, out List<string>? vIds))
        {
            foreach (string vid in vIds)
            {
                if (string.Equals(vid, tag.Id, StringComparison.Ordinal)) continue;
                if (tagMap.TryGetValue(vid, out TagRule? vTag))
                {
                    extraIds.Add(vid);
                    extraNames.Add(vTag.EffectiveDisplayPath);
                }
            }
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
            VirtualTagIds = extraIds,
            VirtualTagsDisplay = string.Join(" ", extraNames),
            Note = note ?? string.Empty,
        };
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return path.TrimEnd('\\'); }
    }
}
