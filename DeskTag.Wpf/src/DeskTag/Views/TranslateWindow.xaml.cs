using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskTag.Models;
using DeskTag.Services;
using WinClipboard = System.Windows.Clipboard;
using WinForms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfControl = System.Windows.Controls.Control;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace DeskTag.Views;

/// <summary>
/// Pot 风格多引擎并行翻译浮窗（针对计算机专业领域深度增强）：
/// - 支持划词自动定位弹出、独立输入翻译、截图 OCR 识别后翻译
/// - 支持 Bing / Bing 词典 / Google / DeepL(X) / OpenAI 兼容流式大模型并行对照
/// - 内置 CS 专业模式：PDF 断行合并、代码标识符拆词提示、计算机高频术语速览
/// </summary>
public partial class TranslateWindow : Window
{
    private sealed class EngineCardUi
    {
        public required string EngineId { get; init; }
        public required TextBlock StatusText { get; init; }
        public required TextBlock PhoneticText { get; init; }
        public required WpfTextBox BodyBox { get; init; }
        public required System.Windows.Controls.Button CopyBtn { get; init; }
        public string LatestText { get; set; } = string.Empty;
    }

    private readonly DataStore _store;
    private readonly TranslationService _translationService = new();
    private CancellationTokenSource? _translateCts;
    private string? _lastSplitIdentifier;
    private bool _initializing;
    private bool _allowClose;

    public event Action? OcrRequested;
    public event Action? OpenSettingsRequested;

    private readonly Action<bool> _onThemeChanged;

    public TranslateWindow(DataStore store)
    {
        InitializeComponent();
        _store = store;
        ThemeService.ApplyWindowTitleBarTheme(this);
        _onThemeChanged = _ => Dispatcher.BeginInvoke(() => ThemeService.ApplyWindowTitleBarTheme(this));
        ThemeService.ThemeChanged += _onThemeChanged;

        InitControlsFromSettings();
    }

    public void ForceClose()
    {
        _allowClose = true;
        ThemeService.ThemeChanged -= _onThemeChanged;
        _translateCts?.Cancel();
        _translateCts?.Dispose();
        Close();
    }

    /// <summary>从最新持久化配置刷新界面开关与语言默认值。</summary>
    public void SyncFromSettings()
    {
        InitControlsFromSettings();
    }

    private void InitControlsFromSettings()
    {
        _initializing = true;
        TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();

        SourceLangCombo.ItemsSource = TranslatorSettings.SupportedSourceLanguages;
        TargetLangCombo.ItemsSource = TranslatorSettings.SupportedTargetLanguages;

        SelectLangByCode(SourceLangCombo, cfg.DefaultSourceLang, fallbackIndex: 0);
        SelectLangByCode(TargetLangCombo, cfg.DefaultTargetLang, fallbackIndex: 0);

        CsModeToggle.IsChecked = cfg.CsDomainMode;
        MergeLinesToggle.IsChecked = cfg.NormalizeLineBreaks;
        PinToggle.IsChecked = cfg.AlwaysOnTop;
        Topmost = cfg.AlwaysOnTop;

        _initializing = false;
    }

