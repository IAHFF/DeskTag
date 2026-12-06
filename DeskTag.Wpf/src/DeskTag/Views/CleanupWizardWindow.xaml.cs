using System.Windows;
using System.Windows.Controls;
using DeskTag.Models;
using DeskTag.Services;
using WpfButton = System.Windows.Controls.Button;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>
/// “桌面一键大扫除”可视化整理预演向导：
/// 自动扫描收件箱并推荐标签，用户核对勾选或微调目标标签后一键后台异步归档。
/// </summary>
public partial class CleanupWizardWindow : Window
{
    private readonly DataStore _store;
    private readonly FileMoverService _mover;
    private readonly IReadOnlyList<string> _inboxDirs;
    private List<CleanupSuggestionItem> _allSuggestions = new();
    private bool _isExecuting;

    public List<TagRule> AllTags { get; private set; } = new();
    public bool ExecutedAny { get; private set; }

    public CleanupWizardWindow(DataStore store, FileMoverService mover, IReadOnlyList<string> inboxDirs)
    {
        InitializeComponent();
        DataContext = this;
        ThemeService.ApplyWindowTitleBarTheme(this);

        _store = store;
        _mover = mover;
        _inboxDirs = inboxDirs;

        BuildAndRenderPlan();
    }

    private void BuildAndRenderPlan()
    {
        AllTags = _store.ListTags();
        var items = new List<DesktopItem>();
        foreach (string dir in _inboxDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            items.AddRange(DesktopClassifier.ScanDesktop(dir));
        }

        List<MoveRecord> history = _store.Load().History;
        _allSuggestions = CleanupPlanner.BuildPlan(items, AllTags, history);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        bool showUnmatched = ShowUnmatchedCheck.IsChecked == true;
        List<CleanupSuggestionItem> visible = showUnmatched
            ? _allSuggestions
            : _allSuggestions.Where(s => s.HasAutoSuggestion || s.SelectedTag is not null).ToList();

        PlanGrid.ItemsSource = visible;
        EmptyPlanState.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int readyCount = _allSuggestions.Count(s => s.IsSelected && s.SelectedTag is not null);
        int suggestedCount = _allSuggestions.Count(s => s.HasAutoSuggestion);
        SelectionSummaryText.Text = $"已勾选待归档：{readyCount} 项（共扫描 {_allSuggestions.Count} 项，智能推荐 {suggestedCount} 项）";
        ExecuteBtn.IsEnabled = !_isExecuting && readyCount > 0;
    }

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (!_isExecuting) BuildAndRenderPlan();
    }

    private void SelectRecommended_Click(object sender, RoutedEventArgs e)
    {
        foreach (CleanupSuggestionItem item in _allSuggestions)
        {
            item.IsSelected = item.SelectedTag is not null;
        }
        UpdateSummary();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (CleanupSuggestionItem item in _allSuggestions)
        {
            item.IsSelected = false;
        }
        UpdateSummary();
    }

    private void ShowUnmatchedCheck_Click(object sender, RoutedEventArgs e) => ApplyFilter();

    private void RowCheckBox_Click(object sender, RoutedEventArgs e) => UpdateSummary();

    private void RowTagCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSummary();

    private void PreviewRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string path)
        {
            string note = _store.GetFileNote(path);
            var preview = new QuickPreviewWindow(path, note) { Owner = this };
            preview.ShowDialog();
        }
    }

    private async void Execute_Click(object sender, RoutedEventArgs e)
    {
        List<CleanupSuggestionItem> chosen = _allSuggestions
            .Where(s => s.IsSelected && s.SelectedTag is not null)
            .ToList();

        if (chosen.Count == 0)
        {
            WpfMessageBox.Show(this, "请先勾选至少一个已指定目标标签的项目。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _isExecuting = true;
        ExecuteBtn.IsEnabled = false;
        CloseBtn.IsEnabled = false;
        PlanGrid.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressBarCtrl.Value = 0;

        int total = chosen.Count;
        int done = 0;
        int okCnt = 0;
        int queuedCnt = 0;
        int skippedCnt = 0;
        int failCnt = 0;

        try
        {
            // 同一次“桌面一键大扫除”即使跨多个目标标签也共用同一 BatchId，方便后续一键整批撤销
            string cleanupBatchId = Guid.NewGuid().ToString("N");
            foreach (var group in chosen.GroupBy(c => c.SelectedTag!.Id))
            {
                TagRule tag = group.First().SelectedTag!;
                List<string> paths = group.Select(c => c.FullPath).ToList();

                var progress = new Progress<MoveProgressInfo>(p =>
                {
                    int current = done + p.CurrentIndex;
                    ProgressLabel.Text = $"正在归档 ({current}/{total})：{p.ItemName} → {tag.EffectiveDisplayPath}";
                    ProgressBarCtrl.Value = (double)current / total * 100.0;
                });

                BatchMoveSummary summary = await _mover.MoveItemsAsync(
                    paths,
                    tag,
                    progress,
                    batchId: cleanupBatchId,
                    batchLabel: "一键大扫除");
                done += paths.Count;
                okCnt += summary.Succeeded.Count;
                queuedCnt += summary.Queued.Count;
                skippedCnt += summary.Skipped.Count;
                failCnt += summary.Failed.Count;
            }

            ExecutedAny = okCnt > 0 || queuedCnt > 0;
            ProgressBarCtrl.Value = 100;

            var parts = new List<string> { $"成功归档 {okCnt} 项" };
            if (queuedCnt > 0) parts.Add($"占用入队 {queuedCnt} 项");
            if (skippedCnt > 0) parts.Add($"跳过/去重 {skippedCnt} 项");
            if (failCnt > 0) parts.Add($"失败 {failCnt} 项");

            WpfMessageBox.Show(
                this,
                $"桌面一键大扫除完成！\n\n结果：{string.Join("，", parts)}。\n如需还原，可在「归档历史与撤销」点击「撤销最近一批」整批退回，或按 Ctrl+Z 逐条撤回。",
                "大扫除完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            BuildAndRenderPlan();
        }
        finally
        {
            _isExecuting = false;
            CloseBtn.IsEnabled = true;
            PlanGrid.IsEnabled = true;
            ProgressPanel.Visibility = Visibility.Collapsed;
            UpdateSummary();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (!_isExecuting) Close();
    }
}
