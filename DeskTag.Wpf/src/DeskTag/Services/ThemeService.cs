using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DeskTag.Models;
using Microsoft.Win32;
using WpfApp = System.Windows.Application;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;

namespace DeskTag.Services;

/// <summary>
/// 深浅色主题管理服务：动态更新全局画刷资源并同步 Win11 原生沉浸式标题栏颜色。
/// </summary>
public static class ThemeService
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkActive { get; private set; }

    public static event Action<bool>? ThemeChanged;

    private static Func<ThemeMode>? _modeProvider;
    private static bool _listeningSystemTheme;

    /// <summary>开始监听 Windows 系统深浅主题变更，在“跟随系统”模式下实时同步界面。</summary>
    public static void StartFollowingSystemTheme(Func<ThemeMode> modeProvider)
    {
        _modeProvider = modeProvider;
        if (_listeningSystemTheme) return;
        _listeningSystemTheme = true;
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
    }

    public static void StopFollowingSystemTheme()
    {
        if (!_listeningSystemTheme) return;
        _listeningSystemTheme = false;
        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        _modeProvider = null;
    }

    private static void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || _modeProvider is null) return;
        if (_modeProvider() != ThemeMode.System) return;

        bool nowDark = IsWindowsDarkMode();
        if (nowDark == IsDarkActive) return;

        WpfApp.Current?.Dispatcher.BeginInvoke(() => ApplyTheme(ThemeMode.System));
    }

    /// <summary>检测 Windows 系统当前是否处于深色应用主题。</summary>
    public static bool IsWindowsDarkMode()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            object? val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal == 0;
            }
        }
        catch
        {
            // 无法读取注册表时默认浅色
        }
        return false;
    }

    public static bool ResolveDark(ThemeMode mode) => mode switch
    {
        ThemeMode.Dark => true,
        ThemeMode.Light => false,
        _ => IsWindowsDarkMode(),
    };

    /// <summary>将指定主题应用到整个 WPF 应用程序与所有已打开的窗口。</summary>
    public static void ApplyTheme(ThemeMode mode)
    {
        bool dark = ResolveDark(mode);
        IsDarkActive = dark;

        ResourceDictionary? res = WpfApp.Current?.Resources;
        if (res is not null)
        {
            if (dark)
            {
                SetBrush(res, "BgCanvasBrush", "#111827");
                SetBrush(res, "BgSurfaceBrush", "#1E293B");
                SetBrush(res, "BgElevatedBrush", "#263348");
                SetBrush(res, "BgHoverBrush", "#334155");
                SetBrush(res, "BgTrackBrush", "#0F172A");
                SetBrush(res, "BgDropBarBrush", "#F21E293B");
                SetBrush(res, "BorderSubtleBrush", "#334155");
                SetBrush(res, "BorderStrongBrush", "#475569");
                SetBrush(res, "TextPrimaryBrush", "#F8FAFC");
                SetBrush(res, "TextSecondaryBrush", "#CBD5E1");
                SetBrush(res, "TextMutedBrush", "#94A3B8");
                SetBrush(res, "AccentBrush", "#3B82F6");
                SetBrush(res, "AccentHoverBrush", "#2563EB");
                SetBrush(res, "AccentSoftBrush", "#1E3A5F");
                SetBrush(res, "RowAltBrush", "#192334");
                SetBrush(res, "GridLineBrush", "#273549");
                SetBrush(res, "DangerBgBrush", "#3B171B");
                SetBrush(res, "DangerBorderBrush", "#7F1D1D");
                SetBrush(res, "DangerTextBrush", "#FCA5A5");
                SetBrush(res, "WarningBgBrush", "#3A270C");
                SetBrush(res, "WarningBorderBrush", "#92400E");
                SetBrush(res, "WarningTextBrush", "#FCD34D");
                SetBrush(res, "SuccessBgBrush", "#0D3326");
                SetBrush(res, "SuccessTextBrush", "#6EE7B7");
            }
            else
            {
                SetBrush(res, "BgCanvasBrush", "#F5F7FA");
                SetBrush(res, "BgSurfaceBrush", "#FFFFFF");
                SetBrush(res, "BgElevatedBrush", "#F8FAFC");
                SetBrush(res, "BgHoverBrush", "#F1F5F9");
                SetBrush(res, "BgTrackBrush", "#E9EEF5");
                SetBrush(res, "BgDropBarBrush", "#F5F8FAFC");
                SetBrush(res, "BorderSubtleBrush", "#E2E8F0");
                SetBrush(res, "BorderStrongBrush", "#CBD5E1");
                SetBrush(res, "TextPrimaryBrush", "#0F172A");
                SetBrush(res, "TextSecondaryBrush", "#475569");
                SetBrush(res, "TextMutedBrush", "#64748B");
                SetBrush(res, "AccentBrush", "#2563EB");
                SetBrush(res, "AccentHoverBrush", "#1D4ED8");
                SetBrush(res, "AccentSoftBrush", "#DBEAFE");
                SetBrush(res, "RowAltBrush", "#F8FAFC");
                SetBrush(res, "GridLineBrush", "#F1F5F9");
                SetBrush(res, "DangerBgBrush", "#FEF2F2");
                SetBrush(res, "DangerBorderBrush", "#FECACA");
                SetBrush(res, "DangerTextBrush", "#DC2626");
                SetBrush(res, "WarningBgBrush", "#FFFBEB");
                SetBrush(res, "WarningBorderBrush", "#FDE68A");
                SetBrush(res, "WarningTextBrush", "#B45309");
                SetBrush(res, "SuccessBgBrush", "#ECFDF5");
                SetBrush(res, "SuccessTextBrush", "#047857");
            }
        }

        if (WpfApp.Current is not null)
        {
            foreach (Window win in WpfApp.Current.Windows)
            {
                ApplyWindowTitleBarTheme(win, dark);
            }
        }

        ThemeChanged?.Invoke(dark);
    }

    /// <summary>同步设置 Win11 原生窗口标题栏深浅色。</summary>
    public static void ApplyWindowTitleBarTheme(Window window, bool? forceDark = null)
    {
        bool dark = forceDark ?? IsDarkActive;
        void Apply()
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int flag = dark ? 1 : 0;
            try
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref flag, sizeof(int));
            }
            catch
            {
                // 旧版 Windows 10 不支持时安全忽略
            }
        }

        if (window.IsLoaded) Apply();
        else window.SourceInitialized += (_, _) => Apply();
    }

    private static void SetBrush(ResourceDictionary res, string key, string hex)
    {
        var brush = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(hex));
        brush.Freeze();
        res[key] = brush;
    }
}
