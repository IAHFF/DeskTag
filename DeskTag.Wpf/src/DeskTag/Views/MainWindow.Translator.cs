using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeskTag.Models;
using DeskTag.Services;
using WpfMessageBox = System.Windows.MessageBox;

namespace DeskTag.Views;

/// <summary>
/// MainWindow 翻译模块分部：管理 Pot 风格翻译窗、划词抓取、截图 OCR 翻译、
/// 3 组翻译全局快捷键以及设置页的翻译引擎与 AI 大模型配置。
/// </summary>
public partial class MainWindow
{
    private sealed record OcrLanguageOption(string Tag, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private bool _ocrInProgress;

    #region 翻译触发入口（划词 / 输入 / 截图 OCR / 文件名与预览）

    /// <summary>打开独立输入翻译窗。</summary>
    private void OpenTranslateInput(string? initialText = null)
    {
        _translateWindow.OpenForInput(initialText);
    }

    /// <summary>打开翻译窗并直接翻译指定文本（用于预览窗、右键文件名翻译等）。</summary>
    private void TranslateDirectText(string text, string? sourceTag = null)
    {
        _translateWindow.SetSourceAndTranslate(text, nearCursor: false, sourceTag: sourceTag);
    }

    /// <summary>全局划词翻译热键回调：无感抓取前台选中文本并在光标旁弹出翻译窗。</summary>
    private async void TriggerSelectionTranslateAsync()
    {
        try
        {
            string selected = await SelectionCaptureService.CaptureSelectedTextAsync();
            _translateWindow.SetSourceAndTranslate(
                selected,
                nearCursor: true,
                sourceTag: string.IsNullOrWhiteSpace(selected)
                    ? "未检测到选中文本，可直接输入或粘贴翻译"
                    : "来源：全局划词翻译");
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("TriggerSelectionTranslateAsync", ex);
            StatusBarText.Text = $"划词翻译触发异常：{ex.Message}";
        }
    }

    /// <summary>截图 OCR 翻译入口：拉起全屏选区 → Windows 原生 OCR → 弹出翻译窗。</summary>
    private async void TriggerOcrTranslateAsync()
    {
        if (_ocrInProgress) return;
        _ocrInProgress = true;
        try
        {
            // 留出 80ms 让触发热键/菜单彻底收起，避免截进菜单阴影
            await Task.Delay(80);

            var overlay = new ScreenCaptureOverlay();
            bool? ok = overlay.ShowDialog();
            if (ok != true || overlay.CapturedBitmap is null)
            {
                return;
            }

            using Bitmap captured = overlay.CapturedBitmap;
            TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();
            StatusBarText.Text = "正在通过 Windows 原生 OCR 识别截图文字...";

            var (ocrOk, text, error) = await WindowsOcrService.RecognizeBitmapAsync(captured, cfg.OcrLanguage);
            if (!ocrOk)
            {
                StatusBarText.Text = error ?? "OCR 识别失败";
                WpfMessageBox.Show(this, error ?? "OCR 识别失败", "截图 OCR 翻译", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                StatusBarText.Text = "截图区域内未识别到文字";
                _translateWindow.SetSourceAndTranslate(string.Empty, nearCursor: true, sourceTag: "OCR 未识别到文字，请重新框选更清晰的区域");
                return;
            }

            StatusBarText.Text = $"OCR 识别成功（{text.Length} 字符），正在翻译...";
            _translateWindow.SetSourceAndTranslate(text, nearCursor: true, sourceTag: "来源：截图 Windows 原生 OCR");
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("TriggerOcrTranslateAsync", ex);
            StatusBarText.Text = $"截图 OCR 异常：{ex.Message}";
        }
        finally
        {
            _ocrInProgress = false;
        }
    }

    private void OpenTranslatorSidebar_Click(object sender, RoutedEventArgs e)
    {
        OpenTranslateInput();
    }

    private void NavigateToTranslatorSettings()
    {
        ShowAndActivate();
        MainTabs.SelectedItem = SettingsTabItem;
        TranslatorSettingsCard.BringIntoView();
    }

    #endregion

    #region 翻译热键注册

    private void ApplyTranslatorHotkeys(bool showWarningOnFail = false)
    {
        TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();
        if (!cfg.Enabled)
        {
            _hotkeyService.Unregister(GlobalHotkeyService.SelectionTranslateHotkeyId);
            _hotkeyService.Unregister(GlobalHotkeyService.InputTranslateHotkeyId);
            _hotkeyService.Unregister(GlobalHotkeyService.OcrTranslateHotkeyId);
            return;
        }

        var failed = new List<string>();

        if (!_hotkeyService.Register(
            this,
            GlobalHotkeyService.SelectionTranslateHotkeyId,
            cfg.SelectionHotkeyModifiers,
            cfg.SelectionHotkeyVirtualKey,
            () => Dispatcher.BeginInvoke(TriggerSelectionTranslateAsync)))
        {
            failed.Add($"划词翻译 ({cfg.SelectionHotkeyDisplay})");
        }

        if (!_hotkeyService.Register(
            this,
            GlobalHotkeyService.InputTranslateHotkeyId,
            cfg.InputHotkeyModifiers,
            cfg.InputHotkeyVirtualKey,
            () => Dispatcher.BeginInvoke(() => OpenTranslateInput())))
        {
            failed.Add($"输入翻译 ({cfg.InputHotkeyDisplay})");
        }

        if (!_hotkeyService.Register(
            this,
            GlobalHotkeyService.OcrTranslateHotkeyId,
            cfg.OcrHotkeyModifiers,
            cfg.OcrHotkeyVirtualKey,
            () => Dispatcher.BeginInvoke(TriggerOcrTranslateAsync)))
        {
            failed.Add($"截图 OCR ({cfg.OcrHotkeyDisplay})");
        }

        if (failed.Count > 0 && showWarningOnFail)
        {
            WpfMessageBox.Show(
                this,
                $"以下翻译快捷键注册失败（可能被其他软件占用）：\n{string.Join("\n", failed)}\n\n可在「设置 → Pot 风格翻译」中点击输入框重新录制。",
                "翻译快捷键提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    #endregion

    #region 设置页 UI 加载与保存

    private void LoadTranslatorSettingsUi(TranslatorSettings? cfg)
    {
        cfg ??= new TranslatorSettings();
        TranslatorEnabledCheck.IsChecked = cfg.Enabled;
        SelHotkeyBox.Text = string.IsNullOrWhiteSpace(cfg.SelectionHotkeyDisplay) ? "Alt + D" : cfg.SelectionHotkeyDisplay;
        InputHotkeyBox.Text = string.IsNullOrWhiteSpace(cfg.InputHotkeyDisplay) ? "Alt + W" : cfg.InputHotkeyDisplay;
        OcrHotkeyBox.Text = string.IsNullOrWhiteSpace(cfg.OcrHotkeyDisplay) ? "Alt + S" : cfg.OcrHotkeyDisplay;

        CsDomainModeCheck.IsChecked = cfg.CsDomainMode;
        NormalizeBreaksCheck.IsChecked = cfg.NormalizeLineBreaks;

        List<OcrLanguageOption> ocrOptions = WindowsOcrService.GetAvailableOcrLanguages()
            .Select(x => new OcrLanguageOption(x.Tag, x.DisplayName))
            .ToList();
        OcrLangCombo.ItemsSource = ocrOptions;
        string savedOcrLang = string.IsNullOrWhiteSpace(cfg.OcrLanguage) ? "auto" : cfg.OcrLanguage;
        int ocrIdx = ocrOptions.FindIndex(o => string.Equals(o.Tag, savedOcrLang, StringComparison.OrdinalIgnoreCase));
        OcrLangCombo.SelectedIndex = ocrIdx >= 0 ? ocrIdx : 0;

        EngineBingCheck.IsChecked = cfg.EnableBing;
        EngineBingDictCheck.IsChecked = cfg.EnableBingDict;
        EngineGoogleCheck.IsChecked = cfg.EnableGoogle;
        GoogleUrlBox.Text = string.IsNullOrWhiteSpace(cfg.GoogleCustomUrl) ? "https://translate.google.com" : cfg.GoogleCustomUrl;
        EngineDeepLCheck.IsChecked = cfg.EnableDeepL;
        DeepLXUrlBox.Text = cfg.DeepLXCustomUrl ?? string.Empty;

        EngineOpenAiCheck.IsChecked = cfg.EnableOpenAi;
        OpenAiBaseUrlBox.Text = string.IsNullOrWhiteSpace(cfg.OpenAiBaseUrl) ? "https://api.deepseek.com" : cfg.OpenAiBaseUrl;
        OpenAiApiKeyBox.Password = cfg.OpenAiApiKey ?? string.Empty;
        OpenAiModelBox.Text = string.IsNullOrWhiteSpace(cfg.OpenAiModel) ? "deepseek-chat" : cfg.OpenAiModel;
        OpenAiStreamCheck.IsChecked = cfg.OpenAiStream;
    }

    private void SaveTranslatorSettingsFromUi(bool reapplyHotkeys = false)
    {
        if (_loadingSettings) return;

        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            TranslatorSettings t = s.Translator;
            t.Enabled = TranslatorEnabledCheck.IsChecked == true;
            t.CsDomainMode = CsDomainModeCheck.IsChecked == true;
            t.NormalizeLineBreaks = NormalizeBreaksCheck.IsChecked == true;
            t.OcrLanguage = (OcrLangCombo.SelectedItem as OcrLanguageOption)?.Tag ?? "auto";

            t.EnableBing = EngineBingCheck.IsChecked == true;
            t.EnableBingDict = EngineBingDictCheck.IsChecked == true;
            t.EnableGoogle = EngineGoogleCheck.IsChecked == true;
            t.GoogleCustomUrl = string.IsNullOrWhiteSpace(GoogleUrlBox.Text) ? "https://translate.google.com" : GoogleUrlBox.Text.Trim();
            t.EnableDeepL = EngineDeepLCheck.IsChecked == true;
            t.DeepLXCustomUrl = DeepLXUrlBox.Text.Trim();

            t.EnableOpenAi = EngineOpenAiCheck.IsChecked == true;
            t.OpenAiBaseUrl = OpenAiBaseUrlBox.Text.Trim();
            t.OpenAiApiKey = OpenAiApiKeyBox.Password.Trim();
            t.OpenAiModel = OpenAiModelBox.Text.Trim();
            t.OpenAiStream = OpenAiStreamCheck.IsChecked == true;
        });

        _translateWindow.SyncFromSettings();
        if (reapplyHotkeys)
        {
            ApplyTranslatorHotkeys(showWarningOnFail: TranslatorEnabledCheck.IsChecked == true);
        }
    }

    private void TranslatorEnabledCheck_Click(object sender, RoutedEventArgs e)
    {
        SaveTranslatorSettingsFromUi(reapplyHotkeys: true);
        StatusBarText.Text = TranslatorEnabledCheck.IsChecked == true ? "已启用内置翻译全局快捷键" : "已关闭内置翻译全局快捷键";
    }

    private void TranslatorOption_Changed(object sender, RoutedEventArgs e)
    {
        SaveTranslatorSettingsFromUi();
    }

    private void OcrLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettings) return;
        SaveTranslatorSettingsFromUi();
        if (OcrLangCombo.SelectedItem is OcrLanguageOption opt)
        {
            StatusBarText.Text = $"已切换截图 OCR 识别语言：{opt.DisplayName}";
        }
    }

    private void SaveTranslatorConfigBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveTranslatorSettingsFromUi(reapplyHotkeys: true);
        StatusBarText.Text = "已保存翻译引擎与大模型配置";
        TranslatorTestStatusText.Text = "✅ 配置已保存";
    }

