using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>
/// 快速贴标签归档弹窗：支持拼音首字母过滤、规则智能推荐置顶、1~9 数字快捷键秒归档以及后台异步搬运防卡顿。
/// </summary>
public partial class QuickTagDialog : Window
{
    public sealed class TagCandidateItem
    {
        public required TagRule Tag { get; init; }
        public int Index { get; init; }
        public bool IsRecommended { get; init; }
        public string ShortcutNumber => Index <= 9 ? Index.ToString() : string.Empty;
        public Visibility ShortcutBadgeVisibility => Index <= 9 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RecommendedVisibility => IsRecommended ? Visibility.Visible : Visibility.Collapsed;
    }

    private readonly DataStore _store;
    private readonly FileMoverService _mover;
    private readonly List<string> _filePaths;
    private readonly List<TagRule> _allTags;
    private readonly string? _recommendedTagId;
    private List<TagCandidateItem> _visibleItems = new();
    private bool _isMoving;

    public BatchMoveSummary? LastSummary { get; private set; }

    public QuickTagDialog(DataStore store, FileMoverService mover, List<string> filePaths)
    {
        InitializeComponent();
        _store = store;
        _mover = mover;
        _filePaths = filePaths;
        _allTags = _store.ListTags();
        _recommendedTagId = DetectRecommendedTagId();

        HeaderLabel.Text = filePaths.Count == 1
            ? $"待归档：{Path.GetFileName(filePaths[0])}"
            : $"待归档：共 {filePaths.Count} 个文件/文件夹";

        FilterTags(string.Empty);
        Loaded += (_, _) => SearchBox.Focus();
    }

    /// <summary>利用 AutoRuleEngine 检测首个文件是否命中某个标签规则，命中则将该标签置顶推荐。</summary>
    private string? DetectRecommendedTagId()
    {
        if (_filePaths.Count == 0 || _allTags.Count == 0) return null;
        string first = _filePaths[0];
        bool isDir = Directory.Exists(first);
        var item = new DesktopItem
        {
            Name = Path.GetFileName(first),
            FullPath = first,
            IsDir = isDir,
            Extension = isDir ? string.Empty : Path.GetExtension(first).ToLowerInvariant(),
        };
        var (matched, _) = AutoRuleEngine.MatchTag(item, _allTags);
        return matched?.Id;
    }

    private void FilterTags(string keyword)
    {
        string kw = keyword.Trim();
        IEnumerable<TagRule> matched = string.IsNullOrEmpty(kw)
            ? _allTags
            : _allTags.Where(t => PinyinHelper.MatchesMultiKeyword(kw, t.Name, t.EffectiveDisplayPath, t.TargetDir));

        // 推荐标签自动排在第一位
        List<TagRule> ordered = matched
            .OrderByDescending(t => _recommendedTagId is not null && string.Equals(t.Id, _recommendedTagId, StringComparison.Ordinal))
            .ToList();

        _visibleItems = ordered
            .Select((t, idx) => new TagCandidateItem
            {
                Tag = t,
                Index = idx + 1,
                IsRecommended = _recommendedTagId is not null && string.Equals(t.Id, _recommendedTagId, StringComparison.Ordinal),
            })
            .ToList();

        TagListBox.ItemsSource = _visibleItems;
        if (_visibleItems.Count > 0)
        {
            TagListBox.SelectedIndex = 0;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterTags(SearchBox.Text);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_isMoving) return;

        // 支持 Alt + 1~9 随时快选，或搜索框为空时直接按 1~9 键秒归档
        Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
        int? digit = KeyToDigit(actualKey);
        if (digit.HasValue)
        {
            bool altHeld = Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
            bool searchEmptyNoMod = Keyboard.Modifiers == ModifierKeys.None && string.IsNullOrEmpty(SearchBox.Text);
            if ((altHeld || searchEmptyNoMod) && digit.Value >= 1 && digit.Value <= _visibleItems.Count)
            {
                e.Handled = true;
                ApplyTagAsync(_visibleItems[digit.Value - 1].Tag);
            }
        }
    }

    private static int? KeyToDigit(Key key)
    {
        if (key >= Key.D1 && key <= Key.D9) return key - Key.D0;
        if (key >= Key.NumPad1 && key <= Key.NumPad9) return key - Key.NumPad0;
        return null;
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
            TagListBox.ScrollIntoView(TagListBox.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Up && TagListBox.Items.Count > 0)
        {
            TagListBox.SelectedIndex = Math.Max(TagListBox.SelectedIndex - 1, 0);
            TagListBox.ScrollIntoView(TagListBox.SelectedItem);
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
        if (TagListBox.SelectedItem is not TagCandidateItem candidate)
        {
            WpfMessageBox.Show(this, "请先在主窗口创建至少一个标签。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ApplyTagAsync(candidate.Tag);
    }

    private async void ApplyTagAsync(TagRule tag)
    {
        if (_isMoving) return;
        _isMoving = true;
        ApplyBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        SearchBox.IsEnabled = false;
        TagListBox.IsEnabled = false;
        ProgressText.Visibility = Visibility.Visible;
        ProgressText.Text = $"正在归档到 {tag.EffectiveDisplayPath}...";

        try
        {
            var progress = new Progress<MoveProgressInfo>(p =>
            {
                ProgressText.Text = $"正在归档 ({p.CurrentIndex}/{p.TotalCount})：{p.ItemName} → {tag.EffectiveDisplayPath}";
            });

            BatchMoveSummary summary = await _mover.MoveItemsAsync(_filePaths, tag, progress);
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
                    $"{summary.Queued.Count} 个文件正被其他程序占用，已加入待迁移队列，关闭程序后将自动移动到 {tag.EffectiveDisplayPath}。",
                    "已加入待迁移队列",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            DialogResult = true;
        }
        finally
        {
            _isMoving = false;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_isMoving) DialogResult = false;
    }
}
