using System.Drawing;
using System.Drawing.Text;
using System.IO;
using DeskTag.Models;
using DeskTag.Services;
using Xunit;

namespace DeskTag.Tests;

public sealed class TranslatorTests
{
    [Fact]
    public void NormalizeText_ShouldMergePdfHyphenationAndPreserveCodeBlocks()
    {
        string raw = "Modern architec-\nture improves\nthroughput.\n\n```csharp\nint x = 1;\nint y = 2;\n```";
        string normalized = CsTextPreprocessor.NormalizeText(raw, mergeLineBreaks: true);

        Assert.Contains("Modern architecture improves throughput.", normalized);
        Assert.Contains("```csharp\nint x = 1;\nint y = 2;\n```", normalized);
    }

    [Theory]
    [InlineData("getThreadSafeCacheSize", "get Thread Safe Cache Size")]
    [InlineData("HTTPServerHandler", "HTTP Server Handler")]
    [InlineData("max_retry_count", "max retry count")]
    [InlineData("dma-channel-config", "dma channel config")]
    public void TrySplitCodeIdentifier_ShouldSplitCommonNamingStyles(string input, string expected)
    {
        string? split = CsTextPreprocessor.TrySplitCodeIdentifier(input);
        Assert.Equal(expected, split);
    }

    [Fact]
    public void ResolveEffectiveTargetLanguage_ShouldAutoSwapZhAndEn()
    {
        Assert.Equal("en", CsTextPreprocessor.ResolveEffectiveTargetLanguage("并发控制与互斥锁", "auto", "zh-CN"));
        Assert.Equal("zh-CN", CsTextPreprocessor.ResolveEffectiveTargetLanguage("concurrency and mutex", "auto", "zh-CN"));
        Assert.Equal("zh-CN", CsTextPreprocessor.ResolveEffectiveTargetLanguage("deadlock prevention", "auto", "en"));
        Assert.Equal("ja", CsTextPreprocessor.ResolveEffectiveTargetLanguage("并发控制", "zh-CN", "ja"));
    }

