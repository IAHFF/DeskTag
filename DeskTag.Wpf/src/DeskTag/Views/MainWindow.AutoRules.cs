using System.IO;
using System.Windows;
using System.Windows.Controls;
using DeskTag.Models;
using DeskTag.Services;
using WinForms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>MainWindow 归档执行分部：异步移动、提示横幅、自动规则与冷却期、撤销历史及待迁移队列。</summary>
public partial class MainWindow
{
    private async void ExecuteMove(List<string> paths, TagRule tag)
    {
        if (paths.Count == 0) return;
        if (_isMovingBatch)
        {
            StatusBarText.Text = "正在执行上一批归档，请稍候...";
            _dropBar.ShowFeedback("正在归档中，请稍候...");
            return;
        }

        _isMovingBatch = true;
        try
        {
            var progress = new Progress<MoveProgressInfo>(p =>
            {
                string text = $"正在归档 ({p.CurrentIndex}/{p.TotalCount})：{p.ItemName} → {tag.EffectiveDisplayPath}";
                StatusBarText.Text = text;
                _dropBar.ShowFeedback($"正在归档 ({p.CurrentIndex}/{p.TotalCount})...");
            });

            BatchMoveSummary summary = await _mover.MoveItemsAsync(paths, tag, progress);
            var parts = new List<string>();
            if (summary.Succeeded.Count > 0) parts.Add($"已归档 {summary.Succeeded.Count} 项到 {tag.EffectiveDisplayPath}");
            if (summary.Queued.Count > 0) parts.Add($"{summary.Queued.Count} 项被占用已入队");
            if (summary.Skipped.Count > 0) parts.Add($"跳过 {summary.Skipped.Count} 项");
            if (summary.Failed.Count > 0) parts.Add($"失败 {summary.Failed.Count} 项");

            string msg = parts.Count > 0 ? string.Join("，", parts) : "没有可处理的项目";
            StatusBarText.Text = msg;
            _dropBar.ShowFeedback(msg);

            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
            RefreshPending();

            if (summary.Failed.Count > 0)
            {
                string details = string.Join("\n", summary.Failed.Take(3).Select(r => "• " + r.Message));
                ShowAlertBanner($"有 {summary.Failed.Count} 个项目未能完成归档", details, isError: true, showPendingAction: summary.Queued.Count > 0);
            }
            else if (summary.Queued.Count > 0)
            {
                string details = string.Join("\n", summary.Queued.Take(2).Select(r => "• " + r.Message));
                ShowAlertBanner($"有 {summary.Queued.Count} 个项目因被占用已加入待迁移队列", details, isError: false, showPendingAction: true);
            }
            else if (summary.Succeeded.Count > 0)
            {
                AlertBanner.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _isMovingBatch = false;
        }
    }

    private void ShowAlertBanner(string title, string detail, bool isError, bool showPendingAction)
    {
        AlertBanner.Background = (WpfBrush)FindResource(isError ? "DangerBgBrush" : "WarningBgBrush");
        AlertBanner.BorderBrush = (WpfBrush)FindResource(isError ? "DangerBorderBrush" : "WarningBorderBrush");
        AlertBannerTitle.Foreground = (WpfBrush)FindResource(isError ? "DangerTextBrush" : "WarningTextBrush");
        AlertBannerIcon.Text = isError ? "⛔" : "⏳";
        AlertBannerTitle.Text = title;
        AlertBannerDetail.Text = detail;
        AlertBannerActionBtn.Visibility = showPendingAction ? Visibility.Visible : Visibility.Collapsed;
        AlertBanner.Visibility = Visibility.Visible;
    }

    private void CloseAlertBanner_Click(object sender, RoutedEventArgs e) => AlertBanner.Visibility = Visibility.Collapsed;

    private void AlertBannerAction_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedItem = PendingTabItem;
        AlertBanner.Visibility = Visibility.Collapsed;
    }

