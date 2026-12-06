using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>MainWindow 全局检索分部：跨盘异步检索、深度子目录开关、空间占用统计与检索右键菜单。</summary>
public partial class MainWindow
{
    private void BuildGlobalCategoryFilter()
    {
        _updatingSearchFilters = true;
        GlobalCategoryCombo.ItemsSource = Enum.GetValues<FileCategory>()
            .Select(c => new CategoryFilterOption(c, c == FileCategory.All ? "全部类型" : c.ToDisplayName()))
            .ToList();
        GlobalCategoryCombo.SelectedIndex = 0;
        _updatingSearchFilters = false;
    }

    private void RefreshGlobalTagFilter(List<TagRule> tags)
    {
        string? prevSelectedId = (GlobalTagFilterCombo.SelectedItem as TagFilterOption)?.TagId;
        var options = new List<TagFilterOption>
        {
            new(null, "全部标签（跨盘符全局检索）"),
        };

        foreach (TagRule tag in tags)
        {
            string label = tag.IsSubTag
                ? $"    ↳ {tag.EffectiveDisplayPath}"
                : $"{tag.EffectiveDisplayPath}（含子标签）";
            options.Add(new TagFilterOption(tag.Id, label));
        }

        _updatingSearchFilters = true;
        GlobalTagFilterCombo.ItemsSource = options;
        int matchIdx = prevSelectedId is null
            ? 0
            : options.FindIndex(o => string.Equals(o.TagId, prevSelectedId, StringComparison.Ordinal));
        GlobalTagFilterCombo.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        _updatingSearchFilters = false;
    }

