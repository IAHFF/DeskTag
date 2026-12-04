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
}
