using System.IO;
using System.Security.Cryptography;
using DeskTag.Models;

namespace DeskTag.Services;

public sealed class MoveResult
{
    public string SourcePath { get; init; } = string.Empty;
    public bool Ok { get; init; }
    public bool Queued { get; init; }
    public bool Skipped { get; init; }
    public string Message { get; init; } = string.Empty;
    public MoveRecord? Record { get; init; }
}

public readonly record struct MoveProgressInfo(int CurrentIndex, int TotalCount, string ItemName);

public sealed class BatchMoveSummary
{
    public List<MoveResult> Succeeded { get; } = new();
    public List<MoveResult> Queued { get; } = new();
    public List<MoveResult> Skipped { get; } = new();
    public List<MoveResult> Failed { get; } = new();
}

/// <summary>
/// 核心文件归档引擎：支持跨盘文件/文件夹移动、重名冲突处理、防移入自身、
/// 可选桌面保留 .lnk 快捷方式、文件被占用时自动入队重试，以及一键撤销。
/// </summary>
public sealed class FileMoverService
{
    private readonly DataStore _store;
    // 允许测试注入移动委托以模拟文件被占用异常
    private readonly Action<string, string, bool> _moveAction;

    public FileMoverService(DataStore store, Action<string, string, bool>? customMoveAction = null)
    {
        _store = store;
        _moveAction = customMoveAction ?? MoveFileOrDirectorySafe;
    }

    public MoveResult MoveItem(string sourcePath, TagRule tag, bool fromQueue = false, string? batchId = null, string? batchLabel = null)
    {
        string src = Path.GetFullPath(sourcePath);
        bool isDir = Directory.Exists(src);
        bool isFile = !isDir && File.Exists(src);

        if (!isDir && !isFile)
        {
            return new MoveResult { SourcePath = src, Skipped = true, Message = $"源文件不存在：{Path.GetFileName(src)}" };
        }

        string name = Path.GetFileName(src);
        if (DesktopClassifier.ShouldIgnoreEntry(name, src))
        {
            return new MoveResult { SourcePath = src, Skipped = true, Message = $"已跳过系统或临时文件：{name}" };
        }

        string baseTargetDir = Path.GetFullPath(tag.TargetDir);
        // 若标签启用了“按年-月自动建子目录”，则自动归档到 <TargetDir>\yyyy-MM\
        string targetDir = tag.AutoCreateYearMonthSubDir
            ? Path.Combine(baseTargetDir, DateTime.Now.ToString("yyyy-MM"))
            : baseTargetDir;
        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            return new MoveResult { SourcePath = src, Message = $"无法创建目标目录 {targetDir}：{ex.Message}" };
        }

        // 防止把文件夹移动到自身或其子目录导致递归异常
        if (isDir && IsSameOrSubPath(targetDir, src))
        {
            return new MoveResult { SourcePath = src, Skipped = true, Message = $"不能将文件夹“{name}”移动到其自身内部" };
        }

