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
}
