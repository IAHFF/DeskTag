using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using DeskTag.Models;
using DeskTag.Services;

namespace DeskTag.Views;

/// <summary>
/// 空格键快速预览浮窗（类似 macOS QuickLook）：
/// 支持图片、文本/代码秒级预览（OnLoad 内存加载不锁文件句柄），以及其他格式/文件夹摘要信息展示。
/// </summary>
public partial class QuickPreviewWindow : Window
{
    private const int MaxTextPreviewBytes = 64 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".webp",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".yaml", ".yml", ".csv", ".log", ".ini", ".cfg",
        ".cs", ".xaml", ".csproj", ".sln", ".py", ".js", ".ts", ".jsx", ".tsx", ".html",
        ".css", ".sql", ".bat", ".cmd", ".ps1", ".sh", ".c", ".h", ".cpp", ".hpp", ".java", ".go", ".rs",
    };

    private readonly string _targetPath;

    public QuickPreviewWindow(string targetPath, string note = "")
    {
        InitializeComponent();
        _targetPath = Path.GetFullPath(targetPath);
        ThemeService.ApplyWindowTitleBarTheme(this);
        LoadPreview(note);
    }

    private void LoadPreview(string note)
    {
        bool isDir = Directory.Exists(_targetPath);
        bool isFile = !isDir && File.Exists(_targetPath);
        string name = Path.GetFileName(_targetPath);

        Title = $"快速预览 - {name}";
        FileNameText.Text = name;
        var icon = ShellIconService.GetIcon(_targetPath, isDir);
        FileIconImage.Source = icon;
        SummaryBigIcon.Source = icon;

        if (!string.IsNullOrWhiteSpace(note))
        {
            FileNoteText.Text = $"📝 备注：{note}";
            FileNoteText.Visibility = Visibility.Visible;
        }

        if (!isDir && !isFile)
        {
            ShowSummary("文件或文件夹已不存在", _targetPath);
            return;
        }

        if (isDir)
        {
            var di = new DirectoryInfo(_targetPath);
            FileMetaText.Text = $"文件夹  ·  修改于 {di.LastWriteTime:yyyy-MM-dd HH:mm}  ·  {_targetPath}";
            int fileCnt = 0;
            int dirCnt = 0;
            try
            {
                fileCnt = di.EnumerateFiles().Count();
                dirCnt = di.EnumerateDirectories().Count();
            }
            catch { }
            ShowSummary($"文件夹：{name}", $"直接包含 {dirCnt} 个子文件夹、{fileCnt} 个文件\n路径：{_targetPath}");
            return;
        }

        var fi = new FileInfo(_targetPath);
        string ext = fi.Extension.ToLowerInvariant();
        FileMetaText.Text = $"{DesktopClassifier.Classify(_targetPath, false).ToDisplayName()} ({DesktopItem.FormatSize(fi.Length, false)})  ·  修改于 {fi.LastWriteTime:yyyy-MM-dd HH:mm}";

        if (ImageExtensions.Contains(ext) && TryLoadImage(_targetPath))
        {
            return;
        }

        if (TextExtensions.Contains(ext) && TryLoadText(_targetPath, fi.Length))
        {
            return;
        }

        ShowSummary(
            $"暂不支持内嵌预览 {ext} 格式",
            $"文件大小：{DesktopItem.FormatSize(fi.Length, false)}\n修改时间：{fi.LastWriteTime:yyyy-MM-dd HH:mm:ss}\n点击右上角「打开」即可使用系统默认程序查看。");
    }

    private bool TryLoadImage(string path)
    {
        try
        {
            // BitmapCacheOption.OnLoad 一次性读入内存并立即释放文件句柄，防止归档时报占用
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();

            PreviewImage.Source = bmp;
            ImagePreviewHost.Visibility = Visibility.Visible;
            FileMetaText.Text += $"  ·  {bmp.PixelWidth}×{bmp.PixelHeight}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool TryLoadText(string path, long totalBytes)
    {
        try
        {
            byte[] buffer;
            bool truncated = false;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int toRead = (int)Math.Min(totalBytes, MaxTextPreviewBytes);
                buffer = new byte[toRead];
                int read = fs.Read(buffer, 0, toRead);
                if (read < toRead) Array.Resize(ref buffer, read);
                truncated = totalBytes > MaxTextPreviewBytes;
            }

            string content = DecodeTextBestEffort(buffer);
            if (truncated)
            {
                content += "\n\n...（文件较大，仅快速预览前 64 KB；点击右上角「打开」查看完整内容）";
            }

            TextPreviewBox.Text = content;
            TextPreviewBox.Visibility = Visibility.Visible;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string DecodeTextBestEffort(byte[] bytes)
    {
        // 优先尝试严格 UTF-8（含 BOM），若出现非法字节回退系统 ANSI 默认代码页（兼容中文 GBK 文本）
        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            string text = utf8Strict.GetString(bytes);
            return text.TrimStart('\uFEFF');
        }
        catch
        {
            return Encoding.Default.GetString(bytes);
        }
    }

    private void ShowSummary(string title, string detail)
    {
        SummaryTitleText.Text = title;
        SummaryDetailText.Text = detail;
        SummaryPreviewHost.Visibility = Visibility.Visible;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        ShellIntegration.OpenInExplorer(_targetPath);
        Close();
    }

    private void Locate_Click(object sender, RoutedEventArgs e)
    {
        ShellIntegration.OpenInExplorer(_targetPath, selectItem: true);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