        string srcParent = Path.GetDirectoryName(src) ?? string.Empty;
        if (string.Equals(Path.GetFullPath(srcParent).TrimEnd('\\'), targetDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return new MoveResult { SourcePath = src, Skipped = true, Message = $"“{name}”已在目标目录中" };
        }

        // 1. 若开启内容级智能去重（仅针对文件）：先按字节大小筛选，再比对 SHA256 哈希
        if (!isDir && tag.DeduplicateByContent)
        {
            string? duplicatePath = FindDuplicateFileByHash(src, targetDir);
            if (duplicatePath is not null)
            {
                return new MoveResult
                {
                    SourcePath = src,
                    Skipped = true,
                    Message = $"目标目录已存在内容完全相同的文件“{Path.GetFileName(duplicatePath)}”（SHA256 一致），已智能去重跳过",
                };
            }
        }

        // 2. 应用可选归档重命名模板（如 {yyyyMMdd}_{name}）
        string destName = ApplyRenameTemplate(name, isDir, tag.RenameTemplate);
        string dest = Path.Combine(targetDir, destName);
        if (File.Exists(dest) || Directory.Exists(dest))
        {
            switch (tag.ConflictPolicy)
            {
                case ConflictPolicy.Skip:
                    return new MoveResult { SourcePath = src, Skipped = true, Message = $"目标目录已存在“{name}”，已跳过" };

                case ConflictPolicy.Rename:
                    dest = ResolveUniqueDest(dest, isDir);
                    break;

                case ConflictPolicy.Overwrite:
                    try
                    {
                        if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
                        else if (File.Exists(dest)) File.Delete(dest);
                    }
                    catch (Exception ex) when (IsLockException(ex))
                    {
                        string friendly = FormatFriendlyError(ex, isTargetLock: true);
                        EnqueuePending(src, tag, friendly);
                        return new MoveResult { SourcePath = src, Queued = true, Message = $"目标“{name}”{friendly}，已加入待迁移队列" };
                    }
                    catch (Exception ex)
                    {
                        return new MoveResult { SourcePath = src, Message = $"覆盖目标“{name}”失败：{FormatFriendlyError(ex)}" };
                    }
                    break;
            }
        }

        try
        {
            _moveAction(src, dest, isDir);
        }
        catch (Exception ex) when (IsLockException(ex))
        {
            string friendly = FormatFriendlyError(ex);
            EnqueuePending(src, tag, friendly);
            return new MoveResult
            {
                SourcePath = src,
                Queued = true,
                Message = $"“{name}”{friendly}，已加入待迁移队列（关闭相关程序后将自动移动）",
            };
        }
        catch (Exception ex)
        {
            return new MoveResult { SourcePath = src, Message = $"移动“{name}”失败：{FormatFriendlyError(ex)}" };
        }

        string shortcutPath = string.Empty;
        if (tag.MoveMode == MoveMode.MoveAndShortcut)
        {
            try
            {
                string lnkBaseName = isDir ? name : Path.GetFileNameWithoutExtension(name);
                string candidate = Path.Combine(srcParent, lnkBaseName + ".lnk");
                candidate = ResolveUniqueDest(candidate, isDir: false);
                shortcutPath = ShellIntegration.CreateShortcut(dest, candidate);
            }
            catch
            {
                shortcutPath = string.Empty;
            }
        }

        string tagLabel = tag.EffectiveDisplayPath.TrimStart('#');
        // 同步迁移该文件/文件夹绑定的一句话备注与虚拟副标签，确保归档后关联不丢失
        _store.MigrateFileNotePath(src, dest);
        _store.MigrateVirtualTagsPath(src, dest);
        var record = new MoveRecord
        {
            TagId = tag.Id,
            TagName = tagLabel,
            ItemName = name,
            IsDir = isDir,
            SourcePath = src,
            DestPath = dest,
            ShortcutPath = shortcutPath,
            BatchId = batchId ?? string.Empty,
            BatchLabel = batchLabel ?? string.Empty,
        };

        _store.Update(state =>
        {
            state.History.Insert(0, record);
            // 最多保留 500 条归档历史，保持数据文件轻巧
            if (state.History.Count > 500)
            {
                state.History.RemoveRange(500, state.History.Count - 500);
            }
        });

        string prefix = fromQueue ? "队列重试成功：" : string.Empty;
        return new MoveResult
        {
            SourcePath = src,
            Ok = true,
            Message = $"{prefix}已将“{name}”移动到 #{tag.Name}",
            Record = record,
        };
    }

    public BatchMoveSummary MoveItems(IEnumerable<string> sourcePaths, TagRule tag, string? batchId = null, string? batchLabel = null)
    {
        List<string> list = sourcePaths.ToList();
        string? effectiveBatchId = !string.IsNullOrWhiteSpace(batchId)
            ? batchId
            : (list.Count > 1 ? Guid.NewGuid().ToString("N") : null);
        string? effectiveLabel = !string.IsNullOrWhiteSpace(batchLabel)
            ? batchLabel
            : (effectiveBatchId is not null ? "批量归档" : null);

        var summary = new BatchMoveSummary();
        foreach (string path in list)
        {
            MoveResult res = MoveItem(path, tag, batchId: effectiveBatchId, batchLabel: effectiveLabel);
            if (res.Ok) summary.Succeeded.Add(res);
            else if (res.Queued) summary.Queued.Add(res);
            else if (res.Skipped) summary.Skipped.Add(res);
            else summary.Failed.Add(res);
        }
        return summary;
    }