    private void SelHotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (GlobalHotkeyService.TryParseHotkey(Keyboard.Modifiers, key, out uint mods, out uint vk, out string display))
        {
            e.Handled = true;
            string? conflict = GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.SelectionTranslateHotkeyId, mods, vk, _store.Load());
            if (conflict is not null)
            {
                WpfMessageBox.Show(this, $"快捷键 {display} 已被「{conflict}」占用，请换用其他组合键。", "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            SelHotkeyBox.Text = display;
            _store.Update(s =>
            {
                s.Translator ??= new TranslatorSettings();
                s.Translator.SelectionHotkeyModifiers = mods;
                s.Translator.SelectionHotkeyVirtualKey = vk;
                s.Translator.SelectionHotkeyDisplay = display;
            });
            ApplyTranslatorHotkeys(showWarningOnFail: true);
        }
    }

    private void InputHotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (GlobalHotkeyService.TryParseHotkey(Keyboard.Modifiers, key, out uint mods, out uint vk, out string display))
        {
            e.Handled = true;
            string? conflict = GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.InputTranslateHotkeyId, mods, vk, _store.Load());
            if (conflict is not null)
            {
                WpfMessageBox.Show(this, $"快捷键 {display} 已被「{conflict}」占用，请换用其他组合键。", "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            InputHotkeyBox.Text = display;
            _store.Update(s =>
            {
                s.Translator ??= new TranslatorSettings();
                s.Translator.InputHotkeyModifiers = mods;
                s.Translator.InputHotkeyVirtualKey = vk;
                s.Translator.InputHotkeyDisplay = display;
            });
            ApplyTranslatorHotkeys(showWarningOnFail: true);
        }
    }

