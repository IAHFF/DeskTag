using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;
using WpfPoint = System.Windows.Point;

namespace DeskTag.Views;

/// <summary>
/// 全屏截图选区浮层：支持多显示器与高 DPI 精确物理像素映射，
/// 拖选区域松开后返回裁剪好的 Bitmap 供 Windows 原生 OCR 识别。
/// </summary>
public partial class ScreenCaptureOverlay : Window
{
    private readonly Bitmap _fullScreenBitmap;
    private readonly Rectangle _virtualPixelBounds;
    private bool _isDragging;
    private WpfPoint _startDip;

    public Bitmap? CapturedBitmap { get; private set; }

    public ScreenCaptureOverlay()
    {
        InitializeComponent();

        // 1. 先抓取覆盖全部显示器的物理像素屏幕画面
        _virtualPixelBounds = WinForms.SystemInformation.VirtualScreen;
        _fullScreenBitmap = new Bitmap(
            Math.Max(1, _virtualPixelBounds.Width),
            Math.Max(1, _virtualPixelBounds.Height),
            PixelFormat.Format32bppArgb);

        using (Graphics g = Graphics.FromImage(_fullScreenBitmap))
        {
            g.CopyFromScreen(
                _virtualPixelBounds.Left,
                _virtualPixelBounds.Top,
                0,
                0,
                _virtualPixelBounds.Size,
                CopyPixelOperation.SourceCopy);
        }

        // 2. 将窗口覆盖整个 WPF 虚拟桌面区域
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        ScreenImage.Source = ToBitmapSource(_fullScreenBitmap);
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            UpdateMaskRects(new Rect(0, 0, 0, 0), hasSelection: false);
        };
    }

    private static BitmapImage ToBitmapSource(Bitmap bitmap)
    {
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Bmp);
        ms.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelAndClose();
        }
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        CancelAndClose();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragging = true;
        _startDip = e.GetPosition(OverlayCanvas);
        CaptureMouse();
        UpdateMaskRects(new Rect(_startDip, _startDip), hasSelection: true);
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging) return;
        WpfPoint current = e.GetPosition(OverlayCanvas);
        var rect = new Rect(_startDip, current);
        UpdateMaskRects(rect, hasSelection: true);
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();

        WpfPoint end = e.GetPosition(OverlayCanvas);
        var rect = new Rect(_startDip, end);
        if (rect.Width < 8 || rect.Height < 8)
        {
            CancelAndClose();
            return;
        }

        // 将 WPF DIP 坐标精确映射到物理像素坐标
        double scaleX = _fullScreenBitmap.Width / Math.Max(1.0, ActualWidth);
        double scaleY = _fullScreenBitmap.Height / Math.Max(1.0, ActualHeight);

        int px = Math.Clamp((int)Math.Round(rect.X * scaleX), 0, _fullScreenBitmap.Width - 1);
        int py = Math.Clamp((int)Math.Round(rect.Y * scaleY), 0, _fullScreenBitmap.Height - 1);
        int pw = Math.Clamp((int)Math.Round(rect.Width * scaleX), 1, _fullScreenBitmap.Width - px);
        int ph = Math.Clamp((int)Math.Round(rect.Height * scaleY), 1, _fullScreenBitmap.Height - py);

        CapturedBitmap = _fullScreenBitmap.Clone(new Rectangle(px, py, pw, ph), PixelFormat.Format32bppArgb);
        DialogResult = true;
        Close();
    }

    private void UpdateMaskRects(Rect sel, bool hasSelection)
    {
        double totalW = Math.Max(ActualWidth, Width);
        double totalH = Math.Max(ActualHeight, Height);

        if (!hasSelection || sel.Width < 2 || sel.Height < 2)
        {
            Canvas.SetLeft(MaskTop, 0);
            Canvas.SetTop(MaskTop, 0);
            MaskTop.Width = totalW;
            MaskTop.Height = totalH;
            MaskBottom.Width = 0;
            MaskLeft.Width = 0;
            MaskRight.Width = 0;
            SelectionFrame.Visibility = Visibility.Collapsed;
            SizeBadge.Visibility = Visibility.Collapsed;
            return;
        }

        // 上遮罩
        Canvas.SetLeft(MaskTop, 0);
        Canvas.SetTop(MaskTop, 0);
        MaskTop.Width = totalW;
        MaskTop.Height = Math.Max(0, sel.Top);

        // 下遮罩
        Canvas.SetLeft(MaskBottom, 0);
        Canvas.SetTop(MaskBottom, sel.Bottom);
        MaskBottom.Width = totalW;
        MaskBottom.Height = Math.Max(0, totalH - sel.Bottom);

        // 左遮罩
        Canvas.SetLeft(MaskLeft, 0);
        Canvas.SetTop(MaskLeft, sel.Top);
        MaskLeft.Width = Math.Max(0, sel.Left);
        MaskLeft.Height = sel.Height;

        // 右遮罩
        Canvas.SetLeft(MaskRight, sel.Right);
        Canvas.SetTop(MaskRight, sel.Top);
        MaskRight.Width = Math.Max(0, totalW - sel.Right);
        MaskRight.Height = sel.Height;

        // 选区亮框
        SelectionFrame.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionFrame, sel.Left);
        Canvas.SetTop(SelectionFrame, sel.Top);
        SelectionFrame.Width = sel.Width;
        SelectionFrame.Height = sel.Height;

        // 尺寸标签
        double scaleX = _fullScreenBitmap.Width / Math.Max(1.0, ActualWidth);
        double scaleY = _fullScreenBitmap.Height / Math.Max(1.0, ActualHeight);
        int pw = (int)Math.Round(sel.Width * scaleX);
        int ph = (int)Math.Round(sel.Height * scaleY);
        SizeBadgeText.Text = $"{pw} × {ph}";
        SizeBadge.Visibility = Visibility.Visible;

        double badgeTop = sel.Top >= 32 ? sel.Top - 28 : sel.Bottom + 6;
        Canvas.SetLeft(SizeBadge, Math.Min(sel.Left, totalW - 100));
        Canvas.SetTop(SizeBadge, Math.Clamp(badgeTop, 6, totalH - 32));
    }

    private void CancelAndClose()
    {
        CapturedBitmap = null;
        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _fullScreenBitmap.Dispose();
    }
}
