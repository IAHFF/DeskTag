using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DeskTag.Services;

/// <summary>
/// Win32 全局热键管理器：支持同时注册多组自定义修饰键 + 按键组合
/// （全局快速检索、划词翻译、输入翻译、截图 OCR 翻译）。
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    public const int SearchHotkeyId = 0xD7A0;
    public const int SelectionTranslateHotkeyId = 0xD7A1;
    public const int InputTranslateHotkeyId = 0xD7A2;
    public const int OcrTranslateHotkeyId = 0xD7A3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private readonly Dictionary<int, Action> _callbacks = new();

    public bool IsRegistered => _callbacks.Count > 0;

    public bool IsHotkeyRegistered(int hotkeyId) => _callbacks.ContainsKey(hotkeyId);

    /// <summary>兼容旧版单热键注册接口（默认绑定到全局快速检索热键 ID）。</summary>
    public bool Register(Window hostWindow, uint modifiers, uint virtualKey, Action onTriggered)
        => Register(hostWindow, SearchHotkeyId, modifiers, virtualKey, onTriggered);

    /// <summary>注册指定 ID 的全局热键。</summary>
    public bool Register(Window hostWindow, int hotkeyId, uint modifiers, uint virtualKey, Action onTriggered)
    {
        EnsureHook(hostWindow);
        Unregister(hotkeyId);

        if (modifiers == 0 || virtualKey == 0)
        {
            return false;
        }

        if (RegisterHotKey(_hwnd, hotkeyId, modifiers | ModNoRepeat, virtualKey))
        {
            _callbacks[hotkeyId] = onTriggered;
            return true;
        }

        return false;
    }

    /// <summary>注销指定 ID 的全局热键。</summary>
    public void Unregister(int hotkeyId)
    {
        if (_callbacks.Remove(hotkeyId) && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, hotkeyId);
        }
    }

    /// <summary>注销全部已注册的全局热键。</summary>
    public void Unregister()
    {
        if (_hwnd != IntPtr.Zero)
        {
            foreach (int id in _callbacks.Keys.ToList())
            {
                UnregisterHotKey(_hwnd, id);
            }
        }
        _callbacks.Clear();
    }

    private void EnsureHook(Window hostWindow)
    {
        if (_hwnd == IntPtr.Zero)
        {
            _hwnd = new WindowInteropHelper(hostWindow).EnsureHandle();
        }
        if (_source is null && _hwnd != IntPtr.Zero)
        {
            _source = HwndSource.FromHwnd(_hwnd);
            _source?.AddHook(WndProc);
        }
    }

    /// <summary>将 WPF 按键事件转换为 Win32 修饰键位掩码、虚拟键码及可读展示文案。</summary>
    public static bool TryParseHotkey(ModifierKeys wpfModifiers, Key wpfKey, out uint winModifiers, out uint vk, out string display)
    {
        winModifiers = 0;
        vk = 0;
        display = string.Empty;

        // 过滤单独按下的修饰键
        Key actualKey = wpfKey == Key.System ? Key.None : wpfKey;
        if (actualKey is Key.None or Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return false;
        }

        var parts = new List<string>();
        if (wpfModifiers.HasFlag(ModifierKeys.Control)) { winModifiers |= ModControl; parts.Add("Ctrl"); }
        if (wpfModifiers.HasFlag(ModifierKeys.Alt)) { winModifiers |= ModAlt; parts.Add("Alt"); }
        if (wpfModifiers.HasFlag(ModifierKeys.Shift)) { winModifiers |= ModShift; parts.Add("Shift"); }

        if (winModifiers == 0)
        {
            return false;
        }

        int virtualKey = KeyInterop.VirtualKeyFromKey(actualKey);
        if (virtualKey <= 0) return false;

        vk = (uint)virtualKey;
        string keyLabel = actualKey == Key.Space ? "Space" : actualKey.ToString();
        if (keyLabel.Length == 2 && keyLabel[0] == 'D' && char.IsDigit(keyLabel[1]))
        {
            keyLabel = keyLabel[1].ToString();
        }
        parts.Add(keyLabel);
        display = string.Join(" + ", parts);
        return true;
    }

    /// <summary>
    /// 校验目标热键是否与 DeskTag 内部其他已配置的全局热键冲突（返回冲突项名称，无冲突返回 null）。
    /// </summary>
    public static string? FindInternalConflict(
        int targetHotkeyId,
        uint modifiers,
        uint virtualKey,
        DeskTag.Models.AppDataState state)
    {
        if (modifiers == 0 || virtualKey == 0) return null;

        DeskTag.Models.TranslatorSettings tr = state.Translator ?? new DeskTag.Models.TranslatorSettings();
        var entries = new (int Id, string Name, uint Mods, uint Vk)[]
        {
            (SearchHotkeyId, "全局文件检索", state.GlobalHotkeyModifiers, state.GlobalHotkeyVirtualKey),
            (SelectionTranslateHotkeyId, "划词翻译", tr.SelectionHotkeyModifiers, tr.SelectionHotkeyVirtualKey),
            (InputTranslateHotkeyId, "输入翻译", tr.InputHotkeyModifiers, tr.InputHotkeyVirtualKey),
            (OcrTranslateHotkeyId, "截图 OCR 翻译", tr.OcrHotkeyModifiers, tr.OcrHotkeyVirtualKey),
        };

        foreach (var entry in entries)
        {
            if (entry.Id == targetHotkeyId) continue;
            if (entry.Mods == modifiers && entry.Vk == virtualKey)
            {
                return entry.Name;
            }
        }
        return null;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            int id = wParam.ToInt32();
            if (_callbacks.TryGetValue(id, out Action? callback))
            {
                callback.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }
}