    /// <summary>
    /// 后台异步批量移动（跨盘搬运大文件/大文件夹时不阻塞 UI 线程，并实时上报进度，自动归属同一 BatchId 便于整批撤销）。
    /// </summary>
    public Task<BatchMoveSummary> MoveItemsAsync(
        IReadOnlyList<string> sourcePaths,
        TagRule tag,
        IProgress<MoveProgressInfo>? progress = null,
        CancellationToken cancellationToken = default,
        string? batchId = null,
        string? batchLabel = null)
    {
        string? effectiveBatchId = !string.IsNullOrWhiteSpace(batchId)
            ? batchId
            : (sourcePaths.Count > 1 ? Guid.NewGuid().ToString("N") : null);
        string? effectiveLabel = !string.IsNullOrWhiteSpace(batchLabel)
            ? batchLabel
            : (effectiveBatchId is not null ? "批量归档" : null);

        return Task.Run(() =>
        {
            var summary = new BatchMoveSummary();
            int total = sourcePaths.Count;
            for (int i = 0; i < total; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = sourcePaths[i];
                progress?.Report(new MoveProgressInfo(i + 1, total, Path.GetFileName(path)));

                MoveResult res = MoveItem(path, tag, batchId: effectiveBatchId, batchLabel: effectiveLabel);
                if (res.Ok) summary.Succeeded.Add(res);
                else if (res.Queued) summary.Queued.Add(res);
                else if (res.Skipped) summary.Skipped.Add(res);
                else summary.Failed.Add(res);
            }
            return summary;
        }, cancellationToken);
    }

    public (bool Ok, string Message) UndoRecord(string recordId)
    {
        MoveRecord? record = _store.Load().History.FirstOrDefault(r => r.Id == recordId);
        if (record is null) return (false, "未找到对应的移动记录");
        if (record.Reverted) return (false, "该记录已撤销过");

        bool destExists = record.IsDir ? Directory.Exists(record.DestPath) : File.Exists(record.DestPath);
        if (!destExists) return (false, $"目标位置已不存在，无法撤销：{record.DestPath}");

        string origDir = Path.GetDirectoryName(record.SourcePath) ?? string.Empty;
        if (!string.IsNullOrEmpty(origDir))
        {
            Directory.CreateDirectory(origDir);
        }

        // 若归档时保留了桌面快捷方式，撤销前先清理
        if (!string.IsNullOrEmpty(record.ShortcutPath) && File.Exists(record.ShortcutPath))
        {
            try { File.Delete(record.ShortcutPath); } catch { }
        }

        string restoreTarget = ResolveUniqueDest(record.SourcePath, record.IsDir);
        try
        {
            _moveAction(record.DestPath, restoreTarget, record.IsDir);
        }
        catch (Exception ex)
        {
            return (false, $"撤销失败（文件可能正被占用）：{ex.Message}");
        }

        _store.MigrateFileNotePath(record.DestPath, restoreTarget);
        _store.MigrateVirtualTagsPath(record.DestPath, restoreTarget);
        _store.Update(state =>
        {
            MoveRecord? target = state.History.FirstOrDefault(r => r.Id == recordId);
            if (target is not null) target.Reverted = true;
        });

        return (true, $"已将“{record.ItemName}”恢复到：{restoreTarget}");
    }

    public (bool Ok, string Message) UndoLatest()
    {
        MoveRecord? latest = _store.Load().History.FirstOrDefault(r => !r.Reverted);
        if (latest is null) return (false, "当前没有可撤销的归档记录");
        return UndoRecord(latest.Id);
    }

