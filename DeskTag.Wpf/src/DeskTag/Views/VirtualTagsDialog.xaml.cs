using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DeskTag.Models;
using DeskTag.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;

namespace DeskTag.Views;

/// <summary>
/// 一文件多标签（虚拟副标签）编辑对话框：
/// 允许为已归档文件附加多个额外标签，不移动物理目录，在全局检索与 Alt+Q 搜任意标签均可命中。
/// </summary>
public partial class VirtualTagsDialog : Window
{
    private readonly List<(string TagId, WpfCheckBox CheckBox)> _items = new();

    public List<string> SelectedVirtualTagIds { get; private set; } = new();

    public VirtualTagsDialog(
        string filePath,
        string primaryTagId,
        string primaryTagDisplay,
        IReadOnlyList<TagRule> allTags,
        IReadOnlyList<string> currentVirtualTagIds)
    {
        InitializeComponent();
        ThemeService.ApplyWindowTitleBarTheme(this);

        FileTitleText.Text = $"🏷️ {Path.GetFileName(filePath)}";
        PrimaryTagHintText.Text = $"当前物理主归属：{primaryTagDisplay}（勾选下方其他标签作为虚拟副标签，物理文件位置不会改变）";

        var currentSet = new HashSet<string>(currentVirtualTagIds, StringComparer.Ordinal);
        bool hasAny = false;

        foreach (TagRule tag in allTags)
        {
            if (string.Equals(tag.Id, primaryTagId, StringComparison.Ordinal))
            {
                continue;
            }
            hasAny = true;

            var row = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = tag.IsSubTag ? new Thickness(22, 5, 6, 5) : new Thickness(6, 5, 6, 5),
            };

            var chk = new WpfCheckBox
            {
                IsChecked = currentSet.Contains(tag.Id),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };

            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(ParseColor(tag.Color)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };

            var textStack = new StackPanel();
            textStack.Children.Add(new TextBlock
            {
                Text = tag.EffectiveDisplayPath,
                FontWeight = FontWeights.SemiBold,
                Foreground = (WpfBrush)FindResource("TextPrimaryBrush"),
            });
            textStack.Children.Add(new TextBlock
            {
                Text = tag.TargetDir,
                FontSize = 11,
                Foreground = (WpfBrush)FindResource("TextMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 310,
            });

            chk.Content = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Children = { dot, textStack },
            };

            row.Children.Add(chk);
            TagCheckPanel.Children.Add(row);
            _items.Add((tag.Id, chk));
        }

        if (!hasAny)
        {
            TagCheckPanel.Children.Add(new TextBlock
            {
                Text = "暂无其他可选标签，请先创建更多标签。",
                Foreground = (WpfBrush)FindResource("TextMutedBrush"),
                Margin = new Thickness(12, 20, 12, 20),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            });
        }
    }

    private static WpfColor ParseColor(string hex)
    {
        try { return (WpfColor)WpfColorConverter.ConvertFromString(hex); }
        catch { return (WpfColor)WpfColorConverter.ConvertFromString("#2563EB"); }
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (_, chk) in _items) chk.IsChecked = false;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SelectedVirtualTagIds = _items
            .Where(x => x.CheckBox.IsChecked == true)
            .Select(x => x.TagId)
            .ToList();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
