using System.IO;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>
/// 标签文件数与磁盘空间占用统计服务：按主/子标签快速汇总归档规模，辅助用户定期清理。
/// </summary>
public sealed class TagStatsService
{
    private readonly DataStore _store;

    public TagStatsService(DataStore store)
    {
        _store = store;
    }

    public List<TagStorageStat> ComputeAllStats()
    {
        List<TagRule> allTags = _store.ListTags();
        var allTagDirs = new HashSet<string>(
            allTags.Select(t => NormalizePath(t.TargetDir)),
            StringComparer.OrdinalIgnoreCase);

        var stats = new List<TagStorageStat>(allTags.Count);
        foreach (TagRule tag in allTags)
        {
            var stat = new TagStorageStat
            {
                TagId = tag.Id,
                TagDisplayPath = tag.EffectiveDisplayPath,
            };

            if (!string.IsNullOrWhiteSpace(tag.TargetDir) && Directory.Exists(tag.TargetDir))
            {
                AccumulateDirectory(new DirectoryInfo(tag.TargetDir), tag, allTagDirs, stat);
            }
            stats.Add(stat);
        }
        return stats;
    }

    public Task<List<TagStorageStat>> ComputeAllStatsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ComputeAllStats();
        }, cancellationToken);
    }

    private static void AccumulateDirectory(
        DirectoryInfo dir,
        TagRule ownerTag,
        HashSet<string> allTagDirs,
        TagStorageStat stat)
    {
        try
        {
            foreach (FileInfo fi in dir.EnumerateFiles())
            {
                if (DesktopClassifier.ShouldIgnoreEntry(fi.Name, fi.FullName)) continue;
                stat.FileCount++;
                try { stat.TotalBytes += fi.Length; } catch { }
            }

            foreach (DirectoryInfo sub in dir.EnumerateDirectories())
            {
                if (DesktopClassifier.ShouldIgnoreEntry(sub.Name, sub.FullName)) continue;
                string norm = NormalizePath(sub.FullName);
                // 跳过独立绑定为其他子标签的根目录，防止父子标签重复统计同一份空间
                if (!ownerTag.IsSubTag && allTagDirs.Contains(norm))
                {
                    continue;
                }
                stat.FolderCount++;
                AccumulateDirectory(sub, ownerTag, allTagDirs, stat);
            }
        }
        catch
        {
            // 忽略无权限访问的子目录
        }
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\'); }
        catch { return path.TrimEnd('\\'); }
    }
}