    [Fact]
    public void FindCsTerms_ShouldMatchWholeWordsOnly()
    {
        var hits = CsTextPreprocessor.FindCsTerms("This register avoids race condition and deadlock.");
        Assert.Contains(hits, h => h.Term.Equals("register", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(hits, h => h.Term.Equals("race condition", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(hits, h => h.Term.Equals("deadlock", StringComparison.OrdinalIgnoreCase));
        // "isr" 不应误匹配到 "register" 内部
        Assert.DoesNotContain(hits, h => h.Term.Equals("isr", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("https://api.deepseek.com", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.siliconflow.cn/v1/", "https://api.siliconflow.cn/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1/chat/completions", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("api.openai.com", "https://api.openai.com/v1/chat/completions")]
    public void NormalizeOpenAiEndpoint_ShouldHandleAllFormats(string input, string expected)
    {
        Assert.Equal(expected, TranslationService.NormalizeOpenAiEndpoint(input));
    }

    [Fact]
    public void CleanOcrLine_ShouldStripCjkSpacesAndKeepEnglishSpaces()
    {
        string cleaned = WindowsOcrService.CleanOcrLine("这 是 一 段 OCR 测试 text with spaces");
        Assert.Equal("这是一段 OCR 测试 text with spaces", cleaned);
    }

    [Fact]
    public void TranslatorSettings_ShouldPersistAndRoundTripInDataStore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "DeskTag_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string dataPath = Path.Combine(tempDir, "data.json");
            var store = new DataStore(dataPath);
            store.Update(s =>
            {
                s.Translator.EnableOpenAi = true;
                s.Translator.OpenAiBaseUrl = "https://api.deepseek.com";
                s.Translator.OpenAiModel = "deepseek-chat";
                s.Translator.CsDomainMode = true;
                s.Translator.SelectionHotkeyDisplay = "Ctrl + Alt + D";
            });

            AppDataState loaded = store.Load();
            Assert.True(loaded.Translator.EnableOpenAi);
            Assert.Equal("https://api.deepseek.com", loaded.Translator.OpenAiBaseUrl);
            Assert.Equal("deepseek-chat", loaded.Translator.OpenAiModel);
            Assert.True(loaded.Translator.CsDomainMode);
            Assert.Equal("Ctrl + Alt + D", loaded.Translator.SelectionHotkeyDisplay);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WindowsOcrService_DirectWinRtCom_ShouldRecognizeRenderedText()
    {
        List<(string Tag, string DisplayName)> langs = WindowsOcrService.GetAvailableOcrLanguages();
        Assert.NotEmpty(langs);

        // 若本机已安装英文 OCR 语言包，则对真实渲染位图执行端到端 WinRT COM 识别验证
        string? enTag = langs.FirstOrDefault(l => l.Tag.StartsWith("en", StringComparison.OrdinalIgnoreCase)).Tag;
        if (string.IsNullOrEmpty(enTag)) return;

        using var bmp = new Bitmap(640, 160);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.White);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Segoe UI", 36, FontStyle.Bold, GraphicsUnit.Pixel);
            g.DrawString("Hello DeskTag 2026", font, Brushes.Black, new PointF(28, 46));
        }

        var (ok, text, err) = await WindowsOcrService.RecognizeBitmapAsync(bmp, enTag);
        Assert.True(ok, err);
        Assert.Contains("DeskTag", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026", text);

        // 若已安装简体中文 OCR 语言包，一并验证中文位图识别与 CJK 空格清洗
        string? zhTag = langs.FirstOrDefault(l => l.Tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)).Tag;
        if (!string.IsNullOrEmpty(zhTag))
        {
            using var zhBmp = new Bitmap(640, 160);
            using (Graphics g = Graphics.FromImage(zhBmp))
            {
                g.Clear(Color.White);
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Microsoft YaHei UI", 40, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("桌面标签归档", font, Brushes.Black, new PointF(40, 44));
            }
            var (zhOk, zhText, zhErr) = await WindowsOcrService.RecognizeBitmapAsync(zhBmp, zhTag);
            Assert.True(zhOk, zhErr);
            Assert.Contains("桌面", zhText);
            Assert.Contains("归档", zhText);
        }
    }

    [Fact]
    public void SecretProtector_And_DataStore_ShouldEncryptApiKeyAndSanitizeBackup()
    {
        const string fakeKey = "sk-desktag-secret-test-key-987654321";
        string encrypted = SecretProtector.Protect(fakeKey);
        Assert.True(SecretProtector.IsProtected(encrypted));
        Assert.NotEqual(fakeKey, encrypted);
        // 幂等保护：重复加密密文不应二次嵌套
        Assert.Equal(encrypted, SecretProtector.Protect(encrypted));
        Assert.Equal(fakeKey, SecretProtector.Unprotect(encrypted));
        // 兼容旧版明文
        Assert.Equal(fakeKey, SecretProtector.Unprotect(fakeKey));
        // 损坏密文安全降级为空串
        Assert.Equal(string.Empty, SecretProtector.Unprotect("dpapi:not-valid-base64!!!"));

        string tempDir = Path.Combine(Path.GetTempPath(), "DeskTag_DpapiTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string dataPath = Path.Combine(tempDir, "data.json");
            string backupPath = Path.Combine(tempDir, "export.json");
            var store = new DataStore(dataPath);
            store.AddTag("测试标签", Path.Combine(tempDir, "T1"));
            store.Update(s => s.Translator.OpenAiApiKey = fakeKey);

            // 1. 磁盘 JSON 中不得出现明文 API Key，而是 dpapi: 密文；读取时自动还原明文
            string rawDiskJson = File.ReadAllText(dataPath);
            Assert.DoesNotContain(fakeKey, rawDiskJson);
            Assert.Contains(SecretProtector.CipherPrefix, rawDiskJson);
            Assert.Equal(fakeKey, store.Load().Translator.OpenAiApiKey);

            // 2. 导出的分享备份 JSON 必须脱敏剔除 API Key
            store.ExportBackup(backupPath);
            string backupJson = File.ReadAllText(backupPath);
            Assert.DoesNotContain(fakeKey, backupJson);
            Assert.DoesNotContain(SecretProtector.CipherPrefix, backupJson);

            // 3. 重新导入这份已脱敏的备份，不得覆盖丢失本机已有的 API Key
            store.ImportBackup(backupPath);
            Assert.Equal(fakeKey, store.Load().Translator.OpenAiApiKey);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
