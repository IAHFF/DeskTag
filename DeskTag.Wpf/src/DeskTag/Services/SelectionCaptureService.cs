using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using WinClipboard = System.Windows.Clipboard;

namespace DeskTag.Services;

/// <summary>
/// Windows 全局划词文本捕获服务（参考 pot-desktop 的 Windows 划词方案）：
/// 1. 记录原剪贴板序号与纯文本内容；
/// 2. 释放当前按下的 Alt/Shift/Win 修饰键后，通过 Win32 SendInput 发送 Ctrl+C；
/// 3. 轮询等待目标应用更新剪贴板（支持浏览器/VS Code/PDF/Word/终端等全场景）；
/// 4. 读取选中文本并还原用户原有剪贴板文本，尽量做到无感不污染剪贴板。
/// </summary>
public static class SelectionCaptureService
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;     // Alt
    private const ushort VkShift = 0x10;
    private const ushort VkLWin = 0x5B;
    private const ushort VkRWin = 0x5C;
    private const ushort VkC = 0x43;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeybdInput Ki;
        [FieldOffset(0)] public MouseInput Mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public IntPtr DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private sealed class ClipboardSnapshot
    {
        public string? Text { get; init; }
        public StringCollection? FileDropList { get; init; }
        public BitmapSource? Image { get; init; }
        public bool HasAny => Text is not null || FileDropList is not null || Image is not null;
    }

    private static ClipboardSnapshot CaptureClipboardSnapshot()
    {
        try
        {
            if (WinClipboard.ContainsFileDropList())
            {
                StringCollection files = WinClipboard.GetFileDropList();
                var copy = new StringCollection();
                foreach (string? f in files)
                {
                    if (f is not null) copy.Add(f);
                }
                if (copy.Count > 0) return new ClipboardSnapshot { FileDropList = copy };
            }

            if (WinClipboard.ContainsImage())
            {
                BitmapSource? img = WinClipboard.GetImage();
                if (img is not null)
                {
                    // 拷贝像素生成独立的 Frozen BitmapSource，防止剪贴板清空后原图像句柄失效
                    var copy = new WriteableBitmap(img);
                    copy.Freeze();
                    return new ClipboardSnapshot { Image = copy };
                }
            }

            if (WinClipboard.ContainsText())
            {
                return new ClipboardSnapshot { Text = WinClipboard.GetText() };
            }
        }
        catch { }

        return new ClipboardSnapshot();
    }

    private static void RestoreClipboardSnapshot(ClipboardSnapshot snapshot, string capturedText)
    {
        if (!snapshot.HasAny) return;
        // 若原剪贴板就是同样一段纯文本，则无需重复写入
        if (snapshot.Text is not null && string.Equals(snapshot.Text, capturedText, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (snapshot.FileDropList is not null)
            {
                WinClipboard.SetFileDropList(snapshot.FileDropList);
            }
            else if (snapshot.Image is not null)
            {
                WinClipboard.SetImage(snapshot.Image);
            }
            else if (snapshot.Text is not null)
            {
                WinClipboard.SetText(snapshot.Text);
            }
        }
        catch { }
    }

    /// <summary>异步捕获当前前台窗口中用户选中的文本；若未选中任何文本则返回空字符串。</summary>
    public static async Task<string> CaptureSelectedTextAsync()
    {
        // 备份原剪贴板内容（完整支持纯文本、文件列表与截图图片，尽量无感还原）
        ClipboardSnapshot snapshot = CaptureClipboardSnapshot();

        uint seqBefore = GetClipboardSequenceNumber();

        // 稍微等待用户松开热键中的修饰键（如 Alt+D），再主动发送修饰键抬起 + Ctrl+C
        await Task.Delay(55);
        SendCtrlC();

        // 轮询最多 320ms 等待目标应用写入剪贴板（Electron/浏览器/PDF 往往需要 40~150ms）
        bool changed = false;
        for (int i = 0; i < 16; i++)
        {
            await Task.Delay(20);
            if (GetClipboardSequenceNumber() != seqBefore)
            {
                changed = true;
                break;
            }
        }

        string captured = string.Empty;
        if (changed)
        {
            // 给剪贴板锁定一点释放缓冲
            for (int retry = 0; retry < 4; retry++)
            {
                try
                {
                    if (WinClipboard.ContainsText())
                    {
                        captured = WinClipboard.GetText();
                    }
                    break;
                }
                catch
                {
                    await Task.Delay(15);
                }
            }

            RestoreClipboardSnapshot(snapshot, captured);
        }

        return captured.Trim();
    }

    private static void SendCtrlC()
    {
        var inputs = new List<Input>(8);

        // 先抬起可能仍处于按下状态的热键修饰键（避免发出 Alt+Ctrl+C 或 Shift+Ctrl+C）
        if ((GetAsyncKeyState(VkMenu) & 0x8000) != 0) inputs.Add(MakeKey(VkMenu, KeyEventFKeyUp));
        if ((GetAsyncKeyState(VkShift) & 0x8000) != 0) inputs.Add(MakeKey(VkShift, KeyEventFKeyUp));
        if ((GetAsyncKeyState(VkLWin) & 0x8000) != 0) inputs.Add(MakeKey(VkLWin, KeyEventFKeyUp));
        if ((GetAsyncKeyState(VkRWin) & 0x8000) != 0) inputs.Add(MakeKey(VkRWin, KeyEventFKeyUp));

        inputs.Add(MakeKey(VkControl, 0));
        inputs.Add(MakeKey(VkC, 0));
        inputs.Add(MakeKey(VkC, KeyEventFKeyUp));
        inputs.Add(MakeKey(VkControl, KeyEventFKeyUp));

        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<Input>());
    }

    private static Input MakeKey(ushort vk, uint flags) => new()
    {
        Type = InputKeyboard,
        U = new InputUnion
        {
            Ki = new KeybdInput
            {
                WVk = vk,
                DwFlags = flags,
            },
        },
    };
}
