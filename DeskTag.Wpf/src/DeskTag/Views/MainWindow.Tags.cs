using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskTag.Models;
using DeskTag.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDataObject = System.Windows.DataObject;
using WpfDragDrop = System.Windows.DragDrop;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfMessageBox = System.Windows.MessageBox;
using WpfPoint = System.Windows.Point;

namespace DeskTag.Views;

/// <summary>MainWindow 标签管理分部：左侧主/子标签卡片渲染、增删改、同级拖拽排序与浮窗联动。</summary>
public partial class MainWindow
{
    private void RefreshTags()
    {
        List<TagRule> tags = _store.ListTags();
        _dropBar.SetTags(tags);
        RefreshGlobalTagFilter(tags);

        SidebarTagsPanel.Children.Clear();
        if (tags.Count == 0)
        {
            SidebarTagsPanel.Children.Add(new TextBlock
            {
                Text = "还没有标签。\n点击上方“+ 新建标签”创建一个标签并绑定目标文件夹。",
                FontSize = 12,
                Foreground = (WpfBrush)FindResource("TextMutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(4, 10, 4, 10),
            });
            return;
        }

        foreach (TagRule tag in tags)
        {
            SidebarTagsPanel.Children.Add(CreateSidebarTagItem(tag));
        }
    }

    private UIElement CreateSidebarTagItem(TagRule tag)
    {
        WpfColor accentColor = ParseColorOrDefault(tag.Color);
        var accentBrush = new SolidColorBrush(accentColor);
        var normalBg = (WpfBrush)FindResource("BgSurfaceBrush");
        var dragBg = (WpfBrush)FindResource("AccentSoftBrush");
        var normalBorder = (WpfBrush)FindResource("BorderSubtleBrush");
        var mutedBrush = (WpfBrush)FindResource("TextMutedBrush");

        var wrapper = new StackPanel
        {
            Margin = tag.IsSubTag ? new Thickness(16, 0, 0, 8) : new Thickness(0, 0, 0, 10),
        };

        var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        titleRow.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = tag.IsSubTag ? 8 : 9,
            Height = tag.IsSubTag ? 8 : 9,
            Fill = accentBrush,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = tag.IsSubTag ? $"↳ #{tag.Name}" : $"#{tag.Name}",
            FontWeight = tag.IsSubTag ? FontWeights.SemiBold : FontWeights.Bold,
            FontSize = tag.IsSubTag ? 12.5 : 13,
            Foreground = (WpfBrush)FindResource("TextPrimaryBrush"),
        });

