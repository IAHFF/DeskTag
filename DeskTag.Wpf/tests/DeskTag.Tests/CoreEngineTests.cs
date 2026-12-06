using System.IO;
using DeskTag.Models;
using DeskTag.Services;
using Xunit;

namespace DeskTag.Tests;

public sealed class CoreEngineTests : IDisposable
{
    private readonly string _root;
    private readonly string _desktop;
    private readonly string _archive;
    private readonly DataStore _store;
    private readonly FileMoverService _mover;

    public CoreEngineTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "DeskTag_Tests_" + Guid.NewGuid().ToString("N"));
        _desktop = Path.Combine(_root, "Desktop");
        _archive = Path.Combine(_root, "Archive");
        Directory.CreateDirectory(_desktop);
        Directory.CreateDirectory(_archive);

        _store = new DataStore(Path.Combine(_root, "data.json"));
        _mover = new FileMoverService(_store);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理占用
        }
    }

    [Fact]
    public void Classifier_ScansAndIgnoresSystemOrTempFiles()
    {
        File.WriteAllText(Path.Combine(_desktop, "报告.docx"), "doc");
        File.WriteAllBytes(Path.Combine(_desktop, "照片.png"), new byte[] { 1, 2, 3 });
        Directory.CreateDirectory(Path.Combine(_desktop, "项目资料"));
        File.WriteAllText(Path.Combine(_desktop, "desktop.ini"), "sys");
        File.WriteAllText(Path.Combine(_desktop, "dl.crdownload"), "tmp");
        File.WriteAllText(Path.Combine(_desktop, "~$报告.docx"), "lock");

        List<DesktopItem> items = DesktopClassifier.ScanDesktop(_desktop);
        var byName = items.ToDictionary(i => i.Name);

        Assert.Contains("项目资料", byName.Keys);
        Assert.Contains("报告.docx", byName.Keys);
        Assert.Contains("照片.png", byName.Keys);
        Assert.DoesNotContain("desktop.ini", byName.Keys);
        Assert.DoesNotContain("dl.crdownload", byName.Keys);
        Assert.DoesNotContain("~$报告.docx", byName.Keys);

        Assert.Equal(FileCategory.Folder, byName["项目资料"].Category);
        Assert.Equal(FileCategory.Document, byName["报告.docx"].Category);
        Assert.Equal(FileCategory.Image, byName["照片.png"].Category);
    }

    [Fact]
    public void MoveFileAndFolder_ThenUndoRestoresBoth()
    {
        string targetDir = Path.Combine(_archive, "Work");
        TagRule tag = _store.AddTag("工作", targetDir);

        string srcFile = Path.Combine(_desktop, "周报.txt");
        File.WriteAllText(srcFile, "weekly");
        MoveResult r1 = _mover.MoveItem(srcFile, tag);
        Assert.True(r1.Ok);
        Assert.False(File.Exists(srcFile));
        Assert.Equal("weekly", File.ReadAllText(Path.Combine(targetDir, "周报.txt")));

        string srcFolder = Path.Combine(_desktop, "需求文件夹");
        Directory.CreateDirectory(srcFolder);
        File.WriteAllText(Path.Combine(srcFolder, "spec.md"), "# spec");
        MoveResult r2 = _mover.MoveItem(srcFolder, tag);
        Assert.True(r2.Ok);
        Assert.False(Directory.Exists(srcFolder));
        Assert.True(File.Exists(Path.Combine(targetDir, "需求文件夹", "spec.md")));

        var (ok1, _) = _mover.UndoLatest();
        Assert.True(ok1);
        Assert.True(File.Exists(Path.Combine(_desktop, "需求文件夹", "spec.md")));

        var (ok2, _) = _mover.UndoLatest();
        Assert.True(ok2);
        Assert.Equal("weekly", File.ReadAllText(srcFile));
    }

    [Fact]
    public void ConflictPolicies_RenameAndSkipWorkCorrectly()
    {
        string targetDir = Path.Combine(_archive, "Docs");
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(Path.Combine(targetDir, "dup.txt"), "old");

        TagRule renameTag = _store.AddTag("重命名", targetDir, conflictPolicy: ConflictPolicy.Rename);
        string f1 = Path.Combine(_desktop, "dup.txt");
        File.WriteAllText(f1, "new1");
        Assert.True(_mover.MoveItem(f1, renameTag).Ok);
        Assert.Equal("new1", File.ReadAllText(Path.Combine(targetDir, "dup (1).txt")));

        TagRule skipTag = _store.AddTag("跳过", targetDir, conflictPolicy: ConflictPolicy.Skip);
        string f2 = Path.Combine(_desktop, "dup.txt");
        File.WriteAllText(f2, "new2");
        Assert.True(_mover.MoveItem(f2, skipTag).Skipped);
        Assert.True(File.Exists(f2));
    }

    [Fact]
    public void PreventMovingFolderIntoItself()
    {
        string folder = Path.Combine(_desktop, "Project");
        Directory.CreateDirectory(folder);
        TagRule subTag = _store.AddTag("子目录", Path.Combine(folder, "Sub"));

        MoveResult res = _mover.MoveItem(folder, subTag);
        Assert.True(res.Skipped);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void MoveWithShortcut_AndUndoCleansShortcut()
    {
        string targetDir = Path.Combine(_archive, "Pinned");
        TagRule tag = _store.AddTag("常用", targetDir, moveMode: MoveMode.MoveAndShortcut);

        string srcFile = Path.Combine(_desktop, "合同.txt");
        File.WriteAllText(srcFile, "contract");

        MoveResult res = _mover.MoveItem(srcFile, tag);
        Assert.True(res.Ok);
        Assert.NotNull(res.Record);
        Assert.True(File.Exists(Path.Combine(targetDir, "合同.txt")));
        Assert.False(string.IsNullOrEmpty(res.Record!.ShortcutPath));
        Assert.True(File.Exists(res.Record.ShortcutPath));

        var (ok, _) = _mover.UndoRecord(res.Record.Id);
        Assert.True(ok);
        Assert.True(File.Exists(srcFile));
        Assert.False(File.Exists(res.Record.ShortcutPath));
    }

    [Fact]
    public void LockedFile_EntersPendingQueue_AndRetriesSuccessfully()
    {
        string targetDir = Path.Combine(_archive, "Finance");
        TagRule tag = _store.AddTag("财务", targetDir);

        string srcFile = Path.Combine(_desktop, "报销单.xlsx");
        File.WriteAllText(srcFile, "locked");

        // 模拟文件被占用抛出 UnauthorizedAccessException
        var lockedMover = new FileMoverService(_store, (_, _, _) => throw new UnauthorizedAccessException("in use"));
        MoveResult queuedRes = lockedMover.MoveItem(srcFile, tag);
        Assert.True(queuedRes.Queued);
        Assert.Single(_store.Load().PendingTasks);

        // 释放占用后，正常 mover 重试队列成功
        List<MoveResult> retried = _mover.ProcessPendingTasks();
        Assert.Single(retried);
        Assert.True(retried[0].Ok);
        Assert.Empty(_store.Load().PendingTasks);
        Assert.True(File.Exists(Path.Combine(targetDir, "报销单.xlsx")));
    }

    [Fact]
    public void ParentAndChildTags_HierarchyOrderAndSafetyRules()
    {
        TagRule work = _store.AddTag("工作", Path.Combine(_archive, "Work"));
        TagRule study = _store.AddTag("学习", Path.Combine(_archive, "Study"));
        TagRule projA = _store.AddTag("项目A", Path.Combine(_archive, "Work", "ProjA"), parentId: work.Id);
        // 不同主标签下允许同名子标签
        TagRule studyProjA = _store.AddTag("项目A", Path.Combine(_archive, "Study", "ProjA"), parentId: study.Id);

        // 禁止在子标签下继续创建第三级子标签
        Assert.Throws<InvalidOperationException>(() =>
            _store.AddTag("孙标签", Path.Combine(_archive, "Work", "ProjA", "Sub"), parentId: projA.Id));

        // 层级输出应按主标签紧跟其子标签排列，并带完整 DisplayPath
        List<TagRule> ordered = _store.ListTags();
        Assert.Equal(new[] { "#工作", "#工作 / 项目A", "#学习", "#学习 / 项目A" },
            ordered.Select(t => t.EffectiveDisplayPath).ToArray());

        // 删除主标签后，其下子标签安全提升为主标签而非丢失
        _store.DeleteTag(work.Id);
        TagRule? promoted = _store.GetTag(projA.Id);
        Assert.NotNull(promoted);
        Assert.False(promoted!.IsSubTag);
        Assert.Equal("#项目A", promoted.EffectiveDisplayPath);
        Assert.NotNull(_store.GetTag(studyProjA.Id));
    }

    [Fact]
    public void GlobalSearch_AggregatesParentAndChildTagsAcrossDirectories()
    {
        string workDir = Path.Combine(_archive, "Work");
        string projDir = Path.Combine(workDir, "ProjA");
        string otherDir = Path.Combine(_archive, "Finance");

        TagRule work = _store.AddTag("工作", workDir);
        TagRule proj = _store.AddTag("项目A", projDir, parentId: work.Id);
        TagRule finance = _store.AddTag("财务", otherDir);

        // 分别向主标签、子标签和其他标签归档文件
        string f1 = Path.Combine(_desktop, "计划.docx");
        string f2 = Path.Combine(_desktop, "设计图.png");
        string f3 = Path.Combine(_desktop, "发票.pdf");
        File.WriteAllText(f1, "plan");
        File.WriteAllBytes(f2, new byte[] { 1, 2 });
        File.WriteAllText(f3, "invoice");

        Assert.True(_mover.MoveItem(f1, work).Ok);
        Assert.True(_mover.MoveItem(f2, proj).Ok);
        Assert.True(_mover.MoveItem(f3, finance).Ok);

        var search = new GlobalSearchService(_store);

        // 1. 检索全部标签：应找到 3 个文件（且 ProjA 目录本身不被重复列为普通文件夹）
        List<GlobalSearchItem> all = search.Search();
        Assert.Equal(3, all.Count);

        // 2. 检索主标签 #工作：应自动聚合 #工作 和 #工作 / 项目A 下的 2 个文件
        List<GlobalSearchItem> workItems = search.Search(tagId: work.Id);
        Assert.Equal(2, workItems.Count);
        Assert.Contains(workItems, i => i.Name == "计划.docx" && i.TagDisplayPath == "#工作");
        Assert.Contains(workItems, i => i.Name == "设计图.png" && i.TagDisplayPath == "#工作 / 项目A");

        // 3. 精准检索子标签 #工作 / 项目A + 图片分类
        List<GlobalSearchItem> projImgs = search.Search(tagId: proj.Id, category: FileCategory.Image);
        Assert.Single(projImgs);
        Assert.Equal("设计图.png", projImgs[0].Name);

        // 4. 关键词跨标签检索
        List<GlobalSearchItem> kwRes = search.Search(keyword: "发票");
        Assert.Single(kwRes);
        Assert.Equal("#财务", kwRes[0].TagDisplayPath);
    }

    [Fact]
    public async Task MoveItemsAsync_ReportsProgressAndMovesAllItems()
    {
        string targetDir = Path.Combine(_archive, "AsyncBatch");
        TagRule tag = _store.AddTag("批量异步", targetDir);

        string f1 = Path.Combine(_desktop, "a.txt");
        string f2 = Path.Combine(_desktop, "b.txt");
        File.WriteAllText(f1, "1");
        File.WriteAllText(f2, "2");

        var reports = new List<MoveProgressInfo>();
        var progress = new SynchronousProgress<MoveProgressInfo>(info => reports.Add(info));

        BatchMoveSummary summary = await _mover.MoveItemsAsync(new[] { f1, f2 }, tag, progress);
        Assert.Equal(2, summary.Succeeded.Count);
        Assert.Equal(2, reports.Count);
        Assert.Equal(1, reports[0].CurrentIndex);
        Assert.Equal(2, reports[1].CurrentIndex);
        Assert.True(File.Exists(Path.Combine(targetDir, "a.txt")));
        Assert.True(File.Exists(Path.Combine(targetDir, "b.txt")));
    }

    [Fact]
    public void YearMonthSubDir_MovesIntoYmFolderAndGlobalSearchFindsIt()
    {
        string baseDir = Path.Combine(_archive, "Invoices");
        TagRule tag = _store.AddTag(new TagRule
        {
            Name = "发票",
            TargetDir = baseDir,
            AutoCreateYearMonthSubDir = true,
        });

        string src = Path.Combine(_desktop, "滴滴发票.pdf");
        File.WriteAllText(src, "pdf");

        MoveResult res = _mover.MoveItem(src, tag);
        Assert.True(res.Ok);
        string expectedYm = DateTime.Now.ToString("yyyy-MM");
        string expectedDest = Path.Combine(baseDir, expectedYm, "滴滴发票.pdf");
        Assert.True(File.Exists(expectedDest));

        // 全局检索应能自动展开 yyyy-MM 子目录并找到该文件
        var search = new GlobalSearchService(_store);
        List<GlobalSearchItem> found = search.Search(tagId: tag.Id, keyword: "滴滴");
        Assert.Single(found);
        Assert.Equal(expectedDest, found[0].FullPath);
    }

    [Fact]
    public void AutoRuleEngine_MatchesKeywordsExtensionsAndRespectsCooldown()
    {
        TagRule work = _store.AddTag(new TagRule
        {
            Name = "工作",
            TargetDir = Path.Combine(_archive, "Work"),
            AutoRuleEnabled = true,
            AutoMatchExtensions = ".pdf",
        });
        TagRule invoice = _store.AddTag(new TagRule
        {
            ParentId = work.Id,
            Name = "发票",
            TargetDir = Path.Combine(_archive, "Work", "Invoice"),
            AutoRuleEnabled = true,
            AutoMatchKeywords = "发票,报销",
        });

        DateTime now = new(2026, 12, 6, 12, 0, 0);
        var freshInvoice = new DesktopItem
        {
            Name = "打车发票.pdf",
            FullPath = Path.Combine(_desktop, "打车发票.pdf"),
            Extension = ".pdf",
            ModifiedTime = now.AddHours(-2), // 仅 2 小时前修改，未满 24 小时冷却期
        };
        var oldInvoice = new DesktopItem
        {
            Name = "差旅报销.pdf",
            FullPath = Path.Combine(_desktop, "差旅报销.pdf"),
            Extension = ".pdf",
            ModifiedTime = now.AddHours(-30), // 超过 24 小时冷却期
        };
        var desktopShortcut = new DesktopItem
        {
            Name = "发票工具.lnk",
            FullPath = Path.Combine(_desktop, "发票工具.lnk"),
            Extension = ".lnk",
            ModifiedTime = now.AddDays(-10),
        };

        List<TagRule> tags = _store.ListTags();
        List<RuleMatchResult> matches = AutoRuleEngine.EvaluateDesktopItems(
            new[] { freshInvoice, oldInvoice, desktopShortcut },
            tags,
            cooldownHours: 24,
            nowOverride: now);

        // 应仅命中 oldInvoice，且优先匹配更精准的子标签 #工作 / 发票，跳过未满冷却期文件与 .lnk 快捷方式
        Assert.Single(matches);
        Assert.Equal("差旅报销.pdf", matches[0].Item.Name);
        Assert.Equal(invoice.Id, matches[0].MatchedTag.Id);
    }

    [Fact]
    public void ReorderTag_AndBackupImportExport_WorkCorrectly()
    {
        TagRule t1 = _store.AddTag("标签A", Path.Combine(_archive, "A"));
        TagRule t2 = _store.AddTag("标签B", Path.Combine(_archive, "B"));
        TagRule t3 = _store.AddTag("标签C", Path.Combine(_archive, "C"));

        // 将 标签C 拖到 标签A 前面
        Assert.True(_store.ReorderTag(t3.Id, t1.Id));
        Assert.Equal(new[] { "标签C", "标签A", "标签B" }, _store.ListTags().Select(t => t.Name).ToArray());

        // 导出备份并导入到全新 DataStore 验证恢复
        string backupPath = Path.Combine(_root, "backup.json");
        _store.ExportBackup(backupPath);

        var freshStore = new DataStore(Path.Combine(_root, "restored.json"));
        int importedCount = freshStore.ImportBackup(backupPath);
        Assert.Equal(3, importedCount);
        Assert.Equal(new[] { "标签C", "标签A", "标签B" }, freshStore.ListTags().Select(t => t.Name).ToArray());
    }

    [Fact]
    public void RenameTemplate_AndSha256Deduplication_WorkCorrectly()
    {
        string targetDir = Path.Combine(_archive, "Reports");
        TagRule tag = _store.AddTag(new TagRule
        {
            Name = "周报",
            TargetDir = targetDir,
            RenameTemplate = "{yyyyMMdd}_{name}",
            DeduplicateByContent = true,
        });

        string f1 = Path.Combine(_desktop, "总结.txt");
        File.WriteAllText(f1, "same-content-bytes");
        MoveResult r1 = _mover.MoveItem(f1, tag);
        Assert.True(r1.Ok);
        string expectedName = $"{DateTime.Now:yyyyMMdd}_总结.txt";
        Assert.True(File.Exists(Path.Combine(targetDir, expectedName)));

        // 再放一个文件名不同但内容完全一致的文件，开启去重后应自动跳过
        string f2 = Path.Combine(_desktop, "总结副本.txt");
        File.WriteAllText(f2, "same-content-bytes");
        MoveResult r2 = _mover.MoveItem(f2, tag);
        Assert.True(r2.Skipped);
        Assert.Contains("SHA256", r2.Message);
        Assert.True(File.Exists(f2));
    }

    [Fact]
    public void TagStatsService_ComputesFileCountAndBytesWithoutDoubleCountingSubTags()
    {
        string workDir = Path.Combine(_archive, "StatsWork");
        string subDir = Path.Combine(workDir, "Sub");
        Directory.CreateDirectory(subDir);

        TagRule work = _store.AddTag("工作", workDir);
        TagRule sub = _store.AddTag("子项", subDir, parentId: work.Id);

        File.WriteAllBytes(Path.Combine(workDir, "a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(subDir, "b.bin"), new byte[250]);

        var statsSvc = new TagStatsService(_store);
        List<TagStorageStat> stats = statsSvc.ComputeAllStats();

        TagStorageStat workStat = stats.Single(s => s.TagId == work.Id);
        TagStorageStat subStat = stats.Single(s => s.TagId == sub.Id);
        Assert.Equal(1, workStat.FileCount);
        Assert.Equal(100, workStat.TotalBytes);
        Assert.Equal(1, subStat.FileCount);
        Assert.Equal(250, subStat.TotalBytes);
    }

    [Fact]
    public void UpdateCheckService_ParsesGitHubReleaseAndComparesVersions()
    {
        string sampleJson = """
            {
              "tag_name": "v3.2.0",
              "html_url": "https://github.com/demo/DeskTag/releases/tag/v3.2.0",
              "body": "Release notes"
            }
            """;
        UpdateCheckResult newer = UpdateCheckService.ParseReleaseJson(sampleJson, "3.0.0");
        Assert.True(newer.Success);
        Assert.True(newer.HasUpdate);
        Assert.Equal("3.2.0", newer.LatestVersion);

        UpdateCheckResult same = UpdateCheckService.ParseReleaseJson(sampleJson, "3.2.0");
        Assert.True(same.Success);
        Assert.False(same.HasUpdate);
    }

    [Fact]
    public void MoveDirectoryCrossVolumeSafe_PreservesFileTimestamps()
    {
        string srcDir = Path.Combine(_desktop, "OldProject");
        Directory.CreateDirectory(srcDir);
        string srcFile = Path.Combine(srcDir, "memo.txt");
        File.WriteAllText(srcFile, "history");
        DateTime oldTimeUtc = new(2023, 5, 1, 8, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(srcFile, oldTimeUtc);

        string destDir = Path.Combine(_archive, "OldProjectMoved");
        FileMoverService.MoveDirectoryCrossVolumeSafe(srcDir, destDir);

        Assert.False(Directory.Exists(srcDir));
        string movedFile = Path.Combine(destDir, "memo.txt");
        Assert.True(File.Exists(movedFile));
        Assert.Equal(oldTimeUtc, File.GetLastWriteTimeUtc(movedFile));
    }

    [Fact]
    public void PinyinHelper_ExtractsInitialsAndMatchesMultiKeyword()
    {
        Assert.Contains("gz", PinyinHelper.GetInitials("工作文档"));
        Assert.Contains("fp", PinyinHelper.GetInitials("电子发票.pdf"));

        // 空格多关键词 + 拼音首字母跨字段组合命中
        Assert.True(PinyinHelper.MatchesMultiKeyword("gz fp", "电子发票.pdf", "#工作文档", "差旅报销"));
        Assert.True(PinyinHelper.MatchesMultiKeyword("clbx 发票", "电子发票.pdf", "#工作文档", "差旅报销"));
        Assert.False(PinyinHelper.MatchesMultiKeyword("gz ht", "电子发票.pdf", "#工作文档", "差旅报销"));
    }

    [Fact]
    public void FileNotes_MigrateWithMoveAndUndo_AndAreSearchable()
    {
        string targetDir = Path.Combine(_archive, "NotesWork");
        TagRule tag = _store.AddTag("工作", targetDir);

        string src = Path.Combine(_desktop, "IMG_4821.png");
        File.WriteAllBytes(src, new byte[] { 1, 2, 3 });
        _store.SetFileNote(src, "北京出差高铁电子回单");

        // 归档后备注自动迁移到目标路径
        MoveResult res = _mover.MoveItem(src, tag);
        Assert.True(res.Ok);
        string dest = Path.Combine(targetDir, "IMG_4821.png");
        Assert.Equal("北京出差高铁电子回单", _store.GetFileNote(dest));
        Assert.Equal(string.Empty, _store.GetFileNote(src));

        // 全局检索支持通过备注原文或备注拼音首字母找回看不出内容的图片文件
        var search = new GlobalSearchService(_store);
        List<GlobalSearchItem> byNote = search.Search(keyword: "高铁");
        Assert.Single(byNote);
        Assert.Equal("IMG_4821.png", byNote[0].Name);

        List<GlobalSearchItem> byPinyin = search.Search(keyword: "bjcc");
        Assert.Single(byPinyin);
        Assert.Equal("IMG_4821.png", byPinyin[0].Name);

        // 撤销归档后备注也随文件退回原路径
        var (ok, _) = _mover.UndoLatest();
        Assert.True(ok);
        Assert.Equal("北京出差高铁电子回单", _store.GetFileNote(src));
    }

    [Fact]
    public void GlobalSearch_DeepSubFolderScanFindsNestedFilesAndSkipsNoiseDirs()
    {
        string workDir = Path.Combine(_archive, "DeepWork");
        string projectDir = Path.Combine(workDir, "项目A", "需求文档");
        string gitDir = Path.Combine(workDir, "项目A", ".git");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(gitDir);

        File.WriteAllText(Path.Combine(projectDir, "接口说明.pdf"), "api");
        File.WriteAllText(Path.Combine(gitDir, "config"), "git-noise");

        TagRule work = _store.AddTag("工作", workDir);
        var search = new GlobalSearchService(_store);

        // 默认浅层扫描仅返回顶层“项目A”，不含深层文件
        Assert.Empty(search.Search(tagId: work.Id, keyword: "接口说明", includeSubFolders: false));

        // 开启深度扫描应找到深层“接口说明.pdf”，同时自动过滤 .git 噪声目录
        List<GlobalSearchItem> deepFound = search.Search(tagId: work.Id, keyword: "接口说明", includeSubFolders: true);
        Assert.Single(deepFound);
        Assert.Equal("接口说明.pdf", deepFound[0].Name);
        Assert.Empty(search.Search(tagId: work.Id, keyword: "config", includeSubFolders: true));
    }

    [Fact]
    public void VirtualSecondaryTags_CrossDirectorySearchAndMigrationWork()
    {
        string projDir = Path.Combine(_archive, "ProjectA");
        string financeDir = Path.Combine(_archive, "Finance");
        string backupDir = Path.Combine(_archive, "Backup");

        TagRule projTag = _store.AddTag("项目A", projDir);
        TagRule financeTag = _store.AddTag("财务发票", financeDir);
        TagRule backupTag = _store.AddTag("归档备份", backupDir);

        string src = Path.Combine(_desktop, "采购合同发票.pdf");
        File.WriteAllText(src, "contract+invoice");
        Assert.True(_mover.MoveItem(src, projTag).Ok);

        string archivedPath = Path.Combine(projDir, "采购合同发票.pdf");
        // 给物理存放在 #项目A 目录的文件附加虚拟副标签 #财务发票（物理文件不动）
        _store.SetVirtualTagIds(archivedPath, new[] { financeTag.Id });

        var search = new GlobalSearchService(_store);
        // 1. 按 #财务发票 筛选，能直接找回物理位于 #项目A 下的文件
        List<GlobalSearchItem> byFinance = search.Search(tagId: financeTag.Id);
        Assert.Single(byFinance);
        Assert.Equal("采购合同发票.pdf", byFinance[0].Name);
        Assert.Contains("#项目A", byFinance[0].AllTagsDisplay);
        Assert.Contains("#财务发票", byFinance[0].AllTagsDisplay);

        // 2. 跨主/副标签多词拼音检索（同时搜 "项目A" 与 "cwfp"）
        List<GlobalSearchItem> combo = search.Search(keyword: "项目A cwfp");
        Assert.Single(combo);

        // 3. 当文件被重新物理归档到 #归档备份 时，虚拟副标签自动跟随迁移
        Assert.True(_mover.MoveItem(archivedPath, backupTag).Ok);
        string movedAgain = Path.Combine(backupDir, "采购合同发票.pdf");
        Assert.Contains(financeTag.Id, _store.GetVirtualTagIds(movedAgain));
    }

    [Fact]
    public void CleanupPlanner_PrioritizesRulesHistoryAndProtectsShortcuts()
    {
        TagRule invoiceTag = _store.AddTag(new TagRule
        {
            Name = "发票",
            TargetDir = Path.Combine(_archive, "Inv"),
            AutoRuleEnabled = true,
            AutoMatchKeywords = "发票",
        });
        TagRule designTag = _store.AddTag("设计图", Path.Combine(_archive, "Design"));
        TagRule docsTag = _store.AddTag("工作文档", Path.Combine(_archive, "Docs"));

        // 制造一条历史记录：过去把 .psd 归档到 #设计图
        string oldPsd = Path.Combine(_desktop, "old.psd");
        File.WriteAllText(oldPsd, "psd");
        Assert.True(_mover.MoveItem(oldPsd, designTag).Ok);

        var desktopItems = new List<DesktopItem>
        {
            new() { Name = "滴滴发票.pdf", FullPath = Path.Combine(_desktop, "滴滴发票.pdf"), Extension = ".pdf", Category = FileCategory.Document },
            new() { Name = "海报.psd", FullPath = Path.Combine(_desktop, "海报.psd"), Extension = ".psd", Category = FileCategory.Image },
            new() { Name = "会议纪要.docx", FullPath = Path.Combine(_desktop, "会议纪要.docx"), Extension = ".docx", Category = FileCategory.Document },
            new() { Name = "微信.lnk", FullPath = Path.Combine(_desktop, "微信.lnk"), Extension = ".lnk", Category = FileCategory.App },
        };

        List<CleanupSuggestionItem> plan = CleanupPlanner.BuildPlan(desktopItems, _store.ListTags(), _store.Load().History);

        // 1. 桌面快捷方式 微信.lnk 应被自动保护跳过
        Assert.DoesNotContain(plan, p => p.Name == "微信.lnk");

        // 2. 规则命中优先级最高且默认勾选
        CleanupSuggestionItem invItem = plan.Single(p => p.Name == "滴滴发票.pdf");
        Assert.True(invItem.IsSelected);
        Assert.Equal(invoiceTag.Id, invItem.SelectedTag?.Id);

        // 3. 历史习惯学习命中 .psd -> #设计图 且默认勾选
        CleanupSuggestionItem psdItem = plan.Single(p => p.Name == "海报.psd");
        Assert.True(psdItem.IsSelected);
        Assert.Equal(designTag.Id, psdItem.SelectedTag?.Id);

        // 4. 类型联想匹配 .docx -> #工作文档（温和建议，默认不自动勾选等用户确认）
        CleanupSuggestionItem docItem = plan.Single(p => p.Name == "会议纪要.docx");
        Assert.False(docItem.IsSelected);
        Assert.Equal(docsTag.Id, docItem.SelectedTag?.Id);
    }

    [Fact]
    public void BatchUndo_ShouldRevertAllFilesAcrossTagsInSingleCall()
    {
        TagRule workTag = _store.AddTag("工作", Path.Combine(_archive, "Work"));
        TagRule imgTag = _store.AddTag("图片", Path.Combine(_archive, "Img"));

        string f1 = Path.Combine(_desktop, "a.docx");
        string f2 = Path.Combine(_desktop, "b.docx");
        string f3 = Path.Combine(_desktop, "c.png");
        File.WriteAllText(f1, "1");
        File.WriteAllText(f2, "2");
        File.WriteAllText(f3, "3");

        string batchId = Guid.NewGuid().ToString("N");
        _mover.MoveItems(new[] { f1, f2 }, workTag, batchId: batchId, batchLabel: "一键大扫除");
        _mover.MoveItems(new[] { f3 }, imgTag, batchId: batchId, batchLabel: "一键大扫除");

        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));
        Assert.False(File.Exists(f3));

        var peek = _mover.PeekLatestUndoBatch();
        Assert.Equal(batchId, peek.BatchId);
        Assert.Equal("一键大扫除", peek.Label);
        Assert.Equal(3, peek.Count);

        var (ok, reverted, failed, _) = _mover.UndoLatestBatch();
        Assert.True(ok);
        Assert.Equal(3, reverted);
        Assert.Equal(0, failed);
        Assert.True(File.Exists(f1));
        Assert.True(File.Exists(f2));
        Assert.True(File.Exists(f3));
    }

    [Fact]
    public void GlobalSearchCache_AutoInvalidatesOnStoreWriteAndManualRefresh()
    {
        string workDir = Path.Combine(_archive, "CacheWork");
        Directory.CreateDirectory(workDir);
        TagRule workTag = _store.AddTag("缓存测试", workDir);

        string f1 = Path.Combine(workDir, "first.txt");
        File.WriteAllText(f1, "1");

        var search = new GlobalSearchService(_store);
        Assert.Single(search.Search(tagId: workTag.Id));

        // 外部直接向磁盘写入新文件：20 秒内走内存缓存不重复扫盘；手动 forceRefresh / InvalidateCache 后立即立即可见
        string f2 = Path.Combine(workDir, "second.txt");
        File.WriteAllText(f2, "2");
        Assert.Single(search.Search(tagId: workTag.Id));

        search.InvalidateCache();
        Assert.Equal(2, search.Search(tagId: workTag.Id).Count);

        // 通过 FileMoverService 归档触发 DataStore 落盘，WriteRevision 自增使缓存自动失效
        string f3 = Path.Combine(_desktop, "third.txt");
        File.WriteAllText(f3, "3");
        Assert.True(_mover.MoveItem(f3, workTag).Ok);
        Assert.Equal(3, search.Search(tagId: workTag.Id).Count);
    }

    [Fact]
    public void DataStore_BackupRecovery_RestoresFromBakWhenPrimaryCorrupted()
    {
        _store.AddTag("重要项目", Path.Combine(_archive, "Important"));
        // 触发第二次写入，生成 data.json.bak 快照
        _store.AddTag("财务报销", Path.Combine(_archive, "Finance"));
        Assert.True(File.Exists(_store.BackupFilePath));

        // 模拟断电或异常截断损坏主 data.json
        File.WriteAllText(_store.FilePath, "{corrupted-json!!!");

        AppDataState recovered = _store.Load();
        Assert.Contains(recovered.Tags, t => t.Name == "重要项目");
    }

    [Fact]
    public void GlobalHotkeyService_FindInternalConflict_DetectsDuplicateBindings()
    {
        var state = new AppDataState
        {
            GlobalHotkeyModifiers = GlobalHotkeyService.ModAlt,
            GlobalHotkeyVirtualKey = 0x51, // Alt + Q
            Translator = new TranslatorSettings
            {
                SelectionHotkeyModifiers = GlobalHotkeyService.ModAlt,
                SelectionHotkeyVirtualKey = 0x44, // Alt + D
                InputHotkeyModifiers = GlobalHotkeyService.ModAlt,
                InputHotkeyVirtualKey = 0x57, // Alt + W
                OcrHotkeyModifiers = GlobalHotkeyService.ModAlt,
                OcrHotkeyVirtualKey = 0x53, // Alt + S
            },
        };

        // 自身保持原键不报冲突
        Assert.Null(GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SearchHotkeyId, GlobalHotkeyService.ModAlt, 0x51, state));
        // 划词翻译试图录成 Alt+Q 时应检出与“全局文件检索”冲突
        Assert.Equal("全局文件检索", GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SelectionTranslateHotkeyId, GlobalHotkeyService.ModAlt, 0x51, state));
        // 全局检索试图录成 Alt+S 时应检出与“截图 OCR 翻译”冲突
        Assert.Equal("截图 OCR 翻译", GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SearchHotkeyId, GlobalHotkeyService.ModAlt, 0x53, state));
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
