using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskTag.Models;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;

namespace DeskTag.Views;

public partial class FloatingDropBar : Window
{
    private bool _collapsed;

    public event Action<string, List<string>>? FilesDropped;
    public event Action<TagRule>? TagClicked;
    public event Action? ToggleMainRequested;

    public FloatingDropBar()
    {
        InitializeComponent();
        DockToRightEdge();
    }

    public void DockToRightEdge()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 14;
        Top = workArea.Top + 110;
    }

    public void SetTags(List<TagRule> tags)
    {
        CardsPanel.Children.Clear();
        if (tags.Count == 0)
        {
            CardsPanel.Children.Add(new TextBlock
            {
                Text = "暂无标签，请在主窗口新建",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource("TextMutedBrush"),
                Margin = new Thickness(4, 10, 4, 10),
            });
            return;
        }

        foreach (TagRule tag in tags)
        {
            CardsPanel.Children.Add(CreateDropCard(tag));
        }
    }

    public void ShowFeedback(string message)
    {
        StatusText.Text = message;
    }

    private Border CreateDropCard(TagRule tag)
    {
        WpfColor accentColor = ParseColorOrDefault(tag.Color);
        var accentBrush = new SolidColorBrush(accentColor);
        var normalBg = new SolidColorBrush(Colors.White);
        var hoverBg = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#F8FAFC"));
        var dragBg = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#EFF6FF"));
        var normalBorder = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#E2E8F0"));
        var hoverBorder = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#CBD5E1"));

        var hintText = new TextBlock
        {
            Text = "拖入归档 · 点击打开目录",
            FontSize = 11,
            Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#94A3B8")),
            Margin = new Thickness(0, 3, 0, 0),
        };

        var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        titleRow.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = accentBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = tag.IsSubTag ? $"↳ #{tag.Name}" : $"#{tag.Name}",
            FontWeight = tag.IsSubTag ? FontWeights.SemiBold : FontWeights.Bold,
            FontSize = tag.IsSubTag ? 12 : 13,
            Foreground = (WpfBrush)FindResource("TextPrimaryBrush"),
        });

        var content = new StackPanel();
        content.Children.Add(titleRow);
        content.Children.Add(hintText);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var colorBar = new Border
        {
            Background = accentBrush,
            CornerRadius = new CornerRadius(3, 0, 0, 3),
        };
        Grid.SetColumn(colorBar, 0);

        var innerPadding = new Border
        {
            Padding = tag.IsSubTag ? new Thickness(9, 6, 9, 6) : new Thickness(10, 8, 10, 8),
            Child = content,
        };
        Grid.SetColumn(innerPadding, 1);

        grid.Children.Add(colorBar);
        grid.Children.Add(innerPadding);

        var card = new Border
        {
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            // 子标签向右缩进，清晰呈现“主标签 → 子标签”两级归属关系
            Margin = tag.IsSubTag ? new Thickness(14, 0, 0, 6) : new Thickness(0, 0, 0, 7),
            AllowDrop = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"{tag.EffectiveDisplayPath}\n点击打开：{tag.TargetDir}",
            Child = grid,
        };

        card.MouseEnter += (_, _) =>
        {
            card.Background = hoverBg;
            card.BorderBrush = hoverBorder;
        };

        card.MouseLeave += (_, _) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
        };

        // 阻止点击事件冒泡到外层 Container 的 DragMove()，确保单击标签可稳定打开目录
        card.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
        };

        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            TagClicked?.Invoke(tag);
        };

        card.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
            {
                e.Effects = WpfDragDropEffects.Move;
                card.Background = dragBg;
                card.BorderBrush = accentBrush;
                card.BorderThickness = new Thickness(1.8);
                hintText.Text = $"松手立即移动到 #{tag.Name}";
                hintText.Foreground = accentBrush;
                e.Handled = true;
            }
            else
            {
                e.Effects = WpfDragDropEffects.None;
            }
        };

        card.DragLeave += (_, _) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
            card.BorderThickness = new Thickness(1);
            hintText.Text = "拖入归档 · 点击打开目录";
            hintText.Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#94A3B8"));
        };

        card.Drop += (_, e) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
            card.BorderThickness = new Thickness(1);
            hintText.Text = "拖入归档 · 点击打开目录";
            hintText.Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#94A3B8"));

            if (e.Data.GetDataPresent(WpfDataFormats.FileDrop) &&
                e.Data.GetData(WpfDataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                FilesDropped?.Invoke(tag.Id, files.ToList());
                e.Handled = true;
            }
        };

        return card;
    }

    private static WpfColor ParseColorOrDefault(string hex)
    {
        try
        {
            return (WpfColor)WpfColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return (WpfColor)WpfColorConverter.ConvertFromString("#2563EB");
        }
    }

    private void Container_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        _collapsed = !_collapsed;
        CardsScroll.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseBtn.Content = _collapsed ? "+" : "−";
    }

    private void OpenMainBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleMainRequested?.Invoke();
    }

    private void HideBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }
}