        var pathText = new TextBlock
        {
            Text = tag.TargetDir,
            FontSize = 11,
            Foreground = mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0),
            ToolTip = tag.TargetDir,
        };

        var hintText = new TextBlock
        {
            Text = "拖入文件/文件夹到此归档",
            FontSize = 11,
            Foreground = mutedBrush,
            Margin = new Thickness(0, 2, 0, 0),
        };

        var content = new StackPanel();
        content.Children.Add(titleRow);
        content.Children.Add(pathText);
        content.Children.Add(hintText);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var colorBar = new Border { Background = accentBrush, CornerRadius = new CornerRadius(3, 0, 0, 3) };
        Grid.SetColumn(colorBar, 0);

        var pad = new Border { Padding = new Thickness(10, 8, 10, 8), Child = content };
        Grid.SetColumn(pad, 1);

        grid.Children.Add(colorBar);
        grid.Children.Add(pad);

        var card = new Border
        {
            Background = normalBg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            AllowDrop = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = grid,
        };

        card.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _tagDragStartPoint = e.GetPosition(null);
            _draggingTagId = tag.Id;
        };

        card.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggingTagId != tag.Id) return;
            WpfPoint current = e.GetPosition(null);
            if (Math.Abs(current.X - _tagDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - _tagDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _draggingTagId = null;
            var dragData = new WpfDataObject(TagReorderFormat, tag.Id);
            WpfDragDrop.DoDragDrop(card, dragData, WpfDragDropEffects.Move);
        };

        card.MouseLeftButtonUp += (_, _) =>
        {
            _draggingTagId = null;
            List<string> selected = GetSelectedDesktopPaths();
            if (selected.Count > 0) ExecuteMove(selected, tag);
            else ShellIntegration.OpenInExplorer(tag.TargetDir);
        };

        card.DragEnter += (_, e) =>
        {
            if (e.Data.GetDataPresent(TagReorderFormat))
            {
                e.Effects = WpfDragDropEffects.Move;
                card.BorderBrush = accentBrush;
                card.BorderThickness = new Thickness(1.8);
                hintText.Text = "松手调整标签排序";
                hintText.Foreground = accentBrush;
                e.Handled = true;
            }
            else if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
            {
                e.Effects = WpfDragDropEffects.Move;
                card.Background = dragBg;
                card.BorderBrush = accentBrush;
                card.BorderThickness = new Thickness(1.8);
                hintText.Text = $"松手立即移动到 #{tag.Name}";
                hintText.Foreground = accentBrush;
                e.Handled = true;
            }
        };
        card.DragLeave += (_, _) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
            card.BorderThickness = new Thickness(1);
            hintText.Text = "拖入文件/文件夹到此归档";
            hintText.Foreground = mutedBrush;
        };
        card.Drop += (_, e) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
            card.BorderThickness = new Thickness(1);
            hintText.Text = "拖入文件/文件夹到此归档";
            hintText.Foreground = mutedBrush;

            if (e.Data.GetDataPresent(TagReorderFormat) && e.Data.GetData(TagReorderFormat) is string sourceTagId)
            {
                if (_store.ReorderTag(sourceTagId, tag.Id))
                {
                    RefreshTags();
                    StatusBarText.Text = "已调整标签排序";
                }
                e.Handled = true;
                return;
            }

            if (e.Data.GetDataPresent(WpfDataFormats.FileDrop) &&
                e.Data.GetData(WpfDataFormats.FileDrop) is string[] files &&
                files.Length > 0)
            {
                ExecuteMove(files.ToList(), tag);
                e.Handled = true;
            }
        };

        wrapper.Children.Add(card);

        var opRow = new Grid { Margin = new Thickness(4, 4, 2, 0) };
        opRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        opRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        opRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badges = new List<string> { tag.ModeDisplay };
        if (tag.AutoCreateYearMonthSubDir) badges.Add("年月");
        if (!string.IsNullOrWhiteSpace(tag.RenameTemplate)) badges.Add("改名");
        if (tag.DeduplicateByContent) badges.Add("去重");
        if (tag.AutoRuleEnabled) badges.Add("自动");

        var modeText = new TextBlock
        {
            Text = string.Join("·", badges),
            FontSize = 11,
            Foreground = mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        opRow.Children.Add(modeText);

        if (!tag.IsSubTag)
        {
            var addSubBtn = MakeMiniActionButton("+子", () => AddSubTag(tag));
            addSubBtn.ToolTip = $"在 #{tag.Name} 下新建子标签";
            Grid.SetColumn(addSubBtn, 1);
            opRow.Children.Add(addSubBtn);
        }

        var openBtn = MakeMiniActionButton("打开", () => ShellIntegration.OpenInExplorer(tag.TargetDir));
        Grid.SetColumn(openBtn, 2);
        opRow.Children.Add(openBtn);

        var editBtn = MakeMiniActionButton("编辑", () => EditTag(tag));
        Grid.SetColumn(editBtn, 3);
        opRow.Children.Add(editBtn);

        var delBtn = new WpfButton
        {
            Content = "删除",
            Style = (Style)FindResource("DangerButton"),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Margin = new Thickness(4, 0, 0, 0),
        };
        delBtn.Click += (_, _) => DeleteTag(tag);
        Grid.SetColumn(delBtn, 4);
        opRow.Children.Add(delBtn);

        wrapper.Children.Add(opRow);
        return wrapper;
    }

    private WpfButton MakeMiniActionButton(string label, Action onClick)
    {
        var btn = new WpfButton
        {
            Content = label,
            Style = (Style)FindResource("FluentButton"),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Margin = new Thickness(4, 0, 0, 0),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void AddTag_Click(object sender, RoutedEventArgs e) => OpenCreateTagDialog(defaultParentId: null);

    private void AddSubTag(TagRule parentTag) => OpenCreateTagDialog(defaultParentId: parentTag.Id);

    private void OpenCreateTagDialog(string? defaultParentId)
    {
        var dlg = new TagEditDialog(_store.ListRootTags(), existing: null, defaultParentId: defaultParentId) { Owner = this };
        ThemeService.ApplyWindowTitleBarTheme(dlg);
        if (dlg.ShowDialog() == true)
        {
            TagRule r = dlg.ResultTag;
            try
            {
                _store.AddTag(r);
                RefreshTags();
                RefreshGlobalSearch();
                StatusBarText.Text = $"已创建标签 #{r.Name} → {r.TargetDir}";
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, ex.Message, "创建失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void EditTag(TagRule tag)
    {
        bool hasChildren = !tag.IsSubTag && _store.ListChildTags(tag.Id).Count > 0;
        var dlg = new TagEditDialog(_store.ListRootTags(), existing: tag, hasChildren: hasChildren) { Owner = this };
        ThemeService.ApplyWindowTitleBarTheme(dlg);
        if (dlg.ShowDialog() == true)
        {
            try
            {
                _store.UpdateTag(dlg.ResultTag);
                RefreshTags();
                RefreshGlobalSearch();
                StatusBarText.Text = $"已更新标签 #{dlg.ResultTag.Name}";
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, ex.Message, "更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void DeleteTag(TagRule tag)
    {
        int childCount = tag.IsSubTag ? 0 : _store.ListChildTags(tag.Id).Count;
        string extra = childCount > 0
            ? $"\n（该主标签下的 {childCount} 个子标签将自动提升为主标签，不会删除任何已归档文件）"
            : "\n（仅删除标签配置，不会删除目标目录里已归档的文件）";

        MessageBoxResult confirm = WpfMessageBox.Show(
            this,
            $"确定要删除标签“{tag.EffectiveDisplayPath}”吗？{extra}",
            "确认删除标签",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _store.DeleteTag(tag.Id);
            RefreshTags();
            RefreshGlobalSearch();
            RefreshPending();
        }
    }

    private void OnFilesDroppedToTag(string tagId, List<string> paths)
    {
        TagRule? tag = _store.GetTag(tagId);
        if (tag is null) return;
        ExecuteMove(paths, tag);
    }

    private void OnDropBarTagClicked(TagRule tag)
    {
        if (string.IsNullOrWhiteSpace(tag.TargetDir)) return;
        try
        {
            Directory.CreateDirectory(tag.TargetDir);
            ShellIntegration.OpenInExplorer(tag.TargetDir);
            _dropBar.ShowFeedback($"已打开 {tag.EffectiveDisplayPath} 目录");
        }
        catch (Exception ex)
        {
            _dropBar.ShowFeedback($"打开目录失败：{ex.Message}");
        }
    }

    private void OnDropBarLayoutChanged(double left, double top, bool collapsed)
    {
        _store.Update(s =>
        {
            s.DropBarLeft = left;
            s.DropBarTop = top;
            s.DropBarCollapsed = collapsed;
        });
    }

    private void ToggleDropBar_Click(object sender, RoutedEventArgs e) => ToggleDropBar();

    private void ToggleDropBar()
    {
        if (_dropBar.IsVisible) _dropBar.Hide();
        else
        {
            _dropBar.Show();
            _dropBar.SlideOutFromEdge();
            _dropBar.Activate();
        }
    }
}
