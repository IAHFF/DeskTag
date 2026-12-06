using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace DeskTag.Services;

/// <summary>
/// Windows 10/11 原生离线 OCR 服务（参考 pot-desktop src-tauri/src/system_ocr.rs）：
/// 零外部模型依赖，直接通过 WinRT Windows.Media.Ocr.OcrEngine 识别截图或图片文件文字，
/// 并针对中英混排和计算机英文文档做空格与断行清洗。
/// </summary>
public static partial class WindowsOcrService
{
    /// <summary>对内存中的 Bitmap 截图执行 Windows 原生 OCR 识别。</summary>
    public static async Task<(bool Ok, string Text, string? Error)> RecognizeBitmapAsync(Bitmap bitmap, string preferredLang = "auto")
    {
        try
        {
            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            ms.Position = 0;
            return await RecognizePngBytesAsync(ms.ToArray(), preferredLang);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"OCR 识别失败：{ex.Message}");
        }
    }

    /// <summary>对本地图片文件执行 Windows 原生 OCR 识别。</summary>
    public static async Task<(bool Ok, string Text, string? Error)> RecognizeImageFileAsync(string imagePath, string preferredLang = "auto")
    {
        try
        {
            if (!File.Exists(imagePath))
            {
                return (false, string.Empty, "图片文件不存在");
            }
            byte[] bytes = await File.ReadAllBytesAsync(imagePath);
            return await RecognizePngBytesAsync(bytes, preferredLang);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"图片 OCR 识别失败：{ex.Message}");
        }
    }

    /// <summary>列出当前 Windows 系统已安装的可用 OCR 语言包。</summary>
    public static List<(string Tag, string DisplayName)> GetAvailableOcrLanguages()
    {
        var list = new List<(string, string)> { ("auto", "自动（跟随系统语言）") };
        try
        {
            foreach (Language lang in OcrEngine.AvailableRecognizerLanguages)
            {
                list.Add((lang.LanguageTag, $"{lang.DisplayName} ({lang.LanguageTag})"));
            }
        }
        catch { }
        return list;
    }

    private static async Task<(bool Ok, string Text, string? Error)> RecognizePngBytesAsync(byte[] imageBytes, string preferredLang)
    {
        OcrEngine? engine = CreateEngine(preferredLang);
        if (engine is null)
        {
            return (false, string.Empty, "未检测到可用的 Windows OCR 语言包，请在 Windows「设置 → 时间和语言 → 语言」中安装中文或英语语言包。");
        }

        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(imageBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        ras.Seek(0);

        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(ras);
        using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);

        OcrResult ocrResult = await engine.RecognizeAsync(softwareBitmap);
        if (ocrResult.Lines.Count == 0)
        {
            return (true, string.Empty, null);
        }

        var sb = new StringBuilder();
        foreach (OcrLine line in ocrResult.Lines)
        {
            string cleaned = CleanOcrLine(line.Text);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(cleaned);
            }
        }

        return (true, sb.ToString().Trim(), null);
    }

    private static OcrEngine? CreateEngine(string preferredLang)
    {
        if (!string.IsNullOrWhiteSpace(preferredLang) &&
            !string.Equals(preferredLang, "auto", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var lang = new Language(preferredLang);
                if (OcrEngine.IsLanguageSupported(lang))
                {
                    return OcrEngine.TryCreateFromLanguage(lang);
                }
            }
            catch { }
        }

        // 默认按用户系统语言创建；若失败则回退到任意已安装语言（优先 zh-Hans / en-US）
        OcrEngine? engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is not null) return engine;

        IReadOnlyList<Language> available = OcrEngine.AvailableRecognizerLanguages;
        Language? fallback = available.FirstOrDefault(l => l.LanguageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault(l => l.LanguageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            ?? available.FirstOrDefault();

        return fallback is not null ? OcrEngine.TryCreateFromLanguage(fallback) : null;
    }

    /// <summary>清理 Windows OCR 在中文字符间插入的多余空格，同时完整保留英文与代码之间的空格。</summary>
    public static string CleanOcrLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return string.Empty;
        string s = CjkSpaceRegex().Replace(line.Trim(), "$1$2");
        // 连续重复应用一次以处理 3 个及以上连续汉字（正则重叠匹配）
        s = CjkSpaceRegex().Replace(s, "$1$2");
        return s;
    }

    [GeneratedRegex(@"([\u4e00-\u9fff\u3000-\u303f\uff00-\uffef])\s+([\u4e00-\u9fff\u3000-\u303f\uff00-\uffef])")]
    private static partial Regex CjkSpaceRegex();
}
