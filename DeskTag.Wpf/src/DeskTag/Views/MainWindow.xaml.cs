using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DeskTag.Models;
using DeskTag.Services;
using WinForms = System.Windows.Forms;
using WpfApp = System.Windows.Application;
using WpfBrush = System.Windows.Media.Brush;
using WpfButton = System.Windows.Controls.Button;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDataObject = System.Windows.DataObject;
using WpfDragDrop = System.Windows.DragDrop;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfMessageBox = System.Windows.MessageBox;
using WpfPoint = System.Windows.Point;

namespace DeskTag.Views;

public partial class MainWindow : Window
{
    private sealed record TagFilterOption(string? TagId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CategoryFilterOption(FileCategory Category, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record InboxSourceOption(string Key, string Label, string? DirectoryPath)
    {
        public override string ToString() => Label;
    }

    private const string TagReorderFormat = "DeskTag.TagReorder";

    private readonly DataStore _store;
    private readonly FileMoverService _mover;
    private readonly GlobalSearchService _searchService;
    private readonly TagStatsService _statsService;
    private readonly string _desktopDir;
    private readonly string _downloadsDir;
    private readonly FloatingDropBar _dropBar;
    private readonly QuickSearchWindow _quickSearchWindow;
    private readonly GlobalHotkeyService _hotkeyService = new();
    private readonly Dictionary<FileCategory, ToggleButton> _categoryButtons = new();

    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly DispatcherTimer _debounceTimer;
    private readonly DispatcherTimer _searchDebounceTimer;
    private readonly DispatcherTimer _pendingTimer;
    private readonly DispatcherTimer _autoRuleTimer;
    private CancellationTokenSource? _searchCts;
    private WinForms.NotifyIcon? _trayIcon;

    private List<DesktopItem> _allDesktopItems = new();
    private FileCategory _selectedCategory = FileCategory.All;
    private WpfPoint _dragStartPoint;
    private WpfPoint _tagDragStartPoint;
    private string? _draggingTagId;
    private readonly HashSet<string> _notifiedAutoPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _reallyQuit;
    private bool _updatingSearchFilters;
    private bool _loadingSettings;
    private bool _isMovingBatch;

    public MainWindow(DataStore store, FileMoverService mover, string? desktopDir = null)
    {
        InitializeComponent();
        _store = store;
        _mover = mover;
        _searchService = new GlobalSearchService(store);
        _statsService = new TagStatsService(store);
        _desktopDir = desktopDir ?? ShellIntegration.GetDesktopDirectory();
        _downloadsDir = ShellIntegration.GetDownloadsDirectory();

        AppDataState initState = _store.Load();

        _dropBar = new FloatingDropBar();
        _dropBar.FilesDropped += OnFilesDroppedToTag;
        _dropBar.TagClicked += OnDropBarTagClicked;
        _dropBar.ToggleMainRequested += ToggleMainWindow;
        _dropBar.UndoRequested += UndoLatest;
        _dropBar.LayoutStateChanged += OnDropBarLayoutChanged;
        _dropBar.RestoreLayout(
            initState.DropBarLeft,
            initState.DropBarTop,
            initState.DropBarCollapsed,
            initState.DropBarAutoHide);

        _quickSearchWindow = new QuickSearchWindow(_searchService);

        ThemeService.ThemeChanged += _ => Dispatcher.BeginInvoke(RefreshTags);
        ThemeService.StartFollowingSystemTheme(() => _store.Load().Theme);

        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            RefreshDesktop();
            EvaluateAutoRulesAsync(manualTrigger: false);
        };

        _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer.Stop();
            RefreshGlobalSearch();
        };

        _pendingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pendingTimer.Tick += (_, _) => RetryPendingSilent();
        _pendingTimer.Start();

        // 每 60 秒定期检查满足“桌面冷却期”的文件并执行自动规则
        _autoRuleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _autoRuleTimer.Tick += (_, _) => EvaluateAutoRulesAsync(manualTrigger: false);
        _autoRuleTimer.Start();

        BuildCategoryPills();
        BuildGlobalCategoryFilter();
        RebuildInboxSourcesAndWatchers();
        InitTrayIcon();
        LoadSettingsUi();
        RestoreMainWindowBounds(initState);
        RefreshAll();

        StatusBarText.Text = $"正在监测桌面：{_desktopDir}";
        DesktopDirText.Text = $"当前监测桌面目录：{_desktopDir}";
        DataFilePathText.Text = $"当前配置文件位置：{_store.FilePath}";

        SourceInitialized += (_, _) => ApplyConfiguredGlobalHotkey();

        if (initState.ShowDropBarOnStart)
        {
            _dropBar.Show();
        }
    }

    #region 初始化（分类胶囊、桌面监听、系统托盘）