    private void OcrHotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (GlobalHotkeyService.TryParseHotkey(Keyboard.Modifiers, key, out uint mods, out uint vk, out string display))
        {
            e.Handled = true;
            string? conflict = GlobalHotkeyService.FindInternalConflict(GlobalHotkeyService.OcrTranslateHotkeyId, mods, vk, _store.Load());
            if (conflict is not null)
            {
                WpfMessageBox.Show(this, $"快捷键 {display} 已被「{conflict}」占用，请换用其他组合键。", "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            OcrHotkeyBox.Text = display;
            _store.Update(s =>
            {
                s.Translator ??= new TranslatorSettings();
                s.Translator.OcrHotkeyModifiers = mods;
                s.Translator.OcrHotkeyVirtualKey = vk;
                s.Translator.OcrHotkeyDisplay = display;
            });
            ApplyTranslatorHotkeys(showWarningOnFail: true);
        }
    }

    private void ResetTranslatorHotkeys_Click(object sender, RoutedEventArgs e)
    {
        SelHotkeyBox.Text = "Alt + D";
        InputHotkeyBox.Text = "Alt + W";
        OcrHotkeyBox.Text = "Alt + S";
        _store.Update(s =>
        {
            s.Translator ??= new TranslatorSettings();
            s.Translator.SelectionHotkeyModifiers = GlobalHotkeyService.ModAlt;
            s.Translator.SelectionHotkeyVirtualKey = 0x44;
            s.Translator.SelectionHotkeyDisplay = "Alt + D";

            s.Translator.InputHotkeyModifiers = GlobalHotkeyService.ModAlt;
            s.Translator.InputHotkeyVirtualKey = 0x57;
            s.Translator.InputHotkeyDisplay = "Alt + W";

            s.Translator.OcrHotkeyModifiers = GlobalHotkeyService.ModAlt;
            s.Translator.OcrHotkeyVirtualKey = 0x53;
            s.Translator.OcrHotkeyDisplay = "Alt + S";
        });
        ApplyTranslatorHotkeys(showWarningOnFail: true);
        StatusBarText.Text = "已恢复默认翻译快捷键（Alt+D / Alt+W / Alt+S）";
    }

    private void AiPresetDeepSeek_Click(object sender, RoutedEventArgs e)
    {
        OpenAiBaseUrlBox.Text = "https://api.deepseek.com";
        OpenAiModelBox.Text = "deepseek-chat";
        EngineOpenAiCheck.IsChecked = true;
        SaveTranslatorSettingsFromUi();
        TranslatorTestStatusText.Text = "已填入 DeepSeek 预设，请粘贴 API Key 后点击「测试 AI 连通性」";
    }

    private void AiPresetSiliconFlow_Click(object sender, RoutedEventArgs e)
    {
        OpenAiBaseUrlBox.Text = "https://api.siliconflow.cn/v1";
        OpenAiModelBox.Text = "Qwen/Qwen2.5-7B-Instruct";
        EngineOpenAiCheck.IsChecked = true;
        SaveTranslatorSettingsFromUi();
        TranslatorTestStatusText.Text = "已填入硅基流动预设，请粘贴 API Key 后点击「测试 AI 连通性」";
    }

    private void AiPresetOllama_Click(object sender, RoutedEventArgs e)
    {
        OpenAiBaseUrlBox.Text = "http://127.0.0.1:11434/v1";
        OpenAiModelBox.Text = "qwen2.5:7b";
        EngineOpenAiCheck.IsChecked = true;
        SaveTranslatorSettingsFromUi();
        TranslatorTestStatusText.Text = "已填入本地 Ollama 预设（无需 API Key）";
    }

    private async void TestAiTranslator_Click(object sender, RoutedEventArgs e)
    {
        SaveTranslatorSettingsFromUi();
        TranslatorSettings cfg = _store.Load().Translator ?? new TranslatorSettings();
        if (string.IsNullOrWhiteSpace(cfg.OpenAiBaseUrl) || string.IsNullOrWhiteSpace(cfg.OpenAiModel))
        {
            TranslatorTestStatusText.Text = "⚠️ 请先填写 Base URL 和模型名称";
            return;
        }

        TestAiBtn.IsEnabled = false;
        TranslatorTestStatusText.Text = "正在测试 AI 翻译接口连通性...";
        try
        {
            var svc = new TranslationService();
            TranslationEngineResult res = await svc.TranslateWithEngineAsync(
                "openai",
                "AI 测试",
                "Deadlock occurs when two threads wait for each other's mutex.",
                "en",
                "zh-CN",
                cfg);

            TranslatorTestStatusText.Text = res.Success
                ? $"✅ 连接成功（{res.ElapsedMs} ms）：{res.Text}"
                : $"❌ 连接失败：{res.ErrorMessage}";
        }
        finally
        {
            TestAiBtn.IsEnabled = true;
        }
    }

    private void LaunchTranslateNow_Click(object sender, RoutedEventArgs e)
    {
        SaveTranslatorSettingsFromUi();
        OpenTranslateInput();
    }

    #endregion
}