    private void QuickTagSelected_Click(object sender, RoutedEventArgs e)
    {
        List<string> paths = GetSelectedDesktopPaths();
        if (paths.Count == 0)
        {
            WpfMessageBox.Show(this, "请先在桌面列表中选中至少一个文件或文件夹。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new QuickTagDialog(_store, _mover, paths) { Owner = this };
        ThemeService.ApplyWindowTitleBarTheme(dlg);
        if (dlg.ShowDialog() == true)
        {
            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
            RefreshPending();
            StatusBarText.Text = "快速贴标签归档完成";
        }
    }

    private void RefreshHistory()
    {
        List<MoveRecord> history = _store.Load().History;
        HistoryGrid.ItemsSource = history;
        HistoryEmptyState.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var (batchId, label, count) = _mover.PeekLatestUndoBatch();
        if (!string.IsNullOrEmpty(batchId) && count > 1)
        {
            UndoLatestBatchBtn.Content = $"撤销最近一批 ({count} 项)";
            UndoLatestBatchBtn.IsEnabled = true;
            UndoLatestBatchBtn.ToolTip = $"将最近一次「{label}」共 {count} 项一次性退回原位置";
        }
        else
        {
            UndoLatestBatchBtn.Content = "撤销最近一批";
            UndoLatestBatchBtn.IsEnabled = count > 0;
            UndoLatestBatchBtn.ToolTip = "将最近一次批量归档或一键大扫除涉及的全部文件一次性恢复原位";
        }
    }

    private void RefreshPending()
    {
        List<PendingTask> tasks = _store.Load().PendingTasks;
        PendingGrid.ItemsSource = tasks;
        PendingEmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingTabItem.Header = tasks.Count > 0 ? $"待迁移队列 ({tasks.Count})" : "待迁移队列";
    }

    private void UndoLatest_Click(object sender, RoutedEventArgs e) => UndoLatest();

    private void UndoLatestBatch_Click(object sender, RoutedEventArgs e)
    {
        var (batchId, label, count) = _mover.PeekLatestUndoBatch();
        if (count == 0)
        {
            WpfMessageBox.Show(this, "当前没有可撤销的归档记录。", "撤销提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!string.IsNullOrEmpty(batchId) && count > 1)
        {
            MessageBoxResult confirm = WpfMessageBox.Show(
                this,
                $"确定要整批撤销最近一次「{label}」共 {count} 个项目，并将它们恢复到原位置吗？",
                "确认整批撤销",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            var (ok, _, _, msg) = _mover.UndoBatch(batchId);
            StatusBarText.Text = msg;
            _dropBar.ShowFeedback(msg);
            if (ok)
            {
                _searchService.InvalidateCache();
                RefreshDesktop();
                RefreshGlobalSearch();
                RefreshHistory();
            }
            else
            {
                WpfMessageBox.Show(this, msg, "整批撤销提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            UndoLatest();
        }
    }

    private void HistoryGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        HistoryContextMenu.Items.Clear();
        if (HistoryGrid.SelectedItem is not MoveRecord rec)
        {
            e.Handled = true;
            return;
        }

        var locateItem = new MenuItem { Header = "在资源管理器中定位" };
        locateItem.Click += (_, _) =>
        {
            string target = rec.Reverted ? rec.SourcePath : rec.DestPath;
            ShellIntegration.OpenInExplorer(target, selectItem: true);
        };
        HistoryContextMenu.Items.Add(locateItem);

        if (!rec.Reverted)
        {
            var undoSingle = new MenuItem { Header = $"撤销此条归档（{rec.ItemName}）" };
            undoSingle.Click += (_, _) =>
            {
                var (ok, msg) = _mover.UndoRecord(rec.Id);
                StatusBarText.Text = msg;
                if (ok)
                {
                    _searchService.InvalidateCache();
                    RefreshDesktop();
                    RefreshGlobalSearch();
                    RefreshHistory();
                }
                else
                {
                    WpfMessageBox.Show(this, msg, "撤销提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            HistoryContextMenu.Items.Add(undoSingle);

            if (rec.HasBatch)
            {
                int batchCount = _store.Load().History.Count(h => !h.Reverted && string.Equals(h.BatchId, rec.BatchId, StringComparison.Ordinal));
                if (batchCount > 1)
                {
                    string batchName = string.IsNullOrWhiteSpace(rec.BatchLabel) ? "同批归档" : rec.BatchLabel;
                    var undoBatchItem = new MenuItem { Header = $"一键撤销同批全部（{batchName} · {batchCount} 项）" };
                    undoBatchItem.Click += (_, _) =>
                    {
                        if (WpfMessageBox.Show(this, $"确定要将「{batchName}」同批共 {batchCount} 项全部退回原位置吗？", "确认整批撤销", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                        {
                            return;
                        }
                        var (ok, _, _, msg) = _mover.UndoBatch(rec.BatchId);
                        StatusBarText.Text = msg;
                        if (ok)
                        {
                            _searchService.InvalidateCache();
                            RefreshDesktop();
                            RefreshGlobalSearch();
                            RefreshHistory();
                        }
                        else
                        {
                            WpfMessageBox.Show(this, msg, "整批撤销提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    };
                    HistoryContextMenu.Items.Add(undoBatchItem);
                }
            }
        }
    }

    private void UndoLatest()
    {
        var (ok, msg) = _mover.UndoLatest();
        StatusBarText.Text = msg;
        _dropBar.ShowFeedback(msg);
        if (ok)
        {
            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
        }
        else
        {
            WpfMessageBox.Show(this, msg, "撤销提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void UndoRecordRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string recordId)
        {
            var (ok, msg) = _mover.UndoRecord(recordId);
            StatusBarText.Text = msg;
            if (ok)
            {
                RefreshDesktop();
                RefreshGlobalSearch();
                RefreshHistory();
            }
            else
            {
                WpfMessageBox.Show(this, msg, "撤销提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void LocateRecordRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is MoveRecord rec)
        {
            string target = rec.Reverted ? rec.SourcePath : rec.DestPath;
            ShellIntegration.OpenInExplorer(target, selectItem: true);
        }
    }

    private void RetryPending_Click(object sender, RoutedEventArgs e)
    {
        List<MoveResult> results = _mover.ProcessPendingTasks();
        RefreshDesktop();
        RefreshGlobalSearch();
        RefreshHistory();
        RefreshPending();
        int okCnt = results.Count(r => r.Ok);
        StatusBarText.Text = $"队列重试完成：成功归档 {okCnt} 项";
    }

    private void RetryPendingSilent()
    {
        if (_store.Load().PendingTasks.Count == 0) return;
        List<MoveResult> results = _mover.ProcessPendingTasks();
        if (results.Any(r => r.Ok))
        {
            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
            RefreshPending();
            int okCnt = results.Count(r => r.Ok);
            StatusBarText.Text = $"后台队列自动完成 {okCnt} 项归档";
        }
    }

    private void RetrySinglePendingRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string taskId)
        {
            MoveResult? res = _mover.RetrySinglePendingTask(taskId);
            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
            RefreshPending();
            if (res is not null)
            {
                StatusBarText.Text = res.Message;
                if (!res.Ok && !res.Skipped)
                {
                    ShowAlertBanner("单条重试仍未成功", res.Message, isError: !res.Queued, showPendingAction: false);
                }
            }
        }
    }

    private void LocatePendingRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string sourcePath)
        {
            ShellIntegration.OpenInExplorer(sourcePath, selectItem: true);
        }
    }

    private void CancelPendingRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string taskId)
        {
            _mover.RemovePendingTask(taskId);
            RefreshPending();
        }
    }

    private void AutoRuleSettings_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        AutoRuleMode mode = AutoRuleModeCombo.SelectedIndex switch
        {
            1 => AutoRuleMode.AutoMove,
            2 => AutoRuleMode.NotifyOnly,
            _ => AutoRuleMode.Off,
        };
        int cooldown = CooldownCombo.SelectedIndex switch
        {
            1 => 1,
            2 => 6,
            3 => 24,
            4 => 72,
            _ => 0,
        };
        _store.Update(s =>
        {
            s.AutoRuleMode = mode;
            s.CooldownHours = cooldown;
        });
        StatusBarText.Text = $"已更新自动归档设置（冷却期：{cooldown} 小时）";
    }

    private void RunAutoRulesNow_Click(object sender, RoutedEventArgs e) => EvaluateAutoRulesAsync(manualTrigger: true);

    private async void EvaluateAutoRulesAsync(bool manualTrigger)
    {
        if (_isMovingBatch) return;
        AppDataState state = _store.Load();
        if (state.AutoRuleMode == AutoRuleMode.Off)
        {
            if (manualTrigger)
            {
                WpfMessageBox.Show(this, "当前自动归档规则处于关闭状态，请先在上方选择“静默自动归档”或“仅托盘气泡提醒”。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }

        var allInboxDirs = new List<string> { _desktopDir };
        if (state.MonitorDownloadsFolder && Directory.Exists(_downloadsDir)) allInboxDirs.Add(_downloadsDir);
        if (!string.IsNullOrWhiteSpace(state.CustomInboxDir) && Directory.Exists(state.CustomInboxDir)) allInboxDirs.Add(state.CustomInboxDir);

        var items = new List<DesktopItem>();
        foreach (string dir in allInboxDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            items.AddRange(DesktopClassifier.ScanDesktop(dir));
        }

        List<TagRule> tags = _store.ListTags();
        List<RuleMatchResult> matches = AutoRuleEngine.EvaluateDesktopItems(items, tags, state.CooldownHours);

        if (matches.Count == 0)
        {
            if (manualTrigger) StatusBarText.Text = "扫描完成：当前所有收件箱没有命中规则且满足冷却期的项目";
            return;
        }

        if (state.AutoRuleMode == AutoRuleMode.NotifyOnly)
        {
            List<RuleMatchResult> fresh = manualTrigger
                ? matches
                : matches.Where(m => _notifiedAutoPaths.Add(m.Item.FullPath)).ToList();

            if (fresh.Count > 0)
            {
                string preview = string.Join("、", fresh.Take(3).Select(m => m.Item.Name));
                _trayIcon?.ShowBalloonTip(
                    3500,
                    "DeskTag 整理提醒",
                    $"检测到 {fresh.Count} 项命中自动规则（{preview}），可打开主窗口或浮窗一键归档。",
                    WinForms.ToolTipIcon.Info);
                StatusBarText.Text = $"自动规则提醒：{fresh.Count} 项满足归档条件";
            }
            return;
        }

        _isMovingBatch = true;
        int movedTotal = 0;
        try
        {
            foreach (var group in matches.GroupBy(m => m.MatchedTag.Id))
            {
                TagRule tag = group.First().MatchedTag;
                List<string> paths = group.Select(m => m.Item.FullPath).ToList();
                BatchMoveSummary summary = await _mover.MoveItemsAsync(paths, tag);
                movedTotal += summary.Succeeded.Count;
            }

            if (movedTotal > 0)
            {
                RefreshDesktop();
                RefreshGlobalSearch();
                RefreshHistory();
                RefreshPending();
                string msg = $"自动规则已归档 {movedTotal} 个收件箱项目";
                StatusBarText.Text = msg;
                _dropBar.ShowFeedback(msg);
            }
        }
        finally
        {
            _isMovingBatch = false;
        }
    }
}
