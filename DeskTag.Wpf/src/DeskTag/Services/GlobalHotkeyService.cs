using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeskTag.Services;

/// <summary>
/// Win32 全局热键管理器：默认注册 Alt + Q，在任意软件中随处呼出 DeskTag 全局快速检索框。
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkQ = 0x51;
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

    /// <summary>绑定到指定宿主窗口句柄并注册 Alt+Q 全局热键。</summary>
    public bool Register(Window hostWindow, Action onTriggered)
    {
        _onTriggered = onTriggered;
        _hwnd = new WindowInteropHelper(hostWindow).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        Unregister();
        _registered = RegisterHotKey(_hwnd, HotkeyId, ModAlt | ModNoRepeat, VkQ);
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
