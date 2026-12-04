using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

public partial class QuickTagDialog : Window
{
    private readonly DataStore _store;
    private readonly FileMoverService _mover;
    private readonly List<string> _filePaths;
    private readonly List<TagRule> _allTags;

    public BatchMoveSummary? LastSummary { get; private set; }

    public QuickTagDialog(DataStore store, FileMoverService mover, List<string> filePaths)
    {
        InitializeComponent();
        _store = store;
        _mover = mover;
        _filePaths = filePaths;
        _allTags = _store.ListTags();

        HeaderLabel.Text = filePaths.Count == 1
            ? $"待归档：{Path.GetFileName(filePaths[0])}"
            : $"待归档：共 {filePaths.Count} 个文件/文件夹";

        FilterTags(string.Empty);
        Loaded += (_, _) => SearchBox.Focus();
    }

    private void FilterTags(string keyword)
    {
        string kw = keyword.Trim();
        List<TagRule> filtered = string.IsNullOrEmpty(kw)
            ? _allTags
            : _allTags.Where(t =>
                t.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                t.EffectiveDisplayPath.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                t.TargetDir.Contains(kw, StringComparison.OrdinalIgnoreCase)).ToList();

        TagListBox.ItemsSource = filtered;
        if (filtered.Count > 0)
        {
            TagListBox.SelectedIndex = 0;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterTags(SearchBox.Text);
    }

    private void SearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplySelected();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && TagListBox.Items.Count > 0)
        {
            TagListBox.SelectedIndex = Math.Min(TagListBox.SelectedIndex + 1, TagListBox.Items.Count - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && TagListBox.Items.Count > 0)
        {
            TagListBox.SelectedIndex = Math.Max(TagListBox.SelectedIndex - 1, 0);
            e.Handled = true;
        }
    }

    private void TagListBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplySelected();
            e.Handled = true;
        }
    }

    private void TagListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ApplySelected();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        ApplySelected();
    }

    private void ApplySelected()
    {
        if (TagListBox.SelectedItem is not TagRule tag)
        {
            WpfMessageBox.Show(this, "请先在主窗口创建至少一个标签。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        BatchMoveSummary summary = _mover.MoveItems(_filePaths, tag);
        LastSummary = summary;

        if (summary.Failed.Count > 0)
        {
            string details = string.Join("\n", summary.Failed.Take(3).Select(r => r.Message));
            WpfMessageBox.Show(this, details, "部分文件移动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else if (summary.Queued.Count > 0 && summary.Succeeded.Count == 0)
        {
            WpfMessageBox.Show(
                this,
                $"{summary.Queued.Count} 个文件正被其他程序占用，已加入待迁移队列，关闭程序后将自动移动到 #{tag.Name}。",
                "已加入待迁移队列",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