    private void BuildCategoryPills()
    {
        foreach (FileCategory cat in Enum.GetValues<FileCategory>())
        {
            var pill = new ToggleButton
            {
                Content = cat.ToDisplayName(),
                Style = (Style)FindResource("PillToggleButton"),
                IsChecked = cat == FileCategory.All,
                Tag = cat,
            };
            pill.Click += (_, _) => SelectCategory(cat);
            _categoryButtons[cat] = pill;
            CategoryFilterPanel.Children.Add(pill);
        }
    }

    private void BuildGlobalCategoryFilter()
    {
        _updatingSearchFilters = true;
        GlobalCategoryCombo.ItemsSource = Enum.GetValues<FileCategory>()
            .Select(c => new CategoryFilterOption(c, c == FileCategory.All ? "全部类型" : c.ToDisplayName()))
            .ToList();
        GlobalCategoryCombo.SelectedIndex = 0;
        _updatingSearchFilters = false;
    }

    private void RebuildInboxSourcesAndWatchers()
    {
        foreach (FileSystemWatcher w in _watchers)
        {
            try { w.Dispose(); } catch { }
        }
        _watchers.Clear();

        AppDataState state = _store.Load();
        string? prevKey = (InboxSourceCombo.SelectedItem as InboxSourceOption)?.Key;
        var options = new List<InboxSourceOption>
        {
            new("desktop", "桌面 (Desktop)", _desktopDir),
        };

        var dirsToWatch = new List<string> { _desktopDir };

        if (state.MonitorDownloadsFolder && Directory.Exists(_downloadsDir))
        {
            options.Add(new("downloads", "下载 (Downloads)", _downloadsDir));
            dirsToWatch.Add(_downloadsDir);
        }

        if (!string.IsNullOrWhiteSpace(state.CustomInboxDir) && Directory.Exists(state.CustomInboxDir))
        {
            string label = $"自定义 ({Path.GetFileName(state.CustomInboxDir.TrimEnd('\\'))})";
            options.Add(new("custom", label, state.CustomInboxDir));
            dirsToWatch.Add(state.CustomInboxDir);
        }

        if (options.Count > 1)
        {
            options.Add(new("all", "全部已启用收件箱", null));
        }

        _loadingSettings = true;
        InboxSourceCombo.ItemsSource = options;
        int matchIdx = prevKey is null ? 0 : options.FindIndex(o => o.Key == prevKey);
        InboxSourceCombo.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        _loadingSettings = false;

        foreach (string dir in dirsToWatch.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var watcher = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };
                FileSystemEventHandler trigger = (_, _) => Dispatcher.BeginInvoke(() =>
                {
                    _debounceTimer.Stop();
                    _debounceTimer.Start();
                });
                watcher.Created += trigger;
                watcher.Deleted += trigger;
                watcher.Changed += trigger;
                watcher.Renamed += (_, _) => trigger(this, null!);
                _watchers.Add(watcher);
            }
            catch { }
        }
    }

    private List<string> GetActiveInboxDirectories()
    {
        if (InboxSourceCombo.SelectedItem is InboxSourceOption opt)
        {
            if (!string.IsNullOrWhiteSpace(opt.DirectoryPath))
            {
                return new List<string> { opt.DirectoryPath };
            }
            if (InboxSourceCombo.ItemsSource is List<InboxSourceOption> all)
            {
                return all.Where(o => !string.IsNullOrWhiteSpace(o.DirectoryPath))
                    .Select(o => o.DirectoryPath!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        return new List<string> { _desktopDir };
    }

    private void InboxSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        RefreshDesktop();
    }

    private void InitTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开 DeskTag 主窗口", null, (_, _) => Dispatcher.Invoke(ShowAndActivate));
        menu.Items.Add("全局快速检索 (Alt+Q)", null, (_, _) => Dispatcher.Invoke(OpenQuickSearch));
        menu.Items.Add("显示 / 隐藏桌面悬浮拖拽栏", null, (_, _) => Dispatcher.Invoke(ToggleDropBar));
        menu.Items.Add("撤销最近一次归档", null, (_, _) => Dispatcher.Invoke(UndoLatest));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出 DeskTag", null, (_, _) => Dispatcher.Invoke(QuitApp));

        _trayIcon = new WinForms.NotifyIcon
        {
            Text = "DeskTag - Windows 桌面标签分类与归档",
            Icon = CreateTrayIcon(),
            Visible = true,
            ContextMenuStrip = menu,
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowAndActivate);
    }

    private static Icon CreateTrayIcon()
    {
        try
        {
            var resourceInfo = WpfApp.GetResourceStream(new Uri("pack://application:,,,/Assets/desktag.ico"));
            if (resourceInfo?.Stream is not null)
            {
                using Stream stream = resourceInfo.Stream;
                return new Icon(stream);
            }
        }
        catch
        {
            // 回退到默认系统图标
        }
        return SystemIcons.Application;
    }

    private void LoadSettingsUi()
    {
        _loadingSettings = true;
        AppDataState state = _store.Load();
        ShowDropBarCheck.IsChecked = state.ShowDropBarOnStart;
        DropBarAutoHideCheck.IsChecked = state.DropBarAutoHide;
        MinimizeToTrayCheck.IsChecked = state.MinimizeToTrayOnClose;
        StartupCheck.IsChecked = ShellIntegration.IsStartupEnabled();
        GlobalHotkeyCheck.IsChecked = state.GlobalHotkeyEnabled;
        HotkeyRecordBox.Text = string.IsNullOrWhiteSpace(state.GlobalHotkeyDisplay) ? "Alt + Q" : state.GlobalHotkeyDisplay;
        MonitorDownloadsCheck.IsChecked = state.MonitorDownloadsFolder;
        CustomInboxBox.Text = state.CustomInboxDir;
        // 若旧配置尚未填写更新仓库，自动填充为默认官方仓库 IAHFF/DeskTag
        UpdateRepoBox.Text = string.IsNullOrWhiteSpace(state.UpdateRepoSlug)
            ? UpdateCheckService.DefaultRepoSlug
            : state.UpdateRepoSlug;
        PortableModeCheck.IsChecked = DataStore.IsPortableMode();

        ThemeModeCombo.SelectedIndex = state.Theme switch
        {
            ThemeMode.Light => 1,
            ThemeMode.Dark => 2,
            _ => 0,
        };
        AutoRuleModeCombo.SelectedIndex = state.AutoRuleMode switch
        {
            AutoRuleMode.AutoMove => 1,
            AutoRuleMode.NotifyOnly => 2,
            _ => 0,
        };
        CooldownCombo.SelectedIndex = state.CooldownHours switch
        {
            1 => 1,
            6 => 2,
            24 => 3,
            72 => 4,
            _ => 0,
        };

        _loadingSettings = false;
        RefreshContextMenuStatus();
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

    #endregion

    #region 数据刷新与渲染

    public void RefreshAll()
    {
        RefreshTags();
        RefreshDesktop();
        RefreshGlobalSearch();
        RefreshHistory();
        RefreshPending();
    }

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

    private void RefreshGlobalTagFilter(List<TagRule> tags)
    {
        string? prevSelectedId = (GlobalTagFilterCombo.SelectedItem as TagFilterOption)?.TagId;
        var options = new List<TagFilterOption>
        {
            new(null, "全部标签（跨盘符全局检索）"),
        };

        foreach (TagRule tag in tags)
        {
            string label = tag.IsSubTag
                ? $"    ↳ {tag.EffectiveDisplayPath}"
                : $"{tag.EffectiveDisplayPath}（含子标签）";
            options.Add(new TagFilterOption(tag.Id, label));
        }

        _updatingSearchFilters = true;
        GlobalTagFilterCombo.ItemsSource = options;
        int matchIdx = prevSelectedId is null
            ? 0
            : options.FindIndex(o => string.Equals(o.TagId, prevSelectedId, StringComparison.Ordinal));
        GlobalTagFilterCombo.SelectedIndex = matchIdx >= 0 ? matchIdx : 0;
        _updatingSearchFilters = false;
    }

    private async void RefreshGlobalSearch()
    {
        string? tagId = (GlobalTagFilterCombo.SelectedItem as TagFilterOption)?.TagId;
        FileCategory cat = (GlobalCategoryCombo.SelectedItem as CategoryFilterOption)?.Category ?? FileCategory.All;
        string kw = GlobalSearchBox.Text.Trim();

        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            // 放到后台线程异步扫描多盘符标签目录，防止归档数量大时阻塞打字
            List<GlobalSearchItem> results = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return _searchService.Search(tagId, kw, cat);
            }, token);

            if (token.IsCancellationRequested) return;

            GlobalSearchGrid.ItemsSource = results;
            GlobalSearchEmptyState.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            GlobalSearchSummaryText.Text =
                $"共找到 {results.Count} 项（选择主标签会自动聚合其下所有子标签）；双击条目直接打开，右键可复制路径/换标签/移入回收站。";
        }
        catch (OperationCanceledException)
        {
            // 已有更新的搜索词到达，丢弃过期结果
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

        // 子标签向右缩进，直观区分主标签与子标签层级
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
            Foreground = (WpfBrush)FindResource("TextMutedBrush"),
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

        var colorBar = new Border
        {
            Background = accentBrush,
            CornerRadius = new CornerRadius(3, 0, 0, 3),
        };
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
            if (selected.Count > 0)
            {
                ExecuteMove(selected, tag);
            }
            else
            {
                ShellIntegration.OpenInExplorer(tag.TargetDir);
            }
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

            if (e.Data.GetDataPresent(TagReorderFormat) &&
                e.Data.GetData(TagReorderFormat) is string sourceTagId)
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

        // 卡片下方轻量操作条（主标签额外提供“+子”入口；展示年月/自动规则标记）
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
            Foreground = (WpfBrush)FindResource("TextMutedBrush"),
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

    private void RefreshDesktop()
    {
        var merged = new List<DesktopItem>();
        foreach (string dir in GetActiveInboxDirectories())
        {
            merged.AddRange(DesktopClassifier.ScanDesktop(dir));
        }
        _allDesktopItems = merged
            .OrderByDescending(i => i.IsDir)
            .ThenByDescending(i => i.ModifiedTime)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        UpdateCategoryCounts();
        RenderDesktopGrid();
    }

    private void UpdateCategoryCounts()
    {
        var counts = new Dictionary<FileCategory, int>();
        foreach (FileCategory cat in Enum.GetValues<FileCategory>()) counts[cat] = 0;
        counts[FileCategory.All] = _allDesktopItems.Count;
        foreach (DesktopItem item in _allDesktopItems) counts[item.Category]++;

        foreach (var (cat, btn) in _categoryButtons)
        {
            btn.Content = $"{cat.ToDisplayName()} ({counts[cat]})";
        }
    }

    private void SelectCategory(FileCategory category)
    {
        _selectedCategory = category;
        foreach (var (cat, btn) in _categoryButtons)
        {
            btn.IsChecked = cat == category;
        }
        RenderDesktopGrid();
    }

    private void RenderDesktopGrid()
    {
        string kw = SearchBox.Text.Trim();
        IEnumerable<DesktopItem> query = _allDesktopItems;
        if (_selectedCategory != FileCategory.All)
        {
            query = query.Where(i => i.Category == _selectedCategory);
        }
        if (!string.IsNullOrEmpty(kw))
        {
            query = query.Where(i => i.Name.Contains(kw, StringComparison.OrdinalIgnoreCase));
        }
        List<DesktopItem> list = query.ToList();
        DesktopGrid.ItemsSource = list;
        DesktopEmptyState.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshHistory()
    {
        List<MoveRecord> history = _store.Load().History;
        HistoryGrid.ItemsSource = history;
        HistoryEmptyState.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPending()
    {
        List<PendingTask> tasks = _store.Load().PendingTasks;
        PendingGrid.ItemsSource = tasks;
        PendingEmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PendingTabItem.Header = tasks.Count > 0 ? $"待迁移队列 ({tasks.Count})" : "待迁移队列";
    }

    #endregion

    #region 归档与拖拽交互

    private List<string> GetSelectedDesktopPaths()
    {
        return DesktopGrid.SelectedItems
            .OfType<DesktopItem>()
            .Select(i => i.FullPath)
            .ToList();
    }

    private void OnFilesDroppedToTag(string tagId, List<string> paths)
    {
        TagRule? tag = _store.GetTag(tagId);
        if (tag is null) return;
        ExecuteMove(paths, tag);
    }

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

    /// <summary>在主工作区顶部展示柔和语义化提示横幅（替代生硬弹窗）。</summary>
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

    private void CloseAlertBanner_Click(object sender, RoutedEventArgs e)
    {
        AlertBanner.Visibility = Visibility.Collapsed;
    }

    private void AlertBannerAction_Click(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedItem = PendingTabItem;
        AlertBanner.Visibility = Visibility.Collapsed;
    }

    private void DesktopGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
    }

    private void DesktopGrid_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        WpfPoint current = e.GetPosition(null);
        if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        List<string> selected = GetSelectedDesktopPaths();
        if (selected.Count == 0) return;

        var dataObj = new WpfDataObject(WpfDataFormats.FileDrop, selected.ToArray());
        WpfDragDrop.DoDragDrop(DesktopGrid, dataObj, WpfDragDropEffects.Move);
    }

    private void DesktopGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DesktopGrid.SelectedItem is DesktopItem item)
        {
            ShellIntegration.OpenInExplorer(item.FullPath);
        }
    }

    private void DesktopGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        DesktopItemContextMenu.Items.Clear();
        List<string> paths = GetSelectedDesktopPaths();
        if (paths.Count == 0)
        {
            e.Handled = true;
            return;
        }

        List<TagRule> tags = _store.ListTags();
        var tagParent = new MenuItem { Header = "贴标签并立即移动到..." };
        if (tags.Count == 0)
        {
            tagParent.Items.Add(new MenuItem { Header = "（请先新建标签）", IsEnabled = false });
        }
        else
        {
            foreach (TagRule tag in tags)
            {
                string prefix = tag.IsSubTag ? "    ↳ " : string.Empty;
                var item = new MenuItem { Header = $"{prefix}{tag.EffectiveDisplayPath}  →  {tag.TargetDir}" };
                item.Click += (_, _) => ExecuteMove(paths, tag);
                tagParent.Items.Add(item);
            }
        }
        DesktopItemContextMenu.Items.Add(tagParent);
        DesktopItemContextMenu.Items.Add(new Separator());

        var locateItem = new MenuItem { Header = "在资源管理器中定位" };
        locateItem.Click += (_, _) => ShellIntegration.OpenInExplorer(paths[0], selectItem: true);
        DesktopItemContextMenu.Items.Add(locateItem);
    }

    #endregion

    #region 按钮与菜单事件

    private void AddTag_Click(object sender, RoutedEventArgs e)
    {
        OpenCreateTagDialog(defaultParentId: null);
    }

    private void AddSubTag(TagRule parentTag)
    {
        OpenCreateTagDialog(defaultParentId: parentTag.Id);
    }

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

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == MainTabs && MainTabs.SelectedItem == GlobalSearchTabItem)
        {
            RefreshGlobalSearch();
            RefreshTagStatsAsync();
        }
    }

    private void RefreshTagStats_Click(object sender, RoutedEventArgs e)
    {
        RefreshTagStatsAsync();
    }

    private async void RefreshTagStatsAsync()
    {
        TagStatsHeadlineText.Text = "📊 正在统计各标签文件数与磁盘空间占用...";
        List<TagStorageStat> stats = await _statsService.ComputeAllStatsAsync();
        int totalFiles = stats.Sum(s => s.FileCount);
        long totalBytes = stats.Sum(s => s.TotalBytes);

        TagStatsHeadlineText.Text =
            $"📊 全部标签共归档 {totalFiles} 个文件，总计占用 {DesktopItem.FormatSize(totalBytes, isDir: false)}";

        List<TagStorageStat> top = stats
            .Where(s => s.FileCount > 0 || s.TotalBytes > 0)
            .OrderByDescending(s => s.TotalBytes)
            .Take(5)
            .ToList();

        TagStatsDetailText.Text = top.Count > 0
            ? "占用排行：" + string.Join("   |   ", top.Select(s => s.SummaryText))
            : "各标签目录下暂无已归档文件";
    }

    private void GlobalSearchFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSearchFilters) return;
        RefreshGlobalSearch();
    }

    private void GlobalSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingSearchFilters) return;
        // 200ms 防抖，避免连续输入关键词时反复触发磁盘遍历
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void RefreshGlobalSearch_Click(object sender, RoutedEventArgs e) => RefreshGlobalSearch();

    private void GlobalSearchGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GlobalSearchGrid.SelectedItem is GlobalSearchItem item)
        {
            ShellIntegration.OpenInExplorer(item.FullPath);
        }
    }

    private void GlobalSearchGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        GlobalSearchContextMenu.Items.Clear();
        List<GlobalSearchItem> selected = GlobalSearchGrid.SelectedItems.OfType<GlobalSearchItem>().ToList();
        if (selected.Count == 0)
        {
            e.Handled = true;
            return;
        }

        GlobalSearchItem first = selected[0];
        var openItem = new MenuItem { Header = "打开文件 / 文件夹" };
        openItem.Click += (_, _) => ShellIntegration.OpenInExplorer(first.FullPath);
        GlobalSearchContextMenu.Items.Add(openItem);

        var locateItem = new MenuItem { Header = "在资源管理器中定位" };
        locateItem.Click += (_, _) => ShellIntegration.OpenInExplorer(first.FullPath, selectItem: true);
        GlobalSearchContextMenu.Items.Add(locateItem);

        var copyPathItem = new MenuItem { Header = "复制完整路径" };
        copyPathItem.Click += (_, _) =>
        {
            try
            {
                string text = string.Join(Environment.NewLine, selected.Select(i => i.FullPath));
                System.Windows.Clipboard.SetText(text);
                StatusBarText.Text = selected.Count == 1 ? $"已复制路径：{first.FullPath}" : $"已复制 {selected.Count} 条完整路径";
            }
            catch { }
        };
        GlobalSearchContextMenu.Items.Add(copyPathItem);

        GlobalSearchContextMenu.Items.Add(new Separator());

        // 重新归档到其他标签
        var retagMenu = new MenuItem { Header = "重新归档到其他标签..." };
        List<TagRule> tags = _store.ListTags();
        List<string> paths = selected.Select(i => i.FullPath).ToList();
        foreach (TagRule tag in tags)
        {
            string prefix = tag.IsSubTag ? "    ↳ " : string.Empty;
            var mi = new MenuItem { Header = $"{prefix}{tag.EffectiveDisplayPath}  →  {tag.TargetDir}" };
            mi.Click += (_, _) => ExecuteMove(paths, tag);
            retagMenu.Items.Add(mi);
        }
        GlobalSearchContextMenu.Items.Add(retagMenu);

        GlobalSearchContextMenu.Items.Add(new Separator());

        var recycleItem = new MenuItem { Header = selected.Count == 1 ? "移入回收站" : $"将选中的 {selected.Count} 项移入回收站" };
        recycleItem.Click += (_, _) => RecycleSelectedGlobalItems(selected);
        GlobalSearchContextMenu.Items.Add(recycleItem);
    }

    private void RecycleSelectedGlobalItems(List<GlobalSearchItem> items)
    {
        string tip = items.Count == 1
            ? $"确定要将“{items[0].Name}”移入 Windows 回收站吗？"
            : $"确定要将选中的 {items.Count} 个项目移入 Windows 回收站吗？";

        if (WpfMessageBox.Show(this, tip, "确认移入回收站", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        int okCnt = 0;
        var errors = new List<string>();
        foreach (GlobalSearchItem item in items)
        {
            var (ok, msg) = ShellIntegration.MoveToRecycleBin(item.FullPath);
            if (ok) okCnt++;
            else errors.Add(msg);
        }

        RefreshGlobalSearch();
        RefreshTagStatsAsync();
        StatusBarText.Text = errors.Count == 0
            ? $"已将 {okCnt} 项安全移入回收站"
            : $"已移入回收站 {okCnt} 项，失败 {errors.Count} 项";

        if (errors.Count > 0)
        {
            ShowAlertBanner("部分项目未能移入回收站", string.Join("\n", errors.Take(3)), isError: true, showPendingAction: false);
        }
    }

    private void GlobalOpenItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string fullPath)
        {
            ShellIntegration.OpenInExplorer(fullPath);
        }
    }

    private void GlobalLocateItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton btn && btn.Tag is string fullPath)
        {
            ShellIntegration.OpenInExplorer(fullPath, selectItem: true);
        }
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
            RefreshHistory();
            RefreshPending();
            StatusBarText.Text = "快速贴标签归档完成";
        }
    }

    private void UndoLatest_Click(object sender, RoutedEventArgs e) => UndoLatest();

    private void UndoLatest()
    {
        var (ok, msg) = _mover.UndoLatest();
        StatusBarText.Text = msg;
        if (ok)
        {
            RefreshDesktop();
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

    private void RefreshDesktop_Click(object sender, RoutedEventArgs e) => RefreshDesktop();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderDesktopGrid();

    private void ToggleDropBar_Click(object sender, RoutedEventArgs e) => ToggleDropBar();

    private void ToggleDropBar()
    {
        if (_dropBar.IsVisible) _dropBar.Hide();
        else
        {
            _dropBar.Show();
            _dropBar.Activate();
        }
    }

    private void RefreshContextMenuStatus()
    {
        if (ShellIntegration.IsContextMenuRegistered())
        {
            CtxStatusText.Text = "当前状态：✅ 已注册到 Windows 右键菜单";
            CtxStatusText.Foreground = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString("#059669"));
        }
        else
        {
            CtxStatusText.Text = "当前状态：未注册";
            CtxStatusText.Foreground = (WpfBrush)FindResource("TextMutedBrush");
        }
    }

    private void RegisterCtx_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShellIntegration.RegisterContextMenu();
        RefreshContextMenuStatus();
        WpfMessageBox.Show(this, msg, "右键菜单集成", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void UnregisterCtx_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = ShellIntegration.UnregisterContextMenu();
        RefreshContextMenuStatus();
        WpfMessageBox.Show(this, msg, "右键菜单集成", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OpenDesktopDir_Click(object sender, RoutedEventArgs e) => ShellIntegration.OpenInExplorer(_desktopDir);

    private void ShowDropBarCheck_Click(object sender, RoutedEventArgs e)
    {
        bool show = ShowDropBarCheck.IsChecked == true;
        _store.Update(s => s.ShowDropBarOnStart = show);
        if (show)
        {
            _dropBar.Show();
            _dropBar.SlideOutFromEdge();
        }
        else
        {
            _dropBar.Hide();
        }
    }

    private void DropBarAutoHideCheck_Click(object sender, RoutedEventArgs e)
    {
        bool autoHide = DropBarAutoHideCheck.IsChecked == true;
        _store.Update(s => s.DropBarAutoHide = autoHide);
        _dropBar.AutoHideEnabled = autoHide;
    }

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartupCheck.IsChecked == true;
        var (ok, msg) = ShellIntegration.SetStartupEnabled(enable);
        StatusBarText.Text = msg;
        if (!ok)
        {
            StartupCheck.IsChecked = !enable;
            WpfMessageBox.Show(this, msg, "开机自启设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ThemeModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        ThemeMode mode = ThemeModeCombo.SelectedIndex switch
        {
            1 => ThemeMode.Light,
            2 => ThemeMode.Dark,
            _ => ThemeMode.System,
        };
        _store.Update(s => s.Theme = mode);
        ThemeService.ApplyTheme(mode);
        StatusBarText.Text = mode switch
        {
            ThemeMode.Dark => "已切换为深色模式",
            ThemeMode.Light => "已切换为浅色模式",
            _ => "已切换为跟随 Windows 系统主题",
        };
    }

    private void MinimizeToTrayCheck_Click(object sender, RoutedEventArgs e)
    {
        bool minToTray = MinimizeToTrayCheck.IsChecked == true;
        _store.Update(s => s.MinimizeToTrayOnClose = minToTray);
    }

    private void GlobalHotkeyCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = GlobalHotkeyCheck.IsChecked == true;
        _store.Update(s => s.GlobalHotkeyEnabled = enable);
        ApplyConfiguredGlobalHotkey(showWarningOnFail: enable);
    }

    private void ApplyConfiguredGlobalHotkey(bool showWarningOnFail = false)
    {
        AppDataState state = _store.Load();
        if (!state.GlobalHotkeyEnabled)
        {
            _hotkeyService.Unregister();
            StatusBarText.Text = "已关闭全局快捷键";
            return;
        }

        uint mods = state.GlobalHotkeyModifiers == 0 ? GlobalHotkeyService.ModAlt : state.GlobalHotkeyModifiers;
        uint vk = state.GlobalHotkeyVirtualKey == 0 ? 0x51u : state.GlobalHotkeyVirtualKey;
        string display = string.IsNullOrWhiteSpace(state.GlobalHotkeyDisplay) ? "Alt + Q" : state.GlobalHotkeyDisplay;

        bool ok = _hotkeyService.Register(this, mods, vk, OpenQuickSearch);
        StatusBarText.Text = ok ? $"已启用全局快捷键 {display}" : $"注册全局快捷键 {display} 失败（可能被其他软件占用）";
        if (!ok && showWarningOnFail)
        {
            WpfMessageBox.Show(this, $"快捷键 {display} 可能被其他软件占用，请在下方重新录制其他组合键。", "快捷键提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HotkeyRecordBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (GlobalHotkeyService.TryParseHotkey(Keyboard.Modifiers, key, out uint mods, out uint vk, out string display))
        {
            e.Handled = true;
            HotkeyRecordBox.Text = display;
            _store.Update(s =>
            {
                s.GlobalHotkeyModifiers = mods;
                s.GlobalHotkeyVirtualKey = vk;
                s.GlobalHotkeyDisplay = display;
            });
            ApplyConfiguredGlobalHotkey(showWarningOnFail: true);
        }
    }

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        HotkeyRecordBox.Text = "Alt + Q";
        _store.Update(s =>
        {
            s.GlobalHotkeyModifiers = GlobalHotkeyService.ModAlt;
            s.GlobalHotkeyVirtualKey = 0x51;
            s.GlobalHotkeyDisplay = "Alt + Q";
        });
        ApplyConfiguredGlobalHotkey(showWarningOnFail: true);
    }

    private void MonitorDownloadsCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = MonitorDownloadsCheck.IsChecked == true;
        _store.Update(s => s.MonitorDownloadsFolder = enable);
        RebuildInboxSourcesAndWatchers();
        RefreshDesktop();
        StatusBarText.Text = enable ? $"已开启监测下载文件夹：{_downloadsDir}" : "已关闭下载文件夹监测";
    }

    private void BrowseCustomInbox_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new WinForms.FolderBrowserDialog
        {
            Description = "选择要额外作为收件箱监测的文件夹",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() == WinForms.DialogResult.OK)
        {
            CustomInboxBox.Text = dlg.SelectedPath;
            _store.Update(s => s.CustomInboxDir = dlg.SelectedPath);
            RebuildInboxSourcesAndWatchers();
            RefreshDesktop();
            StatusBarText.Text = $"已添加额外收件箱：{dlg.SelectedPath}";
        }
    }

    private void ClearCustomInbox_Click(object sender, RoutedEventArgs e)
    {
        CustomInboxBox.Text = string.Empty;
        _store.Update(s => s.CustomInboxDir = string.Empty);
        RebuildInboxSourcesAndWatchers();
        RefreshDesktop();
        StatusBarText.Text = "已清空额外收件箱目录";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        string repo = UpdateRepoBox.Text.Trim();
        _store.Update(s => s.UpdateRepoSlug = repo);

        CheckUpdateBtn.IsEnabled = false;
        UpdateStatusText.Text = "正在连接 GitHub Releases 检查最新版本...";
        try
        {
            UpdateCheckResult res = await UpdateCheckService.CheckGitHubReleaseAsync(repo);
            UpdateStatusText.Text = res.Message;
            if (res.Success && res.HasUpdate && !string.IsNullOrWhiteSpace(res.ReleaseUrl))
            {
                MessageBoxResult open = WpfMessageBox.Show(
                    this,
                    $"{res.Message}\n\n是否立即打开 GitHub Release 页面下载最新版？",
                    "发现新版本",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes)
                {
                    ShellIntegration.OpenInExplorer(res.ReleaseUrl);
                }
            }
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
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

    private void RunAutoRulesNow_Click(object sender, RoutedEventArgs e)
    {
        EvaluateAutoRulesAsync(manualTrigger: true);
    }

    /// <summary>评估桌面文件是否命中自动归档规则及冷却期，按模式自动移动或气泡提醒。</summary>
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

        // 遍历所有已启用的收件箱目录（桌面 + 已开启的下载目录 + 自定义目录）统一评估自动规则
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
            if (manualTrigger)
            {
                StatusBarText.Text = "扫描完成：当前桌面没有命中规则且满足冷却期的项目";
            }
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

        // AutoMove：按目标标签分组后台异步归档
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
                string msg = $"自动规则已归档 {movedTotal} 个桌面项目";
                StatusBarText.Text = msg;
                _dropBar.ShowFeedback(msg);
            }
        }
        finally
        {
            _isMovingBatch = false;
        }
    }

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 DeskTag 配置备份",
            Filter = "DeskTag 备份文件 (*.json)|*.json",
            FileName = $"DeskTag_Backup_{DateTime.Now:yyyyMMdd}.json",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                _store.ExportBackup(dlg.FileName);
                StatusBarText.Text = $"配置已导出到：{dlg.FileName}";
                WpfMessageBox.Show(this, $"配置备份已成功导出到：\n{dlg.FileName}", "导出成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, $"导出失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要恢复的 DeskTag 配置备份",
            Filter = "DeskTag 备份文件 (*.json)|*.json",
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                int count = _store.ImportBackup(dlg.FileName);
                AppDataState state = _store.Load();
                ThemeService.ApplyTheme(state.Theme);
                LoadSettingsUi();
                RefreshAll();
                StatusBarText.Text = $"已成功导入 {count} 个标签配置";
                WpfMessageBox.Show(this, $"已成功恢复 {count} 个标签及设置！", "导入成功", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WpfMessageBox.Show(this, $"导入失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void PortableModeCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = PortableModeCheck.IsChecked == true;
        var (ok, msg) = DataStore.SetPortableMode(enable, _store.FilePath);
        if (!ok)
        {
            PortableModeCheck.IsChecked = !enable;
            WpfMessageBox.Show(this, msg, "便携模式", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        StatusBarText.Text = msg;
        WpfMessageBox.Show(this, msg, "便携模式", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OpenQuickSearch()
    {
        string display = _store.Load().GlobalHotkeyDisplay;
        _quickSearchWindow.ShowAndFocus(string.IsNullOrWhiteSpace(display) ? "Alt + Q" : display);
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            RefreshAll();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
        {
            UndoLatest();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.T)
        {
            QuickTagSelected_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    #endregion

    #region 窗口与托盘生命周期

    private void OnDropBarTagClicked(TagRule tag)
    {
        if (string.IsNullOrWhiteSpace(tag.TargetDir)) return;
        try
        {
            // 若该标签绑定的目录尚未创建，自动创建后打开，保证每次点击都有明确响应
            Directory.CreateDirectory(tag.TargetDir);
            ShellIntegration.OpenInExplorer(tag.TargetDir);
            _dropBar.ShowFeedback($"已打开 {tag.EffectiveDisplayPath} 目录");
        }
        catch (Exception ex)
        {
            _dropBar.ShowFeedback($"打开目录失败：{ex.Message}");
        }
    }

    public void ToggleMainWindow()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            ShowAndActivate();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
    }

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void RestoreMainWindowBounds(AppDataState state)
    {
        Rect workArea = SystemParameters.WorkArea;
        if (state.MainWindowWidth is > 700 and double w && state.MainWindowHeight is > 450 and double h)
        {
            Width = Math.Min(w, workArea.Width);
            Height = Math.Min(h, workArea.Height);
        }
        if (state.MainWindowLeft.HasValue && state.MainWindowTop.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Clamp(state.MainWindowLeft.Value, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
            Top = Math.Clamp(state.MainWindowTop.Value, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - 80));
        }
        if (state.MainWindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SaveMainWindowBounds()
    {
        bool maximized = WindowState == WindowState.Maximized;
        Rect bounds = maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);
        if (bounds.Width < 700 || bounds.Height < 450) return;

        _store.Update(s =>
        {
            s.MainWindowWidth = bounds.Width;
            s.MainWindowHeight = bounds.Height;
            s.MainWindowLeft = bounds.Left;
            s.MainWindowTop = bounds.Top;
            s.MainWindowMaximized = maximized;
        });
    }

    private void DisposeWatchers()
    {
        foreach (FileSystemWatcher w in _watchers)
        {
            try { w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    private void QuitApp()
    {
        SaveMainWindowBounds();
        _reallyQuit = true;
        ThemeService.StopFollowingSystemTheme();
        _hotkeyService.Dispose();
        DisposeWatchers();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _pendingTimer.Stop();
        _autoRuleTimer.Stop();
        _quickSearchWindow.Close();
        _dropBar.Close();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        WpfApp.Current.Shutdown();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveMainWindowBounds();
        if (!_reallyQuit && _store.Load().MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowBalloonTip(
                2000,
                "DeskTag",
                "已最小化到系统托盘，悬浮拖拽栏、右键归档与全局检索继续生效。",
                WinForms.ToolTipIcon.Info);
            return;
        }

        ThemeService.StopFollowingSystemTheme();
        _hotkeyService.Dispose();
        DisposeWatchers();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _pendingTimer.Stop();
        _autoRuleTimer.Stop();
        _quickSearchWindow.Close();
        _dropBar.Close();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        base.OnClosing(e);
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

    #endregion
}