    /// <summary>查询最近一条未撤销记录所属的批次信息（无批次或仅 1 项则返回单个计数）。</summary>
    public (string BatchId, string Label, int Count) PeekLatestUndoBatch()
    {
        List<MoveRecord> history = _store.Load().History;
        MoveRecord? latest = history.FirstOrDefault(r => !r.Reverted);
        if (latest is null) return (string.Empty, string.Empty, 0);
        if (string.IsNullOrWhiteSpace(latest.BatchId)) return (string.Empty, latest.ItemName, 1);

        int count = history.Count(r => !r.Reverted && string.Equals(r.BatchId, latest.BatchId, StringComparison.Ordinal));
        string label = string.IsNullOrWhiteSpace(latest.BatchLabel) ? "批量归档" : latest.BatchLabel;
        return (latest.BatchId, label, count);
    }

    /// <summary>一键撤销同一 BatchId 下的全部未撤销归档记录（例如整次一键大扫除）。</summary>
    public (bool Ok, int RevertedCount, int FailedCount, string Message) UndoBatch(string batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return (false, 0, 0, "无效的批次标识");
        }

        List<MoveRecord> targets = _store.Load().History
            .Where(r => !r.Reverted && string.Equals(r.BatchId, batchId, StringComparison.Ordinal))
            .ToList();

        if (targets.Count == 0)
        {
            return (false, 0, 0, "该批次下没有可撤销的归档记录");
        }

        int okCnt = 0;
        int failCnt = 0;
        var lastErrors = new List<string>();
        foreach (MoveRecord rec in targets)
        {
            var (ok, msg) = UndoRecord(rec.Id);
            if (ok) okCnt++;
            else
            {
                failCnt++;
                if (lastErrors.Count < 3) lastErrors.Add(msg);
            }
        }