    private async void RefreshGlobalSearch()
    {
        string? tagId = (GlobalTagFilterCombo.SelectedItem as TagFilterOption)?.TagId;
        FileCategory cat = (GlobalCategoryCombo.SelectedItem as CategoryFilterOption)?.Category ?? FileCategory.All;
        string kw = GlobalSearchBox.Text.Trim();
        bool deep = DeepSearchCheck.IsChecked == true;

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            List<GlobalSearchItem> results = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _searchService.Search(tagId, kw, cat, includeSubFolders: deep);
            }, token);

            if (token.IsCancellationRequested) return;

            GlobalSearchGrid.ItemsSource = results;
            GlobalSearchEmptyState.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            string deepHint = deep ? "（已启用深度子目录扫描）" : string.Empty;
            GlobalSearchSummaryText.Text =
                $"共找到 {results.Count} 项{deepHint}；支持空格多词/拼音首字母/备注检索，按 Space 预览，右键可编辑备注、换标签或移入回收站。";
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == MainTabs && MainTabs.SelectedItem == GlobalSearchTabItem)
        {
            RefreshGlobalSearch();
            RefreshTagStatsAsync();
        }
    }

    private void DeepSearchCheck_Click(object sender, RoutedEventArgs e)
    {
        bool deep = DeepSearchCheck.IsChecked == true;
        _store.Update(s => s.DeepSearchSubFolders = deep);
        RefreshGlobalSearch();
    }

    private void RefreshTagStats_Click(object sender, RoutedEventArgs e) => RefreshTagStatsAsync();

    private async void RefreshTagStatsAsync()
    {
        TagStatsHeadlineText.Text = "📊 正在统计各标签文件数与磁盘空间占用...";
        List<TagStorageStat> stats = await _statsService.ComputeAllStatsAsync();
        int totalFiles = stats.Sum(s => s.FileCount);
        long totalBytes = stats.Sum(s => s.TotalBytes);

        TagStatsHeadlineText.Text =
            $"📊 全部标签共归档 {totalFiles} 个文件，总计占用 {DesktopItem.FormatSize(totalBytes, isDir: false)}";

        List<TagStorageStat> top = stats
            .Where(s => s.FileCount > 0 || s.TotalBytes > 0)
            .OrderByDescending(s => s.TotalBytes)
            .Take(5)
            .ToList();

        TagStatsDetailText.Text = top.Count > 0
            ? "占用排行：" + string.Join("   |   ", top.Select(s => s.SummaryText))
            : "各标签目录下暂无已归档文件";
    }

    private void GlobalSearchFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSearchFilters) return;
        RefreshGlobalSearch();
    }

    private void GlobalSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingSearchFilters) return;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void RefreshGlobalSearch_Click(object sender, RoutedEventArgs e)
    {
        _searchService.InvalidateCache();
        RefreshGlobalSearch();
    }

    private void GlobalSearchGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GlobalSearchGrid.SelectedItem is GlobalSearchItem item)
        {
            ShellIntegration.OpenInExplorer(item.FullPath);
        }
    }

    private void GlobalOpenItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string fullPath)
        {
            ShellIntegration.OpenInExplorer(fullPath);
        }
    }

    private void GlobalLocateItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string fullPath)
        {
            ShellIntegration.OpenInExplorer(fullPath, selectItem: true);
        }
    }

    private void GlobalSearchGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        GlobalSearchContextMenu.Items.Clear();
        List<GlobalSearchItem> selected = GlobalSearchGrid.SelectedItems.OfType<GlobalSearchItem>().ToList();
        if (selected.Count == 0)
        {
            e.Handled = true;
            return;
        }

        GlobalSearchItem first = selected[0];
        var previewItem = new MenuItem { Header = "快速预览 (Space)" };
        previewItem.Click += (_, _) => OpenQuickPreview(first.FullPath);
        GlobalSearchContextMenu.Items.Add(previewItem);

        var openItem = new MenuItem { Header = "打开文件 / 文件夹" };
        openItem.Click += (_, _) => ShellIntegration.OpenInExplorer(first.FullPath);
        GlobalSearchContextMenu.Items.Add(openItem);

        var locateItem = new MenuItem { Header = "在资源管理器中定位" };
        locateItem.Click += (_, _) => ShellIntegration.OpenInExplorer(first.FullPath, selectItem: true);
        GlobalSearchContextMenu.Items.Add(locateItem);

        var noteItem = new MenuItem { Header = "编辑文件备注..." };
        noteItem.Click += (_, _) => EditFileNote(first.FullPath);
        GlobalSearchContextMenu.Items.Add(noteItem);

        var translateItem = new MenuItem { Header = "🌐 翻译文件名 / 备注" };
        translateItem.Click += (_, _) =>
        {
            string fileName = System.IO.Path.GetFileNameWithoutExtension(first.FullPath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = first.Name;
            string text = string.IsNullOrWhiteSpace(first.Note) ? fileName : $"{fileName}\n{first.Note}";
            TranslateDirectText(text, "来源：全局检索文件名翻译");
        };
        GlobalSearchContextMenu.Items.Add(translateItem);

        var virtualTagsItem = new MenuItem { Header = "管理虚拟副标签（一文件多标签）..." };
        virtualTagsItem.Click += (_, _) => ManageVirtualTags(first);
        GlobalSearchContextMenu.Items.Add(virtualTagsItem);

        var copyPathItem = new MenuItem { Header = "复制完整路径" };
        copyPathItem.Click += (_, _) =>
        {
            try
            {
                string text = string.Join(Environment.NewLine, selected.Select(i => i.FullPath));
                System.Windows.Clipboard.SetText(text);
                StatusBarText.Text = selected.Count == 1 ? $"已复制路径：{first.FullPath}" : $"已复制 {selected.Count} 条完整路径";
            }
            catch { }
        };
        GlobalSearchContextMenu.Items.Add(copyPathItem);

        GlobalSearchContextMenu.Items.Add(new Separator());

        var retagMenu = new MenuItem { Header = "重新归档到其他标签..." };
        List<TagRule> tags = _store.ListTags();
        List<string> paths = selected.Select(i => i.FullPath).ToList();
        foreach (TagRule tag in tags)
        {
            string prefix = tag.IsSubTag ? "    ↳ " : string.Empty;
            var mi = new MenuItem { Header = $"{prefix}{tag.EffectiveDisplayPath}  →  {tag.TargetDir}" };
            mi.Click += (_, _) => ExecuteMove(paths, tag);
            retagMenu.Items.Add(mi);
        }
        GlobalSearchContextMenu.Items.Add(retagMenu);

        GlobalSearchContextMenu.Items.Add(new Separator());

        var recycleItem = new MenuItem { Header = selected.Count == 1 ? "移入回收站" : $"将选中的 {selected.Count} 项移入回收站" };
        recycleItem.Click += (_, _) => RecycleSelectedGlobalItems(selected);
        GlobalSearchContextMenu.Items.Add(recycleItem);
    }

    private void ManageVirtualTags(GlobalSearchItem item)
    {
        List<TagRule> allTags = _store.ListTags();
        List<string> currentIds = _store.GetVirtualTagIds(item.FullPath);
        var dlg = new VirtualTagsDialog(item.FullPath, item.TagId, item.TagDisplayPath, allTags, currentIds)
        {
            Owner = this,
        };
        if (dlg.ShowDialog() == true)
        {
            _store.SetVirtualTagIds(item.FullPath, dlg.SelectedVirtualTagIds);
            RefreshGlobalSearch();
            StatusBarText.Text = dlg.SelectedVirtualTagIds.Count > 0
                ? $"已为“{item.Name}”关联 {dlg.SelectedVirtualTagIds.Count} 个虚拟副标签"
                : $"已清空“{item.Name}”的虚拟副标签";
        }
    }

    private void RecycleSelectedGlobalItems(List<GlobalSearchItem> items)
    {
        string tip = items.Count == 1
            ? $"确定要将“{items[0].Name}”移入 Windows 回收站吗？"
            : $"确定要将选中的 {items.Count} 个项目移入 Windows 回收站吗？";

        if (WpfMessageBox.Show(this, tip, "确认移入回收站", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        int okCnt = 0;
        var errors = new List<string>();
        foreach (GlobalSearchItem item in items)
        {
            var (ok, msg) = ShellIntegration.MoveToRecycleBin(item.FullPath);
            if (ok) okCnt++;
            else errors.Add(msg);
        }

        _searchService.InvalidateCache();
        RefreshGlobalSearch();
        RefreshTagStatsAsync();
        StatusBarText.Text = errors.Count == 0
            ? $"已将 {okCnt} 项安全移入回收站"
            : $"已移入回收站 {okCnt} 项，失败 {errors.Count} 项";

        if (errors.Count > 0)
        {
            ShowAlertBanner("部分项目未能移入回收站", string.Join("\n", errors.Take(3)), isError: true, showPendingAction: false);
        }
    }
}
