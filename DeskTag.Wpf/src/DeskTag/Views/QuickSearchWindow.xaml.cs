using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;

namespace DeskTag.Views;

/// <summary>
/// Alt+Q 全局极简快速检索框（类似 Spotlight）：在任意软件中随处找回跨盘归档文件。
/// </summary>
public partial class QuickSearchWindow : Window
{
    private readonly GlobalSearchService _searchService;
    private List<GlobalSearchItem> _cachedAll = new();

    public QuickSearchWindow(GlobalSearchService searchService)
    {
        InitializeComponent();
        _searchService = searchService;
    }

    public void ShowAndFocus(string hotkeyDisplay = "Alt + Q")
    {
        HotkeyBadgeText.Text = hotkeyDisplay;
        // 居中偏上定位，符合 Spotlight / PowerToys Run 肌肉记忆
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - Width) / 2;
        Top = workArea.Top + Math.Max(60, workArea.Height * 0.16);

        _cachedAll = _searchService.Search();
        QueryBox.Text = string.Empty;
        ApplyFilter(string.Empty);

        Show();
        Activate();
        QueryBox.Focus();
    }

    private void ApplyFilter(string raw)
    {
        string kw = raw.Trim();
        List<GlobalSearchItem> filtered = string.IsNullOrEmpty(kw)
            ? _cachedAll.Take(30).ToList()
            : _cachedAll.Where(i =>
                i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                i.TagDisplayPath.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                i.FullPath.Contains(kw, StringComparison.OrdinalIgnoreCase))
            .Take(40)
            .ToList();

        ResultListBox.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            ResultListBox.SelectedIndex = 0;
        }
        SummaryText.Text = string.IsNullOrEmpty(kw)
            ? $"最近归档共 {_cachedAll.Count} 项（输入文件名或 #标签名筛选）"
            : $"匹配到 {filtered.Count} 项";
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
