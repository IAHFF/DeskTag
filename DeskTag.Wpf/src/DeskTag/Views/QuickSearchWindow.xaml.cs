using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;

namespace DeskTag.Views;

/// <summary>
/// 全局极简快速检索框（类似 Spotlight）：
/// 按热键零延迟秒弹并后台异步刷新索引，支持空格多关键词、中文拼音首字母与文件备注检索。
/// </summary>
public partial class QuickSearchWindow : Window
{
    private readonly GlobalSearchService _searchService;
    private readonly DataStore _store;
    private List<GlobalSearchItem> _cachedAll = new();
    private CancellationTokenSource? _loadCts;

    public QuickSearchWindow(GlobalSearchService searchService, DataStore store)
    {
        InitializeComponent();
        _searchService = searchService;
        _store = store;
    }

    public void ShowAndFocus(string hotkeyDisplay = "Alt + Q")
    {
        HotkeyBadgeText.Text = hotkeyDisplay;
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + Math.Max(60, workArea.Height * 0.16);

        // 先立即弹窗并展示上次缓存结果（零延迟秒弹），同时后台异步更新最新磁盘索引
        QueryBox.Text = string.Empty;
        ApplyFilter(string.Empty, loading: true);

        Show();
        Activate();
        QueryBox.Focus();

        RefreshIndexAsync();
    }

    private async void RefreshIndexAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken token = cts.Token;

        bool deep = _store.Load().DeepSearchSubFolders;
        try
        {
            List<GlobalSearchItem> fresh = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _searchService.Search(includeSubFolders: deep, forceRefresh: true);
            }, token);

            if (token.IsCancellationRequested) return;
            _cachedAll = fresh;
            ApplyFilter(QueryBox.Text, loading: false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void ApplyFilter(string raw, bool loading = false)
    {
        string kw = raw.Trim();
        List<GlobalSearchItem> filtered = string.IsNullOrEmpty(kw)
            ? _cachedAll.Take(30).ToList()
            : _cachedAll.Where(i =>
                PinyinHelper.MatchesMultiKeyword(kw, i.Name, i.AllTagsDisplay, i.Note, i.FullPath))
            .Take(40)
            .ToList();

        ResultListBox.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            ResultListBox.SelectedIndex = 0;
        }

        if (loading)
        {
            SummaryText.Text = _cachedAll.Count > 0
                ? $"已缓存 {_cachedAll.Count} 项，正在后台刷新最新索引..."
                : "正在后台加载跨盘标签索引...";
        }
        else
        {
            SummaryText.Text = string.IsNullOrEmpty(kw)
                ? $"共索引 {_cachedAll.Count} 项（支持空格多词、拼音首字母与备注检索）"
                : $"匹配到 {filtered.Count} 项";
        }
    }

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyFilter(QueryBox.Text);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ResultListBox.Items.Count > 0)
        {
            ResultListBox.SelectedIndex = Math.Min(ResultListBox.SelectedIndex + 1, ResultListBox.Items.Count - 1);
            ResultListBox.ScrollIntoView(ResultListBox.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && ResultListBox.Items.Count > 0)
        {
            ResultListBox.SelectedIndex = Math.Max(ResultListBox.SelectedIndex - 1, 0);
            ResultListBox.ScrollIntoView(ResultListBox.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            bool locateOnly = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            OpenSelected(locateOnly);
            e.Handled = true;
        }
    }

    private void ResultListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        OpenSelected(locateOnly: false);
    }

    private void OpenSelected(bool locateOnly)
    {
        if (ResultListBox.SelectedItem is not GlobalSearchItem item) return;
        Hide();
        ShellIntegration.OpenInExplorer(item.FullPath, selectItem: locateOnly);
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsVisible)
        {
            Hide();
        }
    }
}
