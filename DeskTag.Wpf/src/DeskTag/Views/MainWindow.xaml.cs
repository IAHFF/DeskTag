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
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDataObject = System.Windows.DataObject;
using WpfDragDrop = System.Windows.DragDrop;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfPoint = System.Windows.Point;

namespace DeskTag.Views;

/// <summary>
/// DeskTag 主窗口核心模块：初始化、多收件箱监控、快速预览(Space)、文件备注与生命周期管理。
/// 其余职责拆分在 MainWindow.Tags / Search / AutoRules / Settings 四个分部类中。
/// </summary>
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
    private readonly TranslateWindow _translateWindow;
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
        _dropBar.TranslateRequested += () => OpenTranslateInput();
        _dropBar.OcrTranslateRequested += TriggerOcrTranslateAsync;
        _dropBar.LayoutStateChanged += OnDropBarLayoutChanged;
        _dropBar.RestoreLayout(
            initState.DropBarLeft,
            initState.DropBarTop,
            initState.DropBarCollapsed,
            initState.DropBarAutoHide);

        _quickSearchWindow = new QuickSearchWindow(_searchService, _store);
        _translateWindow = new TranslateWindow(_store);
        _translateWindow.OcrRequested += TriggerOcrTranslateAsync;
        _translateWindow.OpenSettingsRequested += NavigateToTranslatorSettings;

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

    #region 初始化与收件箱浏览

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

    private void RebuildInboxSourcesAndWatchers()
    {
        DisposeWatchers();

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

    public void RefreshAll()
    {
        _searchService.InvalidateCache();
        RefreshTags();
        RefreshDesktop();
        RefreshGlobalSearch();
        RefreshHistory();
        RefreshPending();
    }

    private void RefreshDesktop()
    {
        Dictionary<string, string> notesMap = _store.GetAllFileNotesSnapshot();
        var merged = new List<DesktopItem>();
        foreach (string dir in GetActiveInboxDirectories())
        {
            foreach (DesktopItem item in DesktopClassifier.ScanDesktop(dir))
            {
                string key = Path.GetFullPath(item.FullPath).TrimEnd('\\');
                if (notesMap.TryGetValue(key, out string? note))
                {
                    item.Note = note;
                }
                merged.Add(item);
            }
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
            query = query.Where(i => PinyinHelper.MatchesMultiKeyword(kw, i.Name, i.Note, i.FullPath));
        }

        List<DesktopItem> list = query.ToList();
        DesktopGrid.ItemsSource = list;
        DesktopEmptyState.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<string> GetSelectedDesktopPaths()
    {
        return DesktopGrid.SelectedItems
            .OfType<DesktopItem>()
            .Select(i => i.FullPath)
            .ToList();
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

        var previewAct = new MenuItem { Header = "快速预览 (Space)" };
        previewAct.Click += (_, _) => OpenQuickPreview(paths[0]);
        DesktopItemContextMenu.Items.Add(previewAct);

        var noteAct = new MenuItem { Header = "编辑文件备注..." };
        noteAct.Click += (_, _) => EditFileNote(paths[0]);
        DesktopItemContextMenu.Items.Add(noteAct);

        var openAct = new MenuItem { Header = "在资源管理器中定位" };
        openAct.Click += (_, _) => ShellIntegration.OpenInExplorer(paths[0], selectItem: true);
        DesktopItemContextMenu.Items.Add(openAct);

        var translateAct = new MenuItem { Header = "🌐 翻译文件名 / 备注" };
        translateAct.Click += (_, _) =>
        {
            string fileName = Path.GetFileNameWithoutExtension(paths[0]);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = Path.GetFileName(paths[0]);
            string note = _store.GetFileNote(paths[0]);
            string text = string.IsNullOrWhiteSpace(note) ? fileName : $"{fileName}\n{note}";
            TranslateDirectText(text, "来源：桌面收件箱文件名翻译");
        };
        DesktopItemContextMenu.Items.Add(translateAct);
    }

    private void RefreshDesktop_Click(object sender, RoutedEventArgs e) => RefreshDesktop();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderDesktopGrid();

    private void OpenCleanupWizard_Click(object sender, RoutedEventArgs e)
    {
        List<string> dirs = GetActiveInboxDirectories();
        var wizard = new CleanupWizardWindow(_store, _mover, dirs) { Owner = this };
        wizard.ShowDialog();
        if (wizard.ExecutedAny)
        {
            RefreshDesktop();
            RefreshGlobalSearch();
            RefreshHistory();
            RefreshPending();
            StatusBarText.Text = "桌面一键大扫除已完成，随时可用 Ctrl+Z 撤销";
        }
    }

    #endregion

    #region 快速预览 (Space)、文件备注与全局快捷键

    private void OpenQuickPreview(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string note = _store.GetFileNote(filePath);
        var preview = new QuickPreviewWindow(filePath, note) { Owner = this };
        preview.TranslateTextRequested += (text, tag) =>
        {
            preview.Close();
            TranslateDirectText(text, tag);
        };
        preview.ShowDialog();
    }

    private void EditFileNote(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string current = _store.GetFileNote(filePath);
        var dlg = new NoteEditDialog(filePath, current) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            _store.SetFileNote(filePath, dlg.ResultNote);
            RefreshDesktop();
            RefreshGlobalSearch();
            StatusBarText.Text = string.IsNullOrEmpty(dlg.ResultNote)
                ? $"已清除“{Path.GetFileName(filePath)}”的备注"
                : $"已保存“{Path.GetFileName(filePath)}”的备注";
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 在文本框或下拉框内输入时不拦截 Space 空格键
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None &&
            Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            string? targetPath = null;
            if (MainTabs.SelectedIndex == 0 && DesktopGrid.SelectedItem is DesktopItem deskItem)
            {
                targetPath = deskItem.FullPath;
            }
            else if (MainTabs.SelectedItem == GlobalSearchTabItem && GlobalSearchGrid.SelectedItem is GlobalSearchItem searchItem)
            {
                targetPath = searchItem.FullPath;
            }

            if (!string.IsNullOrEmpty(targetPath))
            {
                e.Handled = true;
                OpenQuickPreview(targetPath);
                return;
            }
        }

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

    private void OpenQuickSearch()
    {
        string display = _store.Load().GlobalHotkeyDisplay;
        _quickSearchWindow.ShowAndFocus(string.IsNullOrWhiteSpace(display) ? "Alt + Q" : display);
    }

    #endregion

    #region 系统托盘与窗口生命周期

    private void InitTrayIcon()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开 DeskTag 主窗口", null, (_, _) => Dispatcher.Invoke(ShowAndActivate));
        menu.Items.Add("全局快速检索", null, (_, _) => Dispatcher.Invoke(OpenQuickSearch));
        menu.Items.Add("打开翻译窗口 (CS 专业版)", null, (_, _) => Dispatcher.Invoke(() => OpenTranslateInput()));
        menu.Items.Add("截图 OCR 翻译", null, (_, _) => Dispatcher.Invoke(TriggerOcrTranslateAsync));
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
        catch { }
        return SystemIcons.Application;
    }

    public void ToggleMainWindow()
    {
        if (!IsVisible || WindowState == WindowState.Minimized) ShowAndActivate();
        else WindowState = WindowState.Minimized;
    }

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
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
        _translateWindow.ForceClose();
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
        _translateWindow.ForceClose();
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
        try { return (WpfColor)WpfColorConverter.ConvertFromString(hex); }
        catch { return (WpfColor)WpfColorConverter.ConvertFromString("#2563EB"); }
    }

    #endregion
}
