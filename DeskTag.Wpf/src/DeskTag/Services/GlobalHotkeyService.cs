using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace DeskTag.Services;

/// <summary>
/// Win32 全局热键管理器：支持用户自定义任意修饰键 + 按键组合（默认 Alt + Q），
/// 在任意软件中随处呼出 DeskTag 全局快速检索框。
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const int HotkeyId = 0xD7A0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _registered;
    private Action? _onTriggered;

    public bool IsRegistered => _registered;

    public bool Register(Window hostWindow, uint modifiers, uint virtualKey, Action onTriggered)
    {
        _onTriggered = onTriggered;
        _hwnd = new WindowInteropHelper(hostWindow).EnsureHandle();
        if (_source is null)
        {
            _source = HwndSource.FromHwnd(_hwnd);
            _source?.AddHook(WndProc);
        }

        Unregister();
        if (modifiers == 0 || virtualKey == 0)
        {
            return false;
        }
        _registered = RegisterHotKey(_hwnd, HotkeyId, modifiers | ModNoRepeat, virtualKey);
        return _registered;
    }

    public void Unregister()
    {
        if (_registered && _hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotkeyId);
            _registered = false;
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

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == HotkeyId)
        {
            _onTriggered?.Invoke();
            handled = true;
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