        if (failCnt == 0)
        {
            return (true, okCnt, 0, $"已整批撤销 {okCnt} 项归档并恢复到原位置");
        }
        return (okCnt > 0, okCnt, failCnt, $"已整批撤销 {okCnt} 项，{failCnt} 项未能还原：{string.Join("；", lastErrors)}");
    }

    /// <summary>撤销最近一批归档（若最近操作属多文件批次则整批还原，否则等价于单条撤销）。</summary>
    public (bool Ok, int RevertedCount, int FailedCount, string Message) UndoLatestBatch()
    {
        List<MoveRecord> history = _store.Load().History;
        MoveRecord? latest = history.FirstOrDefault(r => !r.Reverted);
        if (latest is null)
        {
            return (false, 0, 0, "当前没有可撤销的归档记录");
        }

        if (!string.IsNullOrWhiteSpace(latest.BatchId))
        {
            int count = history.Count(r => !r.Reverted && string.Equals(r.BatchId, latest.BatchId, StringComparison.Ordinal));
            if (count > 1)
            {
                return UndoBatch(latest.BatchId);
            }
        }

        var (ok, msg) = UndoRecord(latest.Id);
        return (ok, ok ? 1 : 0, ok ? 0 : 1, msg);
    }

    public List<MoveResult> ProcessPendingTasks()
    {
        var results = new List<MoveResult>();
        AppDataState snapshot = _store.Load();
        foreach (PendingTask task in snapshot.PendingTasks.ToList())
        {
            bool exists = File.Exists(task.SourcePath) || Directory.Exists(task.SourcePath);
            TagRule? tag = snapshot.Tags.FirstOrDefault(t => t.Id == task.TagId);
            if (!exists || tag is null)
            {
                RemovePendingTask(task.Id);
                continue;
            }

            MoveResult res = MoveItem(task.SourcePath, tag, fromQueue: true);
            results.Add(res);
            if (res.Ok || res.Skipped)
            {
                RemovePendingTask(task.Id);
            }
        }
        return results;
    }

    public MoveResult? RetrySinglePendingTask(string taskId)
    {
        AppDataState snapshot = _store.Load();
        PendingTask? task = snapshot.PendingTasks.FirstOrDefault(t => t.Id == taskId);
        if (task is null) return null;

        bool exists = File.Exists(task.SourcePath) || Directory.Exists(task.SourcePath);
        TagRule? tag = snapshot.Tags.FirstOrDefault(t => t.Id == task.TagId);
        if (!exists || tag is null)
        {
            RemovePendingTask(task.Id);
            return new MoveResult { SourcePath = task.SourcePath, Skipped = true, Message = "源文件或目标标签已不存在，已自动清理该任务" };
        }

        MoveResult res = MoveItem(task.SourcePath, tag, fromQueue: true);
        if (res.Ok || res.Skipped)
        {
            RemovePendingTask(task.Id);
        }
        return res;
    }

    public void RemovePendingTask(string taskId)
    {
        _store.Update(state => state.PendingTasks.RemoveAll(t => t.Id == taskId));
    }

    private void EnqueuePending(string sourcePath, TagRule tag, string error)
    {
        _store.Update(state =>
        {
            PendingTask? existing = state.PendingTasks.FirstOrDefault(
                t => string.Equals(t.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.TagId = tag.Id;
                existing.TagName = tag.Name;
                existing.LastError = error;
                existing.RetryCount++;
            }
            else
            {
                state.PendingTasks.Add(new PendingTask
                {
                    SourcePath = sourcePath,
                    TagId = tag.Id,
                    TagName = tag.Name,
                    LastError = error,
                });
            }
        });
    }

    /// <summary>安全移动文件或文件夹，自动兼容同盘快速移动与跨盘符递归复制+删除。</summary>
    public static void MoveFileOrDirectorySafe(string src, string dest, bool isDir)
    {
        if (!isDir)
        {
            File.Move(src, dest);
            return;
        }

        string? srcRoot = Path.GetPathRoot(src);
        string? destRoot = Path.GetPathRoot(dest);
        if (string.Equals(srcRoot, destRoot, StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(src, dest);
            return;
        }

        // .NET Directory.Move 不支持跨卷移动：先复制到同卷临时目录（保留时间戳），成功后再原子切换并删源目录
        MoveDirectoryCrossVolumeSafe(src, dest);
    }

    /// <summary>跨盘符安全移动文件夹：保留文件与目录修改时间，中途异常自动清理残余临时目录。</summary>
    public static void MoveDirectoryCrossVolumeSafe(string src, string dest)
    {
        string tmpDest = dest + ".desktag_tmp_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            CopyDirectoryRecursive(src, tmpDest);
            Directory.Move(tmpDest, dest);
        }
        catch
        {
            try
            {
                if (Directory.Exists(tmpDest))
                {
                    Directory.Delete(tmpDest, recursive: true);
                }
            }
            catch { }
            throw;
        }

        Directory.Delete(src, recursive: true);
    }

    private static void CopyDirectoryRecursive(string srcDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(srcDir))
        {
            string targetFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, targetFile, overwrite: true);
            // 保留原始修改/创建时间，避免跨盘归档后所有文件时间变成当前时间而打乱排序
            try
            {
                File.SetCreationTimeUtc(targetFile, File.GetCreationTimeUtc(file));
                File.SetLastWriteTimeUtc(targetFile, File.GetLastWriteTimeUtc(file));
            }
            catch { }
        }
        foreach (string subDir in Directory.EnumerateDirectories(srcDir))
        {
            string targetSub = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, targetSub);
        }
        try
        {
            Directory.SetLastWriteTimeUtc(destDir, Directory.GetLastWriteTimeUtc(srcDir));
        }
        catch { }
    }

    private static bool IsSameOrSubPath(string candidate, string root)
    {
        string c = Path.GetFullPath(candidate).TrimEnd('\\') + "\\";
        string r = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        return c.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveUniqueDest(string dest, bool isDir)
    {
        if (!File.Exists(dest) && !Directory.Exists(dest))
        {
            return dest;
        }

        string parent = Path.GetDirectoryName(dest) ?? string.Empty;
        string stem = isDir ? Path.GetFileName(dest) : Path.GetFileNameWithoutExtension(dest);
        string ext = isDir ? string.Empty : Path.GetExtension(dest);

        int idx = 1;
        while (true)
        {
            string candidate = Path.Combine(parent, $"{stem} ({idx}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
            idx++;
        }
    }

    /// <summary>应用归档自动重命名模板，支持 {yyyyMMdd}、{yyyy-MM-dd}、{yyyyMM}、{name} 占位符。</summary>
    public static string ApplyRenameTemplate(string originalName, bool isDir, string? template, DateTime? nowOverride = null)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return originalName;
        }

        DateTime now = nowOverride ?? DateTime.Now;
        string stem = isDir ? originalName : Path.GetFileNameWithoutExtension(originalName);
        string ext = isDir ? string.Empty : Path.GetExtension(originalName);

        string rendered = template.Trim()
            .Replace("{yyyyMMdd}", now.ToString("yyyyMMdd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{yyyy-MM-dd}", now.ToString("yyyy-MM-dd"), StringComparison.OrdinalIgnoreCase)
            .Replace("{yyyyMM}", now.ToString("yyyyMM"), StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", stem, StringComparison.OrdinalIgnoreCase);

        // 若模板中未包含 {name}，则将其作为前缀拼接原文件名，避免所有文件被重命名为同一个名字
        if (!template.Contains("{name}", StringComparison.OrdinalIgnoreCase))
        {
            rendered = $"{rendered}_{stem}";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        string safeStem = new string(rendered.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrEmpty(safeStem))
        {
            return originalName;
        }

        return isDir ? safeStem : safeStem + ext;
    }

    /// <summary>按“文件大小预筛 + SHA256 哈希精确比对”检查目标目录是否存在内容完全相同的文件。</summary>
    public static string? FindDuplicateFileByHash(string sourceFilePath, string targetDir)
    {
        if (!File.Exists(sourceFilePath) || !Directory.Exists(targetDir))
        {
            return null;
        }

        long srcLen;
        try { srcLen = new FileInfo(sourceFilePath).Length; } catch { return null; }

        List<FileInfo> sameSizeCandidates = new();
        try
        {
            foreach (FileInfo fi in new DirectoryInfo(targetDir).EnumerateFiles())
            {
                if (string.Equals(fi.FullName, sourceFilePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (fi.Length == srcLen)
                {
                    sameSizeCandidates.Add(fi);
                }
            }
        }
        catch
        {
            return null;
        }

        if (sameSizeCandidates.Count == 0)
        {
            return null;
        }

        string? srcHash = ComputeSha256(sourceFilePath);
        if (srcHash is null) return null;

        foreach (FileInfo candidate in sameSizeCandidates)
        {
            string? candHash = ComputeSha256(candidate.FullName);
            if (candHash is not null && string.Equals(srcHash, candHash, StringComparison.Ordinal))
            {
                return candidate.FullName;
            }
        }
        return null;
    }

    private static string? ComputeSha256(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>将底层 Windows/IO 异常翻译为清晰易懂的中文原因与处理建议。</summary>
    public static string FormatFriendlyError(Exception ex, bool isTargetLock = false)
    {
        if (ex is PathTooLongException)
        {
            return "路径过长，建议缩短文件名或选择更浅的目标文件夹";
        }
        if (ex is DirectoryNotFoundException)
        {
            return "目标磁盘或目录不可用（请检查 U 盘/移动硬盘是否已连接）";
        }
        if (ex is UnauthorizedAccessException)
        {
            return isTargetLock
                ? "目标文件无覆盖权限或正被占用，请关闭相关软件后重试"
                : "文件可能正被程序占用、为只读保护，或目标位于受系统保护的目录";
        }
        if (ex is IOException ioEx)
        {
            int win32 = ioEx.HResult & 0xFFFF;
            return win32 switch
            {
                32 or 33 => "正被其他程序占用（如 Word / Excel / WPS / PDF 阅读器），请关闭后自动重试",
                5 => "拒绝访问（可能被只读保护或缺少权限）",
                112 => "目标磁盘空间不足，请清理磁盘或更换目标路径",
                183 => "目标位置已存在同名文件或文件夹",
                _ => $"读写失败（{ioEx.Message}）",
            };
        }
        return ex.Message;
    }

    private static bool IsLockException(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is IOException ioEx)
        {
            int win32 = ioEx.HResult & 0xFFFF;
            // 32 = ERROR_SHARING_VIOLATION, 33 = ERROR_LOCK_VIOLATION, 5 = ERROR_ACCESS_DENIED
            return win32 is 5 or 32 or 33;
        }
        return false;
    }
}
