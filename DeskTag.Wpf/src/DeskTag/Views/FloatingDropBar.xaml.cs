using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskTag.Models;
using DeskTag.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;

namespace DeskTag.Views;

public partial class FloatingDropBar : Window
{
    private enum DockSide { None, Left, Right }

    private const double EdgeSnapThreshold = 26.0;
    private const double PeekVisibleWidth = 14.0;

    private readonly DispatcherTimer _autoHideTimer;
    private List<TagRule> _currentTags = new();
    private bool _collapsed;
    private bool _autoHideEnabled = true;
    private bool _isAutoHidden;
    private DockSide _dockSide = DockSide.Right;

    public event Action<string, List<string>>? FilesDropped;
    public event Action<TagRule>? TagClicked;
    public event Action? ToggleMainRequested;
    public event Action? UndoRequested;
    public event Action? TranslateRequested;
    public event Action? OcrTranslateRequested;
    public event Action<double, double, bool>? LayoutStateChanged;

    public FloatingDropBar()
    {
        InitializeComponent();

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            TryAutoHideToEdge();
        };

        ThemeService.ThemeChanged += _ => Dispatcher.BeginInvoke(() => SetTags(_currentTags));
        DockToRightEdge();
    }

    public bool AutoHideEnabled
    {
        get => _autoHideEnabled;
        set
        {
            _autoHideEnabled = value;
            if (!value && _isAutoHidden)
            {
                SlideOutFromEdge();
            }
            else if (value && IsVisible && !IsMouseOver)
            {
                DetectDockSide();
                if (_dockSide != DockSide.None) _autoHideTimer.Start();
            }
        }
    }

    /// <summary>恢复上次保存的坐标与折叠状态，并自动夹紧到当前屏幕工作区内。</summary>
    public void RestoreLayout(double? savedLeft, double? savedTop, bool collapsed, bool autoHide)
    {
        _autoHideEnabled = autoHide;
        ApplyCollapsedState(collapsed, notify: false);

        Rect workArea = SystemParameters.WorkArea;
        if (savedLeft.HasValue && savedTop.HasValue)
        {
            double clampedLeft = Math.Clamp(savedLeft.Value, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
            double clampedTop = Math.Clamp(savedTop.Value, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - 60));
            Left = clampedLeft;
            Top = clampedTop;
            DetectDockSide();
        }
        else
        {
            DockToRightEdge();
        }
    }

    public void DockToRightEdge()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 6;
        Top = workArea.Top + 110;
        _dockSide = DockSide.Right;
    }

    public void SetTags(List<TagRule> tags)
    {
        _currentTags = tags;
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
        var normalBg = (WpfBrush)FindResource("BgSurfaceBrush");
        var hoverBg = (WpfBrush)FindResource("BgHoverBrush");
        var dragBg = (WpfBrush)FindResource("AccentSoftBrush");
        var normalBorder = (WpfBrush)FindResource("BorderSubtleBrush");
        var hoverBorder = (WpfBrush)FindResource("BorderStrongBrush");
        var mutedBrush = (WpfBrush)FindResource("TextMutedBrush");

        var hintText = new TextBlock
        {
            Text = "拖入归档 · 点击打开目录",
            FontSize = 11,
            Foreground = mutedBrush,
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
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            TagClicked?.Invoke(tag);
        };

        card.DragEnter += (_, e) =>
        {
            if (_isAutoHidden) SlideOutFromEdge();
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
            hintText.Foreground = mutedBrush;
        };

        card.Drop += (_, e) =>
        {
            card.Background = normalBg;
            card.BorderBrush = normalBorder;
            card.BorderThickness = new Thickness(1);
            hintText.Text = "拖入归档 · 点击打开目录";
            hintText.Foreground = mutedBrush;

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

    #region 贴边自动隐藏与位置记忆

    private void DetectDockSide()
    {
        Rect workArea = SystemParameters.WorkArea;
        if (Left <= workArea.Left + EdgeSnapThreshold)
        {
            _dockSide = DockSide.Left;
        }
        else if (Left + Width >= workArea.Right - EdgeSnapThreshold)
        {
            _dockSide = DockSide.Right;
        }
        else
        {
            _dockSide = DockSide.None;
        }
    }

    private void TryAutoHideToEdge()
    {
        if (!_autoHideEnabled || _isAutoHidden || IsMouseOver) return;
        DetectDockSide();
        if (_dockSide == DockSide.None) return;

        Rect workArea = SystemParameters.WorkArea;
        if (_dockSide == DockSide.Right)
        {
            Left = workArea.Right - PeekVisibleWidth;
        }
        else if (_dockSide == DockSide.Left)
        {
            Left = workArea.Left - Width + PeekVisibleWidth;
        }

        _isAutoHidden = true;
        OuterFrame.BorderBrush = (WpfBrush)FindResource("AccentBrush");
        OuterFrame.BorderThickness = new Thickness(2);
    }

    public void SlideOutFromEdge()
    {
        _autoHideTimer.Stop();
        if (!_isAutoHidden) return;

        Rect workArea = SystemParameters.WorkArea;
        if (_dockSide == DockSide.Right)
        {
            Left = workArea.Right - Width - 6;
        }
        else if (_dockSide == DockSide.Left)
        {
            Left = workArea.Left + 6;
        }

        _isAutoHidden = false;
        OuterFrame.BorderBrush = (WpfBrush)FindResource("BorderStrongBrush");
        OuterFrame.BorderThickness = new Thickness(1);
    }

    private void Window_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _autoHideTimer.Stop();
        if (_isAutoHidden)
        {
            SlideOutFromEdge();
        }
    }

    private void Window_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_autoHideEnabled && !_isAutoHidden)
        {
            DetectDockSide();
            if (_dockSide != DockSide.None)
            {
                _autoHideTimer.Stop();
                _autoHideTimer.Start();
            }
        }
    }

    private void Window_PreviewDragEnter(object sender, System.Windows.DragEventArgs e)
    {
        // 拖着桌面文件靠近屏幕边缘露出条时，自动滑出浮窗方便直接投放
        _autoHideTimer.Stop();
        if (_isAutoHidden)
        {
            SlideOutFromEdge();
        }
    }

    #endregion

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
            if (_isAutoHidden) SlideOutFromEdge();
            DragMove();
            DetectDockSide();
            LayoutStateChanged?.Invoke(Left, Top, _collapsed);
        }
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyCollapsedState(!_collapsed, notify: true);
    }

    private void ApplyCollapsedState(bool collapsed, bool notify)
    {
        _collapsed = collapsed;
        CardsScroll.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        FooterRow.Visibility = _collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapseBtn.Content = _collapsed ? "+" : "−";
        if (notify)
        {
            LayoutStateChanged?.Invoke(Left, Top, _collapsed);
        }
    }

    private void UndoMiniBtn_Click(object sender, RoutedEventArgs e)
    {
        UndoRequested?.Invoke();
    }

    private void OpenMainBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleMainRequested?.Invoke();
    }

    private void TranslateBtn_Click(object sender, RoutedEventArgs e)
    {
        TranslateRequested?.Invoke();
    }

    private void TranslateBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OcrTranslateRequested?.Invoke();
    }

    private void HideBtn_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }
}
