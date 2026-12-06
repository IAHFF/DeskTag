using System.Text.Json.Serialization;

namespace DeskTag.Models;

/// <summary>翻译语言选项。</summary>
public sealed record TranslateLanguageOption(string Code, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>单引擎翻译执行结果（支持普通与流式增量更新）。</summary>
public sealed class TranslationEngineResult
{
    public string EngineId { get; set; } = string.Empty;
    public string EngineName { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? Phonetic { get; set; }
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public long ElapsedMs { get; set; }
}

/// <summary>
/// Pot 风格内置翻译模块配置：持久化在 data.json 中，支持热键、免 Key 引擎、
/// OpenAI 兼容大模型接口以及计算机专业领域翻译增强。
/// </summary>
public sealed class TranslatorSettings
{
    /// <summary>是否启用翻译模块的全局快捷键。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>划词翻译全局快捷键（默认 Alt + D）。</summary>
    public uint SelectionHotkeyModifiers { get; set; } = 0x0001; // Alt
    public uint SelectionHotkeyVirtualKey { get; set; } = 0x44;  // D
    public string SelectionHotkeyDisplay { get; set; } = "Alt + D";

    /// <summary>输入翻译全局快捷键（默认 Alt + W）。</summary>
    public uint InputHotkeyModifiers { get; set; } = 0x0001;     // Alt
    public uint InputHotkeyVirtualKey { get; set; } = 0x57;      // W
    public string InputHotkeyDisplay { get; set; } = "Alt + W";

    /// <summary>截图 OCR 翻译全局快捷键（默认 Alt + S）。</summary>
    public uint OcrHotkeyModifiers { get; set; } = 0x0001;       // Alt
    public uint OcrHotkeyVirtualKey { get; set; } = 0x53;        // S
    public string OcrHotkeyDisplay { get; set; } = "Alt + S";

    /// <summary>默认源语言（auto 表示自动检测）。</summary>
    public string DefaultSourceLang { get; set; } = "auto";

    /// <summary>默认目标语言（zh-CN 表示简体中文，若源文为中文则自动互译为 en）。</summary>
    public string DefaultTargetLang { get; set; } = "zh-CN";

    /// <summary>是否开启计算机专业领域优化（代码标识符拆词、术语提示词、保留代码块与专有名词）。</summary>
    public bool CsDomainMode { get; set; } = true;

    /// <summary>是否自动合并 PDF / 学术论文复制产生的多余换行与断词连字符。</summary>
    public bool NormalizeLineBreaks { get; set; } = true;

    /// <summary>翻译窗口是否默认置顶。</summary>
    public bool AlwaysOnTop { get; set; } = true;

    /// <summary>Windows OCR 优先识别语言（auto / en-US / zh-Hans-CN）。</summary>
    public string OcrLanguage { get; set; } = "auto";

    // ---- 免 Key 免费引擎（参考 pot-app/pot-desktop 源码） ----

    /// <summary>启用 Bing 翻译（Edge JWT 免 Key 接口，国内直连稳定）。</summary>
    public bool EnableBing { get; set; } = true;

    /// <summary>启用 Bing 词典（单词/短语自动显示音标与词性释义）。</summary>
    public bool EnableBingDict { get; set; } = true;

    /// <summary>启用 Google 翻译（translate_a/single 免 Key 接口）。</summary>
    public bool EnableGoogle { get; set; } = true;

    /// <summary>Google 翻译自定义域名/反代地址（默认 https://translate.google.com）。</summary>
    public string GoogleCustomUrl { get; set; } = "https://translate.google.com";

    /// <summary>启用 DeepL / DeepLX 翻译。</summary>
    public bool EnableDeepL { get; set; } = false;

    /// <summary>DeepLX 自定义接口地址（留空则使用 Pot 源码中的 DeepL 免费 JSON-RPC 接口）。</summary>
    public string DeepLXCustomUrl { get; set; } = string.Empty;

    // ---- AI 大模型翻译（OpenAI 兼容，支持 DeepSeek / 硅基流动 / OpenAI / Ollama） ----

    /// <summary>启用 OpenAI 兼容大模型翻译（推荐用于计算机专业长文与论文翻译）。</summary>
    public bool EnableOpenAi { get; set; } = false;

    /// <summary>OpenAI 兼容接口 BaseURL（如 https://api.deepseek.com 或 https://api.siliconflow.cn/v1）。</summary>
    public string OpenAiBaseUrl { get; set; } = "https://api.deepseek.com";

    /// <summary>OpenAI 兼容 API Key。</summary>
    public string OpenAiApiKey { get; set; } = string.Empty;

    /// <summary>模型名称（如 deepseek-chat、Qwen/Qwen2.5-7B-Instruct、gpt-4o-mini）。</summary>
    public string OpenAiModel { get; set; } = "deepseek-chat";

    /// <summary>是否使用流式 SSE 输出。</summary>
    public bool OpenAiStream { get; set; } = true;

    /// <summary>自定义系统提示词（留空则自动使用内置计算机专业翻译 System Prompt）。</summary>
    public string OpenAiCustomPrompt { get; set; } = string.Empty;

    [JsonIgnore]
    public static IReadOnlyList<TranslateLanguageOption> SupportedTargetLanguages { get; } = new[]
    {
        new TranslateLanguageOption("zh-CN", "简体中文"),
        new TranslateLanguageOption("en", "English"),
        new TranslateLanguageOption("zh-TW", "繁體中文"),
        new TranslateLanguageOption("ja", "日本語"),
        new TranslateLanguageOption("ko", "한국어"),
        new TranslateLanguageOption("fr", "Français"),
        new TranslateLanguageOption("de", "Deutsch"),
    };

    [JsonIgnore]
    public static IReadOnlyList<TranslateLanguageOption> SupportedSourceLanguages { get; } = new[]
    {
        new TranslateLanguageOption("auto", "自动检测"),
        new TranslateLanguageOption("en", "English"),
        new TranslateLanguageOption("zh-CN", "简体中文"),
        new TranslateLanguageOption("ja", "日本語"),
        new TranslateLanguageOption("ko", "한국어"),
        new TranslateLanguageOption("fr", "Français"),
        new TranslateLanguageOption("de", "Deutsch"),
    };
}