    private static void SelectLangByCode(System.Windows.Controls.ComboBox combo, string code, int fallbackIndex)
    {
        if (combo.ItemsSource is IEnumerable<TranslateLanguageOption> list)
        {
            int idx = 0;
            foreach (TranslateLanguageOption opt in list)
            {
                if (string.Equals(opt.Code, code, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = idx;
                    return;
                }
                idx++;
            }
        }
        if (combo.Items.Count > fallbackIndex)
        {
            combo.SelectedIndex = fallbackIndex;
        }
    }

    /// <summary>以「独立输入模式」打开翻译窗，光标自动聚焦原文框。</summary>
    public void OpenForInput(string? initialText = null)
    {
        SyncFromSettings();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        if (!string.IsNullOrWhiteSpace(initialText))
        {
            SetSourceAndTranslate(initialText, nearCursor: false);
        }
        else
        {
            SourceTextBox.Focus();
            SourceTextBox.SelectAll();
        }
    }

    /// <summary>以「划词/OCR 模式」打开翻译窗并立即执行多引擎翻译。</summary>
    public void SetSourceAndTranslate(string rawText, bool nearCursor = false, string? sourceTag = null)
    {
        SyncFromSettings();
        TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();

        string processed = CsTextPreprocessor.NormalizeText(rawText, cfg.NormalizeLineBreaks);
        SourceTextBox.Text = processed;
        SourceTextBox.CaretIndex = processed.Length;

        if (nearCursor)
        {
            PositionNearCursor();
        }

        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        if (!string.IsNullOrWhiteSpace(sourceTag))
        {
            FooterStatusText.Text = sourceTag;
        }

        if (!string.IsNullOrWhiteSpace(processed))
        {
            _ = ExecuteTranslateAsync(processed);
        }
        else
        {
            ResultsPanel.Children.Clear();
            FooterStatusText.Text = "未捕获到文本，可直接在此输入或粘贴需要翻译的内容";
            SourceTextBox.Focus();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    /// <summary>获取光标所在显示器的有效缩放倍率，解决双屏混合 DPI（如 150% + 100%）定位偏移。</summary>
    private (double ScaleX, double ScaleY) GetMonitorDpiScale(System.Drawing.Point physicalPoint)
    {
        try
        {
            IntPtr hMon = MonitorFromPoint(new NativePoint { X = physicalPoint.X, Y = physicalPoint.Y }, MonitorDefaultToNearest);
            if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MdtEffectiveDpi, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
            {
                return (dx / 96.0, dy / 96.0);
            }
        }
        catch { }

        var source = PresentationSource.FromVisual(this);
        return (
            source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0,
            source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0);
    }

    /// <summary>将翻译窗智能定位在鼠标光标附近，同时按目标显示器 DPI 自动夹紧在工作区内。</summary>
    private void PositionNearCursor()
    {
        try
        {
            var pt = WinForms.Cursor.Position;
            var screen = WinForms.Screen.FromPoint(pt);
            var (dpiX, dpiY) = GetMonitorDpiScale(pt);

            // 若当前窗体已有 PresentationSource，则优先用 TransformFromDevice 换算为本窗体 DIP 坐标系，
            // 在系统 DPI 感知与多屏混合缩放下均能对齐屏幕边界
            var source = PresentationSource.FromVisual(this);
            double cursorX, cursorY, workLeft, workTop, workRight, workBottom;
            if (source?.CompositionTarget is not null)
            {
                Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
                System.Windows.Point c = fromDevice.Transform(new System.Windows.Point(pt.X, pt.Y));
                System.Windows.Point tl = fromDevice.Transform(new System.Windows.Point(screen.WorkingArea.Left, screen.WorkingArea.Top));
                System.Windows.Point br = fromDevice.Transform(new System.Windows.Point(screen.WorkingArea.Right, screen.WorkingArea.Bottom));
                cursorX = c.X;
                cursorY = c.Y;
                workLeft = tl.X;
                workTop = tl.Y;
                workRight = br.X;
                workBottom = br.Y;
            }
            else
            {
                cursorX = pt.X / dpiX;
                cursorY = pt.Y / dpiY;
                workLeft = screen.WorkingArea.Left / dpiX;
                workTop = screen.WorkingArea.Top / dpiY;
                workRight = screen.WorkingArea.Right / dpiX;
                workBottom = screen.WorkingArea.Bottom / dpiY;
            }

            double winW = ActualWidth > 100 ? ActualWidth : Width;
            double winH = ActualHeight > 100 ? ActualHeight : Height;
            double desiredLeft = cursorX + 18;
            double desiredTop = cursorY + 18;

            if (desiredLeft + winW > workRight) desiredLeft = cursorX - winW - 14;
            if (desiredTop + winH > workBottom) desiredTop = workBottom - winH - 12;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Clamp(desiredLeft, workLeft + 8, Math.Max(workLeft + 8, workRight - winW - 8));
            Top = Math.Clamp(desiredTop, workTop + 8, Math.Max(workTop + 8, workBottom - winH - 8));
        }
        catch { }
    }

    private async Task ExecuteTranslateAsync(string inputText)
    {
        string text = inputText.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ResultsPanel.Children.Clear();
            return;
        }

        _translateCts?.Cancel();
        _translateCts?.Dispose();
        _translateCts = new CancellationTokenSource();
        CancellationToken ct = _translateCts.Token;

        TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();
        cfg.CsDomainMode = CsModeToggle.IsChecked == true;
        cfg.NormalizeLineBreaks = MergeLinesToggle.IsChecked == true;

        string sourceLang = (SourceLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "auto";
        string selectedTarget = (TargetLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "zh-CN";
        string effectiveTarget = CsTextPreprocessor.ResolveEffectiveTargetLanguage(text, sourceLang, selectedTarget);

        ResultsPanel.Children.Clear();

        // 1. 计算机专业模式：若命中内置高频 CS 术语，先在顶部展示精简术语提示卡
        if (cfg.CsDomainMode)
        {
            List<(string Term, string Explanation)> csTerms = CsTextPreprocessor.FindCsTerms(text);
            if (csTerms.Count > 0)
            {
                ResultsPanel.Children.Add(BuildCsGlossaryCard(csTerms));
            }
        }

        // 2. 构建多引擎并行卡片（Pot 风格）
        List<(string EngineId, string EngineName)> engines = TranslationService.GetActiveEngines(cfg, text);
        var cardMap = new Dictionary<string, EngineCardUi>();
        foreach (var (engineId, engineName) in engines)
        {
            (Border card, EngineCardUi ui) = BuildEngineCard(engineId, engineName);
            cardMap[engineId] = ui;
            ResultsPanel.Children.Add(card);
        }

        string targetLabel = TranslatorSettings.SupportedTargetLanguages
            .FirstOrDefault(l => string.Equals(l.Code, effectiveTarget, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? effectiveTarget;

        FooterStatusText.Text = $"正在通过 {engines.Count} 个引擎并发翻译为「{targetLabel}」...";
        TranslateBtn.IsEnabled = false;

        int successCount = 0;
        var tasks = engines.Select(async engine =>
        {
            EngineCardUi ui = cardMap[engine.EngineId];
            try
            {
                TranslationEngineResult res = await _translationService.TranslateWithEngineAsync(
                    engine.EngineId,
                    engine.EngineName,
                    text,
                    sourceLang,
                    effectiveTarget,
                    cfg,
                    onStreamUpdate: partial =>
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            ui.LatestText = partial;
                            ui.BodyBox.Text = partial;
                            ui.BodyBox.SetResourceReference(WpfControl.ForegroundProperty, "TextPrimaryBrush");
                            ui.StatusText.Text = "流式生成中...";
                        });
                    },
                    ct: ct);

                if (ct.IsCancellationRequested) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (res.Success)
                    {
                        Interlocked.Increment(ref successCount);
                        ui.LatestText = res.Text;
                        ui.BodyBox.Text = res.Text;
                        ui.BodyBox.SetResourceReference(WpfControl.ForegroundProperty, "TextPrimaryBrush");
                        ui.StatusText.Text = $"{res.ElapsedMs} ms";
                        ui.CopyBtn.IsEnabled = !string.IsNullOrWhiteSpace(res.Text);

                        if (!string.IsNullOrWhiteSpace(res.Phonetic))
                        {
                            ui.PhoneticText.Text = res.Phonetic;
                            ui.PhoneticText.Visibility = Visibility.Visible;
                        }
                    }
                    else
                    {
                        ui.LatestText = string.Empty;
                        ui.BodyBox.Text = $"⚠️ {res.ErrorMessage}";
                        ui.BodyBox.SetResourceReference(WpfControl.ForegroundProperty, "TextMutedBrush");
                        ui.StatusText.Text = "失败";
                        ui.CopyBtn.IsEnabled = false;
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // 被新翻译请求取消，静默退出
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
            if (!ct.IsCancellationRequested)
            {
                FooterStatusText.Text = $"翻译完成（{successCount}/{engines.Count} 个引擎成功 · 目标语言：{targetLabel}）";
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                TranslateBtn.IsEnabled = true;
            }
        }
    }

    private Border BuildCsGlossaryCard(List<(string Term, string Explanation)> terms)
    {
        var panel = new StackPanel();
        var titleBlock = new TextBlock
        {
            Text = "💻 计算机专业术语速览",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 5),
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        panel.Children.Add(titleBlock);

        foreach (var (term, explanation) in terms)
        {
            var termBlock = new TextBlock
            {
                Text = $"• {term}：{explanation}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 1, 0, 2),
            };
            termBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            panel.Children.Add(termBlock);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = panel,
        };
        border.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
        return border;
    }

    private (Border Card, EngineCardUi Ui) BuildEngineCard(string engineId, string engineName)
    {
        var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(GetEngineAccentHex(engineId))),
        };
        titleStack.Children.Add(dot);
        var titleLabel = new TextBlock
        {
            Text = engineName,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleStack.Children.Add(titleLabel);
        Grid.SetColumn(titleStack, 0);

        var statusText = new TextBlock
        {
            Text = "翻译中...",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Grid.SetColumn(statusText, 1);

        var copyBtn = new System.Windows.Controls.Button
        {
            Content = "复制",
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            IsEnabled = false,
        };
        copyBtn.SetResourceReference(StyleProperty, "FluentButton");
        Grid.SetColumn(copyBtn, 2);

        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(statusText);
        headerGrid.Children.Add(copyBtn);

        var phoneticText = new TextBlock
        {
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 4),
            TextWrapping = TextWrapping.Wrap,
        };
        phoneticText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var bodyBox = new WpfTextBox
        {
            Text = "正在请求翻译引擎...",
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(0),
        };
        bodyBox.SetResourceReference(WpfControl.ForegroundProperty, "TextMutedBrush");
        bodyBox.SetResourceReference(System.Windows.Controls.Primitives.TextBoxBase.CaretBrushProperty, "TextPrimaryBrush");

        var ui = new EngineCardUi
        {
            EngineId = engineId,
            StatusText = statusText,
            PhoneticText = phoneticText,
            BodyBox = bodyBox,
            CopyBtn = copyBtn,
        };

        copyBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(ui.LatestText)) return;
            try
            {
                WinClipboard.SetText(ui.LatestText);
                copyBtn.Content = "已复制 ✓";
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    copyBtn.Content = "复制";
                };
                timer.Start();
            }
            catch { }
        };

        var contentStack = new StackPanel();
        contentStack.Children.Add(headerGrid);
        contentStack.Children.Add(phoneticText);
        contentStack.Children.Add(bodyBox);

        var card = new Border
        {
            Style = (Style)FindResource("SurfaceCard"),
            Padding = new Thickness(12, 9, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = contentStack,
        };

        return (card, ui);
    }

    private static string GetEngineAccentHex(string engineId) => engineId switch
    {
        "openai" => "#7C3AED",
        "bing" => "#0284C7",
        "bing_dict" => "#0D9488",
        "google" => "#2563EB",
        "deepl" => "#0F766E",
        _ => "#2563EB",
    };

    #region UI 事件处理

    private void SourceTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string text = SourceTextBox.Text ?? string.Empty;
        SourceMetaText.Text = text.Length == 0
            ? "Ctrl+Enter 翻译 · Esc 隐藏"
            : $"{text.Length} 字符 · Ctrl+Enter 翻译 · Esc 隐藏";

        // CS 专业模式：检测是否为驼峰/下划线代码标识符，提供一键拆词翻译提示
        if (CsModeToggle.IsChecked == true)
        {
            _lastSplitIdentifier = CsTextPreprocessor.TrySplitCodeIdentifier(text);
            if (!string.IsNullOrEmpty(_lastSplitIdentifier))
            {
                IdentifierHintText.Text = $"代码标识符拆词：{_lastSplitIdentifier}";
                IdentifierHintBar.Visibility = Visibility.Visible;
                return;
            }
        }

        _lastSplitIdentifier = null;
        IdentifierHintBar.Visibility = Visibility.Collapsed;
    }

    private void ApplySplitIdentifier_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSplitIdentifier)) return;
        SourceTextBox.Text = _lastSplitIdentifier;
        _ = ExecuteTranslateAsync(_lastSplitIdentifier);
    }

    private void SourceTextBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            Translate_Click(sender, e);
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Hide();
        }
    }

    private void Translate_Click(object sender, RoutedEventArgs e)
    {
        string raw = SourceTextBox.Text ?? string.Empty;
        string processed = CsTextPreprocessor.NormalizeText(raw, MergeLinesToggle.IsChecked == true);
        if (!string.Equals(raw, processed, StringComparison.Ordinal))
        {
            SourceTextBox.Text = processed;
        }
        _ = ExecuteTranslateAsync(processed);
    }

    private void CopySource_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(SourceTextBox.Text))
        {
            try
            {
                WinClipboard.SetText(SourceTextBox.Text);
                FooterStatusText.Text = "已复制原文到剪贴板";
            }
            catch { }
        }
    }

    private void ClearSource_Click(object sender, RoutedEventArgs e)
    {
        _translateCts?.Cancel();
        SourceTextBox.Clear();
        ResultsPanel.Children.Clear();
        FooterStatusText.Text = "已清空";
        SourceTextBox.Focus();
    }

    private void LangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        string src = (SourceLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "auto";
        string dst = (TargetLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "zh-CN";

        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            s.Translator.DefaultSourceLang = src;
            s.Translator.DefaultTargetLang = dst;
        });

        if (!string.IsNullOrWhiteSpace(SourceTextBox.Text))
        {
            _ = ExecuteTranslateAsync(SourceTextBox.Text);
        }
    }

    private void SwapLang_Click(object sender, RoutedEventArgs e)
    {
        string src = (SourceLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "auto";
        string dst = (TargetLangCombo.SelectedItem as TranslateLanguageOption)?.Code ?? "zh-CN";

        _initializing = true;
        if (string.Equals(src, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string nextDst = dst.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "en" : "zh-CN";
            SelectLangByCode(TargetLangCombo, nextDst, 0);
        }
        else
        {
            SelectLangByCode(SourceLangCombo, dst, 0);
            SelectLangByCode(TargetLangCombo, src, 0);
        }
        _initializing = false;

        LangCombo_SelectionChanged(sender, null!);
    }

    private void CsModeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = CsModeToggle.IsChecked == true;
        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            s.Translator.CsDomainMode = enabled;
        });
        SourceTextBox_TextChanged(sender, null!);
        if (!string.IsNullOrWhiteSpace(SourceTextBox.Text))
        {
            _ = ExecuteTranslateAsync(SourceTextBox.Text);
        }
    }

    private void MergeLinesToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = MergeLinesToggle.IsChecked == true;
        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            s.Translator.NormalizeLineBreaks = enabled;
        });
    }

    private void PinToggle_Click(object sender, RoutedEventArgs e)
    {
        bool pin = PinToggle.IsChecked == true;
        Topmost = pin;
        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            s.Translator.AlwaysOnTop = pin;
        });
    }

    private void OcrButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        OcrRequested?.Invoke();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsRequested?.Invoke();
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _translateCts?.Cancel();
            Hide();
        }
    }

    #endregion
}
